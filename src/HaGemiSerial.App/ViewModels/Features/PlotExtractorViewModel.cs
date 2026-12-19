using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Plotting;

namespace HaGemiSerial.App.ViewModels.Features;

/// <summary>
/// Owns user-customizable waveform extraction rules (Auto, Regex, Delimiter columns, Binary/HEX offsets,
/// C scanf formats and JSON paths) with live validation, one-click presets and real-time sample preview.
/// </summary>
public sealed partial class PlotExtractorViewModel : ViewModelBase, IDisposable
{
#pragma warning disable CA1822 // XAML binding requires an instance property.
    public string[] ModeOptions => LocalizationService.IsChinese
        ? [
            "自动识别 (key=value / CSV)",
            "正则表达式",
            "分隔符按列",
            "二进制偏移 (HEX)",
            "C scanf 格式",
            "JSON 字段路径",
        ]
        : [
            "Auto (key=value / CSV)",
            "Regular Expression",
            "Delimiter Columns",
            "Binary Offset (HEX)",
            "C scanf Format",
            "JSON Field Paths",
        ];
#pragma warning restore CA1822

    private readonly PlotExtractorEngine _engine;
    private readonly Action _saveSettings;
    private bool _suppressApply;

    public PlotExtractorViewModel(PlotExtractorEngine engine, Action saveSettings)
    {
        _engine = engine;
        _saveSettings = saveSettings;
        LocalizationService.LanguageChanged += OnLanguageChanged;
        RecomputeTestPreview();
    }

    [ObservableProperty] private int _selectedModeIndex;
    [ObservableProperty] private string _keyFilter = string.Empty;
    [ObservableProperty] private string _regexPattern = @"TEMP=(?<temp>[+-]?\d+(?:\.\d+)?)\D+VOLT=(?<volt>[+-]?\d+(?:\.\d+)?)";
    [ObservableProperty] private string _scanfFormat = "TEMP=%fC VOLT=%fV";
    [ObservableProperty] private string _jsonPaths = string.Empty;
    [ObservableProperty] private string _delimiter = ",";
    [ObservableProperty] private string _columnIndices = "0, 1";
    [ObservableProperty] private string _channelNames = string.Empty;
    [ObservableProperty] private string _binaryHeaderHex = string.Empty;
    [ObservableProperty] private string _binaryFieldSpec = "CH1@0:f32le, CH2@4:f32le";
    [ObservableProperty] private string _scaleText = "1";
    [ObservableProperty] private string _offsetText = "0";
    [ObservableProperty] private int _maxPoints = 600;
    [ObservableProperty] private bool _showPointMarkers;
    [ObservableProperty] private bool _lockYAxis;
    [ObservableProperty] private string _minimumText = "0";
    [ObservableProperty] private string _maximumText = "5";
    [ObservableProperty] private bool _hasRangeError;
    [ObservableProperty] private PlotYRange? _fixedRange;
    [ObservableProperty] private double _pointMarkerRadius = 2.5;
    [ObservableProperty] private string _testSampleInput = "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820";
    [ObservableProperty] private string _validationError = string.Empty;
    [ObservableProperty] private string _testPreviewText = string.Empty;
    [ObservableProperty] private string _xAxisMode = "Samples";

    private static readonly string[] XAxisModeOptions = ["Samples", "RelativeTime", "Timestamp"];
    public int XAxisModeIndex
    {
        get => Array.IndexOf(XAxisModeOptions, XAxisMode);
        set { if ((uint)value < XAxisModeOptions.Length) XAxisMode = XAxisModeOptions[value]; }
    }

    private static readonly int[] DefaultPointCountPresets = [50, 100, 200, 400, 600, 1200, 2000, 4000];

    public ObservableCollection<int> PointCountOptions { get; } = new(DefaultPointCountPresets);

    private void EnsurePointCountOption(int value)
    {
        if (PointCountOptions.Contains(value))
        {
            return;
        }

        var insertAt = 0;
        while (insertAt < PointCountOptions.Count && PointCountOptions[insertAt] < value)
        {
            insertAt++;
        }

        PointCountOptions.Insert(insertAt, value);
    }

