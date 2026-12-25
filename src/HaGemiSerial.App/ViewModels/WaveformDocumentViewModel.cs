using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels.Features;
using HaGemiSerial.Core.Plotting;

namespace HaGemiSerial.App.ViewModels;

public sealed record WaveformDataSourceOption(string Id, string Label)
{
    public const string ActiveSessionId = "__active__";
    public const string AllSessionsId = "__all__";
}

public sealed partial class WaveformChannelStatItem : ViewModelBase
{
    public int ChannelIndex { get; set; }
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private IBrush _colorBrush = Brushes.LightSeaGreen;
    [ObservableProperty] private bool _isVisible = true;
    [ObservableProperty] private bool _isSolo;
    [ObservableProperty] private string _latestText = "—";
    [ObservableProperty] private string _minText = "—";
    [ObservableProperty] private string _maxText = "—";
    [ObservableProperty] private string _avgText = "—";
    [ObservableProperty] private string _vppText = "—";
    [ObservableProperty] private string _rateText = "—";
    [ObservableProperty] private int _sampleCount;
}

public sealed partial class WaveformCursorDeltaItem : ViewModelBase
{
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private IBrush _colorBrush = Brushes.LightSeaGreen;
    [ObservableProperty] private string _summaryText = string.Empty;
}

/// <summary>
/// First-class workspace waveform view peer to <see cref="SessionDocumentViewModel"/>.
/// Supports independent data source selection (focused port, specific serial port, or all ports),
/// independent extraction rules, retain-all sample history, and multi-instance split-pane layout.
/// </summary>
public sealed partial class WaveformDocumentViewModel : WorkspaceDocumentViewModel, IDisposable
{
    private static readonly IBrush BrushWaveformLive = new SolidColorBrush(Color.Parse("#4EC9B0")).ToImmutable();
    private static readonly IBrush BrushWaveformPaused = new SolidColorBrush(Color.Parse("#E89B3C")).ToImmutable();

    private readonly Action<WaveformDocumentViewModel> _onCloseRequested;
    private readonly Func<string, string> _resolveSourceLabel;
    private readonly Lock _ingress = new();
    private readonly HashSet<string> _hiddenChannelNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PlotChannelStats> _statsScratch = [];
    private string? _activeSessionId;
    private string? _targetSessionId;
    private PlotViewportState? _viewport;
    private PlotCursorReadout? _lastCursorReadout;
    private long _generation;
    private bool _paused;
    private bool _disposed;

    public WaveformDocumentViewModel(
        int instanceNumber,
        PlotExtractorConfig initialConfig,
        Action onConfigChanged,
        Action<WaveformDocumentViewModel> onCloseRequested,
        Func<string, string> resolveSourceLabel,
        string? initialSourceSessionId = null)
    {
        InstanceNumber = instanceNumber;
        Id = $"Waveform_{Guid.NewGuid():N}";
        _onCloseRequested = onCloseRequested;
        _resolveSourceLabel = resolveSourceLabel;

        Extractor = new PlotExtractorViewModel(ExtractorEngine, onConfigChanged);
        Extractor.LoadFrom(initialConfig);

        StatusDotBrush = BrushWaveformLive;
        _sourceSessionId = string.IsNullOrWhiteSpace(initialSourceSessionId)
            ? WaveformDataSourceOption.ActiveSessionId
            : initialSourceSessionId;
        _targetSessionId = ResolveTarget();

        LocalizationService.LanguageChanged += OnLanguageChanged;
        RefreshSourceLabel();
        UpdateViewportSummary();
    }

    public int InstanceNumber { get; }
    public override string Id { get; }
    public override bool IsWaveform => true;

    public PlotDataBuffer PlotData { get; } = new();
    public PlotExtractorEngine ExtractorEngine { get; } = new();
    public PlotExtractorViewModel Extractor { get; }
    public ObservableCollection<WaveformChannelStatItem> Channels { get; } = [];
    public ObservableCollection<WaveformCursorDeltaItem> CursorDeltas { get; } = [];

    public event EventHandler? RequestPlotRefresh;
    public event EventHandler? RequestResetView;
    public event EventHandler? RequestFollowLatest;
    public event EventHandler? RequestResetCursors;
    public event EventHandler<double>? RequestZoomX;

