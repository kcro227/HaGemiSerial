namespace HaGemiSerial.Core.Formatting;

/// <summary>
/// Human-readable formatting helpers for throughput rates, byte counts, and session durations.
/// </summary>
public static class DisplayFormatters
{
    public static string FormatRate(double bytesPerSecond) => bytesPerSecond switch
    {
        >= 1024 * 1024 => $"{bytesPerSecond / (1024 * 1024):F2} MB/s",
        >= 1024 => $"{bytesPerSecond / 1024:F1} KB/s",
        _ => $"{bytesPerSecond:F0} B/s",
    };

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):F2} MB",
        >= 1024L => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B",
    };

    public static string FormatDuration(TimeSpan duration) =>
        $"{(long)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}";
}