    public bool IsAutoMode => SelectedModeIndex == (int)PlotExtractMode.Auto;
    public bool IsRegexMode => SelectedModeIndex == (int)PlotExtractMode.Regex;
    public bool IsDelimiterMode => SelectedModeIndex == (int)PlotExtractMode.Delimiter;
    public bool IsBinaryMode => SelectedModeIndex == (int)PlotExtractMode.Binary;
    public bool IsScanfMode => SelectedModeIndex == (int)PlotExtractMode.Scanf;
    public bool IsJsonMode => SelectedModeIndex == (int)PlotExtractMode.Json;
    public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

    public void LoadFrom(PlotExtractorConfig? config)
    {
        var cfg = config ?? new PlotExtractorConfig();
        _suppressApply = true;
        try
        {
            SelectedModeIndex = Math.Clamp((int)cfg.Mode, 0, ModeOptions.Length - 1);
            KeyFilter = cfg.KeyFilter ?? string.Empty;
            RegexPattern = string.IsNullOrWhiteSpace(cfg.RegexPattern)
                ? @"TEMP=(?<temp>[+-]?\d+(?:\.\d+)?)\D+VOLT=(?<volt>[+-]?\d+(?:\.\d+)?)"
                : cfg.RegexPattern;
            ScanfFormat = string.IsNullOrWhiteSpace(cfg.ScanfFormat)
                ? "TEMP=%fC VOLT=%fV"
                : cfg.ScanfFormat;
            JsonPaths = cfg.JsonPaths ?? string.Empty;
            Delimiter = string.IsNullOrEmpty(cfg.Delimiter) ? "," : cfg.Delimiter;
            ColumnIndices = string.IsNullOrWhiteSpace(cfg.ColumnIndices) ? "0, 1" : cfg.ColumnIndices;
            ChannelNames = cfg.ChannelNames ?? string.Empty;
            BinaryHeaderHex = cfg.BinaryHeaderHex ?? string.Empty;
            BinaryFieldSpec = string.IsNullOrWhiteSpace(cfg.BinaryFieldSpec)
                ? "CH1@0:f32le, CH2@4:f32le"
                : cfg.BinaryFieldSpec;
            ScaleText = cfg.Scale.ToString(CultureInfo.InvariantCulture);
            OffsetText = cfg.Offset.ToString(CultureInfo.InvariantCulture);
            var maxPoints = Math.Clamp(cfg.MaxPoints <= 0 ? 600 : cfg.MaxPoints, 20, PlotDataBuffer.MaxSamplesPerChannel);
            EnsurePointCountOption(maxPoints);
            MaxPoints = maxPoints;
            ShowPointMarkers = cfg.ShowPointMarkers;
            XAxisMode = XAxisModeOptions.Contains(cfg.XAxisMode) ? cfg.XAxisMode : "Samples";
            FixedRange = cfg.FixedRange is { IsValid: true } range ? range : null;
            LockYAxis = FixedRange is not null;
            MinimumText = (FixedRange?.Minimum ?? 0).ToString(CultureInfo.InvariantCulture);
            MaximumText = (FixedRange?.Maximum ?? 5).ToString(CultureInfo.InvariantCulture);
            HasRangeError = false;
            var markerRadius = double.IsFinite(cfg.PointMarkerRadius) && cfg.PointMarkerRadius > 0
                ? cfg.PointMarkerRadius
                : 2.5;
            PointMarkerRadius = Math.Clamp(markerRadius, 1.5, 6.5);
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: false);
    }

