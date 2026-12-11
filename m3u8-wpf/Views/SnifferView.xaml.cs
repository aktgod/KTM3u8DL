using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KTM3u8DL.Models;
using KTM3u8Downloader;
using Microsoft.Web.WebView2.Core;

namespace KTM3u8DL.Views;

public partial class SnifferView : UserControl
{
    private readonly ObservableCollection<SniffedMediaItem> _items = new();
    private readonly HashSet<string> _seenUrls = new(StringComparer.OrdinalIgnoreCase);
    private bool _initialized;
    private bool _initializing;

    public event Action<SniffedMediaItem, bool> DownloadRequested; // (item, directEnqueue)

    public SnifferView()
    {
        InitializeComponent();
        SniffedList.ItemsSource = _items;
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized || _initializing) return;
        _initializing = true;

        try
        {
            string userDataDir = Path.Combine(AppPaths.ConfigDir, "WebView2Data");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await WebView.EnsureCoreWebView2Async(env);

            var core = WebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsStatusBarEnabled = false;

            core.NavigationStarting += Core_NavigationStarting;
            core.SourceChanged += Core_SourceChanged;

            // 拦截所有网络请求，捕获 m3u8 / mpd 与实时请求头
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += Core_WebResourceRequested;
            core.WebResourceResponseReceived += Core_WebResourceResponseReceived;

            // 新窗口拦截：在当前页打开，避免弹出独立浏览器窗口丢失嗅探上下文
            core.NewWindowRequested += Core_NewWindowRequested;

            // 拦截 WebView2 默认下载：禁止后台静默下载到系统默认下载目录，改为加入右侧捕获列表由下载器接管
            core.DownloadStarting += Core_DownloadStarting;

            _initialized = true;
            InitOverlay.Visibility = Visibility.Collapsed;
            core.Navigate("https://www.bing.com");
        }
        catch (Exception ex)
        {
            TxtInitStatus.Text = "WebView2 初始化失败（可能未安装 Edge WebView2 运行时）：" + ex.Message;
        }
        finally
        {
            _initializing = false;
        }
    }

    private async void Core_WebResourceRequested(object sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            string url = e.Request.Uri;
            if (!IsTargetMediaUrl(url)) return;

            var headersList = new List<string>();
            foreach (var h in e.Request.Headers)
            {
                if (h.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
                    h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
                    h.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
                    h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                {
                    string cleanVal = h.Value.Replace("|", "").Replace("\r", "").Replace("\n", "");
                    headersList.Add($"{h.Key}: {cleanVal}");
                }
            }

            string pageTitle = WebView.CoreWebView2?.DocumentTitle ?? "";
            string pageUrl = WebView.CoreWebView2?.Source ?? "";

            // 异步补充该域名下的实时 Cookie
            try
            {
                var cookies = await WebView.CoreWebView2.CookieManager.GetCookiesAsync(url);
                if (cookies != null && cookies.Count > 0)
                {
                    string cookieStr = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
                    cookieStr = cookieStr.Replace("|", "").Replace("\r", "").Replace("\n", "");
                    headersList.Add($"Cookie: {cookieStr}");
                }
            }
            catch { }

            string mediaType = url.Contains(".mpd", StringComparison.OrdinalIgnoreCase) ? "MPD"
                : url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ? "M3U8"
                : "直链";
            AddCapturedItem(url, mediaType, pageTitle, pageUrl, string.Join("|", headersList), "");
        }
        catch { }
    }

    private void Core_WebResourceResponseReceived(object sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            string url = e.Request.Uri;
            string ct = "";
            if (e.Response.Headers.Contains("Content-Type"))
                ct = e.Response.Headers.GetHeader("Content-Type");

            bool isHlsMime = ct.Contains("mpegurl", StringComparison.OrdinalIgnoreCase);
            bool isDashMime = ct.Contains("dash+xml", StringComparison.OrdinalIgnoreCase);
            bool isVideoMime = (ct.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || ct.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                               && !url.Contains(".ts", StringComparison.OrdinalIgnoreCase)
                               && !url.Contains(".m4s", StringComparison.OrdinalIgnoreCase);

            if (!isHlsMime && !isDashMime && !isVideoMime && !IsTargetMediaUrl(url)) return;

            string mediaType = (isDashMime || url.Contains(".mpd", StringComparison.OrdinalIgnoreCase)) ? "MPD"
                : (isHlsMime || url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)) ? "M3U8"
                : "直链";
            string pageTitle = WebView.CoreWebView2?.DocumentTitle ?? "";
            string pageUrl = WebView.CoreWebView2?.Source ?? "";

            var headersList = new List<string>();
            foreach (var h in e.Request.Headers)
            {
                if (h.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
                    h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) ||
                    h.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase))
                {
                    headersList.Add($"{h.Key}: {h.Value.Replace("|", "")}");
                }
            }

            AddCapturedItem(url, mediaType, pageTitle, pageUrl, string.Join("|", headersList), ct);
        }
        catch { }
    }

    private void AddCapturedItem(string url, string mediaType, string pageTitle, string pageUrl, string headers, string contentType, string suggestedFileName = "")
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_seenUrls.Add(url))
            {
                if (!string.IsNullOrWhiteSpace(suggestedFileName))
                {
                    var existing = _items.FirstOrDefault(x => string.Equals(x.Url, url, StringComparison.OrdinalIgnoreCase));
                    if (existing != null && string.IsNullOrWhiteSpace(existing.SuggestedFileName))
                        existing.SuggestedFileName = suggestedFileName;
                }
                return;
            }
            _items.Insert(0, new SniffedMediaItem
            {
                Url = url,
                MediaType = mediaType,
                PageTitle = pageTitle,
                SuggestedFileName = suggestedFileName ?? "",
                PageUrl = pageUrl,
                Headers = headers,
                ContentType = contentType
            });
            TxtSniffCount.Text = $"已捕获媒体流 ({_items.Count})";
        });
    }

    private static bool IsTargetMediaUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return false;
        string clean = url.Split('?')[0].ToLowerInvariant();
        return url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            || url.Contains(".mpd", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".mp4")
            || clean.EndsWith(".flv")
            || clean.EndsWith(".mkv")
            || clean.EndsWith(".webm")
            || clean.EndsWith(".m4a")
            || clean.EndsWith(".mp3");
    }

    public async Task<string> ExportCookiesAsync()
    {
        if (!_initialized || WebView.CoreWebView2 == null) return "";
        try
        {
            var cookies = await WebView.CoreWebView2.CookieManager.GetCookiesAsync("");
            if (cookies == null || cookies.Count == 0) return "";
            string path = Path.Combine(AppPaths.ConfigDir, "webview_cookies.txt");
            var lines = new List<string> { "# Netscape HTTP Cookie File" };
            foreach (var c in cookies)
            {
                // 严格保留 Host-Only 作用域：仅当浏览器 Cookie 原始域名以 '.' 开头时才允许子域匹配
                bool includeSubdomains = !string.IsNullOrEmpty(c.Domain) && c.Domain.StartsWith('.');
                string domain = c.Domain ?? "";
                string subdomainFlag = includeSubdomains ? "TRUE" : "FALSE";
                long exp = c.IsSession ? 0 : new DateTimeOffset(c.Expires).ToUnixTimeSeconds();
                lines.Add($"{domain}\t{subdomainFlag}\t{c.Path}\t{(c.IsSecure ? "TRUE" : "FALSE")}\t{exp}\t{c.Name}\t{c.Value}");
            }
            File.WriteAllLines(path, lines);
            return path;
        }
        catch
        {
            return "";
        }
    }

    private void NavigateToInput()
    {
        if (!_initialized || WebView.CoreWebView2 == null) return;
        string url = TxtUrl.Text.Trim();
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url;
        }
        WebView.CoreWebView2.Navigate(url);
    }

    private void TxtUrl_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) NavigateToInput();
    }

    private void BtnGo_Click(object sender, RoutedEventArgs e) => NavigateToInput();

    private void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized && WebView.CanGoBack) WebView.GoBack();
    }

    private void BtnForward_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized && WebView.CanGoForward) WebView.GoForward();
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_initialized) WebView.Reload();
    }

    private void Core_NavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
    {
        Dispatcher.BeginInvoke(() => TxtUrl.Text = e.Uri);
    }

    private void Core_SourceChanged(object sender, CoreWebView2SourceChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() => TxtUrl.Text = WebView.Source?.ToString() ?? "");
    }

    private void Core_NewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (!string.IsNullOrWhiteSpace(e.Uri))
            WebView.CoreWebView2?.Navigate(e.Uri);
    }

    private async void Core_DownloadStarting(object sender, CoreWebView2DownloadStartingEventArgs e)
    {
        // 取消 WebView2 自带后台下载，防止静默写入系统默认下载目录
        e.Cancel = true;
        e.Handled = true;

        try
        {
            string url = e.DownloadOperation?.Uri ?? "";
            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                return;

            string suggestedName = "";
            if (!string.IsNullOrWhiteSpace(e.ResultFilePath))
                suggestedName = Path.GetFileName(e.ResultFilePath);

            string mime = e.DownloadOperation?.MimeType ?? "";
            string pageTitle = WebView.CoreWebView2?.DocumentTitle ?? "";
            string pageUrl = WebView.CoreWebView2?.Source ?? "";

            var headersList = new List<string>();
            if (!string.IsNullOrWhiteSpace(pageUrl) && pageUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                headersList.Add($"Referer: {pageUrl.Replace("|", "").Replace("\r", "").Replace("\n", "")}");

            try
            {
                var cookies = await WebView.CoreWebView2.CookieManager.GetCookiesAsync(url);
                if (cookies != null && cookies.Count > 0)
                {
                    string cookieStr = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
                    cookieStr = cookieStr.Replace("|", "").Replace("\r", "").Replace("\n", "");
                    headersList.Add($"Cookie: {cookieStr}");
                }
            }
            catch { }

            string mediaType = url.Contains(".mpd", StringComparison.OrdinalIgnoreCase) ? "MPD"
                : url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) ? "M3U8"
                : "直链";

            AddCapturedItem(url, mediaType, pageTitle, pageUrl, string.Join("|", headersList), mime, suggestedName);
        }
        catch { }
    }

    public bool ContainsItem(SniffedMediaItem item) => item != null && _items.Contains(item);

    public void ClearCapturedItems()
    {
        foreach (var item in _items)
            item.Dispose();
        _items.Clear();
        _seenUrls.Clear();
        TxtSniffCount.Text = "已捕获媒体流 (0)";
    }

    public void Cleanup()
    {
        ClearCapturedItems();
        if (_initialized && WebView.CoreWebView2 != null)
        {
            var core = WebView.CoreWebView2;
            core.NavigationStarting -= Core_NavigationStarting;
            core.SourceChanged -= Core_SourceChanged;
            core.WebResourceRequested -= Core_WebResourceRequested;
            core.WebResourceResponseReceived -= Core_WebResourceResponseReceived;
            core.NewWindowRequested -= Core_NewWindowRequested;
            core.DownloadStarting -= Core_DownloadStarting;
        }
    }

    private void BtnClear_Click(object sender, RoutedEventArgs e) => ClearCapturedItems();

    private void BtnCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is SniffedMediaItem item)
        {
            try { Clipboard.SetText(item.Url); } catch { }
        }
    }

    private void BtnProbeDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is SniffedMediaItem item)
            DownloadRequested?.Invoke(item, false);
    }

    private void BtnDirectDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is SniffedMediaItem item)
            DownloadRequested?.Invoke(item, true);
    }
}
