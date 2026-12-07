using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace KTM3u8Downloader.Engines;

internal sealed class DirectHttpCookies
{
    private sealed record Entry(string Domain, bool Subdomains, string Path, bool Secure,
        long Expires, string Name, string Value);

    private readonly List<Entry> entries = [];

    public DirectHttpCookies(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            foreach (var raw in File.ReadLines(path))
            {
                const string httpOnly = "#HttpOnly_";
                var line = raw.StartsWith(httpOnly, StringComparison.Ordinal) ? raw[httpOnly.Length..] : raw;
                if (line.StartsWith('#'))
                    continue;

                var fields = line.Split('\t');
                if (fields.Length != 7 || !bool.TryParse(fields[1], out bool subdomains) ||
                    !fields[2].StartsWith('/') || !bool.TryParse(fields[3], out bool secure) ||
                    !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long expires) ||
                    string.IsNullOrEmpty(fields[5]) || fields[5].Any(c => c <= ' ' || c >= 127 || c is ';' or '=') ||
                    fields[6].Any(c => char.IsControl(c) || c == ';'))
                    continue;

                var domain = fields[0].TrimStart('.');
                var hostType = Uri.CheckHostName(domain);
                if (hostType == UriHostNameType.Unknown)
                    continue;
                if (hostType == UriHostNameType.Dns)
                {
                    try { domain = new IdnMapping().GetAscii(domain); }
                    catch (ArgumentException) { continue; }
                }
                entries.Add(new Entry(domain, hostType == UriHostNameType.Dns &&
                    (subdomains || fields[0].StartsWith('.')), fields[2],
                    secure, expires, fields[5], fields[6]));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An expired or removed browser export must not accidentally supply a partial cookie jar.
            entries.Clear();
        }
    }

    internal string GetHeader(Uri uri)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string path = uri.AbsolutePath;
        string host = uri.IdnHost;
        return string.Join("; ", entries.Where(cookie =>
                (!cookie.Secure || uri.Scheme == Uri.UriSchemeHttps) &&
                (cookie.Expires == 0 || cookie.Expires >= now) &&
                (host.Equals(cookie.Domain, StringComparison.OrdinalIgnoreCase) ||
                    (cookie.Subdomains && uri.HostNameType == UriHostNameType.Dns &&
                     host.EndsWith("." + cookie.Domain, StringComparison.OrdinalIgnoreCase))) &&
                path.StartsWith(cookie.Path, StringComparison.Ordinal) &&
                (path.Length == cookie.Path.Length || cookie.Path.EndsWith('/') || path[cookie.Path.Length] == '/'))
            .OrderByDescending(cookie => cookie.Path.Length)
            .Select(cookie => $"{cookie.Name}={cookie.Value}"));
    }
}
