using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Plotting;

namespace HaGemiSerial.App.ViewModels.Features;

public sealed record PlotPreviewChipItem(int ChannelIndex, string Name, string ValueText, IBrush ColorBrush);

/// <summary>
/// Represents one independent extraction rule inside <see cref="PlotExtractorViewModel"/>.
/// Multiple enabled rules are evaluated independently against every incoming frame so mixed
/// telemetry formats (e.g. key=value + JSON + binary HEX) can be plotted together on one chart.
/// </summary>
public sealed partial class PlotExtractRuleItemViewModel : ViewModelBase
{
    private readonly Action<PlotExtractRuleItemViewModel> _onMetaChanged;
    private PlotExtractRule _rule;
    private bool _suppressMetaChanged;

    public PlotExtractRuleItemViewModel(
        PlotExtractRule rule,
        int ordinal,
        Action<PlotExtractRuleItemViewModel> onMetaChanged)
    {
        Id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id;
        _onMetaChanged = onMetaChanged;
        _ordinal = ordinal;
        _name = rule.Name ?? string.Empty;
        _isEnabled = rule.IsEnabled;
        _rule = rule with { Id = Id, Name = _name, IsEnabled = _isEnabled };
    }

    public string Id { get; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(BadgeText)), NotifyPropertyChangedFor(nameof(DisplayTitle))]
    private int _ordinal;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(DisplayTitle))]
    private string _name = string.Empty;

    [ObservableProperty]
    private bool _isEnabled = true;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))]
    private string _validationError = string.Empty;

    public bool HasError => !string.IsNullOrEmpty(ValidationError);
    public string BadgeText => $"#{Ordinal}";
    public string ModeShortLabel => FormatModeShort(_rule.Mode);
    public string DisplayTitle => string.IsNullOrWhiteSpace(Name) ? BuildDefaultSummary(_rule) : Name;

    public PlotExtractRule SnapshotRule() => _rule with { Id = Id, Name = Name?.Trim() ?? string.Empty, IsEnabled = IsEnabled };

    public void UpdateRuleFields(PlotExtractRule updated)
    {
        _rule = updated with { Id = Id, Name = Name?.Trim() ?? string.Empty, IsEnabled = IsEnabled };
        OnPropertyChanged(nameof(ModeShortLabel));
        OnPropertyChanged(nameof(DisplayTitle));
    }

    public void SetNameQuiet(string value)
    {
        if (string.Equals(Name, value, StringComparison.Ordinal)) return;
        _suppressMetaChanged = true;
        try
        {
            Name = value;
        }
        finally
        {
            _suppressMetaChanged = false;
        }
    }

    public void RefreshLocalizedSummary()
    {
        OnPropertyChanged(nameof(ModeShortLabel));
        OnPropertyChanged(nameof(DisplayTitle));
    }

    partial void OnIsEnabledChanged(bool value)
    {
        _rule = _rule with { IsEnabled = value };
        if (!_suppressMetaChanged) _onMetaChanged(this);
    }

    partial void OnNameChanged(string value)
    {
        _rule = _rule with { Name = value?.Trim() ?? string.Empty };
        if (!_suppressMetaChanged) _onMetaChanged(this);
    }

    private static string FormatModeShort(PlotExtractMode mode)
    {
        var zh = LocalizationService.IsChinese;
        return mode switch
        {
            PlotExtractMode.Auto => zh ? "自动" : "Auto",
            PlotExtractMode.Regex => zh ? "正则" : "Regex",
            PlotExtractMode.Delimiter => zh ? "分隔符" : "CSV",
            PlotExtractMode.Binary => zh ? "二进制" : "HEX",
            PlotExtractMode.Scanf => "scanf",
            PlotExtractMode.Json => "JSON",
            _ => "Auto",
        };
    }

    private static string BuildDefaultSummary(PlotExtractRule rule)
    {
        var detail = rule.Mode switch
        {
            PlotExtractMode.Auto => string.IsNullOrWhiteSpace(rule.KeyFilter) ? (LocalizationService.IsChinese ? "全部数值" : "All numbers") : rule.KeyFilter,
            PlotExtractMode.Regex => rule.RegexPattern,
            PlotExtractMode.Delimiter => $"[{rule.ColumnIndices}]",
            PlotExtractMode.Binary => string.IsNullOrWhiteSpace(rule.BinaryHeaderHex) ? rule.BinaryFieldSpec : $"{rule.BinaryHeaderHex} · {rule.BinaryFieldSpec}",
            PlotExtractMode.Scanf => rule.ScanfFormat,
            PlotExtractMode.Json => string.IsNullOrWhiteSpace(rule.JsonPaths) ? (LocalizationService.IsChinese ? "自动提取" : "Auto fields") : rule.JsonPaths,
            _ => string.Empty,
        };
        return string.IsNullOrWhiteSpace(detail) ? FormatModeShort(rule.Mode) : detail.Trim();
    }
}

