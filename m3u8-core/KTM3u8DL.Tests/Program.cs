using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using KTM3u8Downloader;
using KTM3u8Downloader.Engines;

internal static class Program
{
    private static readonly byte[] SmallFile = [0x4b, 0x54, 0x44, 0x4c];
    private static readonly byte[] LargeFile = MakeData(3 * 1024 * 1024 + 17, 42);
    private static readonly byte[] NewVersion = MakeData(LargeFile.Length, 43);
    private static readonly byte[] DifferentLength = MakeData(LargeFile.Length + 7, 44);

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--resume", var url, var workDir, var taskId])
        {
            var result = M3u8Core.Download(url, Settings(workDir, taskId));
            Console.WriteLine(result.Success ? result.OutputPath : result.Message);
            return result.Success ? 0 : 1;
        }

        (string Name, Func<string, Task> Run)[] suites =
        [
            ("routing, suffixes and HTML rejection", Sync(TestRouting)),
            ("restart recovery with one Range worker", TestRestart),
            ("resume safety boundaries", Sync(TestResumeBoundaries)),
            ("protected signed URL refresh and exact checkpoint snapshot", Sync(TestProtectedResume)),
            ("protected resource mismatch leaves original files intact", Sync(TestProtectedMismatch)),
            ("structured direct HTTP failures retain committed bytes", Sync(TestFailureDetails)),
            ("uncommitted data and checkpoint crash window", Sync(TestCrashWindow)),
            ("Netscape scope and redirect credential isolation", Sync(TestCookies)),
            ("disk I/O isolation, free-space check and network retry", Sync(TestDiskAndNetwork)),
            ("single-stream retry and incremental progress", Sync(TestSingleStream)),
            ("task proxy modes agree across routing, probing and download", Sync(TestProxyModes)),
            ("shared Retry-After cooldown leaves other hosts unblocked and can be canceled", TestSharedCooldown)
        ];
        int failed = 0;
        foreach (var suite in suites)
        {
            string dir = Path.Combine(Path.GetTempPath(), "ktdl-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                await suite.Run(dir);
                Console.WriteLine($"PASS {suite.Name}");
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {suite.Name}\n{error}");
            }
            finally { Directory.Delete(dir, recursive: true); }
        }
        Console.WriteLine($"{suites.Length - failed}/{suites.Length} suites passed.");
        return failed == 0 ? 0 : 1;
    }

    private static Func<string, Task> Sync(Action<string> test) => dir =>
    {
        test(dir);
        return Task.CompletedTask;
    };

    private static CoreSettings Settings(string dir, string taskId) => new()
    {
        WorkDir = dir, TaskId = taskId, NoProxy = true, DirectHttpMaxConcurrency = 1, RetryCount = "2", TimeOut = "6"
    };

    private static byte[] MakeData(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static void Check(bool condition, string explanation)
    {
        if (!condition)
            throw new InvalidOperationException(explanation);
    }

    private static void CheckFile(CoreResult result, byte[] expected, string? name = null)
    {
        Check(result.Success, $"Download failed: {result.Message}");
        if (name != null)
            Check(Path.GetFileName(result.OutputPath) == name, $"Expected {name}, got {result.OutputPath}.");
        CheckHash(result.OutputPath, expected);
    }

    private static void CheckHash(string path, byte[] expected)
    {
        using var actual = File.OpenRead(path);
        Check(SHA256.HashData(actual).SequenceEqual(SHA256.HashData(expected)), $"SHA-256 differed for {path}.");
    }

    private static string Part(string dir, string taskId) => Path.Combine(dir, $".ktdl-{taskId}.part");
    private static string State(string dir, string taskId) => Path.Combine(dir, $".ktdl-{taskId}.state.json");

    private sealed class CaptureProgress(Action<CoreProgress> report) : IProgress<CoreProgress>
    {
        public void Report(CoreProgress value) => report(value);
    }

    private static void TestRouting(string dir)
    {
        using var server = new LoopbackServer((request, response) =>
        {
            string path = request.Uri.AbsolutePath;
            if (path is "/download" or "/binary" && request.Method == "HEAD")
            {
                response.StatusCode = 403;
                return Task.CompletedTask;
            }
            if (path == "/login.zip" || path == "/unauthorized.001" || (path == "/late.zip" && request.IsFullGet))
                return LoopbackServer.FileAsync(request, response, "<html>Log in</html>"u8.ToArray(),
                    path == "/late.zip" ? "application/xhtml+xml" : "text/html", ignoreRange: true);
            string? disposition = path == "/download" ? "attachment; filename=old.bin; filename*=UTF-8''%E6%A8%A1%E5%9E%8B.safetensors" :
                path == "/headers" ? "attachment; filename=header.bin" : null;
            string type = path.EndsWith(".001") ? "text/plain" :
                path == "/download" ? "application/x-custom-attachment" :
                path == "/binary" ? "application/x-7z-compressed" : "application/zip";
            return LoopbackServer.FileAsync(request, response, SmallFile, type, disposition: disposition);
        });

        var settings = Settings(dir, "route");
        string longName = new string('a', 90) + ".safetensors";
        string reportedName = "";
        foreach ((string path, string name) in new[]
        {
            ("/" + longName, longName), ("/game.7z.001", "game.7z.001"), ("/game.part1.rar", "game.part1.rar"),
            ("/archive.zip", "archive.zip"), ("/game.z01", "game.z01"), ("/archive.tar.gz", "archive.tar.gz"),
            ("/download", "模型.safetensors"), ("/binary", "binary")
        })
        {
            var probe = M3u8Core.Probe(server.Url(path), settings);
            Check(probe.Success && probe.EngineDetected == "DirectHttp" && probe.Title == name,
                $"Probe did not identify {path}: {probe.Error}, title={probe.Title}.");
            var result = M3u8Core.Download(server.Url(path), settings,
                progress: new CaptureProgress(progress => reportedName = progress.FileName));
            CheckFile(result, SmallFile, name);
            Check(result.TaskId == settings.TaskId && reportedName == name, "Task identity and progress file name diverged.");
        }
        CheckFile(M3u8Core.Download(server.Url("/game.7z.001"), settings, "other.7z.001"), SmallFile, "other.7z.001");
        CheckFile(M3u8Core.Download(server.Url("/game.7z.001"), settings, "renamed"), SmallFile, "renamed.7z.001");
        CheckFile(M3u8Core.Download(server.Url("/download"), settings, "chosen.safetensors"), SmallFile, "chosen.safetensors");
        var sanitized = M3u8Core.Download(server.Url("/headers"), settings, @"..\..\elsewhere.bin");
        CheckFile(sanitized, SmallFile);
        Check(Path.GetDirectoryName(sanitized.OutputPath) == dir && !File.Exists(Path.Combine(dir, "elsewhere.bin")),
            "An explicit path was treated as a path component.");
        var collision = M3u8Core.Download(server.Url("/game.7z.001"), settings);
        Check(!collision.Success && !collision.IsDiskFullError && !File.Exists(Path.Combine(dir, "game.7z_1.001")),
            "A single archive volume was renamed on conflict.");

        var login = M3u8Core.Probe(server.Url("/login.zip"), settings);
        Check(!login.Success && login.Error.Contains("HTML"), "An HTML login page passed probing.");
        foreach (string path in new[] { "/login.zip", "/late.zip" })
        {
            var html = M3u8Core.Download(server.Url(path), settings);
            Check(!html.Success && html.Message.Contains("HTML") && !File.Exists(Path.Combine(dir, path[1..])),
                $"HTML was accepted as a target file for {path}.");
        }
        Check(EngineRouter.Resolve(server.Url("/unauthorized.001"), settings, default) == EngineKind.Ytdlp,
            "A numeric suffix alone routed an HTML response to DirectHttp.");
        Check(server.Requests.Any(r => r.Uri.AbsolutePath == "/download" && r.Range == "bytes=0-0"),
            "The HEAD 403 was not followed by a Range probe.");
    }

    private sealed class PauseGate : IDisposable
    {
        private readonly CancellationTokenSource source = new();
        private int chunks;
        public CancellationToken Token => source.Token;

        public bool Intercept(LoopbackServer.Request request, HttpListenerResponse response)
        {
            if (!request.IsChunk || Interlocked.Increment(ref chunks) != 2)
                return false;
            source.Cancel();
            response.StatusCode = 503;
            return true;
        }

        public void Dispose() => source.Dispose();
    }

    private static DirectHttpCheckpoint Pause(string url, CoreSettings settings, PauseGate stop)
    {
        var result = M3u8Core.Download(url, settings, cancellationToken: stop.Token);
        string statePath = State(settings.WorkDir, settings.TaskId);
        Check(result.Canceled && result.CanResume && result.ResumableStatePath == statePath &&
            M3u8Core.HasDirectHttpCheckpoint(settings.WorkDir, settings.TaskId),
            $"Expected a resumable cancellation, got {result.Message}.");
        var state = JsonSerializer.Deserialize<DirectHttpCheckpoint>(File.ReadAllText(statePath))!;
        Check(state.IsComplete(0) && !state.IsComplete(1), "The checkpoint did not retain exactly the committed first chunk.");
        return state;
    }

    private static async Task TestRestart(string dir)
    {
        using var stop = new PauseGate();
        using var server = new LoopbackServer((request, response) => stop.Intercept(request, response)
            ? Task.CompletedTask : LoopbackServer.FileAsync(request, response, LargeFile));
        var settings = Settings(dir, "restart");
        settings.Headers = "Authorization: Bearer secret-token|Cookie: account=secret-cookie";
        var state = Pause(server.Url("/model.safetensors?signature=secret-query"), settings, stop);
        string metadata = File.ReadAllText(State(dir, settings.TaskId));
        Check(!metadata.Contains("secret", StringComparison.OrdinalIgnoreCase) && !metadata.Contains("localhost"),
            "Checkpoint persisted authorization or raw URL information.");

        int priorRequests = server.Requests.Count;
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (string arg in new[] { "--resume", server.Url("/model.safetensors?signature=new-query"), dir, settings.TaskId })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start the restart test process.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await child.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited)
                child.Kill();
            throw;
        }
        string output = (await child.StandardOutput.ReadToEndAsync()).Trim();
        Check(child.ExitCode == 0, $"Restart process failed: {output}");
        CheckHash(output, LargeFile);
        var firstRange = server.Requests.Skip(priorRequests).First(r => r.IsChunk);
        Check(firstRange.Range!.StartsWith($"bytes={state.ChunkSize}-", StringComparison.Ordinal) &&
            firstRange.IfMatch == "\"stable\"", "The restarted process did not skip the committed region or guard its Range.");
        Check(!File.Exists(State(dir, settings.TaskId)) && !File.Exists(Part(dir, settings.TaskId)),
            "State remained after successful publish.");
    }

    private static void TestResumeBoundaries(string dir)
    {
        foreach (string mode in new[]
            { "etag-change", "length-change", "cross-source", "range-ignored", "range-probe-ignored", "in-flight-change" })
        {
            using var pause = new PauseGate();
            bool resumed = false;
            bool changed = false;
            byte[] updated = mode == "length-change" ? DifferentLength : NewVersion;
            using var server = new LoopbackServer((request, response) =>
            {
                if (!resumed && pause.Intercept(request, response))
                    return Task.CompletedTask;
                if (resumed && mode == "in-flight-change" && request.IsChunk && !changed)
                {
                    changed = true;
                    response.StatusCode = 412;
                    return Task.CompletedTask;
                }
                return LoopbackServer.FileAsync(request, response,
                    resumed && (mode != "in-flight-change" || changed) ? updated : LargeFile,
                    tag: changed || (resumed && mode == "etag-change") ? "\"changed\"" : "\"stable\"",
                    ignoreRange: resumed && (mode == "range-probe-ignored" || (mode == "range-ignored" && request.IsChunk)));
            });
            var settings = Settings(dir, mode);
            string file = "/" + mode + ".bin";
            Pause(server.Url(file), settings, pause);
            int calls = server.Requests.Count;
            resumed = true;
            string url = mode == "cross-source" ? server.Url(file, "127.0.0.1") : server.Url(file);
            var logs = new List<string>();
            var result = M3u8Core.Download(url, settings, logSink: (message, _) => logs.Add(message));
            CheckFile(result, updated);
            var newCalls = server.Requests.Skip(calls).ToArray();
            bool restartedAtZero = newCalls.Where(r => r.IsChunk).Skip(mode == "in-flight-change" ? 1 : 0)
                .FirstOrDefault()?.Range?.StartsWith("bytes=0-", StringComparison.Ordinal) == true;
            Check(mode.StartsWith("range-") ? newCalls.Any(r => r.IsFullGet) : restartedAtZero,
                $"The old data was reused during {mode}.");
            Check(logs.Any(message => message.Contains("重新") || message.Contains("单流")), "The restart reason was not logged.");
        }

        foreach (bool keepPartial in new[] { true, false })
        {
            using var pause = new PauseGate();
            using var server = new LoopbackServer((request, response) => pause.Intercept(request, response)
                ? Task.CompletedTask : LoopbackServer.FileAsync(request, response, LargeFile, tag: keepPartial ? null : "\"stable\""));
            var settings = Settings(dir, "non-resumable");
            settings.KeepPartialOnCancelOrFailure = keepPartial;
            var result = M3u8Core.Download(server.Url("/non-resumable.bin"), settings, cancellationToken: pause.Token);
            Check(result.Canceled && !result.CanResume && !File.Exists(Part(dir, settings.TaskId)),
                "An unverifiable or explicitly discarded transfer was reported as resumable.");
        }
    }

    private static void TestProtectedResume(string dir)
    {
        using var pause = new PauseGate();
        using var server = new LoopbackServer((request, response) => pause.Intercept(request, response)
            ? Task.CompletedTask : LoopbackServer.FileAsync(request, response, LargeFile));
        var settings = Settings(dir, "protected");
        Check(M3u8Core.GetDirectHttpCheckpointInfo(dir, "") == null &&
            M3u8Core.GetDirectHttpCheckpointInfo(dir, settings.TaskId) == null, "An absent checkpoint was reported.");
        var state = Pause(server.Url("/archive.bin?sig=old"), settings, pause);
        int last = state.ChunkCount - 1;
        int lastSize = checked((int)state.ChunkLength(last));
        Check(lastSize < state.ChunkSize, "The progress fixture must include a short final chunk.");
        using (var file = File.OpenWrite(Part(dir, settings.TaskId)))
        {
            file.Position = LargeFile.Length - lastSize;
            file.Write(LargeFile.AsSpan(^lastSize));
        }
        state.MarkComplete(last);
        File.WriteAllText(State(dir, settings.TaskId), JsonSerializer.Serialize(state));
        var info = M3u8Core.GetDirectHttpCheckpointInfo(dir, settings.TaskId);
        Check(info != null && info.FileName == "archive.bin" && info.DownloadedBytes == state.ChunkSize + lastSize &&
            info.TotalBytes == LargeFile.Length && info.CompletedChunks == 2 && info.TotalChunks == state.ChunkCount,
            "The checkpoint snapshot miscounted noncontiguous chunks or the short final chunk.");

        int requestsBefore = server.Requests.Count;
        settings.RequireExistingCheckpointMatch = true;
        settings.ProxyMode = NetworkProxyMode.Custom;
        var invalidProxy = M3u8Core.Download(server.Url("/archive.bin?sig=fresh"), settings);
        CheckFailure(invalidProxy, CoreFailureKind.Unknown, null, info!.DownloadedBytes, info.TotalBytes);
        Check(server.Requests.Count == requestsBefore, "An invalid proxy configuration touched the origin during resume.");
        settings.ProxyMode = NetworkProxyMode.Inherit;
        settings.DirectHttpMaxConcurrency = 3;
        var result = M3u8Core.Download(server.Url("/archive.bin?sig=fresh"), settings);
        CheckFile(result, LargeFile, "archive.bin");
        var chunks = server.Requests.Skip(requestsBefore).Where(request => request.IsChunk).ToArray();
        Check(chunks.Length == state.ChunkCount - 2 &&
            chunks.Any(request => request.Range!.StartsWith($"bytes={state.ChunkSize}-")) &&
            chunks.All(request => !request.Range!.StartsWith("bytes=0-") &&
                !request.Range.StartsWith($"bytes={last * state.ChunkSize}-")) &&
            chunks.All(request => request.IfMatch == "\"stable\""), "The refreshed link did not reuse the validated checkpoint.");
        Check(result.FailureKind == CoreFailureKind.None && result.HttpStatusCode == null &&
            !result.CanResume && result.ResumableBytes == 0 && result.ResumableTotalBytes == 0 &&
            M3u8Core.GetDirectHttpCheckpointInfo(dir, settings.TaskId) == null, "The completed transfer still reported recovery state.");
    }

    private static void TestProtectedMismatch(string dir)
    {
        using var pause = new PauseGate();
        int lateChunks = 0;
        using var server = new LoopbackServer((request, response) =>
        {
            string query = request.Uri.Query;
            if (query == "?old" && pause.Intercept(request, response))
                return Task.CompletedTask;
            if (request.IsChunk && (query == "?condition" ||
                (query == "?late-change" && Interlocked.Increment(ref lateChunks) == 2)))
            {
                response.StatusCode = 412;
                return Task.CompletedTask;
            }
            if (query != "?missing-date")
                response.Headers["Last-Modified"] = query == "?changed-date"
                    ? "Thu, 02 Jan 2020 00:00:00 GMT" : "Wed, 01 Jan 2020 00:00:00 GMT";
            return LoopbackServer.FileAsync(request, response, query == "?length" ? DifferentLength : LargeFile,
                tag: null, ignoreRange: query == "?no-range" || (query == "?late-range" && request.IsChunk));
        });
        var settings = Settings(dir, "protected-mismatch");
        var state = Pause(server.Url("/original.bin?old"), settings, pause);
        string statePath = State(dir, settings.TaskId);
        string partPath = Part(dir, settings.TaskId);
        byte[] originalState = File.ReadAllBytes(statePath);
        byte[] originalPart = File.ReadAllBytes(partPath);
        settings.RequireExistingCheckpointMatch = true;
        settings.KeepPartialOnCancelOrFailure = false;

        foreach (string path in new[] { "/original.bin?length", "/other.m3u8", "/original.bin?no-range",
            "/original.bin?missing-date", "/original.bin?changed-date", "/original.bin?condition",
            "/original.bin?late-range", "/original.bin?late-change" })
        {
            int requestsBefore = server.Requests.Count;
            var result = M3u8Core.Download(server.Url(path), settings, saveName: "new.bin");
            int? status = path.EndsWith("?condition") || path.EndsWith("?late-change") ? 412 : null;
            CheckFailure(result, CoreFailureKind.ResourceMismatch, status,
                state.ChunkSize, state.Length);
            Check(result.EngineUsed == "DirectHttp" && result.Message.Contains("已保留原有断点") &&
                File.ReadAllBytes(statePath).SequenceEqual(originalState) &&
                File.ReadAllBytes(partPath).SequenceEqual(originalPart) && !File.Exists(partPath + ".resume"),
                $"Mismatch changed the original files or left staging data for {path}.");
            Check(server.Requests.Skip(requestsBefore).All(request => !request.IsFullGet),
                $"Protected mode fell back to a full transfer for {path}.");
        }
        Check(lateChunks == 2, "The late mismatch was not exercised after a valid response.");
    }

    private static void TestFailureDetails(string dir)
    {
        using var pause = new PauseGate();
        using var server = new LoopbackServer((request, response) =>
        {
            string query = request.Uri.Query;
            if (query == "?old" && pause.Intercept(request, response))
                return Task.CompletedTask;
            if (request.Method != "HEAD" && int.TryParse(query.TrimStart('?'), out int status))
            {
                response.StatusCode = status;
                return Task.CompletedTask;
            }
            if (query == "?timeout" && request.IsChunk)
                return Task.Delay(TimeSpan.FromSeconds(3));
            return LoopbackServer.FileAsync(request, response, LargeFile);
        });
        var settings = Settings(dir, "failure-details");
        var state = Pause(server.Url("/archive.bin?old"), settings, pause);
        settings.RequireExistingCheckpointMatch = true;
        settings.RetryCount = "0";
        foreach (var (status, kind) in new[] { (401, CoreFailureKind.AuthOrExpired), (403, CoreFailureKind.AuthOrExpired),
            (410, CoreFailureKind.AuthOrExpired), (429, CoreFailureKind.RateLimited), (501, CoreFailureKind.Network),
            (503, CoreFailureKind.Network),
            (404, CoreFailureKind.Unknown) })
        {
            var result = M3u8Core.Download(server.Url($"/archive.bin?{status}"), settings);
            CheckFailure(result, kind, status, state.ChunkSize, state.Length);
        }
        settings.TimeOut = "1";
        var timedOut = M3u8Core.Download(server.Url("/archive.bin?timeout"), settings);
        CheckFailure(timedOut, CoreFailureKind.Network, null, state.ChunkSize, state.Length);

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        var canceled = M3u8Core.Download(server.Url("/archive.bin?fresh"), settings, cancellationToken: stop.Token);
        CheckFailure(canceled, CoreFailureKind.Canceled, null, state.ChunkSize, state.Length);
        Check(canceled.Canceled && canceled.ExitCode == -2, "Cancellation did not preserve the existing result contract.");
    }

    private static void CheckFailure(CoreResult result, CoreFailureKind kind, int? status, long retained, long length)
    {
        Check(!result.Success && result.FailureKind == kind && result.HttpStatusCode == status &&
            result.CanResume && result.ResumableBytes == retained && result.ResumableTotalBytes == length,
            $"Expected {kind} ({status}) and {retained}/{length} retained bytes, got {result.FailureKind} " +
            $"({result.HttpStatusCode}) and {result.ResumableBytes}/{result.ResumableTotalBytes}: {result.Message}.");
    }

    private static void TestCrashWindow(string dir)
    {
        using var stop = new PauseGate();
        // Exercise Last-Modified without relying on an ETag.
        using var dated = new LoopbackServer((request, response) =>
        {
            if (stop.Intercept(request, response))
                return Task.CompletedTask;
            response.Headers["Last-Modified"] = "Wed, 01 Jan 2020 00:00:00 GMT";
            return LoopbackServer.FileAsync(request, response, LargeFile, tag: null);
        });
        var settings = Settings(dir, "crash");
        string url = dated.Url("/crash.bin");
        var state = Pause(url, settings, stop);
        using (var file = File.OpenWrite(Part(dir, settings.TaskId)))
        {
            file.Position = state.ChunkSize;
            file.Write(new byte[state.ChunkLength(1)]);
            file.Flush(flushToDisk: true);
        }
        // A process died after writing the second chunk and a staged state, but before the atomic replace.
        state.MarkComplete(1);
        File.WriteAllText(State(dir, settings.TaskId) + ".tmp", JsonSerializer.Serialize(state));
        int priorRequests = dated.Requests.Count;
        settings.DirectHttpMaxConcurrency = 4;
        CheckFile(M3u8Core.Download(url, settings), LargeFile, "crash.bin");
        var ranges = dated.Requests.Skip(priorRequests).Where(r => r.IsChunk).ToArray();
        Check(ranges.Any(r => r.Range!.StartsWith($"bytes={state.ChunkSize}-", StringComparison.Ordinal)) &&
            !ranges.Any(r => r.Range!.StartsWith("bytes=0-", StringComparison.Ordinal)) &&
            !File.Exists(State(dir, settings.TaskId) + ".tmp"),
            "An uncommitted chunk was skipped or the stored layout was discarded.");
    }

    private static void TestCookies(string dir)
    {
        string cookies = Path.Combine(dir, "cookies.txt");
        File.WriteAllLines(cookies,
        [
            "# Netscape HTTP Cookie File",
            "example.test\tFALSE\t/\tFALSE\t0\thost\t1",
            "#HttpOnly_.example.test\tFALSE\t/files\tFALSE\t0\tdomain\t1",
            "example.test\tTRUE\t/\tTRUE\t0\tsecure\t1",
            ".example.test\tTRUE\t/\tFALSE\t1\texpired\t1",
            "localhost\tFALSE\t/entry\tFALSE\t0\torigin\t1",
            "127.0.0.1\tFALSE\t/cdn\tFALSE\t0\tcdn\t1"
        ]);
        var jar = new DirectHttpCookies(cookies);
        Check(jar.GetHeader(new Uri("http://example.test/files")) == "domain=1; host=1", "Host or session cookies differed.");
        Check(jar.GetHeader(new Uri("https://sub.example.test/files/x")) == "domain=1; secure=1",
            "Subdomain, HttpOnly export or Secure cookie matching differed.");
        Check(jar.GetHeader(new Uri("http://sub.example.test/files-other")) == "", "Path or HTTPS boundary was crossed.");
        Check(jar.GetHeader(new Uri("https://other-example.test/files")) == "", "An unrelated host received a cookie.");

        using var server = new LoopbackServer((request, response) =>
        {
            if (request.Uri.AbsolutePath == "/entry")
            {
                if (request.Authorization != "Bearer sample" || request.DownloadKey != "present" ||
                    request.Cookie is not ("origin=1" or "manual=1"))
                {
                    response.StatusCode = 401;
                    return Task.CompletedTask;
                }
                response.Redirect($"http://127.0.0.1:{request.Uri.Port}/cdn?signature=token");
                return Task.CompletedTask;
            }
            if (request.Cookie != "cdn=1" || request.Authorization != null || request.DownloadKey != null)
            {
                response.StatusCode = 403;
                return Task.CompletedTask;
            }
            if (request.Method == "HEAD")
            {
                response.StatusCode = 405;
                return Task.CompletedTask;
            }
            return LoopbackServer.FileAsync(request, response, LargeFile, disposition: "attachment; filename=private.gguf");
        });
        var settings = Settings(dir, "authenticated");
        settings.CookieFile = cookies;
        settings.Headers = "Authorization: Bearer sample|X-Download-Key: present";
        string url = server.Url("/entry");
        Check(M3u8Core.Probe(url, settings).Success, "Authenticated dynamic probe failed through a redirect.");
        CheckFile(M3u8Core.Download(url, settings), LargeFile, "private.gguf");
        settings.Headers += "|Cookie: manual=1";
        Check(M3u8Core.Probe(url, settings).Success, "Explicit Cookie override failed.");
        Check(server.Requests.Any(r => r.Uri.Host == "127.0.0.1" && r.IsChunk) &&
            server.Requests.Where(r => r.Uri.Host == "127.0.0.1").All(r =>
                r.Cookie == "cdn=1" && r.Authorization == null && r.DownloadKey == null),
            "Cross-host redirects sent credentials scoped to the original host.");
    }

    private static void TestDiskAndNetwork(string dir)
    {
        var settings = Settings(dir, "disk");
        string statePath = State(dir, settings.TaskId);
        FileStream? busy = null;
        bool inject = true;
        int writeAttempts = 0;
        int chunks = 0;
        int transientAttempts = 0;
        using var server = new LoopbackServer((request, response) =>
        {
            if (request.Uri.AbsolutePath == "/unallocatable.bin")
            {
                const long huge = long.MaxValue;
                if (request.Method == "HEAD")
                    response.ContentLength64 = huge;
                else if (request.Range == "bytes=0-0")
                {
                    response.StatusCode = 206;
                    response.Headers["Content-Range"] = $"bytes 0-0/{huge}";
                    response.ContentLength64 = 1;
                    return response.OutputStream.WriteAsync(new byte[1], 0, 1);
                }
                else
                    throw new InvalidOperationException("Disk-space failure reached actual transfer.");
                return Task.CompletedTask;
            }
            if (request.IsChunk && request.Uri.AbsolutePath == "/disk.bin" && inject &&
                Interlocked.Increment(ref chunks) >= 2)
            {
                if (Interlocked.Increment(ref writeAttempts) == 1)
                    busy = new FileStream(statePath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None);
            }
            if (request.IsChunk && request.Uri.AbsolutePath == "/network.bin" &&
                request.Range!.StartsWith("bytes=0-", StringComparison.Ordinal) &&
                Interlocked.Increment(ref transientAttempts) == 1)
            {
                response.StatusCode = 503;
                return Task.CompletedTask;
            }
            return LoopbackServer.FileAsync(request, response, LargeFile);
        });
        try
        {
            var disk = M3u8Core.Download(server.Url("/disk.bin"), settings);
            Check(disk.IsDiskFullError && disk.FailureKind == CoreFailureKind.DiskOrIo && disk.HttpStatusCode == null &&
                disk.CanResume && disk.ResumableBytes > 0 && disk.ResumableTotalBytes == LargeFile.Length && writeAttempts == 1,
                $"Local checkpoint I/O was retried as network I/O or wasn't resumable: {disk.Message}, attempts={writeAttempts}.");
        }
        finally { busy?.Dispose(); }
        inject = false;
        CheckFile(M3u8Core.Download(server.Url("/disk.bin"), settings), LargeFile);
        CheckFile(M3u8Core.Download(server.Url("/network.bin"), settings), LargeFile);
        Check(transientAttempts == 2, "Transient network failure did not retry the original chunk once.");

        var space = M3u8Core.Download(server.Url("/unallocatable.bin"), settings);
        Check(space.IsDiskFullError && space.FailureKind == CoreFailureKind.DiskOrIo && !space.CanResume &&
            space.ResumableBytes == 0 && space.ResumableTotalBytes == 0 && !File.Exists(Part(dir, settings.TaskId)),
            $"Insufficient space was not detected before allocation: {space.Message}.");

        using var stop = new PauseGate();
        using var reusable = new LoopbackServer((request, response) => stop.Intercept(request, response)
            ? Task.CompletedTask : LoopbackServer.FileAsync(request, response, LargeFile));
        settings.TaskId = "cleanup";
        Pause(reusable.Url("/cleanup.bin"), settings, stop);
        M3u8Core.CleanupDirectHttpState(dir, settings.TaskId);
        Check(!M3u8Core.HasDirectHttpCheckpoint(dir, settings.TaskId) && !File.Exists(Part(dir, settings.TaskId)),
            "Explicit cleanup did not clear resumable state.");
    }

    private static void TestSingleStream(string dir)
    {
        var sawPartial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int fullAttempts = 0;
        using var server = new LoopbackServer((request, response) =>
        {
            if (request.IsFullGet && Interlocked.Increment(ref fullAttempts) == 1)
            {
                response.StatusCode = 503;
                return Task.CompletedTask;
            }
            return LoopbackServer.FileAsync(request, response, LargeFile, ignoreRange: true,
                fullBody: request.IsFullGet ? async (stream, bytes) =>
                {
                    await stream.WriteAsync(bytes.AsMemory(0, 64 * 1024));
                    await stream.FlushAsync();
                    await sawPartial.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await stream.WriteAsync(bytes.AsMemory(64 * 1024));
                } : null);
        });
        var progress = new CaptureProgress(value =>
        {
            if (value.BytesDownloaded > 0 && value.BytesDownloaded < LargeFile.Length)
                sawPartial.TrySetResult();
        });
        var result = M3u8Core.Download(server.Url("/single.bin"), Settings(dir, "single"), progress: progress);
        CheckFile(result, LargeFile);
        Check(fullAttempts == 2 && sawPartial.Task.IsCompletedSuccessfully,
            "Single-stream retries or real-time byte progress were missing.");
    }

    private static void TestProxyModes(string dir)
    {
        using var server = new LoopbackServer((request, response) =>
            LoopbackServer.FileAsync(request, response, SmallFile));
        var settings = Settings(dir, "proxy");
        settings.NoProxy = false;
        settings.Proxy = "http://127.0.0.1:1";
        settings.ProxyMode = NetworkProxyMode.Direct;
        string url = server.Url("/extensionless");
        Check(DirectHttpEngine.PeekEngine(new Uri(url), settings, false, CancellationToken.None) == EngineKind.DirectHttp,
            "The auto-router's HTTP probe did not bypass the configured proxy.");
        var probe = M3u8Core.Probe(url, settings);
        Check(probe.Success && probe.EngineDetected == "DirectHttp", $"Direct probing failed: {probe.Error}.");
        CheckFile(M3u8Core.Download(url, settings), SmallFile);
        var options = M3u8Core.BuildOptions("test.m3u8", settings, "");
        Check(options.NoProxy && options.ProxyAddress == "", "Direct proxy policy did not reach HLS/DASH.");

        settings.ProxyMode = NetworkProxyMode.Custom;
        settings.NoProxy = true;
        options = M3u8Core.BuildOptions("test.m3u8", settings, "");
        Check(!options.NoProxy && options.ProxyAddress == settings.Proxy,
            "An explicit custom proxy was overridden by the legacy NoProxy field.");
        int originalRequests = server.Requests.Count;
        var proxied = DirectHttpEngine.Probe(url, settings, CancellationToken.None);
        Check(!proxied.Success && server.Requests.Count == originalRequests,
            "The unreachable Custom proxy silently sent the probe directly to the origin.");

        settings.ProxyMode = NetworkProxyMode.SystemProxy;
        options = M3u8Core.BuildOptions("test.m3u8", settings, "");
        Check(!options.NoProxy && options.ProxyAddress == "", "System proxy did not clear the legacy overrides.");
        settings.ProxyMode = NetworkProxyMode.Inherit;
        Check(settings.ResolveProxy() == (NetworkProxyMode.Direct, ""), "Inherit lost the legacy NoProxy behavior.");
        settings.NoProxy = false;
        Check(settings.ResolveProxy() == (NetworkProxyMode.Custom, settings.Proxy), "Inherit lost the legacy custom proxy.");

        const string expectedError = "已选择自定义代理但未填写代理地址";
        settings.ProxyMode = NetworkProxyMode.Custom;
        settings.Proxy = "  ";
        foreach (var engine in new[] { "Auto", "DirectHttp", "HlsDash", "Ytdlp" })
        {
            settings.EngineMode = engine;
            var invalidProbe = M3u8Core.Probe(url, settings);
            var invalidDownload = M3u8Core.Download(url, settings);
            Check(!invalidProbe.Success && invalidProbe.Error == expectedError &&
                !invalidDownload.Success && invalidDownload.Message == expectedError,
                $"An empty Custom proxy was not rejected for {engine}.");
        }
        Check(server.Requests.Count == originalRequests, "Invalid proxy settings sent requests to the origin.");
    }

    private static async Task TestSharedCooldown(string dir)
    {
        var previous = M3u8Core.GetSessionOptions();
        M3u8Core.ConfigureSession(new CoreSessionOptions { GlobalMaxConcurrentRequests = 1, PerHostMaxConcurrentRequests = 1 });
        try
        {
            foreach (bool useHttpDate in new[] { false, true })
            {
                using var trigger = new LoopbackServer((request, response) =>
                {
                    if (request.Uri.Host == "127.0.0.1")
                    {
                        response.Redirect($"http://localhost:{request.Uri.Port}/limited.bin");
                        return Task.CompletedTask;
                    }
                    if (request.Method == "GET")
                    {
                        response.StatusCode = 429;
                        response.Headers["Retry-After"] = useHttpDate ? DateTimeOffset.UtcNow.AddSeconds(5).ToString("R") : "5";
                        return Task.CompletedTask;
                    }
                    return LoopbackServer.FileAsync(request, response, SmallFile);
                });
                using var listener = new LoopbackServer((request, response) =>
                    LoopbackServer.FileAsync(request, response, SmallFile));
                var triggerSettings = Settings(dir, "trigger");
                triggerSettings.RetryCount = "0";
                var limited = M3u8Core.Download(trigger.Url("/limited.bin", useHttpDate ? "127.0.0.1" : "localhost"), triggerSettings);
                Check(!limited.Success && limited.FailureKind == CoreFailureKind.RateLimited && limited.HttpStatusCode == 429,
                    "The triggering task did not report HTTP 429.");

                var waiting = new TaskCompletionSource<CoreProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
                var progress = new CaptureProgress(value =>
                {
                    if (value.Stage == "RateLimitCooldown")
                        waiting.TrySetResult(value);
                });
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                string waitPath = useHttpDate ? "/extensionless-wait" : "/wait.bin";
                var sameHost = Task.Run(() => M3u8Core.Download(listener.Url(waitPath, "LOCALHOST"),
                    Settings(dir, "waiting"), progress: progress, cancellationToken: cancel.Token));
                try
                {
                    var snapshot = await waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
                    Check(snapshot.ActiveRequests == 0 && listener.Requests.IsEmpty,
                        "A request for the cooling host reached the listener or occupied a request slot.");

                    var otherHost = await Task.Run(() => M3u8Core.Download(listener.Url("/other.bin", "127.0.0.1"),
                        Settings(dir, "other"))).WaitAsync(TimeSpan.FromSeconds(2));
                    CheckFile(otherHost, SmallFile);
                    Check(!sameHost.IsCompleted && listener.Requests.All(request => request.Uri.AbsolutePath == "/other.bin"),
                        "The same-host gate ended before the other host completed.");

                    cancel.Cancel();
                    var canceled = await sameHost.WaitAsync(TimeSpan.FromSeconds(1));
                    Check(canceled.Canceled && canceled.FailureKind == CoreFailureKind.Canceled &&
                        listener.Requests.All(request => request.Uri.AbsolutePath != waitPath),
                        "Cancel did not stop a cooling request.");
                }
                finally
                {
                    cancel.Cancel();
                    await sameHost;
                }

                // Wait for expiry without sleeping for a fixed duration, then check the original host can send again.
                using var expiryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
                var recovered = await Task.Run(() => M3u8Core.Download(listener.Url("/after.bin"),
                    Settings(dir, "after"), cancellationToken: expiryTimeout.Token));
                CheckFile(recovered, SmallFile);
            }
        }
        finally { M3u8Core.ConfigureSession(previous); }
    }
}
