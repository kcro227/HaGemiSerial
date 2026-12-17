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
    private readonly Channel<AutoReplyAction> _autoReplyChannel =
        Channel.CreateBounded<AutoReplyAction>(
            new BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });
    private readonly CancellationTokenSource _autoReplyCts = new();
    private int _autoReplyWorkerStarted;
    private Task? _autoReplyWorkerTask;
    private int _immediateRefreshQueued;
    private int _bookmarkCounter;

    public bool ImmediateRenderEnabled { get; set; }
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
    [ObservableProperty] private bool _isTerminalMode;

    partial void OnIsTerminalModeChanged(bool value)
    {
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
        Session.TerminalScreenEnabled = IsTerminalMode;
        if (IsTerminalMode && Session.TerminalScreen.GetTotalLineCount() <= 1 && RingBuffer.GetStats().Count > 0)
        {
            var stats = RingBuffer.GetStats();
            var start = Math.Max(0, stats.Count - 48);
            var scratch = new byte[4096];
            for (var i = start; i < stats.Count; i++)
            {
                if (RingBuffer.TryCopyFrame(i, scratch, out _, out var copied) && copied > 0)
                {
                    Session.TerminalScreen.Feed(scratch.AsSpan(0, copied));
                    if (scratch[copied - 1] != (byte)'\n')
                    {
                        Session.TerminalScreen.Feed("\r\n"u8);
                    }
                }
            }
        }

        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    public void ToggleTerminalLocalEcho() => TerminalLocalEcho = !TerminalLocalEcho;

    public async Task SendRawTerminalBytesAsync(byte[] bytes)
    {
        if (!IsConnected || bytes.Length == 0)
        {
            return;
        }

        try
        {
            await Session.SendAsync(bytes);
            if (IsTerminalMode && TerminalLocalEcho)
            {
                if (bytes.Length == 1 && bytes[0] == (byte)'\r')
                {
                    Session.TerminalScreen.Feed("\r\n"u8);
                }
                else
                {
                    Session.TerminalScreen.Feed(bytes);
                }
            }
            RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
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

    /// <summary>
    /// Zero-allocation hot path for uncapped/VSync terminal rendering.
    /// </summary>
    public void RefreshTerminalFrame()
    {
        if (IsDraft) return;
        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
    }

    private void FlushImmediateTerminalRefresh()
    {
        try
        {
            RefreshTerminalFrame();
        }
        finally
        {
            // Clear AFTER rendering so high-rate RX cannot flood DispatcherPriority.Render above display cadence.
            Interlocked.Exchange(ref _immediateRefreshQueued, 0);
        }
    }

    private void OnFramesBatchProcessed(ReadOnlySpan<byte> payload, ReadOnlySpan<FrameSlice> slices, FrameDirection direction)
    {
        if (ImmediateRenderEnabled && !IsDraft && Interlocked.CompareExchange(ref _immediateRefreshQueued, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(FlushImmediateTerminalRefresh, DispatcherPriority.Render);
        }

        if (direction != FrameDirection.Rx || _deps.FrameProcessors.Count == 0)
        {
            return;
        }

        // Sample up to 8 frames per batch for protocol/plotter/auto-reply to preserve 10 MB/s pipeline headroom
        var context = new SessionFrameContext(Id, PlotData, IsPlotterOpen, EnqueueAutoReplyAction, EnqueueDeferredAutoReplyAction);
        var limit = Math.Min(slices.Length, 8);
        for (var i = 0; i < limit; i++)
        {
            var slice = slices[i];
            var frame = payload.Slice(slice.Offset, slice.Length);
            for (var p = 0; p < _deps.FrameProcessors.Count; p++)
            {
                _deps.FrameProcessors[p].ProcessRxFrame(frame, in context);
            }
        }
    }

    private void EnqueueAutoReplyAction(string ruleName, int delayMs, byte[] payload)
    {
        EnsureAutoReplyWorkerStarted();
        _autoReplyChannel.Writer.TryWrite(new AutoReplyAction(ruleName, delayMs, payload));
    }

    private void EnqueueDeferredAutoReplyAction(string ruleName, int delayMs, Func<byte[]?> payloadFactory)
    {
        EnsureAutoReplyWorkerStarted();
        _autoReplyChannel.Writer.TryWrite(new AutoReplyAction(ruleName, delayMs, [], payloadFactory));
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
                await foreach (var act in _autoReplyChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    try
                    {
                        if (act.DelayMs > 0)
                        {
                            await Task.Delay(act.DelayMs, ct).ConfigureAwait(false);
                        }

                        var payloadToSend = act.ResolvePayload();
                        if (payloadToSend is { Length: > 0 } && Session.IsConnected)
                        {
                            await Session.SendAsync(payloadToSend, ct).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // Ignore transient send faults from background auto-reply
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
        }, CancellationToken.None);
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
