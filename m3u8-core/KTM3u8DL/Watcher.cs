using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Timers;

namespace KTM3u8Downloader
{
    class Watcher
    {
        private string dir = string.Empty;
        private int total = 0;
        private int now = 0;
        private int partsCount = 0;
        FileSystemWatcher watcher = new FileSystemWatcher();
        private readonly DownloadContext _ctx;

        public int Total { get => total; set => total = value; }
        public int Now { get => now; set => now = value; }
        public int PartsCount { get => partsCount; set => partsCount = value; }
        public static double TotalDuration { get => DownloadContext.Current.TotalDuration; set => DownloadContext.Current.TotalDuration = value; }

        public Watcher(string Dir)
        {
            this.dir = Dir;
            _ctx = DownloadContext.Current;
        }

        public void WatcherStrat()
        {
            for (int i = 0; i < PartsCount; i++)
            {
                Now += Global.GetFileCount(dir + "\\Part_" + i.ToString(DownloadManager.partsPadZero), ".ts");
            }
            watcher.Path = dir;
            watcher.Filter = "*.ts";
            watcher.IncludeSubdirectories = true;  //包括子目录
            watcher.EnableRaisingEvents = true;    //开启提交事件
            watcher.Created += new FileSystemEventHandler(OnCreated);
            watcher.Renamed += new RenamedEventHandler(OnCreated);
            watcher.Deleted += new FileSystemEventHandler(OnDeleted);
        }

        public void WatcherStop()
        {
            watcher.Dispose();
        }

        private void OnCreated(object source, FileSystemEventArgs e)
        {
            using (new DownloadContextScope(_ctx)) HandleCountChange(e.FullPath, +1);
        }

        private void OnRenamed(object source, RenamedEventArgs e)
        {
            using (new DownloadContextScope(_ctx)) HandleCountChange(e.FullPath, +1);
        }

        private void OnDeleted(object source, FileSystemEventArgs e)
        {
            using (new DownloadContextScope(_ctx)) HandleCountChange(e.FullPath, -1);
        }

        /// <summary>统一处理片段数量变化并上报进度。FileSystemWatcher 回调在线程池执行，
        /// 由调用方通过 DownloadContextScope 绑定创建时的任务上下文。</summary>
        private void HandleCountChange(string fullPath, int delta)
        {
            if (Path.GetFileNameWithoutExtension(fullPath).StartsWith("Part"))
                return;
            Now += delta;
            if (Now > Total || now == 0)
                return;
            string downloadedSize = Global.FormatFileSize(DownloadManager.DownloadedSize);
            string estimatedSize = Global.FormatFileSize(DownloadManager.DownloadedSize * total / now);
            int padding = downloadedSize.Length > estimatedSize.Length ? downloadedSize.Length : estimatedSize.Length;
            DownloadManager.ToDoSize = (DownloadManager.DownloadedSize * total / now) - DownloadManager.DownloadedSize;
            string percent = (Convert.ToDouble(now) / Convert.ToDouble(total) * 100).ToString("0.00") + "%";
            var print = "Progress: " + Now + "/" + Total
                + $" ({percent}) -- {downloadedSize.PadLeft(padding)}/{estimatedSize.PadRight(padding)}";
            ProgressReporter.Report(print, "");
        }
    }
}
