using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;

namespace KTM3u8Downloader.Engines
{
    public enum EngineKind
    {
        HlsDash,
        DirectHttp,
        Ytdlp
    }

    internal static class EngineRouter
    {
        private static readonly string[] DirectExtensions =
        {
            ".mp4", ".flv", ".mkv", ".webm", ".mov", ".avi", ".ts", ".mp3", ".m4a", ".aac", ".wav", ".ogg"
        };

        public static EngineKind Resolve(string input, CoreSettings settings)
        {
            string mode = settings?.EngineMode ?? "Auto";
            if (mode.Equals("HlsDash", StringComparison.OrdinalIgnoreCase)) return EngineKind.HlsDash;
            if (mode.Equals("DirectHttp", StringComparison.OrdinalIgnoreCase)) return EngineKind.DirectHttp;
            if (mode.Equals("Ytdlp", StringComparison.OrdinalIgnoreCase)) return EngineKind.Ytdlp;

            if (string.IsNullOrWhiteSpace(input)) return EngineKind.HlsDash;

            string trimmed = input.Trim();
            if (File.Exists(trimmed)) return EngineKind.HlsDash;

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            {
                string path = uri.AbsolutePath.ToLowerInvariant();
                if (path.EndsWith(".m3u8") || path.EndsWith(".mpd") || path.Contains(".m3u8") || path.Contains(".mpd"))
                    return EngineKind.HlsDash;

                if (DirectExtensions.Any(ext => path.EndsWith(ext)))
                    return EngineKind.DirectHttp;

                if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                {
                    // 若未安装 yt-dlp，或动态 URL 响应本身是流媒体/视频直链，尝试通过轻量化 HEAD 探测 Content-Type
                    string ct = TryPeekContentType(trimmed, settings);
                    if (!string.IsNullOrEmpty(ct))
                    {
                        if (ct.Contains("mpegurl") || ct.Contains("dash+xml")) return EngineKind.HlsDash;
                        if (ct.StartsWith("video/") || ct.StartsWith("audio/") || ct.Contains("octet-stream"))
                            return EngineKind.DirectHttp;
                    }
                    return EngineKind.Ytdlp;
                }
            }

            return EngineKind.HlsDash;
        }

        private static string TryPeekContentType(string url, CoreSettings settings)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                using var client = DirectHttpEngine.CreateClient(settings ?? new CoreSettings(), 4);
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                using var resp = client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
                return resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            }
            catch
            {
                return "";
            }
        }
    }
}
