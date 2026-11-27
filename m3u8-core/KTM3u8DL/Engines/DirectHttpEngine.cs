using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace KTM3u8Downloader.Engines
{
    internal static class DirectHttpEngine
    {
        private const long MultiThreadThreshold = 2 * 1024 * 1024; // 2 MB 以上开启分块并发

        public static ProbeResult Probe(string url, CoreSettings settings, CancellationToken ct)
        {
            var res = new ProbeResult { EngineDetected = "DirectHttp", IsVod = true };
            try
            {
                using var client = CreateClient(settings, timeoutSeconds: 15);
                var info = ProbeRemoteAsync(client, url, settings.Headers, ct).GetAwaiter().GetResult();
                res.Success = true;
                res.FileSize = info.Length;
                res.Title = info.FileName;
                res.SegmentCount = info.SupportRange && info.Length > MultiThreadThreshold ? 8 : 1;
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
            string workDir = string.IsNullOrWhiteSpace(settings.WorkDir) ? AppPaths.DefaultDownloadsDir : settings.WorkDir;
            Directory.CreateDirectory(workDir);

            try
            {
                int timeout = int.TryParse(settings.TimeOut, out int t) && t > 0 ? t : 30;
                int maxThreads = int.TryParse(settings.MaxThreads, out int m) && m > 0 ? Math.Clamp(m, 1, 16) : 8;
                int threads = Math.Min(8, maxThreads);

                using var client = CreateClient(settings, Math.Max(30, timeout));
                logSink?.Invoke($"[直链引擎] 开始探测文件信息: {url}", 1);

                var remote = ProbeRemoteAsync(client, url, settings.Headers, ct).GetAwaiter().GetResult();
                string ext = GuessExtension(url, remote.FileName, remote.ContentType);
                string baseFile = string.IsNullOrWhiteSpace(saveName)
                    ? (!string.IsNullOrWhiteSpace(remote.FileName) ? Path.GetFileNameWithoutExtension(remote.FileName) : "video_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"))
                    : saveName;
                foreach (char c in Path.GetInvalidFileNameChars()) baseFile = baseFile.Replace(c, '_');

                string outPath = Path.Combine(workDir, baseFile + ext);
                if (File.Exists(outPath))
                    outPath = Path.Combine(workDir, baseFile + "_" + DateTime.Now.ToString("HHmmss") + ext);

                logSink?.Invoke($"[直链引擎] 目标文件: {outPath}，大小: {(remote.Length > 0 ? Global.FormatFileSize(remote.Length) : "未知")}，分块并发: {(remote.SupportRange && remote.Length > MultiThreadThreshold ? threads : 1)}", 1);

                if (remote.SupportRange && remote.Length > MultiThreadThreshold && threads > 1)
                {
                    DownloadChunkedAsync(client, url, settings.Headers, outPath, remote.Length, threads, taskId, progress, ct, logSink)
                        .GetAwaiter().GetResult();
                }
                else
                {
                    DownloadSingleAsync(client, url, settings.Headers, outPath, remote.Length, taskId, progress, ct)
                        .GetAwaiter().GetResult();
                }

                logSink?.Invoke($"[直链引擎] 下载完成: {outPath}", 1);
                return new CoreResult
                {
                    Success = true,
                    ExitCode = 0,
                    TaskId = taskId,
                    OutputPath = outPath,
                    EngineUsed = "DirectHttp",
                    Settings = settings
                };
            }
            catch (OperationCanceledException)
            {
                return new CoreResult
                {
                    Success = false,
                    ExitCode = -2,
                    Canceled = true,
                    TaskId = taskId,
                    EngineUsed = "DirectHttp",
                    Message = "用户已取消",
                    Settings = settings
                };
            }
            catch (Exception ex)
            {
                logSink?.Invoke($"[直链引擎] 错误: {ex.Message}", 2);
                return new CoreResult
                {
                    Success = false,
                    ExitCode = -1,
                    TaskId = taskId,
                    EngineUsed = "DirectHttp",
                    Message = ex.Message,
                    Settings = settings
                };
            }
        }

        private sealed class RemoteInfo
        {
            public long Length;
            public bool SupportRange;
            public string FileName = "";
            public string ContentType = "";
        }

        private static async Task<RemoteInfo> ProbeRemoteAsync(HttpClient client, string url, string headers, CancellationToken ct)
        {
            var info = new RemoteInfo();
            using var headReq = BuildRequest(HttpMethod.Head, url, headers);
            try
            {
                using var resp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.IsSuccessStatusCode)
                {
                    info.Length = resp.Content.Headers.ContentLength ?? -1;
                    info.SupportRange = resp.Headers.AcceptRanges.Any(r => r.Equals("bytes", StringComparison.OrdinalIgnoreCase));
                    info.ContentType = resp.Content.Headers.ContentType?.MediaType ?? "";
                    info.FileName = resp.Content.Headers.ContentDisposition?.FileNameStar
                        ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "";
                    if (info.Length > 0) return info;
                }
            }
            catch { }

            // 降级用 Range: bytes=0-0 探测
            using var getReq = BuildRequest(HttpMethod.Get, url, headers);
            getReq.Headers.Range = new RangeHeaderValue(0, 0);
            using var getResp = await client.SendAsync(getReq, HttpCompletionOption.ResponseHeadersRead, ct);
            getResp.EnsureSuccessStatusCode();

            info.ContentType = getResp.Content.Headers.ContentType?.MediaType ?? "";
            info.FileName = getResp.Content.Headers.ContentDisposition?.FileNameStar
                ?? getResp.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "";

            if (getResp.StatusCode == HttpStatusCode.PartialContent && getResp.Content.Headers.ContentRange?.Length is long totalLen)
            {
                info.Length = totalLen;
                info.SupportRange = true;
            }
            else
            {
                info.Length = getResp.Content.Headers.ContentLength ?? -1;
                info.SupportRange = false;
            }
            return info;
        }

        private static async Task DownloadSingleAsync(
            HttpClient client, string url, string headers, string outPath, long totalBytes,
            string taskId, IProgress<CoreProgress> progress, CancellationToken ct)
        {
            string tmpPath = outPath + ".downloading";
            try
            {
                using var req = BuildRequest(HttpMethod.Get, url, headers);
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                if (totalBytes <= 0) totalBytes = resp.Content.Headers.ContentLength ?? -1;

                using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                using var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                var buffer = new byte[81920];
                long downloaded = 0;
                long lastBytes = 0;
                var sw = Stopwatch.StartNew();
                long lastTick = 0;

                int read;
                while ((read = await netStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                {
                    await fs.WriteAsync(buffer, 0, read, ct);
                    downloaded += read;

                    long ms = sw.ElapsedMilliseconds;
                    if (ms - lastTick >= 300)
                    {
                        double dt = (ms - lastTick) / 1000.0;
                        double speedBps = (downloaded - lastBytes) / Math.Max(0.1, dt);
                        lastTick = ms;
                        lastBytes = downloaded;

                        double pct = totalBytes > 0 ? downloaded * 100.0 / totalBytes : 0;
                        progress?.Report(new CoreProgress
                        {
                            TaskId = taskId,
                            Percent = pct,
                            BytesDownloaded = downloaded,
                            TotalBytes = totalBytes,
                            Downloaded = (int)(downloaded / 1024),
                            Total = totalBytes > 0 ? (int)(totalBytes / 1024) : 0,
                            Speed = $"{Global.FormatFileSize(speedBps)}/s"
                        });
                    }
                }
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }

            if (File.Exists(outPath)) File.Delete(outPath);
            File.Move(tmpPath, outPath);
        }

        private static async Task DownloadChunkedAsync(
            HttpClient client, string url, string headers, string outPath, long totalBytes, int threads,
            string taskId, IProgress<CoreProgress> progress, CancellationToken ct, Action<string, int> logSink)
        {
            string tempDir = outPath + ".parts";
            Directory.CreateDirectory(tempDir);

            try
            {
                long chunkSize = totalBytes / threads;
                long totalDownloaded = 0;
                var sw = Stopwatch.StartNew();

                using var reportTimer = new System.Timers.Timer(350) { AutoReset = true };
                long lastReportedBytes = 0;
                long lastMs = 0;
                reportTimer.Elapsed += (_, _) =>
                {
                    long cur = Interlocked.Read(ref totalDownloaded);
                    long ms = sw.ElapsedMilliseconds;
                    double dt = Math.Max(0.1, (ms - lastMs) / 1000.0);
                    double speedBps = (cur - lastReportedBytes) / dt;
                    lastReportedBytes = cur;
                    lastMs = ms;

                    progress?.Report(new CoreProgress
                    {
                        TaskId = taskId,
                        Percent = Math.Clamp(cur * 100.0 / totalBytes, 0, 100),
                        BytesDownloaded = cur,
                        TotalBytes = totalBytes,
                        Downloaded = (int)(cur / 1024),
                        Total = (int)(totalBytes / 1024),
                        Speed = $"{Global.FormatFileSize(Math.Max(0, speedBps))}/s"
                    });
                };
                reportTimer.Start();

                var tasks = new List<Task>();
                for (int i = 0; i < threads; i++)
                {
                    int idx = i;
                    long start = idx * chunkSize;
                    long end = (idx == threads - 1) ? totalBytes - 1 : (start + chunkSize - 1);
                    string partFile = Path.Combine(tempDir, $"part_{idx}.bin");

                    tasks.Add(Task.Run(async () =>
                    {
                        using var req = BuildRequest(HttpMethod.Get, url, headers);
                        req.Headers.Range = new RangeHeaderValue(start, end);
                        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                        resp.EnsureSuccessStatusCode();

                        using var netStream = await resp.Content.ReadAsStreamAsync(ct);
                        using var fs = new FileStream(partFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
                        var buf = new byte[81920];
                        int r;
                        while ((r = await netStream.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                        {
                            await fs.WriteAsync(buf, 0, r, ct);
                            Interlocked.Add(ref totalDownloaded, r);
                        }
                    }, ct));
                }

                await Task.WhenAll(tasks);
                reportTimer.Stop();

                logSink?.Invoke($"[直链引擎] 分块下载完成，正在合并为 {Path.GetFileName(outPath)} ...", 1);
                using (var outFs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 131072))
                {
                    for (int i = 0; i < threads; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        string partFile = Path.Combine(tempDir, $"part_{i}.bin");
                        using var inFs = new FileStream(partFile, FileMode.Open, FileAccess.Read, FileShare.Read, 131072);
                        await inFs.CopyToAsync(outFs, 131072, ct);
                    }
                }
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        internal static HttpClient CreateClient(CoreSettings settings, int timeoutSeconds)
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
            };
            if (settings.NoProxy)
            {
                handler.UseProxy = false;
            }
            else if (!string.IsNullOrWhiteSpace(settings.Proxy))
            {
                handler.Proxy = new WebProxy(settings.Proxy);
                handler.UseProxy = true;
            }
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        }

        private static HttpRequestMessage BuildRequest(HttpMethod method, string url, string headers)
        {
            var req = new HttpRequestMessage(method, url);
            bool hasUa = false;
            if (!string.IsNullOrWhiteSpace(headers))
            {
                foreach (var item in headers.Split(new[] { '|', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int colon = item.IndexOf(':');
                    if (colon <= 0) continue;
                    string k = item[..colon].Trim();
                    string v = item[(colon + 1)..].Trim();
                    if (k.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    if (k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) hasUa = true;
                    req.Headers.TryAddWithoutValidation(k, v);
                }
            }
            if (!hasUa)
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/130.0.0.0 Safari/537.36");
            return req;
        }

        private static string GuessExtension(string url, string dispositionName, string contentType)
        {
            string ext = Path.GetExtension(dispositionName);
            if (!string.IsNullOrWhiteSpace(ext) && ext.Length <= 6) return ext;

            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                ext = Path.GetExtension(uri.AbsolutePath);
                if (!string.IsNullOrWhiteSpace(ext) && ext.Length <= 6) return ext;
            }

            if (!string.IsNullOrWhiteSpace(contentType))
            {
                if (contentType.Contains("mp4")) return ".mp4";
                if (contentType.Contains("flv")) return ".flv";
                if (contentType.Contains("webm")) return ".webm";
                if (contentType.Contains("matroska")) return ".mkv";
                if (contentType.Contains("mpeg") || contentType.Contains("mp3")) return ".mp3";
                if (contentType.Contains("aac")) return ".aac";
            }
            return ".mp4";
        }
    }
}
