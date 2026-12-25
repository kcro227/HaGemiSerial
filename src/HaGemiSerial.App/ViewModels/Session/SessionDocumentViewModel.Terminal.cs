using System.Threading.Channels;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Automation;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class SessionDocumentViewModel
{
    private readonly Channel<(long Generation, AutoReplyAction Action)> _autoReplyChannel =
        Channel.CreateBounded<(long, AutoReplyAction)>(
            new BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
    private readonly CancellationTokenSource _autoReplyCts = new();
    private readonly SemaphoreSlim _delayedAutoReplyGate = new(16, 16);
    private int _autoReplyWorkerStarted;
    private Task? _autoReplyWorkerTask;
    private int _immediateRefreshQueued;
    private long _lastImmediatePostTicks;
    private int _bookmarkCounter;

    private volatile bool _immediateRenderEnabled;
    private volatile bool _useHostFramePacing;
    private volatile bool _isUiRenderingPaused;

    public bool ImmediateRenderEnabled
    {
        get => _immediateRenderEnabled;
        set => _immediateRenderEnabled = value;
    }

    internal bool UseHostFramePacing
    {
        get => _useHostFramePacing;
        set => _useHostFramePacing = value;
    }

    public bool IsUiRenderingPaused
    {
        get => _isUiRenderingPaused;
        set => _isUiRenderingPaused = value;
    }
    public PlotDataBuffer PlotData { get; } = new();

    public event EventHandler? RequestJumpToBottom;
    public event EventHandler? RequestTerminalRefresh;
    public event EventHandler? RequestFocusFindBox;
    public event EventHandler<(string Query, bool Forward)>? RequestSearch;
    public event EventHandler<bool>? RequestNavigateSearch;

    [ObservableProperty] private int _lineCount;
    [ObservableProperty] private bool _isHexDisplay;
    [ObservableProperty] private bool _showTimestamp = true;
    [ObservableProperty] private bool _isLineMode = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSplitChannels))]
    private bool _isTerminalMode;

    partial void OnIsTerminalModeChanged(bool value)
    {
        Session.TerminalScreenEnabled = value;
        if (IsFindBarOpen) CloseFindBar();
        if (value)
        {
            IsHistoryPopoverOpen = false;
        }
    }
    [ObservableProperty] private bool _terminalLocalEcho;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _isAtBottom = true;
    [ObservableProperty] private bool _isFindBarOpen;
    [ObservableProperty] private bool _isPlotterOpen;
    [ObservableProperty] private bool _isPlotterConfigOpen;
    [ObservableProperty] private double _plotterHeight = 180.0;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _searchMatchBadge = "—";
    [ObservableProperty] private string _selectionInspectorText = string.Empty;

    [RelayCommand]
    public void TogglePlotter()
    {
        if (IsDraft) return;
        IsPlotterOpen = !IsPlotterOpen;
    }

    [RelayCommand]
    public void TogglePlotterConfig()
    {
        if (IsDraft) return;
        IsPlotterConfigOpen = !IsPlotterConfigOpen;
    }

    [RelayCommand]
    public void ClearPlotter()
    {
        PlotData.Clear();
        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void InsertBookmark()
    {
        if (!_session.IsValueCreated) return;
        var idx = Interlocked.Increment(ref _bookmarkCounter);
        Session.InsertBookmark($"书签 #{idx}");
        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ClearTerminal()
    {
        if (!_session.IsValueCreated) return;
        RingBuffer.Clear();
        Session.TerminalScreen.Clear();
        Session.ResetStats();
        ResetRates();
        ResetStatFormattingCache();
        LineCount = 0;
        StatusRxBytes = 0;
        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void TogglePause() => IsPaused = !IsPaused;

    [RelayCommand]
    public void SetAsciiDisplay() => IsHexDisplay = false;

    [RelayCommand]
    public void SetHexDisplay() => IsHexDisplay = true;

    [RelayCommand]
    public void ToggleTerminalMode()
    {
        if (IsDraft)
        {
            return;
        }

        IsTerminalMode = !IsTerminalMode;
        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ToggleTerminalLocalEcho() => TerminalLocalEcho = !TerminalLocalEcho;

    public async Task SendRawTerminalBytesAsync(byte[] bytes, long? expectedConnection = null)
    {
        if (!IsConnected || IsTransferring || bytes.Length == 0 || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var connection = expectedConnection ?? Session.ConnectionGeneration;
        try
        {
            var echo = IsTerminalMode && TerminalLocalEcho;
            await Session.SendOnConnectionAsync(bytes, connection);
            if (echo && IsTerminalMode && connection == Session.ConnectionGeneration)
            {
                Session.TerminalScreen.EchoInput(bytes);
            }
            RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) when (connection != Session.ConnectionGeneration)
        {
            // Clipboard data belongs to the connection that started the request.
        }
        catch (Exception ex)
        {
            SendErrorText = ex.Message;
        }
    }

    [RelayCommand]
    public void JumpToBottom() => RequestJumpToBottom?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    public void ToggleFindBar()
    {
        IsFindBarOpen = !IsFindBarOpen;
        if (IsFindBarOpen)
        {
            RequestFocusFindBox?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            SearchQuery = string.Empty;
            SearchMatchBadge = "—";
            RequestSearch?.Invoke(this, (string.Empty, true));
        }
    }

    [RelayCommand]
    public void OpenFindBar()
    {
        IsFindBarOpen = true;
        RequestFocusFindBox?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void CloseFindBar()
    {
        if (!IsFindBarOpen)
        {
            return;
        }

        IsFindBarOpen = false;
        SearchQuery = string.Empty;
        SearchMatchBadge = "—";
        RequestSearch?.Invoke(this, (string.Empty, true));
    }

    [RelayCommand]
    public void ExecuteSearch() => RequestSearch?.Invoke(this, (SearchQuery, true));

    [RelayCommand]
    public void SearchPrevious() => RequestNavigateSearch?.Invoke(this, false);

    [RelayCommand]
    public void SearchNext() => RequestNavigateSearch?.Invoke(this, true);

    private long _lastDispatchedRingVersion = -1;
    private long _lastDispatchedVtVersion = -1;
    private long _lastDispatchedPlotVersion = -1;

    public bool HasPendingRenderData()
    {
        if (IsDraft || !_session.IsValueCreated) return false;
        return RingBuffer.Version != _lastDispatchedRingVersion ||
            (IsTerminalMode && Session.TerminalScreen.Version != _lastDispatchedVtVersion) ||
            (IsPlotterOpen && PlotData.Version != _lastDispatchedPlotVersion);
    }

    /// <summary>
    /// Zero-allocation hot path for uncapped/VSync terminal rendering.
    /// </summary>
    public void RefreshTerminalFrame()
    {
        if (IsDraft) return;
        if (_session.IsValueCreated)
        {
            _lastDispatchedRingVersion = RingBuffer.Version;
            _lastDispatchedVtVersion = Session.TerminalScreen.Version;
            _lastDispatchedPlotVersion = PlotData.Version;
        }
        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
    }

    private void FlushImmediateTerminalRefresh()
    {
        try
        {
            if (!IsUiRenderingPaused && HasPendingRenderData()) RefreshTerminalFrame();
        }
        finally
        {
            // Clear AFTER rendering so high-rate RX cannot flood DispatcherPriority.Render above display cadence.
            Interlocked.Exchange(ref _immediateRefreshQueued, 0);
        }
    }

    private void OnTerminalScreenUpdated()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _deps.WakeRenderLoop?.Invoke();
        if (ImmediateRenderEnabled && !UseHostFramePacing && !IsDraft && !IsUiRenderingPaused)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var last = Volatile.Read(ref _lastImmediatePostTicks);
            if ((now - last) * 1000.0 / System.Diagnostics.Stopwatch.Frequency >= 8.0
                && Interlocked.CompareExchange(ref _immediateRefreshQueued, 1, 0) == 0)
            {
                Volatile.Write(ref _lastImmediatePostTicks, now);
                Dispatcher.UIThread.Post(FlushImmediateTerminalRefresh, DispatcherPriority.Background);
            }
        }
    }

    private void OnFramesBatchProcessed(ReadOnlySpan<byte> payload, ReadOnlySpan<FrameSlice> slices, FrameDirection direction)
    {
        if (direction == FrameDirection.Rx && _deps.FrameProcessors.Count > 0)
        {
            // Process up to 256 slices within a 2.5ms per-batch budget so 1kHz–10kHz MCU telemetry / waveforms / protocols
            // never lose samples under USB-CDC coalesced reads, while 10 MB/s stress streams remain bounded.
            var context = new SessionFrameContext(Id, PlotData, IsPlotterOpen, EnqueueAutoReplyAction, EnqueueDeferredAutoReplyAction);
            var limit = Math.Min(slices.Length, 256);
            var deadlineTicks = System.Diagnostics.Stopwatch.GetTimestamp() + (System.Diagnostics.Stopwatch.Frequency * 5 / 2000);
            for (var i = 0; i < limit; i++)
            {
                if (i >= 16 && (i & 7) == 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= deadlineTicks)
                {
                    break;
                }

                var slice = slices[i];
                var frame = payload.Slice(slice.Offset, slice.Length);
                for (var p = 0; p < _deps.FrameProcessors.Count; p++)
                {
                    _deps.FrameProcessors[p].ProcessRxFrame(frame, in context);
                }
            }
        }

        // Wake render loop AFTER frame processors finish so waveforms & terminal both catch the current VSync frame.
        _deps.WakeRenderLoop?.Invoke();
        // When a host Window is open, VSync RequestAnimationFrame drives frame pacing cleanly without
        // a competing 125 Hz Dispatcher.Post loop. Keep immediate post only for headless/no-window VMs.
        if (ImmediateRenderEnabled && !UseHostFramePacing && !IsDraft && !IsUiRenderingPaused)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var last = Volatile.Read(ref _lastImmediatePostTicks);
            // Cap immediate dispatch to ~120 Hz at Background priority so high-rate RX never starves UI input or Win32 messages.
            if ((now - last) * 1000.0 / System.Diagnostics.Stopwatch.Frequency >= 8.0
                && Interlocked.CompareExchange(ref _immediateRefreshQueued, 1, 0) == 0)
            {
                Volatile.Write(ref _lastImmediatePostTicks, now);
                Dispatcher.UIThread.Post(FlushImmediateTerminalRefresh, DispatcherPriority.Background);
            }
        }
    }

    private void EnqueueAutoReplyAction(string ruleName, int delayMs, byte[] payload)
    {
        EnsureAutoReplyWorkerStarted();
        _autoReplyChannel.Writer.TryWrite((Session.ConnectionGeneration, new AutoReplyAction(ruleName, delayMs, payload)));
    }

    private void EnqueueDeferredAutoReplyAction(string ruleName, int delayMs, Func<byte[]?> payloadFactory)
    {
        EnsureAutoReplyWorkerStarted();
        _autoReplyChannel.Writer.TryWrite((Session.ConnectionGeneration, new AutoReplyAction(ruleName, delayMs, [], payloadFactory)));
    }

    private void EnsureAutoReplyWorkerStarted()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _autoReplyWorkerStarted, 1) != 0)
        {
            return;
        }

        CancellationToken ct;
        try { ct = _autoReplyCts.Token; } catch (ObjectDisposedException) { return; }
        _autoReplyWorkerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var (generation, act) in _autoReplyChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    if (generation != Session.ConnectionGeneration) continue;
                    if (act.DelayMs > 0)
                    {
                        // Offload delayed auto-replies so a long-delay rule never head-of-line blocks 0ms rules behind it.
                        if (_delayedAutoReplyGate.Wait(0))
                        {
                            _ = DispatchDelayedAutoReplyAsync(generation, act, ct);
                        }
                        continue;
                    }

                    await ExecuteAutoReplyOnceAsync(generation, act, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
        }, CancellationToken.None);
    }

    private async Task DispatchDelayedAutoReplyAsync(long generation, AutoReplyAction act, CancellationToken ct)
    {
        try
        {
            await Task.Delay(act.DelayMs, ct).ConfigureAwait(false);
            await ExecuteAutoReplyOnceAsync(generation, act, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal cancel
        }
        catch
        {
            // Ignore transient send faults from delayed auto-reply
        }
        finally
        {
            _delayedAutoReplyGate.Release();
        }
    }

    private async Task ExecuteAutoReplyOnceAsync(long generation, AutoReplyAction act, CancellationToken ct)
    {
        try
        {
            if (generation != Session.ConnectionGeneration || !Session.IsConnected) return;
            var payloadToSend = act.ResolvePayload();
            if (payloadToSend is { Length: > 0 } && generation == Session.ConnectionGeneration && Session.IsConnected)
            {
                await Session.SendOnConnectionAsync(payloadToSend, generation, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore transient send faults from background auto-reply
        }
    }

    private async Task DisposeAutoReplyWorkerAsync()
    {
        _autoReplyChannel.Writer.TryComplete();
        await _autoReplyCts.CancelAsync().ConfigureAwait(false);
        if (_autoReplyWorkerTask is not null)
        {
            try { await _autoReplyWorkerTask.ConfigureAwait(false); } catch { /* normal cancel */ }
            _autoReplyWorkerTask = null;
        }

        _autoReplyCts.Dispose();
    }
}
