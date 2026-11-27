using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KTM3u8Downloader
{
    class LOGGER
    {
        public const int Default = 1;
        public const int Error = 2;
        public const int Warning = 3;

        public static string LOGFILE { get => DownloadContext.Current.LOGFILE; set => DownloadContext.Current.LOGFILE = value; }
        public static bool STOPLOG { get => DownloadContext.Current.STOPLOG; set => DownloadContext.Current.STOPLOG = value; }

        /// <summary>
        /// 任务级输出钩子。非 null 时 PrintLine 走此回调而不写控制台。
        /// 阶段 2：转发到当前任务上下文，供 GUI 按任务接日志，互不串台。
        /// 参数为 (文本, 级别)，级别同 Default/Error/Warning。
        /// </summary>
        public static Action<string, int> OutputHook
        {
            get => DownloadContext.Current.LogSink;
            set => DownloadContext.Current.LogSink = value;
        }
        public static string FindLog(string dir)
        {
            DirectoryInfo d = new DirectoryInfo(dir);
            foreach (FileInfo fi in d.GetFiles())
            {
                if (fi.Extension.ToUpper() == ".LOG")
                {
                    return fi.FullName;
                }
            }
            return "";
        }

        // 阶段 2：日志文件名生成的进程级锁，避免并发任务同一毫秒撞名。
        private static readonly object _logInitLock = new object();

        public static void InitLog()
        {
            lock (_logInitLock)
            {
                string dir = Path.GetDirectoryName(LOGFILE);
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                var fileName = Path.GetFileNameWithoutExtension(LOGFILE);
                string candidate = LOGFILE;
                int index = 1;
                // CreateNew 原子创建：即使时间戳相同也能保证每个任务拿到独立文件
                while (true)
                {
                    try
                    {
                        using (var fs = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write))
                        using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                        {
                            string init = "LOG " + DateTime.Now.ToString("yyyy/MM/dd") + "\r\n"
                                + "Save Path: " + dir + "\r\n"
                                + "Task Start: " + DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss") + "\r\n"
                                + "Task CommandLine: " + Environment.CommandLine;
                            if (File.Exists(Path.Combine(Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName), "KT的自用m3u8下载器.args.txt")))
                                init += "\r\nAdditional Args: " + File.ReadAllText(Path.Combine(Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName), "KT的自用m3u8下载器.args.txt"));
                            init += "\r\n\r\n";
                            sw.Write(init);
                        }
                        LOGFILE = candidate;
                        return;
                    }
                    catch (IOException)
                    {
                        // 文件已存在（含并发竞争），换序号重试
                        candidate = Path.Combine(dir, $"{fileName}-{index++}.log");
                    }
                }
            }
        }

        //读写锁机制，当资源被占用，其他线程等待
        static ReaderWriterLockSlim LogWriteLock = new ReaderWriterLockSlim();

        public static void PrintLine(string text, int printLevel = 1)
        {
            if (OutputHook != null)
            {
                try { OutputHook(text, printLevel); } catch { }
                return;
            }
            int windowWith = 63;
            try
            {
                windowWith = Console.WindowWidth;
            }
            catch (Exception e)
            {
               // empty
            }
            switch (printLevel)
            {
                case 0:
                    Console.Write("\r" + new string(' ', windowWith - 1) + "\r");
                    Console.WriteLine(" ".PadRight(12) + " " + text);
                    break;
                case 1:
                    Console.Write("\r" + new string(' ', windowWith - 1) + "\r");
                    Console.Write(DateTime.Now.ToString("HH:mm:ss.fff") + " ");
                    Console.WriteLine(text);
                    break;
                case 2:
                    Console.Write("\r" + new string(' ', windowWith - 1) + "\r");
                    Console.Write(DateTime.Now.ToString("HH:mm:ss.fff") + " ");
                    Console.ForegroundColor = ConsoleColor.Red;
                    Console.WriteLine(text);
                    Console.ResetColor();
                    break;
                case 3:
                    Console.Write("\r" + new string(' ', windowWith - 1) + "\r");
                    Console.Write(DateTime.Now.ToString("HH:mm:ss.fff") + " ");
                    Console.ForegroundColor = ConsoleColor.DarkYellow;
                    Console.WriteLine(text);
                    Console.ResetColor();
                    break;
            }
        }

        public static void WriteLine(string text)
        {
            if (STOPLOG)
                return;
            if (!File.Exists(LOGFILE))
                return;

            try
            {
                string file = LOGFILE;
                //进入写入
                LogWriteLock.EnterWriteLock();
                using (StreamWriter sw = File.AppendText(file))
                {
                    sw.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " / (NORMAL) " + text, Encoding.UTF8);
                }
            }
            catch (Exception)
            {

            }
            finally
            {
                //释放占用
                LogWriteLock.ExitWriteLock();
            }
        }

        public static void WriteLineError(string text)
        {
            if (!File.Exists(LOGFILE))
                return;
            try
            {
                string file = LOGFILE;
                //进入写入
                LogWriteLock.EnterWriteLock();
                using (StreamWriter sw = File.AppendText(file))
                {
                    sw.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " / (ERROR) " + text, Encoding.UTF8);
                }
            }
            catch (Exception)
            {

            }
            finally
            {
                //释放占用
                LogWriteLock.ExitWriteLock();
            }
        }

        public static void Show(string text)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine(DateTime.Now.ToString("o") + "  " + text);
            while (Console.ForegroundColor == ConsoleColor.Red)
                Console.ResetColor();
        }
    }
}
