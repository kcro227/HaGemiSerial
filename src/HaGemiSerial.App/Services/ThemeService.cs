using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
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
        new("VS Code Dark+ Glass", "VS Code 深色毛玻璃", true, "TechBlue", AppBackdropMode.Acrylic, 0.80,
            "#1E1E1E", "#252526", "#0E639C",
            DeepOverrideHex: "#181818", SidebarOverrideHex: "#252526", EditorOverrideHex: "#1E1E1E",
            TitlebarOverrideHex: "#323233", CardOverrideHex: "#1E1E1E"),
        new("VS Code Light+ Glass", "VS Code 浅色毛玻璃", false, "TechBlue", AppBackdropMode.Acrylic, 0.82,
            "#FFFFFF", "#F3F3F3", "#007ACC",
            DeepOverrideHex: "#F3F3F3", SidebarOverrideHex: "#F5F5F5", EditorOverrideHex: "#FFFFFF",
            TitlebarOverrideHex: "#E4E4E4", CardOverrideHex: "#FFFFFF"),
    ];

    public static readonly string[] ThemePresetNames = [.. ThemePresets.Select(p => p.Name)];

    public static ThemePresetDefinition FromCustomTheme(CustomThemeDefinition custom) =>
        new(
            Name: custom.Name,
            Tagline: "自定义主题",
            IsDark: custom.IsDark,
            AccentPreset: "Custom",
            BackdropMode: custom.BackdropMode,
            PanelGlassOpacity: Math.Clamp(custom.PanelGlassOpacity, 0.05, 1.0),
            PreviewBgHex: string.IsNullOrWhiteSpace(custom.EditorHex) ? (custom.IsDark ? "#1E1E1E" : "#FFFFFF") : custom.EditorHex,
            PreviewSidebarHex: string.IsNullOrWhiteSpace(custom.SidebarHex) ? (custom.IsDark ? "#252526" : "#F3F3F3") : custom.SidebarHex,
            PreviewAccentHex: string.IsNullOrWhiteSpace(custom.AccentHex) ? "#0E639C" : custom.AccentHex,
            DeepOverrideHex: string.IsNullOrWhiteSpace(custom.DeepHex) ? null : custom.DeepHex,
            SidebarOverrideHex: string.IsNullOrWhiteSpace(custom.SidebarHex) ? null : custom.SidebarHex,
            EditorOverrideHex: string.IsNullOrWhiteSpace(custom.EditorHex) ? null : custom.EditorHex,
            TitlebarOverrideHex: string.IsNullOrWhiteSpace(custom.TitlebarHex) ? null : custom.TitlebarHex,
            CardOverrideHex: string.IsNullOrWhiteSpace(custom.EditorHex) ? null : custom.EditorHex);

    public static ThemePresetDefinition? FindThemePreset(string? name, IEnumerable<CustomThemeDefinition>? customThemes = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var builtIn = ThemePresets.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (builtIn is not null)
        {
            return builtIn;
        }

        var custom = customThemes?.FirstOrDefault(c => c is not null && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        return custom is not null ? FromCustomTheme(custom) : null;
    }

    public static bool IsBuiltInTheme(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && ThemePresets.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    public static FontFamily ResolveTerminalFontFamily(string? fontName)
    {
        var trimmed = fontName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)
            || trimmed.Equals("JetBrains Mono", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("JetBrains Mono (内置)", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("avares://HaGemiSerial.App/Assets/Fonts#JetBrains Mono, Cascadia Mono, Consolas, Courier New");
        }

        if (trimmed.Equals("IBM Plex Mono", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("IBM Plex Mono (内置)", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("avares://HaGemiSerial.App/Assets/Fonts#IBM Plex Mono, Cascadia Mono, Consolas, Courier New");
        }

        if (trimmed.Equals("Hack", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Hack (内置)", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("avares://HaGemiSerial.App/Assets/Fonts#Hack, Cascadia Mono, Consolas, Courier New");
        }

        if (trimmed.Equals("Fira Code", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Fira Code (内置)", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("avares://HaGemiSerial.App/Assets/Fonts#Fira Code, Cascadia Mono, Consolas, Courier New");
        }

        return new FontFamily(trimmed);
    }

    public static string ResolveEditorBackgroundHex(AppSettings settings)
    {
        var hasBgImage = !string.IsNullOrWhiteSpace(settings.BackgroundImagePath)
                         && File.Exists(settings.BackgroundImagePath);
        if (settings.BackdropMode != AppBackdropMode.Solid || hasBgImage)
        {
            // Parent Border already paints translucent Brush.BgEditor; avoid double-alpha muddiness
            return "#00000000";
        }

        if (!string.IsNullOrWhiteSpace(settings.CustomEditorHex))
        {
            return settings.CustomEditorHex;
        }

        var preset = FindThemePreset(settings.ThemePreset, settings.CustomThemes);
        if (!string.IsNullOrWhiteSpace(preset?.EditorOverrideHex))
        {
            return preset.EditorOverrideHex;
        }

        return settings.IsDarkTheme ? "#1E1E1E" : "#FFFFFF";
    }

    public static event EventHandler? ThemeUpdated;

    public static void NotifyThemeUpdated()
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ThemeUpdated?.Invoke(null, EventArgs.Empty));
            return;
        }

        ThemeUpdated?.Invoke(null, EventArgs.Empty);
    }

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

        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ApplyTheme(settings, mainWindow));
            return;
        }

        Application.Current.RequestedThemeVariant = settings.IsDarkTheme
            ? ThemeVariant.Dark
            : ThemeVariant.Light;

        var res = Application.Current.Resources;
        var (accent, accentHover, focus) = ResolveAccentTriplet(settings);
        var accentSoft = Color.FromArgb(44, focus.R, focus.G, focus.B);
        var preset = FindThemePreset(settings.ThemePreset, settings.CustomThemes);

        static string? FirstNonEmpty(string? a, string? b) =>
            !string.IsNullOrWhiteSpace(a) ? a : (!string.IsNullOrWhiteSpace(b) ? b : null);

        var deepHex = FirstNonEmpty(settings.CustomDeepHex, preset?.DeepOverrideHex);
        var sidebarHex = FirstNonEmpty(settings.CustomSidebarHex, preset?.SidebarOverrideHex);
        var editorHex = FirstNonEmpty(settings.CustomEditorHex, preset?.EditorOverrideHex);
        var titlebarHex = FirstNonEmpty(settings.CustomTitlebarHex, preset?.TitlebarOverrideHex);
        var cardHex = FirstNonEmpty(settings.CustomEditorHex, preset?.CardOverrideHex);

        var hasBgImage = !string.IsNullOrWhiteSpace(settings.BackgroundImagePath)
                         && File.Exists(settings.BackgroundImagePath);
        var isTranslucent = settings.BackdropMode != AppBackdropMode.Solid;
        var clampedGlass = Math.Clamp(settings.PanelGlassOpacity, 0.05, 1.0);
        var glassAlpha = (hasBgImage || isTranslucent)
            ? (byte)Math.Round(clampedGlass * 255)
            : (byte)255;
        var deepAlpha = (hasBgImage || isTranslucent)
            ? (byte)Math.Round(Math.Clamp(clampedGlass * 0.78, 0.04, 1.0) * 255)
            : (byte)255;
        var chromeAlpha = (hasBgImage || isTranslucent)
            ? (byte)Math.Round(Math.Clamp(clampedGlass * 0.90, 0.08, 1.0) * 255)
            : (byte)255;
        var inputAlpha = (byte)Math.Clamp(glassAlpha + 56, 130, 236);

        static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);
        static Color BlendToward(Color baseColor, Color target, double amount) => Color.FromArgb(
            255,
            (byte)Math.Clamp((int)Math.Round(baseColor.R + (target.R - baseColor.R) * amount), 0, 255),
            (byte)Math.Clamp((int)Math.Round(baseColor.G + (target.G - baseColor.G) * amount), 0, 255),
            (byte)Math.Clamp((int)Math.Round(baseColor.B + (target.B - baseColor.B) * amount), 0, 255));

        Color cDeepForBackdrop;
        if (settings.IsDarkTheme)
        {
            var cDeep = TryParseColor(deepHex, Color.Parse("#181818"));
            cDeepForBackdrop = cDeep;
            var cSidebar = TryParseColor(sidebarHex, Color.Parse("#252526"));
            var cEditor = TryParseColor(editorHex, Color.Parse("#1E1E1E"));
            var cTitlebar = TryParseColor(titlebarHex, Color.Parse("#3C3C3C"));
            var cCard = TryParseColor(cardHex, Color.Parse("#181818"));
            var cActivity = titlebarHex is not null ? cSidebar : Color.Parse("#333333");
            var cElevated = cardHex is not null ? cTitlebar : Color.Parse("#2D2D30");
            var cInput = titlebarHex is not null
                ? BlendToward(cTitlebar, Colors.White, 0.08)
                : Color.Parse("#3C3C3C");
            var cInputHover = BlendToward(cInput, Colors.White, 0.08);
            var cBorderSubtle = titlebarHex is not null
                ? BlendToward(cSidebar, Colors.White, 0.14)
                : Color.Parse("#2D2D2D");
            var cBorderStrong = titlebarHex is not null
                ? BlendToward(cTitlebar, Colors.White, 0.22)
                : Color.Parse("#454545");

            SetBrush(res, "Brush.BgCanvasBase", cDeep);
            SetBrush(res, "Brush.BgDeep", WithAlpha(cDeep, deepAlpha));
            SetBrush(res, "Brush.BgApp", WithAlpha(cDeep, deepAlpha));
            SetBrush(res, "Brush.BgTitlebar", WithAlpha(cTitlebar, chromeAlpha));
            SetBrush(res, "Brush.BgActivity", WithAlpha(cActivity, chromeAlpha));
            SetBrush(res, "Brush.BgSidebar", WithAlpha(cSidebar, glassAlpha));
            SetBrush(res, "Brush.BgPanel", WithAlpha(cSidebar, glassAlpha));
            SetBrush(res, "Brush.BgPanelElevated", WithAlpha(cElevated, isTranslucent ? (byte)242 : glassAlpha));
            SetBrush(res, "Brush.BgEditor", WithAlpha(cEditor, glassAlpha));
            SetBrush(res, "Brush.BgTerminal", WithAlpha(cEditor, glassAlpha));
            SetBrush(res, "Brush.BgStatus", WithAlpha(cDeep, chromeAlpha));
            SetBrush(res, "Brush.BgCardDark", WithAlpha(cCard, glassAlpha));
            SetBrush(res, "Brush.BgInput", (isTranslucent || hasBgImage) ? WithAlpha(cInput, inputAlpha) : cInput);
            SetBrush(res, "Brush.ButtonHover", BlendToward(cInput, Colors.White, 0.16));
            SetBrush(res, "Brush.ButtonPressed", BlendToward(cInput, focus, 0.34));
            SetBrush(res, "Brush.BgHover", Color.FromArgb(36, 255, 255, 255));
            SetBrush(res, "Brush.BgActiveRow", Color.FromArgb(52, focus.R, focus.G, focus.B));
            SetBrush(res, "Brush.OverlayChip", Color.FromArgb(56, 0, 0, 0));
            SetBrush(res, "Brush.OverlayChip2", Color.FromArgb(64, 0, 0, 0));
            SetBrush(res, "Brush.Hover", Color.FromArgb(18, 255, 255, 255));
            SetBrush(res, "Brush.HoverStrong", Color.FromArgb(28, 255, 255, 255));
            SetBrush(res, "Brush.ScrollThumb", Color.FromArgb(68, 255, 255, 255));
            SetBrush(res, "Brush.ScrollThumbHover", Color.FromArgb(128, 255, 255, 255));
            SetBrush(res, "Brush.ScrollThumbPressed", WithAlpha(focus, 215));
            SetBrush(res, "Brush.ScrollTrackHover", Color.FromArgb(16, 255, 255, 255));
            SetBrush(res, "Brush.BorderSubtle", isTranslucent ? Color.FromArgb(44, 255, 255, 255) : cBorderSubtle);
            SetBrush(res, "Brush.BorderStrong", isTranslucent ? Color.FromArgb(72, 255, 255, 255) : cBorderStrong);
            SetBrush(res, "Brush.GlassRim", isTranslucent ? Color.FromArgb(48, 255, 255, 255) : cBorderSubtle);
            SetBrush(res, "Brush.FrameTop", BlendToward(cTitlebar, Colors.White, 0.14));
            SetBrush(res, "Brush.FrameLeft", BlendToward(cDeep, Colors.White, 0.14));
            SetBrush(res, "Brush.FrameRight", BlendToward(cDeep, Colors.White, 0.08));
            SetBrush(res, "Brush.FrameBottom", BlendToward(cDeep, Colors.White, 0.08));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#F0F2F5"));
            SetBrush(res, "Brush.TextNormal", Color.Parse("#D0D4DC"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#B8BEC8"));
            SetBrush(res, "Brush.TextMuted", Color.Parse("#8E96A4"));
            SetBrush(res, "TextControlForeground", Color.Parse("#F0F2F5"));
            SetBrush(res, "TextControlForegroundPointerOver", Color.Parse("#FFFFFF"));
            SetBrush(res, "TextControlForegroundFocused", Color.Parse("#FFFFFF"));
            SetBrush(res, "TextControlBackground", (isTranslucent || hasBgImage) ? WithAlpha(cInput, inputAlpha) : cInput);
            SetBrush(res, "TextControlBackgroundPointerOver", cInputHover);
            SetBrush(res, "TextControlBackgroundFocused", cInputHover);
            SetBrush(res, "ComboBoxForeground", Color.Parse("#F0F2F5"));
            SetBrush(res, "ComboBoxDropDownBackground", cElevated);
            SetBrush(res, "MenuFlyoutPresenterBackground", cElevated);
            SetBrush(res, "CheckBoxForeground", Color.Parse("#D0D4DC"));
            res["Shadow.Sidebar"] = isTranslucent
                ? BoxShadows.Parse("0 12 32 0 #52000000")
                : BoxShadows.Parse("0 8 24 0 #38000000");
        }
        else
        {
            var cDeep = TryParseColor(deepHex, Color.Parse("#F8F8F8"));
            cDeepForBackdrop = cDeep;
            var cSidebar = TryParseColor(sidebarHex, Color.Parse("#F3F3F3"));
            var cEditor = TryParseColor(editorHex, Color.Parse("#FFFFFF"));
            var cTitlebar = TryParseColor(titlebarHex, Color.Parse("#DCDCDC"));
            var cCard = TryParseColor(cardHex, Color.Parse("#F8F8F8"));
            var cActivity = titlebarHex is not null ? cTitlebar : Color.Parse("#E8E8E8");
            var cElevated = cardHex is not null ? cCard : Color.Parse("#FFFFFF");
            var cInput = (isTranslucent || hasBgImage) ? Color.FromArgb(inputAlpha, 255, 255, 255) : Color.Parse("#FFFFFF");
            var cBorderSubtle = titlebarHex is not null
                ? BlendToward(cTitlebar, Colors.Black, 0.08)
                : Color.Parse("#E0E0E0");
            var cBorderStrong = titlebarHex is not null
                ? BlendToward(cTitlebar, Colors.Black, 0.18)
                : Color.Parse("#C4C4C4");

            SetBrush(res, "Brush.BgCanvasBase", cDeep);
            SetBrush(res, "Brush.BgDeep", WithAlpha(cDeep, deepAlpha));
            SetBrush(res, "Brush.BgApp", WithAlpha(cDeep, deepAlpha));
            SetBrush(res, "Brush.BgTitlebar", WithAlpha(cTitlebar, chromeAlpha));
            SetBrush(res, "Brush.BgActivity", WithAlpha(cActivity, chromeAlpha));
            SetBrush(res, "Brush.BgSidebar", WithAlpha(cSidebar, glassAlpha));
            SetBrush(res, "Brush.BgPanel", WithAlpha(cSidebar, glassAlpha));
            SetBrush(res, "Brush.BgPanelElevated", WithAlpha(cElevated, isTranslucent ? (byte)244 : glassAlpha));
            SetBrush(res, "Brush.BgEditor", WithAlpha(cEditor, glassAlpha));
            SetBrush(res, "Brush.BgTerminal", WithAlpha(cEditor, glassAlpha));
            SetBrush(res, "Brush.BgStatus", WithAlpha(cActivity, chromeAlpha));
            SetBrush(res, "Brush.BgCardDark", WithAlpha(cCard, glassAlpha));
            SetBrush(res, "Brush.BgInput", cInput);
            SetBrush(res, "Brush.ButtonHover", BlendToward(cInput, focus, 0.14));
            SetBrush(res, "Brush.ButtonPressed", BlendToward(cInput, focus, 0.28));
            SetBrush(res, "Brush.BgHover", Color.FromArgb(22, 0, 0, 0));
            SetBrush(res, "Brush.BgActiveRow", Color.FromArgb(36, focus.R, focus.G, focus.B));
            SetBrush(res, "Brush.OverlayChip", Color.FromArgb(13, 0, 0, 0));
            SetBrush(res, "Brush.OverlayChip2", Color.FromArgb(18, 0, 0, 0));
            SetBrush(res, "Brush.Hover", Color.FromArgb(13, 0, 0, 0));
            SetBrush(res, "Brush.HoverStrong", Color.FromArgb(23, 0, 0, 0));
            SetBrush(res, "Brush.ScrollThumb", Color.FromArgb(64, 0, 0, 0));
            SetBrush(res, "Brush.ScrollThumbHover", Color.FromArgb(120, 0, 0, 0));
            SetBrush(res, "Brush.ScrollThumbPressed", WithAlpha(focus, 210));
            SetBrush(res, "Brush.ScrollTrackHover", Color.FromArgb(14, 0, 0, 0));
            SetBrush(res, "Brush.BorderSubtle", isTranslucent ? Color.FromArgb(28, 0, 0, 0) : cBorderSubtle);
            SetBrush(res, "Brush.BorderStrong", isTranslucent ? Color.FromArgb(52, 0, 0, 0) : cBorderStrong);
            SetBrush(res, "Brush.GlassRim", isTranslucent ? Color.FromArgb(190, 255, 255, 255) : cBorderSubtle);
            SetBrush(res, "Brush.FrameTop", BlendToward(cTitlebar, Colors.Black, 0.12));
            SetBrush(res, "Brush.FrameLeft", BlendToward(cDeep, Colors.Black, 0.12));
            SetBrush(res, "Brush.FrameRight", BlendToward(cDeep, Colors.Black, 0.08));
            SetBrush(res, "Brush.FrameBottom", BlendToward(cDeep, Colors.Black, 0.12));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#1B1F24"));
            SetBrush(res, "Brush.TextNormal", Color.Parse("#2B3038"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#424A54"));
            SetBrush(res, "Brush.TextMuted", Color.Parse("#59636E"));
            SetBrush(res, "TextControlForeground", Color.Parse("#1B1F24"));
            SetBrush(res, "TextControlForegroundPointerOver", Color.Parse("#1B1F24"));
            SetBrush(res, "TextControlForegroundFocused", Color.Parse("#1B1F24"));
            SetBrush(res, "TextControlBackground", cInput);
            SetBrush(res, "TextControlBackgroundPointerOver", Color.Parse("#FFFFFF"));
            SetBrush(res, "TextControlBackgroundFocused", Color.Parse("#FFFFFF"));
            SetBrush(res, "ComboBoxForeground", Color.Parse("#1B1F24"));
            SetBrush(res, "ComboBoxDropDownBackground", cElevated);
            SetBrush(res, "MenuFlyoutPresenterBackground", cElevated);
            SetBrush(res, "CheckBoxForeground", Color.Parse("#1B1F24"));
            res["Shadow.Sidebar"] = isTranslucent
                ? BoxShadows.Parse("0 12 32 0 #1A000000")
                : BoxShadows.Parse("0 8 24 0 #0D000000");
        }

        var accentPressed = settings.IsDarkTheme
            ? BlendToward(accent, Colors.Black, 0.24)
            : BlendToward(accent, Colors.Black, 0.20);
        var caretColor = settings.IsDarkTheme
            ? BlendToward(focus, Colors.White, 0.58)
            : BlendToward(focus, Colors.Black, 0.22);
        var selectionColor = Color.FromArgb(108, focus.R, focus.G, focus.B);
        SetBrush(res, "Brush.Accent", accent);
        SetBrush(res, "Brush.AccentSoft", accentSoft);
        SetBrush(res, "Brush.AccentHover", accentHover);
        SetBrush(res, "Brush.AccentPressed", accentPressed);
        SetBrush(res, "Brush.Focus", focus);
        SetBrush(res, "Brush.Caret", caretColor);
        SetBrush(res, "Brush.Selection", selectionColor);
        res["SystemAccentColor"] = accent;
        SetBrush(res, "TextControlSelectionHighlightColor", selectionColor);
        SetBrush(res, "SliderTrackValueFill", accent);
        SetBrush(res, "SliderTrackValueFillPointerOver", accentHover);
        SetBrush(res, "SliderTrackValueFillPressed", focus);
        SetBrush(res, "SliderThumbBackground", accent);
        SetBrush(res, "SliderThumbBackgroundPointerOver", accentHover);
        SetBrush(res, "SliderThumbBackgroundPressed", focus);
        SetBrush(res, "CheckBoxCheckBackgroundFillChecked", accent);
        SetBrush(res, "CheckBoxCheckBackgroundFillCheckedPointerOver", accentHover);
        SetBrush(res, "CheckBoxCheckBackgroundStrokeChecked", accent);
        SetBrush(res, "CheckBoxCheckBackgroundStrokeCheckedPointerOver", accentHover);

        if (!string.IsNullOrWhiteSpace(settings.UiFontFamily))
        {
            res["Font.Ui"] = new FontFamily(settings.UiFontFamily);
        }

        if (!string.IsNullOrWhiteSpace(settings.TerminalFontFamily))
        {
            res["Font.Terminal"] = ResolveTerminalFontFamily(settings.TerminalFontFamily);
        }

        if (mainWindow is not null)
        {
            ApplyBackdrop(mainWindow, settings, cDeepForBackdrop);
        }

        ThemeUpdated?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyBackdrop(Window window, AppSettings settings, Color? solidDeepColor = null)
    {
        if (settings.BackdropMode == AppBackdropMode.Solid)
        {
            var preset = FindThemePreset(settings.ThemePreset, settings.CustomThemes);
            var bg = solidDeepColor ?? TryParseColor(
                !string.IsNullOrWhiteSpace(settings.CustomDeepHex) ? settings.CustomDeepHex : preset?.DeepOverrideHex,
                settings.IsDarkTheme ? Color.Parse("#181818") : Color.Parse("#F8F8F8"));
            window.TransparencyLevelHint = [WindowTransparencyLevel.None];
            window.Background = new SolidColorBrush(bg);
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
