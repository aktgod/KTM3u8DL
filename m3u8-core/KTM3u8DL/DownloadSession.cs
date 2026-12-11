using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace KTM3u8Downloader;

public sealed class CoreSessionOptions
{
    public int GlobalMaxConcurrentRequests { get; set; } = 16;
    public int PerHostMaxConcurrentRequests { get; set; } = 8;
    public long GlobalSpeedLimitBytesPerSecond { get; set; }
}

internal sealed class DownloadSession
{
    internal static DownloadSession Shared { get; } = new();

    private readonly object gate = new();
    private readonly Dictionary<string, int> hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> waiting = new();
    private CoreSessionOptions options = new();
    private TaskCompletionSource changed = NewSignal();
    private int active;
    private double tokens;
    private long refillAt = Stopwatch.GetTimestamp();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Wake()
    {
        var previous = changed;
        changed = NewSignal();
        previous.TrySetResult();
    }

    public CoreSessionOptions Snapshot()
    {
        lock (gate)
        {
            return new CoreSessionOptions
            {
                GlobalMaxConcurrentRequests = options.GlobalMaxConcurrentRequests,
                PerHostMaxConcurrentRequests = options.PerHostMaxConcurrentRequests,
                GlobalSpeedLimitBytesPerSecond = options.GlobalSpeedLimitBytesPerSecond
            };
        }
    }

    public void Configure(CoreSessionOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (gate)
        {
            Refill();
            options = new CoreSessionOptions
            {
                GlobalMaxConcurrentRequests = Math.Clamp(value.GlobalMaxConcurrentRequests, 1, 64),
                PerHostMaxConcurrentRequests = Math.Clamp(value.PerHostMaxConcurrentRequests, 1, 32),
                GlobalSpeedLimitBytesPerSecond = Math.Max(0, value.GlobalSpeedLimitBytesPerSecond)
            };
            tokens = Math.Min(tokens, Capacity);
            Wake();
        }
    }

    public int EffectiveLimit(int taskLimit, int hostCount)
    {
        lock (gate)
            return Math.Min(taskLimit, Math.Min(options.GlobalMaxConcurrentRequests,
                options.PerHostMaxConcurrentRequests * Math.Clamp(hostCount, 1, 64)));
    }

