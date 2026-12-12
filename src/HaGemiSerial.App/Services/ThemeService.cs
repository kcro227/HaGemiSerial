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

    public sealed record ThemePresetDefinition(
        string Name,
        bool IsDark,
        string AccentPreset,
        AppBackdropMode BackdropMode,
        double PanelGlassOpacity);

    public static readonly IReadOnlyList<ThemePresetDefinition> ThemePresets =
    [
        new("VS Code Dark+", true, "TechBlue", AppBackdropMode.Solid, 0.94),
        new("VS Code Light+", false, "TechBlue", AppBackdropMode.Solid, 0.96),
        new("Ocean Glass", true, "CyanTeal", AppBackdropMode.Acrylic, 0.84),
        new("Midnight Acrylic", true, "AuroraViolet", AppBackdropMode.Acrylic, 0.82),
        new("Frost Light", false, "TechBlue", AppBackdropMode.Acrylic, 0.86),
    ];

    public static readonly string[] ThemePresetNames = [.. ThemePresets.Select(p => p.Name)];

    public static ThemePresetDefinition? FindThemePreset(string? name) =>
        ThemePresets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public static event EventHandler? ThemeUpdated;

    public static (Color Accent, Color Hover, Color Focus) ResolveAccentTriplet(AppSettings settings)
    {
        if (string.Equals(settings.AccentPreset, "TechBlue", StringComparison.Ordinal) && !settings.IsDarkTheme)
        {
            // FeiyuSerial light theme tokens (styles.css lines 1838-1840)
            return (Color.Parse("#007ACC"), Color.Parse("#0062A3"), Color.Parse("#0090F1"));
        }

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

        var hasBgImage = !string.IsNullOrWhiteSpace(settings.BackgroundImagePath)
                         && File.Exists(settings.BackgroundImagePath);
        var isTranslucent = settings.BackdropMode != AppBackdropMode.Solid;
        var glassAlpha = hasBgImage
            ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity, 0.35, 1.0) * 255)
            : (isTranslucent ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity, 0.72, 0.96) * 255) : (byte)255);
        var deepAlpha = hasBgImage
            ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity * 0.78, 0.20, 1.0) * 255)
            : (isTranslucent ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity * 0.82, 0.62, 0.92) * 255) : (byte)255);
        var chromeAlpha = hasBgImage
            ? glassAlpha
            : (isTranslucent ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity * 0.90, 0.70, 0.95) * 255) : (byte)255);

        if (settings.IsDarkTheme)
        {
            // Exact VS Code Dark+ / FeiyuSerial layered card-on-deep-canvas tokens
            SetBrush(res, "Brush.BgCanvasBase", Color.Parse("#181818"));
            SetBrush(res, "Brush.BgDeep", Color.FromArgb(deepAlpha, 0x18, 0x18, 0x18));       // --bg-deep
            SetBrush(res, "Brush.BgApp", Color.FromArgb(deepAlpha, 0x18, 0x18, 0x18));        // canvas
            SetBrush(res, "Brush.BgTitlebar", Color.FromArgb(chromeAlpha, 0x3C, 0x3C, 0x3C)); // --bg-titlebar
            SetBrush(res, "Brush.BgActivity", Color.FromArgb(chromeAlpha, 0x33, 0x33, 0x33)); // --bg-activity
            SetBrush(res, "Brush.BgSidebar", Color.FromArgb(glassAlpha, 0x25, 0x25, 0x26));   // --bg-sidebar
            SetBrush(res, "Brush.BgPanel", Color.FromArgb(glassAlpha, 0x25, 0x25, 0x26));
            SetBrush(res, "Brush.BgPanelElevated", Color.FromArgb(glassAlpha, 0x2D, 0x2D, 0x30)); // --bg-card
            SetBrush(res, "Brush.BgEditor", Color.FromArgb(glassAlpha, 0x1E, 0x1E, 0x1E));    // --bg-editor
            SetBrush(res, "Brush.BgTerminal", Color.FromArgb(glassAlpha, 0x1E, 0x1E, 0x1E));
            SetBrush(res, "Brush.BgStatus", Color.FromArgb(chromeAlpha, 0x18, 0x18, 0x18));   // --bg-status
            SetBrush(res, "Brush.BgCardDark", Color.FromArgb(glassAlpha, 0x18, 0x18, 0x18));
            SetBrush(res, "Brush.BgInput", Color.Parse("#3C3C3C"));                           // --bg-input
            SetBrush(res, "Brush.BgHover", Color.Parse("#2A2D2E"));                           // --bg-hover
            SetBrush(res, "Brush.BgActiveRow", Color.Parse("#37373D"));                       // --bg-active
            SetBrush(res, "Brush.OverlayChip", Color.FromArgb(56, 0, 0, 0));                  // --ov-1 (0.22)
            SetBrush(res, "Brush.OverlayChip2", Color.FromArgb(64, 0, 0, 0));                 // --ov-2 (0.25)
            SetBrush(res, "Brush.Hover", Color.FromArgb(15, 255, 255, 255));                   // --hover
            SetBrush(res, "Brush.HoverStrong", Color.FromArgb(26, 255, 255, 255));             // --hover-strong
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
            SetBrush(res, "TextControlForeground", Color.Parse("#E7E7E7"));
            SetBrush(res, "TextControlForegroundPointerOver", Color.Parse("#FFFFFF"));
            SetBrush(res, "TextControlForegroundFocused", Color.Parse("#FFFFFF"));
            SetBrush(res, "ComboBoxForeground", Color.Parse("#E7E7E7"));
            SetBrush(res, "CheckBoxForeground", Color.Parse("#CCCCCC"));
            res["Shadow.Sidebar"] = BoxShadows.Parse("0 8 24 0 #38000000");
        }
        else
        {
            // Exact FeiyuSerial Light Theme tokens (styles.css lines 1821-1856)
            SetBrush(res, "Brush.BgCanvasBase", Color.Parse("#F8F8F8"));
            SetBrush(res, "Brush.BgDeep", Color.FromArgb(deepAlpha, 0xF8, 0xF8, 0xF8));
            SetBrush(res, "Brush.BgApp", Color.FromArgb(deepAlpha, 0xF8, 0xF8, 0xF8));
            SetBrush(res, "Brush.BgTitlebar", Color.FromArgb(chromeAlpha, 0xDC, 0xDC, 0xDC));
            SetBrush(res, "Brush.BgActivity", Color.FromArgb(chromeAlpha, 0xE8, 0xE8, 0xE8));
            SetBrush(res, "Brush.BgSidebar", Color.FromArgb(glassAlpha, 0xF3, 0xF3, 0xF3));
            SetBrush(res, "Brush.BgPanel", Color.FromArgb(glassAlpha, 0xF3, 0xF3, 0xF3));
            SetBrush(res, "Brush.BgPanelElevated", Color.FromArgb(glassAlpha, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "Brush.BgEditor", Color.FromArgb(glassAlpha, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "Brush.BgTerminal", Color.FromArgb(glassAlpha, 0xFF, 0xFF, 0xFF));
            SetBrush(res, "Brush.BgStatus", Color.FromArgb(chromeAlpha, 0xE8, 0xE8, 0xE8));
            SetBrush(res, "Brush.BgCardDark", Color.FromArgb(glassAlpha, 0xF8, 0xF8, 0xF8));
            SetBrush(res, "Brush.BgInput", Color.Parse("#FFFFFF"));
            SetBrush(res, "Brush.BgHover", Color.Parse("#E8E8E8"));
            SetBrush(res, "Brush.BgActiveRow", Color.Parse("#D6EBFF"));
            SetBrush(res, "Brush.OverlayChip", Color.FromArgb(13, 0, 0, 0));                  // --ov-1 (rgba 0,0,0,.05)
            SetBrush(res, "Brush.OverlayChip2", Color.FromArgb(18, 0, 0, 0));                 // --ov-2 (rgba 0,0,0,.07)
            SetBrush(res, "Brush.Hover", Color.FromArgb(13, 0, 0, 0));                         // --hover (light)
            SetBrush(res, "Brush.HoverStrong", Color.FromArgb(23, 0, 0, 0));                   // --hover-strong (light)
            SetBrush(res, "Brush.BorderSubtle", Color.Parse("#E0E0E0"));
            SetBrush(res, "Brush.BorderStrong", Color.Parse("#C4C4C4"));
            SetBrush(res, "Brush.FrameTop", Color.Parse("#C6C6C6"));
            SetBrush(res, "Brush.FrameLeft", Color.Parse("#D0D0D0"));
            SetBrush(res, "Brush.FrameRight", Color.Parse("#DFDFDF"));
            SetBrush(res, "Brush.FrameBottom", Color.Parse("#D0D0D0"));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#1F1F1F"));
            SetBrush(res, "Brush.TextNormal", Color.Parse("#2B2B2B"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#3D3D3D"));
            SetBrush(res, "Brush.TextMuted", Color.Parse("#595959"));
            SetBrush(res, "TextControlForeground", Color.Parse("#1F1F1F"));
            SetBrush(res, "TextControlForegroundPointerOver", Color.Parse("#1F1F1F"));
            SetBrush(res, "TextControlForegroundFocused", Color.Parse("#1F1F1F"));
            SetBrush(res, "ComboBoxForeground", Color.Parse("#1F1F1F"));
            SetBrush(res, "CheckBoxForeground", Color.Parse("#1F1F1F"));
            res["Shadow.Sidebar"] = BoxShadows.Parse("0 8 24 0 #0D000000");
        }

        SetBrush(res, "Brush.Accent", accent);
        SetBrush(res, "Brush.AccentSoft", accentSoft);
        SetBrush(res, "Brush.AccentHover", accentHover);
        SetBrush(res, "Brush.Focus", focus);
        res["SystemAccentColor"] = accent;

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
            window.Background = new SolidColorBrush(settings.IsDarkTheme ? Color.Parse("#181818") : Color.Parse("#F8F8F8"));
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
