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

        string baseName = string.IsNullOrWhiteSpace(explicitName)
            ? ExtractName(source)
            : SanitizeName(explicitName);

        int seq = Interlocked.Increment(ref _seq);
        string saveName = $"{baseName}_{DateTime.Now:yyyyMMdd_HHmmss}_q{seq}";
        string workDir = string.IsNullOrWhiteSpace(options.WorkDir)
            ? AppPaths.DefaultDownloadsDir
            : options.WorkDir.Trim();

        return new DownloadTaskItem
        {
            Source = source,
            Name = baseName,
            SaveName = saveName,
            WorkDir = workDir,
            TaskDir = Path.Combine(workDir, saveName),
            Options = options
        };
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
    private int _maxConcurrent = 2;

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
        task.Core.LineReceived += (line, isError) => Line?.Invoke(task, line, isError);
        task.Core.ProgressReceived += p => Progress?.Invoke(task, p);
        lock (_sync) _pending.Enqueue(task);
        Changed?.Invoke(task);
        Pump();
    }

    private void Pump()
    {
        var toStart = new List<DownloadTaskItem>();
        lock (_sync)
        {
            while (_running.Count < MaxConcurrent && _pending.Count > 0)
            {
                var task = _pending.Dequeue();
                _running.Add(task);
                toStart.Add(task);
            }
        }

        foreach (var task in toStart)
            _ = Run(task);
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

            code = await task.Core.StartAsync(task.Source, task.Options, task.SaveName);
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
            lock (_sync) _running.Remove(task);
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

    public bool RemovePending(DownloadTaskItem task)
    {
        lock (_sync)
        {
            if (!_pending.Contains(task)) return false;
            var keep = _pending.Where(x => !ReferenceEquals(x, task));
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