    public async ValueTask<Lease> AcquireAsync(Uri uri, DownloadMetrics metrics, CancellationToken ct)
    {
        var host = uri.IdnHost;
        LinkedListNode<string> request = null;
        bool coolingDown = false;
        try
        {
            while (true)
            {
                Task signal;
                TimeSpan? cooldown = null;
                bool enteredCooldown = false;
                lock (gate)
                {
                    ct.ThrowIfCancellationRequested();
                    long now = Stopwatch.GetTimestamp();
                    if (cooldowns.GetValueOrDefault(host) > now)
                    {
                        if (request != null)
                        {
                            waiting.Remove(request);
                            request = null;
                            Wake();
                        }
                        enteredCooldown = !coolingDown;
                        coolingDown = true;
                        cooldown = Stopwatch.GetElapsedTime(now, cooldowns[host]);
                    }
                    else
                    {
                        cooldowns.Remove(host);
                        if (coolingDown)
                            metrics?.EndCooldown();
                        coolingDown = false;
                        request ??= waiting.AddLast(host);
                        if (active < options.GlobalMaxConcurrentRequests)
                        {
                            var eligible = waiting.First;
                            while (eligible != null &&
                                (hosts.GetValueOrDefault(eligible.Value) >= options.PerHostMaxConcurrentRequests ||
                                 cooldowns.GetValueOrDefault(eligible.Value) > now))
                                eligible = eligible.Next;
                            if (eligible == request)
                            {
                                waiting.Remove(request);
                                active++;
                                hosts[host] = hosts.GetValueOrDefault(host) + 1;
                                metrics?.RequestStarted();
                                Wake();
                                return new Lease(this, host, metrics);
                            }
                        }
                    }
                    signal = changed.Task;
                }
                if (enteredCooldown)
                    metrics?.BeginCooldown();
                if (cooldown is TimeSpan remaining)
                {
                    var delay = remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining;
                    try { await signal.WaitAsync(delay, ct).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                }
                else
                    await signal.WaitAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (gate)
            {
                if (request?.List != null)
                {
                    waiting.Remove(request);
                    Wake();
                }
            }
            if (coolingDown)
                metrics?.EndCooldown();
        }
    }

    private void RegisterCooldown(string host, RetryConditionHeaderValue retryAfter)
    {
        var duration = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow;
        if (duration is not { } delay || delay <= TimeSpan.Zero)
            return;

        lock (gate)
        {
            long now = Stopwatch.GetTimestamp();
            long deadline = now + (long)Math.Ceiling(Math.Min(120, delay.TotalSeconds) * Stopwatch.Frequency);
            if (deadline <= cooldowns.GetValueOrDefault(host))
                return;
            foreach (var entry in cooldowns)
            {
                if (entry.Value <= now)
                    cooldowns.Remove(entry.Key);
            }
            cooldowns[host] = deadline;
            Wake();
        }
    }

    private void Release(string host)
    {
        lock (gate)
        {
            active--;
            if (hosts[host] == 1)
                hosts.Remove(host);
            else
                hosts[host]--;
            Wake();
        }
    }

    private double Capacity => Math.Max(1, options.GlobalSpeedLimitBytesPerSecond / 4.0);

    private void Refill()
    {
        long now = Stopwatch.GetTimestamp();
        tokens = Math.Min(Capacity, tokens + Stopwatch.GetElapsedTime(refillAt, now).TotalSeconds *
            options.GlobalSpeedLimitBytesPerSecond);
        refillAt = now;
    }

    private async ValueTask<(int Bytes, bool Limited)> ReserveAsync(int length, CancellationToken ct)
    {
        while (true)
        {
            Task signal;
            TimeSpan delay;
            lock (gate)
            {
                ct.ThrowIfCancellationRequested();
                long rate = options.GlobalSpeedLimitBytesPerSecond;
                if (rate == 0)
                    return (length, false);
                Refill();
                int target = (int)Math.Min(length, Math.Clamp(rate / 20, 1, 32 * 1024));
                if (tokens >= target)
                {
                    int grant = (int)Math.Min(length, tokens);
                    tokens -= grant;
                    return (grant, true);
                }
                delay = TimeSpan.FromMilliseconds(Math.Max(1, (target - tokens) * 1000 / rate));
                signal = changed.Task;
            }
            try { await signal.WaitAsync(delay, ct).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    public async ValueTask<int> ReadAsync(Stream stream, Memory<byte> buffer, TimeSpan timeout,
        DownloadMetrics metrics, CancellationToken ct)
    {
        // Time spent waiting for bandwidth is outside the socket-read timeout.
        var reservation = await ReserveAsync(buffer.Length, ct).ConfigureAwait(false);
        int read = 0;
        try
        {
            using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readTimeout.CancelAfter(timeout);
            try
            {
                read = await stream.ReadAsync(buffer[..reservation.Bytes], readTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("读取响应超时");
            }
            metrics?.Received(read);
            return read;
        }
        finally
        {
            if (reservation.Limited && read < reservation.Bytes)
            {
                lock (gate)
                {
                    Refill();
                    tokens = Math.Min(Capacity, tokens + reservation.Bytes - read);
                    Wake();
                }
            }
        }
    }

    internal sealed class Lease(DownloadSession session, string host, DownloadMetrics metrics) : IDisposable
    {
        private DownloadSession owner = session;

        public void Dispose()
        {
            var releasing = Interlocked.Exchange(ref owner, null);
            if (releasing == null)
                return;
            metrics?.RequestEnded();
            releasing.Release(host);
        }
    }

    internal sealed class Response(HttpResponseMessage message, Lease lease, Uri targetUri) : IDisposable
    {
        public HttpResponseMessage Message { get; } = message;
        public Uri TargetUri { get; } = targetUri;
        public void Dispose()
        {
            Message.Dispose();
            lease.Dispose();
        }
    }

    // The supplied client has automatic redirects disabled: each hop gets its own host permit.
    public async Task<Response> SendAsync(HttpClient client, Uri uri, Func<Uri, bool, HttpRequestMessage> createRequest,
        TimeSpan timeout, DownloadMetrics metrics, CancellationToken ct, Action started = null)
    {
        var original = uri;
        for (int redirects = 0; ; redirects++)
        {
            var lease = await AcquireAsync(uri, metrics, ct).ConfigureAwait(false);
            HttpResponseMessage message = null;
            bool handedOff = false;
            try
            {
                if (redirects == 0)
                    started?.Invoke();
                using var request = createRequest(uri, original.Scheme == uri.Scheme &&
                    original.IdnHost == uri.IdnHost && original.Port == uri.Port);
                using var headersTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headersTimeout.CancelAfter(timeout);
                try
                {
                    message = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                        headersTimeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException("等待 HTTP 响应超时");
                }

                if (message.StatusCode == HttpStatusCode.TooManyRequests)
                    RegisterCooldown(uri.IdnHost, message.Headers.RetryAfter);

                if ((int)message.StatusCode is 301 or 302 or 303 or 307 or 308 &&
                    message.Headers.Location is Uri location)
                {
                    if (redirects == 9)
                        throw new HttpRequestException("HTTP 重定向次数过多");
                    uri = new Uri(uri, location);
                    if (uri.Scheme is not ("http" or "https") ||
                        (original.Scheme == "https" && uri.Scheme != "https"))
                        throw new HttpRequestException("HTTP 重定向协议无效");
                    continue;
                }
                var response = new Response(message, lease, uri);
                handedOff = true;
                return response;
            }
            finally
            {
                if (!handedOff)
                {
                    message?.Dispose();
                    lease.Dispose();
                }
            }
        }
    }
}
