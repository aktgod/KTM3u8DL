using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using KTM3u8Downloader.Engines;
using KTM3u8Downloader.NetCore;

[assembly: InternalsVisibleTo("M3u8Gui")]
[assembly: InternalsVisibleTo("KTM3u8DL.Tests")]

namespace KTM3u8Downloader
{
    /// <summary>
    /// 核心库公开门面。GUI 通过本类调用下载与兜底合并，无需接触 internal 类型。
    /// 阶段 1 为过渡：同进程并发仍受静态字段限制，后续阶段做 DownloadContext 去静态化。
    /// </summary>
    public static class M3u8Core
    {
        public static string Version => "1.0.0";

        public static string FormatFileSize(double bytes) => Global.FormatFileSize(bytes);

        /// <summary>下载日志实时回调（文本, 级别 1普通/2错误/3警告）。全局日志流，多任务请用 CoreResult.Log 区分。</summary>
        public static event Action<string, int> OnLog;

        public static void ConfigureSession(CoreSessionOptions options) => DownloadSession.Shared.Configure(options);

        public static CoreSessionOptions GetSessionOptions() => DownloadSession.Shared.Snapshot();

        /// <summary>删除已停止的直链任务的临时文件与检查点。</summary>
        public static void CleanupDirectHttpState(string workDir, string taskId) =>
            DirectHttpCheckpoint.Cleanup(workDir, taskId);

        /// <summary>检查指定直链任务是否具有可验证的本地检查点。</summary>
        public static bool HasDirectHttpCheckpoint(string workDir, string taskId) =>
            DirectHttpCheckpoint.Exists(workDir, taskId);

        /// <summary>读取上次提交的直链检查点进度。</summary>
        public static DirectHttpCheckpointInfo GetDirectHttpCheckpointInfo(string workDir, string taskId) =>
            string.IsNullOrWhiteSpace(taskId) ? null : new DirectHttpCheckpoint.Paths(workDir, taskId).Load()?.GetInfo();

