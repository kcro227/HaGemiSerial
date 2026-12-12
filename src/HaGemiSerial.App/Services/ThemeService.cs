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
            ["iOSBlue"] = ("#0A84FF", "#3399FF", "#0A84FF"),       // Apple iOS System Blue
            ["CyanTeal"] = ("#1F8A7C", "#27A393", "#2BB8A6"),      // Eye-care Teal
            ["AmberWarm"] = ("#C27D2C", "#D98E34", "#E89B3C"),     // Warm Amber
            ["AuroraViolet"] = ("#7C5CFF", "#9277FF", "#A78BFA"),  // Aurora Violet
            ["NordicBlue"] = ("#5E81AC", "#6F94C2", "#88C0D0"),    // Nordic Glacier Blue
            ["RoseQuartz"] = ("#E85D75", "#F07489", "#E85D75"),    // Rose Quartz
        };

    public sealed record ThemePresetDefinition(
        string Name,
        string Tagline,
        bool IsDark,
        string AccentPreset,
        AppBackdropMode BackdropMode,
        double PanelGlassOpacity,
        string PreviewBgHex,
        string PreviewSidebarHex,
        string PreviewAccentHex,
        string? DeepOverrideHex = null,
        string? SidebarOverrideHex = null,
        string? EditorOverrideHex = null,
        string? TitlebarOverrideHex = null,
        string? CardOverrideHex = null);

    public static readonly IReadOnlyList<ThemePresetDefinition> ThemePresets =
    [
        new("VS Code Dark+", "经典深色", true, "TechBlue", AppBackdropMode.Solid, 0.94,
            "#1E1E1E", "#252526", "#0E639C"),
        new("VS Code Light+", "经典浅色", false, "TechBlue", AppBackdropMode.Solid, 0.96,
            "#FFFFFF", "#F3F3F3", "#007ACC"),
        new("iOS Liquid Glass (Dark)", "iPhone 深色毛玻璃", true, "iOSBlue", AppBackdropMode.Acrylic, 0.78,
            "#151922", "#1C212D", "#0A84FF",
            DeepOverrideHex: "#10131A", SidebarOverrideHex: "#1B202C", EditorOverrideHex: "#141821",
            TitlebarOverrideHex: "#1F2533", CardOverrideHex: "#202635"),
        new("iOS Liquid Glass (Light)", "iPhone 浅色毛玻璃", false, "iOSBlue", AppBackdropMode.Acrylic, 0.80,
            "#F6F8FC", "#EDF1F8", "#007AFF",
            DeepOverrideHex: "#EAEFF7", SidebarOverrideHex: "#F4F7FC", EditorOverrideHex: "#FAFBFD",
            TitlebarOverrideHex: "#E3E9F4", CardOverrideHex: "#FFFFFF"),
        new("Ocean Glass", "深海翡翠毛玻璃", true, "CyanTeal", AppBackdropMode.Acrylic, 0.80,
            "#111D21", "#16262C", "#2BB8A6",
            DeepOverrideHex: "#0D171B", SidebarOverrideHex: "#14242A", EditorOverrideHex: "#101C20",
            TitlebarOverrideHex: "#192D34", CardOverrideHex: "#172A31"),
        new("Midnight Acrylic", "午夜极光毛玻璃", true, "AuroraViolet", AppBackdropMode.Acrylic, 0.79,
            "#161322", "#1E1A2E", "#9B6BFF",
            DeepOverrideHex: "#110E1B", SidebarOverrideHex: "#1C182B", EditorOverrideHex: "#151221",
            TitlebarOverrideHex: "#231E36", CardOverrideHex: "#211C33"),
        new("Nordic Frost", "北欧冰川毛玻璃", true, "NordicBlue", AppBackdropMode.Acrylic, 0.82,
            "#242933", "#2E3440", "#88C0D0",
            DeepOverrideHex: "#1E222B", SidebarOverrideHex: "#2B303B", EditorOverrideHex: "#232832",
            TitlebarOverrideHex: "#323846", CardOverrideHex: "#2E3440"),
        new("Rose Quartz Glass", "浅色玫瑰毛玻璃", false, "RoseQuartz", AppBackdropMode.Acrylic, 0.82,
            "#FCF6F7", "#F7ECEF", "#E85D75",
            DeepOverrideHex: "#F5E7EB", SidebarOverrideHex: "#FAF0F3", EditorOverrideHex: "#FFFDFD",
            TitlebarOverrideHex: "#F1DFE5", CardOverrideHex: "#FFFFFF"),
    ];

    public static readonly string[] ThemePresetNames = [.. ThemePresets.Select(p => p.Name)];

    public static ThemePresetDefinition? FindThemePreset(string? name) =>
        ThemePresets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public static event EventHandler? ThemeUpdated;

    public static (Color Accent, Color Hover, Color Focus) ResolveAccentTriplet(AppSettings settings)
    {
        if (string.Equals(settings.AccentPreset, "TechBlue", StringComparison.Ordinal) && !settings.IsDarkTheme)
        {
            return (Color.Parse("#007ACC"), Color.Parse("#0062A3"), Color.Parse("#0090F1"));
        }

        if (string.Equals(settings.AccentPreset, "iOSBlue", StringComparison.Ordinal) && !settings.IsDarkTheme)
        {
            return (Color.Parse("#007AFF"), Color.Parse("#0062CC"), Color.Parse("#007AFF"));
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
        var preset = FindThemePreset(settings.ThemePreset);

        var hasBgImage = !string.IsNullOrWhiteSpace(settings.BackgroundImagePath)
                         && File.Exists(settings.BackgroundImagePath);
        var isTranslucent = settings.BackdropMode != AppBackdropMode.Solid;
        var glassAlpha = hasBgImage
            ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity, 0.35, 1.0) * 255)
            : (isTranslucent ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity, 0.68, 0.96) * 255) : (byte)255);
        var deepAlpha = hasBgImage
            ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity * 0.78, 0.20, 1.0) * 255)
            : (isTranslucent ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity * 0.76, 0.54, 0.90) * 255) : (byte)255);
        var chromeAlpha = hasBgImage
            ? glassAlpha
            : (isTranslucent ? (byte)Math.Round(Math.Clamp(settings.PanelGlassOpacity * 0.86, 0.64, 0.94) * 255) : (byte)255);

        static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

        if (settings.IsDarkTheme)
        {
            var cDeep = TryParseColor(preset?.DeepOverrideHex, Color.Parse("#181818"));
            var cSidebar = TryParseColor(preset?.SidebarOverrideHex, Color.Parse("#252526"));
            var cEditor = TryParseColor(preset?.EditorOverrideHex, Color.Parse("#1E1E1E"));
            var cTitlebar = TryParseColor(preset?.TitlebarOverrideHex, Color.Parse("#3C3C3C"));
            var cCard = TryParseColor(preset?.CardOverrideHex, Color.Parse("#181818"));
            var cActivity = preset?.TitlebarOverrideHex is not null ? cSidebar : Color.Parse("#333333");
            var cElevated = preset?.CardOverrideHex is not null ? cTitlebar : Color.Parse("#2D2D30");

            SetBrush(res, "Brush.BgCanvasBase", cDeep);
            SetBrush(res, "Brush.BgDeep", WithAlpha(cDeep, deepAlpha));
            SetBrush(res, "Brush.BgApp", WithAlpha(cDeep, deepAlpha));
            SetBrush(res, "Brush.BgTitlebar", WithAlpha(cTitlebar, chromeAlpha));
            SetBrush(res, "Brush.BgActivity", WithAlpha(cActivity, chromeAlpha));
            SetBrush(res, "Brush.BgSidebar", WithAlpha(cSidebar, glassAlpha));
            SetBrush(res, "Brush.BgPanel", WithAlpha(cSidebar, glassAlpha));
            SetBrush(res, "Brush.BgPanelElevated", WithAlpha(cElevated, isTranslucent ? (byte)238 : glassAlpha));
            SetBrush(res, "Brush.BgEditor", WithAlpha(cEditor, glassAlpha));
            SetBrush(res, "Brush.BgTerminal", WithAlpha(cEditor, glassAlpha));
            SetBrush(res, "Brush.BgStatus", WithAlpha(cDeep, chromeAlpha));
            SetBrush(res, "Brush.BgCardDark", WithAlpha(cCard, glassAlpha));
            SetBrush(res, "Brush.BgInput", isTranslucent ? Color.FromArgb(196, 0x3A, 0x3F, 0x4B) : Color.Parse("#3C3C3C"));
            SetBrush(res, "Brush.BgHover", Color.FromArgb(30, 255, 255, 255));
            SetBrush(res, "Brush.BgActiveRow", Color.FromArgb(52, focus.R, focus.G, focus.B));
            SetBrush(res, "Brush.OverlayChip", Color.FromArgb(56, 0, 0, 0));
            SetBrush(res, "Brush.OverlayChip2", Color.FromArgb(64, 0, 0, 0));
            SetBrush(res, "Brush.Hover", Color.FromArgb(18, 255, 255, 255));
            SetBrush(res, "Brush.HoverStrong", Color.FromArgb(28, 255, 255, 255));
            SetBrush(res, "Brush.BorderSubtle", isTranslucent ? Color.FromArgb(38, 255, 255, 255) : Color.Parse("#2D2D2D"));
            SetBrush(res, "Brush.BorderStrong", isTranslucent ? Color.FromArgb(64, 255, 255, 255) : Color.Parse("#454545"));
            SetBrush(res, "Brush.GlassRim", isTranslucent ? Color.FromArgb(42, 255, 255, 255) : Color.Parse("#2D2D2D"));
            SetBrush(res, "Brush.FrameTop", Color.Parse("#4A4A4A"));
            SetBrush(res, "Brush.FrameLeft", Color.Parse("#414141"));
            SetBrush(res, "Brush.FrameRight", Color.Parse("#282828"));
            SetBrush(res, "Brush.FrameBottom", Color.Parse("#282828"));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#F0F2F5"));
            SetBrush(res, "Brush.TextNormal", Color.Parse("#D0D4DC"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#B8BEC8"));
            SetBrush(res, "Brush.TextMuted", Color.Parse("#8E96A4"));
            SetBrush(res, "TextControlForeground", Color.Parse("#F0F2F5"));
            SetBrush(res, "TextControlForegroundPointerOver", Color.Parse("#FFFFFF"));
            SetBrush(res, "TextControlForegroundFocused", Color.Parse("#FFFFFF"));
            SetBrush(res, "ComboBoxForeground", Color.Parse("#F0F2F5"));
            SetBrush(res, "CheckBoxForeground", Color.Parse("#D0D4DC"));
            res["Shadow.Sidebar"] = isTranslucent
                ? BoxShadows.Parse("0 12 32 0 #52000000")
                : BoxShadows.Parse("0 8 24 0 #38000000");
        }
        else
        {
            var cDeep = TryParseColor(preset?.DeepOverrideHex, Color.Parse("#F8F8F8"));
            var cSidebar = TryParseColor(preset?.SidebarOverrideHex, Color.Parse("#F3F3F3"));
            var cEditor = TryParseColor(preset?.EditorOverrideHex, Color.Parse("#FFFFFF"));
            var cTitlebar = TryParseColor(preset?.TitlebarOverrideHex, Color.Parse("#DCDCDC"));
            var cCard = TryParseColor(preset?.CardOverrideHex, Color.Parse("#F8F8F8"));
            var cActivity = preset?.TitlebarOverrideHex is not null ? cTitlebar : Color.Parse("#E8E8E8");

            SetBrush(res, "Brush.BgCanvasBase", cDeep);
            SetBrush(res, "Brush.BgDeep", WithAlpha(cDeep, deepAlpha));
            SetBrush(res, "Brush.BgApp", WithAlpha(cDeep, deepAlpha));
            SetBrush(res, "Brush.BgTitlebar", WithAlpha(cTitlebar, chromeAlpha));
            SetBrush(res, "Brush.BgActivity", WithAlpha(cActivity, chromeAlpha));
            SetBrush(res, "Brush.BgSidebar", WithAlpha(cSidebar, glassAlpha));
            SetBrush(res, "Brush.BgPanel", WithAlpha(cSidebar, glassAlpha));
            SetBrush(res, "Brush.BgPanelElevated", WithAlpha(Color.Parse("#FFFFFF"), isTranslucent ? (byte)238 : glassAlpha));
            SetBrush(res, "Brush.BgEditor", WithAlpha(cEditor, glassAlpha));
            SetBrush(res, "Brush.BgTerminal", WithAlpha(cEditor, glassAlpha));
            SetBrush(res, "Brush.BgStatus", WithAlpha(cActivity, chromeAlpha));
            SetBrush(res, "Brush.BgCardDark", WithAlpha(cCard, glassAlpha));
            SetBrush(res, "Brush.BgInput", isTranslucent ? Color.FromArgb(220, 255, 255, 255) : Color.Parse("#FFFFFF"));
            SetBrush(res, "Brush.BgHover", Color.FromArgb(18, 0, 0, 0));
            SetBrush(res, "Brush.BgActiveRow", Color.FromArgb(36, focus.R, focus.G, focus.B));
            SetBrush(res, "Brush.OverlayChip", Color.FromArgb(13, 0, 0, 0));
            SetBrush(res, "Brush.OverlayChip2", Color.FromArgb(18, 0, 0, 0));
            SetBrush(res, "Brush.Hover", Color.FromArgb(13, 0, 0, 0));
            SetBrush(res, "Brush.HoverStrong", Color.FromArgb(23, 0, 0, 0));
            SetBrush(res, "Brush.BorderSubtle", isTranslucent ? Color.FromArgb(28, 0, 0, 0) : Color.Parse("#E0E0E0"));
            SetBrush(res, "Brush.BorderStrong", isTranslucent ? Color.FromArgb(52, 0, 0, 0) : Color.Parse("#C4C4C4"));
            SetBrush(res, "Brush.GlassRim", isTranslucent ? Color.FromArgb(190, 255, 255, 255) : Color.Parse("#E0E0E0"));
            SetBrush(res, "Brush.FrameTop", Color.Parse("#C6C6C6"));
            SetBrush(res, "Brush.FrameLeft", Color.Parse("#D0D0D0"));
            SetBrush(res, "Brush.FrameRight", Color.Parse("#DFDFDF"));
            SetBrush(res, "Brush.FrameBottom", Color.Parse("#D0D0D0"));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#1B1F24"));
            SetBrush(res, "Brush.TextNormal", Color.Parse("#2B3038"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#424A54"));
            SetBrush(res, "Brush.TextMuted", Color.Parse("#59636E"));
            SetBrush(res, "TextControlForeground", Color.Parse("#1B1F24"));
            SetBrush(res, "TextControlForegroundPointerOver", Color.Parse("#1B1F24"));
            SetBrush(res, "TextControlForegroundFocused", Color.Parse("#1B1F24"));
            SetBrush(res, "ComboBoxForeground", Color.Parse("#1B1F24"));
            SetBrush(res, "CheckBoxForeground", Color.Parse("#1B1F24"));
            res["Shadow.Sidebar"] = isTranslucent
                ? BoxShadows.Parse("0 12 32 0 #1A000000")
                : BoxShadows.Parse("0 8 24 0 #0D000000");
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
            window.TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.None];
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
