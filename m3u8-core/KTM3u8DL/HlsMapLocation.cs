using System;
using System.Globalization;
using System.IO;

namespace KTM3u8Downloader;

internal readonly record struct HlsMapLocation(string Url, long Offset, long? Length)
{
    public static HlsMapLocation Parse(string value)
    {
        int separator = value.LastIndexOf('|');
        if (separator < 0)
            return new HlsMapLocation(value, 0, null);

        var range = value.AsSpan(separator + 1);
        int at = range.IndexOf('@');
        if (at < 0 || !long.TryParse(range[..at], NumberStyles.None, CultureInfo.InvariantCulture, out long length) ||
            !long.TryParse(range[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out long offset) ||
            length <= 0 || offset > long.MaxValue - length)
            throw new InvalidDataException("EXT-X-MAP 的字节范围无效。");
        return new HlsMapLocation(value[..separator], offset, length);
    }

    public long? End => Length is long length ? Offset + length - 1 : null;
}