        /// <summary>
        /// 以库模式执行一次下载。不触发 Environment.Exit / Console.ReadKey / UAC / 更新检查。
        /// 阶段 2：每次调用创建独立 DownloadContext 并用 AsyncLocal 绑定，支持同进程多任务并发。
        /// </summary>
        /// <param name="input">m3u8 URL、本地文件路径或 meta.json 路径</param>
        /// <param name="settings">运行配置；为 null 时从默认 settings.json 加载</param>
        /// <param name="saveName">保存名；为空时由核心按 URL/时间生成</param>
        /// <param name="progress">结构化进度回调（含 TaskId，可区分并发任务）；可为 null</param>
        /// <param name="cancellationToken">取消令牌；取消后停止下载循环</param>
        /// <param name="logSink">本任务专属日志回调（文本, 级别）；可为 null。并发时按任务隔离。</param>
        public static CoreResult Download(string input, CoreSettings settings = null, string saveName = "",
            IProgress<CoreProgress> progress = null, CancellationToken cancellationToken = default,
            Action<string, int> logSink = null)
        {
            settings ??= CoreSettings.LoadDefault();
            CoreHost.EnsureRuntime();

            var log = new System.Text.StringBuilder();
            string taskId = string.IsNullOrWhiteSpace(saveName) ? Guid.NewGuid().ToString("N") : saveName;

            // 库模式前置校验：避免 internal 的 20 次"地址无效"重试空转
            if (string.IsNullOrWhiteSpace(input))
                return new CoreResult { Success = false, ExitCode = -1, Settings = settings, Message = "输入为空", Canceled = cancellationToken.IsCancellationRequested, TaskId = taskId };

            if (settings.ProxyConfigurationError is { } proxyError)
            {
                var result = new CoreResult
                {
                    ExitCode = -1, Settings = settings, Message = proxyError, FailureKind = CoreFailureKind.Unknown,
                    TaskId = string.IsNullOrWhiteSpace(settings.TaskId) ? taskId : settings.TaskId
                };
                if (!string.IsNullOrWhiteSpace(settings.TaskId))
                {
                    var paths = new DirectHttpCheckpoint.Paths(settings.WorkDir, settings.TaskId);
                    if (paths.Load() is { } checkpoint)
                    {
                        result.EngineUsed = "DirectHttp";
                        DirectHttpEngine.SetRecoveryInfo(result, paths, checkpoint);
                    }
                }
                return result;
            }

            // 多引擎路由：直链 HTTP 或网站主页链接（yt-dlp）直接交由对应引擎处理
            var engine = EngineRouter.Resolve(input, settings, cancellationToken, progress);
            if (engine == EngineKind.DirectHttp)
                return DirectHttpEngine.Download(input, settings, saveName, progress, cancellationToken, logSink);
            if (engine == EngineKind.Ytdlp)
                return YtdlpEngine.Download(input, settings, saveName, progress, cancellationToken, logSink);

            var ctx = new DownloadContext
            {
                TaskId = taskId,
                Mode = CoreRunMode.Library,
                LogSink = (text, level) =>
                {
                    lock (log) log.AppendLine(text);
                    logSink?.Invoke(text, level);
                    OnLog?.Invoke(text, level);
                },
                ProgressSink = progress,
                CancellationToken = cancellationToken
            };
            // 外部令牌取消时联动内部的 ShouldStop / Parallel 令牌
            CancellationTokenRegistration reg = default;
            if (cancellationToken.CanBeCanceled)
                reg = cancellationToken.Register(() => ctx.Cancel());

            using (new DownloadContextScope(ctx))
            {
                try
                {
                    // 库模式不经过 Program.Main 的 ffmpeg 查找，这里显式探测并写入当前任务上下文
                    SetupFfmpeg(settings);
                    var opt = BuildOptions(input, settings, saveName);
                    int code = Program.RunCore(opt);
                    bool canceled = cancellationToken.IsCancellationRequested;
                    return new CoreResult
                    {
                        Success = code == 0 && !canceled,
                        ExitCode = canceled ? -2 : code,
                        Settings = settings,
                        Canceled = canceled,
                        TaskId = taskId,
                        Log = log.ToString()
                    };
                }
                catch (CoreExitException ex)
                {
                    bool canceled = cancellationToken.IsCancellationRequested;
                    return new CoreResult
                    {
                        Success = ex.Code == 0 && !canceled,
                        ExitCode = canceled ? -2 : ex.Code,
                        Settings = settings,
                        Message = "core exit " + ex.Code,
                        Canceled = canceled,
                        TaskId = taskId,
                        Log = log.ToString()
                    };
                }
                catch (Exception ex)
                {
                    return new CoreResult
                    {
                        Success = false,
                        ExitCode = -1,
                        Settings = settings,
                        Message = ex.Message,
                        TaskId = taskId,
                        Log = log.ToString()
                    };
                }
                finally
                {
                    reg.Dispose();
                    try { ctx.Cts.Dispose(); } catch { }
                    try { ctx.Timer?.Dispose(); } catch { }
                }
            }
        }

        /// <summary>
        /// 执行兜底合并（缺口策略、MAP 补下、concat 合并、校验）。详见 SalvageApi。
        /// </summary>
        public static SalvageResult Salvage(SalvageRequest req)
        {
            return SalvageApi.Run(req);
        }

