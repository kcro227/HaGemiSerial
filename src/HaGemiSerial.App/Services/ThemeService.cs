using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Transports.Win32;

namespace HaGemiSerial.App.Services;

public static class ThemeService
{
    public static readonly IReadOnlyDictionary<string, (string Accent, string Hover, string Focus)> AccentPresets =
        new Dictionary<string, (string, string, string)>
        {
            ["TechBlue"] = ("#0E639C", "#1177BB", "#007ACC"),      // Classic VS Code Dark+ Blue
            ["CyanTeal"] = ("#1F8A7C", "#27A393", "#2BB8A6"),      // Eye-care Teal
            ["AmberWarm"] = ("#C27D2C", "#D98E34", "#E89B3C"),     // Warm Amber
            ["AuroraViolet"] = ("#744DA9", "#875EC2", "#9B6BFF"),  // Aurora Violet
        };

    public static event EventHandler? ThemeUpdated;

    public static (Color Accent, Color Hover, Color Focus) ResolveAccentTriplet(AppSettings settings)
    {
        if (AccentPresets.TryGetValue(settings.AccentPreset, out var p))
        {
            return (Color.Parse(p.Accent), Color.Parse(p.Hover), Color.Parse(p.Focus));
        }

        var custom = TryParseColor(settings.CustomAccentHex, Color.Parse("#0E639C"));
        var hover = Color.FromArgb(255,
            (byte)Math.Min(255, custom.R + 18),
            (byte)Math.Min(255, custom.G + 18),
            (byte)Math.Min(255, custom.B + 18));
        return (custom, hover, hover);
    }

