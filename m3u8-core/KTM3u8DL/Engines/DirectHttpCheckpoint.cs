using System;
using System.IO;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace KTM3u8Downloader.Engines;

internal sealed class DirectHttpCheckpoint
{
    public int Version { get; set; } = 1;
    public string FileName { get; set; }
    public long Length { get; set; }
    public long ChunkSize { get; set; }
    public int ChunkCount { get; set; }
    public byte[] Completed { get; set; }
    public string ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public string Source { get; set; }
    public string Target { get; set; }

    public bool IsComplete(int index) => (Completed[index / 8] & (1 << (index % 8))) != 0;

    public void MarkComplete(int index) => Completed[index / 8] |= (byte)(1 << (index % 8));

    public long ChunkLength(int index) => Math.Min(ChunkSize, Length - index * ChunkSize);

    public bool HasValidator() => ETag != null || LastModified.HasValue;

    public DirectHttpCheckpointInfo GetInfo()
    {
        var info = new DirectHttpCheckpointInfo { FileName = FileName, TotalBytes = Length, TotalChunks = ChunkCount };
        for (int index = 0; index < ChunkCount; index++)
        {
            if (!IsComplete(index))
                continue;
            info.CompletedChunks++;
            info.DownloadedBytes += ChunkLength(index);
        }
        return info;
    }

    public static long DivideUp(long dividend, long divisor) => (dividend - 1) / divisor + 1;

    public static string ResourceKey(Uri uri) =>
        Hash(uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped));

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static bool Exists(string workDir, string taskId) =>
        !string.IsNullOrWhiteSpace(taskId) && new Paths(workDir, taskId).Load() != null;

    public static void Cleanup(string workDir, string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return;
        var paths = new Paths(workDir, taskId);
        if (!Directory.Exists(paths.DirectoryPath))
            return;
        using var lease = paths.Lock();
        paths.Reset();
    }

    internal sealed class Paths
    {
        public string DirectoryPath { get; }
        public string Part { get; }
        public string State { get; }
        public string ResumeStaging => Part + ".resume";
        private string Staging => State + ".tmp";
        private readonly string lockPath;

        public Paths(string workDir, string taskId)
        {
            DirectoryPath = Path.GetFullPath(string.IsNullOrWhiteSpace(workDir) ? AppPaths.DefaultDownloadsDir : workDir);
            // Safe identifiers retain their spelling. Hash other identifiers without ever using them as path components.
            bool safe = taskId.Length is > 0 and <= 100;
            foreach (char c in taskId)
                safe &= char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
            string name = safe ? taskId : "~" + Hash(taskId);
            string stem = Path.Combine(DirectoryPath, ".ktdl-" + name);
            Part = stem + ".part";
            State = stem + ".state.json";
            lockPath = stem + ".lock";
        }

        public SafeFileHandle Lock() => File.OpenHandle(lockPath, FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, FileOptions.DeleteOnClose);

        public DirectHttpCheckpoint Load()
        {
            try
            {
                using var stream = new FileStream(State, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var state = JsonSerializer.Deserialize<DirectHttpCheckpoint>(stream);
                if (state == null || state.Version != 1 || string.IsNullOrWhiteSpace(state.FileName) ||
                    state.Length <= 0 || state.ChunkSize <= 0 ||
                    state.ChunkCount != DivideUp(state.Length, state.ChunkSize) ||
                    state.Completed?.LongLength != DivideUp(state.ChunkCount, 8) || !state.HasValidator() ||
                    (state.ETag != null && (!EntityTagHeaderValue.TryParse(state.ETag, out var tag) ||
                                           tag.IsWeak || tag == EntityTagHeaderValue.Any)) ||
                    state.Source?.Length != 64 || state.Target?.Length != 64 ||
                    new FileInfo(Part).Length != state.Length)
                    return null;
                return state;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        public void Save(DirectHttpCheckpoint state)
        {
            using (var stream = new FileStream(Staging, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, state);
                stream.Flush(flushToDisk: true);
            }
            File.Move(Staging, State, overwrite: true);
        }

        public void Reset()
        {
            File.Delete(State);
            File.Delete(Part);
            File.Delete(Staging);
            File.Delete(ResumeStaging);
        }
    }
}
