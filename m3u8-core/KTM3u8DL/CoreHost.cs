using System;
using System.Net;
using System.Text;

namespace KTM3u8Downloader
{
    /// <summary>
    /// 运行模式。CLI = 独立控制台程序（保持原行为）；Library = 被 GUI 同进程调用。
    /// </summary>
    public enum CoreRunMode
    {
        Cli,
        Library
    }

    /// <summary>
    /// 库模式下用于替代 Environment.Exit 的受控异常。
    /// 核心代码调用 CoreHost.Exit(code) 后，库模式抛出本异常，由 M3u8Core 入口捕获并转成返回值。
    /// </summary>
    public sealed class CoreExitException : Exception
    {
        public int Code { get; }
        public CoreExitException(int code) : base("core exit: " + code) { Code = code; }
    }

    /// <summary>
    /// 进程级副作用的统一网关。
    /// 阶段 1：把散落在 DownloadManager / Downloader / Program 里的 Environment.Exit、
    /// Console.ReadKey、Console.Title 收敛到这里，库调用时不再杀宿主进程、不再等键盘输入。
    /// </summary>
    public static class CoreHost
    {
        // 阶段 2：运行模式按任务上下文隔离。并发时一个任务退出不会把其他任务从库模式切回 CLI。
        public static CoreRunMode Mode
        {
            get => DownloadContext.Current.Mode;
            set => DownloadContext.Current.Mode = value;
        }

        private static bool _runtimeReady;
        private static readonly object _initLock = new object();

        /// <summary>
        /// 初始化公共运行时环境（TLS 协议、编码提供器）。CLI 与库入口都会调用，且只生效一次。
        /// </summary>
        public static void EnsureRuntime()
        {
            if (_runtimeReady) return;
            lock (_initLock)
            {
                if (_runtimeReady) return;
                try
                {
                    // .NET 9 已移除 SSL3/TLS1.0/1.1，仅保留 TLS1.2/1.3
                    ServicePointManager.SecurityProtocol =
                        SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;
                    ServicePointManager.DefaultConnectionLimit = 1024;
                }
                catch { }
                try
                {
                    // 中文 Windows 下原程序依赖 GB18030/GBK；注册提供器避免中文路径/日志乱码
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                }
                catch { }
                _runtimeReady = true;
            }
        }

        /// <summary>替代 Environment.Exit。CLI 模式真退出；库模式抛受控异常。</summary>
        public static void Exit(int code)
        {
            if (Mode == CoreRunMode.Library)
                throw new CoreExitException(code);
            Environment.Exit(code);
        }

        /// <summary>替代 Console.ReadKey。CLI 模式可等键；库模式直接返回，不阻塞。</summary>
        public static void Pause()
        {
            if (Mode != CoreRunMode.Cli) return;
            try { if (!Console.IsInputRedirected) Console.ReadKey(); }
            catch { /* 无控制台时忽略 */ }
        }

        /// <summary>替代 Console.Title 赋值。库模式 no-op。</summary>
        public static void SetTitle(string title)
        {
            if (Mode != CoreRunMode.Cli) return;
            try { Console.Title = title; } catch { }
        }
    }
}