        /// <summary>
        /// 轻量预解析：在临时目录解析 m3u8/mpd，返回清晰度列表、音轨/字幕轨道、时长、分片数与加密信息。
        /// </summary>
        public static ProbeResult Probe(string input, CoreSettings settings = null, CancellationToken cancellationToken = default)
        {
            var res = new ProbeResult();
            if (string.IsNullOrWhiteSpace(input))
            {
                res.Error = "输入地址为空";
                return res;
            }

            settings ??= CoreSettings.LoadDefault();
            if (settings.ProxyConfigurationError is { } proxyError)
            {
                res.Error = proxyError;
                return res;
            }
            var engine = EngineRouter.Resolve(input, settings, cancellationToken);
            if (engine == EngineKind.DirectHttp)
                return DirectHttpEngine.Probe(input, settings, cancellationToken);
            if (engine == EngineKind.Ytdlp)
                return YtdlpEngine.Probe(input, settings, cancellationToken);

            res.EngineDetected = "HlsDash";
            string tempWorkDir = Path.Combine(Path.GetTempPath(), "KTM3u8DL_Probe");
            string probeName = "probe_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string probeDir = Path.Combine(tempWorkDir, probeName);

            try
            {
                var probeSettings = new CoreSettings
                {
                    WorkDir = tempWorkDir,
                    Headers = settings.Headers,
                    Proxy = settings.Proxy,
                    ProxyMode = settings.ProxyMode,
                    NoProxy = settings.NoProxy,
                    TimeOut = settings.TimeOut,
                    ParseOnly = true
                };

                var dlRes = Download(input, probeSettings, probeName, null, cancellationToken, null);
                string metaPath = Path.Combine(probeDir, "meta.json");
                string playListsPath = Path.Combine(probeDir, "playLists.json");

                if (!File.Exists(metaPath) && !File.Exists(playListsPath))
                {
                    res.Error = string.IsNullOrWhiteSpace(dlRes.Message) ? "未能解析出有效的媒体清单" : dlRes.Message;
                    return res;
                }

                if (File.Exists(playListsPath))
                {
                    var plJson = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(playListsPath));
                    if (plJson["playLists"] is Newtonsoft.Json.Linq.JArray pls)
                    {
                        foreach (var item in pls)
                        {
                            long.TryParse(item["BANDWIDTH"]?.ToString(), out long bw);
                            res.Variants.Add(new StreamVariant
                            {
                                Url = item["URL"]?.ToString() ?? "",
                                Resolution = item["RESOLUTION"]?.ToString() ?? "",
                                Bandwidth = bw,
                                Codecs = item["CODECS"]?.ToString() ?? "",
                                FrameRate = item["FRAME-RATE"]?.ToString() ?? "",
                                AudioGroup = item["AUDIO"]?.ToString() ?? "",
                                SubtitleGroup = item["SUBTITLES"]?.ToString() ?? ""
                            });
                        }
                        res.Variants.Sort((a, b) => b.Bandwidth.CompareTo(a.Bandwidth));
                    }

                    if (plJson["audioTracks"] is Newtonsoft.Json.Linq.JObject audioGroups)
                    {
                        foreach (var grp in audioGroups.Properties())
                        {
                            if (grp.Value is not Newtonsoft.Json.Linq.JArray arr) continue;
                            foreach (var a in arr)
                            {
                                res.AudioTracks.Add(new MediaTrackInfo
                                {
                                    GroupId = grp.Name,
                                    Name = a["Name"]?.ToString() ?? "",
                                    Language = a["Language"]?.ToString() ?? "",
                                    Channels = a["Channels"]?.ToString() ?? "",
                                    Uri = a["Uri"]?.ToString() ?? ""
                                });
                            }
                        }
                    }

                    if (plJson["subtitleTracks"] is Newtonsoft.Json.Linq.JObject subGroups)
                    {
                        foreach (var grp in subGroups.Properties())
                        {
                            if (grp.Value is not Newtonsoft.Json.Linq.JArray arr) continue;
                            foreach (var s in arr)
                            {
                                res.SubtitleTracks.Add(new MediaTrackInfo
                                {
                                    GroupId = grp.Name,
                                    Name = s["Name"]?.ToString() ?? "",
                                    Language = s["Language"]?.ToString() ?? "",
                                    Uri = s["Uri"]?.ToString() ?? ""
                                });
                            }
                        }
                    }
                }

                if (File.Exists(metaPath))
                {
                    var metaJson = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(metaPath));
                    var info = metaJson["m3u8Info"];
                    if (info != null)
                    {
                        res.IsVod = (bool?)info["vod"] ?? true;
                        res.SegmentCount = (int?)info["count"] ?? 0;
                        res.TotalDuration = (double?)info["totalDuration"] ?? 0;
                        res.HasExtMap = info["extMAP"] != null;
                        if (info["segments"] is Newtonsoft.Json.Linq.JArray segParts && segParts.Count > 0 &&
                            segParts[0] is Newtonsoft.Json.Linq.JArray firstPart && firstPart.Count > 0)
                        {
                            res.EncryptMethod = firstPart[0]["method"]?.ToString() ?? "NONE";
                        }
                    }
                }

