namespace HaGemiSerial.Core.Logging;

/// <summary>
/// Derives exact single- or multi-stream recording output paths and rotation filenames
/// matching FeiyuSerial's writer semantics (no double suffixes like .raw.raw, part 1 keeps base name,
/// rotation starts at .002).
/// </summary>
public static class LogPathDeriver
{
    private static readonly HashSet<string> KnownTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".csv", ".hex", ".ascii", ".text",
    };

    public static (string? RawPath, string? TextPath, string? DisplayPath) DerivePaths(
        string basePath,
        bool wantRaw,
        bool wantText,
        bool wantDisplay)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return (null, null, null);
        }

        var trimmed = basePath.Trim();
        var count = (wantRaw ? 1 : 0) + (wantText ? 1 : 0) + (wantDisplay ? 1 : 0);
        if (count == 0)
        {
            return (null, null, null);
        }

        // Single checked stream writes verbatim to the user-specified path
        if (count == 1)
        {
            return (
                wantRaw ? trimmed : null,
                wantText ? trimmed : null,
                wantDisplay ? trimmed : null);
        }

        // Multiple checked streams: strip trailing own suffix ONCE so re-recording never creates .raw.raw
        var picked = StripOwnSuffixOnce(trimmed);
        var ext = Path.GetExtension(picked);
        var hasTextExt = !string.IsNullOrEmpty(ext) && KnownTextExtensions.Contains(ext);
        var stem = hasTextExt ? picked[..^ext.Length] : picked;

        var raw = wantRaw ? stem + ".raw" : null;
        var text = wantText ? (hasTextExt ? picked : picked + ".txt") : null;
        var display = wantDisplay ? stem + ".display.txt" : null;
        return (raw, text, display);
    }

    public static string StripOwnSuffixOnce(string path)
    {
        if (path.EndsWith(".display.txt", StringComparison.OrdinalIgnoreCase))
        {
            return path[..^".display.txt".Length];
        }

        if (path.EndsWith(".raw", StringComparison.OrdinalIgnoreCase))
        {
            return path[..^".raw".Length];
        }

        return path;
    }

    internal static string WithPortTag(string path, string portTag, int attempt)
    {
        if (path.EndsWith(".display.txt", StringComparison.OrdinalIgnoreCase))
        {
            var dispStem = path[..^".display.txt".Length];
            return attempt == 1
                ? $"{dispStem}-{portTag}.display.txt"
                : $"{dispStem}-{portTag}-{attempt}.display.txt";
        }

        var ext = Path.GetExtension(path);
        var stem = path[..^ext.Length];
        return attempt == 1 ? $"{stem}-{portTag}{ext}" : $"{stem}-{portTag}-{attempt}{ext}";
    }

    public static string RotatedPath(string basePath, int part)
    {
        if (part <= 1 || string.IsNullOrWhiteSpace(basePath))
        {
            return basePath;
        }

        if (basePath.EndsWith(".display.txt", StringComparison.OrdinalIgnoreCase))
        {
            var stem = basePath[..^".display.txt".Length];
            return $"{stem}.{part:D3}.display.txt";
        }

        var ext = Path.GetExtension(basePath);
        if (!string.IsNullOrEmpty(ext))
        {
            var stem = basePath[..^ext.Length];
            return $"{stem}.{part:D3}{ext}";
        }

        return $"{basePath}.{part:D3}";
    }

    /// <summary>
    /// Chooses the default file extension for the save dialog and fallback path, matching FeiyuSerial's
    /// <c>record-paths.js</c>: sole Raw -> "raw", sole Display -> "txt", Text or multi-stream -> "log".
    /// </summary>
    public static string PickSuggestedExtension(bool wantRaw, bool wantText, bool wantDisplay)
    {
        var count = (wantRaw ? 1 : 0) + (wantText ? 1 : 0) + (wantDisplay ? 1 : 0);
        if (count == 1)
        {
            if (wantRaw) return "raw";
            if (wantDisplay) return "txt";
            return "log";
        }

        if (wantText) return "log";
        if (wantDisplay) return "txt";
        return "raw";
    }

    /// <summary>
    /// Builds a safe timestamped fallback path under <paramref name="baseDirectory"/>\record\.
    /// </summary>
    public static string BuildFallbackPath(
        string baseDirectory,
        string? portName,
        bool wantRaw,
        bool wantText,
        bool wantDisplay,
        DateTime? timestamp = null)
    {
        var safePort = string.IsNullOrWhiteSpace(portName) ? "session" : portName.Trim().Replace(' ', '_');
        foreach (var bad in Path.GetInvalidFileNameChars())
        {
            safePort = safePort.Replace(bad, '_');
        }

        var stamp = (timestamp ?? DateTime.Now).ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var ext = PickSuggestedExtension(wantRaw, wantText, wantDisplay);
        return Path.Combine(baseDirectory, "record", $"{safePort}_{stamp}.{ext}");
    }
}
