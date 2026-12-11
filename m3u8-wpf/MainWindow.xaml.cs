using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using KTM3u8DL.Models;
using KTM3u8DL.Services;
using KTM3u8DL.Views;
using KTM3u8Downloader;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace KTM3u8DL;

public partial class MainWindow : FluentWindow
{
    private readonly DownloadQueueService _queue = new();
    private readonly ObservableCollection<DownloadTaskItem> _tasks = new();
    private readonly ICollectionView _tasksView;
    private readonly DispatcherTimer _timer;
    private AppSettings _settings;
    private string _currentFilter = "All"; // All, Active, Done, Settings
    private bool _closingCompleted;
    private bool _closingInProgress;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load();
        ApplyTheme(_settings.ThemeMode);
        LoadSettingsToUi();
        RefreshYtdlpStatus();

        foreach (var item in TaskHistoryService.Load())
            _tasks.Add(item);

        _tasksView = CollectionViewSource.GetDefaultView(_tasks);
        _tasksView.Filter = FilterTask;
        TaskList.ItemsSource = _tasksView;

        _queue.Changed += OnQueueChanged;
        _queue.Line += OnQueueLine;
        _queue.Progress += OnCoreProgress;
        _queue.Finished += OnTaskFinished;
        SnifferPanel.DownloadRequested += OnSnifferDownloadRequested;
        SnifferPanel.RecaptureCandidateSelected += OnSnifferRecaptureCandidateSelected;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += Timer_Tick;
        _timer.Start();

