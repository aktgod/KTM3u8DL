using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace KTM3u8Downloader.Engines
{
    internal static class DirectHttpEngine
    {
        private const long MultiThreadThreshold = 2 * 1024 * 1024;
        private const int BufferSize = 64 * 1024;
        private const string CooldownStage = "RateLimitCooldown";
        private static DownloadSession Session => DownloadSession.Shared;

        public static ProbeResult Probe(string url, CoreSettings settings, CancellationToken ct)
        {
            var result = new ProbeResult { EngineDetected = "DirectHttp", IsVod = true };
            try
            {
                using var client = CreateClient(settings, 15, managedTransfer: true, useCookies: false);
                var uri = new Uri(url.Trim());
                var auth = new RequestAuth(settings);
                var remote = ProbeRemoteAsync(client, uri, auth, TimeSpan.FromSeconds(15), null, ct)
                    .GetAwaiter().GetResult();
                result.Success = true;
                result.FileSize = remote.Length;
                result.Title = ChooseFileName(uri, remote, "", settings.PreserveOriginalFileName);
                result.SegmentCount = remote.SupportRange && remote.Length > MultiThreadThreshold
                    ? GetConcurrency(settings) : 1;
            }
            catch (Exception ex)
            {
                result.Error = ex is HttpRequestException or TimeoutException ? DownloadMetrics.Summarize(ex) : ex.Message;
            }
            return result;
        }

        public static CoreResult Download(string url, CoreSettings settings, string saveName,
            IProgress<CoreProgress> progress, CancellationToken ct, Action<string, int> logSink) =>
            DownloadAsync(url, settings, saveName, progress, ct, logSink).GetAwaiter().GetResult();

        private static int GetConcurrency(CoreSettings settings)
        {
            if (settings.DirectHttpMaxConcurrency is int configured)
                return Math.Clamp(configured, 1, 32);
            return int.TryParse(settings.MaxThreads, out int legacy) && legacy > 0 ? Math.Min(8, legacy) : 8;
        }

        private static async Task<CoreResult> DownloadAsync(string url, CoreSettings settings, string saveName,
            IProgress<CoreProgress> progress, CancellationToken ct, Action<string, int> logSink)
        {
            bool stableId = !string.IsNullOrWhiteSpace(settings.TaskId);
            string taskId = stableId ? settings.TaskId : Guid.NewGuid().ToString("N");
            bool keepPartial = stableId && settings.KeepPartialOnCancelOrFailure;
            bool protectCheckpoint = false;
            int concurrency = GetConcurrency(settings);
            var metrics = new DownloadMetrics("DirectHttp", concurrency);
            var result = new CoreResult { TaskId = taskId, EngineUsed = "DirectHttp", Settings = settings, ExitCode = -1 };
            long total = -1;
            string stage = "Probing";
            int singleStream = 0;
            string fileName = "";
            DirectHttpCheckpoint.Paths paths = null;
            SafeFileHandle lease = null;
            using var stopReporting = new CancellationTokenSource();

            void Report()
            {
                if (progress == null)
                    return;
                long length = Interlocked.Read(ref total);
                var snapshot = metrics.Apply(new CoreProgress
                {
                    TaskId = taskId,
                    Stage = metrics.IsWaitingForCooldown ? CooldownStage : Volatile.Read(ref stage),
                    FileName = Volatile.Read(ref fileName),
                    TotalBytes = length
                });
                if (Volatile.Read(ref singleStream) != 0)
                    snapshot.EffectiveConcurrency = 1;
                snapshot.Downloaded = (int)Math.Min(int.MaxValue, snapshot.BytesDownloaded / 1024);
                snapshot.Total = (int)Math.Clamp(length / 1024, 0, int.MaxValue);
                snapshot.Percent = snapshot.Stage == "Completed" ? 100 : length > 0
                    ? Math.Clamp(snapshot.BytesDownloaded * 100.0 / length, 0, 100) : 0;
                snapshot.Speed = $"{Global.FormatFileSize(snapshot.BytesPerSecond.GetValueOrDefault())}/s";
                progress.Report(snapshot);
            }

            Task reporter = progress == null ? Task.CompletedTask : ReportPeriodicallyAsync(Report, stopReporting.Token);
            try
            {
                paths = new DirectHttpCheckpoint.Paths(settings.WorkDir, taskId);
                Disk(() => Directory.CreateDirectory(paths.DirectoryPath));
                lease = LockTask(paths);
                var previous = paths.Load();
                protectCheckpoint = settings.RequireExistingCheckpointMatch && previous != null;
                ct.ThrowIfCancellationRequested();
                int seconds = int.TryParse(settings.TimeOut, out int configured) && configured > 0
                    ? Math.Min(configured, 3600) : 30;
                var timeout = TimeSpan.FromSeconds(seconds);
                int retries = int.TryParse(settings.RetryCount, out int count) ? Math.Clamp(count, 0, 15) : 3;
                if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                {
                    if (protectCheckpoint)
                        throw new CheckpointMismatchException("新链接不是有效的 HTTP(S) 直链");
                    throw new ArgumentException("请输入有效的 HTTP(S) 直链。");
                }
                string source = DirectHttpCheckpoint.ResourceKey(uri);
                var auth = new RequestAuth(settings);
                using var client = CreateClient(settings, seconds, managedTransfer: true, useCookies: false);
                bool downloaded = false;
                for (int probeAttempt = 0; ; probeAttempt++)
                {
                    RemoteInfo remote;
                    try
                    {
                        remote = await ProbeForDownloadAsync(client, uri, auth, timeout, retries, metrics, ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (protectCheckpoint && ex is (InvalidDataException or HtmlResponseException))
                    {
                        throw new CheckpointMismatchException("新链接的响应无法验证原断点资源");
                    }
                    Interlocked.Exchange(ref total, remote.Length);
                    if (protectCheckpoint && remote.RangeFailureStatus is int status && status >= 500)
                        throw new HttpRequestException(null, null, (HttpStatusCode)status);
                    bool reuse = previous != null && remote.Matches(previous, source);
                    if (!reuse)
                    {
                        if (protectCheckpoint)
                            throw new CheckpointMismatchException(remote.DescribeMismatch(previous, source), remote.RangeFailureStatus);
                        if (previous != null)
                            logSink?.Invoke("[直链引擎] 无法确认原区间仍然有效，重新下载文件。", 1);
                        Disk(paths.Reset);
                    }

                    Volatile.Write(ref fileName, reuse && string.IsNullOrWhiteSpace(saveName) &&
                        settings.PreserveOriginalFileName && CleanFileName(previous.FileName) == previous.FileName
                        ? previous.FileName : ChooseFileName(uri, remote, saveName, settings.PreserveOriginalFileName));
                    Volatile.Write(ref stage, "Downloading");
                    Report();
                    if (!remote.SupportRange || (remote.Length <= MultiThreadThreshold && !reuse))
                        break;

                    try
                    {
                        downloaded = await DownloadRangesAsync(client, uri, auth, remote, paths,
                            reuse ? previous : null, source, fileName, keepPartial || protectCheckpoint, protectCheckpoint,
                            concurrency, retries, timeout,
                            metrics, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (protectCheckpoint &&
                        ex is (ResourceChangedException or HtmlResponseException))
                    {
                        throw new CheckpointMismatchException("续传请求无法确认仍为原断点资源",
                            (ex as ResourceChangedException)?.Status);
                    }
                    catch (ResourceChangedException)
                    {
                        Disk(paths.Reset);
                        if (probeAttempt != 0)
                            throw;
                        previous = null;
                        metrics.ResetConfirmed();
                        logSink?.Invoke("[直链引擎] 下载期间源文件版本发生变化，重新探测并下载。", 1);
                        continue;
                    }

                    if (!downloaded)
                    {
                        if (protectCheckpoint)
                            throw new CheckpointMismatchException("续传请求的服务器忽略了字节范围");
                        logSink?.Invoke("[直链引擎] 服务端忽略字节范围，改用单流下载。", 1);
                        Disk(paths.Reset);
                    }
                    break;
                }

                if (!downloaded)
                {
                    Volatile.Write(ref singleStream, 1);
                    await DownloadSingleAsync(client, uri, auth, paths, timeout, retries, metrics, ct,
                        length => Interlocked.Exchange(ref total, length)).ConfigureAwait(false);
                }
                Volatile.Write(ref stage, "Verifying");
                long size = Disk(() => new FileInfo(paths.Part).Length);
                if (size != Interlocked.Read(ref total) || size != metrics.ConfirmedBytes)
                    throw new InvalidDataException("文件长度校验失败。");
                ct.ThrowIfCancellationRequested();
                result.OutputPath = Publish(paths.Part, Path.Combine(paths.DirectoryPath, fileName));
                result.Success = true;
                result.ExitCode = 0;
                Volatile.Write(ref fileName, Path.GetFileName(result.OutputPath));
                Volatile.Write(ref stage, "Completed");
                logSink?.Invoke($"[直链引擎] 下载完成: {result.OutputPath}", 1);
            }
            catch (Exception) when (!result.Success && ct.IsCancellationRequested)
            {
                result.Canceled = true;
                result.ExitCode = -2;
                result.FailureKind = CoreFailureKind.Canceled;
                result.Message = "用户已取消";
                Volatile.Write(ref stage, "Canceled");
            }
            catch (Exception ex)
            {
                result.HttpStatusCode = ex switch
                {
                    HttpRequestException { StatusCode: { } status } => (int)status,
                    CheckpointMismatchException mismatch => mismatch.Status,
                    ResourceChangedException changed => changed.Status,
                    _ => null
                };
                result.FailureKind = ClassifyFailure(ex, result.HttpStatusCode);
                result.IsDiskFullError = result.FailureKind == CoreFailureKind.DiskOrIo;
                metrics.Error(ex);
                result.Message = ex is HttpRequestException or TimeoutException
                    ? DownloadMetrics.Summarize(ex) : ex.Message;
                logSink?.Invoke($"[直链引擎] 错误: {result.Message}", 2);
                Volatile.Write(ref stage, "Failed");
            }
            finally
            {
                stopReporting.Cancel();
                if (lease != null)
                {
                    using (lease)
                    {
                        var checkpoint = !result.Success && (keepPartial || protectCheckpoint) ? paths.Load() : null;
                        if (checkpoint != null)
                            SetRecoveryInfo(result, paths, checkpoint);
                        else if (result.Success || !protectCheckpoint)
                        {
                            try { paths.Reset(); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                logSink?.Invoke("[直链引擎] 无法清理部分下载文件。", 2);
                            }
                        }
                    }
                }
                else if (paths != null && (keepPartial || settings.RequireExistingCheckpointMatch) &&
                    paths.Load() is { } checkpoint)
                {
                    SetRecoveryInfo(result, paths, checkpoint);
                }
                await reporter.ConfigureAwait(false);
                Report();
            }
            return result;
        }

        internal static void SetRecoveryInfo(CoreResult result, DirectHttpCheckpoint.Paths paths, DirectHttpCheckpoint checkpoint)
        {
            var info = checkpoint.GetInfo();
            result.CanResume = true;
            result.ResumableStatePath = paths.State;
            result.ResumableBytes = info.DownloadedBytes;
            result.ResumableTotalBytes = info.TotalBytes;
        }

        private static CoreFailureKind ClassifyFailure(Exception error, int? status) => (error, status) switch
        {
            (CheckpointMismatchException, _) => CoreFailureKind.ResourceMismatch,
            (LocalDiskException, _) => CoreFailureKind.DiskOrIo,
            (_, 401 or 403 or 410) => CoreFailureKind.AuthOrExpired,
            (_, 429) => CoreFailureKind.RateLimited,
            (_, 408 or >= 500) => CoreFailureKind.Network,
            (HttpRequestException, null) or (HttpIOException, _) or (EndOfStreamException, _) or (TimeoutException, _) or
                (System.Net.Sockets.SocketException, _) => CoreFailureKind.Network,
            _ => CoreFailureKind.Unknown
        };

        private static async Task ReportPeriodicallyAsync(Action report, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    report();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        private static string Publish(string temporaryFile, string output)
        {
            for (int suffix = 0; ; suffix++)
            {
                string candidate = suffix == 0 ? output : Path.Combine(Path.GetDirectoryName(output),
                    $"{Path.GetFileNameWithoutExtension(output)}_{suffix}{Path.GetExtension(output)}");
                try
                {
                    File.Move(temporaryFile, candidate);
                    return candidate;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    if (EngineRouter.IsVolume(output) ||
                        Path.GetExtension(output).ToLowerInvariant() is ".zip" or ".rar" or ".7z")
                        throw new InvalidDataException("目标分卷已存在。请为整组分卷选择其他目录，或处理同名文件后重试。");
                }
                catch (Exception ex) when (IsLocalIo(ex)) { throw new LocalDiskException(ex); }
            }
        }

        private sealed class RemoteInfo
        {
            public long Length = -1;
            public bool SupportRange;
            public string FileName = "";
            public string ContentType = "";
            public EntityTagHeaderValue ETag;
            public DateTimeOffset? LastModified;
            public string Target;
            public Uri FinalUri;
            public int? RangeFailureStatus;

            public bool Matches(DirectHttpCheckpoint state, string source) =>
                SupportRange && Length == state.Length && source == state.Source && Target == state.Target && MatchesValidator(state);

            private bool MatchesValidator(DirectHttpCheckpoint state) =>
                (state.ETag != null ? state.ETag == ETag?.ToString() : ETag == null && state.LastModified == LastModified);

            public string DescribeMismatch(DirectHttpCheckpoint state, string source)
            {
                if (Length >= 0 && Length != state.Length)
                    return "新链接文件大小与原断点不一致";
                if (!SupportRange)
                    return "新链接的服务器不支持可验证的字节范围";
                if (source != state.Source || Target != state.Target)
                    return "新链接的来源或最终下载地址与原断点不一致";
                if (ETag == null && !LastModified.HasValue)
                    return "新链接缺少可验证的资源标识";
                return "新链接的文件版本标识与原断点不一致";
            }
        }

        private sealed class CheckpointMismatchException(string reason, int? status = null) :
            IOException($"{reason}，已保留原有断点。")
        {
            public int? Status { get; } = status;
        }

        private sealed class ResourceChangedException(int? status = null) : IOException("下载期间源文件版本发生变化。")
        {
            public int? Status { get; } = status;
        }
        private sealed class RangeIgnoredException : Exception { }
        private sealed class HtmlResponseException() : IOException("响应是 HTML 页面，疑似需要登录、触发限流或防盗链。") { }
        private sealed class LocalDiskException(Exception cause = null) :
            IOException("目标磁盘空间不足或无法写入，请检查剩余空间、目录权限和文件占用。", cause) { }

        private sealed class RequestAuth(CoreSettings settings)
        {
            private readonly DirectHttpCookies cookies = new(settings.CookieFile);

            public HttpRequestMessage Create(HttpMethod method, Uri target, bool sameOrigin)
            {
                var request = BuildRequest(method, target, settings.Headers, sameOrigin);
                request.Headers.Remove("If-Unmodified-Since");
                if (!request.Headers.Contains("Cookie") && cookies.GetHeader(target) is { Length: > 0 } cookie)
                    request.Headers.TryAddWithoutValidation("Cookie", cookie);
                return request;
            }
        }

        internal static EngineKind? PeekEngine(Uri uri, CoreSettings settings, bool numericVolume, CancellationToken ct,
            IProgress<CoreProgress> progress = null)
        {
            try
            {
                var metrics = progress == null ? null : new DownloadMetrics("DirectHttp", 1,
                    onCooldown: () => progress.Report(new CoreProgress
                    {
                        TaskId = settings.TaskId, Stage = CooldownStage, Engine = "DirectHttp", ActiveRequests = 0
                    }));
                using var client = CreateClient(settings, 4, managedTransfer: true, useCookies: false);
                return PeekEngineAsync(client, uri, new RequestAuth(settings), numericVolume, metrics, ct)
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException or OperationCanceledException)
            {
                return null;
            }
        }

        private static async Task<EngineKind?> PeekEngineAsync(HttpClient client, Uri uri, RequestAuth auth,
            bool numericVolume, DownloadMetrics metrics, CancellationToken ct)
        {
            var timeout = TimeSpan.FromSeconds(4);
            using (var head = await TryHeadAsync(client, uri, auth, timeout, metrics, ct).ConfigureAwait(false))
            {
                if (!numericVolume && head != null && Classify(head.Message, false) is EngineKind engine)
                    return engine;
            }
            using var range = await ProbeRangeAsync(client, uri, auth, timeout, metrics, ct).ConfigureAwait(false);
            if (range.Message.StatusCode == HttpStatusCode.TooManyRequests && range.Message.Headers.RetryAfter != null)
                return EngineKind.DirectHttp;
            return Classify(range.Message, numericVolume);
        }

        private static EngineKind? Classify(HttpResponseMessage response, bool numericVolume)
        {
            if (!response.IsSuccessStatusCode)
                return null;
            var headers = response.Content.Headers;
            string type = headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            if (type.Contains("mpegurl") || type.Contains("dash+xml"))
                return EngineKind.HlsDash;
            if (IsHtml(type))
                return null;
            if (headers.ContentDisposition?.DispositionType.Equals("attachment", StringComparison.OrdinalIgnoreCase) == true ||
                type.StartsWith("video/") || type.StartsWith("audio/") || type.StartsWith("application/vnd.") ||
                type is "application/zip" or "application/x-7z-compressed" or "application/x-rar-compressed" or
                    "application/gzip" or "application/x-gzip" or "application/x-tar" or "application/x-bzip2" or
                    "application/x-xz" or "application/zstd" or "application/octet-stream" or
                    "application/x-msdownload" or "application/x-iso9660-image" ||
                (numericVolume && type.Length != 0))
                return EngineKind.DirectHttp;
            return null;
        }

        private static async Task<DownloadSession.Response> TryHeadAsync(HttpClient client, Uri uri, RequestAuth auth,
            TimeSpan timeout, DownloadMetrics metrics, CancellationToken ct)
        {
            try
            {
                return await Session.SendAsync(client, uri, (target, sameOrigin) => auth.Create(HttpMethod.Head, target, sameOrigin),
                    timeout, metrics, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException) { return null; }
        }

        private static Task<DownloadSession.Response> ProbeRangeAsync(HttpClient client, Uri uri, RequestAuth auth,
            TimeSpan timeout, DownloadMetrics metrics, CancellationToken ct) =>
            Session.SendAsync(client, uri, (target, sameOrigin) =>
            {
                var request = auth.Create(HttpMethod.Get, target, sameOrigin);
                request.Headers.Range = new RangeHeaderValue(0, 0);
                return request;
            }, timeout, metrics, ct);

        private static async Task<RemoteInfo> ProbeRemoteAsync(HttpClient client, Uri uri, RequestAuth auth,
            TimeSpan timeout, DownloadMetrics metrics, CancellationToken ct)
        {
            var info = new RemoteInfo();
            using (var head = await TryHeadAsync(client, uri, auth, timeout, metrics, ct).ConfigureAwait(false))
            {
                if (head?.Message.IsSuccessStatusCode == true)
                {
                    SetMetadata(info, head.Message);
                    info.Length = head.Message.Content.Headers.ContentLength ?? -1;
                }
            }

            using var range = await ProbeRangeAsync(client, uri, auth, timeout, metrics, ct).ConfigureAwait(false);
            var response = range.Message;
            var contentRange = response.Content.Headers.ContentRange;
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && contentRange?.Length == 0)
            {
                info.Length = 0;
                info.RangeFailureStatus = (int)response.StatusCode;
                return info;
            }
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed
                or HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.NotImplemented)
            {
                RejectHtml(info.ContentType);
                info.RangeFailureStatus = (int)response.StatusCode;
                return info;
            }
            response.EnsureSuccessStatusCode();
            RejectHtml(response.Content.Headers.ContentType?.MediaType);
            SetMetadata(info, response);
            info.Target = DirectHttpCheckpoint.ResourceKey(range.TargetUri);
            info.FinalUri = range.TargetUri;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (contentRange?.Length is not long length || length < 1)
                    throw new InvalidDataException("Range 探测缺少文件总长度。");
                ValidateRange(response, 0, 0, length);
                info.Length = length;
                info.SupportRange = true;
                info.ETag = response.Headers.ETag is { IsWeak: false } tag && tag != EntityTagHeaderValue.Any ? tag : null;
                info.LastModified = response.Content.Headers.LastModified;
            }
            else
                info.Length = response.Content.Headers.ContentLength ?? -1;
            return info;
        }

        private static async Task<RemoteInfo> ProbeForDownloadAsync(HttpClient client, Uri uri, RequestAuth auth,
            TimeSpan timeout, int retries, DownloadMetrics metrics, CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return await ProbeRemoteAsync(client, uri, auth, timeout, metrics, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < retries && IsRetryable(ex))
                {
                    metrics.Error(ex);
                    await RetryDelayAsync(attempt + 1, ct).ConfigureAwait(false);
                }
            }
        }

        private static void SetMetadata(RemoteInfo info, HttpResponseMessage response)
        {
            var headers = response.Content.Headers;
            info.ContentType = headers.ContentType?.MediaType ?? info.ContentType;
            info.FileName = headers.ContentDisposition?.FileNameStar ??
                headers.ContentDisposition?.FileName?.Trim('"') ?? info.FileName;
        }

        private static bool IsHtml(string type) =>
            string.Equals(type, "text/html", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase);

        private static void RejectHtml(string type)
        {
            if (IsHtml(type))
                throw new HtmlResponseException();
        }

        internal static void ValidateRange(HttpResponseMessage response, long start, long end, long? length)
        {
            var range = response.Content.Headers.ContentRange;
            long count = checked(end - start + 1);
            if (response.StatusCode != HttpStatusCode.PartialContent || range == null ||
                !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) ||
                range.From != start || range.To != end || range.Length is not long total || total <= end ||
                (length.HasValue && total != length.Value) ||
                (response.Content.Headers.ContentLength is long declared && declared != count))
                throw new InvalidDataException("HTTP 分块响应的字节范围或长度不匹配。");
            ValidateEncoding(response);
        }

        internal static void ValidateEncoding(HttpResponseMessage response)
        {
            if (response.Content.Headers.ContentEncoding.Any(value =>
                !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("下载响应采用了不支持的内容编码。");
        }

        private static async Task<bool> DownloadRangesAsync(HttpClient client, Uri uri, RequestAuth auth,
            RemoteInfo remote, DirectHttpCheckpoint.Paths paths, DirectHttpCheckpoint previous, string source,
            string fileName, bool keepPartial, bool protectCheckpoint, int concurrency, int retries, TimeSpan timeout,
            DownloadMetrics metrics, CancellationToken ct)
        {
            long length = remote.Length;
            CheckSpace(paths.DirectoryPath, length, previous?.Length ?? 0);
            long chunkSize = previous?.ChunkSize ?? Math.Max(DirectHttpCheckpoint.DivideUp(length, int.MaxValue),
                Math.Clamp(DirectHttpCheckpoint.DivideUp(length, concurrency * 4L), 64 * 1024, 4 * 1024 * 1024));
            int chunkCount = (int)DirectHttpCheckpoint.DivideUp(length, chunkSize);
            var state = previous ?? new DirectHttpCheckpoint
            {
                Length = length,
                ChunkSize = chunkSize,
                ChunkCount = chunkCount,
                Completed = new byte[DirectHttpCheckpoint.DivideUp(chunkCount, 8)],
                ETag = remote.ETag?.ToString(),
                LastModified = remote.LastModified,
                Source = source,
                Target = remote.Target
            };
            state.FileName = fileName;
            bool persist = keepPartial && state.HasValidator();

            int pending = chunkCount;
            if (previous != null)
            {
                for (int index = 0; index < chunkCount; index++)
                {
                    if (!state.IsComplete(index))
                        continue;
                    pending--;
                    metrics.Confirm(state.ChunkLength(index));
                }
            }
            metrics.SetPending(pending);
            if (protectCheckpoint && pending == 0)
                return true;

            // Keep the original files intact until every new range passes validation.
            var stagedOffsets = protectCheckpoint ? new ConcurrentDictionary<int, long>() : null;
            long stagedLength = 0;
            if (protectCheckpoint)
                CheckSpace(paths.DirectoryPath, length, metrics.ConfirmedBytes);
            using var file = protectCheckpoint
                ? Disk(() => File.OpenHandle(paths.ResumeStaging, FileMode.Create, FileAccess.ReadWrite,
                    FileShare.None, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
                : Disk(() => File.OpenHandle(paths.Part, previous == null ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.Write, FileShare.None, FileOptions.Asynchronous, preallocationSize: previous == null ? length : 0));
            if (previous == null)
                Disk(() => RandomAccess.SetLength(file, length));
            if (persist && !protectCheckpoint)
                Disk(() => paths.Save(state));

            long nextChunk = -1;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var failures = new ConcurrentQueue<Exception>();
            int ignored = 0;
            LocalDiskException diskFailure = null;
            ResourceChangedException versionFailure = null;
            var checkpointGate = new object();
            var validatorGate = new object();
            EntityTagHeaderValue validator = remote.ETag;
            bool sawUntagged = false;

            async Task WorkAsync()
            {
                var buffer = new byte[BufferSize];
                try
                {
                    while (true)
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        long candidate = Interlocked.Increment(ref nextChunk);
                        if (candidate >= chunkCount)
                            return;
                        int index = (int)candidate;
                        if (state.IsComplete(index))
                            continue;
                        long start = index * chunkSize;
                        long count = state.ChunkLength(index);
                        long end = start + count - 1;
                        long writeOffset = protectCheckpoint ? Interlocked.Add(ref stagedLength, count) - count : start;
                        for (int attempt = 0; ; attempt++)
                        {
                            if (attempt > 0)
                                metrics.BeginRetry();
                            try
                            {
                                if (attempt > 0)
                                    await RetryDelayAsync(attempt, stop.Token).ConfigureAwait(false);

                                using var result = await Session.SendAsync(client, uri, (target, sameOrigin) =>
                                {
                                    var request = auth.Create(HttpMethod.Get, target, sameOrigin);
                                    request.Headers.Range = new RangeHeaderValue(start, end);
                                    if (DirectHttpCheckpoint.ResourceKey(target) == remote.Target)
                                    {
                                        lock (validatorGate)
                                        {
                                            if (validator != null)
                                                request.Headers.IfMatch.Add(validator);
                                            else if (remote.LastModified.HasValue)
                                                request.Headers.IfUnmodifiedSince = remote.LastModified;
                                        }
                                    }
                                    return request;
                                }, timeout, metrics, stop.Token, attempt == 0 ? metrics.StartedChunk : null).ConfigureAwait(false);
                                var response = result.Message;
                                if (response.StatusCode == HttpStatusCode.OK)
                                {
                                    RejectHtml(response.Content.Headers.ContentType?.MediaType);
                                    throw new RangeIgnoredException();
                                }
                                if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.RequestedRangeNotSatisfiable)
                                    throw new ResourceChangedException((int)response.StatusCode);
                                response.EnsureSuccessStatusCode();
                                RejectHtml(response.Content.Headers.ContentType?.MediaType);
                                if (DirectHttpCheckpoint.ResourceKey(result.TargetUri) != remote.Target ||
                                    (response.Content.Headers.ContentRange?.Length is long returnedLength && returnedLength != length))
                                    throw new ResourceChangedException();
                                try { ValidateRange(response, start, end, length); }
                                catch (InvalidDataException) when (protectCheckpoint) { throw new ResourceChangedException(); }
                                lock (validatorGate)
                                {
                                    var tag = response.Headers.ETag;
                                    if (remote.ETag == null && remote.LastModified.HasValue &&
                                        response.Content.Headers.LastModified != remote.LastModified)
                                        throw new ResourceChangedException();
                                    if (validator != null)
                                    {
                                        if (tag == null || tag.IsWeak || !validator.Equals(tag))
                                            throw new ResourceChangedException();
                                    }
                                    else if (tag is { IsWeak: false })
                                    {
                                        if (sawUntagged)
                                            throw new ResourceChangedException();
                                        validator = tag;
                                    }
                                    else
                                        sawUntagged = true;
                                }

                                using var stream = await response.Content.ReadAsStreamAsync(stop.Token).ConfigureAwait(false);
                                long written = 0;
                                int read;
                                while ((read = await Session.ReadAsync(stream, buffer, timeout, metrics, stop.Token)
                                    .ConfigureAwait(false)) != 0)
                                {
                                    if (read > count - written)
                                        throw new InvalidDataException("HTTP 分块响应超出请求范围。");
                                    await WriteAsync(file, buffer.AsMemory(0, read), writeOffset + written,
                                        stop.Token).ConfigureAwait(false);
                                    written += read;
                                }
                                if (written != count)
                                    throw new EndOfStreamException("HTTP 分块响应提前结束。");
                                if (protectCheckpoint)
                                    stagedOffsets[index] = writeOffset;
                                else if (persist)
                                {
                                    lock (checkpointGate)
                                    {
                                        Disk(() => RandomAccess.FlushToDisk(file));
                                        state.MarkComplete(index);
                                        try { Disk(() => paths.Save(state)); }
                                        catch (LocalDiskException)
                                        {
                                            // No other worker may publish this index after a failed commit.
                                            state.Completed[index / 8] &= (byte)~(1 << (index % 8));
                                            throw;
                                        }
                                    }
                                }
                                metrics.Confirm(written);
                                break;
                            }
                            catch (Exception ex) when (ex is not (RangeIgnoredException or OperationCanceledException))
                            {
                                metrics.Error(ex);
                                if (!IsRetryable(ex) || attempt >= retries)
                                {
                                    metrics.Failed();
                                    throw;
                                }
                            }
                            finally
                            {
                                if (attempt > 0)
                                    metrics.EndRetry();
                            }
                        }
                    }
                }
                catch (RangeIgnoredException)
                {
                    Interlocked.Exchange(ref ignored, 1);
                    stop.Cancel();
                }
                catch (ResourceChangedException ex)
                {
                    Interlocked.CompareExchange(ref versionFailure, ex, null);
                    stop.Cancel();
                }
                catch (LocalDiskException ex)
                {
                    Interlocked.CompareExchange(ref diskFailure, ex, null);
                    stop.Cancel();
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                    stop.Cancel();
                }
            }

            await Task.WhenAll(Enumerable.Range(0, Math.Min(concurrency, pending)).Select(_ => WorkAsync()))
                .ConfigureAwait(false);
            if (diskFailure != null)
                throw diskFailure;
            if (versionFailure != null)
                throw versionFailure;
            ct.ThrowIfCancellationRequested();
            if (ignored != 0)
                return false;
            if (failures.TryDequeue(out var failure))
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            if (protectCheckpoint)
                await CommitProtectedRangesAsync(paths, state, file, stagedOffsets, ct).ConfigureAwait(false);
            else if (!persist)
                Disk(() => RandomAccess.FlushToDisk(file));
            return true;
        }

        private static async Task CommitProtectedRangesAsync(DirectHttpCheckpoint.Paths paths,
            DirectHttpCheckpoint state, SafeFileHandle staging, ConcurrentDictionary<int, long> stagedOffsets,
            CancellationToken ct)
        {
            using var output = Disk(() => File.OpenHandle(paths.Part, FileMode.Open,
                FileAccess.Write, FileShare.None, FileOptions.Asynchronous));
            var buffer = new byte[BufferSize];
            foreach (var entry in stagedOffsets.OrderBy(entry => entry.Key))
            {
                long destination = entry.Key * state.ChunkSize;
                long count = state.ChunkLength(entry.Key);
                for (long copied = 0; copied < count;)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = Disk(() => RandomAccess.Read(staging,
                        buffer.AsSpan(0, (int)Math.Min(buffer.Length, count - copied)), entry.Value + copied));
                    if (read == 0)
                        throw new LocalDiskException();
                    await WriteAsync(output, buffer.AsMemory(0, read), destination + copied, ct).ConfigureAwait(false);
                    copied += read;
                }
                state.MarkComplete(entry.Key);
            }
            Disk(() => RandomAccess.FlushToDisk(output));
            Disk(() => paths.Save(state));
        }

        private static bool IsRetryable(Exception error) => error switch
        {
            ResourceChangedException or LocalDiskException or HtmlResponseException => false,
            HttpRequestException { StatusCode: { } status } => (int)status is 408 or 429 or >= 500,
            HttpRequestException or IOException or TimeoutException or InvalidDataException => true,
            _ => false
        };

        private static async Task DownloadSingleAsync(HttpClient client, Uri uri, RequestAuth auth,
            DirectHttpCheckpoint.Paths paths, TimeSpan timeout, int retries, DownloadMetrics metrics,
            CancellationToken ct, Action<long> updateLength)
        {
            var buffer = new byte[BufferSize];
            for (int attempt = 0; ; attempt++)
            {
                metrics.ResetConfirmed();
                metrics.SetPending(1);
                if (attempt > 0)
                    metrics.BeginRetry();
                try
                {
                    if (attempt > 0)
                        await RetryDelayAsync(attempt, ct).ConfigureAwait(false);
                    using var result = await Session.SendAsync(client, uri,
                        (target, sameOrigin) => auth.Create(HttpMethod.Get, target, sameOrigin),
                        timeout, metrics, ct, metrics.StartedChunk).ConfigureAwait(false);
                    var response = result.Message;
                    response.EnsureSuccessStatusCode();
                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new InvalidDataException("单流请求未返回完整文件。");
                    RejectHtml(response.Content.Headers.ContentType?.MediaType);
                    ValidateEncoding(response);
                    long? expected = response.Content.Headers.ContentLength;
                    updateLength(expected ?? -1);
                    Disk(() => File.Delete(paths.Part));
                    if (expected is > 0)
                        CheckSpace(paths.DirectoryPath, expected.Value, 0);
                    using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    using var file = Disk(() => File.OpenHandle(paths.Part, FileMode.CreateNew,
                        FileAccess.Write, FileShare.None, FileOptions.Asynchronous));
                    long written = 0;
                    int read;
                    while ((read = await Session.ReadAsync(stream, buffer, timeout, metrics, ct).ConfigureAwait(false)) != 0)
                    {
                        await WriteAsync(file, buffer.AsMemory(0, read), written, ct).ConfigureAwait(false);
                        written += read;
                        metrics.Confirm(read);
                    }
                    if (expected.HasValue && expected.Value > written)
                        throw new EndOfStreamException("HTTP 单流响应提前结束。");
                    if (expected.HasValue && expected.Value < written)
                        throw new InvalidDataException("HTTP 单流响应长度不匹配。");
                    Disk(() => RandomAccess.FlushToDisk(file));
                    updateLength(written);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    metrics.Error(ex);
                    if (!IsRetryable(ex) || attempt >= retries)
                    {
                        metrics.Failed();
                        throw;
                    }
                }
                finally
                {
                    if (attempt > 0)
                        metrics.EndRetry();
                }
            }
        }

        private static Task RetryDelayAsync(int attempt, CancellationToken ct) =>
            Task.Delay(TimeSpan.FromMilliseconds(Math.Min(4000, 250 << Math.Min(attempt - 1, 4))), ct);

        private static bool IsLocalIo(Exception ex) => ex is IOException or UnauthorizedAccessException;

        private static SafeFileHandle LockTask(DirectHttpCheckpoint.Paths paths)
        {
            try { return paths.Lock(); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                throw new InvalidOperationException("该直链任务已在运行，无法同时写入同一个检查点。", ex);
            }
            catch (Exception ex) when (IsLocalIo(ex)) { throw new LocalDiskException(ex); }
        }

        private static void Disk(Action operation)
        {
            try { operation(); }
            catch (Exception ex) when (IsLocalIo(ex)) { throw new LocalDiskException(ex); }
        }

        private static T Disk<T>(Func<T> operation)
        {
            try { return operation(); }
            catch (Exception ex) when (IsLocalIo(ex)) { throw new LocalDiskException(ex); }
        }

        private static async ValueTask WriteAsync(SafeFileHandle file, ReadOnlyMemory<byte> buffer,
            long offset, CancellationToken ct)
        {
            try { await RandomAccess.WriteAsync(file, buffer, offset, ct).ConfigureAwait(false); }
            catch (Exception ex) when (IsLocalIo(ex)) { throw new LocalDiskException(ex); }
        }

        private static void CheckSpace(string directory, long length, long allocated)
        {
            long needed = length - allocated;
            if (needed <= 0)
                return;
            long available = Disk(() => GetAvailableSpace(directory));
            if (available < needed)
                throw new LocalDiskException();
        }

        private static long GetAvailableSpace(string directory)
        {
            string root = Path.GetPathRoot(directory);
            if (!OperatingSystem.IsWindows())
                return new DriveInfo(root).AvailableFreeSpace;

            // DriveInfo normalizes drive names to their root. Mounted folders and UNC shares need the actual directory.
            var volume = new StringBuilder(32768);
            if (root.Length == 3 && GetVolumePathName(directory, volume, (uint)volume.Capacity) &&
                root.Equals(volume.ToString(), StringComparison.OrdinalIgnoreCase))
                return new DriveInfo(root).AvailableFreeSpace;
            string path = Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
            if (GetDiskFreeSpaceEx(path, out ulong free, out _, out _))
                return (long)Math.Min(free, long.MaxValue);
            throw new IOException("无法读取目标卷的可用空间。");
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumePathName(string fileName, StringBuilder volumePath, uint length);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);

        internal static HttpClient CreateClient(CoreSettings settings, int timeoutSeconds, bool managedTransfer = false,
            bool useCookies = true)
        {
            var proxy = settings.ResolveProxy();
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = !managedTransfer,
                UseCookies = useCookies,
                AutomaticDecompression = managedTransfer ? DecompressionMethods.None :
                    DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                UseProxy = proxy.Mode != NetworkProxyMode.Direct,
                Proxy = proxy.Mode == NetworkProxyMode.Custom ? new WebProxy(proxy.Address) : null
            };
            return new HttpClient(handler) { Timeout = managedTransfer ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(timeoutSeconds) };
        }

        internal static HttpRequestMessage BuildRequest(HttpMethod method, Uri url, string headers, bool sameOrigin)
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
                        k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("If-Match", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("If-Range", StringComparison.OrdinalIgnoreCase) ||
                        k.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase) ||
                        (!sameOrigin && !k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) &&
                            !k.Equals("Referer", StringComparison.OrdinalIgnoreCase) &&
                            !k.Equals("Accept", StringComparison.OrdinalIgnoreCase))) continue;
                    if (k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) hasUa = true;
                    req.Headers.TryAddWithoutValidation(k, v);
                }
            }
            if (!hasUa)
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/130.0.0.0 Safari/537.36");
            req.Headers.AcceptEncoding.ParseAdd("identity");
            return req;
        }

        private static readonly Regex CompoundExtension = new(
            @"(?:\.part[0-9]+\.rar|\.(?:7z|zip|rar)\.[0-9]{3}|\.tar\.(?:gz|bz2|xz|zst))$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex DeviceName = new(
            @"^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])(?: *\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static string ChooseFileName(Uri uri, RemoteInfo remote, string saveName, bool preserveOriginal)
        {
            string remoteName = CleanFileName(remote.FileName);
            string originalName = GetUrlFileName(uri);
            string finalName = GetUrlFileName(remote.FinalUri);
            string urlName = Path.HasExtension(originalName) || finalName.Length == 0 ? originalName : finalName;
            string name = remoteName.Length == 0 ? urlName : remoteName;

            if (string.IsNullOrWhiteSpace(saveName) && preserveOriginal && name.Length != 0)
                return name;

            string explicitName = CleanFileName(saveName);
            string extension = new[] { remoteName, urlName, finalName }.Select(GetFileExtension)
                .FirstOrDefault(ext => ext.Length != 0) ?? MimeExtension(remote.ContentType);
            if (explicitName.Length != 0 && HasLikelyFileExtension(explicitName, extension))
                return explicitName;
            if (explicitName.Length != 0)
                return explicitName + extension;
            if (!preserveOriginal && remoteName.Length != 0)
                return remoteName[..(remoteName.Length - GetFileExtension(remoteName).Length)] + extension;
            return "download_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + extension;
        }

        private static readonly HashSet<string> KnownFileExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".flv", ".mkv", ".webm", ".mov", ".avi", ".ts", ".m4v", ".wmv",
            ".mp3", ".m4a", ".aac", ".wav", ".ogg", ".flac", ".opus",
            ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz", ".zst", ".iso", ".img", ".dmg", ".cab",
            ".exe", ".msi", ".apk", ".deb", ".rpm", ".pkg", ".appimage",
            ".safetensors", ".ckpt", ".gguf", ".pt", ".pth", ".onnx", ".bin", ".model", ".weights", ".pkl", ".h5", ".parquet",
            ".pdf", ".txt", ".json", ".csv", ".xml", ".srt", ".ass", ".vtt"
        };

        private static readonly Regex VolumeExtPattern = new(
            @"^\.(?:z[0-9]{2}|r[0-9]{2}|[0-9]{3})$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static bool HasLikelyFileExtension(string fileName, string detectedExtension)
        {
            if (CompoundExtension.IsMatch(fileName))
                return true;
            string ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext))
                return false;
            if (!string.IsNullOrEmpty(detectedExtension) &&
                ext.Equals(detectedExtension, StringComparison.OrdinalIgnoreCase))
                return true;
            return KnownFileExtensions.Contains(ext) || VolumeExtPattern.IsMatch(ext);
        }

        private static string GetUrlFileName(Uri uri) => uri == null || uri.AbsolutePath.EndsWith('/') ? "" :
            CleanFileName(Uri.UnescapeDataString(uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..]));

        private static string CleanFileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "";
            string name = value.Trim().Trim('"').Trim().TrimEnd('.', ' ');
            foreach (char invalid in Path.GetInvalidFileNameChars())
                name = name.Replace(invalid, '_');
            if (DeviceName.IsMatch(name) || name.StartsWith(".ktdl-", StringComparison.OrdinalIgnoreCase))
                name = "_" + name;
            return name;
        }

        private static string GetFileExtension(string name)
        {
            var compound = CompoundExtension.Match(name);
            return compound.Success ? compound.Value : Path.GetExtension(name);
        }

        private static string MimeExtension(string type) => type.ToLowerInvariant() switch
        {
            "video/mp4" or "audio/mp4" => ".mp4",
            "video/x-flv" => ".flv",
            "video/webm" => ".webm",
            "video/x-matroska" => ".mkv",
            "audio/mpeg" or "audio/mp3" => ".mp3",
            "audio/aac" => ".aac",
            "application/zip" => ".zip",
            "application/x-7z-compressed" => ".7z",
            "application/x-rar-compressed" or "application/vnd.rar" => ".rar",
            "application/gzip" or "application/x-gzip" => ".gz",
            "application/x-iso9660-image" => ".iso",
            _ => ""
        };
    }
}
