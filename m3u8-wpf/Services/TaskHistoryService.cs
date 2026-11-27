using System.IO;
using System.Text.Json;
using KTM3u8DL.Models;
using KTM3u8Downloader;

namespace KTM3u8DL.Services;

/// <summary>
/// P0 任务历史持久化：保存在配置目录 tasks_history.json，重启后恢复已完成/未完成记录。
/// </summary>
public static class TaskHistoryService
{
    private static readonly string HistoryPath = Path.Combine(AppPaths.ConfigDir, "tasks_history.json");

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
                // 若上次退出时任务仍处于运行中，重启后统一标记为已停止（可随时手动兜底合并或重试）
                string status = r.Status is "排队中" or "启动中" or "解析中" or "下载中" or "合并中" or "兜底合并中" or "手动合并中"
                    ? "已停止"
                    : r.Status;

                result.Add(new DownloadTaskItem
                {
                    Id = r.Id,
                    Source = r.Source,
                    Name = r.Name,
                    SaveName = r.SaveName,
                    TaskDir = r.TaskDir,
                    WorkDir = r.WorkDir,
                    Status = status,
                    Expected = r.Expected,
                    Done = r.Done,
                    ProgressPercent = r.ProgressPercent,
                    Message = status == "已停止" && r.Status != "已停止" ? "上次未完成（可手动兜底合并或重试）" : r.Message,
                    OutputFilePath = r.OutputFilePath,
                    ResolutionTag = r.ResolutionTag,
                    DurationText = r.DurationText,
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

            var records = items.Select(t => new TaskHistoryRecord
            {
                Id = t.Id,
                Source = t.Source,
                Name = t.Name,
                SaveName = t.SaveName,
                TaskDir = t.TaskDir,
                WorkDir = t.WorkDir,
                Status = t.Status,
                Expected = t.Expected,
                Done = t.Done,
                ProgressPercent = t.ProgressPercent,
                Message = t.Message,
                OutputFilePath = t.OutputFilePath,
                ResolutionTag = t.ResolutionTag,
                DurationText = t.DurationText,
                AddedAt = t.AddedAt,
                Options = t.Options
            }).ToList();

            File.WriteAllText(HistoryPath, JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 忽略保存异常
        }
    }
}
