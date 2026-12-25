using System.Collections.ObjectModel;
using Avalonia;
using HaGemiSerial.App.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Transports.Win32;

namespace HaGemiSerial.App.ViewModels.Features;

/// <summary>
/// Owns theme presets, custom theme editor, terminal/surface palette colors, backdrop & wallpaper
/// loading/disposal, and UI/terminal font selection.
/// </summary>
public sealed partial class AppearanceSettingsViewModel : ViewModelBase, IDisposable
{
    private readonly IToastService _toastService;
    private readonly IDialogService _dialogService;
    private readonly Action _applyTheme;
    private readonly Action _applyTerminalStyle;
    private readonly Action _saveSettings;
    private readonly Func<AppSettings> _getCurrentSettings;
    private readonly Action<List<CustomThemeDefinition>> _updateCustomThemes;
    private readonly Func<string, Task> _exportAllSettings;
    private readonly Func<string, Task> _importAllSettings;

    private bool _applyingThemePreset;
    private bool _suppressNotifications;
    private bool _systemFontsLoaded;
    private bool _pendingDeferredBackgroundLoad;
    private Bitmap? _blurredBackgroundBitmap;

    private static readonly string[] DefaultUiFonts =
        ["Segoe UI, Microsoft YaHei UI, Inter", "Microsoft YaHei UI", "Segoe UI", "Microsoft YaHei", "PingFang SC", "Noto Sans SC", "SimHei", "Arial"];

    private static readonly string[] DefaultTerminalFonts =
        ["JetBrains Mono", "IBM Plex Mono", "Hack", "Fira Code", "Cascadia Mono, Consolas, Courier New", "Cascadia Mono", "Cascadia Code", "Consolas", "Sarasa Mono SC", "Source Code Pro", "Courier New"];
    private readonly DispatcherTimer _backgroundTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly Action _saveBackground;
    private readonly Action _applyGlass;
    private int _backgroundRevision;
    private bool _disposed;

    public static string[] AccentPresetNames { get; } =
        ["SignalBlue", "TechBlue", "iOSBlue", "CyanTeal", "AmberWarm", "AuroraViolet", "NordicBlue", "RoseQuartz", "Custom"];
    public static AppBackdropMode[] BackdropModes { get; } = Enum.GetValues<AppBackdropMode>();
    public static string[] BackgroundStretchOptions { get; } = ["UniformToFill", "Uniform", "Fill", "None"];
    public static double[] AvailableFontSizes { get; } = Enumerable.Range(8, 25).Select(size => (double)size).ToArray();

    public ObservableCollection<ThemeService.ThemePresetDefinition> AllThemePresets { get; } = [];
    public ObservableCollection<string> AllThemePresetNames { get; } = [];
    public IReadOnlyList<string> AvailableUiFonts { get; private set; } = [];
    public IReadOnlyList<string> AvailableTerminalFonts { get; private set; } = [];

    public string BackdropCapabilityHint { get; } = Win32TransportModule.SupportsNativeMica
        ? "Windows 11 Native Mica Supported"
        : "Windows 10 Detected (Mica auto-maps to Acrylic)";

    public AppearanceSettingsViewModel(
        IToastService toastService,
        IDialogService dialogService,
        Action applyTheme,
        Action saveSettings,
        Func<AppSettings> getCurrentSettings,
        Action<List<CustomThemeDefinition>> updateCustomThemes,
        Func<string, Task> exportAllSettings,
        Func<string, Task> importAllSettings,
        Action? applyTerminalStyle = null,
        Action? applyGlass = null,
        Action? saveBackground = null)
    {
        _toastService = toastService;
        _dialogService = dialogService;
        _applyTheme = applyTheme;
        _applyGlass = applyGlass ?? applyTheme;
        _saveBackground = saveBackground ?? saveSettings;
        _backgroundTimer.Tick += OnBackgroundTimerTick;
        _applyTerminalStyle = applyTerminalStyle ?? applyTheme;
        _saveSettings = saveSettings;
        _getCurrentSettings = getCurrentSettings;
        _updateCustomThemes = updateCustomThemes;
        _exportAllSettings = exportAllSettings;
        _importAllSettings = importAllSettings;
    }

