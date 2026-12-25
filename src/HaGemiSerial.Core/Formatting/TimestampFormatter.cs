using System.Globalization;
using System.Text;

namespace HaGemiSerial.Core.Formatting;

/// <summary>
/// Faithful C# port of FeiyuSerial's ui/lib/time.js timestamp formatter (%h %m %s %f %Y %M %D %%)
/// and inter-frame gap duration formatter (+42ms / +1.2s).
/// </summary>
public static class TimestampFormatter
{
    public static readonly string[] PresetKeys = ["hmsms", "hms", "full", "custom", "none"];

    public static string FormatTimestamp(DateTime localTime, string? formatKey, string? customTemplate) =>
        FormatTimestamp(localTime, formatKey, customTemplate, appendTrailingSpace: false);

    public static string FormatTimestamp(
        DateTime localTime,
        string? formatKey,
        string? customTemplate,
        bool appendTrailingSpace)
    {
        if (string.Equals(formatKey, "none", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        if (formatKey == "hms")
        {
            var len = appendTrailingSpace ? 9 : 8;
            return string.Create(len, (localTime, appendTrailingSpace), static (span, state) =>
            {
                var dt = state.localTime;
                Write2(span, 0, dt.Hour);
                span[2] = ':';
                Write2(span, 3, dt.Minute);
                span[5] = ':';
                Write2(span, 6, dt.Second);
                if (state.appendTrailingSpace) span[8] = ' ';
            });
        }

        if (formatKey == "full")
        {
            var len = appendTrailingSpace ? 24 : 23;
            return string.Create(len, (localTime, appendTrailingSpace), static (span, state) =>
            {
                var dt = state.localTime;
                Write4(span, 0, dt.Year);
                span[4] = '-';
                Write2(span, 5, dt.Month);
                span[7] = '-';
                Write2(span, 8, dt.Day);
                span[10] = ' ';
                Write2(span, 11, dt.Hour);
                span[13] = ':';
                Write2(span, 14, dt.Minute);
                span[16] = ':';
                Write2(span, 17, dt.Second);
                span[19] = '.';
                Write3(span, 20, dt.Millisecond);
                if (state.appendTrailingSpace) span[23] = ' ';
            });
        }

        if (formatKey != "custom" || string.IsNullOrWhiteSpace(customTemplate))
        {
            var len = appendTrailingSpace ? 13 : 12;
            return string.Create(len, (localTime, appendTrailingSpace), static (span, state) =>
            {
                var dt = state.localTime;
                Write2(span, 0, dt.Hour);
                span[2] = ':';
                Write2(span, 3, dt.Minute);
                span[5] = ':';
                Write2(span, 6, dt.Second);
                span[8] = '.';
                Write3(span, 9, dt.Millisecond);
                if (state.appendTrailingSpace) span[12] = ' ';
            });
        }

        return FormatCustomTemplate(localTime, customTemplate, appendTrailingSpace);
    }

    private static string FormatCustomTemplate(DateTime localTime, string template, bool appendTrailingSpace)
    {
        Span<char> stackBuf = stackalloc char[128];
        var pos = 0;
        StringBuilder? overflow = null;

        void EnsureAndAppendChar(ref Span<char> buf, char c)
        {
            if (overflow is not null)
            {
                overflow.Append(c);
                return;
            }
            if (pos < buf.Length)
            {
                buf[pos++] = c;
                return;
            }
            overflow = new StringBuilder(buf.Length * 2);
            overflow.Append(buf[..pos]);
            overflow.Append(c);
        }

        void EnsureAndAppendDigits(ref Span<char> buf, int value, int digits)
        {
            if (overflow is null && pos + digits <= buf.Length)
            {
                if (digits == 2) Write2(buf, pos, value);
                else if (digits == 3) Write3(buf, pos, value);
                else Write4(buf, pos, value);
                pos += digits;
                return;
            }
            if (overflow is null)
            {
                overflow = new StringBuilder(Math.Max(buf.Length * 2, pos + digits + 16));
                overflow.Append(buf[..pos]);
            }
            Span<char> tmp = stackalloc char[4];
            if (digits == 2) Write2(tmp, 0, value);
            else if (digits == 3) Write3(tmp, 0, value);
            else Write4(tmp, 0, value);
            overflow.Append(tmp[..digits]);
        }

        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] != '%' || i + 1 >= template.Length)
            {
                EnsureAndAppendChar(ref stackBuf, template[i]);
                continue;
            }

            var next = template[++i];
            switch (next)
            {
                case '%':
                    EnsureAndAppendChar(ref stackBuf, '%');
                    break;
                case 'h':
                    EnsureAndAppendDigits(ref stackBuf, localTime.Hour, 2);
                    break;
                case 'm':
                    EnsureAndAppendDigits(ref stackBuf, localTime.Minute, 2);
                    break;
                case 's':
                    EnsureAndAppendDigits(ref stackBuf, localTime.Second, 2);
                    break;
                case 'f':
                    EnsureAndAppendDigits(ref stackBuf, localTime.Millisecond, 3);
                    break;
                case 'Y':
                    EnsureAndAppendDigits(ref stackBuf, localTime.Year, 4);
                    break;
                case 'M':
                    EnsureAndAppendDigits(ref stackBuf, localTime.Month, 2);
                    break;
                case 'D':
                    EnsureAndAppendDigits(ref stackBuf, localTime.Day, 2);
                    break;
                default:
                    EnsureAndAppendChar(ref stackBuf, '%');
                    EnsureAndAppendChar(ref stackBuf, next);
                    break;
            }
        }

