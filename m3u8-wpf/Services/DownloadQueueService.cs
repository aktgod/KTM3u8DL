using System.IO;
using KTM3u8DL.Models;
using KTM3u8Downloader;

namespace KTM3u8DL.Services;

public static class TaskFactory
{
    private static int _seq;

    /// <summary>
    /// 支持 "自定义文件名|https://..." 格式，也支持显式传入 customName。
    /// </summary>
    public static DownloadTaskItem Create(string rawInput, TaskOptions options, string customName = null)
    {
        string source = rawInput.Trim();
        string explicitName = customName?.Trim();

        int pipeIdx = source.IndexOf('|');
        if (pipeIdx > 0 && pipeIdx < source.Length - 1)
        {
            string left = source[..pipeIdx].Trim();
            string right = source[(pipeIdx + 1)..].Trim();
            if (right.StartsWith("http", StringComparison.OrdinalIgnoreCase) || File.Exists(right))
            {
                if (string.IsNullOrWhiteSpace(explicitName))
                    explicitName = left;
                source = right;
            }
        }

        string workDir = string.IsNullOrWhiteSpace(options.WorkDir)
            ? AppPaths.DefaultDownloadsDir
            : options.WorkDir.Trim();

        string taskId = Guid.NewGuid().ToString("N")[..16];
        bool isHlsOrLocal = IsLikelyHlsOrLocal(source, options.EngineMode);
        bool hasExplicitName = !string.IsNullOrWhiteSpace(explicitName);

        string displayName;
        string saveName;
        string taskDir;

        if (isHlsOrLocal)
        {
            string baseName = hasExplicitName
                ? SanitizeName(explicitName)
                : ExtractName(source);
            int seq = Interlocked.Increment(ref _seq);
            displayName = baseName;
            saveName = $"{baseName}_{DateTime.Now:yyyyMMdd_HHmmss}_q{seq}";
            taskDir = Path.Combine(workDir, saveName);
        }
        else
        {
            // 直链/大文件/网站任务：TaskId 与落盘文件名解耦，不加时间戳后缀、不截断 60 字符以保护分卷原名
            string rawFileName = hasExplicitName
                ? SanitizeFileName(explicitName)
                : ExtractOriginalFileName(source);
            displayName = string.IsNullOrWhiteSpace(rawFileName) ? "download" : rawFileName;
            saveName = hasExplicitName ? SanitizeFileName(explicitName) : "";
            taskDir = workDir;
        }

        return new DownloadTaskItem
        {
            TaskId = taskId,
            Source = source,
            Name = displayName,
            SaveName = saveName,
            HasExplicitSaveName = hasExplicitName,
            WorkDir = workDir,
            TaskDir = taskDir,
            EngineType = options.EngineMode == "DirectHttp" ? "DirectHttp"
                : options.EngineMode == "Ytdlp" ? "Ytdlp"
                : isHlsOrLocal ? "HlsDash" : "DirectHttp",
            Options = options
        };
    }

    private static bool IsLikelyHlsOrLocal(string source, string engineMode)
    {
        if (string.Equals(engineMode, "DirectHttp", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(engineMode, "Ytdlp", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(engineMode, "HlsDash", StringComparison.OrdinalIgnoreCase)) return true;
        if (File.Exists(source)) return true;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            string path = uri.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith(".m3u8") || path.EndsWith(".mpd") || path.Contains(".m3u8") || path.Contains(".mpd"))
                return true;
            return false;
        }
        return true;
    }

    private static string ExtractOriginalFileName(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            string last = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath) ?? "");
            string cleaned = SanitizeFileName(last);
            if (!string.IsNullOrWhiteSpace(cleaned)) return cleaned;
            return SanitizeFileName(uri.Host);
        }
        return SanitizeFileName(Path.GetFileName(source));
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        name = name.Replace('/', '_').Replace('\\', '_');
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Replace('|', '_').Replace('?', '_').Replace('*', '_').Trim().Trim('.');
        while (name.Contains("..", StringComparison.Ordinal))
            name = name.Replace("..", "_", StringComparison.Ordinal);
        return name;
    }

    private static string ExtractName(string source)
    {
        string name;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            name = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
        }
        else
        {
            name = Path.GetFileNameWithoutExtension(source);
        }
        return SanitizeName(name);
    }

    public static string SanitizeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) name = "m3u8";
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Replace('|', '_').Replace('?', '_').Replace('*', '_').Trim();
        if (name.Length > 60) name = name[..60];
        return string.IsNullOrWhiteSpace(name) ? "m3u8" : name;
    }
}

public sealed class DownloadQueueService
{
    private readonly object _sync = new();
    private readonly Queue<DownloadTaskItem> _pending = new();
    private readonly List<DownloadTaskItem> _running = new();
    private readonly Dictionary<DownloadTaskItem, Task> _runningExecutions = new();
    private int _maxConcurrent = 2;
    private volatile bool _shuttingDown;

