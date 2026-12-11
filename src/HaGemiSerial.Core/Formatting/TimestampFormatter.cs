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

    public static string FormatTimestamp(DateTime localTime, string? formatKey, string? customTemplate)
    {
        if (string.Equals(formatKey, "none", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var template = formatKey switch
        {
            "hms" => "%h:%m:%s",
            "full" => "%Y-%M-%D %h:%m:%s.%f",
            "custom" => string.IsNullOrWhiteSpace(customTemplate) ? "%h:%m:%s.%f" : customTemplate,
            _ => "%h:%m:%s.%f",
        };

        var sb = new StringBuilder(template.Length + 8);
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] != '%' || i + 1 >= template.Length)
            {
                sb.Append(template[i]);
                continue;
            }

            var next = template[++i];
            switch (next)
            {
                case '%':
                    sb.Append('%');
                    break;
                case 'h':
                    sb.Append(localTime.Hour.ToString("D2", CultureInfo.InvariantCulture));
                    break;
                case 'm':
                    sb.Append(localTime.Minute.ToString("D2", CultureInfo.InvariantCulture));
                    break;
                case 's':
                    sb.Append(localTime.Second.ToString("D2", CultureInfo.InvariantCulture));
                    break;
                case 'f':
                    sb.Append(localTime.Millisecond.ToString("D3", CultureInfo.InvariantCulture));
                    break;
                case 'Y':
                    sb.Append(localTime.Year.ToString("D4", CultureInfo.InvariantCulture));
                    break;
                case 'M':
                    sb.Append(localTime.Month.ToString("D2", CultureInfo.InvariantCulture));
                    break;
                case 'D':
                    sb.Append(localTime.Day.ToString("D2", CultureInfo.InvariantCulture));
                    break;
                default:
                    sb.Append('%');
                    sb.Append(next);
                    break;
            }
        }

        return sb.ToString();
    }

    public static string FormatGapMs(double gapMs) => gapMs switch
    {
        >= 60_000 => $"+{gapMs / 60_000.0:F1}m",
        >= 1_000 => $"+{gapMs / 1_000.0:F2}s",
        _ => $"+{Math.Round(gapMs):F0}ms",
    };

    public static Encoding ResolveEncoding(string? encodingName) => (encodingName ?? "utf8").ToLowerInvariant() switch
    {
        "gbk" or "gb18030" => TryGetCodePageEncoding(54936) ?? TryGetCodePageEncoding(936) ?? Encoding.UTF8,
        "latin1" => Encoding.Latin1,
        _ => Encoding.UTF8,
    };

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