    public static void ApplyTheme(AppSettings settings, Window? mainWindow = null)
    {
        if (Application.Current is null)
        {
            return;
        }

        Application.Current.RequestedThemeVariant = settings.IsDarkTheme
            ? ThemeVariant.Dark
            : ThemeVariant.Light;

        var res = Application.Current.Resources;
        var (accent, accentHover, focus) = ResolveAccentTriplet(settings);
        var accentSoft = Color.FromArgb(44, focus.R, focus.G, focus.B);

        var isTranslucent = settings.BackdropMode != AppBackdropMode.Solid;
        var deepAlpha = isTranslucent ? (byte)228 : (byte)255;
        var chromeAlpha = isTranslucent ? (byte)236 : (byte)255;

        if (settings.IsDarkTheme)
        {
            // Exact VS Code Dark+ / FeiyuSerial layered card-on-deep-canvas tokens
            SetBrush(res, "Brush.BgDeep", Color.FromArgb(deepAlpha, 0x18, 0x18, 0x18));       // --bg-deep
            SetBrush(res, "Brush.BgApp", Color.FromArgb(deepAlpha, 0x18, 0x18, 0x18));        // canvas
            SetBrush(res, "Brush.BgTitlebar", Color.FromArgb(chromeAlpha, 0x3C, 0x3C, 0x3C)); // --bg-titlebar
            SetBrush(res, "Brush.BgActivity", Color.FromArgb(chromeAlpha, 0x33, 0x33, 0x33)); // --bg-activity
            SetBrush(res, "Brush.BgSidebar", Color.Parse("#252526"));                         // --bg-sidebar
            SetBrush(res, "Brush.BgPanel", Color.Parse("#252526"));
            SetBrush(res, "Brush.BgPanelElevated", Color.Parse("#2D2D30"));                   // --bg-card
            SetBrush(res, "Brush.BgEditor", Color.Parse("#1E1E1E"));                          // --bg-editor
            SetBrush(res, "Brush.BgTerminal", Color.Parse("#1E1E1E"));
            SetBrush(res, "Brush.BgStatus", Color.Parse("#181818"));                          // --bg-status
            SetBrush(res, "Brush.BgCardDark", Color.Parse("#181818"));
            SetBrush(res, "Brush.BgInput", Color.Parse("#3C3C3C"));                           // --bg-input
            SetBrush(res, "Brush.BgHover", Color.Parse("#2A2D2E"));                           // --bg-hover
            SetBrush(res, "Brush.BgActiveRow", Color.Parse("#37373D"));                       // --bg-active
            SetBrush(res, "Brush.OverlayChip", Color.FromArgb(56, 0, 0, 0));                  // --ov-1
            SetBrush(res, "Brush.BorderSubtle", Color.Parse("#2D2D2D"));                      // --border
            SetBrush(res, "Brush.BorderStrong", Color.Parse("#454545"));                      // --border-strong
            SetBrush(res, "Brush.FrameTop", Color.Parse("#4A4A4A"));
            SetBrush(res, "Brush.FrameLeft", Color.Parse("#414141"));
            SetBrush(res, "Brush.FrameRight", Color.Parse("#282828"));
            SetBrush(res, "Brush.FrameBottom", Color.Parse("#282828"));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#E7E7E7"));                       // --fg-bright
            SetBrush(res, "Brush.TextNormal", Color.Parse("#CCCCCC"));                        // --fg
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#BBBBBB"));                     // --fg-head
            SetBrush(res, "Brush.TextMuted", Color.Parse("#8F8F8F"));                         // --fg-dim
        }
        else
        {
            // Exact FeiyuSerial Light Theme tokens (styles.css lines 1821-1856)
            SetBrush(res, "Brush.BgDeep", Color.FromArgb(deepAlpha, 0xF8, 0xF8, 0xF8));
            SetBrush(res, "Brush.BgApp", Color.FromArgb(deepAlpha, 0xF8, 0xF8, 0xF8));
            SetBrush(res, "Brush.BgTitlebar", Color.FromArgb(chromeAlpha, 0xDC, 0xDC, 0xDC));
            SetBrush(res, "Brush.BgActivity", Color.FromArgb(chromeAlpha, 0xE8, 0xE8, 0xE8));
            SetBrush(res, "Brush.BgSidebar", Color.Parse("#F3F3F3"));
            SetBrush(res, "Brush.BgPanel", Color.Parse("#F3F3F3"));
            SetBrush(res, "Brush.BgPanelElevated", Color.Parse("#FFFFFF"));
            SetBrush(res, "Brush.BgEditor", Color.Parse("#FFFFFF"));
            SetBrush(res, "Brush.BgTerminal", Color.Parse("#FFFFFF"));
            SetBrush(res, "Brush.BgStatus", Color.Parse("#E8E8E8"));
            SetBrush(res, "Brush.BgCardDark", Color.Parse("#F8F8F8"));
            SetBrush(res, "Brush.BgInput", Color.Parse("#FFFFFF"));
            SetBrush(res, "Brush.BgHover", Color.Parse("#E8E8E8"));
            SetBrush(res, "Brush.BgActiveRow", Color.Parse("#D6EBFF"));
            SetBrush(res, "Brush.OverlayChip", Color.FromArgb(14, 0, 0, 0));
            SetBrush(res, "Brush.BorderSubtle", Color.Parse("#E0E0E0"));
            SetBrush(res, "Brush.BorderStrong", Color.Parse("#C4C4C4"));
            SetBrush(res, "Brush.FrameTop", Color.Parse("#C6C6C6"));
            SetBrush(res, "Brush.FrameLeft", Color.Parse("#D0D0D0"));
            SetBrush(res, "Brush.FrameRight", Color.Parse("#DFDFDF"));
            SetBrush(res, "Brush.FrameBottom", Color.Parse("#D0D0D0"));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#1F1F1F"));
            SetBrush(res, "Brush.TextNormal", Color.Parse("#3B3B3B"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#4A4A4A"));
            SetBrush(res, "Brush.TextMuted", Color.Parse("#5C5C5C"));
        }

        SetBrush(res, "Brush.Accent", accent);
        SetBrush(res, "Brush.AccentSoft", accentSoft);
        SetBrush(res, "Brush.AccentHover", accentHover);
        SetBrush(res, "Brush.Focus", focus);
        res["SystemAccentColor"] = focus;

        if (!string.IsNullOrWhiteSpace(settings.UiFontFamily))
        {
            res["Font.Ui"] = new FontFamily(settings.UiFontFamily);
        }

        if (!string.IsNullOrWhiteSpace(settings.TerminalFontFamily))
        {
            res["Font.Terminal"] = new FontFamily(settings.TerminalFontFamily);
        }

        if (mainWindow is not null)
        {
            ApplyBackdrop(mainWindow, settings);
        }

        ThemeUpdated?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyBackdrop(Window window, AppSettings settings)
    {
        if (settings.BackdropMode == AppBackdropMode.Solid)
        {
            window.TransparencyLevelHint = [WindowTransparencyLevel.None];
            window.Background = new SolidColorBrush(settings.IsDarkTheme ? Color.Parse("#181818") : Color.Parse("#ECEFF3"));
            return;
        }

        if (settings.BackdropMode == AppBackdropMode.Mica && Win32TransportModule.SupportsNativeMica)
        {
            window.TransparencyLevelHint = [WindowTransparencyLevel.Mica, WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None];
        }
        else
        {
            window.TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None];
        }

        window.Background = Brushes.Transparent;
    }

    public static Color TryParseColor(string? hex, Color fallback)
    {
        if (!string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex.Trim(), out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static void SetBrush(IResourceDictionary res, string key, Color color)
    {
        res[key] = new SolidColorBrush(color);
    }
}
