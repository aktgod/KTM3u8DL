using System.IO;
using System.Text.Json;
using KTM3u8Downloader;

namespace KTM3u8DL.Models;

public class AppSettings
{
    public string WorkDir { get; set; } = AppPaths.DefaultDownloadsDir;
    public string Headers { get; set; } = "";
    public string Proxy { get; set; } = "";
    public string MaxThreads { get; set; } = "32";
    public string MinThreads { get; set; } = "16";
    public string RetryCount { get; set; } = "15";
    public string TimeOut { get; set; } = "10";
    public int Concurrency { get; set; } = 2;

    public bool BinaryMerge { get; set; }
    public bool NoMerge { get; set; }
    public bool DeleteTemp { get; set; }
    public bool NoProxy { get; set; }
    public bool AudioOnly { get; set; }
    public bool ParseOnly { get; set; }
    public bool FastStart { get; set; }
    public bool DisableDate { get; set; }
    public bool DisableCheck { get; set; }
    public bool AutoSalvage { get; set; } = true;
    public string GapPolicy { get; set; } = "SkipGaps";
    public string ThemeMode { get; set; } = "System"; // System, Light, Dark

    private static string SettingsPath => AppPaths.SettingsFile;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();

            var fresh = new AppSettings();
            fresh.Save();
            return fresh;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 保存失败不影响主流程
        }
    }
}
