using System.Threading;
using KTM3u8DL.Models;
using KTM3u8Downloader;

namespace KTM3u8DL.Services;

public sealed class CoreRunner
{
    private CancellationTokenSource _cts;

    public event Action<string, bool> LineReceived;
    public event Action<CoreProgress> ProgressReceived;
    public event Action<int> Exited;

    public bool IsRunning { get; private set; }
    public CoreResult LastResult { get; private set; }

    public Task<int> StartAsync(string source, TaskOptions options, string saveName, string taskId = "")
    {
        if (IsRunning)
            throw new InvalidOperationException("该任务已有下载在运行");

        IsRunning = true;
        var cts = new CancellationTokenSource();
        _cts = cts;

        var settings = BuildSettings(options, taskId);
        var progress = new ProgressSink(p => ProgressReceived?.Invoke(p));

        return Task.Run(() =>
        {
            int code = -1;
            try
            {
                var result = M3u8Core.Download(
                    source,
                    settings,
                    saveName,
                    progress,
                    cts.Token,
                    (text, level) => LineReceived?.Invoke(text, level == 2));

                LastResult = result;
                code = result.Canceled ? -2 : result.ExitCode;
                if (!string.IsNullOrEmpty(result.Message))
                    LineReceived?.Invoke(result.Message, !result.Success);
            }
            catch (Exception ex)
            {
                LineReceived?.Invoke(">>> 核心异常: " + ex.Message, true);
                code = -1;
            }
            finally
            {
                IsRunning = false;
                Exited?.Invoke(code);
            }
            return code;
        }, cts.Token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
    }

    public static CoreSettings BuildSettings(TaskOptions o, string taskId = "")
    {
        return new CoreSettings
        {
            TaskId = taskId ?? "",
            PreserveOriginalFileName = true,
            KeepPartialOnCancelOrFailure = true,
            WorkDir = o.WorkDir,
            Headers = o.Headers,
            Proxy = o.Proxy,
            ProxyMode = o.ProxyMode,
            MaxThreads = o.PerTaskMaxThreads.ToString(),
            MinThreads = o.PerTaskMinThreads.ToString(),
            RetryCount = o.RetryCount > 0 ? o.RetryCount.ToString() : "0",
            TimeOut = o.TimeoutSeconds > 0 ? o.TimeoutSeconds.ToString() : "10",
            BinaryMerge = o.BinaryMerge,
            NoMerge = o.NoMerge,
            DeleteTemp = o.DeleteTemp,
            NoProxy = o.NoProxy,
            AudioOnly = o.AudioOnly,
            ParseOnly = o.ParseOnly,
            FastStart = o.FastStart,
            DisableDate = o.DisableDate,
            DisableCheck = o.DisableCheck,
            EngineMode = o.EngineMode,
            FormatId = o.FormatId,
            CookieFile = o.CookieFile,
            DirectHttpMaxConcurrency = o.DirectHttpMaxConcurrency,
            HlsVodMaxConcurrency = o.HlsVodMaxConcurrency,
            YtdlpConcurrentFragments = o.YtdlpConcurrentFragments,
            YtdlpSpeedLimitBytesPerSecond = o.YtdlpSpeedLimitBytesPerSecond,
            RequireExistingCheckpointMatch = o.RequireExistingCheckpointMatch
        };
    }

    public static void ConfigureCoreSession(AppSettings s)
    {
        if (s == null) return;
        M3u8Core.ConfigureSession(new CoreSessionOptions
        {
            GlobalMaxConcurrentRequests = Math.Clamp(s.GlobalMaxConcurrentRequests, 1, 64),
            PerHostMaxConcurrentRequests = Math.Clamp(s.PerHostMaxConcurrentRequests, 1, 32),
            GlobalSpeedLimitBytesPerSecond = s.GlobalSpeedLimitKBps > 0 ? s.GlobalSpeedLimitKBps * 1024L : 0L
        });
    }

    private sealed class ProgressSink : IProgress<CoreProgress>
    {
        private readonly Action<CoreProgress> _handler;
        public ProgressSink(Action<CoreProgress> handler) => _handler = handler;
        public void Report(CoreProgress value) => _handler?.Invoke(value);
    }
}