                res.Success = true;
                return res;
            }
            catch (Exception ex)
            {
                res.Error = ex.Message;
                return res;
            }
            finally
            {
                try { if (Directory.Exists(probeDir)) Directory.Delete(probeDir, true); } catch { }
            }
        }

        /// <summary>把 GUI 的 settings.json 映射到核心内部选项。</summary>
        internal static MyOptions BuildOptions(string input, CoreSettings s, string saveName)
        {
            var proxy = s.ResolveProxy();
            var o = new MyOptions
            {
                Input = input ?? "",
                SaveName = saveName ?? "",
                WorkDir = s.WorkDir,
                Headers = s.Headers,
                ProxyAddress = proxy.Address,
                MaxThreads = ParseUInt(s.MaxThreads, 32),
                MinThreads = ParseUInt(s.MinThreads, 16),
                HlsVodMaxConcurrency = s.HlsVodMaxConcurrency,
                RetryCount = ParseUInt(s.RetryCount, 15),
                TimeOut = ParseUInt(s.TimeOut, 10),
                EnableBinaryMerge = s.BinaryMerge,
                NoMerge = s.NoMerge,
                EnableDelAfterDone = s.DeleteTemp,
                NoProxy = proxy.Mode == NetworkProxyMode.Direct,
                EnableAudioOnly = s.AudioOnly,
                EnableParseOnly = s.ParseOnly,
                EnableMuxFastStart = s.FastStart,
                DisableDateInfo = s.DisableDate,
                DisableIntegrityCheck = s.DisableCheck,
                DownloadRange = s.DownloadRange
            };
            return o;
        }

        /// <summary>
        /// 库模式的 ffmpeg 定位。CLI 由 Main 完成查找，库调用绕过了 Main，必须在此补齐。
        /// 优先级：显式 FfmpegPath → GUI 程序目录 → 核心 exe 所在目录 → PATH（交给 ffmpeg 自身）。
        /// </summary>
        private static void SetupFfmpeg(CoreSettings s)
        {
            string picked = "";
            if (!string.IsNullOrWhiteSpace(s.FfmpegPath) && File.Exists(s.FfmpegPath))
                picked = s.FfmpegPath;
            if (string.IsNullOrEmpty(picked))
            {
                string guiDir = AppContext.BaseDirectory;
                string candidate = Path.Combine(guiDir, "ffmpeg.exe");
                if (File.Exists(candidate)) picked = candidate;
            }
            if (string.IsNullOrEmpty(picked) && !string.IsNullOrWhiteSpace(s.ExePath))
            {
                try
                {
                    string coreDir = Path.GetDirectoryName(s.ExePath);
                    string candidate = Path.Combine(coreDir ?? "", "ffmpeg.exe");
                    if (File.Exists(candidate)) picked = candidate;
                }
                catch { }
            }
            if (!string.IsNullOrEmpty(picked))
                FFmpeg.FFMPEG_PATH = picked;
            // 否则保留默认 "ffmpeg"，由 Process.Start 从 PATH 解析
        }

        private static uint ParseUInt(string v, uint fallback)
        {
            return uint.TryParse((v ?? "").Trim(), out uint r) ? r : fallback;
        }
    }

    public enum CoreFailureKind
    {
        None = 0,
        Unknown = 1,
        Canceled = 2,
        AuthOrExpired = 3,
        RateLimited = 4,
        DiskOrIo = 5,
        Network = 6,
        ResourceMismatch = 7
    }

    public sealed class DirectHttpCheckpointInfo
    {
        public string FileName { get; set; } = "";
        public long DownloadedBytes { get; set; }
        public long TotalBytes { get; set; }
        public int CompletedChunks { get; set; }
        public int TotalChunks { get; set; }
    }

    public class CoreResult
    {
        /// <summary>本次取消或失败后是否仍有可续传检查点。</summary>
        public bool CanResume { get; set; }
        public string ResumableStatePath { get; set; } = "";
        public CoreFailureKind FailureKind { get; set; } = CoreFailureKind.None;
        public int? HttpStatusCode { get; set; }
        public long ResumableBytes { get; set; }
        public long ResumableTotalBytes { get; set; }
        /// <summary>是否因本地磁盘空间不足或本地文件 IO 故障中止。</summary>
        public bool IsDiskFullError { get; set; }
        public bool Success { get; set; }
        public int ExitCode { get; set; }
        public string Message { get; set; } = "";
        public string Log { get; set; } = "";
        public CoreSettings Settings { get; set; }
        /// <summary>本次任务标识，与 CoreProgress.TaskId 对应，用于并发任务区分。</summary>
        public string TaskId { get; set; } = "";
        /// <summary>是否因取消令牌而终止。</summary>
        public bool Canceled { get; set; }
        /// <summary>实际执行本次下载的引擎类型。</summary>
        public string EngineUsed { get; set; } = "HlsDash";
        /// <summary>最终输出文件绝对路径（直链/yt-dlp 引擎直接填充）。</summary>
        public string OutputPath { get; set; } = "";
    }

    public class ProbeResult
    {
        public bool Success { get; set; }
        public string Error { get; set; } = "";
        public string Title { get; set; } = "";
        public string EngineDetected { get; set; } = "HlsDash";
        public long FileSize { get; set; }
        public bool IsVod { get; set; } = true;
        public int SegmentCount { get; set; }
        public double TotalDuration { get; set; }
        public bool HasExtMap { get; set; }
        public string EncryptMethod { get; set; } = "NONE";
        public System.Collections.Generic.List<StreamVariant> Variants { get; set; } = new();
        public System.Collections.Generic.List<MediaTrackInfo> AudioTracks { get; set; } = new();
        public System.Collections.Generic.List<MediaTrackInfo> SubtitleTracks { get; set; } = new();
    }

    public class StreamVariant
    {
        public string FormatId { get; set; } = "";
        public string Url { get; set; } = "";
        public string Resolution { get; set; } = "";
        public long Bandwidth { get; set; }
        public string Codecs { get; set; } = "";
        public string FrameRate { get; set; } = "";
        public string AudioGroup { get; set; } = "";
        public string SubtitleGroup { get; set; } = "";

        public string DisplayLabel
        {
            get
            {
                string res = string.IsNullOrWhiteSpace(Resolution) ? "未知分辨率" : Resolution;
                string bw = Bandwidth > 0 ? $"{Bandwidth / 1000.0:0} kbps" : "";
                string fps = !string.IsNullOrWhiteSpace(FrameRate) ? $"{FrameRate}fps" : "";
                return string.Join(" · ", new[] { res, bw, fps, Codecs }.Where(x => !string.IsNullOrEmpty(x)));
            }
        }
    }

    public class MediaTrackInfo
    {
        public string GroupId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Language { get; set; } = "";
        public string Channels { get; set; } = "";
        public string Uri { get; set; } = "";

        public string DisplayLabel =>
            string.Join(" · ", new[] { Name, Language, string.IsNullOrEmpty(Channels) ? "" : Channels + "ch" }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }
}
