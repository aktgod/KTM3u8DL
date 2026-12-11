using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using KTM3u8DL.Models;
using KTM3u8Downloader;

namespace KTM3u8DL.Services;

/// <summary>
/// P0 任务历史持久化：原子落盘至配置目录 tasks_history.json，脱敏敏感凭证，重启后恢复断点状态。
/// </summary>
public static class TaskHistoryService
{
    private static readonly string HistoryPath = Path.Combine(AppPaths.ConfigDir, "tasks_history.json");
    private static readonly object _ioLock = new();

    private static readonly HashSet<string> SensitiveHeaderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Cookie", "Proxy-Authorization", "X-Api-Key", "X-Auth-Token", "Token"
    };

    private static readonly Regex SensitiveQueryRegex = new(
        @"(?<=[?&])(token|access_token|auth|sig|signature|x-amz-signature|x-amz-credential|x-amz-security-token|apikey|api_key|key|expires_sig)=([^&#]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<DownloadTaskItem> Load()
    {
        var result = new List<DownloadTaskItem>();
        try
        {
            if (!File.Exists(HistoryPath)) return result;
            var records = JsonSerializer.Deserialize<List<TaskHistoryRecord>>(File.ReadAllText(HistoryPath));
            if (records == null) return result;

            int maxId = 0;
            foreach (var r in records)
            {
                if (r.Id > maxId) maxId = r.Id;
                string taskId = string.IsNullOrWhiteSpace(r.TaskId)
                    ? Guid.NewGuid().ToString("N")[..16]
                    : r.TaskId;
                string engineType = string.IsNullOrWhiteSpace(r.EngineType) ? "HlsDash" : r.EngineType;
                var cpInfo = engineType == "DirectHttp" && !string.IsNullOrWhiteSpace(r.WorkDir)
                    ? M3u8Core.GetDirectHttpCheckpointInfo(r.WorkDir, taskId)
                    : null;
                bool hasCheckpoint = cpInfo != null;
                bool canResume = hasCheckpoint && r.Status != "成功";

                string status = r.Status is "排队中" or "启动中" or "解析中" or "下载中" or "合并中" or "兜底合并中" or "手动合并中"
                    ? (canResume ? "已暂停" : "已停止")
                    : (r.Status == "已暂停" && !canResume ? "已停止" : r.Status);

                string message = r.Message;
                if (canResume && status == "已暂停")
                {
                    message = r.SourceRedacted
                        ? "已保留断点（含签名链接已脱敏，请点「更新链接」继续）"
                        : "已保留断点（可点击「继续」恢复下载）";
                }
                else if (status == "已停止" && r.Status != "已停止")
                {
                    message = "上次未完成（可手动兜底合并或重试）";
                }

                result.Add(new DownloadTaskItem
                {
                    Id = r.Id,
                    TaskId = taskId,
                    Source = r.Source,
                    Name = r.Name,
                    SaveName = r.SaveName,
                    HasExplicitSaveName = r.HasExplicitSaveName,
                    SourceRedacted = r.SourceRedacted,
                    TaskDir = r.TaskDir,
                    WorkDir = r.WorkDir,
                    Status = status,
                    EngineType = engineType,
                    CanResume = canResume,
                    Expected = r.Expected,
                    Done = r.Done,
                    ProgressPercent = r.ProgressPercent,
                    Message = message,
                    OutputFilePath = r.OutputFilePath,
                    ResolutionTag = r.ResolutionTag,
                    DurationText = r.DurationText,
                    SourcePageUrl = r.SourcePageUrl ?? "",
                    FailureKind = canResume || status == "失败" ? r.FailureKind : CoreFailureKind.None,
                    HttpStatusCode = canResume || status == "失败" ? r.HttpStatusCode : null,
                    ResumableBytes = cpInfo?.DownloadedBytes ?? (canResume ? r.ResumableBytes : 0),
                    ResumableTotalBytes = cpInfo?.TotalBytes ?? (canResume ? r.ResumableTotalBytes : 0),
                    AddedAt = r.AddedAt,
                    Options = r.Options ?? new TaskOptions()
                });
            }
            DownloadTaskItem.SyncNextId(maxId);
        }
        catch
        {
            // 历史文件损坏时返回空列表
        }
        return result;
    }

    public static void Save(IEnumerable<DownloadTaskItem> items)
    {
        try
        {
            var dir = Path.GetDirectoryName(HistoryPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var records = items.Select(t =>
            {
                string sanitizedSource = RedactSignedUrl(t.Source, out bool urlRedacted);
                return new TaskHistoryRecord
                {
                    Id = t.Id,
                    TaskId = t.TaskId,
                    Source = sanitizedSource,
                    Name = t.Name,
                    SaveName = t.SaveName,
                    HasExplicitSaveName = t.HasExplicitSaveName,
                    SourceRedacted = t.SourceRedacted || urlRedacted,
                    TaskDir = t.TaskDir,
                    WorkDir = t.WorkDir,
                    Status = t.Status,
                    EngineType = t.EngineType,
                    CanResume = t.CanResume,
                    Expected = t.Expected,
                    Done = t.Done,
                    ProgressPercent = t.ProgressPercent,
                    Message = t.Message,
                    OutputFilePath = t.OutputFilePath,
                    ResolutionTag = t.ResolutionTag,
                    DurationText = t.DurationText,
                    SourcePageUrl = t.SourcePageUrl ?? "",
                    FailureKind = t.FailureKind,
                    HttpStatusCode = t.HttpStatusCode,
                    ResumableBytes = t.ResumableBytes,
                    ResumableTotalBytes = t.ResumableTotalBytes,
                    AddedAt = t.AddedAt,
                    Options = CloneSanitizedOptions(t.Options)
                };
            }).ToList();

            string json = JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true });
            lock (_ioLock)
            {
                string tmp = HistoryPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, HistoryPath, overwrite: true);
            }
        }
        catch
        {
            // 忽略保存异常
        }
    }

    private static string RedactSignedUrl(string url, out bool redacted)
    {
        redacted = false;
        if (string.IsNullOrWhiteSpace(url)) return url ?? "";
        if (!SensitiveQueryRegex.IsMatch(url)) return url;
        redacted = true;
        return SensitiveQueryRegex.Replace(url, "$1=***");
    }

    private static TaskOptions CloneSanitizedOptions(TaskOptions src)
    {
        if (src == null) return new TaskOptions();
        return new TaskOptions
        {
            WorkDir = src.WorkDir,
            Headers = SanitizeHeaders(src.Headers),
            Proxy = src.Proxy,
            ProxyMode = src.ProxyMode,
            MaxThreads = src.MaxThreads,
            MinThreads = src.MinThreads,
            RetryCount = src.RetryCount,
            TimeoutSeconds = src.TimeoutSeconds,
            Concurrency = src.Concurrency,
            BinaryMerge = src.BinaryMerge,
            NoMerge = src.NoMerge,
            DeleteTemp = src.DeleteTemp,
            NoProxy = src.NoProxy,
            AudioOnly = src.AudioOnly,
            ParseOnly = src.ParseOnly,
            FastStart = src.FastStart,
            DisableDate = src.DisableDate,
            DisableCheck = src.DisableCheck,
            AutoSalvage = src.AutoSalvage,
            GapPolicy = src.GapPolicy,
            EngineMode = src.EngineMode,
            FormatId = src.FormatId,
            CookieFile = src.CookieFile,
            DirectHttpMaxConcurrency = src.DirectHttpMaxConcurrency,
            HlsVodMaxConcurrency = src.HlsVodMaxConcurrency,
            YtdlpConcurrentFragments = src.YtdlpConcurrentFragments,
            YtdlpSpeedLimitBytesPerSecond = src.YtdlpSpeedLimitBytesPerSecond
        };
    }

    private static string SanitizeHeaders(string headers)
    {
        if (string.IsNullOrWhiteSpace(headers)) return "";
        var parts = headers.Split('|', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(parts.Length);
        foreach (var raw in parts)
        {
            int idx = raw.IndexOf(':');
            if (idx <= 0)
            {
                kept.Add(raw);
                continue;
            }
            string key = raw[..idx].Trim();
            if (SensitiveHeaderNames.Contains(key))
                continue;
            kept.Add(raw.Trim());
        }
        return string.Join("|", kept);
    }
}
