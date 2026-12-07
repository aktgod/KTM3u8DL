using System;
using System.Threading;
using System.Timers;

namespace KTM3u8Downloader
{
    /// <summary>
    /// 单次下载任务的状态容器。阶段 2 的核心：把散落在 Global / DownloadManager / LOGGER /
    /// ProgressReporter / Watcher / FFmpeg / Parser 等类中的任务级静态字段集中到实例中，
    /// 通过 AsyncLocal 在异步调用链中传播，实现同进程多任务并发时的状态隔离。
    /// </summary>
    internal sealed class DownloadContext
    {
        private static readonly AsyncLocal<DownloadContext> _current = new AsyncLocal<DownloadContext>();

        /// <summary>当前异步流关联的任务上下文。CLI 入口由 RunCore 创建，库入口由 M3u8Core 创建。</summary>
        public static DownloadContext Current
        {
            get => _current.Value ?? Fallback;
            set => _current.Value = value;
        }

        /// <summary>未显式建立上下文时的兜底实例（纯工具方法调用、CLI 单任务尚未初始化时使用）。</summary>
        private static readonly DownloadContext Fallback = new DownloadContext();

        public string TaskId { get; set; } = "";

        // ---- Global 状态 ----
        public volatile bool ShouldStop;
        public long BYTEDOWN;
        public long STOP_SPEED;
        public long MAX_SPEED;
        public string VIDEO_TYPE = "";
        public string AUDIO_TYPE = "";
        public bool HadReadInfo;
        public bool NoProxy;
        public string UseProxyAddress = "";

        // ---- DownloadManager 状态 ----
        public string PartsPadZero = "";
        public bool BinaryMerge;
        public double DownloadedSize;
        public double ToDoSize;
        public bool HasSetDir;
        public int CalcTime = 1;
        public int Count;
        public int PartsCount;
        public bool DisableIntegrityCheck;
        public bool HasExtMap;
        public CancellationTokenSource Cts = new CancellationTokenSource();
        public System.Timers.Timer Timer;

        // ---- LOGGER 状态（改为实例后日志按任务隔离）----
        public string LOGFILE = "";
        public bool STOPLOG;

        // ---- ProgressReporter 状态 ----
        public string ProgressText = "";
        public string SpeedText = "";
        public readonly object ProgressLock = new object();

        // ---- Watcher 状态 ----
        public double TotalDuration;

        // ---- Downloader 状态 ----
        public bool EnableChaCha20;
        public string ChaCha20KeyBase64;
        public string ChaCha20NonceBase64;

        // ---- FFmpeg 状态 ----
        public string FFMPEG_PATH = "ffmpeg";
        public string REC_TIME = "";
        public string OutPutPath = "";
        public string ReportFile = "";
        public bool UseAACFilter;
        public bool WriteDate = true;

        // ---- Parser 状态 ----
        public bool HasAd;
        public int RangeStart;
        public int RangeEnd = -1;
        public bool DelAd = true;
        public string DurStart = "";
        public string DurEnd = "";

        // ---- HLSLiveDownloader 状态 ----
        public int RecDurLimit = -1;
        public double RecDur;

        // ---- 阶段 2 新增：进度事件与取消 ----
        public IProgress<CoreProgress> ProgressSink;
        public DownloadMetrics VodMetrics;
        public string VodStage = "";
        public Action<string, int> LogSink;
        public CancellationToken CancellationToken;
        public CoreRunMode Mode = CoreRunMode.Cli;

        /// <summary>请求取消：同时置停止标志并取消 Parallel 循环令牌。</summary>
        public void Cancel()
        {
            ShouldStop = true;
            try { Cts.Cancel(); } catch { }
        }

        /// <summary>可取消的等待。返回 true 表示等待期间被取消。</summary>
        public bool Sleep(int milliseconds)
        {
            if (CancellationToken.CanBeCanceled)
                return CancellationToken.WaitHandle.WaitOne(milliseconds);
            System.Threading.Thread.Sleep(milliseconds);
            return false;
        }
    }

    /// <summary>结构化进度快照。</summary>
    public sealed class CoreProgress
    {
        /// <summary>直链探测或发布时确定的落盘文件名。</summary>
        public string FileName { get; set; } = "";
        public string TaskId { get; set; } = "";
        public int Downloaded { get; set; }
        public int Total { get; set; }
        public double Percent { get; set; }
        public string Speed { get; set; } = "";
        public string Stage { get; set; } = "";
        public bool IsCanceled { get; set; }
        public long BytesDownloaded { get; set; }
        public long TotalBytes { get; set; }
        public string Engine { get; set; } = "";
        public int? ActiveRequests { get; set; }
        public int? EffectiveConcurrency { get; set; }
        public long? BytesPerSecond { get; set; }
        public int? PendingChunks { get; set; }
        public int? RetryingChunks { get; set; }
        public int? FailedChunks { get; set; }
        public string LastError { get; set; } = "";
    }

    /// <summary>
    /// 上下文作用域。在入口处 using 一层，退出时自动恢复上层上下文（支持任务嵌套）。
    /// </summary>
    internal sealed class DownloadContextScope : IDisposable
    {
        private readonly DownloadContext _previous;
        private bool _disposed;

        public DownloadContextScope(DownloadContext context)
        {
            _previous = DownloadContext.Current;
            DownloadContext.Current = context;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DownloadContext.Current = _previous;
        }

        /// <summary>
        /// CLI 入口使用：若当前已是显式库上下文则不重复创建，返回空作用域。
        /// 库模式由 M3u8Core.Download 负责建立上下文。
        /// </summary>
        public static IDisposable EnsureCli()
        {
            if (DownloadContext.Current.Mode == CoreRunMode.Library)
                return new NoOpScope();
            return new DownloadContextScope(new DownloadContext { Mode = CoreRunMode.Cli });
        }
    }

    internal sealed class NoOpScope : IDisposable
    {
        public void Dispose() { }
    }
}
