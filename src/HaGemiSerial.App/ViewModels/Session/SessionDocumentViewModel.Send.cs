using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class SessionDocumentViewModel
{
    private static readonly IBrush BrushPreviewMuted = new SolidColorBrush(Color.Parse("#8F8F8F")).ToImmutable();
    private static readonly IBrush BrushPreviewError = new SolidColorBrush(Color.Parse("#F14C4C")).ToImmutable();
    private static readonly IBrush BrushPreviewSuccess = new SolidColorBrush(Color.Parse("#89D185")).ToImmutable();

    private CancellationTokenSource? _loopSendCts;
    private Task? _loopSendTask;
    private volatile byte[]? _loopPayloadBytes;
    private volatile int _loopIntervalMsCached = 500;
    private int _historyCursor = -1;
    private string _historyDraftBackup = string.Empty;

    public const double TxHeaderHeight = 34.0;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(TxCardHeight))]
    private bool _isTxCollapsed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTxVisible)), NotifyPropertyChangedFor(nameof(ShowTxCard)), NotifyPropertyChangedFor(nameof(IsLoopSendingWhileTxHidden))]
    private bool _isTxHidden;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TxCardHeight))]
    private double _txBodyHeight = 124.0;
    [ObservableProperty] private bool _isHistoryPopoverOpen;
    [ObservableProperty] private string _quickSendText = string.Empty;
    [ObservableProperty] private string _sendText = string.Empty;
    [ObservableProperty] private string _txPreviewText = string.Empty;
    [ObservableProperty] private IBrush _txPreviewBrush = BrushPreviewMuted;
    [ObservableProperty] private bool _sendIsHex;
    [ObservableProperty] private string _selectedLineEnding = "CRLF";
    [ObservableProperty] private bool _enableEscape = true;
    [ObservableProperty] private string _selectedChecksum = "None";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsLoopSendingWhileTxHidden))]
    private bool _isLoopSending;
    [ObservableProperty] private int _loopIntervalMs = 500;
    [ObservableProperty] private string _sendErrorText = string.Empty;

    public bool IsTxVisible => !IsTxHidden;
    public bool ShowTxCard => HasTerminal && !IsTxHidden;
    public double TxCardHeight => IsTxCollapsed ? double.NaN : Math.Clamp(TxBodyHeight, 52.0, 600.0) + TxHeaderHeight;
    public bool IsLoopSendingWhileTxHidden => IsLoopSending && IsTxHidden;

    partial void OnIsTxHiddenChanged(bool value)
    {
        if (value)
        {
            IsHistoryPopoverOpen = false;
        }
    }

    partial void OnSendTextChanged(string value) => UpdateTxBytePreview();
    partial void OnSendIsHexChanged(bool value) => UpdateTxBytePreview();
    partial void OnEnableEscapeChanged(bool value) => UpdateTxBytePreview();
    partial void OnSelectedLineEndingChanged(string value) => UpdateTxBytePreview();
    partial void OnSelectedChecksumChanged(string value) => UpdateTxBytePreview();

    partial void OnIsLoopSendingChanged(bool value)
    {
        if (value) StartLoopSend();
        else CancelLoopSendToken();
    }

    partial void OnLoopIntervalMsChanged(int value) =>
        _loopIntervalMsCached = Math.Clamp(value, 20, 60_000);

    public static bool TryValidateHexTokens(string input, out int badIndex, out string badToken) =>
        PayloadCodec.TryValidateHexTokens(input, out badIndex, out badToken);

    public void UpdateTxBytePreview()
    {
        if (string.IsNullOrEmpty(SendText))
        {
            _loopPayloadBytes = null;
            TxPreviewText = string.Empty;
            TxPreviewBrush = BrushPreviewMuted;
            return;
        }

        try
        {
            if (SendIsHex && !PayloadCodec.TryValidateHexTokens(SendText, out var badIndex, out var badToken))
            {
                _loopPayloadBytes = null;
                TxPreviewText = $"HEX 第 {badIndex} 个字节无效: \"{badToken}\"";
                TxPreviewBrush = BrushPreviewError;
                return;
            }

            var bytes = PayloadCodec.EncodeSendPayload(SendText, SendIsHex, EnableEscape, SelectedLineEnding, SelectedChecksum);
            _loopPayloadBytes = bytes.Length > 0 ? bytes : null;
            var hex = PayloadCodec.ToSpacedHex(bytes, 12);
            var suffix = bytes.Length > 12 ? " …" : string.Empty;
            TxPreviewText = bytes.Length > 0 ? $"{bytes.Length} B：{hex}{suffix}" : string.Empty;
            TxPreviewBrush = BrushPreviewMuted;
        }
        catch (Exception ex)
        {
            _loopPayloadBytes = null;
            TxPreviewText = ex.Message;
            TxPreviewBrush = BrushPreviewError;
        }
    }

    [RelayCommand]
    public void FormatHexSendInput()
    {
        if (string.IsNullOrWhiteSpace(SendText)) return;
        try
        {
            var bytes = PayloadCodec.ParseHex(SendText);
            SendText = PayloadCodec.ToSpacedHex(bytes, bytes.Length);
        }
        catch (Exception ex)
        {
            TxPreviewText = ex.Message;
            TxPreviewBrush = BrushPreviewError;
        }
    }

    [RelayCommand]
    public void SetSendAscii() => SendIsHex = false;

    [RelayCommand]
    public void SetSendHex() => SendIsHex = true;

    [RelayCommand]
    public void ToggleTxCollapsed()
    {
        if (IsDraft) return;
        if (IsTxHidden)
        {
            IsTxHidden = false;
            IsTxCollapsed = false;
            return;
        }

        IsTxCollapsed = !IsTxCollapsed;
    }

    [RelayCommand]
    public void ToggleTxHidden()
    {
        if (IsDraft) return;
        IsTxHidden = !IsTxHidden;
    }

    [RelayCommand]
    public void HideTxPane()
    {
        if (IsDraft) return;
        IsTxHidden = true;
    }

    [RelayCommand]
    public void ToggleHistoryPopover() => IsHistoryPopoverOpen = !IsHistoryPopoverOpen;

    [RelayCommand]
    public void CloseHistoryPopover() => IsHistoryPopoverOpen = false;

    [RelayCommand]
    public void SelectHistoryPayload(string? text)
    {
        if (!string.IsNullOrEmpty(text))
        {
            SendText = text;
            _historyCursor = -1;
        }

        IsHistoryPopoverOpen = false;
    }

    [RelayCommand]
    public void ClearSendInput()
    {
        SendText = string.Empty;
        SendErrorText = string.Empty;
    }

    public void RecallHistory(int step, IReadOnlyList<string> history)
    {
        if (history.Count == 0)
        {
            return;
        }

        if (_historyCursor == -1)
        {
            _historyDraftBackup = SendText;
        }

        var next = Math.Clamp(_historyCursor + step, -1, history.Count - 1);
        _historyCursor = next;
        SendText = _historyCursor == -1 ? _historyDraftBackup : history[_historyCursor];
    }

    [RelayCommand]
    public Task SendPrimaryPayloadAsync() =>
        IsTxCollapsed && !string.IsNullOrEmpty(QuickSendText)
            ? SendQuickPayloadAsync()
            : SendCurrentPayloadAsync();

    [RelayCommand]
    public async Task SendCurrentPayloadAsync()
    {
        await SendCustomPayloadAsync(SendText, SendIsHex, EnableEscape, SelectedLineEnding, SelectedChecksum, recordHistory: true);
    }

    [RelayCommand]
    public async Task SendQuickPayloadAsync()
    {
        if (string.IsNullOrEmpty(QuickSendText))
        {
            return;
        }

        var payload = QuickSendText;
        await SendCustomPayloadAsync(payload, SendIsHex, EnableEscape, SelectedLineEnding, SelectedChecksum, recordHistory: true);
        if (string.IsNullOrEmpty(SendErrorText))
        {
            QuickSendText = string.Empty;
        }
    }

    public async Task SendCustomPayloadAsync(
        string payloadText,
        bool isHex,
        bool enableEscape,
        string lineEnding,
        string checksumMode,
        bool recordHistory = false,
        long? expectedConnection = null,
        CancellationToken cancellationToken = default)
    {
        SendErrorText = string.Empty;
        if (!IsConnected)
        {
            SendErrorText = LocalizationService.IsChinese ? "请先打开串口再发送。" : "Open the serial port before sending.";
            return;
        }

        try
        {
            var bytes = PayloadCodec.EncodeSendPayload(payloadText, isHex, enableEscape, lineEnding, checksumMode);
            if (bytes.Length == 0)
            {
                return;
            }

            await Session.SendOnConnectionAsync(bytes, expectedConnection ?? Session.ConnectionGeneration, cancellationToken);
            if (recordHistory && !string.IsNullOrWhiteSpace(payloadText))
            {
                _deps.OnHistoryAdded(payloadText);
                _historyCursor = -1;
            }

            var hexPrev = PayloadCodec.ToSpacedHex(bytes, 12) + (bytes.Length > 12 ? " …" : string.Empty);
            TxPreviewText = (LocalizationService.IsChinese ? "已发送 " : "Sent ") + $"{bytes.Length} B: {hexPrev}";
            TxPreviewBrush = BrushPreviewSuccess;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SendErrorText = ex.Message;
            TxPreviewText = ex.Message;
            TxPreviewBrush = BrushPreviewError;
        }
    }

    private void StartLoopSend()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        CancelLoopSendToken();
        _loopIntervalMsCached = Math.Clamp(LoopIntervalMs, 20, 60_000);
        UpdateTxBytePreview();

        // Record history once when loop starts (instead of 50x/s UI-thread churn at 20ms interval)
        if (!string.IsNullOrWhiteSpace(SendText) && _loopPayloadBytes is { Length: > 0 })
        {
            _deps.OnHistoryAdded(SendText);
            _historyCursor = -1;
        }

        var prevTask = _loopSendTask;
        var cts = new CancellationTokenSource();
        _loopSendCts = cts;
        var ct = cts.Token;

        _loopSendTask = Task.Run(async () =>
        {
            if (prevTask is not null)
            {
                try { await prevTask.WaitAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false); }
                catch { /* previous loop finished or timed out */ }
            }

            while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0 && ReferenceEquals(_loopSendCts, cts))
            {
                try
                {
                    var delay = Math.Clamp(_loopIntervalMsCached, 20, 60_000);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(_loopSendCts, cts))
                    {
                        break;
                    }

                    // Send directly off the UI thread using the pre-encoded snapshot (eliminates UI shutdown deadlock & 50Hz churn)
                    var payload = _loopPayloadBytes;
                    if (payload is { Length: > 0 } && _session.IsValueCreated && Session.IsConnected)
                    {
                        await Session.SendOnConnectionAsync(payload, Session.ConnectionGeneration, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // Keep loop resilient against transient send errors
                }
            }
        }, CancellationToken.None);
    }

    private void CancelLoopSendToken()
    {
        var cts = Interlocked.Exchange(ref _loopSendCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }

    private void StopLoopSend()
    {
        CancelLoopSendToken();
        if (IsLoopSending)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                IsLoopSending = false;
            }
            else
            {
                Dispatcher.UIThread.Post(() => IsLoopSending = false);
            }
        }
    }
}