        if (appendTrailingSpace && (overflow is { Length: > 0 } || pos > 0))
        {
            EnsureAndAppendChar(ref stackBuf, ' ');
        }

        return overflow is not null ? overflow.ToString() : new string(stackBuf[..pos]);
    }

    private static void Write2(Span<char> dest, int pos, int value)
    {
        dest[pos] = (char)('0' + (value / 10) % 10);
        dest[pos + 1] = (char)('0' + (value % 10));
    }

    private static void Write3(Span<char> dest, int pos, int value)
    {
        dest[pos] = (char)('0' + (value / 100) % 10);
        dest[pos + 1] = (char)('0' + (value / 10) % 10);
        dest[pos + 2] = (char)('0' + (value % 10));
    }

    private static void Write4(Span<char> dest, int pos, int value)
    {
        dest[pos] = (char)('0' + (value / 1000) % 10);
        dest[pos + 1] = (char)('0' + (value / 100) % 10);
        dest[pos + 2] = (char)('0' + (value / 10) % 10);
        dest[pos + 3] = (char)('0' + (value % 10));
    }

    public static string FormatGapMs(double gapMs) => gapMs switch
    {
        >= 60_000 => $"+{gapMs / 60_000.0:F1}m",
        >= 1_000 => $"+{gapMs / 1_000.0:F2}s",
        _ => $"+{Math.Round(gapMs):F0}ms",
    };

    private static readonly Lazy<Encoding> CachedGbkEncoding = new(
        static () => TryGetCodePageEncoding(54936) ?? TryGetCodePageEncoding(936) ?? Encoding.UTF8);

    public static Encoding ResolveEncoding(string? encodingName)
    {
        if (string.IsNullOrEmpty(encodingName) || encodingName.Equals("utf8", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8;
        }

        if (encodingName.Equals("gbk", StringComparison.OrdinalIgnoreCase)
            || encodingName.Equals("gb18030", StringComparison.OrdinalIgnoreCase))
        {
            return CachedGbkEncoding.Value;
        }

        if (encodingName.Equals("latin1", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.Latin1;
        }

        return Encoding.UTF8;
    }

    private static Encoding? TryGetCodePageEncoding(int codePage)
    {
        try
        {
            return Encoding.GetEncoding(codePage);
        }
        catch
        {
            return null;
        }
    }
}
