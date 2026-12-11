using System.IO;
using System.Windows;
using KTM3u8DL.Models;
using KTM3u8DL.Services;
using KTM3u8Downloader;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace KTM3u8DL.Views;

public partial class NewTaskWindow : FluentWindow
{
    private readonly AppSettings _settings;
    private readonly string _cookieFilePath;
    private ProbeResult _lastProbe;

    public List<DownloadTaskItem> CreatedTasks { get; } = new();

    public NewTaskWindow(AppSettings settings, string initialUrl = "", string initialName = "", string initialHeaders = "", string cookieFilePath = "")
    {
        _settings = settings;
        _cookieFilePath = cookieFilePath ?? "";
        InitializeComponent();

        TxtWorkDir.Text = settings.WorkDir;
        TxtHeaders.Text = string.IsNullOrWhiteSpace(initialHeaders) ? settings.Headers : initialHeaders;
        TxtProxy.Text = settings.Proxy;
        ChkBinaryMerge.IsChecked = settings.BinaryMerge;
        ChkAudioOnly.IsChecked = settings.AudioOnly;
        ChkFastStart.IsChecked = settings.FastStart;
        ChkDelTemp.IsChecked = settings.DeleteTemp;
        ChkUseBrowserCookies.IsChecked = !string.IsNullOrEmpty(_cookieFilePath) && File.Exists(_cookieFilePath);
        ChkUseBrowserCookies.IsEnabled = !string.IsNullOrEmpty(_cookieFilePath) && File.Exists(_cookieFilePath);

        if (!string.IsNullOrWhiteSpace(initialUrl))
            TxtSource.Text = initialUrl;
        if (!string.IsNullOrWhiteSpace(initialName))
            TxtCustomName.Text = Services.TaskFactory.SanitizeFileName(initialName);

        UpdateProxyInputState();
        UpdateLocalPreview();
    }

    private string SelectedEngineMode =>
        (CmbEngineMode.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "Auto";

    private NetworkProxyMode SelectedProxyMode =>
        (CmbProxyMode.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() switch
        {
            "SystemProxy" => NetworkProxyMode.SystemProxy,
            "Direct" => NetworkProxyMode.Direct,
            "Custom" => NetworkProxyMode.Custom,
            _ => NetworkProxyMode.Inherit
        };

    private void CmbProxyMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded && TxtProxy == null) return;
        UpdateProxyInputState();
    }

    private void UpdateProxyInputState()
    {
        if (TxtProxy == null) return;
        var mode = SelectedProxyMode;
        TxtProxy.IsEnabled = mode == NetworkProxyMode.Custom;
        if (TxtProxyScopeHint != null)
        {
            var resolved = FileHashService.ResolveEffectiveProxy(mode, TxtProxy.Text, _settings);
            TxtProxyScopeHint.Text = $"当前生效：{FileHashService.FormatProxyModeLabel(resolved.EffectiveMode, resolved.EffectiveProxy)}（探测与下载共用；内置浏览器流量独立）";
        }
    }

    private void TxtSource_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdateLocalPreview();

