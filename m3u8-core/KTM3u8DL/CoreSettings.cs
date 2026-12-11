using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KTM3u8Downloader
{
    public enum NetworkProxyMode
    {
        Inherit = 0,
        SystemProxy = 1,
        Direct = 2,
        Custom = 3
    }

    /// <summary>
    /// 核心运行配置。字段与 GUI 的 AppSettings 对齐，CLI 与库模式共用同一套配置来源。
    /// 不再读取 config.txt / KT的自用m3u8下载器.args.txt / headers.txt，统一走 settings.json。
    /// </summary>
    public class CoreSettings
    {
        public string ExePath { get; set; } = "";
        /// <summary>ffmpeg.exe 路径。库模式绕过 CLI 入口的 ffmpeg 探测，可用此字段显式指定。</summary>
        public string FfmpegPath { get; set; } = "";
        public string WorkDir { get; set; } = "";
        public string Headers { get; set; } = "";
        public string Proxy { get; set; } = "";
        public NetworkProxyMode ProxyMode { get; set; } = NetworkProxyMode.Inherit;
        public string MaxThreads { get; set; } = "32";
        public string MinThreads { get; set; } = "16";
        public string RetryCount { get; set; } = "15";
        public string TimeOut { get; set; } = "10";
        public string Concurrency { get; set; } = "2";
        public bool BinaryMerge { get; set; }
        public bool NoMerge { get; set; }
        public bool DeleteTemp { get; set; }
        public bool NoProxy { get; set; }
        public bool AudioOnly { get; set; }
        public bool ParseOnly { get; set; }
        public bool FastStart { get; set; }
        public bool DisableDate { get; set; }
        public bool DisableCheck { get; set; }
        /// <summary>仅下载指定范围片段，如 "0-14"。对应 CLI 的 --downloadRange。</summary>
        public string DownloadRange { get; set; } = "";
        public bool AutoSalvage { get; set; } = true;
        public string GapPolicy { get; set; } = "SkipGaps";
        /// <summary>引擎模式：Auto / HlsDash / DirectHttp / Ytdlp</summary>
        public string EngineMode { get; set; } = "Auto";
        /// <summary>yt-dlp 指定格式 ID（可选）</summary>
        public string FormatId { get; set; } = "";
        /// <summary>直链和 yt-dlp 使用的 Netscape Cookies 文件路径（可选）。</summary>
        public string CookieFile { get; set; } = "";
        /// <summary>显式指定 yt-dlp.exe 路径（可选）</summary>
        public string YtdlpPath { get; set; } = "";

        /// <summary>直链续传的稳定任务标识。为空时使用单次有效的随机标识。</summary>
        public string TaskId { get; set; } = "";
        /// <summary>未显式指定文件名时，保留远端原名及完整后缀。</summary>
        public bool PreserveOriginalFileName { get; set; } = true;
        /// <summary>取消或可恢复失败后保留直链临时文件和检查点。</summary>
        public bool KeepPartialOnCancelOrFailure { get; set; } = true;
        /// <summary>存在有效直链检查点时，要求链接通过原资源校验才能续传。</summary>
        public bool RequireExistingCheckpointMatch { get; set; }

        public int? DirectHttpMaxConcurrency { get; set; }
        public int? HlsVodMaxConcurrency { get; set; }
        public int? YtdlpConcurrentFragments { get; set; }
        public long? YtdlpSpeedLimitBytesPerSecond { get; set; }

        internal string ProxyConfigurationError =>
            ProxyMode == NetworkProxyMode.Custom && string.IsNullOrWhiteSpace(Proxy)
                ? "已选择自定义代理但未填写代理地址" : null;

        internal (NetworkProxyMode Mode, string Address) ResolveProxy()
        {
            if (ProxyConfigurationError is { } error)
                throw new InvalidOperationException(error);

            var mode = ProxyMode;
            if (mode == NetworkProxyMode.Inherit)
                mode = NoProxy ? NetworkProxyMode.Direct : string.IsNullOrWhiteSpace(Proxy)
                    ? NetworkProxyMode.SystemProxy : NetworkProxyMode.Custom;
            return (mode, mode == NetworkProxyMode.Custom ? Proxy.Trim() : "");
        }

        [JsonIgnore]
        public string SourcePath { get; private set; } = "";

        /// <summary>
        /// 从指定 settings.json 加载；文件不存在或字段缺失时使用默认值。
        /// </summary>
        public static CoreSettings Load(string path)
        {
            CoreSettings s = new CoreSettings();
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    var opts = new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true,
                        ReadCommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true
                    };
                    s = JsonSerializer.Deserialize<CoreSettings>(File.ReadAllText(path), opts) ?? s;
                }
            }
            catch
            {
                // 配置损坏时回退默认值，不阻断下载
                s = new CoreSettings();
            }
            s.SourcePath = path ?? "";
            return s;
        }

        /// <summary>默认从核心程序集所在目录读取 settings.json。</summary>
        public static CoreSettings LoadDefault()
        {
            return Load(AppPaths.SettingsFile);
        }
    }
}