    public Action<DownloadTaskItem> Changed { get; set; } = _ => { };
    public Action<DownloadTaskItem, string, bool> Line { get; set; } = (_, _, _) => { };
    public Action<DownloadTaskItem, CoreProgress> Progress { get; set; } = (_, _) => { };
    public Func<DownloadTaskItem, int, Task> Finished { get; set; } = (_, _) => Task.CompletedTask;

    public int MaxConcurrent
    {
        get => Volatile.Read(ref _maxConcurrent);
        set
        {
            Volatile.Write(ref _maxConcurrent, Math.Max(1, value));
            Pump();
        }
    }

    public void Enqueue(DownloadTaskItem task)
    {
        if (_shuttingDown) return;
        lock (_sync)
        {
            if (_running.Contains(task) || _pending.Contains(task))
                return;
            if (!task.QueueEventsBound)
            {
                task.Core.LineReceived += (line, isError) => Line?.Invoke(task, line, isError);
                task.Core.ProgressReceived += p => Progress?.Invoke(task, p);
                task.QueueEventsBound = true;
            }
            _pending.Enqueue(task);
        }
        Changed?.Invoke(task);
        Pump();
    }

    public void EnqueueResume(DownloadTaskItem task, bool requireCheckpointMatch = false)
    {
        if (_shuttingDown || task == null) return;
        task.Cancelled = false;
        task.Failed = false;
        task.Options.RequireExistingCheckpointMatch = requireCheckpointMatch;
        task.Status = "排队中";
        task.Speed = "";
        task.Message = requireCheckpointMatch ? "正在校验新链接并准备续传..." : "准备续传...";
        Enqueue(task);
    }

    private void Pump()
    {
        if (_shuttingDown) return;
        var toStart = new List<DownloadTaskItem>();
        lock (_sync)
        {
            while (!_shuttingDown && _running.Count < MaxConcurrent && _pending.Count > 0)
            {
                var task = _pending.Dequeue();
                _running.Add(task);
                toStart.Add(task);
            }
        }

        foreach (var task in toStart)
        {
            var exec = Run(task);
            lock (_sync) _runningExecutions[task] = exec;
        }
    }

    private async Task Run(DownloadTaskItem task)
    {
        int code = -1;
        Exception error = null;

        try
        {
            await Task.Delay((task.Id % 3) * 120);

            if (task.Cancelled)
            {
                task.Status = "已停止";
                Changed?.Invoke(task);
                return;
            }

            task.Status = "启动中";
            Changed?.Invoke(task);

            code = await task.Core.StartAsync(task.Source, task.Options, task.SaveName, task.TaskId);
        }
        catch (Exception ex)
        {
            error = ex;
            task.Failed = true;
            task.Message = ex.Message;
            Line?.Invoke(task, ">>> 任务异常: " + ex.Message, true);
        }
        finally
        {
            lock (_sync)
            {
                _running.Remove(task);
                _runningExecutions.Remove(task);
            }
            Changed?.Invoke(task);
            Pump();
        }

        if (error == null)
        {
            await Finished(task, code);
        }
        else
        {
            task.Status = "失败";
            Changed?.Invoke(task);
        }
    }

    public void Stop(DownloadTaskItem task)
    {
        task.Cancelled = true;
        task.Core.Stop();
    }

    public void StopAll()
    {
        DownloadTaskItem[] snapshot;
        lock (_sync) snapshot = _running.ToArray();
        foreach (var task in snapshot) Stop(task);

        lock (_sync)
        {
            foreach (var task in _pending)
            {
                task.Cancelled = true;
                task.Status = "已停止";
                Changed?.Invoke(task);
            }
            _pending.Clear();
        }
    }

    public async Task StopAllAndWaitAsync(TimeSpan timeout)
    {
        _shuttingDown = true;
        Task[] activeExecs;
        lock (_sync) activeExecs = _runningExecutions.Values.ToArray();
        StopAll();
        if (activeExecs.Length == 0) return;
        try
        {
            await Task.WhenAny(Task.WhenAll(activeExecs), Task.Delay(timeout));
        }
        catch
        {
            // 退出阶段忽略取消或收尾异常
        }
    }

    public bool RemovePending(DownloadTaskItem task)
    {
        lock (_sync)
        {
            if (!_pending.Contains(task)) return false;
            var keep = _pending.Where(x => !ReferenceEquals(x, task)).ToList();
            _pending.Clear();
            foreach (var x in keep) _pending.Enqueue(x);
            task.Cancelled = true;
            task.Status = "已停止";
            return true;
        }
    }

    public DownloadTaskItem[] RunningTasks()
    {
        lock (_sync) return _running.ToArray();
    }

    public int PendingCount()
    {
        lock (_sync) return _pending.Count;
    }

    public bool IsRunning(DownloadTaskItem task)
    {
        lock (_sync) return _running.Contains(task);
    }
}
