using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using KTM3u8Downloader.Engines;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KTM3u8Downloader;

public enum GapPolicy
{
    Conservative,
    SkipGaps,
    ReportOnly
}

public class SalvageRequest
{
    public string TaskDir { get; set; } = "";
    public string WorkDir { get; set; } = "";
    public string SaveName { get; set; } = "";
    public string ExeDir { get; set; } = "";
    public string Headers { get; set; } = "";
    public string Proxy { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 10;
    public bool BinaryMerge { get; set; }
    public GapPolicy Policy { get; set; } = GapPolicy.SkipGaps;
    public Action<string> Progress { get; set; } = _ => { };

    /// <summary>是否额外写出 txt 报告文件，默认关闭。</summary>
    public bool WriteReportFile { get; set; } = false;
}

public class SalvageResult
{
    public bool Success { get; set; }
    public bool ReportOnly { get; set; }
    public string OutputPath { get; set; } = "";
    public string ReportPath { get; set; } = "";
    public int ExpectedCount { get; set; }
    public int DownloadedCount { get; set; }
    public List<int> MissingIndices { get; set; } = new();
    public bool MapAvailable { get; set; }
    public string MapNote { get; set; } = "";
    public double ExpectedDuration { get; set; }
    public double ActualDuration { get; set; }
    public string Message { get; set; } = "";
    public string Error { get; set; } = "";
}

public static class SalvageApi
{
    private sealed class Segment
    {
        public int Index;
        public double Duration;
        public string Uri = "";
    }

