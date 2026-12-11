using System.IO;
using System.Security.Cryptography;
using KTM3u8DL.Models;
using KTM3u8Downloader;

namespace KTM3u8DL.Services;

public enum HashCompareStatus
{
    NoExpected,
    InvalidExpected,
    Match,
    Mismatch
}

public static class FileHashService
{
    private static readonly HashSet<string> DirectExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".flv", ".mkv", ".webm", ".mov", ".avi", ".ts", ".mp3", ".m4a", ".aac", ".wav", ".ogg",
        ".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz", ".zst", ".iso", ".img", ".dmg", ".cab",
        ".exe", ".msi", ".apk", ".deb", ".rpm", ".pkg", ".appimage",
        ".safetensors", ".ckpt", ".gguf", ".pt", ".pth", ".onnx", ".bin", ".model", ".weights",
        ".pkl", ".h5", ".parquet"
    };

    public static async Task<string> ComputeSha256Async(
        string filePath,
        IProgress<double> progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("找不到目标文件", filePath);

        const int bufferSize = 1024 * 1024; // 1 MiB 流式读取，避免大文件占内存
        var buffer = new byte[bufferSize];
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize, useAsync: true);

        long total = fs.Length;
        long readTotal = 0;
        int n;
        while ((n = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            sha.AppendData(buffer, 0, n);
            readTotal += n;
            if (total > 0)
                progress?.Report(Math.Clamp(readTotal * 100.0 / total, 0, 100));
        }

        progress?.Report(100);
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public static HashCompareStatus CompareHash(string computedHex, string expectedInput)
    {
        if (string.IsNullOrWhiteSpace(expectedInput))
            return HashCompareStatus.NoExpected;

        string cleaned = expectedInput.Trim();
        if (cleaned.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[7..];
        cleaned = cleaned.Replace(" ", "").Replace("-", "").Replace("\r", "").Replace("\n", "").Trim();

        if (cleaned.Length != 64 || !cleaned.All(Uri.IsHexDigit))
            return HashCompareStatus.InvalidExpected;

        return string.Equals(computedHex?.Trim(), cleaned, StringComparison.OrdinalIgnoreCase)
            ? HashCompareStatus.Match
            : HashCompareStatus.Mismatch;
    }

    /// <summary>
    /// 纯本地快速预判输入类型（不发任何网络请求），用于拖拽/粘贴即时预览。
    /// </summary>
    public static string ClassifyInputLocally(string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine)) return "未知";
        string line = rawLine.Trim();
        int pipe = line.IndexOf('|');
        if (pipe > 0 && pipe < line.Length - 1)
        {
            string right = line[(pipe + 1)..].Trim();
            if (right.StartsWith("http", StringComparison.OrdinalIgnoreCase) || File.Exists(right))
                line = right;
        }

        if (File.Exists(line)) return "本地文件";

        if (Uri.TryCreate(line, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            string path = Uri.UnescapeDataString(uri.AbsolutePath);
            string ext = Path.GetExtension(path);
            if (ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".mpd", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(".mpd", StringComparison.OrdinalIgnoreCase))
                return "HLS/DASH 流媒体";

            if (DirectExts.Contains(ext) || IsLikelyArchiveVolume(path))
                return "直链媒体/大文件";

            return "网站视频/通用链接";
        }

        return "本地/其他输入";
    }

    public static string BuildBatchLocalPreview(IEnumerable<string> lines)
    {
        var list = lines?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? new List<string>();
        if (list.Count == 0) return "";
        var groups = list.GroupBy(ClassifyInputLocally)
            .Select(g => list.Count == 1 ? g.Key : $"{g.Key} ×{g.Count()}");
        return $"本地预判（{list.Count} 条）：" + string.Join(" · ", groups);
    }

    public static (NetworkProxyMode EffectiveMode, string EffectiveProxy, bool EffectiveNoProxy) ResolveEffectiveProxy(
        NetworkProxyMode taskMode,
        string taskProxy,
        AppSettings appSettings)
    {
        if (taskMode == NetworkProxyMode.Direct)
            return (NetworkProxyMode.Direct, "", true);
        if (taskMode == NetworkProxyMode.SystemProxy)
            return (NetworkProxyMode.SystemProxy, "", false);
        if (taskMode == NetworkProxyMode.Custom)
            return (NetworkProxyMode.Custom, (taskProxy ?? "").Trim(), false);

        // Inherit: 展开应用全局配置
        if (appSettings == null)
            return (NetworkProxyMode.SystemProxy, "", false);

        if (appSettings.ProxyMode == NetworkProxyMode.Direct || (appSettings.ProxyMode == NetworkProxyMode.Inherit && appSettings.NoProxy))
            return (NetworkProxyMode.Direct, "", true);
        if (appSettings.ProxyMode == NetworkProxyMode.SystemProxy)
            return (NetworkProxyMode.SystemProxy, "", false);
        if (appSettings.ProxyMode == NetworkProxyMode.Custom)
            return (NetworkProxyMode.Custom, (appSettings.Proxy ?? "").Trim(), false);

        string appProxy = (appSettings.Proxy ?? "").Trim();
        return string.IsNullOrWhiteSpace(appProxy)
            ? (NetworkProxyMode.SystemProxy, "", false)
            : (NetworkProxyMode.Custom, appProxy, false);
    }

    public static string FormatProxyModeLabel(NetworkProxyMode mode, string proxy = "")
    {
        return mode switch
        {
            NetworkProxyMode.Direct => "直连 (不走代理)",
            NetworkProxyMode.SystemProxy => "系统代理",
            NetworkProxyMode.Custom => string.IsNullOrWhiteSpace(proxy) ? "自定义代理 (未填写)" : $"自定义代理 ({proxy})",
            _ => "跟随全局设置"
        };
    }

    private static bool IsLikelyArchiveVolume(string path)
    {
        string ext = Path.GetExtension(path);
        if (ext.Length == 4 && char.IsAsciiDigit(ext[1]) && char.IsAsciiDigit(ext[2]) && char.IsAsciiDigit(ext[3]) && ext != ".000")
            return true;
        return path.EndsWith(".rar", StringComparison.OrdinalIgnoreCase)
            || (ext.Length == 4 && (ext[1] is 'z' or 'Z' or 'r' or 'R') && char.IsAsciiDigit(ext[2]) && char.IsAsciiDigit(ext[3]));
    }
}