    public PlotExtractorConfig BuildConfig()
    {
        var scale = double.TryParse(ScaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && double.IsFinite(s)
            ? s
            : 1.0;
        var offset = double.TryParse(OffsetText, NumberStyles.Float, CultureInfo.InvariantCulture, out var o) && double.IsFinite(o)
            ? o
            : 0.0;

        return new PlotExtractorConfig
        {
            Mode = (PlotExtractMode)Math.Clamp(SelectedModeIndex, 0, ModeOptions.Length - 1),
            KeyFilter = KeyFilter?.Trim() ?? string.Empty,
            RegexPattern = RegexPattern ?? string.Empty,
            ScanfFormat = ScanfFormat ?? string.Empty,
            JsonPaths = JsonPaths?.Trim() ?? string.Empty,
            Delimiter = string.IsNullOrEmpty(Delimiter) ? "," : Delimiter,
            ColumnIndices = ColumnIndices?.Trim() ?? string.Empty,
            ChannelNames = ChannelNames?.Trim() ?? string.Empty,
            BinaryHeaderHex = BinaryHeaderHex?.Trim() ?? string.Empty,
            BinaryFieldSpec = BinaryFieldSpec?.Trim() ?? string.Empty,
            Scale = scale,
            Offset = offset,
            MaxPoints = Math.Clamp(MaxPoints, 20, PlotDataBuffer.MaxSamplesPerChannel),
            ShowPointMarkers = ShowPointMarkers,
            FixedRange = FixedRange,
            XAxisMode = XAxisMode,
            PointMarkerRadius = double.IsFinite(PointMarkerRadius)
                ? Math.Clamp(PointMarkerRadius, 1.5, 6.5)
                : 2.5,
        };
    }

    [RelayCommand]
    public void ApplyPresetMeter()
    {
        _suppressApply = true;
        try
        {
            SelectedModeIndex = (int)PlotExtractMode.Scanf;
            ScanfFormat = "VOLT=%{V:f} CURR=%{A:f}";
            ChannelNames = string.Empty;
            ScaleText = "1";
            OffsetText = "0";
            TestSampleInput = "VOLT=3.301 CURR=0.125";
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: true);
    }

    [RelayCommand]
    public void ApplyPresetAuto()
    {
        _suppressApply = true;
        try
        {
            SelectedModeIndex = (int)PlotExtractMode.Auto;
            KeyFilter = "TEMP, VOLT";
            ScaleText = "1";
            OffsetText = "0";
            TestSampleInput = "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820";
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: true);
    }

    [RelayCommand]
    public void ApplyPresetRegex()
    {
        _suppressApply = true;
        try
        {
            SelectedModeIndex = (int)PlotExtractMode.Regex;
            RegexPattern = @"TEMP=(?<temp>[+-]?\d+(?:\.\d+)?)\D+VOLT=(?<volt>[+-]?\d+(?:\.\d+)?)";
            ChannelNames = string.Empty;
            ScaleText = "1";
            OffsetText = "0";
            TestSampleInput = "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820";
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: true);
    }

    [RelayCommand]
    public void ApplyPresetDelimiter()
    {
        _suppressApply = true;
        try
        {
            SelectedModeIndex = (int)PlotExtractMode.Delimiter;
            Delimiter = ",";
            ColumnIndices = "1, 2";
            ChannelNames = "Pitch, Roll";
            ScaleText = "1";
            OffsetText = "0";
            TestSampleInput = "IMU,12.34,-5.67,98.1";
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: true);
    }

    [RelayCommand]
    public void ApplyPresetBinary()
    {
        _suppressApply = true;
        try
        {
            SelectedModeIndex = (int)PlotExtractMode.Binary;
            BinaryHeaderHex = "AA 55";
            BinaryFieldSpec = "Temp@2:i16le*0.01, Volt@4:u16le*0.001";
            TestSampleInput = "AA 55 EE 09 E5 0C";
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: true);
    }

    [RelayCommand]
    public void ApplyPresetScanf()
    {
        _suppressApply = true;
        try
        {
            SelectedModeIndex = (int)PlotExtractMode.Scanf;
            ScanfFormat = "[%*s] SEQ=%*d TEMP=%{Temp:f}C VOLT=%{Volt:f}V";
            ChannelNames = string.Empty;
            ScaleText = "1";
            OffsetText = "0";
            TestSampleInput = "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820";
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: true);
    }

    [RelayCommand]
    public void ApplyPresetJson()
    {
        _suppressApply = true;
        try
        {
            SelectedModeIndex = (int)PlotExtractMode.Json;
            JsonPaths = "temp, imu.pitch";
            ChannelNames = "Temp, Pitch";
            ScaleText = "1";
            OffsetText = "0";
            TestSampleInput = """{"temp": 25.4, "imu": {"pitch": -3.12, "roll": 1.05}}""";
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: true);
    }

    partial void OnSelectedModeIndexChanged(int value)
    {
        NotifyModeProperties();
        if (!_suppressApply) ApplyAndPersist(save: true);
    }

    partial void OnKeyFilterChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnRegexPatternChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnScanfFormatChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnJsonPathsChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnDelimiterChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnColumnIndicesChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnChannelNamesChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnBinaryHeaderHexChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnBinaryFieldSpecChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnScaleTextChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnOffsetTextChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }
    partial void OnXAxisModeChanged(string value)
    {
        OnPropertyChanged(nameof(XAxisModeIndex));
        if (!_suppressApply) ApplyAndPersist(save: true);
    }
    partial void OnMaxPointsChanged(int value)
    {
        var clamped = Math.Clamp(value, 20, PlotDataBuffer.MaxSamplesPerChannel);
        if (clamped != value) { MaxPoints = clamped; return; }
        EnsurePointCountOption(value);
        if (!_suppressApply)
        {
            ApplyAndPersist(save: true);
        }
    }
    partial void OnLockYAxisChanged(bool value) => UpdateRange();
    partial void OnMinimumTextChanged(string value) => UpdateRange();
    partial void OnMaximumTextChanged(string value) => UpdateRange();

