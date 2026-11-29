using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;

namespace Pirsa.Helpers;

/// <summary>
/// One timed line from a subtitle file. Times are in the file's own timeline,
/// before the viewer's timing offset is applied.
/// </summary>
public readonly record struct SubtitleCue(long StartMs, long EndMs, string Text)
{
    public long DurationMs => EndMs - StartMs;
}

/// <summary>
/// Reads subtitle cue times and text out of the local files the player already
/// downloads. The lyric sync view needs cue starts and text, which the playback
/// engines expose only as whatever is on screen, so the page parses the file
/// directly. Supports SubRip, WebVTT and SubStation Alpha; anything else
/// (binary VobSub, MicroDVD) returns null and the feature stays hidden.
/// </summary>
public static class SubtitleCueFile
{
    private static readonly Encoding StrictUtf8 =
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly SearchValues<char> WhitespaceSeparators = SearchValues.Create(" \t");
    private static readonly SearchValues<char> Step1Specials = SearchValues.Create("{\\<&");

    private struct CueScratch
    {
        public char[] Buf1;
        public char[] Buf2;

        public CueScratch()
        {
            Buf1 = new char[256];
            Buf2 = new char[256];
        }

        public Span<char> Ensure1(int needed)
        {
            if (Buf1.Length < needed)
            {
                Buf1 = new char[Math.Max(needed, Buf1.Length * 2)];
            }

            return Buf1;
        }

        public Span<char> Ensure2(int needed)
        {
            if (Buf2.Length < needed)
            {
                Buf2 = new char[Math.Max(needed, Buf2.Length * 2)];
            }

            return Buf2;
        }
    }

