using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace KTM3u8DL.Models;

public sealed class SniffedMediaItem : INotifyPropertyChanged, IDisposable
{
    private DownloadTaskItem _linkedTask;
    private bool _isEnqueuing;
    private bool _disposed;
    private bool _isRecaptureMode;

    public event PropertyChangedEventHandler PropertyChanged;

    public string Url { get; set; } = "";
    public string PageTitle { get; set; } = "";
    public string SuggestedFileName { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string MediaType { get; set; } = "M3U8";
    public string Headers { get; set; } = "";
    public string ContentType { get; set; } = "";
    public bool IsLikelySegment { get; set; }
    public DateTime CapturedAt { get; set; } = DateTime.Now;

    public string TimeText => CapturedAt.ToString("HH:mm:ss");

    public string PageGroupKey
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(PageTitle))
                return PageTitle.Trim();
            if (Uri.TryCreate(PageUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
                return uri.Host;
            if (Uri.TryCreate(Url, UriKind.Absolute, out var mediaUri) && !string.IsNullOrWhiteSpace(mediaUri.Host))
                return mediaUri.Host;
            return "其他来源";
        }
    }

    public bool IsRecaptureMode
    {
        get => _isRecaptureMode;
        set
        {
            if (_isRecaptureMode == value) return;
            _isRecaptureMode = value;
            OnPropertyChanged();
        }
    }

    public static bool ClassifyLikelySegment(string url, string contentType = "")
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        string clean = url.Split('?')[0].Split('#')[0].ToLowerInvariant();

        // 主清单永不归类为分片
        if (clean.EndsWith(".m3u8") || clean.EndsWith(".mpd"))
            return false;

        // 不对 .ts 一刀切折叠，避免误伤完整 TS 直链或直播源
        if (clean.EndsWith(".ts"))
            return false;

        // .m4s / CMAF 分片属于强分片信号
        if (clean.EndsWith(".m4s") || clean.EndsWith(".cmfv") || clean.EndsWith(".cmfa") || clean.EndsWith(".m4f"))
            return true;

        return false;
    }

    public string DisplayTitle =>
        !string.IsNullOrWhiteSpace(SuggestedFileName) ? SuggestedFileName :
        !string.IsNullOrWhiteSpace(PageTitle) ? PageTitle : Url;

    public bool HasHeaders => !string.IsNullOrWhiteSpace(Headers);

    public bool IsDisposed => _disposed;

    public DownloadTaskItem LinkedTask
    {
        get => _linkedTask;
        private set
        {
            if (ReferenceEquals(_linkedTask, value)) return;
            if (_linkedTask != null)
                PropertyChangedEventManager.RemoveHandler(_linkedTask, OnLinkedTaskPropertyChanged, string.Empty);
            _linkedTask = value;
            if (_linkedTask != null)
                PropertyChangedEventManager.AddHandler(_linkedTask, OnLinkedTaskPropertyChanged, string.Empty);
            NotifyDownloadUiChanged();
        }
    }

    public bool IsEnqueuing
    {
        get => _isEnqueuing;
        set
        {
            if (_disposed && value) return;
            if (_isEnqueuing == value) return;
            _isEnqueuing = value;
            NotifyDownloadUiChanged();
        }
    }

    public bool ShowDownloadProgress => !_disposed && (_isEnqueuing || _linkedTask != null);

    public bool CanClickDirectDownload => !_disposed && !_isEnqueuing && (_linkedTask == null || !_linkedTask.IsActive);

    public string DirectDownloadButtonText
    {
        get
        {
            if (_isEnqueuing) return "正在入队...";
            if (_linkedTask == null) return "直接下载";
            if (_linkedTask.IsActive) return _linkedTask.Status;
            return _linkedTask.IsSuccess ? "重新下载" : "重试下载";
        }
    }

    public string DownloadStatusText
    {
        get
        {
            if (_isEnqueuing && _linkedTask == null) return "正在准备下载...";
            if (_linkedTask == null) return "";
            return string.IsNullOrWhiteSpace(_linkedTask.SegmentText) || _linkedTask.SegmentText == "-"
                ? _linkedTask.Status
                : $"{_linkedTask.Status} · {_linkedTask.SegmentText}";
        }
    }

    public string DownloadRightText
    {
        get
        {
            if (_isEnqueuing && _linkedTask == null) return "";
            if (_linkedTask == null) return "";
            string pct = _linkedTask.IsIndeterminate ? "" : $"{_linkedTask.ProgressPercent:0}%";
            if (!string.IsNullOrWhiteSpace(_linkedTask.Speed) && !string.IsNullOrWhiteSpace(pct))
                return $"{_linkedTask.Speed} · {pct}";
            return !string.IsNullOrWhiteSpace(_linkedTask.Speed) ? _linkedTask.Speed : pct;
        }
    }

    public double DownloadProgressPercent => _linkedTask?.ProgressPercent ?? 0;

    public bool DownloadIsIndeterminate => _isEnqueuing || (_linkedTask?.IsIndeterminate ?? false);

    public void AttachTask(DownloadTaskItem task)
    {
        if (_disposed) return;

        bool wasEnqueuing = _isEnqueuing;
        bool sameTask = ReferenceEquals(_linkedTask, task);
        _isEnqueuing = false;
        LinkedTask = task;
        if (sameTask && wasEnqueuing)
            NotifyDownloadUiChanged();
    }

    public void DetachTask()
    {
        bool wasEnqueuing = _isEnqueuing;
        bool alreadyNull = _linkedTask == null;
        _isEnqueuing = false;
        LinkedTask = null;
        if (alreadyNull && wasEnqueuing)
            NotifyDownloadUiChanged();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachTask();
    }

    private void OnLinkedTaskPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (_disposed || !ReferenceEquals(sender, _linkedTask)) return;
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(DownloadTaskItem.Status)
            or nameof(DownloadTaskItem.ProgressPercent)
            or nameof(DownloadTaskItem.IsIndeterminate)
            or nameof(DownloadTaskItem.Speed)
            or nameof(DownloadTaskItem.SegmentText)
            or nameof(DownloadTaskItem.IsActive)
            or nameof(DownloadTaskItem.IsSuccess))
        {
            NotifyDownloadUiChanged();
        }
    }

    private void NotifyDownloadUiChanged()
    {
        OnPropertyChanged(nameof(LinkedTask));
        OnPropertyChanged(nameof(IsEnqueuing));
        OnPropertyChanged(nameof(ShowDownloadProgress));
        OnPropertyChanged(nameof(CanClickDirectDownload));
        OnPropertyChanged(nameof(DirectDownloadButtonText));
        OnPropertyChanged(nameof(DownloadStatusText));
        OnPropertyChanged(nameof(DownloadRightText));
        OnPropertyChanged(nameof(DownloadProgressPercent));
        OnPropertyChanged(nameof(DownloadIsIndeterminate));
    }

    private void OnPropertyChanged([CallerMemberName] string name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
