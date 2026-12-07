using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

internal sealed class LoopbackServer : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly ConcurrentQueue<Exception> faults = new();
    private readonly Task accept;

    public ConcurrentQueue<Request> Requests { get; } = new();
    public int Port { get; }

    public LoopbackServer(Func<Request, HttpListenerResponse, Task> serve)
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        Port = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        listener.Prefixes.Add(Url("/", "localhost"));
        listener.Prefixes.Add(Url("/", "127.0.0.1"));
        listener.Start();
        accept = AcceptAsync(serve);
    }

    public string Url(string path, string host = "localhost") => $"http://{host}:{Port}{path}";

    private async Task AcceptAsync(Func<Request, HttpListenerResponse, Task> serve)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
            _ = HandleAsync(context, serve);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, Func<Request, HttpListenerResponse, Task> serve)
    {
        try
        {
            var req = context.Request;
            var request = new Request(req.Url!, req.HttpMethod, req.Headers["Range"], req.Headers["Cookie"],
                req.Headers["Authorization"], req.Headers["X-Download-Key"], req.Headers["If-Match"]);
            Requests.Enqueue(request);
            await serve(request, context.Response).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or HttpListenerException or ObjectDisposedException)
        {
            // The client can close a headers-only probe or cancel an in-flight body.
        }
        catch (Exception ex) { faults.Enqueue(ex); }
        finally
        {
            try { context.Response.Close(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        listener.Close();
        accept.GetAwaiter().GetResult();
        if (faults.TryDequeue(out var fault))
            throw new InvalidOperationException("Loopback handler failed.", fault);
    }

    public static async Task FileAsync(Request request, HttpListenerResponse response, byte[] bytes,
        string type = "application/octet-stream", string? tag = "\"stable\"", string? disposition = null,
        bool ignoreRange = false, Func<Stream, byte[], Task>? fullBody = null)
    {
        if (tag != null)
            response.Headers["ETag"] = tag;
        if (disposition != null)
            response.Headers["Content-Disposition"] = disposition;
        response.ContentType = type;

        if (!ignoreRange && request.Range != null)
        {
            var bounds = request.Range["bytes=".Length..].Split('-');
            int start = int.Parse(bounds[0], CultureInfo.InvariantCulture);
            int end = int.Parse(bounds[1], CultureInfo.InvariantCulture);
            int length = end - start + 1;
            response.StatusCode = 206;
            response.Headers["Content-Range"] = $"bytes {start}-{end}/{bytes.Length}";
            response.ContentLength64 = length;
            await response.OutputStream.WriteAsync(bytes.AsMemory(start, length)).ConfigureAwait(false);
            return;
        }

        response.ContentLength64 = bytes.Length;
        if (request.Method == "HEAD")
            return;
        if (fullBody == null)
            await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        else
            await fullBody(response.OutputStream, bytes).ConfigureAwait(false);
    }

    internal sealed record Request(Uri Uri, string Method, string? Range, string? Cookie, string? Authorization,
        string? DownloadKey, string? IfMatch)
    {
        public bool IsChunk => Range is not null and not "bytes=0-0";
        public bool IsFullGet => Method == "GET" && Range == null;
    }
}