/// <summary>
/// Owns user-customizable waveform extraction rules (supporting multiple independent rules across
/// Auto, Regex, Delimiter columns, Binary/HEX offsets, C scanf formats and JSON paths) with live
/// validation, one-click presets and real-time sample preview.
/// </summary>
public sealed partial class PlotExtractorViewModel : ViewModelBase, IDisposable
{
    public const int MaxRules = 8;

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
    private bool _isDarkTheme = true;

    public PlotExtractorViewModel(PlotExtractorEngine engine, Action saveSettings)
    {
        _engine = engine;
        _saveSettings = saveSettings;
        LocalizationService.LanguageChanged += OnLanguageChanged;
        EnsureInitialRule();
        RecomputeTestPreview();
    }

    public ObservableCollection<PlotExtractRuleItemViewModel> Rules { get; } = [];
    public ObservableCollection<PlotPreviewChipItem> PreviewChips { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRulesTab), nameof(IsDisplayTab), nameof(IsTestTab))]
    private int _activeConfigTabIndex;
    [ObservableProperty] private PlotExtractRuleItemViewModel? _selectedRule;
    [ObservableProperty] private string _ruleName = string.Empty;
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
    [ObservableProperty] private bool _showAreaFill = true;
    [ObservableProperty] private bool _isStepLine;
    [ObservableProperty] private bool _isStackedLayout;
    [ObservableProperty] private bool _showRightEdgeValues = true;
    [ObservableProperty] private bool _lockYAxis;
    [ObservableProperty] private string _minimumText = "0";
    [ObservableProperty] private string _maximumText = "5";
    [ObservableProperty] private bool _hasRangeError;
    [ObservableProperty] private PlotYRange? _fixedRange;
    [ObservableProperty] private double _pointMarkerRadius = 2.5;
    [ObservableProperty] private string _testSampleInput = "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820";
    [ObservableProperty] private string _validationError = string.Empty;
    [ObservableProperty] private string _testPreviewText = string.Empty;
    [ObservableProperty] private bool _hasPreviewMatches;
    [ObservableProperty] private string _previewMatchSummary = string.Empty;
    [ObservableProperty] private string _xAxisMode = "Samples";

    public bool IsRulesTab => ActiveConfigTabIndex == 0;
    public bool IsDisplayTab => ActiveConfigTabIndex == 1;
    public bool IsTestTab => ActiveConfigTabIndex == 2;
    public bool IsSamplesAxis => XAxisMode == "Samples";
    public bool IsRelativeTimeAxis => XAxisMode == "RelativeTime";
    public bool IsTimestampAxis => XAxisMode == "Timestamp";
    public bool IsMaxPoints50 => MaxPoints == 50;
    public bool IsMaxPoints200 => MaxPoints == 200;
    public bool IsMaxPoints600 => MaxPoints == 600;
    public bool IsMaxPoints1200 => MaxPoints == 1200;
    public bool IsMaxPoints4000 => MaxPoints == 4000;

    public bool CanAddRule => Rules.Count < MaxRules;
    public bool CanRemoveRule => Rules.Count > 1;
    public bool HasMultipleRules => Rules.Count > 1;
    public string RulesCountSummary => LocalizationService.IsChinese
        ? $"{Rules.Count(r => r.IsEnabled)}/{Rules.Count} 条启用"
        : $"{Rules.Count(r => r.IsEnabled)}/{Rules.Count} enabled";

    [RelayCommand]
    public void SelectConfigTab(string? tabIndex)
    {
        if (int.TryParse(tabIndex, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
        {
            ActiveConfigTabIndex = Math.Clamp(idx, 0, 2);
        }
    }

    [RelayCommand]
    public void SelectExtractMode(string? modeIndex)
    {
        if (int.TryParse(modeIndex, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
        {
            SelectedModeIndex = Math.Clamp(idx, 0, ModeOptions.Length - 1);
        }
    }

    [RelayCommand]
    public void SetStackedLayout(string? stacked)
    {
        if (bool.TryParse(stacked, out var val)) IsStackedLayout = val;
    }

    [RelayCommand]
    public void ToggleStackedLayout() => IsStackedLayout = !IsStackedLayout;

    [RelayCommand]
    public void SetXAxisMode(string? mode)
    {
        if (!string.IsNullOrWhiteSpace(mode) && XAxisModeOptions.Contains(mode))
        {
            XAxisMode = mode;
        }
    }

    [RelayCommand]
    public void SetWindowPoints(string? value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pts))
        {
            MaxPoints = pts;
        }
    }

    [RelayCommand]
    public void SetLockYAxis(string? locked)
    {
        if (bool.TryParse(locked, out var val)) LockYAxis = val;
    }

    [RelayCommand]
    public void LoadSampleTemplate(string? kind)
    {
        TestSampleInput = kind switch
        {
            "json" => """{"temp": 25.4, "imu": {"pitch": -3.12, "roll": 1.05}}""",
            "hex" => "AA 55 EE 09 E5 0C",
            "mixed" => "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820\n{\"temp\": 26.1, \"imu\": {\"pitch\": -2.4}}\nAA 55 EE 09 E5 0C",
            _ => "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820",
        };
    }

    public void UpdateTheme(bool isDarkTheme)
    {
        if (_isDarkTheme == isDarkTheme) return;
        _isDarkTheme = isDarkTheme;
        RecomputeTestPreview();
    }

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

    private void EnsureInitialRule()
    {
        if (Rules.Count > 0) return;
        var initial = new PlotExtractRuleItemViewModel(new PlotExtractRule { Id = "rule-1" }, 1, OnRuleItemMetaChanged);
        initial.IsSelected = true;
        Rules.Add(initial);
        SelectedRule = initial;
        NotifyRuleCollectionState();
    }

    private void OnRuleItemMetaChanged(PlotExtractRuleItemViewModel item)
    {
        if (_suppressApply) return;
        if (ReferenceEquals(item, SelectedRule) && !string.Equals(RuleName, item.Name, StringComparison.Ordinal))
        {
            _suppressApply = true;
            try { RuleName = item.Name; }
            finally { _suppressApply = false; }
        }
        OnPropertyChanged(nameof(RulesCountSummary));
        ApplyAndPersist(save: true);
    }

    private void NotifyRuleCollectionState()
    {
        OnPropertyChanged(nameof(CanAddRule));
        OnPropertyChanged(nameof(CanRemoveRule));
        OnPropertyChanged(nameof(HasMultipleRules));
        OnPropertyChanged(nameof(RulesCountSummary));
    }

    private void RenumberRules()
    {
        for (var i = 0; i < Rules.Count; i++)
        {
            Rules[i].Ordinal = i + 1;
            Rules[i].IsSelected = ReferenceEquals(Rules[i], SelectedRule);
        }
    }

    private void HydrateEditorFromRule(PlotExtractRuleItemViewModel item)
    {
        var rule = item.SnapshotRule();
        _suppressApply = true;
        try
        {
            RuleName = rule.Name ?? string.Empty;
            SelectedModeIndex = Math.Clamp((int)rule.Mode, 0, ModeOptions.Length - 1);
            KeyFilter = rule.KeyFilter ?? string.Empty;
            RegexPattern = string.IsNullOrWhiteSpace(rule.RegexPattern)
                ? @"TEMP=(?<temp>[+-]?\d+(?:\.\d+)?)\D+VOLT=(?<volt>[+-]?\d+(?:\.\d+)?)"
                : rule.RegexPattern;
            ScanfFormat = string.IsNullOrWhiteSpace(rule.ScanfFormat)
                ? "TEMP=%fC VOLT=%fV"
                : rule.ScanfFormat;
            JsonPaths = rule.JsonPaths ?? string.Empty;
            Delimiter = string.IsNullOrEmpty(rule.Delimiter) ? "," : rule.Delimiter;
            ColumnIndices = string.IsNullOrWhiteSpace(rule.ColumnIndices) ? "0, 1" : rule.ColumnIndices;
            ChannelNames = rule.ChannelNames ?? string.Empty;
            BinaryHeaderHex = rule.BinaryHeaderHex ?? string.Empty;
            BinaryFieldSpec = string.IsNullOrWhiteSpace(rule.BinaryFieldSpec)
                ? "CH1@0:f32le, CH2@4:f32le"
                : rule.BinaryFieldSpec;
            ScaleText = rule.Scale.ToString(CultureInfo.InvariantCulture);
            OffsetText = rule.Offset.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
    }

    private PlotExtractRule CaptureEditorRule(string id, bool isEnabled)
    {
        var scale = double.TryParse(ScaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && double.IsFinite(s)
            ? s
            : 1.0;
        var offset = double.TryParse(OffsetText, NumberStyles.Float, CultureInfo.InvariantCulture, out var o) && double.IsFinite(o)
            ? o
            : 0.0;

        return new PlotExtractRule
        {
            Id = id,
            Name = RuleName?.Trim() ?? string.Empty,
            IsEnabled = isEnabled,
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
        };
    }

    private void SyncSelectedRuleFromEditor()
    {
        EnsureInitialRule();
        if (SelectedRule is not { } current) return;
        current.SetNameQuiet(RuleName ?? string.Empty);
        current.UpdateRuleFields(CaptureEditorRule(current.Id, current.IsEnabled));
    }

    [RelayCommand]
    public void SelectRule(PlotExtractRuleItemViewModel? item)
    {
        if (item is null || !Rules.Contains(item) || ReferenceEquals(SelectedRule, item)) return;
        SyncSelectedRuleFromEditor();
        SelectedRule = item;
        RenumberRules();
        HydrateEditorFromRule(item);
    }

    [RelayCommand]
    public void AddRule()
    {
        if (Rules.Count >= MaxRules) return;
        SyncSelectedRuleFromEditor();
        var nextRule = new PlotExtractRule
        {
            Id = Guid.NewGuid().ToString("N"),
            IsEnabled = true,
            Mode = PlotExtractMode.Auto,
        };
        var item = new PlotExtractRuleItemViewModel(nextRule, Rules.Count + 1, OnRuleItemMetaChanged);
        Rules.Add(item);
        SelectedRule = item;
        RenumberRules();
        HydrateEditorFromRule(item);
        NotifyRuleCollectionState();
        ApplyAndPersist(save: true);
    }

    [RelayCommand]
    public void DuplicateRule(PlotExtractRuleItemViewModel? item)
    {
        if (Rules.Count >= MaxRules) return;
        SyncSelectedRuleFromEditor();
        var source = item ?? SelectedRule;
        if (source is null) return;
        var cloned = source.SnapshotRule() with
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = string.IsNullOrWhiteSpace(source.Name) ? string.Empty : $"{source.Name} (2)",
        };
        var copyItem = new PlotExtractRuleItemViewModel(cloned, Rules.Count + 1, OnRuleItemMetaChanged);
        Rules.Add(copyItem);
        SelectedRule = copyItem;
        RenumberRules();
        HydrateEditorFromRule(copyItem);
        NotifyRuleCollectionState();
        ApplyAndPersist(save: true);
    }

    [RelayCommand]
    public void RemoveRule(PlotExtractRuleItemViewModel? item)
    {
        if (item is null || Rules.Count <= 1) return;
        var idx = Rules.IndexOf(item);
        if (idx < 0) return;

        var removingSelected = ReferenceEquals(item, SelectedRule);
        Rules.RemoveAt(idx);
        if (removingSelected)
        {
            var nextIdx = Math.Clamp(idx, 0, Rules.Count - 1);
            SelectedRule = Rules[nextIdx];
            HydrateEditorFromRule(SelectedRule);
        }

        RenumberRules();
        NotifyRuleCollectionState();
        ApplyAndPersist(save: true);
    }

    public void LoadFrom(PlotExtractorConfig? config)
    {
        var cfg = config ?? new PlotExtractorConfig();
        _suppressApply = true;
        try
        {
            Rules.Clear();
            var effective = cfg.GetEffectiveRules();
            for (var i = 0; i < effective.Count && i < MaxRules; i++)
            {
                var r = effective[i] ?? new PlotExtractRule();
                Rules.Add(new PlotExtractRuleItemViewModel(r, i + 1, OnRuleItemMetaChanged));
            }
            if (Rules.Count == 0)
            {
                Rules.Add(new PlotExtractRuleItemViewModel(new PlotExtractRule { Id = "rule-1" }, 1, OnRuleItemMetaChanged));
            }

            SelectedRule = Rules[0];
            RenumberRules();

            var maxPoints = Math.Clamp(cfg.MaxPoints <= 0 ? 600 : cfg.MaxPoints, 20, PlotDataBuffer.MaxSamplesPerChannel);
            EnsurePointCountOption(maxPoints);
            MaxPoints = maxPoints;
            ShowPointMarkers = cfg.ShowPointMarkers;
            ShowAreaFill = cfg.ShowAreaFill;
            IsStepLine = cfg.IsStepLine;
            IsStackedLayout = cfg.IsStackedLayout;
            ShowRightEdgeValues = cfg.ShowRightEdgeValues;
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

        HydrateEditorFromRule(Rules[0]);
        NotifyRuleCollectionState();
        ApplyAndPersist(save: false);
    }

    public PlotExtractorConfig BuildConfig()
    {
        SyncSelectedRuleFromEditor();
        var ruleList = Rules.Select(r => r.SnapshotRule()).ToList();
        var primary = ruleList.Count > 0 ? ruleList[0] : new PlotExtractRule();
        var persistRules = ruleList.Count > 1 || !primary.IsEnabled || !string.IsNullOrWhiteSpace(primary.Name);

        return new PlotExtractorConfig
        {
            Mode = primary.Mode,
            KeyFilter = primary.KeyFilter,
            RegexPattern = primary.RegexPattern,
            ScanfFormat = primary.ScanfFormat,
            JsonPaths = primary.JsonPaths,
            Delimiter = primary.Delimiter,
            ColumnIndices = primary.ColumnIndices,
            ChannelNames = primary.ChannelNames,
            BinaryHeaderHex = primary.BinaryHeaderHex,
            BinaryFieldSpec = primary.BinaryFieldSpec,
            Scale = primary.Scale,
            Offset = primary.Offset,
            MaxPoints = Math.Clamp(MaxPoints, 20, PlotDataBuffer.MaxSamplesPerChannel),
            ShowPointMarkers = ShowPointMarkers,
            ShowAreaFill = ShowAreaFill,
            IsStepLine = IsStepLine,
            IsStackedLayout = IsStackedLayout,
            ShowRightEdgeValues = ShowRightEdgeValues,
            FixedRange = FixedRange,
            XAxisMode = XAxisMode,
            PointMarkerRadius = double.IsFinite(PointMarkerRadius)
                ? Math.Clamp(PointMarkerRadius, 1.5, 6.5)
                : 2.5,
            Rules = persistRules ? ruleList : null,
        };
    }

    private void UpdatePresetSample(string sample)
    {
        if (Rules.Count <= 1 || string.IsNullOrWhiteSpace(TestSampleInput))
        {
            TestSampleInput = sample;
            return;
        }

        if (!TestSampleInput.Contains(sample, StringComparison.Ordinal))
        {
            TestSampleInput = $"{TestSampleInput.TrimEnd()}\n{sample}";
        }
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
            UpdatePresetSample("VOLT=3.301 CURR=0.125");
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
            UpdatePresetSample("[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820");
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
            UpdatePresetSample("[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820");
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
            UpdatePresetSample("IMU,12.34,-5.67,98.1");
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
            UpdatePresetSample("AA 55 EE 09 E5 0C");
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
            UpdatePresetSample("[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820");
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
            UpdatePresetSample("""{"temp": 25.4, "imu": {"pitch": -3.12, "roll": 1.05}}""");
        }
        finally
        {
            _suppressApply = false;
        }

        NotifyModeProperties();
        ApplyAndPersist(save: true);
    }

    partial void OnRuleNameChanged(string value) { if (!_suppressApply) ApplyAndPersist(save: true); }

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
        OnPropertyChanged(nameof(IsSamplesAxis));
        OnPropertyChanged(nameof(IsRelativeTimeAxis));
        OnPropertyChanged(nameof(IsTimestampAxis));
        if (!_suppressApply) ApplyAndPersist(save: true);
    }
    partial void OnMaxPointsChanged(int value)
    {
        var clamped = Math.Clamp(value, 20, PlotDataBuffer.MaxSamplesPerChannel);
        if (clamped != value) { MaxPoints = clamped; return; }
        EnsurePointCountOption(value);
        OnPropertyChanged(nameof(IsMaxPoints50));
        OnPropertyChanged(nameof(IsMaxPoints200));
        OnPropertyChanged(nameof(IsMaxPoints600));
        OnPropertyChanged(nameof(IsMaxPoints1200));
        OnPropertyChanged(nameof(IsMaxPoints4000));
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
    partial void OnShowAreaFillChanged(bool value)
    {
        if (!_suppressApply)
        {
            _saveSettings();
        }
    }
    partial void OnIsStepLineChanged(bool value)
    {
        if (!_suppressApply)
        {
            _saveSettings();
        }
    }
    partial void OnIsStackedLayoutChanged(bool value)
    {
        if (!_suppressApply)
        {
            _saveSettings();
        }
    }
    partial void OnShowRightEdgeValuesChanged(bool value)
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
        var ruleErrors = _engine.RuleValidationErrors;
        for (var i = 0; i < Rules.Count; i++)
        {
            Rules[i].ValidationError = i < ruleErrors.Count ? (ruleErrors[i] ?? string.Empty) : string.Empty;
        }
        OnPropertyChanged(nameof(HasValidationError));
        OnPropertyChanged(nameof(RulesCountSummary));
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

        PreviewChips.Clear();
        if (!string.IsNullOrEmpty(err))
        {
            HasPreviewMatches = false;
            PreviewMatchSummary = LocalizationService.IsChinese ? "规则语法错误" : "Rule syntax error";
            TestPreviewText = err;
            return;
        }

        if (points.Count == 0)
        {
            HasPreviewMatches = false;
            PreviewMatchSummary = LocalizationService.IsChinese ? "未匹配到数值" : "No matching values";
            TestPreviewText = LocalizationService.IsChinese ? "无匹配数值" : "No matching values";
            return;
        }

        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (!seen.TryGetValue(p.Name, out var chIdx))
            {
                chIdx = seen.Count;
                seen[p.Name] = chIdx;
            }
            var valText = p.Value.ToString("G6", CultureInfo.InvariantCulture);
            PreviewChips.Add(new PlotPreviewChipItem(chIdx, p.Name, valText, SerialPlotterControl.GetChannelBrush(chIdx, _isDarkTheme)));
        }

        HasPreviewMatches = true;
        PreviewMatchSummary = LocalizationService.IsChinese
            ? $"✓ 提取 {points.Count} 项 · {seen.Count} 通道"
            : $"✓ {points.Count} values · {seen.Count} ch";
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
        OnPropertyChanged(nameof(RulesCountSummary));
        for (var i = 0; i < Rules.Count; i++) Rules[i].RefreshLocalizedSummary();
        RecomputeTestPreview();
    }
}
