using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace KTM3u8DL.Models;

public sealed class SniffedMediaItem : INotifyPropertyChanged
{
    private DownloadTaskItem _linkedTask;
    private bool _isEnqueuing;

    public event PropertyChangedEventHandler PropertyChanged;

    public string Url { get; set; } = "";
    public string PageTitle { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string MediaType { get; set; } = "M3U8";
    public string Headers { get; set; } = "";
    public string ContentType { get; set; } = "";
    public DateTime CapturedAt { get; set; } = DateTime.Now;

    public string TimeText => CapturedAt.ToString("HH:mm:ss");

    public string DisplayTitle => string.IsNullOrWhiteSpace(PageTitle) ? Url : PageTitle;

    public bool HasHeaders => !string.IsNullOrWhiteSpace(Headers);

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
            if (_isEnqueuing == value) return;
            _isEnqueuing = value;
            NotifyDownloadUiChanged();
        }
    }

    public bool ShowDownloadProgress => _isEnqueuing || _linkedTask != null;

    public bool CanClickDirectDownload => !_isEnqueuing && (_linkedTask == null || !_linkedTask.IsActive);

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
        _isEnqueuing = false;
        LinkedTask = task;
    }

    public void DetachTask()
    {
        _isEnqueuing = false;
        LinkedTask = null;
    }

    private void OnLinkedTaskPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DownloadTaskItem.Status)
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