    public static SalvageResult Run(SalvageRequest req)
    {
        var r = new SalvageResult();
        var segments = new List<Segment>();
        try
        {
            req.Progress("读取 meta.json ...");
            string metaPath = Path.Combine(req.TaskDir, "meta.json");
            if (!File.Exists(metaPath)) throw new FileNotFoundException("找不到 meta.json", metaPath);

            string mapUrl = "";
            using (var doc = JsonDocument.Parse(File.ReadAllText(metaPath)))
            {
                var info = doc.RootElement.GetProperty("m3u8Info");
                if (info.TryGetProperty("extMAP", out var mapEl))
                    mapUrl = mapEl.GetString() ?? "";
                if (info.TryGetProperty("segments", out var segs))
                {
                    foreach (var part in segs.EnumerateArray())
                        foreach (var seg in part.EnumerateArray())
                        {
                            segments.Add(new Segment
                            {
                                Index = seg.TryGetProperty("index", out var ix) ? ix.GetInt32() : segments.Count,
                                Duration = seg.TryGetProperty("duration", out var du) ? du.GetDouble() : 0,
                                Uri = seg.TryGetProperty("segUri", out var ur) ? ur.GetString() ?? "" : ""
                            });
                        }
                }
            }

            r.ExpectedCount = segments.Count;
            if (segments.Count == 0) throw new Exception("meta.json 中没有分片信息");

            req.Progress("清点已下载片段 ...");
            var local = new Dictionary<int, string>();
            foreach (var dir in Directory.GetDirectories(req.TaskDir, "Part_*"))
                foreach (var f in Directory.GetFiles(dir, "*.ts"))
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (int.TryParse(name, out int idx) && new FileInfo(f).Length > 0)
                        local[idx] = f;
                }

            r.DownloadedCount = local.Count;
            r.MissingIndices = segments.Select(s => s.Index).Where(i => !local.ContainsKey(i)).ToList();

            // MAP 处理：有 extMAP 但本地缺失时尝试补下
            string mapPath = FindMapPath(req.TaskDir);
            r.MapAvailable = !string.IsNullOrEmpty(mapPath) && new FileInfo(mapPath).Length > 0;
            if (!r.MapAvailable && !string.IsNullOrWhiteSpace(mapUrl))
            {
                req.Progress("本地缺少 !MAP.ts，尝试重新下载初始化片段 ...");
                mapPath = Path.Combine(req.TaskDir, "Part_0", "!MAP.ts");
                Directory.CreateDirectory(Path.GetDirectoryName(mapPath));
                string err;
                r.MapAvailable = TryDownload(mapUrl, mapPath, req, out err);
                if (r.MapAvailable) r.MapNote = "已重新下载 !MAP.ts 至 Part_0";
                else { r.MapNote = "补下 MAP 失败: " + err; mapPath = ""; }
            }
            else if (!string.IsNullOrWhiteSpace(mapUrl) && r.MapAvailable)
            {
                r.MapNote = "使用本地已有的 !MAP.ts";
            }
            else
            {
                r.MapNote = "源未声明 EXT-X-MAP（普通 TS 流）";
            }

            if (req.Policy == GapPolicy.ReportOnly)
            {
                r.ReportOnly = true;
                r.Success = true;
                r.Message = BuildReportOnlyMessage(r);
                if (req.WriteReportFile) r.ReportPath = WriteReport(req, r, segments);
                return r;
            }

            // 选择参与合并的分片
            var chosen = new List<Segment>();
            if (req.Policy == GapPolicy.Conservative)
            {
                foreach (var s in segments)
                {
                    if (!local.ContainsKey(s.Index)) break;
                    chosen.Add(s);
                }
                if (chosen.Count == 0)
                    throw new Exception("首个分片就缺失，保守模式无可合并内容；请改用『尽力-跳过缺口』");
            }
            else
            {
                chosen = segments.Where(s => local.ContainsKey(s.Index)).ToList();
            }

            var files = new List<string>();
            if (r.MapAvailable && !string.IsNullOrEmpty(mapPath)) files.Add(mapPath);
            files.AddRange(chosen.Select(s => local[s.Index]));
            r.ExpectedDuration = chosen.Sum(s => s.Duration);

            string stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
            string ext = r.MapAvailable ? "mp4" : "ts";
            string outPath = Path.Combine(req.WorkDir, req.SaveName + "_partial_" + stamp + "." + ext);
            if (File.Exists(outPath)) outPath = Path.Combine(req.WorkDir, req.SaveName + "_partial_" + stamp + "_2." + ext);

            req.Progress("开始合并 " + files.Count + " 个片段 ...");
            string mergeLog;
            bool merged = req.BinaryMerge
                ? BinaryConcat(files, outPath, out mergeLog)
                : FfmpegConcat(req.ExeDir, req.TaskDir, files, outPath, out mergeLog);

            bool fatalLog = !string.IsNullOrWhiteSpace(mergeLog) &&
                (mergeLog.Contains("I/O error") || mergeLog.Contains("Impossible to open") ||
                 mergeLog.Contains("Invalid data found") || mergeLog.Contains("error reading header"));
            if (!merged || fatalLog || !File.Exists(outPath) || new FileInfo(outPath).Length == 0)
                throw new Exception("合并失败: " + mergeLog);

            r.ActualDuration = ProbeDuration(req.ExeDir, outPath);
            r.OutputPath = outPath;
            r.Success = true;
            r.Message = BuildSuccessMessage(r, mergeLog);
            if (req.WriteReportFile) r.ReportPath = WriteReport(req, r, segments, mergeLog);
            return r;
        }
        catch (Exception ex)
        {
            r.Success = false;
            r.Error = ex.Message;
            r.Message = "兜底合并失败: " + ex.Message;
            if (req.WriteReportFile)
            {
                try { r.ReportPath = WriteReport(req, r, segments); } catch { }
            }
            return r;
        }
    }

    private static string BuildReportOnlyMessage(SalvageResult r)
    {
        var sb = new StringBuilder();
        sb.AppendLine("仅检查缺口，未执行合并，也未写出报告文件。");
        sb.AppendLine($"分片: 期望 {r.ExpectedCount}，已下载 {r.DownloadedCount}，缺失 {r.MissingIndices.Count}");
        if (r.MissingIndices.Count > 0)
            sb.AppendLine("缺失索引: " + string.Join(", ", r.MissingIndices.Select(i => i.ToString("D3"))));
        sb.AppendLine("MAP: " + r.MapNote);
        return sb.ToString().TrimEnd();
    }

