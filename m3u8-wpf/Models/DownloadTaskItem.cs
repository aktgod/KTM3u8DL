using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using KTM3u8Downloader;

namespace KTM3u8DL.Models;

public sealed class TaskOptions
{
    public string WorkDir { get; set; } = "";
    public string Headers { get; set; } = "";
    public string Proxy { get; set; } = "";
    public NetworkProxyMode ProxyMode { get; set; } = NetworkProxyMode.Inherit;

    public int MaxThreads { get; set; } = 32;
    public int MinThreads { get; set; } = 16;
    public int RetryCount { get; set; } = 15;
    public int TimeoutSeconds { get; set; } = 10;
    public int Concurrency { get; set; } = 2;

    public bool BinaryMerge { get; set; }
    public bool NoMerge { get; set; }
    public bool DeleteTemp { get; set; }
    public bool NoProxy { get; set; }
    public bool AudioOnly { get; set; }
    public bool ParseOnly { get; set; }
    public bool FastStart { get; set; }
    public bool DisableDate { get; set; }
    public bool DisableCheck { get; set; }

    public bool AutoSalvage { get; set; } = true;
    public GapPolicy GapPolicy { get; set; } = GapPolicy.SkipGaps;
    public string EngineMode { get; set; } = "Auto";
    public string FormatId { get; set; } = "";
    public string CookieFile { get; set; } = "";

    public int? DirectHttpMaxConcurrency { get; set; }
    public int? HlsVodMaxConcurrency { get; set; }
    public int? YtdlpConcurrentFragments { get; set; }
    public long? YtdlpSpeedLimitBytesPerSecond { get; set; }
    public bool RequireExistingCheckpointMatch { get; set; }

    public int PerTaskMaxThreads => Math.Max(2, MaxThreads / Math.Max(1, Concurrency));

    public int PerTaskMinThreads
    {
        get
        {
            int max = PerTaskMaxThreads;
            return Math.Clamp(MinThreads / Math.Max(1, Concurrency), 1, max);
        }
    }
}

public sealed class DownloadTaskItem : INotifyPropertyChanged
{
    private static int _nextId;

    private string _status = "排队中";
    private int _expected;
    private int _done;
    private double _progressPercent;
    private string _speed = "";
    private string _message = "";
    private string _outputFilePath = "";
    private bool _merging;
    private string _resolutionTag = "";
    private string _durationText = "";
    private string _engineType = "HlsDash";
    private string _progressTextOverride = "";
    private string _threadInfo = "";
    private string _lastError = "";
    private bool _canResume;
    private string _name = "";
    private string _sourcePageUrl = "";
    private CoreFailureKind _failureKind = CoreFailureKind.None;
    private int? _httpStatusCode;
    private long _resumableBytes;
    private long _resumableTotalBytes;

    public event PropertyChangedEventHandler PropertyChanged;

    public int Id { get; set; } = Interlocked.Increment(ref _nextId);
    public string TaskId { get; set; } = Guid.NewGuid().ToString("N")[..16];
    public string Source { get; set; } = "";
    public string Name
    {
        get => _name;
        set
        {
            if (SetField(ref _name, value ?? ""))
                OnPropertyChanged(nameof(DisplayName));
        }
    }
    public string SaveName { get; set; } = "";
    public bool HasExplicitSaveName { get; set; }
    public bool SourceRedacted { get; set; }
    public string TaskDir { get; set; } = "";
    public string WorkDir { get; set; } = "";
    public TaskOptions Options { get; set; } = new();
    public DateTime AddedAt { get; set; } = DateTime.Now;

    public string ResolutionTag
    {
        get => _resolutionTag;
        set => SetField(ref _resolutionTag, value);
    }

    public string DurationText
    {
        get => _durationText;
        set => SetField(ref _durationText, value);
    }

    public string EngineType
    {
        get => _engineType;
        set
        {
            if (SetField(ref _engineType, value))
            {
                OnPropertyChanged(nameof(CanImmediateSalvage));
                OnPropertyChanged(nameof(CanUpdateUrlAndResume));
                OnPropertyChanged(nameof(CanRecaptureFromSource));
                OnPropertyChanged(nameof(RecoveryHint));
            }
        }
    }

    public string ProgressTextOverride
    {
        get => _progressTextOverride;
        set
        {
            if (SetField(ref _progressTextOverride, value))
                OnPropertyChanged(nameof(SegmentText));
        }
    }

