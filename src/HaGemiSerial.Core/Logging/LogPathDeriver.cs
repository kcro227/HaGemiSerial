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
}