    /// <summary>Parses a subtitle file, or returns null when it is not a supported text format.</summary>
    public static IReadOnlyList<SubtitleCue>? Load(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var text = ReadText(path);
            return Parse(text, Path.GetExtension(path));
        }
        catch
        {
            // A malformed subtitle must not break playback or the timing panel.
            return null;
        }
    }

    /// <summary>Parses subtitle text. Exposed for tests and for callers with the bytes already in hand.</summary>
    public static IReadOnlyList<SubtitleCue>? Parse(string text, string? extension)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var span = text.AsSpan().TrimStart('\uFEFF');
        var isAss = extension is not null &&
                    (extension.Equals(".ass", StringComparison.OrdinalIgnoreCase) ||
                     extension.Equals(".ssa", StringComparison.OrdinalIgnoreCase));

        var cues = new List<SubtitleCue>(Math.Min(Math.Max(span.Length / 96, 16), 8192));
        var isSorted = isAss
            ? ParseAss(span, cues)
            : ParseCueBlocks(span, cues);

        if (cues.Count == 0)
        {
            return null;
        }

        if (!isSorted)
        {
            // Preserve original relative order for cues with identical StartMs (matching LINQ OrderBy).
            cues = cues.OrderBy(static cue => cue.StartMs).ToList();
        }

        return cues;
    }

    /// <summary>
    /// The index of the last cue that has started at <paramref name="timeMs"/>,
    /// or -1 before the first line. Cues are sorted by start, so this is a
    /// binary search; the lyric view calls it on every playhead update.
    /// </summary>
    public static int FindActiveIndex(IReadOnlyList<SubtitleCue> cues, long timeMs)
    {
        var low = 0;
        var high = cues.Count - 1;
        var result = -1;

        while (low <= high)
        {
            var middle = low + ((high - low) / 2);
            if (cues[middle].StartMs <= timeMs)
            {
                result = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return result;
    }

    private static bool ParseCueBlocks(ReadOnlySpan<char> text, List<SubtitleCue> cues)
    {
        var pos = 0;
        var bodyBuf = new char[256];
        var scratch = new CueScratch();
        var prevStart = long.MinValue;
        var isSorted = true;

        while (TryReadLine(text, ref pos, out var rawLine))
        {
            var line = rawLine.Trim();
            var arrow = line.IndexOf("-->", StringComparison.Ordinal);
            if (arrow < 0 || !TryParseTimeRange(line, arrow, out var start, out var end))
            {
                // WEBVTT header, NOTE/STYLE/REGION blocks, cue ids and blank lines.
                continue;
            }

            // Read the text until a blank line or the next timing line. A
            // missing blank separator before the next cue is common enough to
            // handle here rather than dropping every cue after the first.
            var bodyLen = 0;
            while (true)
            {
                var lineStartPos = pos;
                if (!TryReadLine(text, ref pos, out var nextRaw))
                {
                    break;
                }

                var next = nextRaw.Trim();
                if (next.Length == 0)
                {
                    break;
                }

                if (next.Contains("-->", StringComparison.Ordinal))
                {
                    pos = lineStartPos;
                    break;
                }

                if (IsCueIndexLine(next))
                {
                    var lookaheadPos = pos;
                    if (TryReadLine(text, ref lookaheadPos, out var lookahead) &&
                        lookahead.Contains("-->", StringComparison.Ordinal))
                    {
                        break;
                    }
                }

                var needed = bodyLen + (bodyLen > 0 ? 1 : 0) + next.Length;
                if (bodyBuf.Length < needed)
                {
                    Array.Resize(ref bodyBuf, Math.Max(needed, bodyBuf.Length * 2));
                }

                if (bodyLen > 0)
                {
                    bodyBuf[bodyLen++] = '\n';
                }

                next.CopyTo(bodyBuf.AsSpan(bodyLen));
                bodyLen += next.Length;
            }

            if (end <= start || bodyLen == 0)
            {
                continue;
            }

            var cueText = CleanText(bodyBuf.AsSpan(0, bodyLen), ref scratch);
            if (cueText.Length == 0)
            {
                continue;
            }

            if (start < prevStart)
            {
                isSorted = false;
            }

            prevStart = start;
            cues.Add(new SubtitleCue(start, end, cueText));
        }

        return isSorted;
    }

    private static bool TryReadLine(ReadOnlySpan<char> text, ref int pos, out ReadOnlySpan<char> line)
    {
        if (pos >= text.Length)
        {
            line = default;
            return false;
        }

        var remaining = text.Slice(pos);
        var idx = remaining.IndexOfAny('\r', '\n');
        if (idx < 0)
        {
            line = remaining;
            pos = text.Length;
            return true;
        }

        line = remaining.Slice(0, idx);
        if (remaining[idx] == '\r' && idx + 1 < remaining.Length && remaining[idx + 1] == '\n')
        {
            pos += idx + 2;
        }
        else
        {
            pos += idx + 1;
        }

        return true;
    }

    private static bool IsCueIndexLine(ReadOnlySpan<char> line)
    {
        if (line.Length == 0 || line.Length > 9)
        {
            return false;
        }

        return line.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static bool ParseAss(ReadOnlySpan<char> text, List<SubtitleCue> cues)
    {
        var inEvents = false;
        var fieldCount = 10;
        var startIndex = 1;
        var endIndex = 2;
        var textIndex = 9;

        var scratch = new CueScratch();
        var prevStart = long.MinValue;
        var isSorted = true;

        foreach (var rawLine in text.EnumerateLines())
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var firstChar = line[0];
            if (inEvents && (firstChar is 'D' or 'd') &&
                line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
            {
                if (startIndex < 0 || endIndex < 0 || textIndex < 0)
                {
                    continue;
                }

                var payload = line.Slice("Dialogue:".Length).TrimStart();
                if (!TrySplitAssFields(payload, fieldCount, startIndex, endIndex, textIndex,
                        out var startSpan, out var endSpan, out var textSpan))
                {
                    continue;
                }

                if (!TryParseTimestamp(startSpan, out var start) ||
                    !TryParseTimestamp(endSpan, out var end) ||
                    end <= start)
                {
                    continue;
                }

                var cueText = CleanText(textSpan, ref scratch);
                if (cueText.Length == 0)
                {
                    continue;
                }

                if (start < prevStart)
                {
                    isSorted = false;
                }

                prevStart = start;
                cues.Add(new SubtitleCue(start, end, cueText));
                continue;
            }

            if (firstChar == '[' && line[^1] == ']')
            {
                inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (inEvents && (firstChar is 'F' or 'f') &&
                line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var formatBody = line.Slice("Format:".Length);
                fieldCount = 0;
                startIndex = -1;
                endIndex = -1;
                textIndex = -1;

                foreach (var range in formatBody.Split(','))
                {
                    var field = formatBody[range].Trim();
                    if (field.Equals("start", StringComparison.OrdinalIgnoreCase))
                    {
                        startIndex = fieldCount;
                    }
                    else if (field.Equals("end", StringComparison.OrdinalIgnoreCase))
                    {
                        endIndex = fieldCount;
                    }
                    else if (field.Equals("text", StringComparison.OrdinalIgnoreCase))
                    {
                        textIndex = fieldCount;
                    }

                    fieldCount++;
                }
            }
        }

        return isSorted;
    }

    private static bool TrySplitAssFields(
        ReadOnlySpan<char> payload,
        int fieldCount,
        int startIndex,
        int endIndex,
        int textIndex,
        out ReadOnlySpan<char> startSpan,
        out ReadOnlySpan<char> endSpan,
        out ReadOnlySpan<char> textSpan)
    {
        startSpan = default;
        endSpan = default;
        textSpan = default;

        var limit = Math.Max(fieldCount, 2);
        var current = 0;
        var fieldStart = 0;
        var len = payload.Length;

        for (var i = 0; i < len && current < limit - 1; i++)
        {
            if (payload[i] != ',')
            {
                continue;
            }

            if (current == startIndex)
            {
                startSpan = payload.Slice(fieldStart, i - fieldStart);
            }
            else if (current == endIndex)
            {
                endSpan = payload.Slice(fieldStart, i - fieldStart);
            }
            else if (current == textIndex)
            {
                textSpan = payload.Slice(fieldStart, i - fieldStart);
            }

            fieldStart = i + 1;
            current++;
        }

        if (current + 1 < fieldCount)
        {
            return false;
        }

        // Remaining tail is the last field (matching payload.Split(',', limit)).
        var lastPart = payload.Slice(fieldStart);
        if (current == startIndex)
        {
            startSpan = lastPart;
        }
        else if (current == endIndex)
        {
            endSpan = lastPart;
        }
        else if (current == textIndex)
        {
            textSpan = lastPart;
        }

        return true;
    }

    /// <summary>Handles "00:01:02,500 --> 00:01:04,000 align:start" and VTT dot forms.</summary>
    private static bool TryParseTimeRange(ReadOnlySpan<char> line, int arrow, out long start, out long end)
    {
        var left = line.Slice(0, arrow);
        var right = line.Slice(arrow + 3);
        if (TryParseTimestamp(left, out start) && TryParseTimestamp(right, out end))
        {
            return true;
        }

        start = 0;
        end = 0;
        return false;
    }

    /// <summary>Parses HH:MM:SS,mmm / HH:MM:SS.mmm / H:MM:SS.cc / MM:SS.mmm.</summary>
    public static bool TryParseTimestamp(string raw, out long milliseconds) =>
        TryParseTimestamp(raw.AsSpan(), out milliseconds);

    private static bool TryParseTimestamp(ReadOnlySpan<char> raw, out long milliseconds)
    {
        milliseconds = 0;

        var value = raw.Trim();
        if (value.Length == 0)
        {
            return false;
        }

        // Cue settings or trailing style data follow a space.
        var space = value.IndexOfAny(WhitespaceSeparators);
        if (space > 0)
        {
            value = value.Slice(0, space);
        }

        var firstColon = value.IndexOf(':');
        if (firstColon <= 0)
        {
            return false;
        }

        var rest = value.Slice(firstColon + 1);
        var secondColon = rest.IndexOf(':');

        int hours;
        ReadOnlySpan<char> minSpan;
        ReadOnlySpan<char> secSpan;

        if (secondColon >= 0)
        {
            // Ensure there isn't a third colon.
            if (rest.Slice(secondColon + 1).Contains(':'))
            {
                return false;
            }

            if (!TryParseUnsignedDigits(value.Slice(0, firstColon), out hours))
            {
                return false;
            }

            minSpan = rest.Slice(0, secondColon);
            secSpan = rest.Slice(secondColon + 1);
        }
        else
        {
            hours = 0;
            minSpan = value.Slice(0, firstColon);
            secSpan = rest;
        }

        if (!TryParseUnsignedDigits(minSpan, out var minutes) || minutes > 59)
        {
            return false;
        }

        if (!TryParseSecondsToMs(secSpan, out var secMs))
        {
            return false;
        }

        milliseconds = (((hours * 60L) + minutes) * 60_000L) + secMs;
        return milliseconds >= 0;
    }

    private static bool TryParseSecondsToMs(ReadOnlySpan<char> span, out long secMs)
    {
        secMs = 0;
        if (span.Length == 0)
        {
            return false;
        }

        var sep = span.IndexOfAny('.', ',');
        if (sep < 0)
        {
            if (!TryParseUnsignedDigits(span, out var whole) || whole >= 60)
            {
                return false;
            }

            secMs = whole * 1000L;
            return true;
        }

        var wholeSpan = span.Slice(0, sep);
        var fracSpan = span.Slice(sep + 1);
        if (fracSpan.IndexOfAny('.', ',') >= 0)
        {
            return false;
        }

        var wholeSec = 0;
        if (wholeSpan.Length > 0 && (!TryParseUnsignedDigits(wholeSpan, out wholeSec) || wholeSec >= 60))
        {
            return false;
        }

        if (fracSpan.Length == 0)
        {
            if (wholeSpan.Length == 0)
            {
                return false;
            }

            secMs = wholeSec * 1000L;
            return true;
        }

        if (fracSpan.Length <= 3 && TryParseUnsignedDigits(fracSpan, out var frac))
        {
            var scaled = fracSpan.Length switch
            {
                1 => frac * 100,
                2 => frac * 10,
                _ => frac,
            };

            secMs = (wholeSec * 1000L) + scaled;
            return true;
        }

        // Fallback for >3 fractional digits (matches original double.TryParse rounding).
        Span<char> buf = span.Length <= 32 ? stackalloc char[span.Length] : new char[span.Length];
        span.CopyTo(buf);
        buf[sep] = '.';
        if (!double.TryParse(buf, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds) ||
            seconds is < 0 or >= 60)
        {
            return false;
        }

        secMs = (long)Math.Round(seconds * 1000);
        return true;
    }

    private static bool TryParseUnsignedDigits(ReadOnlySpan<char> span, out int value)
    {
        value = 0;
        if (span.Length == 0 || span.Length > 9)
        {
            return false;
        }

        var acc = 0;
        for (var i = 0; i < span.Length; i++)
        {
            var digit = span[i] - '0';
            if ((uint)digit > 9u)
            {
                return false;
            }

            acc = (acc * 10) + digit;
        }

        value = acc;
        return true;
    }

    /// <summary>Strips markup and turns ASS line breaks into real ones.</summary>
    private static string CleanText(ReadOnlySpan<char> text, ref CueScratch scratch)
    {
        // Step 1 & 2: strip {...} ASS tags and expand \N, \n, \h.
        // If no step-1 special exists at all, skip copying to dst1.
        var firstSpecial = text.IndexOfAny(Step1Specials);
        ReadOnlySpan<char> current;
        var hasHtmlTag = false;
        var hasEntity = false;

        if (firstSpecial < 0)
        {
            if (text.IndexOfAny('\t', '\u00A0', '\r') < 0 &&
                !text.Contains("  ", StringComparison.Ordinal))
            {
                return NormalizePlainLines(text, ref scratch);
            }

            current = text;
        }
        else
        {
            var dst1 = scratch.Ensure1(text.Length);
            var w1 = 0;
            var i = firstSpecial;
            if (firstSpecial > 0)
            {
                text.Slice(0, firstSpecial).CopyTo(dst1);
                w1 = firstSpecial;
            }

            while (i < text.Length)
            {
                var ch = text[i];
                if (ch == '{')
                {
                    var close = text.Slice(i + 1).IndexOf('}');
                    if (close >= 0)
                    {
                        i += close + 2;
                        goto NextSpecial;
                    }
                }
                else if (ch == '\\' && i + 1 < text.Length)
                {
                    var next = text[i + 1];
                    if (next is 'N' or 'n')
                    {
                        dst1[w1++] = '\n';
                        i += 2;
                        goto NextSpecial;
                    }

                    if (next == 'h')
                    {
                        dst1[w1++] = ' ';
                        i += 2;
                        goto NextSpecial;
                    }
                }
                else if (ch == '<')
                {
                    hasHtmlTag = true;
                }
                else if (ch == '&')
                {
                    hasEntity = true;
                }

                dst1[w1++] = ch;
                i++;

            NextSpecial:
                if (i >= text.Length)
                {
                    break;
                }

                var nextSpecial = text.Slice(i).IndexOfAny(Step1Specials);
                if (nextSpecial < 0)
                {
                    var rem = text.Slice(i);
                    rem.CopyTo(dst1.Slice(w1));
                    w1 += rem.Length;
                    break;
                }

                if (nextSpecial > 0)
                {
                    text.Slice(i, nextSpecial).CopyTo(dst1.Slice(w1));
                    w1 += nextSpecial;
                    i += nextSpecial;
                }
            }

            current = dst1.Slice(0, w1);
        }

        // Step 3: strip <...> HTML tags if present.
        if (hasHtmlTag)
        {
            var dst2 = scratch.Ensure2(current.Length);
            var w2 = 0;
            var j = 0;
            while (j < current.Length)
            {
                var open = current.Slice(j).IndexOf('<');
                if (open < 0)
                {
                    var rem = current.Slice(j);
                    rem.CopyTo(dst2.Slice(w2));
                    w2 += rem.Length;
                    break;
                }

                if (open > 0)
                {
                    current.Slice(j, open).CopyTo(dst2.Slice(w2));
                    w2 += open;
                    j += open;
                }

                var close = current.Slice(j + 1).IndexOf('>');
                if (close >= 0)
                {
                    j += close + 2;
                    continue;
                }

                dst2[w2++] = '<';
                j++;
            }

            current = dst2.Slice(0, w2);
        }

        // Step 4: decode HTML entities only when '&' is present.
        string? decoded = null;
        if (hasEntity && current.Contains('&'))
        {
            decoded = WebUtility.HtmlDecode(current.ToString());
            current = decoded.AsSpan();
        }

        // Step 5 & 6: replace NBSP, trim lines, collapse [ \t]{2,} to single space, drop empty lines.
        // Write into the buffer that isn't currently aliased by `current`.
        var outSpan = current.Overlaps(scratch.Buf2)
            ? scratch.Ensure1(current.Length)
            : scratch.Ensure2(current.Length);
        return NormalizeLines(current, outSpan);
    }

    private static string NormalizePlainLines(ReadOnlySpan<char> text, ref CueScratch scratch)
    {
        if (!text.Contains('\n'))
        {
            var trimmed = text.Trim();
            return trimmed.Length == 0 ? "" : trimmed.ToString();
        }

        var dst = scratch.Ensure1(text.Length);
        var w = 0;
        foreach (var range in text.Split('\n'))
        {
            var line = text[range].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (w > 0)
            {
                dst[w++] = '\n';
            }

            line.CopyTo(dst.Slice(w));
            w += line.Length;
        }

        return w == 0 ? "" : new string(dst.Slice(0, w));
    }

    private static string NormalizeLines(ReadOnlySpan<char> text, Span<char> dst)
    {
        var w = 0;
        var start = 0;

        while (start <= text.Length)
        {
            var nlOffset = text.Slice(start).IndexOf('\n');
            var line = nlOffset >= 0
                ? text.Slice(start, nlOffset)
                : text.Slice(start);

            // Trim whitespace and NBSP from both ends of this line.
            var left = 0;
            while (left < line.Length && IsTrimChar(line[left]))
            {
                left++;
            }

            var right = line.Length - 1;
            while (right >= left && IsTrimChar(line[right]))
            {
                right--;
            }

            if (left <= right)
            {
                if (w > 0)
                {
                    dst[w++] = '\n';
                }

                var inSpaces = false;
                for (var k = left; k <= right; k++)
                {
                    var ch = line[k];
                    if (ch is ' ' or '\t' or '\u00A0')
                    {
                        if (!inSpaces)
                        {
                            dst[w++] = ' ';
                            inSpaces = true;
                        }
                    }
                    else
                    {
                        dst[w++] = ch;
                        inSpaces = false;
                    }
                }
            }

            if (nlOffset < 0)
            {
                break;
            }

            start += nlOffset + 1;
        }

        return w == 0 ? "" : new string(dst.Slice(0, w));
    }

    private static bool IsTrimChar(char ch) => ch == '\u00A0' || char.IsWhiteSpace(ch);

    private static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            // Subtitle files are overwhelmingly UTF-8; a strict decoder catches
            // the legacy Windows-1252 files that are not.
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }
}
