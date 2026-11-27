namespace KTM3u8DL.Models;

public sealed class SniffedMediaItem
{
    public string Url { get; set; } = "";
    public string PageTitle { get; set; } = "";
    public string PageUrl { get; set; } = "";
    public string MediaType { get; set; } = "M3U8";
    public string Headers { get; set; } = "";
    public string ContentType { get; set; } = "";
    public DateTime CapturedAt { get; set; } = DateTime.Now;

    public string TimeText => CapturedAt.ToString("HH:mm:ss");

    public string DisplayTitle => string.IsNullOrWhiteSpace(PageTitle) ? Url : PageTitle;

    public bool HasHeaders => !string.IsNullOrWhiteSpace(Headers);
}