        UpdateSummary();
    }

    private void ApplyTheme(string mode)
    {
        var theme = mode == "Dark" ? ApplicationTheme.Dark : ApplicationTheme.Light;
        ApplicationThemeManager.Apply(theme, WindowBackdropType.Mica, true);
        BtnThemeToggle.Icon = new SymbolIcon(mode == "Dark" ? SymbolRegular.WeatherSunny24 : SymbolRegular.WeatherMoon24);
    }

    private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        _settings.ThemeMode = _settings.ThemeMode == "Dark" ? "Light" : "Dark";
        ApplyTheme(_settings.ThemeMode);
        _settings.Save();
    }

    private bool FilterTask(object obj)
    {
        if (obj is not DownloadTaskItem t) return false;

        bool tabMatch = _currentFilter switch
        {
            "Active" => !t.IsFinished,
            "Done" => t.IsFinished,
            _ => true
        };
        if (!tabMatch) return false;

        string q = TxtSearch?.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(q)) return true;

        return t.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || t.Source.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private async void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Wpf.Ui.Controls.Button btn || btn.Tag is not string tag) return;
        await SwitchToTabAsync(tag);
    }

    private async Task SwitchToTabAsync(string tag)
    {
        _currentFilter = tag;

        NavAll.Appearance = tag == "All" ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavActive.Appearance = tag == "Active" ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavDone.Appearance = tag == "Done" ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavSniffer.Appearance = tag == "Sniffer" ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        NavSettings.Appearance = tag == "Settings" ? ControlAppearance.Secondary : ControlAppearance.Transparent;

        TasksView.Visibility = Visibility.Collapsed;
        SnifferPanel.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Collapsed;

        if (tag == "Settings")
        {
            SettingsView.Visibility = Visibility.Visible;
        }
        else if (tag == "Sniffer")
        {
            SnifferPanel.Visibility = Visibility.Visible;
            await SnifferPanel.EnsureInitializedAsync();
        }
        else
        {
            TasksView.Visibility = Visibility.Visible;
            _tasksView.Refresh();
        }
    }

    private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => _tasksView?.Refresh();

    private void BtnNewTask_Click(object sender, RoutedEventArgs e) => OpenNewTaskDialog();

    private async void OpenNewTaskDialog(string initialUrl = "", string initialName = "", string initialHeaders = "", SniffedMediaItem sourceItem = null)
    {
        string cookiePath = await SnifferPanel.ExportCookiesAsync();
        var dlg = new NewTaskWindow(_settings, initialUrl, initialName, initialHeaders, cookiePath) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            foreach (var t in dlg.CreatedTasks)
            {
                if (sourceItem != null && !string.IsNullOrWhiteSpace(sourceItem.PageUrl))
                    t.SourcePageUrl = sourceItem.PageUrl;
                _tasks.Insert(0, t);
                _queue.Enqueue(t);
            }
            if (sourceItem != null && !sourceItem.IsDisposed && SnifferPanel.ContainsItem(sourceItem) && dlg.CreatedTasks.Count > 0)
                sourceItem.AttachTask(dlg.CreatedTasks[0]);
            TaskHistoryService.Save(_tasks);
            UpdateSummary();
        }
    }

    private async void OnSnifferDownloadRequested(SniffedMediaItem item, bool directEnqueue)
    {
        string headers = string.IsNullOrWhiteSpace(item.Headers) ? _settings.Headers : item.Headers;
        string preferredName = ChooseSniffedCustomName(item);
        if (!directEnqueue)
        {
            OpenNewTaskDialog(item.Url, preferredName, headers, item);
            return;
        }

        if (!item.CanClickDirectDownload)
            return;

        item.IsEnqueuing = true;
        try
        {
            string cookiePath = await SnifferPanel.ExportCookiesAsync();

            var resolvedProxy = FileHashService.ResolveEffectiveProxy(NetworkProxyMode.Inherit, "", _settings);
            var options = new TaskOptions
            {
                WorkDir = _settings.WorkDir,
                Headers = headers,
                Proxy = resolvedProxy.EffectiveProxy,
                ProxyMode = resolvedProxy.EffectiveMode,
                MaxThreads = int.TryParse(_settings.MaxThreads, out int mx) ? Math.Max(1, mx) : 32,
                MinThreads = int.TryParse(_settings.MinThreads, out int mn) ? Math.Max(1, mn) : 16,
                RetryCount = int.TryParse(_settings.RetryCount, out int rt) ? Math.Max(0, rt) : 15,
                TimeoutSeconds = int.TryParse(_settings.TimeOut, out int to) ? Math.Max(1, to) : 10,
                Concurrency = Math.Clamp(_settings.Concurrency, 1, 8),
                BinaryMerge = _settings.BinaryMerge,
                NoMerge = _settings.NoMerge,
                DeleteTemp = _settings.DeleteTemp,
                NoProxy = resolvedProxy.EffectiveNoProxy,
                AudioOnly = _settings.AudioOnly,
                ParseOnly = _settings.ParseOnly,
                FastStart = _settings.FastStart,
                DisableDate = _settings.DisableDate,
                DisableCheck = _settings.DisableCheck,
                AutoSalvage = _settings.AutoSalvage,
                CookieFile = cookiePath,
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

            var task = Services.TaskFactory.Create(item.Url, options, preferredName);
            task.SourcePageUrl = item.PageUrl ?? "";
            task.Message = "来自网页嗅探（已附带请求头）";
            if (!item.IsDisposed && SnifferPanel.ContainsItem(item))
                item.AttachTask(task);
            _tasks.Insert(0, task);
            _queue.Enqueue(task);
            TaskHistoryService.Save(_tasks);
            UpdateSummary();
            AppendGlobalLog($"[{task.Id}] >>> 从网页嗅探入队：{task.DisplayName}");
        }
        catch (Exception ex)
        {
            item.IsEnqueuing = false;
            AppendGlobalLog($">>> 网页嗅探入队失败：{ex.Message}");
        }
    }

    private static string ChooseSniffedCustomName(SniffedMediaItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.SuggestedFileName))
            return item.SuggestedFileName;

        string title = item.PageTitle?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(title))
            return null;

        // 打开直链下载 URL 时，WebView2 的 DocumentTitle 往往是域名/URL 本身；交给后端按远端真实文件名（含 .mp4 等后缀）落盘
        if (item.MediaType == "直链")
        {
            if (title.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                title.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                title.Equals(item.Url, StringComparison.OrdinalIgnoreCase))
                return null;
            if (Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) &&
                (title.Equals(uri.Host, StringComparison.OrdinalIgnoreCase) ||
                 title.Contains(uri.Host + "/", StringComparison.OrdinalIgnoreCase)))
                return null;
        }

        return title;
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Text))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        string initial = "";
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            initial = string.Join(Environment.NewLine, files);
        else if (e.Data.GetData(DataFormats.Text) is string text && !string.IsNullOrWhiteSpace(text))
            initial = text;

        if (!string.IsNullOrWhiteSpace(initial))
            OpenNewTaskDialog(initial);
    }

    private void CmbConcurrent_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbConcurrent.SelectedItem is ComboBoxItem item && int.TryParse(item.Content?.ToString(), out int c))
        {
            _queue.MaxConcurrent = c;
            if (_settings != null)
            {
                _settings.Concurrency = c;
                _settings.Save();
            }
            UpdateSummary();
        }
    }

    private void BtnOpenWorkDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(_settings.WorkDir) ? AppPaths.DefaultDownloadsDir : _settings.WorkDir;
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", dir);
        }
        catch
        {
            System.Windows.MessageBox.Show("打开输出目录失败。", "提示");
        }
    }

    private void BtnClearFinished_Click(object sender, RoutedEventArgs e)
    {
        var toRemove = _tasks.Where(t => t.IsFinished && !_queue.IsRunning(t)).ToList();
        foreach (var t in toRemove) _tasks.Remove(t);
        TaskHistoryService.Save(_tasks);
        UpdateSummary();
    }

    private void BtnStopAll_Click(object sender, RoutedEventArgs e) => _queue.StopAll();

    /// <summary>
    /// 新增：立即手动兜底合并（不需要等重试次数跑满再合并）。
    /// 如果任务仍在运行/重试中，先停止下载，随后自动无缝衔接执行兜底合并。
    /// </summary>
    private async void BtnTaskSalvage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (task.Merging) return;

        if (task.Status == "成功" &&
            System.Windows.MessageBox.Show("该任务已成功完成，确定要重新执行一次兜底合并吗？", "确认",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.Yes)
            return;

        if (_queue.IsRunning(task))
        {
            task.ImmediateSalvageRequested = true;
            task.Message = "正在停止下载并准备立即兜底合并...";
            AppendGlobalLog($"[{task.Id}] >>> 用户请求立即兜底合并，正在停止当前下载...");
            _queue.Stop(task);
            return;
        }

        if (!File.Exists(Path.Combine(task.TaskDir, "meta.json")))
        {
            System.Windows.MessageBox.Show("找不到 meta.json（分片清单），任务可能尚未完成解析，无法合并。", "提示");
            return;
        }

        await RunSalvageAsync(task, manual: true);
    }

    private void BtnTaskStop_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (_queue.RemovePending(task))
        {
            task.Message = "已从排队中移除";
            AppendGlobalLog($"[{task.Id}] 已从队列移除（尚未启动）");
        }
        else
        {
            _queue.Stop(task);
        }
        TaskHistoryService.Save(_tasks);
        UpdateSummary();
    }

    private void BtnTaskResume_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (!task.CanResumeNow) return;
        _queue.EnqueueResume(task);
        TaskHistoryService.Save(_tasks);
        UpdateSummary();
    }

    private void BtnTaskUpdateUrl_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (task.IsActive) return;

        var res = PromptUpdateUrlAndProxy(task);
        if (res == null) return;

        bool proxyChanged = res.Value.ProxyMode != task.Options.ProxyMode
            || !string.Equals(res.Value.Proxy, task.Options.Proxy ?? "", StringComparison.Ordinal);

        if (!string.IsNullOrWhiteSpace(res.Value.Url))
        {
            task.Source = res.Value.Url.Trim();
            task.SourceRedacted = false;
        }

        var resolved = FileHashService.ResolveEffectiveProxy(res.Value.ProxyMode, res.Value.Proxy, _settings);
        if (resolved.EffectiveMode == NetworkProxyMode.Custom && string.IsNullOrWhiteSpace(resolved.EffectiveProxy))
        {
            System.Windows.MessageBox.Show("已选择「自定义代理」，请填写代理地址。", "提示");
            return;
        }

        task.Options.ProxyMode = resolved.EffectiveMode;
        task.Options.Proxy = resolved.EffectiveProxy;
        task.Options.NoProxy = resolved.EffectiveNoProxy;

        // 更换链接或切换网络出口后，若存在原断点，先走新出口严格校验再续传
        _queue.EnqueueResume(task, requireCheckpointMatch: task.CanResume || proxyChanged);
        TaskHistoryService.Save(_tasks);
        UpdateSummary();
    }

    private (string Url, NetworkProxyMode ProxyMode, string Proxy)? PromptUpdateUrlAndProxy(DownloadTaskItem task)
    {
        var input = new System.Windows.Controls.TextBox
        {
            Text = task.SourceRedacted ? "" : task.Source,
            Margin = new Thickness(0, 6, 0, 10),
            Padding = new Thickness(8, 6, 8, 6)
        };

        var cmbMode = new ComboBox { Margin = new Thickness(0, 6, 0, 10) };
        cmbMode.Items.Add(new ComboBoxItem { Content = "跟随全局设置", Tag = NetworkProxyMode.Inherit });
        cmbMode.Items.Add(new ComboBoxItem { Content = "系统代理", Tag = NetworkProxyMode.SystemProxy });
        cmbMode.Items.Add(new ComboBoxItem { Content = "直连（不走代理）", Tag = NetworkProxyMode.Direct });
        cmbMode.Items.Add(new ComboBoxItem { Content = "自定义代理", Tag = NetworkProxyMode.Custom });
        cmbMode.SelectedIndex = task.Options.ProxyMode switch
        {
            NetworkProxyMode.SystemProxy => 1,
            NetworkProxyMode.Direct => 2,
            NetworkProxyMode.Custom => 3,
            _ => 0
        };

        var proxyInput = new System.Windows.Controls.TextBox
        {
            Text = task.Options.Proxy ?? "",
            Margin = new Thickness(0, 6, 0, 14),
            Padding = new Thickness(8, 6, 8, 6),
            IsEnabled = cmbMode.SelectedIndex == 3
        };
        cmbMode.SelectionChanged += (_, _) => proxyInput.IsEnabled = cmbMode.SelectedIndex == 3;

        var okBtn = new System.Windows.Controls.Button { Content = "确定并校验续传", Width = 120, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancelBtn = new System.Windows.Controls.Button { Content = "取消", Width = 80, IsCancel = true };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btnRow.Children.Add(okBtn);
        btnRow.Children.Add(cancelBtn);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new System.Windows.Controls.TextBlock { Text = "新下载地址（留空保持原链接；换链接或改代理将先校验原断点，不符时保留旧断点）：", TextWrapping = TextWrapping.Wrap });
        root.Children.Add(input);
        root.Children.Add(new System.Windows.Controls.TextBlock { Text = "本次续传网络出口：" });
        root.Children.Add(cmbMode);
        root.Children.Add(new System.Windows.Controls.TextBlock { Text = "自定义代理地址（选自定义代理时填写）：" });
        root.Children.Add(proxyInput);
        root.Children.Add(btnRow);

        var dlg = new Window
        {
            Title = "更新下载链接 / 切换网络出口并续传",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = this,
            Content = root
        };
        okBtn.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        if (dlg.ShowDialog() != true) return null;

        var pickedMode = (cmbMode.SelectedItem as ComboBoxItem)?.Tag is NetworkProxyMode m ? m : NetworkProxyMode.Inherit;
        if (string.IsNullOrWhiteSpace(input.Text) && task.SourceRedacted)
            return null;
        return (input.Text, pickedMode, proxyInput.Text.Trim());
    }

    private async void BtnTaskRecapture_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (!task.CanRecaptureFromSource) return;

        await SwitchToTabAsync("Sniffer");
        await SnifferPanel.StartRecaptureModeAsync(task);
    }

    private async void OnSnifferRecaptureCandidateSelected(DownloadTaskItem target, SniffedMediaItem candidate)
    {
        if (target == null || candidate == null || target.IsActive) return;

        try
        {
            string cookiePath = await SnifferPanel.ExportCookiesAsync();
            target.Source = candidate.Url;
            target.SourceRedacted = false;
            if (!string.IsNullOrWhiteSpace(candidate.Headers))
                target.Options.Headers = candidate.Headers;
            if (!string.IsNullOrWhiteSpace(cookiePath))
                target.Options.CookieFile = cookiePath;
            if (!string.IsNullOrWhiteSpace(candidate.PageUrl))
                target.SourcePageUrl = candidate.PageUrl;

            SnifferPanel.ExitRecaptureMode();
            await SwitchToTabAsync("All");
            _queue.EnqueueResume(target, requireCheckpointMatch: target.CanResume);
            TaskHistoryService.Save(_tasks);
            UpdateSummary();
            AppendGlobalLog($"[{target.Id}] >>> 已从来源页重新捕获候选链接，准备校验并续传");
        }
        catch (Exception ex)
        {
            AppendGlobalLog($"[{target.Id}] >>> 重抓续传启动失败：{ex.Message}");
        }
    }

    private string PromptTextInput(string title, string prompt, string defaultText)
    {
        var input = new System.Windows.Controls.TextBox
        {
            Text = defaultText ?? "",
            Margin = new Thickness(0, 8, 0, 14),
            Padding = new Thickness(8, 6, 8, 6)
        };
        var okBtn = new System.Windows.Controls.Button { Content = "确定并续传", Width = 100, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancelBtn = new System.Windows.Controls.Button { Content = "取消", Width = 80, IsCancel = true };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btnRow.Children.Add(okBtn);
        btnRow.Children.Add(cancelBtn);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new System.Windows.Controls.TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(input);
        root.Children.Add(btnRow);

        var dlg = new Window
        {
            Title = title,
            Width = 540,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = this,
            Content = root
        };
        okBtn.Click += (_, _) => { dlg.DialogResult = true; dlg.Close(); };
        return dlg.ShowDialog() == true ? input.Text : null;
    }

    private void BtnTaskRetry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (!task.IsFinished) return;

        if (task.SourceRedacted)
        {
            BtnTaskUpdateUrl_Click(sender, e);
            return;
        }

        if (task.CanResume)
            M3u8Core.CleanupDirectHttpState(task.WorkDir, task.TaskId);

        _tasks.Remove(task);
        string explicitName = task.HasExplicitSaveName ? task.SaveName : null;
        var next = Services.TaskFactory.Create(task.Source, task.Options, explicitName);
        next.ResolutionTag = task.ResolutionTag;
        next.DurationText = task.DurationText;
        next.Message = "重新入队";
        _tasks.Insert(0, next);
        _queue.Enqueue(next);
        TaskHistoryService.Save(_tasks);
    }

    private void BtnTaskPlay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (!task.CanOpenOutput) return;
        try
        {
            Process.Start(new ProcessStartInfo(task.OutputFilePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("无法打开视频文件：" + ex.Message, "提示");
        }
    }

    private void BtnTaskHash_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (!task.CanOpenOutput) return;

        var cts = new CancellationTokenSource();
        var txtStatus = new System.Windows.Controls.TextBlock { Text = $"正在流式计算 {Path.GetFileName(task.OutputFilePath)} 的 SHA-256...", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        var bar = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 0, 0, 10) };
        var txtComputed = new System.Windows.Controls.TextBox { IsReadOnly = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 10) };
        var txtExpected = new System.Windows.Controls.TextBox { FontFamily = new System.Windows.Media.FontFamily("Consolas"), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 4, 0, 8) };
        var txtCompare = new System.Windows.Controls.TextBlock { Text = "粘贴官方/发布页提供的 SHA-256 可即时比对（支持忽略空格与大小写）", FontSize = 12, Opacity = 0.75, Margin = new Thickness(0, 0, 0, 12) };

        var btnCopy = new System.Windows.Controls.Button { Content = "复制 SHA-256", Width = 110, IsEnabled = false, Margin = new Thickness(0, 0, 8, 0) };
        var btnClose = new System.Windows.Controls.Button { Content = "取消 / 关闭", Width = 96, IsCancel = true };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        btnRow.Children.Add(btnCopy);
        btnRow.Children.Add(btnClose);

        void UpdateCompare()
        {
            if (string.IsNullOrWhiteSpace(txtComputed.Text)) return;
            txtCompare.Text = FileHashService.CompareHash(txtComputed.Text, txtExpected.Text) switch
            {
                HashCompareStatus.Match => "✅ 校验匹配：文件与预期 SHA-256 完全一致",
                HashCompareStatus.Mismatch => "❌ 校验不匹配：文件内容与预期 SHA-256 不一致",
                HashCompareStatus.InvalidExpected => "⚠️ 预期哈希格式无效（需要 64 位十六进制 SHA-256）",
                _ => "已计算完成，可粘贴预期 SHA-256 进行比对"
            };
        }

        txtExpected.TextChanged += (_, _) => UpdateCompare();
        btnCopy.Click += (_, _) => { try { Clipboard.SetText(txtComputed.Text); } catch { } };

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(txtStatus);
        root.Children.Add(bar);
        root.Children.Add(txtComputed);
        root.Children.Add(new System.Windows.Controls.TextBlock { Text = "预期 SHA-256（可选比对）：", FontSize = 12 });
        root.Children.Add(txtExpected);
        root.Children.Add(txtCompare);
        root.Children.Add(btnRow);

        var dlg = new Window
        {
            Title = $"SHA-256 文件校验 - {task.DisplayName}",
            Width = 600,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Owner = this,
            Content = root
        };
        dlg.Closed += (_, _) => { try { cts.Cancel(); cts.Dispose(); } catch { } };
        btnClose.Click += (_, _) => dlg.Close();

        var prog = new Progress<double>(pct => bar.Value = pct);
        _ = Task.Run(async () =>
        {
            try
            {
                string hex = await FileHashService.ComputeSha256Async(task.OutputFilePath, prog, cts.Token);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    txtComputed.Text = hex;
                    txtStatus.Text = $"计算完成（{M3u8Core.FormatFileSize(new FileInfo(task.OutputFilePath).Length)}）：";
                    btnCopy.IsEnabled = true;
                    btnClose.Content = "关闭";
                    UpdateCompare();
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _ = Dispatcher.BeginInvoke(() => txtStatus.Text = "计算失败：" + ex.Message);
            }
        });

        dlg.ShowDialog();
    }

    private void BtnTaskLocate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (task.CanOpenOutput)
        {
            Process.Start("explorer.exe", $"/select,\"{task.OutputFilePath}\"");
            return;
        }
        string dir = Directory.Exists(task.TaskDir) ? task.TaskDir : task.WorkDir;
        if (Directory.Exists(dir)) Process.Start("explorer.exe", dir);
        else System.Windows.MessageBox.Show("目录尚未创建。", "提示");
    }

    private void BtnTaskLog_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        var win = new Window
        {
            Title = $"任务 #{task.Id} 日志 - {task.DisplayName}",
            Width = 860,
            Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Content = new System.Windows.Controls.TextBox
            {
                IsReadOnly = true,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 12,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Text = string.Join(Environment.NewLine, task.Logs),
                Padding = new Thickness(12)
            }
        };
        win.ShowDialog();
    }

    private void BtnTaskRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DownloadTaskItem task) return;
        if (!task.IsFinished || _queue.IsRunning(task)) return;

        if (task.CanResume || M3u8Core.HasDirectHttpCheckpoint(task.WorkDir, task.TaskId))
        {
            var ans = System.Windows.MessageBox.Show(
                "该任务本地留有未完成的断点临时文件，是否一并清理？\n选「是」清理临时文件并移除记录；选「否」仅移除记录；选「取消」放弃删除。",
                "删除任务",
                System.Windows.MessageBoxButton.YesNoCancel,
                System.Windows.MessageBoxImage.Question);
            if (ans == System.Windows.MessageBoxResult.Cancel) return;
            if (ans == System.Windows.MessageBoxResult.Yes)
                M3u8Core.CleanupDirectHttpState(task.WorkDir, task.TaskId);
        }

        _tasks.Remove(task);
        TaskHistoryService.Save(_tasks);
        UpdateSummary();
    }

    private void TaskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TaskList.SelectedItem is DownloadTaskItem t)
            TxtLogTarget.Text = $"当前选中：#{t.Id} {t.DisplayName}";
        else
            TxtLogTarget.Text = "全局日志";
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtGlobalLog.Clear();

    private void OnQueueChanged(DownloadTaskItem task)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action<DownloadTaskItem>(OnQueueChanged), task);
            return;
        }
        _tasksView.Refresh();
        UpdateSummary();
    }

    private void OnQueueLine(DownloadTaskItem task, string line, bool isError)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action<DownloadTaskItem, string, bool>(OnQueueLine), task, line, isError);
            return;
        }

        if (line.Contains("下载失败")) task.Failed = true;

        task.Logs.Add((isError ? "[ERR] " : "") + line);
        if (task.Logs.Count > 800) task.Logs.RemoveAt(0);
        AppendGlobalLog($"[{task.Id}] {line}");

        if (line.Contains("写出meta.json")) LoadExpected(task);
        if (line.Contains("开始解析")) task.Status = "解析中";
        else if (line.Contains("开始下载文件")) task.Status = "下载中";
        else if (line.Contains("开始合并分片")) task.Status = "合并中";
    }

    private void OnCoreProgress(DownloadTaskItem task, CoreProgress p)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action<DownloadTaskItem, CoreProgress>(OnCoreProgress), task, p);
            return;
        }

        if (task.Status == "启动中") task.Status = "下载中";

        if (!string.IsNullOrWhiteSpace(p.Engine))
            task.EngineType = p.Engine;
        if (!string.IsNullOrWhiteSpace(p.FileName) && !task.HasExplicitSaveName)
            task.Name = p.FileName;

        if (p.BytesDownloaded > 0)
        {
            if (string.IsNullOrWhiteSpace(p.Engine))
                task.EngineType = "DirectHttp";
            string doneStr = M3u8Core.FormatFileSize(p.BytesDownloaded);
            string totalStr = p.TotalBytes > 0 ? M3u8Core.FormatFileSize(p.TotalBytes) : "未知";
            task.ProgressTextOverride = $"{doneStr} / {totalStr}";
            task.ProgressPercent = Math.Clamp(p.Percent, 0, 100);
        }
        else
        {
            if (p.Total > 0) task.Expected = p.Total;
            if (p.Downloaded > 0) task.Done = p.Downloaded;
            if (task.Expected > 0)
                task.ProgressPercent = Math.Clamp(task.Done * 100.0 / task.Expected, 0, 100);
            else if (p.Percent > 0)
                task.ProgressPercent = Math.Clamp(p.Percent, 0, 100);
        }

        if (p.BytesPerSecond.HasValue && p.BytesPerSecond.Value > 0)
            task.Speed = M3u8Core.FormatFileSize(p.BytesPerSecond.Value) + "/s";
        else if (!string.IsNullOrWhiteSpace(p.Speed))
            task.Speed = p.Speed;

        var infoParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(p.Engine))
            infoParts.Add(p.Engine);
        if (p.ActiveRequests.HasValue && p.EffectiveConcurrency.HasValue)
            infoParts.Add($"并发 {p.ActiveRequests.Value}/{p.EffectiveConcurrency.Value}");
        else if (p.ActiveRequests.HasValue)
            infoParts.Add($"活跃 {p.ActiveRequests.Value}");
        if (p.RetryingChunks is > 0)
            infoParts.Add($"重试 {p.RetryingChunks.Value}");
        if (p.FailedChunks is > 0)
            infoParts.Add($"失败 {p.FailedChunks.Value}");
        task.ThreadInfo = infoParts.Count > 0 ? string.Join(" · ", infoParts) : "";

        if (!string.IsNullOrWhiteSpace(p.LastError))
        {
            task.LastError = p.LastError;
            if (p.RetryingChunks is > 0)
                task.Message = $"重试中 ({p.RetryingChunks}): {p.LastError}";
        }
        else if (!string.IsNullOrWhiteSpace(p.Stage))
        {
            if (p.Stage.Equals("RateLimitCooldown", StringComparison.OrdinalIgnoreCase))
                task.Message = "服务端限流 (429)，正在共享冷却等待...";
            else if (p.Stage.Contains("冷却") || p.Stage.Contains("限流"))
                task.Message = p.Stage;
            else if (p.Stage.Contains("限速"))
                task.Message = "限速等待中...";
        }
    }

    private async Task OnTaskFinished(DownloadTaskItem task, int code)
    {
        await Dispatcher.InvokeAsync(async () =>
        {
            if (task.ImmediateSalvageRequested)
            {
                task.ImmediateSalvageRequested = false;
                if (File.Exists(Path.Combine(task.TaskDir, "meta.json")))
                {
                    await RunSalvageAsync(task, manual: true);
                    return;
                }
                task.Status = "已停止";
                task.Message = "尚未解析出分片清单，无法兜底合并";
                TaskHistoryService.Save(_tasks);
                return;
            }

            var lastRes = task.Core.LastResult;
            task.Options.RequireExistingCheckpointMatch = false;
            if (!string.IsNullOrWhiteSpace(lastRes?.EngineUsed))
                task.EngineType = lastRes.EngineUsed;

            var cpInfo = task.EngineType == "DirectHttp"
                ? M3u8Core.GetDirectHttpCheckpointInfo(task.WorkDir, task.TaskId)
                : null;
            bool hasCheckpoint = lastRes?.CanResume == true || cpInfo != null;
            long resumableBytes = lastRes?.ResumableBytes > 0 ? lastRes.ResumableBytes : (cpInfo?.DownloadedBytes ?? 0);
            long resumableTotal = lastRes?.ResumableTotalBytes > 0 ? lastRes.ResumableTotalBytes : (cpInfo?.TotalBytes ?? 0);

            if (task.Cancelled)
            {
                task.CanResume = hasCheckpoint;
                task.FailureKind = CoreFailureKind.Canceled;
                task.HttpStatusCode = null;
                task.ResumableBytes = resumableBytes;
                task.ResumableTotalBytes = resumableTotal;
                task.Status = hasCheckpoint ? "已暂停" : "已停止";
                task.Speed = "";
                task.Message = hasCheckpoint
                    ? "已暂停，断点已保存（可随时点击「继续」恢复）"
                    : "已停止，已下分片保留在任务目录（可随时点击兜底合并）";
                AppendGlobalLog($"[{task.Id}] >>> {(hasCheckpoint ? "已暂停，断点已保留" : $"已停止，片段保留在 {task.TaskDir}")}");
                TaskHistoryService.Save(_tasks);
                UpdateSummary();
                return;
            }

            if (code != 0 || task.Failed)
            {
                task.CanResume = hasCheckpoint;
                task.FailureKind = lastRes?.FailureKind ?? (lastRes?.IsDiskFullError == true ? CoreFailureKind.DiskOrIo : CoreFailureKind.Unknown);
                task.HttpStatusCode = lastRes?.HttpStatusCode;
                task.ResumableBytes = resumableBytes;
                task.ResumableTotalBytes = resumableTotal;
                task.Status = "失败";
                task.Speed = "";
                if (lastRes?.IsDiskFullError == true || task.FailureKind == CoreFailureKind.DiskOrIo)
                {
                    task.Message = hasCheckpoint
                        ? "磁盘空间不足或写入失败（断点已保留，清理空间后可继续）"
                        : (!string.IsNullOrWhiteSpace(lastRes?.Message) ? lastRes.Message : "磁盘空间不足或写入失败");
                }
                else
                {
                    task.Message = !string.IsNullOrWhiteSpace(lastRes?.Message)
                        ? lastRes.Message
                        : $"退出码 {code}，片段目录: {task.TaskDir}";
                }
                AppendGlobalLog($"[{task.Id}] >>> 下载失败，退出码 {code}");

                if (task.EngineType is "HlsDash" or "HlsVod" && task.Options.AutoSalvage && File.Exists(Path.Combine(task.TaskDir, "meta.json")))
                {
                    await RunSalvageAsync(task, manual: false);
                }
                else
                {
                    TaskHistoryService.Save(_tasks);
                    UpdateSummary();
                }
                return;
            }

            task.CanResume = false;
            task.FailureKind = CoreFailureKind.None;
            task.HttpStatusCode = null;
            task.ResumableBytes = 0;
            task.ResumableTotalBytes = 0;
            task.Status = "成功";
            task.Speed = "";
            task.ProgressPercent = 100;
            if (task.Expected > 0) task.Done = task.Expected;
            task.OutputFilePath = !string.IsNullOrWhiteSpace(lastRes?.OutputPath)
                ? lastRes.OutputPath
                : FindMergedOutput(task.WorkDir, task.SaveName);
            task.Message = string.IsNullOrEmpty(task.OutputFilePath) ? "下载完成" : $"已保存至 {Path.GetFileName(task.OutputFilePath)}";
            AppendGlobalLog($"[{task.Id}] >>> 下载完成");

            TaskHistoryService.Save(_tasks);
            UpdateSummary();
        });
    }

    private async Task RunSalvageAsync(DownloadTaskItem task, bool manual)
    {
        if (task.Merging) return;
        task.Merging = true;
        string tag = manual ? "手动兜底合并" : "自动兜底合并";

        try
        {
            task.Status = manual ? "手动合并中" : "兜底合并中";
            task.Speed = "";
            AppendGlobalLog($"[{task.Id}] >>> 开始{tag}（跳过缺失片段）...");

            var req = new SalvageRequest
            {
                TaskDir = task.TaskDir,
                WorkDir = task.WorkDir,
                SaveName = task.SaveName,
                ExeDir = AppContext.BaseDirectory,
                Headers = task.Options.Headers,
                Proxy = task.Options.Proxy,
                TimeoutSeconds = task.Options.TimeoutSeconds,
                BinaryMerge = task.Options.BinaryMerge,
                Policy = task.Options.GapPolicy,
                Progress = msg => Dispatcher.BeginInvoke(() => AppendGlobalLog($"[{task.Id}] >>> {msg}"))
            };

            var result = await Task.Run(() => M3u8Core.Salvage(req));

            if (result.Success)
            {
                task.Status = result.ReportOnly ? "已检查缺口" : "部分完成";
                if (!result.ReportOnly && !string.IsNullOrEmpty(result.OutputPath))
                {
                    task.OutputFilePath = result.OutputPath;
                    task.Message = $"已合并 {result.ActualDuration:0}s（缺 {result.MissingIndices.Count} 片）→ {Path.GetFileName(result.OutputPath)}";
                }
                else
                {
                    task.Message = result.Message;
                }
            }
            else
            {
                task.Status = "兜底失败";
                task.Message = result.Message;
            }
            AppendGlobalLog($"[{task.Id}] >>> {task.Message}");
        }
        catch (Exception ex)
        {
            task.Status = "兜底失败";
            task.Message = ex.Message;
            AppendGlobalLog($"[{task.Id}] >>> {tag}异常: {ex.Message}");
        }
        finally
        {
            task.Merging = false;
            TaskHistoryService.Save(_tasks);
            UpdateSummary();
        }
    }

    private static string FindMergedOutput(string workDir, string saveName)
    {
        try
        {
            if (!Directory.Exists(workDir)) return "";
            string[] exts = { ".mp4", ".mkv", ".ts", ".m4a", ".aac" };
            foreach (var ext in exts)
            {
                string candidate = Path.Combine(workDir, saveName + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return "";
    }

    private void LoadExpected(DownloadTaskItem task)
    {
        string meta = Path.Combine(task.TaskDir, "meta.json");
        if (!File.Exists(meta)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(meta));
            if (doc.RootElement.TryGetProperty("m3u8Info", out var info))
            {
                if (info.TryGetProperty("count", out var count))
                    task.Expected = count.GetInt32();
                if (info.TryGetProperty("totalDuration", out var dur) && string.IsNullOrEmpty(task.DurationText))
                {
                    double sec = dur.GetDouble();
                    if (sec > 0) task.DurationText = TimeSpan.FromSeconds(sec).ToString(@"hh\:mm\:ss");
                }
            }
        }
        catch { }
    }

    private void Timer_Tick(object sender, EventArgs e)
    {
        foreach (var task in _queue.RunningTasks())
        {
            if (task.Expected <= 0) LoadExpected(task);
        }
        UpdateSummary();
    }

    private void AppendGlobalLog(string line)
    {
        TxtGlobalLog.AppendText(line + Environment.NewLine);
        if (TxtGlobalLog.Text.Length > 80000)
            TxtGlobalLog.Text = TxtGlobalLog.Text[^40000..];
        TxtGlobalLog.ScrollToEnd();
    }

    private void UpdateSummary()
    {
        var running = _queue.RunningTasks();
        int done = _tasks.Count(t => t.Status is "成功" or "部分完成");
        int bad = _tasks.Count(t => t.Status is "失败" or "兜底失败");
        TxtStatusLeft.Text = $"下载中 {running.Length} · 排队 {_queue.PendingCount()} · 总任务 {_tasks.Count}";
        TxtStatusRight.Text = $"已完成 {done} · 失败 {bad} · 最大并发 {_queue.MaxConcurrent}";
    }

    private void LoadSettingsToUi()
    {
        SetWorkDir.Text = _settings.WorkDir;
        SetMaxThreads.Text = _settings.MaxThreads;
        SetMinThreads.Text = _settings.MinThreads;
        SetRetry.Text = _settings.RetryCount;
        SetTimeout.Text = _settings.TimeOut;
        SetProxy.Text = _settings.Proxy;
        var effectiveAppProxy = FileHashService.ResolveEffectiveProxy(NetworkProxyMode.Inherit, "", _settings);
        SetProxyMode.SelectedIndex = effectiveAppProxy.EffectiveMode switch
        {
            NetworkProxyMode.Direct => 1,
            NetworkProxyMode.Custom => 2,
            _ => 0
        };
        SetHeaders.Text = _settings.Headers;

        SetDirectHttpConcurrency.Text = _settings.DirectHttpMaxConcurrency.ToString();
        SetHlsVodConcurrency.Text = _settings.HlsVodMaxConcurrency.ToString();
        SetYtdlpFragments.Text = _settings.YtdlpConcurrentFragments.ToString();
        SetGlobalMaxRequests.Text = _settings.GlobalMaxConcurrentRequests.ToString();
        SetPerHostMaxRequests.Text = _settings.PerHostMaxConcurrentRequests.ToString();
        SetGlobalSpeedLimitKBps.Text = _settings.GlobalSpeedLimitKBps.ToString();
        SetYtdlpSpeedLimitKBps.Text = _settings.YtdlpSpeedLimitKBps.ToString();
        CoreRunner.ConfigureCoreSession(_settings);

        SetAutoSalvage.IsChecked = _settings.AutoSalvage;
        SetBinaryMerge.IsChecked = _settings.BinaryMerge;
        SetNoMerge.IsChecked = _settings.NoMerge;
        SetDelTemp.IsChecked = _settings.DeleteTemp;
        SetNoProxy.IsChecked = _settings.NoProxy;
        SetAudioOnly.IsChecked = _settings.AudioOnly;
        SetFastStart.IsChecked = _settings.FastStart;
        SetDisableDate.IsChecked = _settings.DisableDate;
        SetDisableCheck.IsChecked = _settings.DisableCheck;

        SetGapPolicy.SelectedIndex = _settings.GapPolicy switch
        {
            "Conservative" => 1,
            "ReportOnly" => 2,
            _ => 0
        };

        _queue.MaxConcurrent = Math.Clamp(_settings.Concurrency, 1, 8);
        foreach (ComboBoxItem item in CmbConcurrent.Items)
        {
            if (item.Content?.ToString() == _queue.MaxConcurrent.ToString())
            {
                CmbConcurrent.SelectedItem = item;
                break;
            }
        }
    }

    private void BtnSetBrowseDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择默认输出目录" };
        if (Directory.Exists(SetWorkDir.Text))
            dlg.InitialDirectory = SetWorkDir.Text;
        if (dlg.ShowDialog(this) == true)
            SetWorkDir.Text = dlg.FolderName;
    }

    private void BtnSaveSettings_Click(object sender, RoutedEventArgs e)
    {
        _settings.WorkDir = SetWorkDir.Text.Trim();
        _settings.MaxThreads = SetMaxThreads.Text.Trim();
        _settings.MinThreads = SetMinThreads.Text.Trim();
        _settings.RetryCount = SetRetry.Text.Trim();
        _settings.TimeOut = SetTimeout.Text.Trim();
        _settings.Proxy = SetProxy.Text.Trim();
        _settings.ProxyMode = SetProxyMode.SelectedIndex switch
        {
            1 => NetworkProxyMode.Direct,
            2 => NetworkProxyMode.Custom,
            _ => NetworkProxyMode.SystemProxy
        };
        _settings.Headers = SetHeaders.Text.Trim();

        if (int.TryParse(SetDirectHttpConcurrency.Text.Trim(), out int dh))
            _settings.DirectHttpMaxConcurrency = Math.Clamp(dh, 1, 32);
        if (int.TryParse(SetHlsVodConcurrency.Text.Trim(), out int hv))
            _settings.HlsVodMaxConcurrency = Math.Clamp(hv, 1, 32);
        if (int.TryParse(SetYtdlpFragments.Text.Trim(), out int yf))
            _settings.YtdlpConcurrentFragments = Math.Clamp(yf, 1, 16);
        if (int.TryParse(SetGlobalMaxRequests.Text.Trim(), out int gm))
            _settings.GlobalMaxConcurrentRequests = Math.Clamp(gm, 1, 64);
        if (int.TryParse(SetPerHostMaxRequests.Text.Trim(), out int ph))
            _settings.PerHostMaxConcurrentRequests = Math.Clamp(ph, 1, 32);
        if (long.TryParse(SetGlobalSpeedLimitKBps.Text.Trim(), out long gs))
            _settings.GlobalSpeedLimitKBps = Math.Max(0, gs);
        if (long.TryParse(SetYtdlpSpeedLimitKBps.Text.Trim(), out long ys))
            _settings.YtdlpSpeedLimitKBps = Math.Max(0, ys);

        _settings.AutoSalvage = SetAutoSalvage.IsChecked == true;
        _settings.BinaryMerge = SetBinaryMerge.IsChecked == true;
        _settings.NoMerge = SetNoMerge.IsChecked == true;
        _settings.DeleteTemp = SetDelTemp.IsChecked == true;
        _settings.NoProxy = _settings.ProxyMode == NetworkProxyMode.Direct || SetNoProxy.IsChecked == true;
        if (_settings.NoProxy)
            _settings.ProxyMode = NetworkProxyMode.Direct;
        _settings.AudioOnly = SetAudioOnly.IsChecked == true;
        _settings.FastStart = SetFastStart.IsChecked == true;
        _settings.DisableDate = SetDisableDate.IsChecked == true;
        _settings.DisableCheck = SetDisableCheck.IsChecked == true;
        _settings.GapPolicy = SetGapPolicy.SelectedIndex switch
        {
            1 => "Conservative",
            2 => "ReportOnly",
            _ => "SkipGaps"
        };

        _settings.Save();
        CoreRunner.ConfigureCoreSession(_settings);
        LoadSettingsToUi();
        System.Windows.MessageBox.Show("全局设置已保存（全局并发与限速已即时生效）。", "提示", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
    }

    private void RefreshYtdlpStatus()
    {
        Task.Run(() =>
        {
            string exe = KTM3u8Downloader.Engines.YtdlpEngine.FindYtdlpPath();
            string ver = string.IsNullOrEmpty(exe) ? "" : KTM3u8Downloader.Engines.YtdlpEngine.GetVersion(exe);
            Dispatcher.BeginInvoke(() =>
            {
                TxtYtdlpStatus.Text = string.IsNullOrEmpty(exe)
                    ? "未安装（下载网站页面链接时需先下载）"
                    : $"已就绪 · 版本 {(string.IsNullOrEmpty(ver) ? "未知" : ver)}";
            });
        });
    }

    private async void BtnDownloadYtdlp_Click(object sender, RoutedEventArgs e)
    {
        BtnDownloadYtdlp.IsEnabled = false;
        BtnDownloadYtdlp.Content = "下载中...";
        BarYtdlpDownload.Visibility = Visibility.Visible;
        BarYtdlpDownload.Value = 0;

        try
        {
            var prog = new Progress<double>(pct => BarYtdlpDownload.Value = pct);
            await KTM3u8Downloader.Engines.YtdlpEngine.DownloadOrUpdateAsync(SetProxy.Text.Trim(), prog);
            RefreshYtdlpStatus();
            System.Windows.MessageBox.Show("yt-dlp 核心组件已下载/更新完成！", "成功", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("下载 yt-dlp 失败（可尝试在上方填入代理地址后重试）：\n" + ex.Message, "失败", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            BtnDownloadYtdlp.IsEnabled = true;
            BtnDownloadYtdlp.Content = "下载 / 更新 yt-dlp";
            BarYtdlpDownload.Visibility = Visibility.Collapsed;
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closingCompleted)
        {
            base.OnClosing(e);
            return;
        }

        if (_closingInProgress)
        {
            e.Cancel = true;
            return;
        }

        _timer.Stop();

        if (_queue.RunningTasks().Length > 0)
        {
            e.Cancel = true;
            _closingInProgress = true;
            try
            {
                // 顺序收尾：停派发 -> 取消在途并等待检查点落盘（最多 3 秒） -> 原子保存历史
                await _queue.StopAllAndWaitAsync(TimeSpan.FromSeconds(3));
            }
            finally
            {
                TaskHistoryService.Save(_tasks);
                _settings.Save();
                SnifferPanel.DownloadRequested -= OnSnifferDownloadRequested;
                SnifferPanel.RecaptureCandidateSelected -= OnSnifferRecaptureCandidateSelected;
                SnifferPanel.Cleanup();
                _closingCompleted = true;
                _closingInProgress = false;
                Close();
            }
            return;
        }

        _queue.StopAll();
        TaskHistoryService.Save(_tasks);
        _settings.Save();
        SnifferPanel.DownloadRequested -= OnSnifferDownloadRequested;
        SnifferPanel.Cleanup();
        _closingCompleted = true;
        base.OnClosing(e);
    }
}
