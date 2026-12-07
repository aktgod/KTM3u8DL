using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace KTM3u8Downloader
{
    class ProgressReporter
    {
        // 阶段 2：进度文本改为任务级，避免多任务共用一个静态缓存互相覆盖。
        private static string speed { get => DownloadContext.Current.SpeedText; set => DownloadContext.Current.SpeedText = value; }
        private static string progress { get => DownloadContext.Current.ProgressText; set => DownloadContext.Current.ProgressText = value; }

        static object lockThis = new object();
        public static void Report(string progress, string speed)
        {
            lock (lockThis)
            {
                int windowWith = 63;
                try
                {
                    windowWith = Console.WindowWidth;
                }
                catch (Exception e)
                {
                    // empty
                }
                if (!string.IsNullOrEmpty(progress)) ProgressReporter.progress = progress;
                if (!string.IsNullOrEmpty(speed)) ProgressReporter.speed = speed;
                string now = DateTime.Now.ToString("HH:mm:ss.000");
                var sub = windowWith - 4 - ProgressReporter.progress.Length - ProgressReporter.speed.Length - now.Length;
                if (sub <= 0) sub = 0;
                string print = now + " " + ProgressReporter.progress + " " + ProgressReporter.speed + new string(' ', sub);

                // 库模式下不写控制台（GUI 无控制台），改为推送结构化进度
                var ctx = DownloadContext.Current;
                if (ctx.ProgressSink != null)
                {
                    var snapshot = ParseProgress(ctx, ProgressReporter.progress, ProgressReporter.speed);
                    snapshot.Stage = ctx.VodStage;
                    ctx.ProgressSink.Report(ctx.VodMetrics?.Apply(snapshot) ?? snapshot);
                    return;
                }
                Console.Write("\r" + print + "\r");
            }
        }

        /// <summary>把 Watcher 生成的 "Progress: N/T (xx%)" 文本解析为结构化进度。</summary>
        private static CoreProgress ParseProgress(DownloadContext ctx, string prog, string spd)
        {
            var p = new CoreProgress
            {
                TaskId = ctx.TaskId,
                Speed = spd ?? "",
            };
            if (!string.IsNullOrEmpty(prog))
            {
                var m = System.Text.RegularExpressions.Regex.Match(prog, @"(\d+)\s*/\s*(\d+)");
                if (m.Success)
                {
                    int.TryParse(m.Groups[1].Value, out int d);
                    int.TryParse(m.Groups[2].Value, out int t);
                    p.Downloaded = d;
                    p.Total = t;
                }
                var pm = System.Text.RegularExpressions.Regex.Match(prog, @"([\d.]+)\s*%");
                if (pm.Success && double.TryParse(pm.Groups[1].Value, out double pv)) p.Percent = pv;
            }
            if (p.Total > 0 && p.Percent == 0)
                p.Percent = p.Downloaded * 100.0 / p.Total;
            return p;
        }
    }
}