    private static string BuildSuccessMessage(SalvageResult r, string mergeLog)
    {
        var sb = new StringBuilder();
        sb.AppendLine("已生成部分合并文件:");
        sb.AppendLine(r.OutputPath);
        sb.AppendLine($"分片: {r.DownloadedCount}/{r.ExpectedCount}，缺失 {r.MissingIndices.Count} 片");
        sb.AppendLine($"预估时长: {r.ExpectedDuration:F1}s，实际时长: {(r.ActualDuration > 0 ? r.ActualDuration.ToString("F1") + "s" : "未识别")}");
        if (!r.MapAvailable) sb.AppendLine("警告: 没有初始化片段 !MAP.ts，输出可能不可播放。");
        if (r.MissingIndices.Count > 0) sb.AppendLine("警告: 存在缺口，时间轴可能不连续、音画可能不同步。");
        if (!string.IsNullOrWhiteSpace(mergeLog)) sb.AppendLine("ffmpeg: " + mergeLog.Trim());
        return sb.ToString();
    }

    private static bool TryDownload(string value, string savePath, SalvageRequest req, out string error)
    {
        error = "";
        string temporary = Path.Combine(Path.GetDirectoryName(savePath), $".ktmap-{Guid.NewGuid():N}.downloading");
        try
        {
            var map = HlsMapLocation.Parse(value);
            int seconds = Math.Clamp(req.TimeoutSeconds, 5, 3600);
            var timeout = TimeSpan.FromSeconds(seconds);
            var session = DownloadSession.Shared;
            using var client = DirectHttpEngine.CreateClient(new CoreSettings { Proxy = req.Proxy }, seconds, managedTransfer: true);
            using var result = session.SendAsync(client, new Uri(map.Url), (uri, sameOrigin) =>
            {
                var message = DirectHttpEngine.BuildRequest(HttpMethod.Get, uri, Regex.Replace(req.Headers ?? "", @";\s*(?=[A-Za-z0-9-]+\s*:)", "|"), sameOrigin);
                if (map.End is long end)
                    message.Headers.Range = new RangeHeaderValue(map.Offset, end);
                return message;
            }, timeout, null, CancellationToken.None).GetAwaiter().GetResult();
            var response = result.Message;
            response.EnsureSuccessStatusCode();
            if (map.End is long rangeEnd)
                DirectHttpEngine.ValidateRange(response, map.Offset, rangeEnd, null);
            else if (response.StatusCode != HttpStatusCode.OK)
                throw new InvalidDataException("初始化片段未返回完整内容。");
            else
                DirectHttpEngine.ValidateEncoding(response);

            long? expected = map.Length ?? response.Content.Headers.ContentLength;
            long written = 0;
            using (var input = response.Content.ReadAsStream())
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                var buffer = new byte[32 * 1024];
                int read;
                while ((read = session.ReadAsync(input, buffer, timeout, null, CancellationToken.None)
                    .GetAwaiter().GetResult()) != 0)
                {
                    if (expected.HasValue && read > expected.Value - written)
                        throw new InvalidDataException("初始化片段超出预期长度。");
                    output.Write(buffer, 0, read);
                    written += read;
                }
            }
            if (written == 0 || (expected.HasValue && written != expected.Value))
                throw new InvalidDataException("初始化片段的长度不匹配。");
            File.Move(temporary, savePath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = DownloadMetrics.Summarize(ex);
            return false;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool BinaryConcat(List<string> files, string output, out string log)
    {
        log = "二进制拼接";
        try
        {
            using var fs = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
            foreach (var f in files)
            {
                using var input = new FileStream(f, FileMode.Open, FileAccess.Read);
                input.CopyTo(fs);
            }
            return true;
        }
        catch (Exception ex)
        {
            log = ex.Message;
            return false;
        }
    }

    private static string FindMapPath(string taskDir)
    {
        string inPart = Path.Combine(taskDir, "Part_0", "!MAP.ts");
        if (File.Exists(inPart) && new FileInfo(inPart).Length > 0) return inPart;
        string inRoot = Path.Combine(taskDir, "!MAP.ts");
        if (File.Exists(inRoot) && new FileInfo(inRoot).Length > 0) return inRoot;
        return "";
    }

    private static bool FfmpegConcat(string exeDir, string taskDir, List<string> files, string output, out string log)
    {
        string ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
        if (!File.Exists(ffmpeg)) { log = "找不到 ffmpeg.exe"; return false; }

        // fMP4 分片必须用字节级 concat: 协议；concat 解复用器会逐个探测分片并失败。
        // 路径相对任务目录，与原程序 ffreport 中的写法一致。
        var parts = files.Select(f => Path.GetRelativePath(taskDir, Path.GetFullPath(f)).Replace('\\', '/'));
        string concatUrl = "concat:" + string.Join("|", parts);

        try
        {
            string args = "-hide_banner -loglevel warning -i " + Q(concatUrl) +
                          " -map 0:v? -map 0:a? -map 0:s? -c copy -bsf:a aac_adtstoasc -y " + Q(output);
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = args,
                WorkingDirectory = taskDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            using var p = Process.Start(psi);
            string err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            log = string.IsNullOrWhiteSpace(err) ? "exit " + p.ExitCode : err;
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            log = ex.Message;
            return false;
        }
    }

    private static double ProbeDuration(string exeDir, string file)
    {
        try
        {
            string ffmpeg = Path.Combine(exeDir, "ffmpeg.exe");
            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = "-hide_banner -i " + Q(file),
                WorkingDirectory = exeDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            string err = p.StandardError.ReadToEnd();
            var m = Regex.Match(err, @"Duration:\s*(\d+):(\d+):([\d.]+)");
            if (!m.Success) return 0;
            return int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 +
                   double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private static string WriteReport(SalvageRequest req, SalvageResult r, List<Segment> chosen, string mergeLog = "")
    {
        try
        {
            string report = Path.Combine(req.WorkDir, req.SaveName + "_salvage_report_" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".txt");
            var sb = new StringBuilder();
            sb.AppendLine("m3u8 兜底合并报告");
            sb.AppendLine("生成时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("任务目录: " + req.TaskDir);
            sb.AppendLine("缺口策略: " + req.Policy);
            sb.AppendLine($"分片: 期望 {r.ExpectedCount}, 已下载 {r.DownloadedCount}, 缺失 {r.MissingIndices.Count}");
            sb.AppendLine("MAP: " + r.MapNote);
            sb.AppendLine($"预估时长: {r.ExpectedDuration:F1}s, 实际时长: {r.ActualDuration:F1}s");
            sb.AppendLine("结果: " + r.Message);
            if (!string.IsNullOrEmpty(r.OutputPath)) sb.AppendLine("输出: " + r.OutputPath);
            if (r.MissingIndices.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("缺失分片:");
                foreach (int i in r.MissingIndices)
                {
                    var seg = chosen.FirstOrDefault(s => s.Index == i);
                    sb.AppendLine($"  {i:D3}  时长={seg?.Duration:F3}s  URL={seg?.Uri}");
                }
            }
            if (!string.IsNullOrWhiteSpace(mergeLog))
            {
                sb.AppendLine();
                sb.AppendLine("合并日志尾部:");
                string tail = mergeLog.Length > 2000 ? mergeLog.Substring(mergeLog.Length - 2000) : mergeLog;
                sb.AppendLine(tail);
            }
            File.WriteAllText(report, sb.ToString(), new UTF8Encoding(false));
            return report;
        }
        catch
        {
            return "";
        }
    }

    private static string Q(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";
}
