using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;
using System.Text.RegularExpressions;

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
        private static readonly HashSet<string> DirectExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mp4", ".flv", ".mkv", ".webm", ".mov", ".avi", ".ts", ".mp3", ".m4a", ".aac", ".wav", ".ogg",
            ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz", ".zst", ".iso", ".img", ".dmg", ".cab",
            ".exe", ".msi", ".apk", ".deb", ".rpm", ".pkg", ".appimage",
            ".safetensors", ".ckpt", ".gguf", ".pt", ".pth", ".onnx", ".bin", ".model", ".weights",
            ".pkl", ".h5", ".parquet"
        };
        private static readonly Regex ArchiveVolume = new(@"\.(?:part[0-9]+\.rar|[zr][0-9]{2})$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool IsNumericVolume(string path)
        {
            string ext = Path.GetExtension(path);
            return ext.Length == 4 && char.IsAsciiDigit(ext[1]) && char.IsAsciiDigit(ext[2]) &&
                char.IsAsciiDigit(ext[3]) && ext != ".000";
        }

        internal static bool IsVolume(string path) => IsNumericVolume(path) || ArchiveVolume.IsMatch(path);

        public static EngineKind Resolve(string input, CoreSettings settings, CancellationToken ct, IProgress<CoreProgress> progress = null)
        {
            if (settings?.RequireExistingCheckpointMatch == true &&
                DirectHttpCheckpoint.Exists(settings.WorkDir, settings.TaskId))
                return EngineKind.DirectHttp;

            string mode = settings?.EngineMode ?? "Auto";
            if (mode.Equals("HlsDash", StringComparison.OrdinalIgnoreCase)) return EngineKind.HlsDash;
            if (mode.Equals("DirectHttp", StringComparison.OrdinalIgnoreCase)) return EngineKind.DirectHttp;
            if (mode.Equals("Ytdlp", StringComparison.OrdinalIgnoreCase)) return EngineKind.Ytdlp;

            if (string.IsNullOrWhiteSpace(input)) return EngineKind.HlsDash;

            string trimmed = input.Trim();
            if (File.Exists(trimmed)) return EngineKind.HlsDash;

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                string path = Uri.UnescapeDataString(uri.AbsolutePath);
                string ext = Path.GetExtension(path);
                if (ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".mpd", StringComparison.OrdinalIgnoreCase))
                    return EngineKind.HlsDash;

                if (DirectExtensions.Contains(ext) || ArchiveVolume.IsMatch(path))
                    return EngineKind.DirectHttp;

                // Route a known resumable task through DirectHttp even when refreshed credentials are needed.
                if (DirectHttpCheckpoint.Exists(settings.WorkDir, settings.TaskId))
                    return EngineKind.DirectHttp;

                bool numericVolume = IsNumericVolume(path);
                var detected = DirectHttpEngine.PeekEngine(uri, settings, numericVolume, ct, progress);
                if (detected.HasValue)
                    return detected.Value;
                if (ct.IsCancellationRequested)
                    return EngineKind.DirectHttp;
                if (!numericVolume && (path.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                                       path.Contains(".mpd", StringComparison.OrdinalIgnoreCase)))
                    return EngineKind.HlsDash;
                return EngineKind.Ytdlp;
            }

            return EngineKind.HlsDash;
        }

    }
}