    public string Status
    {
        get => _status;
        set
        {
            if (SetField(ref _status, value))
            {
                OnPropertyChanged(nameof(IsFinished));
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(IsSuccess));
                OnPropertyChanged(nameof(CanImmediateSalvage));
                OnPropertyChanged(nameof(CanOpenOutput));
                OnPropertyChanged(nameof(IsIndeterminate));
                OnPropertyChanged(nameof(CanResumeNow));
                OnPropertyChanged(nameof(CanUpdateUrlAndResume));
                OnPropertyChanged(nameof(CanRecaptureFromSource));
                OnPropertyChanged(nameof(RecoveryHint));
            }
        }
    }

    public int Expected
    {
        get => _expected;
        set
        {
            if (SetField(ref _expected, value))
                OnPropertyChanged(nameof(SegmentText));
        }
    }

    public int Done
    {
        get => _done;
        set
        {
            if (SetField(ref _done, value))
                OnPropertyChanged(nameof(SegmentText));
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        set => SetField(ref _progressPercent, value);
    }

    public string Speed
    {
        get => _speed;
        set => SetField(ref _speed, value);
    }

    public string Message
    {
        get => _message;
        set => SetField(ref _message, value);
    }

    public string ThreadInfo
    {
        get => _threadInfo;
        set => SetField(ref _threadInfo, value);
    }

    public string LastError
    {
        get => _lastError;
        set => SetField(ref _lastError, value);
    }

    public bool CanResume
    {
        get => _canResume;
        set
        {
            if (SetField(ref _canResume, value))
            {
                OnPropertyChanged(nameof(CanResumeNow));
                OnPropertyChanged(nameof(CanUpdateUrlAndResume));
                OnPropertyChanged(nameof(CanRecaptureFromSource));
                OnPropertyChanged(nameof(RecoveryHint));
            }
        }
    }

    public string SourcePageUrl
    {
        get => _sourcePageUrl;
        set
        {
            if (SetField(ref _sourcePageUrl, value ?? ""))
            {
                OnPropertyChanged(nameof(CanRecaptureFromSource));
                OnPropertyChanged(nameof(RecoveryHint));
            }
        }
    }

    public CoreFailureKind FailureKind
    {
        get => _failureKind;
        set
        {
            if (SetField(ref _failureKind, value))
                OnPropertyChanged(nameof(RecoveryHint));
        }
    }

    public int? HttpStatusCode
    {
        get => _httpStatusCode;
        set
        {
            if (SetField(ref _httpStatusCode, value))
                OnPropertyChanged(nameof(RecoveryHint));
        }
    }

    public long ResumableBytes
    {
        get => _resumableBytes;
        set
        {
            if (SetField(ref _resumableBytes, Math.Max(0, value)))
                OnPropertyChanged(nameof(RecoveryHint));
        }
    }

    public long ResumableTotalBytes
    {
        get => _resumableTotalBytes;
        set
        {
            if (SetField(ref _resumableTotalBytes, Math.Max(0, value)))
                OnPropertyChanged(nameof(RecoveryHint));
        }
    }

    public string OutputFilePath
    {
        get => _outputFilePath;
        set
        {
            if (SetField(ref _outputFilePath, value))
                OnPropertyChanged(nameof(CanOpenOutput));
        }
    }

    public bool Merging
    {
        get => _merging;
        set
        {
            if (SetField(ref _merging, value))
                OnPropertyChanged(nameof(CanImmediateSalvage));
        }
    }

    [JsonIgnore] public bool Failed { get; set; }
    [JsonIgnore] public bool Cancelled { get; set; }
    [JsonIgnore] public bool ImmediateSalvageRequested { get; set; }
    [JsonIgnore] public bool QueueEventsBound { get; set; }
    [JsonIgnore] public Services.CoreRunner Core { get; } = new();
    [JsonIgnore] public ObservableCollection<string> Logs { get; } = new();

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"任务 {Id}" : Name;

    public string SegmentText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ProgressTextOverride))
                return ProgressTextOverride;
            if (EngineType is not ("HlsDash" or "HlsVod"))
                return ProgressPercent > 0 ? $"{ProgressPercent:0.0}%" : "-";
            return Expected > 0
                ? $"{Math.Min(Done, Expected)} / {Expected} 片"
                : (Done > 0 ? $"{Done} 片" : "-");
        }
    }

    public bool IsFinished => Status is "成功" or "失败" or "已停止" or "已暂停" or "部分完成" or "已检查缺口" or "兜底失败";

    public bool IsActive => Status is "排队中" or "启动中" or "解析中" or "下载中" or "合并中" or "兜底合并中" or "手动合并中";

    public bool IsSuccess => Status is "成功" or "部分完成";

    public bool IsIndeterminate => Status is "解析中" or "合并中" or "兜底合并中" or "手动合并中" or "启动中";

    public bool CanResumeNow => !IsActive && CanResume && !SourceRedacted;

    public bool CanUpdateUrlAndResume => !IsActive && (CanResume || (EngineType == "DirectHttp" && Status is "已暂停" or "已停止" or "失败"));

    public bool CanRecaptureFromSource => !IsActive && !string.IsNullOrWhiteSpace(SourcePageUrl) && (CanResume || (EngineType == "DirectHttp" && Status is "已暂停" or "已停止" or "失败"));

    public string RecoveryHint
    {
        get
        {
            if (IsActive || Status is "成功" or "部分完成" or "已检查缺口")
                return "";

            var parts = new List<string>();
            if (CanResume)
            {
                if (ResumableBytes > 0 && ResumableTotalBytes > 0)
                    parts.Add($"已保留 {M3u8Core.FormatFileSize(ResumableBytes)} / {M3u8Core.FormatFileSize(ResumableTotalBytes)}");
                else if (ResumableBytes > 0)
                    parts.Add($"已保留 {M3u8Core.FormatFileSize(ResumableBytes)}");
                else
                    parts.Add("已保留断点");
            }

            string reason = FailureKind switch
            {
                CoreFailureKind.AuthOrExpired => HttpStatusCode.HasValue
                    ? $"链接已过期或鉴权失效 (HTTP {HttpStatusCode.Value})"
                    : "链接已过期或鉴权失效",
                CoreFailureKind.RateLimited => "服务端限流 (HTTP 429)",
                CoreFailureKind.DiskOrIo => "磁盘空间不足或本地写入失败",
                CoreFailureKind.ResourceMismatch => "新链接与原断点校验不符（旧断点已保留）",
                CoreFailureKind.Network => HttpStatusCode.HasValue
                    ? $"网络中断或服务异常 (HTTP {HttpStatusCode.Value})"
                    : "网络中断或连接超时",
                _ => ""
            };
            if (!string.IsNullOrEmpty(reason))
                parts.Add(reason);

            string action = FailureKind switch
            {
                CoreFailureKind.AuthOrExpired => CanRecaptureFromSource
                    ? "可点「回来源页重抓」或手动更新链接续传"
                    : "请点「更新链接」重新获取后继续",
                CoreFailureKind.RateLimited => "请稍候片刻再点「继续」",
                CoreFailureKind.DiskOrIo => "请清理磁盘空间后点「继续」",
                CoreFailureKind.ResourceMismatch => CanRecaptureFromSource
                    ? "请回来源页确认同一文件后再续传"
                    : "请确认同一文件的新链接后再续传",
                CoreFailureKind.Network => CanResume ? "网络恢复后可点「继续」" : "可点击重试",
                _ when CanResume && SourceRedacted => CanRecaptureFromSource
                    ? "签名链接已脱敏，可点「回来源页重抓」或更新链接继续"
                    : "签名链接已脱敏，请点「更新链接」继续",
                _ when CanResume => "可随时点击「继续」恢复下载",
                _ => ""
            };
            if (!string.IsNullOrEmpty(action))
                parts.Add(action);

            return parts.Count > 0 ? string.Join(" · ", parts) : "";
        }
    }

    /// <summary>
    /// 支持在下载过程中（无需等重试跑满）或已停止/失败状态下直接点击"手动兜底合并"（仅 HLS/DASH 切片任务可用）。
    /// </summary>
    public bool CanImmediateSalvage => EngineType is "HlsDash" or "HlsVod" && !Merging && Status is "下载中" or "已停止" or "失败" or "部分完成" or "兜底失败" or "已检查缺口" or "成功";

    public bool CanOpenOutput => !string.IsNullOrWhiteSpace(OutputFilePath) && File.Exists(OutputFilePath);

    public static void SyncNextId(int maxId)
    {
        if (maxId > _nextId) _nextId = maxId;
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>历史记录持久化快照。</summary>
public sealed class TaskHistoryRecord
{
    public int Id { get; set; }
    public string TaskId { get; set; } = "";
    public string Source { get; set; } = "";
    public string Name { get; set; } = "";
    public string SaveName { get; set; } = "";
    public bool HasExplicitSaveName { get; set; }
    public bool SourceRedacted { get; set; }
    public string TaskDir { get; set; } = "";
    public string WorkDir { get; set; } = "";
    public string Status { get; set; } = "";
    public string EngineType { get; set; } = "HlsDash";
    public bool CanResume { get; set; }
    public int Expected { get; set; }
    public int Done { get; set; }
    public double ProgressPercent { get; set; }
    public string Message { get; set; } = "";
    public string OutputFilePath { get; set; } = "";
    public string ResolutionTag { get; set; } = "";
    public string DurationText { get; set; } = "";
    public string SourcePageUrl { get; set; } = "";
    public CoreFailureKind FailureKind { get; set; } = CoreFailureKind.None;
    public int? HttpStatusCode { get; set; }
    public long ResumableBytes { get; set; }
    public long ResumableTotalBytes { get; set; }
    public DateTime AddedAt { get; set; }
    public TaskOptions Options { get; set; } = new();
}
