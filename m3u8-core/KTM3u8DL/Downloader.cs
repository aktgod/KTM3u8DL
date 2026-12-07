using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace KTM3u8Downloader
{
    class Downloader
    {
        private int timeOut = 0;
        private int retry = 5;
        private int count = 0;
        private int segIndex = 0;
        private double segDur = 0;
        private string fileUrl = string.Empty;
        private string savePath = string.Empty;
        private string headers = string.Empty;
        private string method = string.Empty;
        private string key = string.Empty;
        private string iv = string.Empty;
        private string liveFile = string.Empty;
        private long expectByte = -1;
        private long startByte = 0;
        private bool isLive = false;
        private bool isDone = false;
        private bool firstSeg = true;
        private FileStream liveStream = null;

        public string FileUrl { get => fileUrl; set => fileUrl = value; }
        public string SavePath { get => savePath; set => savePath = value; }
        public string Headers { get => headers; set => headers = value; }
        public string Method { get => method; set => method = value; }
        public string Key { get => key; set => key = value; }
        public string Iv { get => iv; set => iv = value; }
        public bool IsLive { get => isLive; set => isLive = value; }
        public int Retry { get => retry; set => retry = value; }
        public bool IsDone { get => isDone; set => isDone = value; }
        public int SegIndex { get => segIndex; set => segIndex = value; }
        public int TimeOut { get => timeOut; set => timeOut = value; }
        public FileStream LiveStream { get => liveStream; set => liveStream = value; }
        public string LiveFile { get => liveFile; set => liveFile = value; }
        public long ExpectByte { get => expectByte; set => expectByte = value; }
        public long StartByte { get => startByte; set => startByte = value; }
        public double SegDur { get => segDur; set => segDur = value; }
        
        public static bool EnableChaCha20 { get => DownloadContext.Current.EnableChaCha20; set => DownloadContext.Current.EnableChaCha20 = value; }
        public static string ChaCha20KeyBase64 { get => DownloadContext.Current.ChaCha20KeyBase64; set => DownloadContext.Current.ChaCha20KeyBase64 = value; }
        public static string ChaCha20NonceBase64 { get => DownloadContext.Current.ChaCha20NonceBase64; set => DownloadContext.Current.ChaCha20NonceBase64 = value; }

        //重写WebClinet
        //private class WebClient : System.Net.WebClient
        //{
        //    protected override WebRequest GetWebRequest(Uri uri)
        //    {
        //        WebRequest lWebRequest = base.GetWebRequest(uri);
        //        lWebRequest.Timeout = TimeOut;
        //        ((HttpWebRequest)lWebRequest).ReadWriteTimeout = TimeOut;
        //        return lWebRequest;
        //    }
        //}

        //WebClient client = new WebClient();


        internal long DownloadVod(HttpClient client, DownloadMetrics metrics, CancellationToken ct, Action started)
        {
            string finalPath = Path.ChangeExtension(SavePath, ".ts");
            if (File.Exists(finalPath))
            {
                started();
                return 0;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(SavePath));
            ct.ThrowIfCancellationRequested();
            try
            {
                if (Uri.TryCreate(FileUrl, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    started();
                    using var input = File.OpenRead(uri.LocalPath);
                    using var output = new FileStream(SavePath, FileMode.CreateNew, FileAccess.Write);
                    if (ExpectByte == -1)
                        input.CopyToAsync(output, ct).GetAwaiter().GetResult();
                    else
                    {
                        if (StartByte < 0 || ExpectByte <= 0 || StartByte > input.Length - ExpectByte)
                            throw new InvalidDataException("本地媒体片段的字节范围无效。");
                        input.Position = StartByte;
                        var buffer = new byte[64 * 1024];
                        for (long remaining = ExpectByte; remaining > 0;)
                        {
                            int count = (int)Math.Min(buffer.Length, remaining);
                            input.ReadExactlyAsync(buffer.AsMemory(0, count), ct).AsTask().GetAwaiter().GetResult();
                            output.Write(buffer, 0, count);
                            remaining -= count;
                        }
                    }
                }
                else
                    Global.HttpDownloadFile(client, FileUrl, SavePath, TimeOut, Headers, StartByte, ExpectByte, metrics, ct, started);

                if (EnableChaCha20)
                {
                    byte[] clear = Decrypter.CHACHA20Decrypt(File.ReadAllBytes(SavePath),
                        Convert.FromBase64String(ChaCha20KeyBase64), Convert.FromBase64String(ChaCha20NonceBase64));
                    File.WriteAllBytes(SavePath, clear);
                }
                else if (Method == "AES-128")
                {
                    var keyBytes = Convert.FromBase64String(Key);
                    var ivBytes = Decrypter.HexStringToBytes(Iv);
                    byte[] clear = FileUrl.Contains(".51cto.com/")
                        ? Decrypter.AES128Decrypt(SavePath, keyBytes, ivBytes, System.Security.Cryptography.CipherMode.ECB)
                        : Decrypter.AES128Decrypt(SavePath, keyBytes, ivBytes);
                    File.WriteAllBytes(SavePath, clear);
                }
                else if (Method != "NONE" && !Method.Contains("NOTSUPPORTED"))
                    throw new InvalidDataException("媒体片段使用了不支持的加密方式。");

                ct.ThrowIfCancellationRequested();
                long length = new FileInfo(SavePath).Length;
                if (length == 0)
                    throw new InvalidDataException("媒体片段为空。");
                File.Move(SavePath, finalPath);
                return length;
            }
            finally
            {
                try { File.Delete(SavePath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public void Down()
        {
            try
            {
                //直播下载
                if (IsLive)
                {
                    IsDone = false;  //设置为未完成下载

                    if (Method == "NONE" || method.Contains("NOTSUPPORTED")) 
                    {
                        LOGGER.PrintLine("<" + SegIndex + " Downloading>");
                        LOGGER.WriteLine("<" + SegIndex + " Downloading>");
                        byte[] segBuff = Global.HttpDownloadFileToBytes(fileUrl, Headers, TimeOut);
                        //byte[] segBuff = Global.WebClientDownloadToBytes(fileUrl, Headers);
                        Global.AppendBytesToFileStreamAndDoNotClose(LiveStream, segBuff);
                        LOGGER.PrintLine("<" + SegIndex + " Complete>\r\n");
                        LOGGER.WriteLine("<" + SegIndex + " Complete>");
                        IsDone = true;
                    }
                    else if (Method == "AES-128")
                    {
                        LOGGER.PrintLine("<" + SegIndex + " Downloading>");
                        LOGGER.WriteLine("<" + SegIndex + " Downloading>");
                        byte[] encryptedBuff = Global.HttpDownloadFileToBytes(fileUrl, Headers, TimeOut);
                        //byte[] encryptedBuff = Global.WebClientDownloadToBytes(fileUrl, Headers);
                        byte[] decryptBuff = null;
                        decryptBuff = Decrypter.AES128Decrypt(
                            encryptedBuff,
                            Convert.FromBase64String(Key),
                            Decrypter.HexStringToBytes(Iv)
                            );
                        Global.AppendBytesToFileStreamAndDoNotClose(LiveStream, decryptBuff);
                        LOGGER.PrintLine("<" + SegIndex + " Complete>\r\n");
                        LOGGER.WriteLine("<" + SegIndex + " Complete>");
                        IsDone = true;
                    }
                    else
                    {
                        //LOGGER.PrintLine("不支持这种加密方式!", LOGGER.Error);
                        IsDone = true;
                    }
                    if (firstSeg && Global.FileSize(LiveFile) != 0)
                    {
                        //LOGGER.STOPLOG = false;  //记录日志
                        foreach (string ss in (string[])Global.GetVideoInfo(LiveFile).ToArray(typeof(string)))
                        {
                            LOGGER.WriteLine(ss.Trim());
                        }
                        firstSeg = false;
                        //LOGGER.STOPLOG = true;  //停止记录日志
                    }
                    HLSLiveDownloader.REC_DUR += SegDur;
                    if (HLSLiveDownloader.REC_DUR_LIMIT != -1 && HLSLiveDownloader.REC_DUR >= HLSLiveDownloader.REC_DUR_LIMIT) 
                    {
                        LOGGER.PrintLine(strings.recordLimitReached, LOGGER.Warning);
                        LOGGER.WriteLine(strings.recordLimitReached);
                        CoreHost.Exit(0); //正常退出
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                LOGGER.WriteLineError(ex.Message);
                if (ex.Message.Contains("404") || ex.Message.Contains("400"))//(400) 错误的请求,片段过期会提示400错误
                {
                    IsDone = true;
                    return;
                }
                else if (IsLive && count++ < Retry) 
                {
                    Thread.Sleep(2000);//直播一般3-6秒一个片段
                    Down();
                }
            }
        }
    }
}