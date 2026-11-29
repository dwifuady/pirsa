using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using Pirsa.Models;

namespace Pirsa.Services;

/// <summary>
/// Parses M3U / M3U8 IPTV playlists (standard #EXTINF attributes, #EXTGRP,
/// #EXTVLCOPT headers, and Kodi pipe-separated HTTP headers) into
/// <see cref="LiveChannelItem"/> entries.
/// </summary>
public static class M3uParser
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static readonly FrozenSet<string> SupportedSchemes = FrozenSet.ToFrozenSet(
        ["http", "https", "rtmp", "rtsp", "mms", "udp", "rtp"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly SearchValues<char> CommaOrQuoteChars = SearchValues.Create("\"',");
    private static readonly SearchValues<char> UnquotedStopChars = SearchValues.Create(" \t\r\n,");
    private static readonly SearchValues<char> FastHostChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789.-");
    private static readonly SearchValues<char> FastPathChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789/.-_~?&=+,;:!$'()*@");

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

        var estimatedCapacity = content.Length >= 1024
            ? Math.Min(content.Length / 160, 65536)
            : 16;
        var channels = new List<LiveChannelItem>(estimatedCapacity);
        var groupPool = new HashSet<string>(StringComparer.Ordinal);
        var groupLookup = groupPool.GetAlternateLookup<ReadOnlySpan<char>>();

        var pendingName = "";
        string? pendingLogo = null;
        var pendingGroup = "";
        string? pendingTvgId = null;
        Dictionary<string, string>? pendingHeaders = null;
        var hasExtInf = false;
        var index = 0;

        foreach (var rawLine in content.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line[0] == '#')
            {
                if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
                {
                    hasExtInf = true;
                    pendingName = "";
                    pendingLogo = null;
                    pendingGroup = "";
                    pendingTvgId = null;
                    pendingHeaders = null;

                    ParseExtInf(
                        line.Slice("#EXTINF:".Length),
                        groupLookup,
                        out pendingName,
                        out pendingLogo,
                        out pendingGroup,
                        out pendingTvgId,
                        ref pendingHeaders);
                }
                else if (line.StartsWith("#EXTGRP:", StringComparison.OrdinalIgnoreCase))
                {
                    var grp = line.Slice("#EXTGRP:".Length).Trim();
                    if (grp.Length > 0 && string.IsNullOrWhiteSpace(pendingGroup))
                    {
                        pendingGroup = InternString(groupLookup, grp);
                    }
                }
                else if (line.StartsWith("#EXTVLCOPT:", StringComparison.OrdinalIgnoreCase))
                {
                    ParseVlcOpt(line.Slice("#EXTVLCOPT:".Length).Trim(), ref pendingHeaders);
                }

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
            else if (mergedHeaders is not null)
            {
                // Ownership of the headers dictionary passed to the emitted channel.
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
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> groupLookup,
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
        var headerPart = commaIndex >= 0 ? body.Slice(0, commaIndex) : body;
        var nameSpan = commaIndex >= 0 ? body.Slice(commaIndex + 1).Trim() : ReadOnlySpan<char>.Empty;
        name = nameSpan.Length > 0 ? nameSpan.ToString() : "";

        ReadOnlySpan<char> tvgName = default;
        var i = 0;
        while (i < headerPart.Length)
        {
            if (!IsAttributeKeyChar(headerPart[i]))
            {
                i++;
                continue;
            }

            var keyStart = i;
            i++;
            while (i < headerPart.Length && IsAttributeKeyChar(headerPart[i]))
            {
                i++;
            }

            var key = headerPart.Slice(keyStart, i - keyStart);

            var j = i;
            while (j < headerPart.Length && char.IsWhiteSpace(headerPart[j]))
            {
                j++;
            }

            if (j >= headerPart.Length || headerPart[j] != '=')
            {
                i = j;
                continue;
            }

            j++;
            while (j < headerPart.Length && char.IsWhiteSpace(headerPart[j]))
            {
                j++;
            }

            if (j >= headerPart.Length)
            {
                break;
            }

            ReadOnlySpan<char> value;
            var first = headerPart[j];
            if (first is '"' or '\'')
            {
                var valStart = j + 1;
                var closeOffset = headerPart.Slice(valStart).IndexOf(first);
                if (closeOffset >= 0)
                {
                    value = headerPart.Slice(valStart, closeOffset);
                    j = valStart + closeOffset + 1;
                }
                else
                {
                    var stopOffset = headerPart.Slice(j).IndexOfAny(UnquotedStopChars);
                    var len = stopOffset >= 0 ? stopOffset : headerPart.Length - j;
                    value = headerPart.Slice(j, len);
                    j += len;
                }
            }
            else
            {
                var stopOffset = headerPart.Slice(j).IndexOfAny(UnquotedStopChars);
                var len = stopOffset >= 0 ? stopOffset : headerPart.Length - j;
                value = headerPart.Slice(j, len);
                j += len;
            }

            i = j;
            value = value.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            switch (key.Length)
            {
                case 4 when key.Equals("logo", StringComparison.OrdinalIgnoreCase):
                    logo = value.ToString();
                    break;
                case 6 when key.Equals("tvg-id", StringComparison.OrdinalIgnoreCase):
                    tvgId = value.ToString();
                    break;
                case 8 when key.Equals("tvg-logo", StringComparison.OrdinalIgnoreCase):
                    logo = value.ToString();
                    break;
                case 8 when key.Equals("tvg-name", StringComparison.OrdinalIgnoreCase):
                    tvgName = value;
                    break;
                case 11 when key.Equals("group-title", StringComparison.OrdinalIgnoreCase):
                    group = InternString(groupLookup, value);
                    break;
                case 12 when key.Equals("http-referer", StringComparison.OrdinalIgnoreCase):
                    SetHeader(ref headers, "Referer", value.ToString());
                    break;
                case 13 when key.Equals("http-referrer", StringComparison.OrdinalIgnoreCase):
                    SetHeader(ref headers, "Referer", value.ToString());
                    break;
                case 15 when key.Equals("http-user-agent", StringComparison.OrdinalIgnoreCase):
                    SetHeader(ref headers, "User-Agent", value.ToString());
                    break;
            }
        }

        if (name.Length == 0 && !tvgName.IsWhiteSpace())
        {
            name = tvgName.ToString();
        }
    }

    private static bool IsAttributeKeyChar(char ch) =>
        char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-';

    private static string InternString(
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup,
        ReadOnlySpan<char> value)
    {
        if (lookup.TryGetValue(value, out var existing))
        {
            return existing;
        }

        var created = value.ToString();
        lookup.Set.Add(created);
        return created;
    }

    private static int FindDisplayNameComma(ReadOnlySpan<char> span)
    {
        var inDouble = false;
        var inSingle = false;
        var lastComma = -1;
        var offset = 0;

        while (offset < span.Length)
        {
            var next = span.Slice(offset).IndexOfAny(CommaOrQuoteChars);
            if (next < 0)
            {
                break;
            }

            var index = offset + next;
            var ch = span[index];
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
                lastComma = index;
            }

            offset = index + 1;
        }

        return lastComma;
    }

    private static void ParseVlcOpt(ReadOnlySpan<char> option, ref Dictionary<string, string>? headers)
    {
        var eq = option.IndexOf('=');
        if (eq <= 0)
        {
            return;
        }

        var key = option.Slice(0, eq).Trim();
        var value = option.Slice(eq + 1).Trim();
        if (value.Length == 0)
        {
            return;
        }

        if (key.Equals("http-user-agent", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(ref headers, "User-Agent", value.ToString());
        }
        else if (key.Equals("http-referrer", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("http-referer", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(ref headers, "Referer", value.ToString());
        }
        else if (key.Equals("http-origin", StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(ref headers, "Origin", value.ToString());
        }
    }

    private static (string? Url, Dictionary<string, string>? Headers) SplitUrlAndHeaders(
        ReadOnlySpan<char> rawUrl,
        Uri? baseUri,
        Dictionary<string, string>? headers)
    {
        var urlSpan = rawUrl;
        var pipeIndex = rawUrl.IndexOf('|');
        if (pipeIndex > 0)
        {
            urlSpan = rawUrl.Slice(0, pipeIndex).Trim();
            var paramPart = rawUrl.Slice(pipeIndex + 1);
            foreach (var range in paramPart.Split('&'))
            {
                var segment = paramPart[range];
                if (segment.Length == 0)
                {
                    continue;
                }

                var eq = segment.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var keySpan = segment.Slice(0, eq).Trim();
                var valSpan = segment.Slice(eq + 1).Trim();
                if (valSpan.Length == 0)
                {
                    continue;
                }

                var headerName = ResolveKodiHeaderName(keySpan);
                if (headerName is null)
                {
                    continue;
                }

                var rawVal = UnescapeIfNeeded(valSpan);
                if (rawVal.Length > 0)
                {
                    SetHeader(ref headers, headerName, rawVal);
                }
            }
        }

        if (IsFastCanonicalHttpUrl(urlSpan))
        {
            return (urlSpan.ToString(), headers);
        }

        var urlPart = urlSpan.ToString();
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

    private static string? ResolveKodiHeaderName(ReadOnlySpan<char> keySpan)
    {
        var key = keySpan.Contains('%')
            ? Uri.UnescapeDataString(keySpan.ToString()).AsSpan()
            : keySpan;

        return key.Length switch
        {
            6 when key.Equals("Origin", StringComparison.OrdinalIgnoreCase) => "Origin",
            6 when key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) => "Cookie",
            7 when key.Equals("Referer", StringComparison.OrdinalIgnoreCase) => "Referer",
            8 when key.Equals("Referrer", StringComparison.OrdinalIgnoreCase) => "Referer",
            10 when key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) => "User-Agent",
            _ => null,
        };
    }

    private static bool IsFastCanonicalHttpUrl(ReadOnlySpan<char> url)
    {
        int authorityStart;
        if (url.StartsWith("https://", StringComparison.Ordinal))
        {
            authorityStart = 8;
        }
        else if (url.StartsWith("http://", StringComparison.Ordinal))
        {
            authorityStart = 7;
        }
        else
        {
            return false;
        }

        var afterScheme = url.Slice(authorityStart);
        var slashIndex = afterScheme.IndexOf('/');
        if (slashIndex <= 0)
        {
            return false;
        }

        var host = afterScheme.Slice(0, slashIndex);
        if (host[0] is '.' or '-' || host[^1] is '.' or '-' ||
            host.IndexOfAnyExcept(FastHostChars) >= 0 ||
            host.IndexOfAnyInRange('a', 'z') < 0 ||
            host.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        var pathAndQuery = afterScheme.Slice(slashIndex);
        if (pathAndQuery.IndexOfAnyExcept(FastPathChars) >= 0 ||
            pathAndQuery.Contains("/.", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static string UnescapeIfNeeded(ReadOnlySpan<char> span)
    {
        var text = span.ToString();
        return span.Contains('%') ? Uri.UnescapeDataString(text) : text;
    }

    private static string? NormalizeLogoUrl(string? logo, Uri? baseUri)
    {
        if (string.IsNullOrWhiteSpace(logo))
        {
            return null;
        }

        if (IsFastCanonicalHttpUrl(logo.AsSpan()))
        {
            return logo;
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
