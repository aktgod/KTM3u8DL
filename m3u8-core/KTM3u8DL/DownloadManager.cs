using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Net.Http;
using KTM3u8Downloader.Engines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KTM3u8Downloader
{
    class DownloadManager
    {


        private string jsonFile = string.Empty;
        private int total = 0;
        public static string partsPadZero { get => DownloadContext.Current.PartsPadZero; set => DownloadContext.Current.PartsPadZero = value; }
        string segsPadZero = string.Empty;
        private bool isVTT = false;
        bool externalAudio = false;  //额外的音轨
        string externalAudioUrl = "";
        bool externalSub = false;  //额外的字幕
        string externalSubUrl = "";
        string fflogName = "_ffreport.log";
        public static bool BinaryMerge { get => DownloadContext.Current.BinaryMerge; set => DownloadContext.Current.BinaryMerge = value; }

        public int Threads { get; set; } = 1;
        public int RetryCount { get; set; } = 5;
        public string Headers { get; set; } = string.Empty;
        public string DownDir { get; set; } = string.Empty;
        public string DownName { get; set; } = string.Empty;
        public bool DelAfterDone { get; set; } = false;
        public string MuxFormat { get; set; } = "mp4";
        public bool MuxFastStart { get; set; } = true;
        public string MuxSetJson { get; set; } = string.Empty;
        public int TimeOut { get; set; } = 10000;         //超时设置
        public static double DownloadedSize { get => DownloadContext.Current.DownloadedSize; set => DownloadContext.Current.DownloadedSize = value; }   //已下载大小
        public static double ToDoSize { get => DownloadContext.Current.ToDoSize; set => DownloadContext.Current.ToDoSize = value; }   //待下载大小
        public static bool HasSetDir { get => DownloadContext.Current.HasSetDir; set => DownloadContext.Current.HasSetDir = value; }
        public bool NoMerge { get; set; } = false;
        public static int CalcTime { get => DownloadContext.Current.CalcTime; set => DownloadContext.Current.CalcTime = value; }            //计算速度的间隔
        public static int Count { get => DownloadContext.Current.Count; set => DownloadContext.Current.Count = value; }
        public static int PartsCount { get => DownloadContext.Current.PartsCount; set => DownloadContext.Current.PartsCount = value; }
        public static bool DisableIntegrityCheck { get => DownloadContext.Current.DisableIntegrityCheck; set => DownloadContext.Current.DisableIntegrityCheck = value; } //关闭完整性检查
        public static bool HasExtMap { get => DownloadContext.Current.HasExtMap; set => DownloadContext.Current.HasExtMap = value; } //是否有MAP

        public void DoDownload()
        {
            jsonFile = Path.Combine(DownDir, "meta.json");
            if (!File.Exists(jsonFile))
                return;

            string jsonContent = File.ReadAllText(jsonFile);
            JObject initJson = JObject.Parse(jsonContent);
            JArray parts = JArray.Parse(initJson["m3u8Info"]["segments"].ToString()); //大分组
            string segCount = initJson["m3u8Info"]["count"].ToString();
            string oriCount = initJson["m3u8Info"]["originalCount"].ToString(); //原始分片数量
            string isVOD = initJson["m3u8Info"]["vod"].ToString();
            try
            {
                if (initJson["m3u8Info"]["audio"].ToString() != "")
                    externalAudio = true;
                externalAudioUrl = initJson["m3u8Info"]["audio"].ToString();
                LOGGER.WriteLine(strings.hasExternalAudioTrack);
                LOGGER.PrintLine(strings.hasExternalAudioTrack, LOGGER.Warning);
            }
            catch (Exception) {}
            try
            {
                if (initJson["m3u8Info"]["sub"].ToString() != "")
                    externalSub = true;
                externalSubUrl = initJson["m3u8Info"]["sub"].ToString();
                LOGGER.WriteLine(strings.hasExternalSubtitleTrack);
                LOGGER.PrintLine(strings.hasExternalSubtitleTrack, LOGGER.Warning);
            }
            catch (Exception) { }
            total = Convert.ToInt32(segCount);
            PartsCount = parts.Count;
            segsPadZero = string.Empty.PadRight(oriCount.Length, '0');
            partsPadZero = string.Empty.PadRight(Convert.ToString(parts.Count).Length, '0');

            //是直播视频
            if (isVOD == "False")
            {
                return;
            }

            var context = DownloadContext.Current;

            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, context.Cts.Token);
            var ct = cancellation.Token;
            using var client = DirectHttpEngine.CreateClient(new CoreSettings
            {
                Proxy = Global.UseProxyAddress,
                NoProxy = Global.NoProxy
            }, Math.Max(1, TimeOut / 1000), managedTransfer: true);

            var pieces = new List<Downloader>(total);
            for (int part = 0; part < parts.Count; part++)
            {
                foreach (var info in (JArray)parts[part])
                {
                    string fileUrl = info["segUri"].Value<string>();
                    if (fileUrl.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase) ||
                        fileUrl.EndsWith(".webvtt", StringComparison.OrdinalIgnoreCase))
                        isVTT = true;
                    string path = Path.Combine(DownDir, "Part_" + part.ToString(partsPadZero),
                        info["index"].Value<int>().ToString(segsPadZero) + ".tsdownloading");
                    pieces.Add(new Downloader
                    {
                        FileUrl = fileUrl,
                        SavePath = path,
                        Headers = Headers,
                        Method = info["method"].Value<string>(),
                        Key = info["key"]?.Value<string>(),
                        Iv = info["iv"]?.Value<string>(),
                        StartByte = info["startByte"]?.Value<long>() ?? 0,
                        ExpectByte = info["expectByte"]?.Value<long>() ?? -1,
                        TimeOut = TimeOut
                    });
                }
            }

            Downloader map = null;
            string mapValue = initJson["m3u8Info"]["extMAP"]?.Value<string>();
            HasExtMap = !string.IsNullOrEmpty(mapValue);
            if (HasExtMap)
            {
                var location = HlsMapLocation.Parse(mapValue);
                map = new Downloader
                {
                    FileUrl = location.Url,
                    SavePath = Path.Combine(DownDir, "!MAP.tsdownloading"),
                    Headers = Headers,
                    Method = "NONE",
                    StartByte = location.Offset,
                    ExpectByte = location.Length ?? -1,
                    TimeOut = TimeOut
                };
            }

            int originCount = pieces.Select(piece => piece.FileUrl).Append(map?.FileUrl)
                .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && !uri.IsFile ? uri.IdnHost : null)
                .Where(host => host != null).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var metrics = context.VodMetrics ??= new DownloadMetrics("HlsVod", Threads, originCount);
            var pending = pieces.Where(piece => !File.Exists(Path.ChangeExtension(piece.SavePath, ".ts"))).ToList();
            int completed = pieces.Count - pending.Count;
            int lowSpeedTicks = 0;
            metrics.SetPending(pending.Count + (map == null ? 0 : 1));
            context.VodStage = "Downloading";

            void Report(long speed)
            {
                int done = Volatile.Read(ref completed);
                double percent = total > 0 ? done * 100.0 / total : 0;
                ProgressReporter.Report($"Progress: {done}/{total} ({percent:0.00}%)",
                    $"({Global.FormatFileSize(speed)}/s)");
            }

            bool DownloadPiece(Downloader piece, bool isMedia)
            {
                bool started = false;
                void MarkStarted()
                {
                    if (!started)
                    {
                        started = true;
                        metrics.StartedChunk();
                    }
                }
                int retries = Math.Max(0, RetryCount);
                for (int attempt = 0; ; attempt++)
                {
                    if (attempt > 0)
                        metrics.BeginRetry();
                    try
                    {
                        if (attempt > 0 && ct.WaitHandle.WaitOne(Math.Min(4000, 250 << Math.Min(attempt - 1, 4))))
                            ct.ThrowIfCancellationRequested();
                        ct.ThrowIfCancellationRequested();
                        if (File.Exists(piece.SavePath))
                            File.Delete(piece.SavePath);
                        long bytes = piece.DownloadVod(client, metrics, ct, MarkStarted);
                        metrics.Confirm(bytes);
                        if (isMedia)
                        {
                            lock (pieces)
                                DownloadedSize += bytes;
                            Interlocked.Increment(ref completed);
                        }
                        return true;
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException or
                        InvalidDataException or FormatException or System.Security.Cryptography.CryptographicException)
                    {
                        MarkStarted();
                        metrics.Error(ex);
                        bool permanentHttpFailure = ex is HttpRequestException { StatusCode: { } status } &&
                            (int)status < 500 && (int)status is not (408 or 429);
                        if (permanentHttpFailure || attempt >= retries)
                        {
                            metrics.Failed();
                            LOGGER.WriteLineError("分片下载失败: " + DownloadMetrics.Summarize(ex));
                            return false;
                        }
                    }
                    finally
                    {
                        if (attempt > 0)
                            metrics.EndRetry();
                    }
                }
            }

            LOGGER.WriteLine(strings.startDownloading);
            LOGGER.PrintLine(strings.startDownloading, LOGGER.Warning);
            Report(0);
            var speedTimer = new System.Threading.Timer(_ =>
            {
                using var scope = new DownloadContextScope(context);
                long speed = Interlocked.Exchange(ref context.BYTEDOWN, 0);
                Report(speed);
                if (Global.STOP_SPEED > 0 && Global.MAX_SPEED == 0 &&
                    DownloadSession.Shared.Snapshot().GlobalSpeedLimitBytesPerSecond == 0 && Global.HadReadInfo)
                {
                    lowSpeedTicks = speed < Global.STOP_SPEED * 1024 ? lowSpeedTicks + 1 : 0;
                    if (lowSpeedTicks >= 12)
                        cancellation.Cancel();
                }
            }, null, 1000, 1000);
            try
            {
                if (map != null)
                {
                    LOGGER.PrintLine(strings.downloadingMapFile);
                    File.Delete(Path.ChangeExtension(map.SavePath, ".ts"));
                    string previousMap = Path.Combine(DownDir, "Part_0", "!MAP.ts");
                    if (File.Exists(previousMap))
                        File.Delete(previousMap);
                    if (!DownloadPiece(map, false))
                    {
                        context.VodStage = "Failed";
                        return;
                    }
                }

                var first = pieces.FirstOrDefault();
                if (first != null && pending.Count > 0 && ReferenceEquals(first, pending[0]))
                {
                    LOGGER.PrintLine(strings.downloadingFirstSegement);
                    DownloadPiece(first, true);
                    pending.RemoveAt(0);
                }

                if (!Global.HadReadInfo)
                {
                    string infoPath = Path.ChangeExtension((map ?? first)?.SavePath ?? "", ".ts");
                    if (File.Exists(infoPath))
                    {
                        Global.GzipHandler(infoPath);
                        Global.HadReadInfo = true;
                        foreach (string line in Global.GetVideoInfo(infoPath))
                        {
                            LOGGER.WriteLine(line.Trim());
                            LOGGER.PrintLine(line.Trim(), 0);
                            if (line.Contains("Error in reading file"))
                                Global.HadReadInfo = false;
                        }
                    }
                    LOGGER.PrintLine(strings.waitForCompletion, LOGGER.Warning);
                }

                Parallel.ForEach(pending, new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = ct },
                    piece => DownloadPiece(piece, true));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                context.VodStage = context.CancellationToken.IsCancellationRequested ? "Canceled" : "Failed";
                return;
            }
            finally
            {
                speedTimer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Report(0);
            }

            if (ct.IsCancellationRequested)
                return;
            context.VodStage = completed == total || DisableIntegrityCheck ? (NoMerge ? "Completed" : "Merging") : "Failed";
            Report(0);
            IsComplete(total);
        }

        public void IsComplete(int segCount)
        {
            int tsCount = 0;

            if (DisableIntegrityCheck)
            {
                tsCount = segCount;
                goto ll;
            }

            for (int i = 0; i < PartsCount; i++) 
            {
                tsCount += Global.GetFileCount(DownDir + "\\Part_" + i.ToString(partsPadZero), ".ts");
            }

        ll:
            if (tsCount != segCount)
            {
                LOGGER.PrintLine(strings.downloadedCount + tsCount + " / " + segCount);
                LOGGER.WriteLine(strings.downloadedCount + tsCount + " of " + segCount);
            }
            else  //开始合并
            {
                LOGGER.PrintLine(strings.downloadComplete + (DisableIntegrityCheck ? "(" + strings.disableIntegrityCheck + ")" : ""));
                if (NoMerge == false)
                {
                    // FFREPORT 写到与日志同目录（%LOCALAPPDATA%\KTM3u8DL\Logs）
                    string reportDir = AppPaths.ToFfReportPath(AppPaths.LogsDir);
                    CoreHost.SetTitle("Done.");
                    LOGGER.WriteLine(strings.startMerging);
                    LOGGER.PrintLine(strings.startMerging, LOGGER.Warning);
                    //VTT字幕
                    if (isVTT == true)
                    {
                        MuxFormat = "vtt";
                        Global.ReAdjustVtt(Global.GetFiles(DownDir + "\\Part_0", ".ts"));
                    }
                    //只有一个Part直接用ffmpeg合并
                    if (PartsCount == 1)
                    {
                        /*
                         * FFREPORT=file=C\:/Users/nilao/Desktop/新建文件夹/3.log:level=32
                         * Test with Powershell, its C:/Users/nilao/Desktop/新建文件夹/3.log
                         */
                        FFmpeg.OutPutPath = Path.Combine(Directory.GetParent(DownDir).FullName, DownName);
                        FFmpeg.ReportFile = reportDir + "/" + Path.GetFileNameWithoutExtension(LOGGER.LOGFILE) + fflogName;
                        if (File.Exists(DownDir + "\\!MAP.ts"))
                            File.Move(DownDir + "\\!MAP.ts", DownDir + "\\Part_0\\!MAP.ts");

                        if (BinaryMerge)
                        {
                            LOGGER.PrintLine(strings.binaryMergingPleaseWait);
                            MuxFormat = "ts";
                            //有MAP文件，一般为mp4，采取默认动作
                            if(File.Exists(DownDir + "\\Part_0\\!MAP.ts"))
                                MuxFormat = "mp4";
                            if (isVTT)
                                MuxFormat = "vtt";

                            if (Global.AUDIO_TYPE != "")
                                MuxFormat = Global.AUDIO_TYPE;
                            Global.CombineMultipleFilesIntoSingleFile(Global.GetFiles(DownDir + "\\Part_0", ".ts"), FFmpeg.OutPutPath + $".{MuxFormat}");
                        }
                        else
                        {
                            if (Global.VIDEO_TYPE != "DV") //不是杜比视界
                            {
                                //检测是否为MPEG-TS封装，不是的话就转换为TS封装
                                foreach (string s in Global.GetFiles(DownDir + "\\Part_0", ".ts"))
                                {
                                    //跳过有MAP的情况
                                    if (!isVTT && !File.Exists(DownDir + "\\Part_0\\!MAP.ts") && !FFmpeg.CheckMPEGTS(s))
                                    {
                                        //转换
                                        LOGGER.PrintLine(strings.remuxToMPEGTS + Path.GetFileName(s));
                                        LOGGER.WriteLine(strings.remuxToMPEGTS + Path.GetFileName(s));
                                        FFmpeg.ConvertToMPEGTS(s);
                                    }
                                }

                                //分片过多的情况
                                if (tsCount >= 1800)
                                {
                                    LOGGER.WriteLine(strings.partialMergingPleaseWait);
                                    LOGGER.PrintLine(strings.partialMergingPleaseWait, LOGGER.Warning);
                                    Global.PartialCombineMultipleFiles(Global.GetFiles(DownDir + "\\Part_0", ".ts"));
                                }

                                if (Global.AUDIO_TYPE != "")
                                    MuxFormat = Global.AUDIO_TYPE;

                                LOGGER.PrintLine(strings.ffmpegMergingPleaseWait);
                                if (!File.Exists(MuxSetJson))
                                    FFmpeg.Merge(Global.GetFiles(DownDir + "\\Part_0", ".ts"), MuxFormat, MuxFastStart);
                                else
                                {
                                    JObject json = JObject.Parse(File.ReadAllText(MuxSetJson, Encoding.UTF8));
                                    string muxFormat = json["muxFormat"].Value<string>();
                                    bool fastStart = Convert.ToBoolean(json["fastStart"].Value<string>());
                                    string poster = json["poster"].Value<string>();
                                    string audioName = json["audioName"].Value<string>();
                                    string title = json["title"].Value<string>();
                                    string copyright = json["copyright"].Value<string>();
                                    string comment = json["comment"].Value<string>();
                                    string encodingTool = "";
                                    try { encodingTool = json["encodingTool"].Value<string>(); } catch (Exception) {; }
                                    FFmpeg.Merge(Global.GetFiles(DownDir + "\\Part_0", ".ts"), muxFormat, fastStart, poster, audioName, title, copyright, comment, encodingTool);
                                }
                                //Global.CombineMultipleFilesIntoSingleFile(Global.GetFiles(DownDir + "\\Part_0", ".ts"), FFmpeg.OutPutPath + ".ts");

                                //Global.ExplorerFile(FFmpeg.OutPutPath + ".mp4");
                            }
                            else
                            {
                                LOGGER.PrintLine(strings.dolbyVisionContentMerging);
                                Global.CombineMultipleFilesIntoSingleFile(Global.GetFiles(DownDir + "\\Part_0", ".ts"), FFmpeg.OutPutPath + ".mp4");
                            }
                        }

                        LOGGER.WriteLine(strings.taskDone
                                + "\r\n\r\nTask End: " + DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")
                                + "\r\nFile: " + FFmpeg.OutPutPath + "." + (MuxFormat == "aac" ? "m4a" : MuxFormat) + "\r\n\r\n");

                        //删除文件夹
                        if (DelAfterDone)
                        {
                            try
                            {
                                DirectoryInfo directoryInfo = new DirectoryInfo(DownDir);
                                directoryInfo.Delete(true);
                            }
                            catch (Exception) { }
                        }
                        if (externalAudio)  //下载独立音轨
                        {
                            externalAudio = false;
                            DownloadedSize = 0;
                            Global.WriteInit();
                            LOGGER.PrintLine(strings.downloadingExternalAudioTrack, LOGGER.Warning);
                            Parser parser = new Parser();
                            parser.Headers = Headers; //继承Header
                            parser.BaseUrl = "";
                            parser.M3u8Url = externalAudioUrl;
                            parser.DownName = DownName + "(Audio)";
                            parser.DownDir = Path.Combine(Path.GetDirectoryName(DownDir), parser.DownName);
                            LOGGER.WriteLine(strings.startParsing + externalAudioUrl);
                            LOGGER.WriteLine(strings.downloadingExternalAudioTrack);
                            DownName = DownName + "(Audio)";
                            fflogName = "_ffreport(Audio).log";
                            DownDir = parser.DownDir;
                            parser.Parse();  //开始解析
                            Thread.Sleep(1000);
                            Global.HadReadInfo = false;
                            Global.VIDEO_TYPE = "";
                            Global.AUDIO_TYPE = "";
                            DoDownload();
                        }
                        if (externalSub)  //下载独立字幕
                        {
                            externalSub = false;
                            DownloadedSize = 0;
                            Global.WriteInit();
                            LOGGER.PrintLine(strings.downloadingExternalSubtitleTrack, LOGGER.Warning);
                            Parser parser = new Parser();
                            parser.Headers = Headers; //继承Header
                            parser.BaseUrl = "";
                            parser.M3u8Url = externalSubUrl;
                            parser.DownName = DownName.Replace("(Audio)", "") + "(Subtitle)";
                            parser.DownDir = Path.Combine(Path.GetDirectoryName(DownDir), parser.DownName);
                            LOGGER.WriteLine(strings.startParsing + externalSubUrl);
                            LOGGER.WriteLine(strings.downloadingExternalSubtitleTrack);
                            DownName = parser.DownName;
                            fflogName = "_ffreport(Subtitle).log";
                            DownDir = parser.DownDir;
                            parser.Parse();  //开始解析
                            Thread.Sleep(1000);
                            Global.HadReadInfo = false;
                            Global.VIDEO_TYPE = "";
                            Global.AUDIO_TYPE = "";
                            DoDownload();
                        }
                        LOGGER.PrintLine(strings.taskDone, LOGGER.Warning);
                        CoreHost.Exit(0);  //正常退出程序
                        return;
                    }

                    FFmpeg.OutPutPath = Path.Combine(Directory.GetParent(DownDir).FullName, DownName);
                    FFmpeg.ReportFile = reportDir + "/" + Path.GetFileNameWithoutExtension(LOGGER.LOGFILE) + fflogName;

                    //合并分段
                    LOGGER.PrintLine(strings.startMerging);
                    for (int i = 0; i < PartsCount; i++)
                    {
                        string outputFilePath = DownDir + "\\Part_" + i.ToString(partsPadZero) + ".ts";
                        Global.CombineMultipleFilesIntoSingleFile(
                           Global.GetFiles(DownDir + "\\Part_" + i.ToString(partsPadZero), ".ts"),
                           outputFilePath);
                        try
                        {
                            DirectoryInfo directoryInfo = new DirectoryInfo(DownDir + "\\Part_" + i.ToString(partsPadZero));
                            directoryInfo.Delete(true);
                        }
                        catch (Exception) { }
                    }
                    

                    if (BinaryMerge)
                    {
                        LOGGER.PrintLine(strings.binaryMergingPleaseWait);
                        MuxFormat = "ts";
                        //有MAP文件，一般为mp4，采取默认动作
                        if (File.Exists(DownDir + "\\!MAP.ts")) 
                            MuxFormat = "mp4";
                        if (isVTT)
                            MuxFormat = "vtt";
                        Global.CombineMultipleFilesIntoSingleFile(Global.GetFiles(DownDir, ".ts"), FFmpeg.OutPutPath + $".{MuxFormat}");
                    }
                    else
                    {
                        if (Global.VIDEO_TYPE != "DV")  //不是爱奇艺杜比视界
                        {
                            //检测是否为MPEG-TS封装，不是的话就转换为TS封装
                            foreach (string s in Global.GetFiles(DownDir, ".ts"))
                            {
                                //跳过有MAP的情况
                                if (!isVTT && !File.Exists(DownDir + "\\!MAP.ts") && !FFmpeg.CheckMPEGTS(s))
                                {
                                    //转换
                                    LOGGER.PrintLine(strings.remuxToMPEGTS + Path.GetFileName(s));
                                    LOGGER.WriteLine(strings.remuxToMPEGTS + Path.GetFileName(s));
                                    FFmpeg.ConvertToMPEGTS(s);
                                }
                            }

                            if (Global.AUDIO_TYPE != "")
                                MuxFormat = Global.AUDIO_TYPE;

                            LOGGER.PrintLine(strings.ffmpegMergingPleaseWait);
                            if (!File.Exists(MuxSetJson))
                                FFmpeg.Merge(Global.GetFiles(DownDir, ".ts"), MuxFormat, MuxFastStart);
                            else
                            {
                                JObject json = JObject.Parse(File.ReadAllText(MuxSetJson, Encoding.UTF8));
                                string muxFormat = json["muxFormat"].Value<string>();
                                bool fastStart = Convert.ToBoolean(json["fastStart"].Value<string>());
                                string poster = json["poster"].Value<string>();
                                string audioName = json["audioName"].Value<string>();
                                string title = json["title"].Value<string>();
                                string copyright = json["copyright"].Value<string>();
                                string comment = json["comment"].Value<string>();
                                string encodingTool = "";
                                try { encodingTool = json["encodingTool"].Value<string>(); } catch (Exception) {; }
                                FFmpeg.Merge(Global.GetFiles(DownDir, ".ts"), muxFormat, fastStart, poster, audioName, title, copyright, comment, encodingTool);
                            }
                        }
                        else
                        {
                            LOGGER.PrintLine(strings.dolbyVisionContentMerging);
                            Global.CombineMultipleFilesIntoSingleFile(Global.GetFiles(DownDir, ".ts"), FFmpeg.OutPutPath + ".mp4");
                        }
                    }

                    LOGGER.WriteLine(strings.taskDone
                        + "\r\n\r\nTask End: " + DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")
                        + "\r\nFile: " + FFmpeg.OutPutPath + "." + (MuxFormat == "aac" ? "m4a" : MuxFormat) + "\r\n\r\n");
                    //Global.ExplorerFile(FFmpeg.OutPutPath + ".mp4");
                    //删除文件夹
                    if (DelAfterDone)
                    {
                        try
                        {
                            DirectoryInfo directoryInfo = new DirectoryInfo(DownDir);
                            directoryInfo.Delete(true);
                        }
                        catch (Exception) { }
                    }
                    if (externalAudio)  //下载独立音轨
                    {
                        externalAudio = false;
                        DownloadedSize = 0;
                        Global.WriteInit();
                        LOGGER.PrintLine(strings.downloadingExternalAudioTrack, LOGGER.Warning);
                        Parser parser = new Parser();
                        parser.Headers = Headers; //继承Header
                        parser.BaseUrl = "";
                        parser.M3u8Url = externalAudioUrl;
                        parser.DownName = DownName + "(Audio)";
                        parser.DownDir = Path.Combine(Path.GetDirectoryName(DownDir), parser.DownName);
                        LOGGER.WriteLine(strings.startParsing + externalAudioUrl);
                        LOGGER.WriteLine(strings.downloadingExternalAudioTrack);
                        DownName = parser.DownName;
                        fflogName = "_ffreport(Audio).log";
                        DownDir = parser.DownDir;
                        parser.Parse();  //开始解析
                        Thread.Sleep(1000);
                        Global.HadReadInfo = false;
                        Global.VIDEO_TYPE = "";
                        Global.AUDIO_TYPE = "";
                        DoDownload();
                    }
                    if (externalSub)  //下载独立字幕
                    {
                        externalSub = false;
                        DownloadedSize = 0;
                        Global.WriteInit();
                        LOGGER.PrintLine(strings.downloadingExternalSubtitleTrack, LOGGER.Warning);
                        Parser parser = new Parser();
                        parser.Headers = Headers; //继承Header
                        parser.BaseUrl = "";
                        parser.M3u8Url = externalSubUrl;
                        parser.DownName = DownName.Replace("(Audio)", "") + "(Subtitle)";
                        parser.DownDir = Path.Combine(Path.GetDirectoryName(DownDir), parser.DownName);
                        LOGGER.WriteLine(strings.startParsing + externalSubUrl);
                        LOGGER.WriteLine(strings.downloadingExternalSubtitleTrack);
                        DownName = parser.DownName;
                        fflogName = "_ffreport(Subtitle).log";
                        DownDir = parser.DownDir;
                        parser.Parse();  //开始解析
                        Thread.Sleep(1000);
                        Global.HadReadInfo = false;
                        Global.VIDEO_TYPE = "";
                        Global.AUDIO_TYPE = "";
                        DoDownload();
                    }
                    LOGGER.PrintLine(strings.taskDone, LOGGER.Warning);
                    CoreHost.Exit(0);  //正常退出程序
                }
                else
                {
                    CoreHost.SetTitle("Done.");
                    LOGGER.PrintLine(strings.taskDone, LOGGER.Warning);
                    LOGGER.WriteLine(strings.taskDone
                        + "\r\n\r\nTask End: " + DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss"));
                    CoreHost.Exit(0);  //正常退出程序
                }
            }
        }
    }
}