    private void UpdateRange()
    {
        if (_suppressApply) return;
        PlotYRange? next = null;
        if (LockYAxis)
        {
            if (!double.TryParse(MinimumText, NumberStyles.Float, CultureInfo.InvariantCulture, out var minimum)
                || !double.TryParse(MaximumText, NumberStyles.Float, CultureInfo.InvariantCulture, out var maximum)
                || new PlotYRange(minimum, maximum) is not { IsValid: true } valid)
            {
                HasRangeError = true;
                return;
            }
            next = valid;
        }

        HasRangeError = false;
        if (FixedRange == next) return;
        FixedRange = next;
        _saveSettings();
    }

    partial void OnShowPointMarkersChanged(bool value)
    {
        if (!_suppressApply)
        {
            _saveSettings();
        }
    }
    partial void OnPointMarkerRadiusChanged(double value)
    {
        if (!double.IsFinite(value))
        {
            PointMarkerRadius = 2.5;
            return;
        }

        var clamped = Math.Clamp(value, 1.5, 6.5);
        if (Math.Abs(clamped - value) > 1e-6)
        {
            PointMarkerRadius = clamped;
            return;
        }

        if (!_suppressApply)
        {
            _saveSettings();
        }
    }
    partial void OnTestSampleInputChanged(string value) => RecomputeTestPreview();

    private void NotifyModeProperties()
    {
        OnPropertyChanged(nameof(IsAutoMode));
        OnPropertyChanged(nameof(IsRegexMode));
        OnPropertyChanged(nameof(IsDelimiterMode));
        OnPropertyChanged(nameof(IsBinaryMode));
        OnPropertyChanged(nameof(IsScanfMode));
        OnPropertyChanged(nameof(IsJsonMode));
    }

    private void ApplyAndPersist(bool save)
    {
        var cfg = BuildConfig();
        ValidationError = _engine.UpdateConfig(cfg) ?? string.Empty;
        OnPropertyChanged(nameof(HasValidationError));
        RecomputeTestPreview();
        if (save)
        {
            _saveSettings();
        }
    }

    private void RecomputeTestPreview(PlotExtractorConfig? config = null)
    {
        // Reuse the engine's already-compiled plan when previewing live state (avoids double Regex compilation per keystroke).
        var (points, err) = config is null
            ? _engine.TestExtractWithCurrentPlan(TestSampleInput)
            : PlotExtractorEngine.TestExtract(config, TestSampleInput);
        if (!string.IsNullOrEmpty(err))
        {
            TestPreviewText = err;
            return;
        }

        if (points.Count == 0)
        {
            TestPreviewText = LocalizationService.IsChinese ? "无匹配数值" : "No matching values";
            return;
        }

        TestPreviewText = "→ " + string.Join("  ", points.Select(p =>
            string.Create(CultureInfo.InvariantCulture, $"{p.Name}={p.Value:G6}")));
    }

    public void Dispose()
    {
        LocalizationService.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, string e)
    {
        OnPropertyChanged(nameof(ModeOptions));
        RecomputeTestPreview();
    }
}
