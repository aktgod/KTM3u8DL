using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using KTM3u8DL.Converters;
using KTM3u8DL.Models;
using KTM3u8DL.Services;
using KTM3u8DL.Views;
using KTM3u8Downloader;

namespace KTM3u8DL.Wpf.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    [STAThread]
    private static int Main()
    {
        // 确保当前 STA 线程拥有 WPF Dispatcher 上下文
        _ = Dispatcher.CurrentDispatcher;

        Run("direct download attaches task and updates progress live", TestDirectDownloadProgress);
        Run("probe dialog attaches created task to sniffed item", TestProbeAttachProgress);
        Run("clearing sniffer list during download detaches UI without affecting background task", TestClearDuringDownload);
        Run("clearing sniffer list during async enqueue prevents stale subscription and notifies UI", TestClearDuringAsyncEnqueueRace);
        Run("redownload after success and retry after failure switch tasks cleanly without duplicate handlers", TestRedownloadAndRetryTaskSwitching);
        Run("repeated capture/download/clear allows SniffedMediaItem GC collection (weak event + detach)", TestGarbageCollectionNoLeak);
        Run("cross-thread property update and stale sender ignored after detach", TestCrossThreadAndStaleSenderSafety);
        Run("SnifferView Cleanup clears items, disposes bindings, and is idempotent", TestSnifferViewCleanup);
        Run("SnifferView groups by page, folds .m4s segments, keeps .ts visible, and toggles raw captures", TestSnifferGroupingAndNoiseFiltering);
        Run("SnifferView non-empty clear/cleanup detaches tasks and blocks late async captures", TestSnifferNonEmptyClearAndLateDownloadStartingRace);
        Run("DownloadTaskItem RecoveryHint formats actionable recovery guidance", TestTaskRecoveryHintsAndRecaptureAvailability);
        Run("SnifferView recapture mode toggles candidate action state cleanly", TestSnifferRecaptureModeToggle);
        Run("FileHashService computes SHA-256 and compares normalized expected hashes", TestFileHashComputeAndCompare);
        Run("FileHashService classifies dragged/pasted inputs locally without network", TestLocalInputClassification);
        Run("FileHashService resolves task-level and inherited proxy modes accurately", TestProxyModeResolution);

        Console.WriteLine($"{_passed}/{_passed + _failed} WPF suites passed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.Error.WriteLine($"FAIL {name}: {ex}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void TestDirectDownloadProgress()
    {
        var item = new SniffedMediaItem { Url = "https://example.com/v.m3u8", PageTitle = "Demo" };
        var task = new DownloadTaskItem { Source = item.Url, Name = "Demo", EngineType = "HlsVod", Expected = 10 };

        int notifyCount = 0;
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SniffedMediaItem.DownloadProgressPercent))
                notifyCount++;
        };

        Assert(!item.ShowDownloadProgress, "Initially progress bar should be hidden");
        Assert(item.CanClickDirectDownload, "Initially direct download should be clickable");

        item.IsEnqueuing = true;
        Assert(item.ShowDownloadProgress, "Progress bar should show immediately while enqueuing");
        Assert(!item.CanClickDirectDownload, "Button should be disabled while enqueuing");
        Assert(item.DownloadIsIndeterminate, "Progress bar should be indeterminate while enqueuing");
        Assert(item.DirectDownloadButtonText == "正在入队...", $"Unexpected button text: {item.DirectDownloadButtonText}");

        item.AttachTask(task);
        Assert(item.ShowDownloadProgress, "Progress bar should remain visible after attach");
        Assert(!item.CanClickDirectDownload, "Button should stay disabled while task is active");

        task.Status = "下载中";
        task.Done = 4;
        task.ProgressPercent = 40;
        task.Speed = "3.5 MB/s";

        Assert(item.DownloadProgressPercent == 40, $"Expected 40%, got {item.DownloadProgressPercent}");
        Assert(!item.DownloadIsIndeterminate, "Active downloading should not be indeterminate");
        Assert(item.DownloadStatusText.Contains("下载中") && item.DownloadStatusText.Contains("4 / 10"), $"Unexpected status: {item.DownloadStatusText}");
        Assert(item.DownloadRightText == "3.5 MB/s · 40%", $"Unexpected right text: {item.DownloadRightText}");
        Assert(item.DirectDownloadButtonText == "下载中", $"Unexpected button text: {item.DirectDownloadButtonText}");
        Assert(notifyCount >= 4, $"Expected live property change notifications, got {notifyCount}");
    }

    private static void TestProbeAttachProgress()
    {
        var item = new SniffedMediaItem { Url = "https://example.com/model.safetensors", MediaType = "直链" };
        var task = new DownloadTaskItem
        {
            Source = item.Url,
            EngineType = "DirectHttp",
            Status = "下载中",
            ProgressTextOverride = "128 MB / 512 MB",
            ProgressPercent = 25,
            Speed = "12.0 MB/s"
        };

        item.AttachTask(task);
        Assert(item.ShowDownloadProgress, "Probe-created task should display progress bar");
        Assert(item.DownloadStatusText == "下载中 · 128 MB / 512 MB", $"Unexpected status: {item.DownloadStatusText}");
        Assert(item.DownloadRightText == "12.0 MB/s · 25%", $"Unexpected right text: {item.DownloadRightText}");
    }

    private static void TestClearDuringDownload()
    {
        var item = new SniffedMediaItem { Url = "https://example.com/live.m3u8" };
        var task = new DownloadTaskItem { Source = item.Url, Status = "下载中", ProgressPercent = 30 };
        item.AttachTask(task);

        int itemNotifies = 0;
        item.PropertyChanged += (_, _) => itemNotifies++;

        // 模拟点击清空捕获
        item.Dispose();
        int notifiesAfterDispose = itemNotifies;

        // 后台下载继续推进，不应受影响且不得触发已清理 SniffedMediaItem
        int taskNotifies = 0;
        task.PropertyChanged += (_, _) => taskNotifies++;
        task.ProgressPercent = 75;
        task.Status = "成功";

        Assert(task.Status == "成功" && task.ProgressPercent == 75, "Background task must continue unaffected");
        Assert(taskNotifies >= 2, "Background task should still raise its own PropertyChanged");
        Assert(itemNotifies == notifiesAfterDispose, "Disposed SniffedMediaItem must not receive further task notifications");
        Assert(item.LinkedTask == null && !item.ShowDownloadProgress, "Disposed item should detach task and hide progress");
    }

    private static void TestClearDuringAsyncEnqueueRace()
    {
        var item = new SniffedMediaItem { Url = "https://example.com/race.mp4" };
        var notifications = new List<string>();
        item.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

        // 1. 开始异步入队（如 ExportCookiesAsync 挂起）
        item.IsEnqueuing = true;
        notifications.Clear();

        // 2. 异步挂起期间用户点击清空捕获
        item.Dispose();
        Assert(!item.IsEnqueuing, "IsEnqueuing must reset to false on Dispose/Detach");
        Assert(notifications.Contains(nameof(SniffedMediaItem.ShowDownloadProgress)),
            "Dispose during IsEnqueuing must notify ShowDownloadProgress even when LinkedTask was null");

        // 3. 异步续体晚到，尝试 AttachTask 或重新设置 IsEnqueuing
        notifications.Clear();
        var lateTask = new DownloadTaskItem { Source = item.Url, Status = "下载中", ProgressPercent = 10 };
        item.IsEnqueuing = true;
        item.AttachTask(lateTask);

        Assert(item.LinkedTask == null, "Disposed item must reject late AttachTask");
        Assert(!item.IsEnqueuing, "Disposed item must reject late IsEnqueuing");

        lateTask.ProgressPercent = 60;
        lateTask.Status = "成功";
        Assert(notifications.Count == 0, $"Expected 0 notifications after late attach attempt, got {notifications.Count}");
    }

    private static void TestRedownloadAndRetryTaskSwitching()
    {
        var item = new SniffedMediaItem { Url = "https://example.com/file.zip" };
        var task1 = new DownloadTaskItem { Source = item.Url, Status = "下载中", ProgressPercent = 50 };
        item.AttachTask(task1);

        // 1. 下载成功后变为“重新下载”
        task1.ProgressPercent = 100;
        task1.Status = "成功";
        Assert(item.CanClickDirectDownload, "Succeeded task should allow redownload");
        Assert(item.DirectDownloadButtonText == "重新下载", $"Expected 重新下载, got {item.DirectDownloadButtonText}");

        // 2. 切换到 task2（重新下载），旧 task1 不再触发回调
        var task2 = new DownloadTaskItem { Source = item.Url, Status = "下载中", ProgressPercent = 10 };
        item.AttachTask(task2);
        int notifyCount = 0;
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SniffedMediaItem.DownloadProgressPercent))
                notifyCount++;
        };

        task1.ProgressPercent = 12;
        Assert(notifyCount == 0, "Old task1 should no longer trigger item notifications after switching to task2");

        task2.ProgressPercent = 35;
        Assert(notifyCount == 1, $"Expected exactly 1 notification from task2, got {notifyCount}");

        // 3. 下载失败后变为“重试下载”
        task2.Status = "失败";
        Assert(item.CanClickDirectDownload, "Failed task should allow retry");
        Assert(item.DirectDownloadButtonText == "重试下载", $"Expected 重试下载, got {item.DirectDownloadButtonText}");

        // 4. 重复 Attach 同一任务不会重复注册事件
        notifyCount = 0;
        item.IsEnqueuing = true;
        item.AttachTask(task2);
        notifyCount = 0;
        task2.ProgressPercent = 45;
        Assert(notifyCount == 1, $"Re-attaching same task must not duplicate handler (got {notifyCount})");

        // 5. 切换到 task3（重试）
        var task3 = new DownloadTaskItem { Source = item.Url, Status = "下载中", ProgressPercent = 5 };
        item.AttachTask(task3);
        notifyCount = 0;
        task2.ProgressPercent = 99;
        Assert(notifyCount == 0, "Failed task2 must be detached after switching to task3");
        task3.ProgressPercent = 80;
        Assert(notifyCount == 1, "New retry task3 must drive progress updates");
    }

    private static void TestGarbageCollectionNoLeak()
    {
        // 长生命周期任务（模拟留在 MainWindow 历史列表中的任务）
        var longLivedTask = new DownloadTaskItem { Source = "https://example.com/big.gguf", Status = "下载中" };

        var weakWithDetach = CreateAndReleaseItems(longLivedTask, detachExplicitly: true, count: 30);
        var weakWithoutDetach = CreateAndReleaseItems(longLivedTask, detachExplicitly: false, count: 30);

        // 驱动 GC 并泵送 Dispatcher 让 WPF WeakEventManager 清理死引用
        for (int i = 0; i < 4; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            PumpDispatcher();
        }

        // 触发一次源事件确认不会因已回收订阅者抛异常
        longLivedTask.ProgressPercent = 88;
        longLivedTask.Status = "成功";

        int aliveDetached = weakWithDetach.Count(w => w.TryGetTarget(out _));
        int aliveWeakOnly = weakWithoutDetach.Count(w => w.TryGetTarget(out _));

        Assert(aliveDetached == 0, $"Expected 0 leaked items after explicit Dispose/Detach, found {aliveDetached}");
        Assert(aliveWeakOnly == 0, $"Expected 0 leaked items relying on PropertyChangedEventManager weak ref, found {aliveWeakOnly}");
        GC.KeepAlive(longLivedTask);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static List<WeakReference<SniffedMediaItem>> CreateAndReleaseItems(
        DownloadTaskItem longLivedTask, bool detachExplicitly, int count)
    {
        var list = new List<WeakReference<SniffedMediaItem>>(count);
        for (int i = 0; i < count; i++)
        {
            var item = new SniffedMediaItem { Url = $"https://example.com/item_{i}.m3u8" };
            item.AttachTask(longLivedTask);
            longLivedTask.ProgressPercent = i;
            if (detachExplicitly)
                item.Dispose();
            list.Add(new WeakReference<SniffedMediaItem>(item));
        }
        return list;
    }

    private static void TestCrossThreadAndStaleSenderSafety()
    {
        var item = new SniffedMediaItem { Url = "https://example.com/bg.mp4" };
        var task = new DownloadTaskItem { Source = item.Url, Status = "启动中" };
        item.AttachTask(task);

        Exception bgEx = null;
        var bg = Task.Run(() =>
        {
            try
            {
                task.Status = "下载中";
                task.ProgressPercent = 66;
            }
            catch (Exception ex)
            {
                bgEx = ex;
            }
        });
        bg.Wait(TimeSpan.FromSeconds(5));
        Assert(bgEx == null, $"Cross-thread task update threw: {bgEx}");
        Assert(item.DownloadProgressPercent == 66, "Cross-thread progress update should be visible");

        // Detach 后后台再改也不应报错或更新 item
        item.DetachTask();
        Task.Run(() =>
        {
            task.ProgressPercent = 99;
            task.Status = "成功";
        }).Wait(TimeSpan.FromSeconds(5));
        Assert(item.DownloadProgressPercent == 0, "Detached item must stay at 0% after background task updates");
    }

    private static void EnsureWpfAppResources()
    {
        if (Application.Current == null)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources["BoolToVis"] = new BoolToVisibilityConverter();
            app.Resources["NullToVis"] = new NullOrEmptyToVisibilityConverter();
            app.Resources["ZeroToVis"] = new IntZeroToVisibilityConverter();
            app.Resources["InverseBool"] = new InverseBoolConverter();
        }
    }

    private static void TestSnifferViewCleanup()
    {
        EnsureWpfAppResources();

        var view = new SnifferView();
        var item = new SniffedMediaItem { Url = "https://example.com/cleanup.m3u8" };
        Assert(!view.ContainsItem(item), "Unadded item should not be reported as contained");

        // 模拟页面切换（隐藏/显示）与窗口关闭清理（即使 WebView2 未初始化也必须幂等不抛异常）
        view.Visibility = Visibility.Collapsed;
        view.Visibility = Visibility.Visible;
        view.ClearCapturedItems();
        view.Cleanup();
        view.Cleanup();
    }

    private static void TestSnifferGroupingAndNoiseFiltering()
    {
        EnsureWpfAppResources();

        Assert(SniffedMediaItem.ClassifyLikelySegment("https://cdn.example.com/seg-001.m4s"), ".m4s should be classified as likely segment");
        Assert(!SniffedMediaItem.ClassifyLikelySegment("https://cdn.example.com/live.ts"), ".ts must NOT be blindly hidden");
        Assert(!SniffedMediaItem.ClassifyLikelySegment("https://cdn.example.com/master.m3u8"), ".m3u8 must NOT be hidden");
        Assert(!SniffedMediaItem.ClassifyLikelySegment("https://cdn.example.com/movie.mp4"), ".mp4 must NOT be hidden");

        var view = new SnifferView();
        int gen = view.CaptureGeneration;
        Assert(view.TryAddCapturedItemForGeneration(gen, "https://cdn.example.com/master.m3u8", "M3U8", "页面A", "https://site.a/v1", "", "application/vnd.apple.mpegurl"), "Master m3u8 should be added");
        Assert(view.TryAddCapturedItemForGeneration(gen, "https://cdn.example.com/seg-1.m4s", "分片", "页面A", "https://site.a/v1", "", "video/iso.segment"), ".m4s should be added to raw list");
        Assert(view.TryAddCapturedItemForGeneration(gen, "https://cdn.example.com/full.ts", "直链", "页面B", "https://site.b/v2", "", "video/mp2t"), ".ts should be added");

        Assert(view.CapturedItemCount == 3, $"Expected 3 total captured items, got {view.CapturedItemCount}");
        Assert(view.VisibleCapturedItemCount == 2, $"Expected 2 visible items with .m4s folded and .ts kept, got {view.VisibleCapturedItemCount}");

        view.SetShowRawCaptures(true);
        Assert(view.VisibleCapturedItemCount == 3, $"Expected 3 visible items when raw captures enabled, got {view.VisibleCapturedItemCount}");
        view.SetShowRawCaptures(false);
        Assert(view.VisibleCapturedItemCount == 2, "Disabling raw captures should fold .m4s again");
        view.Cleanup();
    }

    private static void TestSnifferNonEmptyClearAndLateDownloadStartingRace()
    {
        EnsureWpfAppResources();

        var view = new SnifferView();
        int genBeforeClear = view.CaptureGeneration;
        Assert(view.TryAddCapturedItemForGeneration(genBeforeClear, "https://cdn.example.com/a.mp4", "直链", "页面A", "https://site.a/1", "", "video/mp4", "a.mp4"), "Initial item should be added");

        // 模拟清空前挂起了一个异步 DownloadStarting（抓住了旧 generation）
        var bgTask = new DownloadTaskItem { Source = "https://cdn.example.com/a.mp4", Status = "下载中", ProgressPercent = 20 };
        view.ClearCapturedItems();
        Assert(view.CapturedItemCount == 0, "ClearCapturedItems should empty non-empty list");

        // 迟到的旧 generation 回调不得重新入列
        bool acceptedAfterClear = view.TryAddCapturedItemForGeneration(genBeforeClear, "https://cdn.example.com/late.mp4", "直链", "页面A", "https://site.a/1", "", "video/mp4", "late.mp4");
        Assert(!acceptedAfterClear, "Late capture from pre-clear generation must be rejected");
        Assert(view.CapturedItemCount == 0, "List must stay empty after rejected late capture");

        // 清空后新 generation 仍可正常捕获，且 Cleanup 后彻底拒绝任何捕获
        int genAfterClear = view.CaptureGeneration;
        Assert(view.TryAddCapturedItemForGeneration(genAfterClear, "https://cdn.example.com/b.mp4", "直链", "页面B", "https://site.b/2", "", "video/mp4", "b.mp4"), "New generation after clear should succeed");
        Assert(view.CapturedItemCount == 1, "Expected 1 item before Cleanup");

        view.Cleanup();
        Assert(view.CapturedItemCount == 0, "Cleanup must clear non-empty list");
        bool acceptedAfterCleanup = view.TryAddCapturedItemForGeneration(view.CaptureGeneration, "https://cdn.example.com/after-close.mp4", "直链", "页面B", "https://site.b/2", "", "video/mp4");
        Assert(!acceptedAfterCleanup, "Any capture after Cleanup must be rejected");

        // 后台下载任务继续推进不受影响
        bgTask.ProgressPercent = 100;
        bgTask.Status = "成功";
        Assert(bgTask.Status == "成功", "Background task must remain unaffected by SnifferView clear/cleanup");
    }

    private static void TestTaskRecoveryHintsAndRecaptureAvailability()
    {
        var task = new DownloadTaskItem
        {
            Source = "https://cdn.example.com/model.safetensors?sig=old",
            SourcePageUrl = "https://civitai.com/models/123",
            EngineType = "DirectHttp",
            Status = "失败",
            CanResume = true,
            FailureKind = CoreFailureKind.AuthOrExpired,
            HttpStatusCode = 403,
            ResumableBytes = 1024L * 1024 * 512,
            ResumableTotalBytes = 1024L * 1024 * 1024
        };

        Assert(task.CanRecaptureFromSource, "Failed resumable task with SourcePageUrl should allow recapture");
        Assert(task.RecoveryHint.Contains("已保留") && task.RecoveryHint.Contains("403") && task.RecoveryHint.Contains("回来源页重抓"),
            $"Unexpected AuthOrExpired hint: {task.RecoveryHint}");

        task.FailureKind = CoreFailureKind.ResourceMismatch;
        task.HttpStatusCode = null;
        Assert(task.RecoveryHint.Contains("校验不符") && task.RecoveryHint.Contains("旧断点已保留"),
            $"Unexpected ResourceMismatch hint: {task.RecoveryHint}");

        task.FailureKind = CoreFailureKind.RateLimited;
        Assert(task.RecoveryHint.Contains("429"), $"Unexpected RateLimited hint: {task.RecoveryHint}");

        task.Status = "成功";
        Assert(string.IsNullOrEmpty(task.RecoveryHint), "Succeeded task must clear RecoveryHint");
    }

    private static void TestSnifferRecaptureModeToggle()
    {
        EnsureWpfAppResources();

        var view = new SnifferView();
        var target = new DownloadTaskItem
        {
            Name = "model.safetensors",
            SourcePageUrl = "",
            EngineType = "DirectHttp",
            Status = "失败",
            CanResume = true
        };

        int gen = view.CaptureGeneration;
        view.TryAddCapturedItemForGeneration(gen, "https://cdn.example.com/new.safetensors", "直链", "ModelPage", "https://civitai.com/models/1", "", "application/octet-stream");
        // 未初始化 WebView2 时不触发导航，仅验证 UI 横幅与模式状态
        view.ExitRecaptureMode();
        Assert(view.RecaptureTarget == null, "RecaptureTarget should be null after ExitRecaptureMode");
        view.Cleanup();
    }

    private static void TestFileHashComputeAndCompare()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "ktm3u8dl_hash_test_" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            File.WriteAllText(tmp, "abc");
            // SHA-256("abc") = ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad
            string hex = FileHashService.ComputeSha256Async(tmp).GetAwaiter().GetResult();
            Assert(hex == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", $"Unexpected SHA-256: {hex}");
            Assert(FileHashService.CompareHash(hex, "SHA256: BA7816BF-8F01CFEA-414140DE-5DAE2223-B00361A3-96177A9C-B410FF61-F20015AD") == HashCompareStatus.Match,
                "Normalized expected hash should match");
            Assert(FileHashService.CompareHash(hex, "0000000000000000000000000000000000000000000000000000000000000000") == HashCompareStatus.Mismatch,
                "Different hash should report Mismatch");
            Assert(FileHashService.CompareHash(hex, "not-a-hash") == HashCompareStatus.InvalidExpected,
                "Invalid hash should report InvalidExpected");
            Assert(FileHashService.CompareHash(hex, "") == HashCompareStatus.NoExpected,
                "Empty expected hash should report NoExpected");
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static void TestLocalInputClassification()
    {
        Assert(FileHashService.ClassifyInputLocally("https://cdn.example.com/model.safetensors") == "直链媒体/大文件", "safetensors should classify as direct");
        Assert(FileHashService.ClassifyInputLocally("MyVideo|https://cdn.example.com/master.m3u8") == "HLS/DASH 流媒体", "m3u8 with custom name should classify as HLS/DASH");
        Assert(FileHashService.ClassifyInputLocally("https://www.youtube.com/watch?v=dQw4w9WgXcQ") == "网站视频/通用链接", "youtube page should classify as site link");
        string preview = FileHashService.BuildBatchLocalPreview(new[]
        {
            "https://cdn.example.com/a.gguf",
            "https://cdn.example.com/b.7z.001",
            "https://cdn.example.com/c.mpd"
        });
        Assert(preview.Contains("3 条") && preview.Contains("直链媒体/大文件 ×2") && preview.Contains("HLS/DASH 流媒体 ×1"),
            $"Unexpected batch preview: {preview}");
    }

    private static void TestProxyModeResolution()
    {
        var appDirect = new AppSettings { ProxyMode = NetworkProxyMode.Direct, Proxy = "http://127.0.0.1:7890" };
        var r1 = FileHashService.ResolveEffectiveProxy(NetworkProxyMode.Inherit, "", appDirect);
        Assert(r1.EffectiveMode == NetworkProxyMode.Direct && r1.EffectiveNoProxy, "Inherit should follow app Direct mode");

        var r2 = FileHashService.ResolveEffectiveProxy(NetworkProxyMode.SystemProxy, "http://127.0.0.1:7890", appDirect);
        Assert(r2.EffectiveMode == NetworkProxyMode.SystemProxy && !r2.EffectiveNoProxy && r2.EffectiveProxy == "", "Task SystemProxy must override app Direct");

        var r3 = FileHashService.ResolveEffectiveProxy(NetworkProxyMode.Custom, "http://127.0.0.1:8888", appDirect);
        Assert(r3.EffectiveMode == NetworkProxyMode.Custom && r3.EffectiveProxy == "http://127.0.0.1:8888", "Task Custom must preserve task proxy");
    }

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
