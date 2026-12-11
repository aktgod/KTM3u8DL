using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;

namespace KTM3u8Downloader;

internal sealed class DownloadMetrics(string engine, int taskLimit, int hostCount = 1, Action onCooldown = null)
{
    private int active;
    private int pending;
    private int retrying;
    private int coolingDown;
    private int failed;
    private long received;
    private long confirmed;
    private string lastError = "";
    private readonly object sampleGate = new();
    private long sampledAt = Stopwatch.GetTimestamp();
    private long sampledBytes;
    private long speed;

    public void RequestStarted() => Interlocked.Increment(ref active);
    public void RequestEnded() => Interlocked.Decrement(ref active);
    public void Received(int bytes) => Interlocked.Add(ref received, bytes);
    public void Confirm(long bytes) => Interlocked.Add(ref confirmed, bytes);
    public long ConfirmedBytes => Interlocked.Read(ref confirmed);
    public void ResetConfirmed() => Interlocked.Exchange(ref confirmed, 0);
    public void SetPending(int count) => Volatile.Write(ref pending, count);
    public void StartedChunk() => Interlocked.Decrement(ref pending);
    public void BeginRetry() => Interlocked.Increment(ref retrying);
    public void EndRetry() => Interlocked.Decrement(ref retrying);
    public bool IsWaitingForCooldown => Volatile.Read(ref coolingDown) > 0;
    public void BeginCooldown()
    {
        Interlocked.Increment(ref coolingDown);
        onCooldown?.Invoke();
    }
    public void EndCooldown() => Interlocked.Decrement(ref coolingDown);
    public void Failed() => Interlocked.Increment(ref failed);
    public void Error(Exception ex) => Volatile.Write(ref lastError, Summarize(ex));

    // Transport exception messages can contain signed URLs and local paths.
    internal static string Summarize(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        InvalidDataException => "响应内容或字节范围校验失败",
        TimeoutException => "网络响应超时",
        IOException => "读取或写入失败",
        HttpRequestException => "HTTP 请求失败",
        OperationCanceledException => "操作已取消",
        _ => "下载操作失败"
    };

    public CoreProgress Apply(CoreProgress progress)
    {
        lock (sampleGate)
        {
            long now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(sampledAt, now).TotalSeconds;
            if (elapsed >= 0.25)
            {
                long current = Interlocked.Read(ref received);
                speed = (long)((current - sampledBytes) / elapsed);
                sampledBytes = current;
                sampledAt = now;
            }
            progress.BytesPerSecond = speed;
        }
        progress.Engine = engine;
        progress.ActiveRequests = Volatile.Read(ref active);
        progress.EffectiveConcurrency = DownloadSession.Shared.EffectiveLimit(taskLimit, hostCount);
        progress.BytesDownloaded = Interlocked.Read(ref confirmed);
        progress.PendingChunks = Volatile.Read(ref pending);
        progress.RetryingChunks = Volatile.Read(ref retrying);
        progress.FailedChunks = Volatile.Read(ref failed);
        progress.LastError = Volatile.Read(ref lastError);
        return progress;
    }
}
