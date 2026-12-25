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
            ["SignalBlue"] = ("#2D6AE0", "#3E7BF2", "#6AA8FF"),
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
        string? CardOverrideHex = null)
    {
        public IBrush PreviewBackgroundBrush => BackdropMode != AppBackdropMode.LiquidGlass
            ? new SolidColorBrush(TryParseColor(PreviewBgHex, Colors.Transparent))
            : new LinearGradientBrush
            {
                StartPoint = RelativePoint.TopLeft, EndPoint = RelativePoint.BottomRight,
                GradientStops =
                {
                    new GradientStop(Color.Parse(IsDark ? "#1957B1" : "#97E6FF"), 0),
                    new GradientStop(Color.Parse(IsDark ? "#32B7E5" : "#CCFAFF"), .35),
                    new GradientStop(Color.Parse(IsDark ? "#103065" : "#A5BEFF"), .41),
                    new GradientStop(Color.Parse(IsDark ? "#734ACE" : "#F6CEFF"), 1),
                },
            };
        public IBrush PreviewSidebarBrush => new SolidColorBrush(TryParseColor(PreviewSidebarHex, Colors.Transparent));
        public IBrush PreviewAccentBrush => new SolidColorBrush(TryParseColor(PreviewAccentHex, Colors.Transparent));
    }

    public static readonly IReadOnlyList<ThemePresetDefinition> ThemePresets =
    [
        new("Signal Dark", "Signal · Dark", true, "SignalBlue", AppBackdropMode.Solid, 0.94,
            "#121925", "#17202E", "#2D6AE0", "#0D131D", "#17202E", "#121925", "#161E2B", "#1A2434"),
        new("Signal Light", "Signal · Light", false, "SignalBlue", AppBackdropMode.Solid, 0.96,
            "#FFFFFF", "#F6F8FB", "#2563D9", "#EAF0F6", "#F6F8FB", "#FFFFFF", "#F1F4F9", "#FFFFFF"),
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
        new("iOS Liquid Glass Dark", "液态玻璃 · 深色", true, "iOSBlue", AppBackdropMode.LiquidGlass, 0.68,
            "#141C2B", "#192336", "#0A84FF",
            DeepOverrideHex: "#0F1624", SidebarOverrideHex: "#192336", EditorOverrideHex: "#141C2B",
            TitlebarOverrideHex: "#1E2B42", CardOverrideHex: "#162033"),
        new("iOS Liquid Glass Light", "液态玻璃 · 浅色", false, "iOSBlue", AppBackdropMode.LiquidGlass, 0.72,
            "#F8FBFF", "#EEF4FC", "#007AFF",
            DeepOverrideHex: "#E8F0FC", SidebarOverrideHex: "#F2F7FF", EditorOverrideHex: "#F8FBFF",
            TitlebarOverrideHex: "#E4EEFC", CardOverrideHex: "#F5F9FF"),
    ];

    public static string? FindCounterpartPresetName(string? name, bool wantDark)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (string.Equals(name, "Signal Dark", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Signal Light", StringComparison.OrdinalIgnoreCase))
        {
            return wantDark ? "Signal Dark" : "Signal Light";
        }

        if (string.Equals(name, "VS Code Dark+", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "VS Code Light+", StringComparison.OrdinalIgnoreCase))
        {
            return wantDark ? "VS Code Dark+" : "VS Code Light+";
        }

        if (string.Equals(name, "VS Code Dark+ Glass", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "VS Code Light+ Glass", StringComparison.OrdinalIgnoreCase))
        {
            return wantDark ? "VS Code Dark+ Glass" : "VS Code Light+ Glass";
        }

        if (string.Equals(name, "iOS Liquid Glass Dark", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "iOS Liquid Glass Light", StringComparison.OrdinalIgnoreCase))
        {
            return wantDark ? "iOS Liquid Glass Dark" : "iOS Liquid Glass Light";
        }

        return null;
    }

    public static bool IsLightColor(Color c) =>
        (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0 >= 0.55;

    public static bool IsDarkColor(Color c) =>
        (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0 <= 0.45;

    public static bool MatchesPolarity(string? hex, bool isDark)
    {
        if (string.IsNullOrWhiteSpace(hex) || !Color.TryParse(hex.Trim(), out var parsed))
        {
            return false;
        }

        return isDark ? !IsLightColor(parsed) : !IsDarkColor(parsed);
    }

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
            return new FontFamily("avares://HaGemiSerial.App/Assets/Fonts/JetBrainsMono#JetBrains Mono, Cascadia Mono, Consolas, Courier New");
        }

        if (trimmed.Equals("IBM Plex Mono", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("IBM Plex Mono (内置)", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("avares://HaGemiSerial.App/Assets/Fonts/IBMPlexMono#IBM Plex Mono, Cascadia Mono, Consolas, Courier New");
        }

        if (trimmed.Equals("Hack", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Hack (内置)", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("avares://HaGemiSerial.App/Assets/Fonts/Hack#Hack, Cascadia Mono, Consolas, Courier New");
        }

        if (trimmed.Equals("Fira Code", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Fira Code (内置)", StringComparison.OrdinalIgnoreCase))
        {
            return new FontFamily("avares://HaGemiSerial.App/Assets/Fonts/FiraCode#Fira Code, Cascadia Mono, Consolas, Courier New");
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

        if (!string.IsNullOrWhiteSpace(settings.CustomEditorHex)
            && MatchesPolarity(settings.CustomEditorHex, settings.IsDarkTheme))
        {
            return settings.CustomEditorHex;
        }

        var preset = FindThemePreset(settings.ThemePreset, settings.CustomThemes);
        if (!string.IsNullOrWhiteSpace(preset?.EditorOverrideHex)
            && MatchesPolarity(preset.EditorOverrideHex, settings.IsDarkTheme))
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
        if (string.Equals(settings.AccentPreset, "SignalBlue", StringComparison.Ordinal) && !settings.IsDarkTheme)
        {
            return (Color.Parse("#2563D9"), Color.Parse("#1D52BA"), Color.Parse("#2563D9"));
        }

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

        var targetVariant = settings.IsDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        if (Application.Current.RequestedThemeVariant != targetVariant)
        {
            Application.Current.RequestedThemeVariant = targetVariant;
        }

        var res = Application.Current.Resources;
        var (accent, accentHover, focus) = ResolveAccentTriplet(settings);
        if (!settings.IsDarkTheme && settings.AccentPreset == "SignalBlue") focus = accent;
        var darkTheme = settings.IsDarkTheme;
        SetBrush(res, "Brush.Receive", Color.Parse(darkTheme ? "#45D9B5" : "#006B52"));
        SetBrush(res, "Brush.Transmit", Color.Parse(darkTheme ? "#7CB6FF" : "#1A5EC4"));
        SetBrush(res, "Brush.Failure", Color.Parse(darkTheme ? "#F87171" : "#C42B3A"));
        SetBrush(res, "Brush.FailureSoft", darkTheme ? Color.FromArgb(34, 248, 113, 113) : Color.FromArgb(26, 196, 43, 58));
        SetBrush(res, "Brush.FailureBorder", darkTheme ? Color.FromArgb(92, 248, 113, 113) : Color.FromArgb(84, 196, 43, 58));
        SetBrush(res, "Brush.FailureHover", darkTheme ? Color.FromArgb(52, 248, 113, 113) : Color.FromArgb(42, 196, 43, 58));
        SetBrush(res, "Brush.Success", Color.Parse(darkTheme ? "#3FD48F" : "#12805C"));
        SetBrush(res, "Brush.SuccessSoft", darkTheme ? Color.FromArgb(31, 63, 212, 143) : Color.FromArgb(26, 18, 128, 92));
        SetBrush(res, "Brush.SuccessBorder", darkTheme ? Color.FromArgb(89, 63, 212, 143) : Color.FromArgb(77, 18, 128, 92));
        SetBrush(res, "Brush.SuccessHover", darkTheme ? Color.FromArgb(46, 63, 212, 143) : Color.FromArgb(40, 18, 128, 92));
        SetBrush(res, "Brush.Warning", Color.Parse(darkTheme ? "#F0B429" : "#B4690E"));
        SetBrush(res, "Brush.WarningSoft", darkTheme ? Color.FromArgb(34, 240, 180, 41) : Color.FromArgb(31, 180, 105, 14));
        SetBrush(res, "Brush.WarningBorder", darkTheme ? Color.FromArgb(92, 240, 180, 41) : Color.FromArgb(85, 180, 105, 14));
        SetBrush(res, "Brush.WarningHover", darkTheme ? Color.FromArgb(52, 240, 180, 41) : Color.FromArgb(46, 180, 105, 14));
        SetBrush(res, "Brush.StatusIdle", Color.Parse(darkTheme ? "#6E7B8F" : "#94A3B8"));
        SetBrush(res, "Brush.Danger", Color.Parse(darkTheme ? "#D63E4B" : "#C92A37"));
        SetBrush(res, "Brush.DangerHover", Color.Parse(darkTheme ? "#E64B58" : "#DC3644"));
        SetBrush(res, "Brush.DangerPressed", Color.Parse(darkTheme ? "#B02C38" : "#A61E2A"));
        SetBrush(res, "Brush.DangerBorder", Color.Parse(darkTheme ? "#F06874" : "#E04A57"));
        SetBrush(res, "Brush.Positive", Color.Parse(darkTheme ? "#1D8F5A" : "#16804F"));
        SetBrush(res, "Brush.PositiveHover", Color.Parse(darkTheme ? "#24A86B" : "#1C965E"));
        SetBrush(res, "Brush.PositivePressed", Color.Parse(darkTheme ? "#157045" : "#11663E"));
        SetBrush(res, "Brush.PositiveBorder", Color.Parse(darkTheme ? "#3EC484" : "#2EA870"));
        SetBrush(res, "Brush.SurfaceInset", darkTheme ? Color.FromArgb(38, 6, 11, 18) : Color.FromArgb(14, 15, 23, 42));
        SetBrush(res, "Brush.ModalBackdrop", darkTheme ? Color.FromArgb(107, 5, 9, 18) : Color.FromArgb(61, 15, 23, 42));
        var accentSoft = Color.FromArgb(darkTheme ? (byte)42 : (byte)28, focus.R, focus.G, focus.B);
        var preset = FindThemePreset(settings.ThemePreset, settings.CustomThemes);

        string? ResolveSurfaceHex(string? customHex, string? presetHex)
        {
            if (!string.IsNullOrWhiteSpace(customHex) && MatchesPolarity(customHex, settings.IsDarkTheme))
            {
                return customHex;
            }

            if (!string.IsNullOrWhiteSpace(presetHex) && MatchesPolarity(presetHex, settings.IsDarkTheme))
            {
                return presetHex;
            }

            return null;
        }

        var deepHex = ResolveSurfaceHex(settings.CustomDeepHex, preset?.DeepOverrideHex);
        var sidebarHex = ResolveSurfaceHex(settings.CustomSidebarHex, preset?.SidebarOverrideHex);
        var editorHex = ResolveSurfaceHex(settings.CustomEditorHex, preset?.EditorOverrideHex);
        var titlebarHex = ResolveSurfaceHex(settings.CustomTitlebarHex, preset?.TitlebarOverrideHex);
        var cardHex = ResolveSurfaceHex(settings.CustomEditorHex, preset?.CardOverrideHex);

        var hasBgImage = !string.IsNullOrWhiteSpace(settings.BackgroundImagePath)
                         && File.Exists(settings.BackgroundImagePath);
        var isTranslucent = settings.BackdropMode != AppBackdropMode.Solid;
        var isLiquidGlass = settings.BackdropMode == AppBackdropMode.LiquidGlass;
        var clampedGlass = Math.Clamp(settings.PanelGlassOpacity, 0.05, 1.0);
        LinearGradientBrush GlassGradient(params (double Offset, Color Tint)[] stops)
        {
            var brush = new LinearGradientBrush { StartPoint = Avalonia.RelativePoint.TopLeft, EndPoint = Avalonia.RelativePoint.BottomRight };
            foreach (var stop in stops)
            {
                brush.GradientStops.Add(new GradientStop(stop.Tint, stop.Offset));
            }
            return brush;
        }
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
            SetBrush(res, "Brush.BorderSubtle", isTranslucent ? Color.FromArgb(isLiquidGlass ? (byte)62 : (byte)44, 255, 255, 255) : cBorderSubtle);
            SetBrush(res, "Brush.BorderStrong", isTranslucent ? Color.FromArgb(isLiquidGlass ? (byte)96 : (byte)72, 255, 255, 255) : cBorderStrong);
            SetBrush(res, "Brush.ControlBorder", isTranslucent ? Color.FromArgb(148, 255, 255, 255) : BlendToward(cBorderStrong, Colors.White, 0.24));
            SetBrush(res, "Brush.GlassRim", isTranslucent ? Color.FromArgb(isLiquidGlass ? (byte)96 : (byte)48, 255, 255, 255) : cBorderSubtle);
            SetBrush(res, "Brush.FrameTop", BlendToward(cTitlebar, Colors.White, 0.14));
            SetBrush(res, "Brush.FrameLeft", BlendToward(cDeep, Colors.White, 0.14));
            SetBrush(res, "Brush.FrameRight", BlendToward(cDeep, Colors.White, 0.08));
            SetBrush(res, "Brush.FrameBottom", BlendToward(cDeep, Colors.White, 0.08));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#EDF2FA"));
            SetBrush(res, "Brush.TextNormal", Color.Parse("#CBD5E4"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#B0BED2"));
            SetBrush(res, "Brush.TextMuted", Color.Parse("#8E9FB8"));
            SetBrush(res, "TextControlForeground", Color.Parse("#EDF2FA"));
            SetBrush(res, "TextControlForegroundPointerOver", Color.Parse("#FFFFFF"));
            SetBrush(res, "TextControlForegroundFocused", Color.Parse("#FFFFFF"));
            SetBrush(res, "TextControlPlaceholderForeground", Color.Parse("#8898B0"));
            SetBrush(res, "TextControlPlaceholderForegroundPointerOver", Color.Parse("#9AA9C0"));
            SetBrush(res, "TextControlPlaceholderForegroundFocused", Color.Parse("#9AA9C0"));
            SetBrush(res, "TextControlBackground", (isTranslucent || hasBgImage) ? WithAlpha(cInput, inputAlpha) : cInput);
            SetBrush(res, "TextControlBackgroundPointerOver", cInputHover);
            SetBrush(res, "TextControlBackgroundFocused", cInputHover);
            SetBrush(res, "ComboBoxForeground", Color.Parse("#EDF2FA"));
            SetBrush(res, "ComboBoxDropDownBackground", cElevated);
            SetBrush(res, "MenuFlyoutPresenterBackground", cElevated);
            SetBrush(res, "CheckBoxForeground", Color.Parse("#CBD5E4"));
            res["Shadow.Sidebar"] = isTranslucent
                ? BoxShadows.Parse(isLiquidGlass ? "0 14 36 0 #68000000, 0 0 1 0 #66FFFFFF" : "0 12 32 0 #52000000")
                : BoxShadows.Parse("0 8 24 0 #38000000");
            res["Shadow.Popover"] = BoxShadows.Parse("0 10 28 0 #64000000, 0 2 8 0 #36000000");
            res["Shadow.Floating"] = BoxShadows.Parse("0 6 18 0 #50000000, 0 1 4 0 #2C000000");
            res["Shadow.Toast"] = BoxShadows.Parse("0 8 24 0 #58000000");
            res["Shadow.Palette"] = BoxShadows.Parse("0 18 48 0 #74000000, 0 2 10 0 #3A000000");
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
            SetBrush(res, "Brush.BorderSubtle", isTranslucent ? Color.FromArgb(isLiquidGlass ? (byte)44 : (byte)28, 0, 0, 0) : cBorderSubtle);
            SetBrush(res, "Brush.BorderStrong", isTranslucent ? Color.FromArgb(isLiquidGlass ? (byte)76 : (byte)52, 0, 0, 0) : cBorderStrong);
            SetBrush(res, "Brush.ControlBorder", isTranslucent ? Color.FromArgb(110, 15, 23, 42) : Color.Parse("#8294AC"));
            SetBrush(res, "Brush.GlassRim", isTranslucent ? Color.FromArgb(isLiquidGlass ? (byte)230 : (byte)190, 255, 255, 255) : cBorderSubtle);
            SetBrush(res, "Brush.FrameTop", BlendToward(cTitlebar, Colors.Black, 0.12));
            SetBrush(res, "Brush.FrameLeft", BlendToward(cDeep, Colors.Black, 0.12));
            SetBrush(res, "Brush.FrameRight", BlendToward(cDeep, Colors.Black, 0.08));
            SetBrush(res, "Brush.FrameBottom", BlendToward(cDeep, Colors.Black, 0.12));
            SetBrush(res, "Brush.TextPrimary", Color.Parse("#0F172A"));
            SetBrush(res, "Brush.TextNormal", Color.Parse("#243042"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse("#425268"));
            SetBrush(res, "Brush.TextMuted", Color.Parse("#526075"));
            SetBrush(res, "TextControlForeground", Color.Parse("#0F172A"));
            SetBrush(res, "TextControlForegroundPointerOver", Color.Parse("#0F172A"));
            SetBrush(res, "TextControlForegroundFocused", Color.Parse("#0F172A"));
            SetBrush(res, "TextControlPlaceholderForeground", Color.Parse("#64748B"));
            SetBrush(res, "TextControlPlaceholderForegroundPointerOver", Color.Parse("#526075"));
            SetBrush(res, "TextControlPlaceholderForegroundFocused", Color.Parse("#526075"));
            SetBrush(res, "TextControlBackground", cInput);
            SetBrush(res, "TextControlBackgroundPointerOver", Color.Parse("#FFFFFF"));
            SetBrush(res, "TextControlBackgroundFocused", Color.Parse("#FFFFFF"));
            SetBrush(res, "ComboBoxForeground", Color.Parse("#0F172A"));
            SetBrush(res, "ComboBoxDropDownBackground", cElevated);
            SetBrush(res, "MenuFlyoutPresenterBackground", cElevated);
            SetBrush(res, "CheckBoxForeground", Color.Parse("#243042"));
            res["Shadow.Sidebar"] = isTranslucent
                ? BoxShadows.Parse(isLiquidGlass ? "0 14 36 0 #28000000, 0 0 1 0 #A0FFFFFF" : "0 12 32 0 #1A000000")
                : BoxShadows.Parse("0 8 24 0 #0D0F172A");
            res["Shadow.Popover"] = BoxShadows.Parse("0 10 28 0 #1E0F172A, 0 2 6 0 #100F172A");
            res["Shadow.Floating"] = BoxShadows.Parse("0 6 18 0 #1A0F172A, 0 1 4 0 #0E0F172A");
            res["Shadow.Toast"] = BoxShadows.Parse("0 8 24 0 #180F172A");
            res["Shadow.Palette"] = BoxShadows.Parse("0 18 48 0 #240F172A, 0 2 8 0 #120F172A");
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

        res["Shadow.Draft"] = default(BoxShadows);
        res["Brush.GlassAccent"] = res["Brush.Accent"];
        if (isLiquidGlass)
        {
            var dark = settings.IsDarkTheme;
            res["Brush.BgCanvasBase"] = Brushes.Transparent;
            // User imagery keeps its stretch, opacity and pre-blur. The built-in scene
            // is only used when the window would otherwise look out onto a flat color.
            if (!hasBgImage && Application.Current is App app)
            {
                res["Brush.BgDeep"] = new ImageBrush(app.GlassArtwork.Get(dark))
                {
                    Stretch = Stretch.Fill,
                    Opacity = 0.94,
                };
            }
            res["Shadow.Draft"] = BoxShadows.Parse(dark
                ? "0 20 44 0 #60020828, 0 4 10 0 #4400092B"
                : "0 18 42 0 #423B518D, 0 4 12 0 #1C4D6094");
            res["Brush.GlassRim"] = GlassGradient(
                (0, WithAlpha(Colors.White, dark ? (byte)231 : (byte)255)),
                (.15, WithAlpha(Colors.White, dark ? (byte)112 : (byte)206)),
                (.34, WithAlpha(Colors.White, dark ? (byte)40 : (byte)98)),
                (.53, WithAlpha(focus, 90)),
                (.74, WithAlpha(Colors.White, 58)),
                (.95, WithAlpha(Colors.White, 224)),
                (1, Colors.White));
            var sheen = BlendToward(accent, Colors.White, dark ? .23 : .14);
            res["Brush.GlassAccent"] = GlassGradient((0, sheen), (.32, accent), (1, accentPressed));
            res["Brush.BgActiveRow"] = GlassGradient(
                (0, WithAlpha(sheen, 170)), (.58, WithAlpha(focus, 96)), (1, WithAlpha(Colors.White, 58)));
            SetBrush(res, "Brush.TextMuted", Color.Parse(dark ? "#C3D5EF" : "#3D526C"));
            SetBrush(res, "Brush.TextSecondary", Color.Parse(dark ? "#DAE9FF" : "#273E57"));
            SetBrush(res, "Brush.BorderSubtle", dark ? Color.FromArgb(54, 223, 243, 255) : Color.FromArgb(58, 56, 88, 138));
            foreach (var key in new[] { "Brush.BgSidebar", "Brush.BgPanel", "Brush.BgActivity", "Brush.BgCardDark", "Brush.BgTitlebar", "Brush.BgStatus", "Brush.BgEditor" })
            {
                if (res[key] is not ISolidColorBrush surface) continue;
                var baseTint = surface.Color;
                var editor = key == "Brush.BgEditor";
                var alpha = editor ? Math.Max(baseTint.A, (byte)197)
                    : key is "Brush.BgCardDark" or "Brush.BgSidebar" && !hasBgImage
                        ? (byte)Math.Round(baseTint.A * .84) : baseTint.A;
                Color Tint(Color target, double strength) => WithAlpha(BlendToward(baseTint, target, strength), alpha);
                res[key] = GlassGradient(
                    (0, Tint(Colors.White, editor ? .045 : .19)),
                    (.18, Tint(focus, .05)),
                    (.48, WithAlpha(baseTint, alpha)),
                    (.78, Tint(focus, .04)),
                    (1, Tint(Colors.White, editor ? .035 : .12)));
            }
        }
        ThemeUpdated?.Invoke(null, EventArgs.Empty);
    }

    public static void ApplyBackdrop(Window window, AppSettings settings, Color? solidDeepColor = null)
    {
        var forceSolid = settings.BackdropMode == AppBackdropMode.Solid
            || Program.IsSoftwareRendering
            || !Win32TransportModule.SupportsNativeAcrylic;

        if (forceSolid)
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
        if (res.TryGetValue(key, out var existing) && existing is SolidColorBrush scb && scb.Color == color)
        {
            return;
        }

        res[key] = new SolidColorBrush(color);
    }
}
