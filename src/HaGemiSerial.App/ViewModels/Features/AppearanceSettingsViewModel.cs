using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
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

    public static string[] AccentPresetNames { get; } =
        ["TechBlue", "iOSBlue", "CyanTeal", "AmberWarm", "AuroraViolet", "NordicBlue", "RoseQuartz", "Custom"];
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
        Action? applyTerminalStyle = null)
    {
        _toastService = toastService;
        _dialogService = dialogService;
        _applyTheme = applyTheme;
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
    [ObservableProperty] private AppBackdropMode _selectedBackdropMode = AppBackdropMode.Solid;
    [ObservableProperty] private string _backgroundImagePath = string.Empty;
    [ObservableProperty] private double _backgroundImageOpacity = 0.22;
    [ObservableProperty] private double _backgroundImageBlurRadius;
    [ObservableProperty] private string _backgroundImageStretch = "UniformToFill";
    [ObservableProperty] private double _backgroundImageCropX;
    [ObservableProperty] private double _backgroundImageCropY;
    [ObservableProperty] private double _backgroundImageCropW = 1.0;
    [ObservableProperty] private double _backgroundImageCropH = 1.0;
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
        BackgroundImageCropX <= 0.001 && BackgroundImageCropY <= 0.001
        && BackgroundImageCropW >= 0.999 && BackgroundImageCropH >= 0.999
            ? "全图 (100% × 100%)"
            : $"X:{BackgroundImageCropX:P0} Y:{BackgroundImageCropY:P0} · {BackgroundImageCropW:P0} × {BackgroundImageCropH:P0}";
    public bool CanDeleteSelectedCustomTheme => !ThemeService.IsBuiltInTheme(SelectedThemePreset)
        && _getCurrentSettings().CustomThemes.Any(t => string.Equals(t.Name, SelectedThemePreset, StringComparison.OrdinalIgnoreCase));

    public Stretch BackgroundImageStretchMode => BackgroundImageStretch switch
    {
        "Uniform" => Stretch.Uniform,
        "Fill" => Stretch.Fill,
        "None" => Stretch.None,
        _ => Stretch.UniformToFill,
    };

    public void LoadFrom(AppSettings settings, bool initializeFonts)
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
            BackgroundImageCropX = Math.Clamp(settings.BackgroundImageCropX, 0.0, 0.95);
            BackgroundImageCropY = Math.Clamp(settings.BackgroundImageCropY, 0.0, 0.95);
            BackgroundImageCropW = Math.Clamp(settings.BackgroundImageCropW <= 0 ? 1.0 : settings.BackgroundImageCropW, 0.05, 1.0 - BackgroundImageCropX);
            BackgroundImageCropH = Math.Clamp(settings.BackgroundImageCropH <= 0 ? 1.0 : settings.BackgroundImageCropH, 0.05, 1.0 - BackgroundImageCropY);
            PanelGlassOpacity = Math.Clamp(settings.PanelGlassOpacity, 0.05, 1.0);
            UiFontFamily = settings.UiFontFamily;
            TerminalFontFamily = settings.TerminalFontFamily;
            TerminalFontSize = settings.TerminalFontSize;
            RingBufferCapacity = settings.RingBufferCapacity;

            if (initializeFonts)
            {
                AvailableUiFonts = BuildFontList(UiFontFamily,
                    ["Segoe UI, Microsoft YaHei UI, Inter", "Microsoft YaHei UI", "Segoe UI", "Microsoft YaHei", "PingFang SC", "Noto Sans SC", "SimHei", "Arial"]);
                AvailableTerminalFonts = BuildFontList(TerminalFontFamily,
                    ["JetBrains Mono", "IBM Plex Mono", "Hack", "Fira Code", "Cascadia Mono, Consolas, Courier New", "Cascadia Mono", "Cascadia Code", "Consolas", "Sarasa Mono SC", "Source Code Pro", "Courier New"]);
            }

            ReloadBackgroundImage();
        }
        finally
        {
            _applyingThemePreset = false;
            _suppressNotifications = false;
        }

        OnPropertyChanged(nameof(CanDeleteSelectedCustomTheme));
        OnPropertyChanged(nameof(BackgroundImageStretchMode));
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
        BackgroundImageCropX = BackgroundImageCropX,
        BackgroundImageCropY = BackgroundImageCropY,
        BackgroundImageCropW = BackgroundImageCropW,
        BackgroundImageCropH = BackgroundImageCropH,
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

        var preset = ThemeService.FindThemePreset(value, _getCurrentSettings().CustomThemes);
        if (preset is null) return;

        _applyingThemePreset = true;
        try
        {
            IsDarkTheme = preset.IsDark;
            SelectedAccentPreset = preset.AccentPreset;
            SelectedBackdropMode = preset.BackdropMode;
            PanelGlassOpacity = preset.PanelGlassOpacity;
            if (preset.AccentPreset == "Custom")
            {
                CustomAccentHex = preset.PreviewAccentHex;
            }

            CustomDeepHex = preset.DeepOverrideHex ?? string.Empty;
            CustomSidebarHex = preset.SidebarOverrideHex ?? string.Empty;
            CustomEditorHex = preset.EditorOverrideHex ?? string.Empty;
            CustomTitlebarHex = preset.TitlebarOverrideHex ?? string.Empty;
            if (!ThemeService.IsBuiltInTheme(value))
            {
                CustomThemeNameInput = value;
            }
        }
        finally
        {
            _applyingThemePreset = false;
        }

        _applyTheme();
        _saveSettings();
    }

    partial void OnIsDarkThemeChanged(bool value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnSelectedAccentPresetChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnCustomAccentHexChanged(string value)
    {
        if (_applyingThemePreset || _suppressNotifications) return;
        if (SelectedAccentPreset != "Custom")
        {
            SelectedAccentPreset = "Custom";
            return;
        }

        _applyTheme();
        _saveSettings();
    }

    partial void OnCustomDeepHexChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnCustomSidebarHexChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnCustomEditorHexChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnCustomTitlebarHexChanged(string value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnRxColorHexChanged(string value) { if (!_suppressNotifications) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnTxColorHexChanged(string value) { if (!_suppressNotifications) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnSysColorHexChanged(string value) { if (!_suppressNotifications) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnTimestampColorHexChanged(string value) { if (!_suppressNotifications) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnRxMarkColorHexChanged(string value) { if (!_suppressNotifications) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnTxMarkColorHexChanged(string value) { if (!_suppressNotifications) { _applyTerminalStyle(); _saveSettings(); } }
    partial void OnSelectedBackdropModeChanged(AppBackdropMode value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }

    partial void OnBackgroundImagePathChanged(string value)
    {
        if (_suppressNotifications) return;
        _suppressNotifications = true;
        try
        {
            BackgroundImageCropX = 0.0;
            BackgroundImageCropY = 0.0;
            BackgroundImageCropW = 1.0;
            BackgroundImageCropH = 1.0;
        }
        finally
        {
            _suppressNotifications = false;
        }
        OnPropertyChanged(nameof(BackgroundImageCropSummary));
        ReloadBackgroundImage(notifyOnFailure: true);
        _applyTheme();
        _saveSettings();
    }

    partial void OnBackgroundImageOpacityChanged(double value) { if (!_suppressNotifications) _saveSettings(); }
    partial void OnBackgroundImageBlurRadiusChanged(double value) { if (!_suppressNotifications) _saveSettings(); }
    partial void OnBackgroundImageStretchChanged(string value)
    {
        OnPropertyChanged(nameof(BackgroundImageStretchMode));
        if (!_suppressNotifications) _saveSettings();
    }

    partial void OnBackgroundImageCropXChanged(double value) => HandleCropChanged();
    partial void OnBackgroundImageCropYChanged(double value) => HandleCropChanged();
    partial void OnBackgroundImageCropWChanged(double value) => HandleCropChanged();
    partial void OnBackgroundImageCropHChanged(double value) => HandleCropChanged();

    private void HandleCropChanged()
    {
        OnPropertyChanged(nameof(BackgroundImageCropSummary));
        if (_suppressNotifications) return;
        UpdateCroppedBackgroundImage();
        _saveSettings();
    }

    [RelayCommand]
    public void ResetBackgroundImageCrop()
    {
        _suppressNotifications = true;
        try
        {
            BackgroundImageCropX = 0.0;
            BackgroundImageCropY = 0.0;
            BackgroundImageCropW = 1.0;
            BackgroundImageCropH = 1.0;
        }
        finally
        {
            _suppressNotifications = false;
        }

        OnPropertyChanged(nameof(BackgroundImageCropSummary));
        UpdateCroppedBackgroundImage();
        _saveSettings();
    }

    partial void OnPanelGlassOpacityChanged(double value) { if (!_applyingThemePreset && !_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnUiFontFamilyChanged(string value) { if (!_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnTerminalFontFamilyChanged(string value) { if (!_suppressNotifications) { _applyTheme(); _saveSettings(); } }
    partial void OnTerminalFontSizeChanged(double value) { if (!_suppressNotifications) { _applyTerminalStyle(); _saveSettings(); } }

    [RelayCommand]
    public void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    [RelayCommand]
    public void SelectThemePreset(string? presetName)
    {
        if (!string.IsNullOrWhiteSpace(presetName))
        {
            SelectedThemePreset = presetName;
            _toastService.Show(
                LocalizationService.IsChinese ? $"已切换主题：{presetName}" : $"Theme: {presetName}",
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
                _suppressNotifications = true;
                try
                {
                    BackgroundImageCropX = 0.0;
                    BackgroundImageCropY = 0.0;
                    BackgroundImageCropW = 1.0;
                    BackgroundImageCropH = 1.0;
                }
                finally
                {
                    _suppressNotifications = false;
                }
                OnPropertyChanged(nameof(BackgroundImageCropSummary));
                BackgroundImagePath = path;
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

    public void ReloadBackgroundImage(bool notifyOnFailure = false)
    {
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
        UpdateCroppedBackgroundImage();
        oldSource?.Dispose();
    }

    private void UpdateCroppedBackgroundImage()
    {
        var src = BackgroundImageSourceBitmap;
        if (src is null)
        {
            BackgroundImageBitmap = null;
            return;
        }

        var cx = Math.Clamp(BackgroundImageCropX, 0.0, 0.95);
        var cy = Math.Clamp(BackgroundImageCropY, 0.0, 0.95);
        var cw = Math.Clamp(BackgroundImageCropW <= 0 ? 1.0 : BackgroundImageCropW, 0.05, 1.0 - cx);
        var ch = Math.Clamp(BackgroundImageCropH <= 0 ? 1.0 : BackgroundImageCropH, 0.05, 1.0 - cy);

        if (cx <= 0.001 && cy <= 0.001 && cw >= 0.999 && ch >= 0.999)
        {
            BackgroundImageBitmap = src;
            return;
        }

        var pxW = src.PixelSize.Width;
        var pxH = src.PixelSize.Height;
        var x = Math.Clamp((int)Math.Round(cx * pxW), 0, Math.Max(0, pxW - 1));
        var y = Math.Clamp((int)Math.Round(cy * pxH), 0, Math.Max(0, pxH - 1));
        var w = Math.Clamp((int)Math.Round(cw * pxW), 1, Math.Max(1, pxW - x));
        var h = Math.Clamp((int)Math.Round(ch * pxH), 1, Math.Max(1, pxH - y));
        BackgroundImageBitmap = new CroppedBitmap(src, new Avalonia.PixelRect(x, y, w, h));
    }

    public void Dispose()
    {
        var oldBitmap = BackgroundImageSourceBitmap;
        BackgroundImageBitmap = null;
        BackgroundImageSourceBitmap = null;
        oldBitmap?.Dispose();
    }

    private static List<string> BuildFontList(string currentValue, string[] preferredFonts)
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

        try
        {
            var systemFonts = FontManager.Current?.SystemFonts;
            if (systemFonts is not null)
            {
                foreach (var fontName in systemFonts.Select(f => f.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    AddIfNew(fontName);
                }
            }
        }
        catch
        {
            // Headless unit test environment without Avalonia FontManager initialized
        }

        return list;
    }
}
