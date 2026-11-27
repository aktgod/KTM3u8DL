using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using KTM3u8Downloader;

namespace KTM3u8DL;

public partial class App : Application
{
    private static bool _reported;

    protected override void OnStartup(StartupEventArgs e)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Report("界面线程异常", e.Exception);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Report("未处理异常", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "未知异常"));
    }

    private static void Report(string title, Exception ex)
    {
        if (_reported) return;
        _reported = true;
        try
        {
            string text = DateTime.Now + " " + title + Environment.NewLine + ex + Environment.NewLine + Environment.NewLine;
            File.AppendAllText(AppPaths.ErrorLogFile, text);
            MessageBox.Show(text, title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
            // 忽略日志写入异常
        }
    }
}
