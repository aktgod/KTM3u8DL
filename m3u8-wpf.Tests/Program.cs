using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using KTM3u8DL.Converters;
using KTM3u8DL.Models;
using KTM3u8DL.Views;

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

    private static void TestSnifferViewCleanup()
    {
        if (Application.Current == null)
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources["BoolToVis"] = new BoolToVisibilityConverter();
            app.Resources["NullToVis"] = new NullOrEmptyToVisibilityConverter();
            app.Resources["ZeroToVis"] = new IntZeroToVisibilityConverter();
            app.Resources["InverseBool"] = new InverseBoolConverter();
        }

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

    private static void PumpDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }
}
