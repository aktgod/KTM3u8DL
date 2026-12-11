using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace KTM3u8Downloader.Engines
{
    public static class YtdlpEngine
    {
        private const string LatestReleaseUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

        public static string DefaultManagedPath => Path.Combine(AppPaths.ConfigDir, "yt-dlp.exe");

        public static string FindYtdlpPath(string explicitPath = "")
        {
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return explicitPath;

            if (File.Exists(DefaultManagedPath))
                return DefaultManagedPath;

            string inAppDir = Path.Combine(AppContext.BaseDirectory, "yt-dlp.exe");
            if (File.Exists(inAppDir))
                return inAppDir;

            try
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = Path.Combine(dir.Trim().Trim('"'), "yt-dlp.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            catch { }

            return "";
        }

        public static string GetVersion(string ytdlpPath)
        {
            if (string.IsNullOrWhiteSpace(ytdlpPath) || !File.Exists(ytdlpPath)) return "";
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ytdlpPath,
                    Arguments = "--version",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using var p = Process.Start(psi);
                string ver = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(4000);
                return ver;
            }
            catch
            {
                return "";
            }
        }

        public static async Task<string> DownloadOrUpdateAsync(
            string proxy = "",
            IProgress<double> progress = null,
            CancellationToken ct = default)
        {
            Directory.CreateDirectory(AppPaths.ConfigDir);
            string dest = DefaultManagedPath;
            string tmp = dest + ".tmp";

            var settings = new CoreSettings { Proxy = proxy ?? "" };
            using var client = DirectHttpEngine.CreateClient(settings, 300);
            using var resp = await client.GetAsync(LatestReleaseUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long total = resp.Content.Headers.ContentLength ?? -1;
            using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buf = new byte[81920];
                long readTotal = 0;
                int n;
                while ((n = await netStream.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                {
                    await fs.WriteAsync(buf, 0, n, ct);
                    readTotal += n;
                    if (total > 0)
                        progress?.Report(Math.Clamp(readTotal * 100.0 / total, 0, 100));
                }
            }

            if (File.Exists(dest)) File.Delete(dest);
            File.Move(tmp, dest);
            return dest;
        }

        public static ProbeResult Probe(string url, CoreSettings settings, CancellationToken ct)
        {
            var res = new ProbeResult { EngineDetected = "Ytdlp", IsVod = true };
            if (settings?.ProxyConfigurationError is { } proxyError)
            {
                res.Error = proxyError;
                return res;
            }
            string exe = FindYtdlpPath(settings?.YtdlpPath);
            if (string.IsNullOrEmpty(exe))
            {
                res.Error = "未检测到 yt-dlp.exe。请在「全局设置」中点击一键下载 yt-dlp 核心组件。";
                return res;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                psi.Environment["PYTHONUTF8"] = "1";
                psi.Environment["PYTHONIOENCODING"] = "utf-8";
                AddCommonArgs(psi.ArgumentList, settings, includeFormat: false);
                psi.ArgumentList.Add("-J");
                psi.ArgumentList.Add("--no-playlist");
                psi.ArgumentList.Add("--no-warnings");
                psi.ArgumentList.Add(url);

                using var proc = Process.Start(psi);
                using var reg = ct.Register(() => { try { proc.Kill(true); } catch { } });
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();

                if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                {
                    res.Error = string.IsNullOrWhiteSpace(stderr) ? $"yt-dlp 退出码 {proc.ExitCode}" : stderr.Trim();
                    return res;
                }

                var json = JObject.Parse(stdout);
                res.Title = json["title"]?.ToString() ?? "";
                res.TotalDuration = (double?)json["duration"] ?? 0;
                res.IsVod = !((bool?)json["is_live"] ?? false);

                if (json["formats"] is JArray formats)
                {
                    var seenRes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var candidates = new List<(int Height, long Tbr, StreamVariant Variant)>();

                    foreach (var f in formats)
                    {
                        string fid = f["format_id"]?.ToString() ?? "";
                        string vcodec = f["vcodec"]?.ToString() ?? "none";
                        string acodec = f["acodec"]?.ToString() ?? "none";
                        if (string.IsNullOrEmpty(fid)) continue;
                        if (vcodec == "none" && acodec == "none") continue;

                        int width = (int?)f["width"] ?? 0;
                        int height = (int?)f["height"] ?? 0;
                        double tbr = (double?)f["tbr"] ?? 0;
                        double fps = (double?)f["fps"] ?? 0;
                        string ext = f["ext"]?.ToString() ?? "";

                        if (vcodec == "none") continue; // 主列表展示视频画质（下载时会自动 +bestaudio）

                        string resolution = height > 0 ? $"{width}x{height}" : (f["format_note"]?.ToString() ?? ext);
                        string codecTag = vcodec.StartsWith("avc") ? "H.264"
                            : vcodec.StartsWith("hev") || vcodec.StartsWith("hvc") ? "HEVC"
                            : vcodec.StartsWith("av01") ? "AV1"
                            : vcodec.StartsWith("vp9") ? "VP9" : vcodec;

                        candidates.Add((height, (long)(tbr * 1000), new StreamVariant
                        {
                            FormatId = fid,
                            Url = url,
                            Resolution = resolution,
                            Bandwidth = (long)(tbr * 1000),
                            FrameRate = fps > 0 ? fps.ToString("0") : "",
                            Codecs = $"{ext.ToUpperInvariant()} / {codecTag}"
                        }));
                    }

                    foreach (var item in candidates.OrderByDescending(x => x.Height).ThenByDescending(x => x.Tbr))
                    {
                        string key = $"{item.Height}_{item.Variant.Codecs}";
                        if (seenRes.Add(key))
                            res.Variants.Add(item.Variant);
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
        }

        public static CoreResult Download(
            string url,
            CoreSettings settings,
            string saveName,
            IProgress<CoreProgress> progress,
            CancellationToken ct,
            Action<string, int> logSink)
        {
            string taskId = string.IsNullOrWhiteSpace(saveName) ? Guid.NewGuid().ToString("N") : saveName;
            if (settings?.ProxyConfigurationError is { } proxyError)
                return new CoreResult
                {
                    ExitCode = -1, TaskId = taskId, EngineUsed = "Ytdlp", Settings = settings,
                    Message = proxyError, FailureKind = CoreFailureKind.Unknown
                };
            string exe = FindYtdlpPath(settings?.YtdlpPath);
            if (string.IsNullOrEmpty(exe))
            {
                string msg = "未检测到 yt-dlp.exe，请先在「全局设置」中点击一键下载 yt-dlp 核心组件。";
                logSink?.Invoke("[yt-dlp] " + msg, 2);
                return new CoreResult
                {
                    Success = false,
                    ExitCode = -1,
                    TaskId = taskId,
                    EngineUsed = "Ytdlp",
                    Message = msg,
                    Settings = settings
                };
            }

            string workDir = string.IsNullOrWhiteSpace(settings.WorkDir) ? AppPaths.DefaultDownloadsDir : settings.WorkDir;
            Directory.CreateDirectory(workDir);

            string template = string.IsNullOrWhiteSpace(saveName)
                ? Path.Combine(workDir, "%(title).80s_%(id)s.%(ext)s")
                : Path.Combine(workDir, saveName + ".%(ext)s");

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";

            string ffmpegExe = FindFfmpegExe(settings.FfmpegPath);
            if (!string.IsNullOrEmpty(ffmpegExe))
            {
                psi.ArgumentList.Add("--ffmpeg-location");
                psi.ArgumentList.Add(ffmpegExe);
            }
            AddCommonArgs(psi.ArgumentList, settings, includeFormat: true);
            if (settings.YtdlpConcurrentFragments is int fragments)
            {
                psi.ArgumentList.Add("-N");
                psi.ArgumentList.Add(Math.Clamp(fragments, 1, 16).ToString(CultureInfo.InvariantCulture));
            }
            if (settings.YtdlpSpeedLimitBytesPerSecond is > 0)
            {
                psi.ArgumentList.Add("--limit-rate");
                psi.ArgumentList.Add(settings.YtdlpSpeedLimitBytesPerSecond.Value.ToString(CultureInfo.InvariantCulture));
            }
            psi.ArgumentList.Add("--newline");
            psi.ArgumentList.Add("--no-playlist");
            psi.ArgumentList.Add("--merge-output-format");
            psi.ArgumentList.Add("mp4");
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(template);
            psi.ArgumentList.Add(url);

            logSink?.Invoke($"[yt-dlp] 启动下载: {url}", 1);

            string outputPath = "";
            var progRegex = new Regex(@"\[download\]\s+([\d.]+)%\s+of\s+~?\s*([^\s]+)(?:\s+at\s+([^\s]+))?", RegexOptions.Compiled);
            var destRegex = new Regex(@"\[download\]\s+Destination:\s+(.+)$", RegexOptions.Compiled);
            var mergeRegex = new Regex(@"\[Merger\]\s+Merging formats into\s+""(.+)""", RegexOptions.Compiled);
            var alreadyRegex = new Regex(@"\[download\]\s+(.+)\s+has already been downloaded", RegexOptions.Compiled);

            try
            {
                using var proc = new Process { StartInfo = psi };
                proc.OutputDataReceived += (_, e) =>
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    string line = e.Data;
                    logSink?.Invoke(line, 1);

                    var mm = mergeRegex.Match(line);
                    if (mm.Success) outputPath = mm.Groups[1].Value.Trim();

                    var dm = destRegex.Match(line);
                    if (dm.Success && string.IsNullOrEmpty(outputPath)) outputPath = dm.Groups[1].Value.Trim();

                    var am = alreadyRegex.Match(line);
                    if (am.Success) outputPath = am.Groups[1].Value.Trim();

                    var pm = progRegex.Match(line);
                    if (pm.Success && double.TryParse(pm.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double pct))
                    {
                        string spd = pm.Groups[3].Success ? pm.Groups[3].Value : "";
                        progress?.Report(new CoreProgress
                        {
                            TaskId = taskId,
                            Engine = "Ytdlp",
                            BytesPerSecond = ParseSpeed(spd),
                            Percent = Math.Clamp(pct, 0, 100),
                            Speed = spd,
                            Downloaded = (int)Math.Round(pct),
                            Total = 100
                        });
                    }
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                        logSink?.Invoke(e.Data, 2);
                };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                using var reg = ct.Register(() =>
                {
                    try { if (!proc.HasExited) proc.Kill(true); } catch { }
                });

                proc.WaitForExit();

                if (ct.IsCancellationRequested)
                {
                    return new CoreResult
                    {
                        Success = false,
                        ExitCode = -2,
                        Canceled = true,
                        TaskId = taskId,
                        EngineUsed = "Ytdlp",
                        Message = "用户已停止",
                        Settings = settings
                    };
                }

                bool ok = proc.ExitCode == 0;
                if (ok && (string.IsNullOrEmpty(outputPath) || !File.Exists(outputPath)) && !string.IsNullOrWhiteSpace(saveName))
                {
                    outputPath = "";
                    foreach (var ext in new[] { ".mp4", ".mkv", ".webm", ".m4a", ".mp3" })
                    {
                        string candidate = Path.Combine(workDir, saveName + ext);
                        if (File.Exists(candidate)) { outputPath = candidate; break; }
                    }
                }

                return new CoreResult
                {
                    Success = ok,
                    ExitCode = proc.ExitCode,
                    TaskId = taskId,
                    EngineUsed = "Ytdlp",
                    OutputPath = outputPath,
                    Message = ok ? "" : $"yt-dlp 退出码 {proc.ExitCode}",
                    Settings = settings
                };
            }
            catch (Exception ex)
            {
                logSink?.Invoke("[yt-dlp] 异常: " + ex.Message, 2);
                return new CoreResult
                {
                    Success = false,
                    ExitCode = -1,
                    TaskId = taskId,
                    EngineUsed = "Ytdlp",
                    Message = ex.Message,
                    Settings = settings
                };
            }
        }

        private static long? ParseSpeed(string value)
        {
            var match = Regex.Match(value, @"^([\d.]+)\s*(B|KiB|MiB|GiB|TiB)/s$");
            if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double magnitude))
                return null;
            int exponent = match.Groups[2].Value switch
            {
                "KiB" => 1,
                "MiB" => 2,
                "GiB" => 3,
                "TiB" => 4,
                _ => 0
            };
            double bytes = magnitude * Math.Pow(1024, exponent);
            return bytes < long.MaxValue ? (long)bytes : null;
        }

        private static void AddCommonArgs(System.Collections.ObjectModel.Collection<string> args, CoreSettings settings, bool includeFormat)
        {
            if (settings == null) return;

            if (includeFormat)
            {
                if (settings.AudioOnly)
                {
                    args.Add("-f");
                    args.Add("bestaudio/best");
                    args.Add("-x");
                    args.Add("--audio-format");
                    args.Add("mp3");
                }
                else if (!string.IsNullOrWhiteSpace(settings.FormatId))
                {
                    args.Add("-f");
                    args.Add(settings.FormatId + "+bestaudio/best");
                }
                else
                {
                    args.Add("-f");
                    args.Add("bestvideo+bestaudio/best");
                }
            }

            var proxy = settings.ResolveProxy();
            if (proxy.Mode is NetworkProxyMode.Direct or NetworkProxyMode.Custom)
            {
                args.Add("--proxy");
                args.Add(proxy.Address);
            }

            if (!string.IsNullOrWhiteSpace(settings.CookieFile) && File.Exists(settings.CookieFile))
            {
                args.Add("--cookies");
                args.Add(settings.CookieFile);
            }

            if (!string.IsNullOrWhiteSpace(settings.Headers))
            {
                foreach (var h in settings.Headers.Split(new[] { '|', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int colon = h.IndexOf(':');
                    if (colon <= 0) continue;
                    string k = h[..colon].Trim();
                    string v = h[(colon + 1)..].Trim();
                    if (k.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                    args.Add("--add-header");
                    args.Add(k + ": " + v);
                }
            }
        }

        private static string FindFfmpegExe(string explicitPath)
        {
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
                return explicitPath;
            string local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(local))
                return local;
            return "";
        }
    }
}
