using System.Net;
using System.Text.RegularExpressions;
using Pirsa.Models;

namespace Pirsa.Services;

/// <summary>
/// Parses M3U / M3U8 IPTV playlists (standard #EXTINF attributes, #EXTGRP,
/// #EXTVLCOPT headers, and Kodi pipe-separated HTTP headers) into
/// <see cref="LiveChannelItem"/> entries.
/// </summary>
public static partial class M3uParser
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly HashSet<string> SupportedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "http",
        "https",
        "rtmp",
        "rtsp",
        "mms",
        "udp",
        "rtp",
    };

    [GeneratedRegex("""([A-Za-z0-9_-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s,]+))""", RegexOptions.Compiled)]
    private static partial Regex AttributeRegex();

    public static async Task<IReadOnlyList<LiveChannelItem>> FetchAsync(
        string playlistUrl,
        string sourceKey,
        string sourceName,
        CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(playlistUrl?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new StremioException("Enter a valid http(s) M3U playlist URL.");
        }

        HttpResponseMessage response;
        try
        {
            response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new StremioException($"{uri.Host} took too long to respond.");
        }
        catch (HttpRequestException)
        {
            throw new StremioException($"Couldn't reach {uri.Host}. Check the URL and your connection.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new StremioException($"{uri.Host} returned an error ({(int)response.StatusCode}).");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var finalUri = response.RequestMessage?.RequestUri ?? uri;

            return await Task.Run(
                () => Parse(text, finalUri, sourceKey, sourceName),
                cancellationToken);
        }
    }

    public static IReadOnlyList<LiveChannelItem> Parse(
        string content,
        Uri? baseUri,
        string sourceKey,
        string sourceName)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var channels = new List<LiveChannelItem>();
        var pendingName = "";
        string? pendingLogo = null;
        var pendingGroup = "";
        string? pendingTvgId = null;
        Dictionary<string, string>? pendingHeaders = null;
        var hasExtInf = false;

        using var reader = new StringReader(content);
        string? rawLine;
        var index = 0;

        while ((rawLine = reader.ReadLine()) is not null)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                hasExtInf = true;
                pendingName = "";
                pendingLogo = null;
                pendingGroup = "";
                pendingTvgId = null;
                pendingHeaders = null;

                ParseExtInf(
                    line.AsSpan("#EXTINF:".Length),
                    out pendingName,
                    out pendingLogo,
                    out pendingGroup,
                    out pendingTvgId,
                    ref pendingHeaders);
                continue;
            }

            if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
            {
                var grp = line["#EXTGRP:".Length..].Trim();
                if (grp.Length > 0 && string.IsNullOrWhiteSpace(pendingGroup))
                {
                    pendingGroup = grp;
                }

                continue;
            }

            if (line.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
            {
                ParseVlcOpt(line["#EXTVLCOPT:".Length..].Trim(), ref pendingHeaders);
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            var (streamUrl, mergedHeaders) = SplitUrlAndHeaders(line, baseUri, pendingHeaders);
            if (streamUrl is not null)
            {
                index++;
                var name = !string.IsNullOrWhiteSpace(pendingName)
                    ? pendingName
                    : DeriveChannelName(streamUrl, index);

                var id = !string.IsNullOrWhiteSpace(pendingTvgId)
                    ? $"{sourceKey}|{pendingTvgId}|{index}"
                    : $"{sourceKey}|{index}";

                channels.Add(new LiveChannelItem
                {
                    Id = id,
                    Name = name,
                    LogoUrl = NormalizeLogoUrl(pendingLogo, baseUri),
                    Group = pendingGroup,
                    SourceName = sourceName,
                    SourceKey = sourceKey,
                    IsM3u = true,
                    StreamUrl = streamUrl,
                    Headers = mergedHeaders is { Count: > 0 } ? mergedHeaders : null,
                });
            }

            if (hasExtInf)
            {
                hasExtInf = false;
                pendingName = "";
                pendingLogo = null;
                pendingGroup = "";
                pendingTvgId = null;
                pendingHeaders = null;
            }
        }

        return channels;
    }

    /// <summary>
    /// Derives a friendly display name from an M3U URL so adding a playlist
    /// never blocks on a mandatory name field.
    /// </summary>
    public static string InferPlaylistName(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return "M3U Playlist";
        }

        var fileName = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath));
        if (!string.IsNullOrWhiteSpace(fileName) &&
            !fileName.Equals("index", StringComparison.OrdinalIgnoreCase) &&
            !fileName.Equals("playlist", StringComparison.OrdinalIgnoreCase) &&
            !fileName.Equals("get", StringComparison.OrdinalIgnoreCase))
        {
            var cleaned = fileName.Replace('_', ' ').Replace('-', ' ').Trim();
            if (cleaned.Length > 0)
            {
                return cleaned;
            }
        }

        return string.IsNullOrWhiteSpace(uri.Host) ? "M3U Playlist" : uri.Host;
    }

    private static void ParseExtInf(
        ReadOnlySpan<char> body,
        out string name,
        out string? logo,
        out string group,
        out string? tvgId,
        ref Dictionary<string, string>? headers)
    {
        logo = null;
        group = "";
        tvgId = null;

        var commaIndex = FindDisplayNameComma(body);
        var headerPart = commaIndex >= 0 ? body[..commaIndex].ToString() : body.ToString();
        name = commaIndex >= 0 ? body[(commaIndex + 1)..].Trim().ToString() : "";

        string? tvgName = null;
        foreach (Match match in AttributeRegex().Matches(headerPart))
        {
            var key = match.Groups[1].Value;
            var value = match.Groups[2].Success
                ? match.Groups[2].Value
                : match.Groups[3].Success
                    ? match.Groups[3].Value
                    : match.Groups[4].Value;
            value = value.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (key.Equals("tvg-logo", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("logo", StringComparison.OrdinalIgnoreCase))
            {
                logo = value;
            }
            else if (key.Equals("group-title", StringComparison.OrdinalIgnoreCase))
            {
                group = value;
            }
            else if (key.Equals("tvg-name", StringComparison.OrdinalIgnoreCase))
            {
                tvgName = value;
            }
            else if (key.Equals("tvg-id", StringComparison.OrdinalIgnoreCase))
            {
                tvgId = value;
            }
            else if (key.Equals("http-user-agent", StringComparison.OrdinalIgnoreCase))
            {
                SetHeader(ref headers, "User-Agent", value);
            }
            else if (key.Equals("http-referrer", StringComparison.OrdinalIgnoreCase) ||
                     key.Equals("http-referer", StringComparison.OrdinalIgnoreCase))
            {
                SetHeader(ref headers, "Referer", value);
            }
        }

        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(tvgName))
        {
            name = tvgName;
        }
    }

    private static int FindDisplayNameComma(ReadOnlySpan<char> span)
    {
        var inDouble = false;
        var inSingle = false;
        var lastComma = -1;

        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (ch == '"' && !inSingle)
            {
                inDouble = !inDouble;
            }
            else if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
            }
            else if (ch == ',' && !inDouble && !inSingle)
            {
                lastComma = i;
            }
        }

        return lastComma;
    }

    private static void ParseVlcOpt(string option, ref Dictionary<string, string>? headers)
    {
        var eq = option.IndexOf('=');
        if (eq <= 0)
        {
            return;
        }

        var key = option[..eq].Trim();
        var value = option[(eq + 1)..].Trim();
        if (value.Length == 0)
        {
            return;
        }

        if (key.Equals("http-user-agent", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(ref headers, "User-Agent", value);
        }
        else if (key.Equals("http-referrer", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("http-referer", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(ref headers, "Referer", value);
        }
        else if (key.Equals("http-origin", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(ref headers, "Origin", value);
        }
    }

    private static (string? Url, Dictionary<string, string>? Headers) SplitUrlAndHeaders(
        string rawUrl,
        Uri? baseUri,
        Dictionary<string, string>? existingHeaders)
    {
        var headers = existingHeaders is not null
            ? new Dictionary<string, string>(existingHeaders, StringComparer.OrdinalIgnoreCase)
            : null;

        var urlPart = rawUrl;
        var pipeIndex = rawUrl.IndexOf('|');
        if (pipeIndex > 0)
        {
            urlPart = rawUrl[..pipeIndex].Trim();
            var paramPart = rawUrl[(pipeIndex + 1)..];
            foreach (var segment in paramPart.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = segment.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var rawKey = Uri.UnescapeDataString(segment[..eq].Trim());
                var rawVal = Uri.UnescapeDataString(segment[(eq + 1)..].Trim());
                if (rawVal.Length == 0)
                {
                    continue;
                }

                if (rawKey.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    SetHeader(ref headers, "User-Agent", rawVal);
                }
                else if (rawKey.Equals("Referer", StringComparison.OrdinalIgnoreCase) ||
                         rawKey.Equals("Referrer", StringComparison.OrdinalIgnoreCase))
                {
                    SetHeader(ref headers, "Referer", rawVal);
                }
                else if (rawKey.Equals("Origin", StringComparison.OrdinalIgnoreCase))
                {
                    SetHeader(ref headers, "Origin", rawVal);
                }
                else if (rawKey.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                {
                    SetHeader(ref headers, "Cookie", rawVal);
                }
            }
        }

        Uri? resolved = null;
        if (Uri.TryCreate(urlPart, UriKind.Absolute, out var absolute))
        {
            resolved = absolute;
        }
        else if (baseUri is not null && Uri.TryCreate(baseUri, urlPart, out var relative))
        {
            resolved = relative;
        }

        if (resolved is null || !SupportedSchemes.Contains(resolved.Scheme))
        {
            return (null, null);
        }

        return (resolved.AbsoluteUri, headers);
    }

    private static string? NormalizeLogoUrl(string? logo, Uri? baseUri)
    {
        if (string.IsNullOrWhiteSpace(logo))
        {
            return null;
        }

        if (Uri.TryCreate(logo, UriKind.Absolute, out var absolute) &&
            (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            return absolute.AbsoluteUri;
        }

        if (baseUri is not null &&
            Uri.TryCreate(baseUri, logo, out var relative) &&
            (relative.Scheme == Uri.UriSchemeHttp || relative.Scheme == Uri.UriSchemeHttps))
        {
            return relative.AbsoluteUri;
        }

        return null;
    }

    private static string DeriveChannelName(string url, int index)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var file = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(file))
            {
                return file.Replace('_', ' ').Replace('-', ' ').Trim();
            }
        }

        return $"Channel {index}";
    }

    private static void SetHeader(ref Dictionary<string, string>? headers, string key, string value)
    {
        headers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        headers[key] = value;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Pirsa/1.0 (WinUI)");
        return client;
    }
}