    [ObservableProperty] private bool _isDarkTheme = true;
    [ObservableProperty] private string _selectedThemePreset = "VS Code Dark+";
    [ObservableProperty] private string _selectedAccentPreset = "TechBlue";
    [ObservableProperty] private string _customAccentHex = "#0E639C";
    [ObservableProperty] private string _customDeepHex = string.Empty;
    [ObservableProperty] private string _customSidebarHex = string.Empty;
    [ObservableProperty] private string _customEditorHex = string.Empty;
    [ObservableProperty] private string _customTitlebarHex = string.Empty;
    [ObservableProperty] private string _customThemeNameInput = "我的主题";
    [ObservableProperty] private string _rxColorHex = "#E7E7E7";
    [ObservableProperty] private string _txColorHex = "#569CD6";
    [ObservableProperty] private string _sysColorHex = "#8F8F8F";
    [ObservableProperty] private string _timestampColorHex = "#6A9955";
    [ObservableProperty] private string _rxMarkColorHex = "#8F8F8F";
    [ObservableProperty] private string _txMarkColorHex = "#569CD6";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLiquidGlass))]
    private AppBackdropMode _selectedBackdropMode = AppBackdropMode.Solid;
    public bool IsLiquidGlass => SelectedBackdropMode == AppBackdropMode.LiquidGlass;
    [ObservableProperty] private string _backgroundImagePath = string.Empty;
    [ObservableProperty] private double _backgroundImageOpacity = 0.22;
    [ObservableProperty] private double _backgroundImageBlurRadius;
    [ObservableProperty] private string _backgroundImageStretch = "UniformToFill";
    [ObservableProperty] private Rect _backgroundCrop = new(0, 0, 1, 1);
    [ObservableProperty] private string _backgroundImageCropAspect = "Free";
    private static readonly string[] CropAspectOptions = ["Free", "1:1", "4:3", "16:9"];
    public int CropAspectIndex
    {
        get => Array.IndexOf(CropAspectOptions, BackgroundImageCropAspect);
        set { if ((uint)value < CropAspectOptions.Length) BackgroundImageCropAspect = CropAspectOptions[value]; }
    }
    [ObservableProperty] private double _panelGlassOpacity = 0.84;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBackgroundImage))] private Bitmap? _backgroundImageSourceBitmap;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBackgroundImage))] private IImage? _backgroundImageBitmap;
    [ObservableProperty] private string _uiFontFamily = "Segoe UI, Microsoft YaHei UI, Inter";
    [ObservableProperty] private string _terminalFontFamily = "JetBrains Mono";
    [ObservableProperty] private double _terminalFontSize = 13.0;
    [ObservableProperty] private int _ringBufferCapacity = 200_000;
    [ObservableProperty] private string _settingsStatusMessage = string.Empty;

    public bool HasBackgroundImage => BackgroundImageSourceBitmap is not null;
    public string BackgroundImageCropSummary =>
        $"{BackgroundCrop.Width:P0} × {BackgroundCrop.Height:P0}";
    public bool CanDeleteSelectedCustomTheme => !ThemeService.IsBuiltInTheme(SelectedThemePreset)
        && _getCurrentSettings().CustomThemes.Any(t => string.Equals(t.Name, SelectedThemePreset, StringComparison.OrdinalIgnoreCase));

    public Stretch BackgroundImageStretchMode => BackgroundImageStretch switch
    {
        "Uniform" => Stretch.Uniform,
        "Fill" => Stretch.Fill,
        "None" => Stretch.None,
        _ => Stretch.UniformToFill,
    };

    public void LoadFrom(AppSettings settings, bool initializeFonts, bool deferBackgroundImage = false)
    {
        _suppressNotifications = true;
        _applyingThemePreset = true;
        try
        {
            IsDarkTheme = settings.IsDarkTheme;
            SelectedThemePreset = string.IsNullOrWhiteSpace(settings.ThemePreset)
                ? (settings.IsDarkTheme ? "VS Code Dark+" : "VS Code Light+")
                : settings.ThemePreset;
            SelectedAccentPreset = settings.AccentPreset;
            CustomAccentHex = settings.CustomAccentHex;
            CustomDeepHex = settings.CustomDeepHex;
            CustomSidebarHex = settings.CustomSidebarHex;
            CustomEditorHex = settings.CustomEditorHex;
            CustomTitlebarHex = settings.CustomTitlebarHex;
            RebuildThemePresetCollections(settings.CustomThemes);
            if (ThemeService.FindThemePreset(SelectedThemePreset, settings.CustomThemes) is null)
            {
                SelectedThemePreset = IsDarkTheme ? "VS Code Dark+" : "VS Code Light+";
            }

            RxColorHex = settings.RxColorHex;
            TxColorHex = settings.TxColorHex;
            SysColorHex = settings.SysColorHex;
            TimestampColorHex = settings.TimestampColorHex;
            RxMarkColorHex = settings.RxMarkColorHex;
            TxMarkColorHex = settings.TxMarkColorHex;
            SelectedBackdropMode = settings.BackdropMode;
            BackgroundImagePath = settings.BackgroundImagePath;
            BackgroundImageOpacity = Math.Clamp(settings.BackgroundImageOpacity, 0.0, 1.0);
            BackgroundImageBlurRadius = Math.Clamp(settings.BackgroundImageBlurRadius, 0.0, 48.0);
            BackgroundImageStretch = string.IsNullOrWhiteSpace(settings.BackgroundImageStretch) ? "UniformToFill" : settings.BackgroundImageStretch;
            var cropLeft = Math.Clamp(settings.BackgroundImageCropX, 0, 0.999999);
            var cropTop = Math.Clamp(settings.BackgroundImageCropY, 0, 0.999999);
            BackgroundCrop = new Rect(cropLeft, cropTop,
                Math.Min(settings.BackgroundImageCropW > 0 ? settings.BackgroundImageCropW : 1, 1 - cropLeft),
                Math.Min(settings.BackgroundImageCropH > 0 ? settings.BackgroundImageCropH : 1, 1 - cropTop));
            BackgroundImageCropAspect = CropAspectOptions.Contains(settings.BackgroundImageCropAspect) ? settings.BackgroundImageCropAspect : "Free";
            PanelGlassOpacity = Math.Clamp(settings.PanelGlassOpacity, 0.05, 1.0);
            UiFontFamily = settings.UiFontFamily;
            TerminalFontFamily = settings.TerminalFontFamily;
            TerminalFontSize = settings.TerminalFontSize;
            RingBufferCapacity = settings.RingBufferCapacity;

            if (initializeFonts)
            {
                _systemFontsLoaded = false;
                AvailableUiFonts = BuildFontList(UiFontFamily, DefaultUiFonts, systemFontNames: null);
                AvailableTerminalFonts = BuildFontList(TerminalFontFamily, DefaultTerminalFonts, systemFontNames: null);
            }

            if (deferBackgroundImage && !string.IsNullOrWhiteSpace(BackgroundImagePath))
            {
                _pendingDeferredBackgroundLoad = true;
            }
            else
            {
                _pendingDeferredBackgroundLoad = false;
                ReloadBackgroundImage();
            }
        }
        finally
        {
            _applyingThemePreset = false;
            _suppressNotifications = false;
        }

        OnPropertyChanged(nameof(CanDeleteSelectedCustomTheme));
        OnPropertyChanged(nameof(BackgroundImageStretchMode));
    }

    public void EnsureSystemFontsLoaded()
    {
        if (_systemFontsLoaded)
        {
            return;
        }

        _systemFontsLoaded = true;
        string[]? systemFontNames = null;
        try
        {
            var systemFonts = FontManager.Current?.SystemFonts;
            if (systemFonts is not null)
            {
                systemFontNames = systemFonts
                    .Select(f => f.Name)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
        }
        catch
        {
            // Headless unit test environment without Avalonia FontManager initialized
        }

        AvailableUiFonts = BuildFontList(UiFontFamily, DefaultUiFonts, systemFontNames);
        AvailableTerminalFonts = BuildFontList(TerminalFontFamily, DefaultTerminalFonts, systemFontNames);
        OnPropertyChanged(nameof(AvailableUiFonts));
        OnPropertyChanged(nameof(AvailableTerminalFonts));
    }

    public void LoadDeferredBackgroundImageIfNeeded()
    {
        if (!_pendingDeferredBackgroundLoad || _disposed)
        {
            return;
        }

        _pendingDeferredBackgroundLoad = false;
        ReloadBackgroundImage();
    }

    public AppSettings ApplyTo(AppSettings settings) => settings with
    {
        IsDarkTheme = IsDarkTheme,
        ThemePreset = SelectedThemePreset,
        AccentPreset = SelectedAccentPreset,
        CustomAccentHex = CustomAccentHex,
        CustomDeepHex = CustomDeepHex,
        CustomSidebarHex = CustomSidebarHex,
        CustomEditorHex = CustomEditorHex,
        CustomTitlebarHex = CustomTitlebarHex,
        RxColorHex = RxColorHex ?? string.Empty,
        TxColorHex = TxColorHex ?? string.Empty,
        SysColorHex = SysColorHex ?? string.Empty,
        TimestampColorHex = TimestampColorHex ?? string.Empty,
        RxMarkColorHex = RxMarkColorHex ?? string.Empty,
        TxMarkColorHex = TxMarkColorHex ?? string.Empty,
        BackdropMode = SelectedBackdropMode,
        BackgroundImagePath = BackgroundImagePath,
        BackgroundImageOpacity = BackgroundImageOpacity,
        BackgroundImageBlurRadius = BackgroundImageBlurRadius,
        BackgroundImageStretch = BackgroundImageStretch,
        BackgroundImageCropX = BackgroundCrop.X,
        BackgroundImageCropY = BackgroundCrop.Y,
        BackgroundImageCropW = BackgroundCrop.Width,
        BackgroundImageCropH = BackgroundCrop.Height,
        BackgroundImageCropAspect = BackgroundImageCropAspect,
        PanelGlassOpacity = PanelGlassOpacity,
        UiFontFamily = UiFontFamily,
        TerminalFontFamily = TerminalFontFamily,
        TerminalFontSize = TerminalFontSize,
        RingBufferCapacity = RingBufferCapacity,
    };

    private void RebuildThemePresetCollections(IEnumerable<CustomThemeDefinition> customThemes)
    {
        AllThemePresets.Clear();
        AllThemePresetNames.Clear();
        foreach (var builtIn in ThemeService.ThemePresets)
        {
            AllThemePresets.Add(builtIn);
            AllThemePresetNames.Add(builtIn.Name);
        }

        foreach (var custom in customThemes)
        {
            var mapped = ThemeService.FromCustomTheme(custom);
            AllThemePresets.Add(mapped);
            AllThemePresetNames.Add(mapped.Name);
        }
    }

    partial void OnSelectedThemePresetChanged(string value)
    {
        OnPropertyChanged(nameof(CanDeleteSelectedCustomTheme));
        if (_applyingThemePreset || _suppressNotifications) return;

        var customThemes = _getCurrentSettings().CustomThemes;
        var preset = ThemeService.FindThemePreset(value, customThemes);
        if (preset is null) return;

        var redirectedToDark = false;
        var keptDarkOnCustomLight = false;
        if (IsDarkTheme && !preset.IsDark)
        {
            var counterpartName = ThemeService.FindCounterpartPresetName(value, wantDark: true);
            var darkPreset = counterpartName is not null
                ? ThemeService.FindThemePreset(counterpartName, customThemes)
                : null;
            if (darkPreset is not null)
            {
                preset = darkPreset;
                redirectedToDark = true;
            }
            else
            {
                keptDarkOnCustomLight = true;
            }
        }

        _applyingThemePreset = true;
        try
        {
            if (redirectedToDark)
            {
                SelectedThemePreset = preset.Name;
            }

            // Preserve Dark Mode when already checked; otherwise follow preset polarity.
            IsDarkTheme = IsDarkTheme || preset.IsDark;
            SelectedAccentPreset = preset.AccentPreset;
            SelectedBackdropMode = preset.BackdropMode;
            PanelGlassOpacity = preset.PanelGlassOpacity;
            if (preset.AccentPreset == "Custom")
            {
                CustomAccentHex = preset.PreviewAccentHex;
            }

            if (keptDarkOnCustomLight)
            {
                CustomDeepHex = string.Empty;
                CustomSidebarHex = string.Empty;
                CustomEditorHex = string.Empty;
                CustomTitlebarHex = string.Empty;
            }
            else
            {
                CustomDeepHex = preset.DeepOverrideHex ?? string.Empty;
                CustomSidebarHex = preset.SidebarOverrideHex ?? string.Empty;
                CustomEditorHex = preset.EditorOverrideHex ?? string.Empty;
                CustomTitlebarHex = preset.TitlebarOverrideHex ?? string.Empty;
            }

            if (!ThemeService.IsBuiltInTheme(SelectedThemePreset))
            {
                CustomThemeNameInput = SelectedThemePreset;
            }
        }
        finally
        {
            _applyingThemePreset = false;
        }

        _applyTheme();
        _saveSettings();
        OnPropertyChanged(nameof(CanDeleteSelectedCustomTheme));

        if (redirectedToDark)
        {
            _toastService.Show(
                LocalizationService.IsChinese
                    ? $"已保持深色模式，自动应用对应深色主题：{preset.Name}（取消勾选「深色模式」可切浅色）"
                    : $"Dark Mode is enabled — applied dark counterpart: {preset.Name}",
                ToastKind.Info);
        }
        else if (keptDarkOnCustomLight)
        {
            _toastService.Show(
                LocalizationService.IsChinese
                    ? $"已保持深色模式并应用「{preset.Name}」的质感与强调色（取消勾选「深色模式」可切浅色）"
                    : $"Dark Mode is enabled — kept dark surfaces for \"{preset.Name}\"",
                ToastKind.Info);
        }
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        if (_applyingThemePreset || _suppressNotifications) return;

        var customThemes = _getCurrentSettings().CustomThemes;
        var counterpartName = ThemeService.FindCounterpartPresetName(SelectedThemePreset, wantDark: value);
        var counterpart = counterpartName is not null
            ? ThemeService.FindThemePreset(counterpartName, customThemes)
            : null;

        _applyingThemePreset = true;
        try
        {
            if (counterpart is not null)
            {
                SelectedThemePreset = counterpart.Name;
                SelectedAccentPreset = counterpart.AccentPreset;
                SelectedBackdropMode = counterpart.BackdropMode;
                PanelGlassOpacity = counterpart.PanelGlassOpacity;
                CustomDeepHex = counterpart.DeepOverrideHex ?? string.Empty;
                CustomSidebarHex = counterpart.SidebarOverrideHex ?? string.Empty;
                CustomEditorHex = counterpart.EditorOverrideHex ?? string.Empty;
                CustomTitlebarHex = counterpart.TitlebarOverrideHex ?? string.Empty;
            }
            else
            {
                if (!ThemeService.MatchesPolarity(CustomDeepHex, value)) CustomDeepHex = string.Empty;
                if (!ThemeService.MatchesPolarity(CustomSidebarHex, value)) CustomSidebarHex = string.Empty;
                if (!ThemeService.MatchesPolarity(CustomEditorHex, value)) CustomEditorHex = string.Empty;
                if (!ThemeService.MatchesPolarity(CustomTitlebarHex, value)) CustomTitlebarHex = string.Empty;
            }
        }
        finally
        {
            _applyingThemePreset = false;
        }

        _applyTheme();
        _saveSettings();
        OnPropertyChanged(nameof(CanDeleteSelectedCustomTheme));
    }
    partial void OnSelectedAccentPresetChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    private static bool IsValidOrEmptyColorHex(string? value) =>
        string.IsNullOrWhiteSpace(value) || Color.TryParse(value.Trim(), out _);

    partial void OnCustomAccentHexChanged(string value)
    {
        if (_applyingThemePreset || _suppressNotifications || !IsValidOrEmptyColorHex(value)) return;
        if (SelectedAccentPreset != "Custom")
        {
            SelectedAccentPreset = "Custom";
            return;
        }

        _applyTheme();
        _saveSettings();
    }

    partial void OnCustomDeepHexChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTheme(); _saveSettings(); } }
    partial void OnCustomSidebarHexChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTheme(); _saveSettings(); } }
    partial void OnCustomEditorHexChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTheme(); _saveSettings(); } }
    partial void OnCustomTitlebarHexChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTheme(); _saveSettings(); } }
    partial void OnRxColorHexChanged(string value) { if (!_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnTxColorHexChanged(string value) { if (!_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnSysColorHexChanged(string value) { if (!_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnTimestampColorHexChanged(string value) { if (!_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnRxMarkColorHexChanged(string value) { if (!_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnTxMarkColorHexChanged(string value) { if (!_suppressNotifications && IsValidOrEmptyColorHex(value)) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnSelectedBackdropModeChanged(AppBackdropMode value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }

    partial void OnBackgroundImagePathChanged(string value)
    {
        if (_suppressNotifications) return;
        ReloadBackgroundImage(notifyOnFailure: true, resetCrop: true);
        _applyTheme();
        _saveSettings();
    }

    partial void OnBackgroundImageOpacityChanged(double value) { if (!_suppressNotifications) _saveSettings(); }
    partial void OnBackgroundImageBlurRadiusChanged(double value)
    {
        if (_suppressNotifications) return;
        ScheduleBackgroundUpdate();
    }
    partial void OnBackgroundImageStretchChanged(string value)
    {
        OnPropertyChanged(nameof(BackgroundImageStretchMode));
        if (!_suppressNotifications) _saveSettings();
    }

    partial void OnBackgroundCropChanged(Rect value)
    {
        OnPropertyChanged(nameof(BackgroundImageCropSummary));
        if (_suppressNotifications) return;
        ScheduleBackgroundUpdate();
    }

    partial void OnBackgroundImageCropAspectChanged(string value)
    {
        OnPropertyChanged(nameof(CropAspectIndex));
        if (_suppressNotifications) return;
        var next = CropGeometry.Centered(value, BackgroundImageSourceBitmap?.PixelSize ?? default, BackgroundCrop);
        if (next == BackgroundCrop) _saveSettings();
        else BackgroundCrop = next;
    }

    [RelayCommand]
    public void ResetBackgroundImageCrop() => BackgroundCrop =
        CropGeometry.Centered(BackgroundImageCropAspect, BackgroundImageSourceBitmap?.PixelSize ?? default);

    partial void OnPanelGlassOpacityChanged(double value)
    {
        if (_applyingThemePreset || _suppressNotifications) return;
        _applyGlass();
        _saveSettings();
    }
    partial void OnUiFontFamilyChanged(string value) { if (!_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnTerminalFontFamilyChanged(string value) { if (!_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnTerminalFontSizeChanged(double value) { if (!_suppressNotifications) { _applyTerminalStyle(); _saveSettings(); } }

    [RelayCommand]
    public void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    [RelayCommand]
    public void SelectThemePreset(string? presetName)
    {
        if (string.IsNullOrWhiteSpace(presetName))
        {
            return;
        }

        var preset = ThemeService.FindThemePreset(presetName, _getCurrentSettings().CustomThemes);
        var willKeepDarkToast = IsDarkTheme && preset is { IsDark: false };
        // The preset name can stay selected while the material is manually overridden.
        if (SelectedThemePreset == presetName && preset is not null)
            SelectedBackdropMode = preset.BackdropMode;
        else
            SelectedThemePreset = presetName;
        if (!willKeepDarkToast)
        {
            _toastService.Show(
                LocalizationService.IsChinese ? $"已切换主题：{SelectedThemePreset}" : $"Theme: {SelectedThemePreset}",
                ToastKind.Success);
        }
    }

    [RelayCommand]
    public void SaveCustomTheme()
    {
        var name = CustomThemeNameInput?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            _toastService.Show("请输入自定义主题名称", ToastKind.Warn);
            return;
        }

        if (ThemeService.IsBuiltInTheme(name))
        {
            _toastService.Show("不能覆盖内置 VS Code 主题，请换一个名称", ToastKind.Warn);
            return;
        }

        var settings = _getCurrentSettings();
        var (accentColor, _, _) = ThemeService.ResolveAccentTriplet(settings);
        var accentHex = SelectedAccentPreset == "Custom" && !string.IsNullOrWhiteSpace(CustomAccentHex)
            ? CustomAccentHex.Trim()
            : $"#{accentColor.R:X2}{accentColor.G:X2}{accentColor.B:X2}";

        var def = new CustomThemeDefinition
        {
            Name = name,
            IsDark = IsDarkTheme,
            BackdropMode = SelectedBackdropMode,
            PanelGlassOpacity = Math.Clamp(PanelGlassOpacity, 0.05, 1.0),
            AccentHex = accentHex,
            DeepHex = string.IsNullOrWhiteSpace(CustomDeepHex) ? (IsDarkTheme ? "#181818" : "#F8F8F8") : CustomDeepHex.Trim(),
            SidebarHex = string.IsNullOrWhiteSpace(CustomSidebarHex) ? (IsDarkTheme ? "#252526" : "#F3F3F3") : CustomSidebarHex.Trim(),
            EditorHex = string.IsNullOrWhiteSpace(CustomEditorHex) ? (IsDarkTheme ? "#1E1E1E" : "#FFFFFF") : CustomEditorHex.Trim(),
            TitlebarHex = string.IsNullOrWhiteSpace(CustomTitlebarHex) ? (IsDarkTheme ? "#3C3C3C" : "#DCDCDC") : CustomTitlebarHex.Trim(),
        };

        var list = settings.CustomThemes.Where(t => !string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(def);
        _updateCustomThemes(list);
        RebuildThemePresetCollections(list);
        SelectedThemePreset = name;
        _applyTheme();
        _saveSettings();
        OnPropertyChanged(nameof(CanDeleteSelectedCustomTheme));
        _toastService.Show($"已保存自定义主题：{name}", ToastKind.Success);
    }

    [RelayCommand]
    public void DeleteSelectedCustomTheme()
    {
        if (!CanDeleteSelectedCustomTheme)
        {
            return;
        }

        var target = SelectedThemePreset;
        var list = _getCurrentSettings().CustomThemes
            .Where(t => !string.Equals(t.Name, target, StringComparison.OrdinalIgnoreCase))
            .ToList();
        _updateCustomThemes(list);
        RebuildThemePresetCollections(list);
        SelectedThemePreset = IsDarkTheme ? "VS Code Dark+" : "VS Code Light+";
        _saveSettings();
        OnPropertyChanged(nameof(CanDeleteSelectedCustomTheme));
        _toastService.Show($"已删除自定义主题：{target}", ToastKind.Info);
    }

    [RelayCommand]
    public void ResetCustomSurfaceColors()
    {
        _applyingThemePreset = true;
        try
        {
            CustomDeepHex = string.Empty;
            CustomSidebarHex = string.Empty;
            CustomEditorHex = string.Empty;
            CustomTitlebarHex = string.Empty;
        }
        finally
        {
            _applyingThemePreset = false;
        }

        _applyTheme();
        _saveSettings();
        _toastService.Show("已恢复当前主题默认配色", ToastKind.Info);
    }

    [RelayCommand]
    public void SelectAccentPreset(string preset) => SelectedAccentPreset = preset;

    [RelayCommand]
    public void CycleBackdrop()
    {
        SelectedBackdropMode = SelectedBackdropMode switch
        {
            AppBackdropMode.Mica => AppBackdropMode.Acrylic,
            AppBackdropMode.Acrylic => AppBackdropMode.Solid,
            AppBackdropMode.Solid => AppBackdropMode.LiquidGlass,
            _ => AppBackdropMode.Mica,
        };
    }

    [RelayCommand]
    public void ClearBackgroundImage()
    {
        BackgroundImagePath = string.Empty;
        _toastService.Show("已清除自定义背景图片");
    }

    [RelayCommand]
    public async Task BrowseBackgroundImageAsync()
    {
        try
        {
            var path = await _dialogService.PickOpenFileAsync(
                "选择自定义背景图片",
                [
                    new FileFilterOption("图片文件", BackgroundImageLoader.SupportedExtensions),
                    new FileFilterOption("所有文件", ["*.*"]),
                ]);
            if (!string.IsNullOrEmpty(path))
            {
                if (BackgroundImagePath == path) ResetBackgroundImageCrop();
                else BackgroundImagePath = path;
            }
        }
        catch (Exception ex)
        {
            _toastService.Show($"选择背景图片失败: {ex.Message}", ToastKind.Error);
        }
    }

    [RelayCommand]
    public async Task ExportAllConfigAsync()
    {
        try
        {
            var path = await _dialogService.PickSaveFileAsync(
                "导出完整配置 (JSON)",
                $"HaGemiSerial-config-{DateTime.Now:yyyyMMdd}.json",
                "json");
            if (!string.IsNullOrEmpty(path))
            {
                await _exportAllSettings(path);
            }
        }
        catch (Exception ex)
        {
            _toastService.Show($"导出配置失败: {ex.Message}", ToastKind.Error);
        }
    }

    [RelayCommand]
    public async Task ImportAllConfigAsync()
    {
        try
        {
            var path = await _dialogService.PickOpenFileAsync(
                "导入完整配置 (JSON)",
                [new FileFilterOption("JSON 配置文件", ["*.json"])]);
            if (!string.IsNullOrEmpty(path))
            {
                await _importAllSettings(path);
            }
        }
        catch (Exception ex)
        {
            _toastService.Show($"导入配置失败: {ex.Message}", ToastKind.Error);
        }
    }

    public void ReloadBackgroundImage(bool notifyOnFailure = false, bool resetCrop = false)
    {
        if (_disposed) return;
        _backgroundTimer.Stop();
        _backgroundRevision++;
        var oldSource = BackgroundImageSourceBitmap;
        Bitmap? next = null;
        if (!string.IsNullOrWhiteSpace(BackgroundImagePath) && File.Exists(BackgroundImagePath))
        {
            next = BackgroundImageLoader.TryLoadBitmap(BackgroundImagePath, maxDimension: 1920);
            if (next is null && notifyOnFailure)
            {
                _toastService.Show("无法加载该背景图片（格式不支持、缺少系统解码器或文件已损坏）", ToastKind.Warn);
            }
        }

        BackgroundImageSourceBitmap = next;
        var suppressed = _suppressNotifications;
        _suppressNotifications = true;
        try
        {
            BackgroundCrop = CropGeometry.Centered(BackgroundImageCropAspect, next?.PixelSize ?? default, resetCrop ? null : BackgroundCrop);
        }
        finally
        {
            _suppressNotifications = suppressed;
        }
        UpdateCroppedBackgroundImage(replaceSource: true);
        oldSource?.Dispose();
    }

    private void ScheduleBackgroundUpdate()
    {
        if (_disposed) return;
        _backgroundRevision++;
        _backgroundTimer.Stop();
        _backgroundTimer.Start();
    }

    private void OnBackgroundTimerTick(object? sender, EventArgs args)
    {
        _backgroundTimer.Stop();
        if (_disposed) return;
        UpdateCroppedBackgroundImage();
        _saveBackground();
    }

    private void SetBackground(IImage? image, Bitmap? blurred = null)
    {
        var old = _blurredBackgroundBitmap;
        _blurredBackgroundBitmap = blurred;
        BackgroundImageBitmap = image;
        old?.Dispose();
    }

    private void UpdateCroppedBackgroundImage(bool replaceSource = false)
    {
        var src = BackgroundImageSourceBitmap;
        if (src is null)
        {
            SetBackground(null);
            return;
        }

        var cx = BackgroundCrop.X;
        var cy = BackgroundCrop.Y;
        var cw = BackgroundCrop.Width;
        var ch = BackgroundCrop.Height;
        var pxW = src.PixelSize.Width;
        var pxH = src.PixelSize.Height;
        var x = Math.Clamp((int)Math.Round(cx * pxW), 0, Math.Max(0, pxW - 1));
        var y = Math.Clamp((int)Math.Round(cy * pxH), 0, Math.Max(0, pxH - 1));
        var w = Math.Clamp((int)Math.Round(cw * pxW), 1, Math.Max(1, pxW - x));
        var h = Math.Clamp((int)Math.Round(ch * pxH), 1, Math.Max(1, pxH - y));
        var cropRect = new PixelRect(x, y, w, h);

        if (replaceSource || BackgroundImageBlurRadius <= 0)
            SetBackground(SharpCrop(src, cropRect));
        if (BackgroundImageBlurRadius > 0)
            _ = BakeBackgroundAsync(src, cropRect, _backgroundRevision);
    }

    private static IImage SharpCrop(Bitmap src, PixelRect crop) =>
        crop == new PixelRect(src.PixelSize) ? src : new CroppedBitmap(src, crop);

    private async Task BakeBackgroundAsync(Bitmap src, PixelRect crop, int revision)
    {
        try
        {
            using var input = BackgroundImageLoader.CaptureBlurInput(src, crop, BackgroundImageBlurRadius);
            var result = await Task.Run(input.Blur).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || revision != _backgroundRevision) return;
                var baked = result.ToBitmap();
                SetBackground(baked, baked);
            });
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_disposed && revision == _backgroundRevision) SetBackground(SharpCrop(src, crop));
            });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _backgroundTimer.Stop();
        _backgroundTimer.Tick -= OnBackgroundTimerTick;
        var oldBitmap = BackgroundImageSourceBitmap;
        SetBackground(null);
        BackgroundImageSourceBitmap = null;
        oldBitmap?.Dispose();
    }

    private static List<string> BuildFontList(string currentValue, string[] preferredFonts, string[]? systemFontNames)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfNew(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name) && seen.Add(name.Trim()))
            {
                list.Add(name.Trim());
            }
        }

        AddIfNew(currentValue);
        foreach (var p in preferredFonts)
        {
            AddIfNew(p);
        }

        if (systemFontNames is not null)
        {
            foreach (var fontName in systemFontNames)
            {
                AddIfNew(fontName);
            }
        }

        return list;
    }
}
