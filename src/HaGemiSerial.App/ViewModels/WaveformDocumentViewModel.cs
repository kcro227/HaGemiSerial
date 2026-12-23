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
    private string? _activeSessionId;
    private string? _targetSessionId;
    private PlotViewportState? _viewport;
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

    public event EventHandler? RequestPlotRefresh;
    public event EventHandler? RequestResetView;
    public event EventHandler? RequestFollowLatest;

    [ObservableProperty] private string _sourceSessionId = WaveformDataSourceOption.ActiveSessionId;
    [ObservableProperty] private string _sourceLabel = string.Empty;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _isAutoFollow = true;
    [ObservableProperty] private bool _isZoomed;
    [ObservableProperty] private int _totalSampleCount;
    [ObservableProperty] private int _channelCount;
    [ObservableProperty] private string _viewportSummary = string.Empty;

    public string BaseTitle => LocalizationService.IsChinese
        ? $"波形 #{InstanceNumber}"
        : $"Waveform #{InstanceNumber}";

    public override string TabDisplayLabel => string.IsNullOrWhiteSpace(SourceLabel)
        ? BaseTitle
        : $"{BaseTitle} · {SourceLabel}";

    public bool IsAutoExtractMode => ExtractorEngine.CurrentConfig.Mode == PlotExtractMode.Auto;

    private string? ResolveTarget() => SourceSessionId == WaveformDataSourceOption.ActiveSessionId
        ? _activeSessionId : SourceSessionId;

    internal void SetActiveSession(string? sessionId)
    {
        _activeSessionId = sessionId;
        if (_targetSessionId != ResolveTarget()) ClearPlotter();
    }

    private bool Accepts(string sessionId) => !_paused && !_disposed &&
        (_targetSessionId == WaveformDataSourceOption.AllSessionsId || _targetSessionId == sessionId);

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

        var batch = snapshot.ExtractBatch(frame);
        if (batch.Count == 0) return;
        lock (_ingress)
        {
            if (generation == _generation) PlotData.FeedBatch(batch, DateTimeOffset.UtcNow);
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
    internal bool HasPendingRenderData => PlotData.Version != _lastDispatchedPlotVersion;

    public void RefreshPlotFrame()
    {
        _lastDispatchedPlotVersion = PlotData.Version;
        RequestPlotRefresh?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshStatsTick()
    {
        var samples = PlotData.MaxSampleCount;
        var channels = PlotData.ChannelCount;
        if (samples != TotalSampleCount || channels != ChannelCount)
        {
            TotalSampleCount = samples;
            ChannelCount = channels;
            UpdateViewportSummary();
        }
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
            if (config.Mode == PlotExtractMode.Json) ExtractorEngine.UpdateConfig(config);
            PlotData.Clear();
        }
        TotalSampleCount = 0;
        _viewport = null;
        ChannelCount = 0;
        IsZoomed = false;
        IsAutoFollow = true;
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
