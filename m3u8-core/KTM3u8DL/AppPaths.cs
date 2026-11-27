using System;
using System.IO;

namespace KTM3u8Downloader
{
    /// <summary>
    /// 可写数据统一路径（配置 / 日志 / 异常记录 / 默认下载目录）。
    ///
    /// 两种模式：
    /// 1) 便携模式——程序目录下存在 portable.flag，且该目录可写：
    ///    全部数据留在程序目录内（config / logs / download），删文件夹即卸载干净。
    /// 2) 常规模式——没有标记或程序目录只读（如装在 Program Files）：
    ///    回退到 %LOCALAPPDATA%\KTM3u8DL，保证任何安装位置都能运行。
    /// </summary>
    public static class AppPaths
    {
        private const string AppFolder = "KTM3u8DL";
        private const string PortableFlag = "portable.flag";

        private static bool? _portable;

        /// <summary>是否处于便携模式（程序目录内带 portable.flag 且可写）。</summary>
        public static bool IsPortable => _portable ??= ComputePortable();

        /// <summary>数据根目录：便携模式为程序目录，否则为 %LOCALAPPDATA%\KTM3u8DL。</summary>
        public static string RootDir
        {
            get
            {
                if (IsPortable) return AppContext.BaseDirectory;

                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(local))
                    local = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(local, AppFolder);
            }
        }

        /// <summary>数据根目录（旧名，保留兼容）。</summary>
        public static string DataDir => RootDir;

        /// <summary>配置目录：&lt;Root&gt;\config</summary>
        public static string ConfigDir => EnsureDir(Path.Combine(RootDir, "config"));

        /// <summary>日志目录：&lt;Root&gt;\logs</summary>
        public static string LogsDir => EnsureDir(Path.Combine(RootDir, "logs"));

        /// <summary>配置文件：&lt;Root&gt;\config\settings.json</summary>
        public static string SettingsFile => Path.Combine(ConfigDir, "settings.json");

        /// <summary>异常记录：&lt;Root&gt;\logs\error.log</summary>
        public static string ErrorLogFile => Path.Combine(LogsDir, "error.log");

        /// <summary>
        /// 默认下载目录：便携模式为 &lt;Root&gt;\download（随程序目录一起删），
        /// 常规模式为 我的视频\KTM3u8DL。用户可在界面里改成任意目录。
        /// </summary>
        public static string DefaultDownloadsDir
        {
            get
            {
                if (IsPortable) return EnsureDir(Path.Combine(RootDir, "download"));

                string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                if (string.IsNullOrWhiteSpace(videos))
                    videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return EnsureDir(Path.Combine(videos, AppFolder));
            }
        }

        /// <summary>
        /// 把绝对路径转成 ffmpeg FFREPORT 需要的转义形式：
        /// C:\Users\x\Logs → C\:/Users/x/Logs
        /// </summary>
        public static string ToFfReportPath(string absolutePath)
        {
            if (string.IsNullOrEmpty(absolutePath)) return "";
            string p = absolutePath.Replace("\\", "/");
            int colon = p.IndexOf(':');
            if (colon < 0) return p;
            return p.Substring(0, colon) + "\\:" + p.Substring(colon + 1);
        }

        /// <summary>便携模式需要同时满足：有标记文件 + 程序目录真的能写。</summary>
        private static bool ComputePortable()
        {
            try
            {
                string dir = AppContext.BaseDirectory;
                if (!File.Exists(Path.Combine(dir, PortableFlag))) return false;

                // 只读位置（Program Files / 光盘 / 只读盘）不能便携，否则日志写不进去
                string probe = Path.Combine(dir, ".write_probe_" + Guid.NewGuid().ToString("N"));
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string EnsureDir(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch
            {
                // 创建失败时交给写入方处理
            }
            return dir;
        }
    }
}