    private void UpdateLocalPreview()
    {
        if (TxtLocalPreview == null) return;
        string preview = FileHashService.BuildBatchLocalPreview(GetInputLines());
        TxtLocalPreview.Text = preview;
        TxtLocalPreview.Visibility = string.IsNullOrEmpty(preview) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void TxtSource_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Text))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void TxtSource_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            AppendLines(files);
        else if (e.Data.GetData(DataFormats.Text) is string text && !string.IsNullOrWhiteSpace(text))
            AppendLines(text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries));
    }

    private void AppendLines(IEnumerable<string> lines)
    {
        var existing = TxtSource.Text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        existing.AddRange(lines.Select(x => x.Trim()).Where(x => x.Length > 0));
        TxtSource.Text = string.Join(Environment.NewLine, existing.Distinct());
    }

    private void BtnPickFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "m3u8/列表(*.m3u8;*.mpd;*.json;*.txt)|*.m3u8;*.mpd;*.json;*.txt|所有文件|*.*",
            Title = "选择媒体清单文件（可多选）",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true)
            AppendLines(dlg.FileNames);
    }

    private void BtnBrowseDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择输出目录" };
        if (Directory.Exists(TxtWorkDir.Text))
            dlg.InitialDirectory = TxtWorkDir.Text;
        if (dlg.ShowDialog(this) == true)
            TxtWorkDir.Text = dlg.FolderName;
    }

    private async void BtnProbe_Click(object sender, RoutedEventArgs e)
    {
        var first = GetInputLines().FirstOrDefault();
        if (string.IsNullOrWhiteSpace(first))
        {
            System.Windows.MessageBox.Show("请先输入或粘入一个 m3u8 / mpd 链接。", "提示");
            return;
        }

        // 若是 "名称|链接" 语法，提取右侧链接去解析
        int pipe = first.IndexOf('|');
        string probeUrl = (pipe > 0 && pipe < first.Length - 1) ? first[(pipe + 1)..].Trim() : first;

        var resolvedProxy = FileHashService.ResolveEffectiveProxy(SelectedProxyMode, TxtProxy.Text, _settings);
        if (resolvedProxy.EffectiveMode == NetworkProxyMode.Custom && string.IsNullOrWhiteSpace(resolvedProxy.EffectiveProxy))
        {
            System.Windows.MessageBox.Show("已选择「自定义代理」，请先填写代理地址。", "提示");
            return;
        }

        BtnProbe.IsEnabled = false;
        BtnProbe.Content = "解析中...";
        ProbePanel.Visibility = Visibility.Collapsed;

        var coreSettings = new CoreSettings
        {
            Headers = TxtHeaders.Text.Trim(),
            Proxy = resolvedProxy.EffectiveProxy,
            NoProxy = resolvedProxy.EffectiveNoProxy,
            ProxyMode = resolvedProxy.EffectiveMode,
            TimeOut = _settings.TimeOut,
            EngineMode = SelectedEngineMode,
            CookieFile = ChkUseBrowserCookies.IsChecked == true ? _cookieFilePath : ""
        };

        try
        {
            var res = await Task.Run(() => M3u8Core.Probe(probeUrl, coreSettings));
            _lastProbe = res;

            if (!res.Success)
            {
                System.Windows.MessageBox.Show("解析失败：" + res.Error, "解析结果", System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ProbePanel.Visibility = Visibility.Visible;
            if (res.EngineDetected != "DirectHttp" && !string.IsNullOrWhiteSpace(res.Title) && string.IsNullOrWhiteSpace(TxtCustomName.Text))
                TxtCustomName.Text = Services.TaskFactory.SanitizeName(res.Title);

            if (res.EngineDetected == "DirectHttp")
            {
                string sizeStr = res.FileSize > 0 ? M3u8Core.FormatFileSize(res.FileSize) : "未知大小";
                string titlePart = !string.IsNullOrWhiteSpace(res.Title) ? $"{res.Title} · " : "";
                TxtProbeSummary.Text = $"HTTP 直链 · {titlePart}{sizeStr} · {(res.SegmentCount > 1 ? "支持多线程分块" : "单线程")}";
                BadgeEncrypt.Content = "直链";
                BadgeEncrypt.Appearance = ControlAppearance.Info;
            }
            else if (res.EngineDetected == "Ytdlp")
            {
                string durLabel = res.TotalDuration > 0 ? TimeSpan.FromSeconds(res.TotalDuration).ToString(@"hh\:mm\:ss") : "未知时长";
                TxtProbeSummary.Text = $"网站解析 (yt-dlp) · 时长 {durLabel}";
                BadgeEncrypt.Content = "yt-dlp";
                BadgeEncrypt.Appearance = ControlAppearance.Primary;
            }
            else
            {
                string typeLabel = res.IsVod ? "点播 VOD" : "直播 LIVE";
                string durLabel = res.TotalDuration > 0 ? TimeSpan.FromSeconds(res.TotalDuration).ToString(@"hh\:mm\:ss") : "未知时长";
                TxtProbeSummary.Text = $"{typeLabel} · {res.SegmentCount} 分片 · 时长 {durLabel}";

                BadgeEncrypt.Content = string.IsNullOrEmpty(res.EncryptMethod) || res.EncryptMethod == "NONE"
                    ? "未加密"
                    : res.EncryptMethod;
                BadgeEncrypt.Appearance = BadgeEncrypt.Content?.ToString() == "未加密" ? ControlAppearance.Success : ControlAppearance.Caution;
            }

            if (res.Variants.Count > 0)
            {
                VariantRow.Visibility = Visibility.Visible;
                CmbVariants.ItemsSource = res.Variants;
                CmbVariants.SelectedIndex = 0;
            }
            else
            {
                VariantRow.Visibility = Visibility.Collapsed;
            }

            if (res.AudioTracks.Count > 0)
            {
                AudioRow.Visibility = Visibility.Visible;
                CmbAudioTracks.ItemsSource = res.AudioTracks;
                CmbAudioTracks.SelectedIndex = 0;
            }
            else
            {
                AudioRow.Visibility = Visibility.Collapsed;
            }

            if (res.SubtitleTracks.Count > 0)
            {
                SubRow.Visibility = Visibility.Visible;
                CmbSubTracks.ItemsSource = res.SubtitleTracks;
                CmbSubTracks.SelectedIndex = 0;
            }
            else
            {
                SubRow.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            BtnProbe.IsEnabled = true;
            BtnProbe.Content = "解析预览";
        }
    }

    private List<string> GetInputLines() =>
        TxtSource.Text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0 && !x.StartsWith("#"))
            .Distinct()
            .ToList();

    private void BtnSubmit_Click(object sender, RoutedEventArgs e)
    {
        var lines = GetInputLines();
        if (lines.Count == 0)
        {
            System.Windows.MessageBox.Show("请输入至少一个 m3u8 地址或本地文件。", "提示");
            return;
        }

        string selectedFormatId = "";
        // 若单条输入且预解析选择了特定清晰度
        if (lines.Count == 1 && _lastProbe?.Success == true && VariantRow.Visibility == Visibility.Visible &&
            CmbVariants.SelectedItem is StreamVariant selectedVariant)
        {
            if (_lastProbe.EngineDetected == "Ytdlp")
            {
                selectedFormatId = selectedVariant.FormatId;
            }
            else if (!string.IsNullOrWhiteSpace(selectedVariant.Url))
            {
                string prefix = lines[0].Contains('|') ? lines[0][..(lines[0].IndexOf('|') + 1)] : "";
                lines[0] = prefix + selectedVariant.Url;
            }
        }

        string baseWorkDir = string.IsNullOrWhiteSpace(TxtWorkDir.Text) ? _settings.WorkDir : TxtWorkDir.Text.Trim();
        string subFolder = Services.TaskFactory.SanitizeFileName(TxtSubFolder.Text.Trim());
        string targetWorkDir = string.IsNullOrWhiteSpace(subFolder)
            ? baseWorkDir
            : Path.Combine(baseWorkDir, subFolder);

        var resolvedProxy = FileHashService.ResolveEffectiveProxy(SelectedProxyMode, TxtProxy.Text, _settings);
        if (resolvedProxy.EffectiveMode == NetworkProxyMode.Custom && string.IsNullOrWhiteSpace(resolvedProxy.EffectiveProxy))
        {
            System.Windows.MessageBox.Show("已选择「自定义代理」，请先填写代理地址。", "提示");
            return;
        }

        var options = new TaskOptions
        {
            WorkDir = targetWorkDir,
            Headers = TxtHeaders.Text.Trim(),
            Proxy = resolvedProxy.EffectiveProxy,
            ProxyMode = resolvedProxy.EffectiveMode,
            MaxThreads = int.TryParse(_settings.MaxThreads, out int mx) ? Math.Max(1, mx) : 32,
            MinThreads = int.TryParse(_settings.MinThreads, out int mn) ? Math.Max(1, mn) : 16,
            RetryCount = int.TryParse(_settings.RetryCount, out int rt) ? Math.Max(0, rt) : 15,
            TimeoutSeconds = int.TryParse(_settings.TimeOut, out int to) ? Math.Max(1, to) : 10,
            Concurrency = Math.Clamp(_settings.Concurrency, 1, 8),
            BinaryMerge = ChkBinaryMerge.IsChecked == true,
            NoMerge = _settings.NoMerge,
            DeleteTemp = ChkDelTemp.IsChecked == true,
            NoProxy = resolvedProxy.EffectiveNoProxy,
            AudioOnly = ChkAudioOnly.IsChecked == true,
            ParseOnly = _settings.ParseOnly,
            FastStart = ChkFastStart.IsChecked == true,
            DisableDate = _settings.DisableDate,
            DisableCheck = _settings.DisableCheck,
            AutoSalvage = _settings.AutoSalvage,
            EngineMode = SelectedEngineMode,
            FormatId = selectedFormatId,
            CookieFile = ChkUseBrowserCookies.IsChecked == true ? _cookieFilePath : "",
            DirectHttpMaxConcurrency = Math.Clamp(_settings.DirectHttpMaxConcurrency, 1, 32),
            HlsVodMaxConcurrency = Math.Clamp(_settings.HlsVodMaxConcurrency, 1, 32),
            YtdlpConcurrentFragments = Math.Clamp(_settings.YtdlpConcurrentFragments, 1, 16),
            YtdlpSpeedLimitBytesPerSecond = _settings.YtdlpSpeedLimitKBps > 0 ? _settings.YtdlpSpeedLimitKBps * 1024L : 0L,
            GapPolicy = _settings.GapPolicy switch
            {
                "Conservative" => GapPolicy.Conservative,
                "ReportOnly" => GapPolicy.ReportOnly,
                _ => GapPolicy.SkipGaps
            }
        };

        string customName = lines.Count == 1 ? TxtCustomName.Text.Trim() : null;
        foreach (var line in lines)
        {
            var task = Services.TaskFactory.Create(line, options, customName);
            task.Message = "已加入队列";
            if (lines.Count == 1 && _lastProbe?.Success == true)
            {
                task.EngineType = _lastProbe.EngineDetected;
                if (_lastProbe.EngineDetected == "DirectHttp" && !task.HasExplicitSaveName && !string.IsNullOrWhiteSpace(_lastProbe.Title))
                    task.Name = _lastProbe.Title;
                if (CmbVariants.SelectedItem is StreamVariant v && !string.IsNullOrWhiteSpace(v.Resolution))
                    task.ResolutionTag = v.Resolution;
                if (_lastProbe.TotalDuration > 0)
                    task.DurationText = TimeSpan.FromSeconds(_lastProbe.TotalDuration).ToString(@"hh\:mm\:ss");
            }
            CreatedTasks.Add(task);
        }

        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