    [ObservableProperty] private string _sourceSessionId = WaveformDataSourceOption.ActiveSessionId;
    [ObservableProperty] private string _sourceLabel = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LiveBadgeText))] private bool _isPaused;
    [ObservableProperty] private bool _isAutoFollow = true;
    [ObservableProperty] private bool _isZoomed;
    [ObservableProperty] private int _totalSampleCount;
    [ObservableProperty] private int _channelCount;
    [ObservableProperty] private string _viewportSummary = string.Empty;
    [ObservableProperty] private uint _hiddenChannelMask;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowChannelStatsBar))] private bool _showChannelPanel = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowChannelStatsBar))] private bool _hasChannels;
    [ObservableProperty] private bool _hasAnyHiddenChannel;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowCursorReadoutBar))] private bool _showCursors;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowCursorReadoutBar))] private bool _hasCursorReadout;
    [ObservableProperty] private string _cursorHeaderSummary = string.Empty;
    [ObservableProperty] private bool _isDarkTheme = true;

    public bool ShowChannelStatsBar => ShowChannelPanel && HasChannels;
    public bool ShowCursorReadoutBar => ShowCursors && HasCursorReadout;
    public string LiveBadgeText => IsPaused
        ? (LocalizationService.IsChinese ? "已暂停" : "PAUSED")
        : "LIVE";

    public string BaseTitle => LocalizationService.IsChinese
        ? $"波形 #{InstanceNumber}"
        : $"Waveform #{InstanceNumber}";

    public override string TabDisplayLabel => string.IsNullOrWhiteSpace(SourceLabel)
        ? BaseTitle
        : $"{BaseTitle} · {SourceLabel}";

    public bool IsAutoExtractMode => ExtractorEngine.HasAutoRule;

    private string? ResolveTarget() => SourceSessionId == WaveformDataSourceOption.ActiveSessionId
        ? _activeSessionId : SourceSessionId;

    internal void SetActiveSession(string? sessionId)
    {
        _activeSessionId = sessionId;
        if (_targetSessionId != ResolveTarget()) ClearPlotter();
    }

    private bool Accepts(string sessionId) => !_paused && !_disposed &&
        (_targetSessionId == WaveformDataSourceOption.AllSessionsId || _targetSessionId == sessionId);

    [ThreadStatic]
    private static List<(string Name, double Value)>? t_extractScratch;

    internal void ProcessRxFrame(string sessionId, ReadOnlySpan<byte> frame)
    {
        long generation;
        PlotExtractorEngine.ExtractionSnapshot snapshot;
        lock (_ingress)
        {
            if (!Accepts(sessionId)) return;
            generation = _generation;
            snapshot = ExtractorEngine.Capture();
        }

        var scratch = t_extractScratch ??= new List<(string Name, double Value)>(8);
        snapshot.ExtractBatchInto(frame, scratch);
        if (scratch.Count == 0) return;
        lock (_ingress)
        {
            if (generation == _generation) PlotData.FeedBatch(scratch, DateTimeOffset.UtcNow);
        }
    }

    internal void FeedProtocolValue(string sessionId, string name, double value)
    {
        lock (_ingress)
        {
            if (Accepts(sessionId) && IsAutoExtractMode) PlotData.FeedNamedValue(name, value);
        }
    }

    partial void OnSourceSessionIdChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            SourceSessionId = WaveformDataSourceOption.ActiveSessionId;
            return;
        }
        if (_targetSessionId != ResolveTarget()) ClearPlotter();
        RefreshSourceLabel();
    }

    partial void OnIsPausedChanged(bool value)
    {
        lock (_ingress)
        {
            _paused = value;
            _generation++;
        }
        StatusDotBrush = value ? BrushWaveformPaused : BrushWaveformLive;
        UpdateViewportSummary();
    }

    public void RefreshSourceLabel()
    {
        SourceLabel = _resolveSourceLabel(SourceSessionId);
        OnPropertyChanged(nameof(BaseTitle));
        OnPropertyChanged(nameof(TabDisplayLabel));
    }

    private long _lastDispatchedPlotVersion = -1;
    private long _lastStatsPlotVersion = -1;
    internal bool HasPendingRenderData => PlotData.Version != _lastDispatchedPlotVersion;
    internal bool HasPendingStatsData => PlotData.Version != _lastStatsPlotVersion || Channels.Count != PlotData.ChannelCount;

    partial void OnShowChannelPanelChanged(bool value)
    {
        if (value)
        {
            _lastStatsPlotVersion = -1;
            RefreshStatsTick();
        }
    }

    public void RefreshPlotFrame()
    {
        _lastDispatchedPlotVersion = PlotData.Version;
        RequestPlotRefresh?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshStatsTick()
    {
        var plotVer = PlotData.Version;
        if (plotVer == _lastStatsPlotVersion && Channels.Count == PlotData.ChannelCount)
        {
            return;
        }

        _lastStatsPlotVersion = plotVer;
        var samples = PlotData.MaxSampleCount;
        var channels = PlotData.ChannelCount;
        if (samples != TotalSampleCount || channels != ChannelCount)
        {
            TotalSampleCount = samples;
            ChannelCount = channels;
            UpdateViewportSummary();
        }

        SyncChannelStats();
    }

    public void UpdateTheme(bool isDarkTheme)
    {
        if (IsDarkTheme == isDarkTheme) return;
        IsDarkTheme = isDarkTheme;
        _lastStatsPlotVersion = -1;
        Extractor.UpdateTheme(isDarkTheme);
        for (var i = 0; i < Channels.Count; i++)
        {
            Channels[i].ColorBrush = SerialPlotterControl.GetChannelBrush(Channels[i].ChannelIndex, isDarkTheme);
        }
        if (_lastCursorReadout is not null)
        {
            UpdateCursorReadout(_lastCursorReadout);
        }
    }

    private void SyncChannelStats()
    {
        PlotData.SnapshotChannelStats(_statsScratch);
        var count = _statsScratch.Count;
        HasChannels = count > 0;

        while (Channels.Count > count)
        {
            Channels.RemoveAt(Channels.Count - 1);
        }

        var formatStats = ShowChannelPanel;
        for (var i = 0; i < count; i++)
        {
            var stat = _statsScratch[i];
            var created = i >= Channels.Count;
            if (created)
            {
                Channels.Add(new WaveformChannelStatItem());
            }

            var item = Channels[i];
            item.ChannelIndex = stat.ChannelIndex;
            item.Name = stat.Name;
            item.ColorBrush = SerialPlotterControl.GetChannelBrush(stat.ChannelIndex, IsDarkTheme);
            item.SampleCount = stat.SampleCount;
            if (formatStats || created)
            {
                item.LatestText = FormatStatNumber(stat.Latest);
                item.MinText = FormatCompactStatNumber(stat.Min);
                item.MaxText = FormatCompactStatNumber(stat.Max);
                item.AvgText = FormatCompactStatNumber(stat.Average);
                item.VppText = FormatCompactStatNumber(stat.PeakToPeak);
                item.RateText = FormatRate(stat.SampleRateHz);
            }
        }

        RecomputeHiddenChannelMask(refreshPlot: false);
    }

    private void RecomputeHiddenChannelMask(bool refreshPlot)
    {
        uint mask = 0;
        var visibleCount = 0;
        var hiddenCount = 0;
        for (var i = 0; i < Channels.Count; i++)
        {
            var isVisible = !_hiddenChannelNames.Contains(Channels[i].Name);
            Channels[i].IsVisible = isVisible;
            if (isVisible)
            {
                visibleCount++;
            }
            else
            {
                hiddenCount++;
                if (i < 32) mask |= 1u << i;
            }
        }

        for (var i = 0; i < Channels.Count; i++)
        {
            Channels[i].IsSolo = Channels.Count > 1 && visibleCount == 1 && Channels[i].IsVisible;
        }

        HasAnyHiddenChannel = hiddenCount > 0;
        if (HiddenChannelMask != mask)
        {
            HiddenChannelMask = mask;
            if (refreshPlot) RequestPlotRefresh?.Invoke(this, EventArgs.Empty);
        }
        else if (refreshPlot)
        {
            RequestPlotRefresh?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    public void ToggleChannelPanel() => ShowChannelPanel = !ShowChannelPanel;

    [RelayCommand]
    public void ToggleChannelVisibility(string? channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName)) return;
        if (!_hiddenChannelNames.Add(channelName))
        {
            _hiddenChannelNames.Remove(channelName);
        }

        if (Channels.Count == 0) SyncChannelStats();
        RecomputeHiddenChannelMask(refreshPlot: true);
    }

    public void ToggleChannelByIndex(int channelIndex)
    {
        if (Channels.Count == 0) SyncChannelStats();
        if (channelIndex >= 0 && channelIndex < Channels.Count)
        {
            ToggleChannelVisibility(Channels[channelIndex].Name);
        }
    }

    [RelayCommand]
    public void SoloChannel(string? channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName)) return;
        if (Channels.Count == 0) SyncChannelStats();
        if (Channels.Count <= 1) return;

        var alreadySolo = Channels.Count(c => !_hiddenChannelNames.Contains(c.Name)) == 1
            && !_hiddenChannelNames.Contains(channelName);
        _hiddenChannelNames.Clear();
        if (!alreadySolo)
        {
            for (var i = 0; i < Channels.Count; i++)
            {
                if (!string.Equals(Channels[i].Name, channelName, StringComparison.OrdinalIgnoreCase))
                {
                    _hiddenChannelNames.Add(Channels[i].Name);
                }
            }
        }

        RecomputeHiddenChannelMask(refreshPlot: true);
    }

    public void SoloChannelByIndex(int channelIndex)
    {
        if (Channels.Count == 0) SyncChannelStats();
        if (channelIndex >= 0 && channelIndex < Channels.Count)
        {
            SoloChannel(Channels[channelIndex].Name);
        }
    }

    [RelayCommand]
    public void ShowAllChannels()
    {
        _hiddenChannelNames.Clear();
        RecomputeHiddenChannelMask(refreshPlot: true);
    }

    [RelayCommand]
    public void ToggleCursors()
    {
        ShowCursors = !ShowCursors;
        if (!ShowCursors)
        {
            _lastCursorReadout = null;
            HasCursorReadout = false;
            CursorHeaderSummary = string.Empty;
            CursorDeltas.Clear();
        }
    }

    [RelayCommand]
    public void ResetCursors() => RequestResetCursors?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void ZoomInX() => RequestZoomX?.Invoke(this, 0.72);

    [RelayCommand]
    public void ZoomOutX() => RequestZoomX?.Invoke(this, 1.38);

    public void UpdateCursorReadout(PlotCursorReadout? readout)
    {
        _lastCursorReadout = readout;
        if (!ShowCursors || readout is null)
        {
            HasCursorReadout = false;
            CursorHeaderSummary = string.Empty;
            CursorDeltas.Clear();
            return;
        }

        var parts = new List<string>(5)
        {
            $"A: {readout.PositionLabelA}",
            $"B: {readout.PositionLabelB}",
            $"Δn: {readout.DeltaSamples:+0;-0;0}",
        };
        if (readout.DeltaSeconds is { } dt)
        {
            parts.Add($"Δt: {FormatDuration(dt)}");
        }
        if (readout.FrequencyHz is { } freq)
        {
            parts.Add($"f: {FormatRate(freq)}");
        }

        CursorHeaderSummary = string.Join("   ", parts);

        var count = readout.Channels.Count;
        while (CursorDeltas.Count > count) CursorDeltas.RemoveAt(CursorDeltas.Count - 1);
        for (var i = 0; i < count; i++)
        {
            var ch = readout.Channels[i];
            if (i >= CursorDeltas.Count) CursorDeltas.Add(new WaveformCursorDeltaItem());
            var item = CursorDeltas[i];
            item.Name = ch.Name;
            item.ColorBrush = SerialPlotterControl.GetChannelBrush(ch.ChannelIndex, IsDarkTheme);
            item.SummaryText = ch.HasA && ch.HasB
                ? $"A={FormatStatNumber(ch.ValueA)}  B={FormatStatNumber(ch.ValueB)}  ΔY={(ch.ValueB - ch.ValueA):+G5;-G5;0}"
                : ch.HasA
                    ? $"A={FormatStatNumber(ch.ValueA)}"
                    : ch.HasB
                        ? $"B={FormatStatNumber(ch.ValueB)}"
                        : "—";
        }

        HasCursorReadout = true;
    }

    public (int? Start, int? End, uint HiddenMask) CaptureExportRange(bool visibleRangeOnly) =>
        visibleRangeOnly && _viewport is { TotalSamples: > 0 } vp
            ? (vp.VisibleStart, vp.VisibleEnd, HiddenChannelMask)
            : (null, null, HiddenChannelMask);

    public string ExportCsvText(bool visibleRangeOnly)
    {
        var (start, end, mask) = CaptureExportRange(visibleRangeOnly);
        return PlotData.ExportCsv(start, end, mask);
    }

    private static string FormatStatNumber(double value) =>
        double.IsFinite(value) ? value.ToString("G5", CultureInfo.InvariantCulture) : "—";

    private static string FormatCompactStatNumber(double value) =>
        double.IsFinite(value) ? value.ToString("G4", CultureInfo.InvariantCulture) : "—";

    private static string FormatRate(double hz)
    {
        if (!double.IsFinite(hz) || hz <= 0) return "—";
        if (hz >= 1000.0) return string.Create(CultureInfo.InvariantCulture, $"{hz / 1000.0:F2} kHz");
        if (hz >= 10.0) return string.Create(CultureInfo.InvariantCulture, $"{hz:F1} Hz");
        return string.Create(CultureInfo.InvariantCulture, $"{hz:F2} Hz");
    }

    private static string FormatDuration(double seconds)
    {
        var abs = Math.Abs(seconds);
        var sign = seconds < 0 ? "-" : string.Empty;
        if (abs < 1e-3) return string.Create(CultureInfo.InvariantCulture, $"{sign}{abs * 1e6:F1} µs");
        if (abs < 1.0) return string.Create(CultureInfo.InvariantCulture, $"{sign}{abs * 1e3:F2} ms");
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{abs:F3} s");
    }

    public void UpdateViewportState(PlotViewportState state)
    {
        TotalSampleCount = state.TotalSamples;
        ChannelCount = state.ChannelCount;
        IsAutoFollow = state.IsAutoFollowX;
        IsZoomed = !state.IsAutoFitX || !state.IsAutoFitY;
        _viewport = state;
        UpdateViewportSummary();
    }

    [RelayCommand]
    public void TogglePause() => IsPaused = !IsPaused;

    [RelayCommand]
    public void ClearPlotter()
    {
        lock (_ingress)
        {
            _generation++;
            _targetSessionId = ResolveTarget();
            var config = ExtractorEngine.CurrentConfig;
            if (ExtractorEngine.HasJsonAutoRule) ExtractorEngine.UpdateConfig(config);
            PlotData.Clear();
        }
        TotalSampleCount = 0;
        _lastStatsPlotVersion = -1;
        _viewport = null;
        _lastCursorReadout = null;
        ChannelCount = 0;
        IsZoomed = false;
        IsAutoFollow = true;
        Channels.Clear();
        _hiddenChannelNames.Clear();
        CursorDeltas.Clear();
        HasChannels = false;
        HasCursorReadout = false;
        CursorHeaderSummary = string.Empty;
        HiddenChannelMask = 0;
        HasAnyHiddenChannel = false;
        UpdateViewportSummary();
        RequestResetView?.Invoke(this, EventArgs.Empty);
        RequestPlotRefresh?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ResetView()
    {
        IsZoomed = false;
        IsAutoFollow = true;
        RequestResetView?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void FollowLatest()
    {
        IsAutoFollow = true;
        RequestFollowLatest?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void CloseWaveform() => _onCloseRequested(this);

    private void UpdateViewportSummary()
    {
        var zh = LocalizationService.IsChinese;
        var total = TotalSampleCount;
        if (total == 0)
        {
            ViewportSummary = zh ? "0 点" : "0 pts";
            return;
        }

        var suffix = IsPaused ? (zh ? " · 已暂停" : " · Paused") : string.Empty;
        if (_viewport is { IsAutoFitX: false } visible)
        {
            ViewportSummary = zh
                ? $"#{visible.VisibleStart:N0}–#{visible.VisibleEnd:N0} / {total:N0} 点{suffix}"
                : $"#{visible.VisibleStart:N0}–#{visible.VisibleEnd:N0} / {total:N0} pts{suffix}";
        }
        else
        {
            ViewportSummary = zh
                ? $"{total:N0} 点{suffix}"
                : $"{total:N0} pts{suffix}";
        }
    }

    private void OnLanguageChanged(object? sender, string e)
    {
        RefreshSourceLabel();
        OnPropertyChanged(nameof(LiveBadgeText));
        UpdateViewportSummary();
    }

    public void Dispose()
    {
        lock (_ingress)
        {
            if (_disposed) return;
            _disposed = true;
            _generation++;
        }

        LocalizationService.LanguageChanged -= OnLanguageChanged;
        Extractor.Dispose();
    }
}
