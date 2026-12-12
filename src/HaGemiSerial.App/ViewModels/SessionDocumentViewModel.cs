using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Checksums;
using HaGemiSerial.Protocols.Escaping;
using HaGemiSerial.Protocols.FileTransfer;
using HaGemiSerial.Protocols.Parsing;
using HaGemiSerial.Transports.Win32;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class SessionDocumentViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly Lazy<SerialSession> _session;
    private readonly HighlightEngine _highlightEngine;
    private readonly ProtocolParserEngine _protocolParser;
    private readonly AutoResponderService _autoResponder;
    private readonly Action<ParsedFrameResult> _onParsedFrame;
    private readonly Action<string> _onHistoryAdded;
    private readonly Action<SessionDocumentViewModel> _onCloseRequested;

    private CancellationTokenSource? _loopSendCts;
    private CancellationTokenSource? _transferCts;
    private ISerialTransport? _activeTransportRef;
    private readonly System.Threading.Channels.Channel<AutoReplyAction> _autoReplyChannel =
        System.Threading.Channels.Channel.CreateBounded<AutoReplyAction>(
            new System.Threading.Channels.BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
            });
    private readonly CancellationTokenSource _autoReplyCts = new();
    private int _autoReplyWorkerStarted;

    public static string[] BaudRatePresets { get; } =
    [
        "300", "1200", "2400", "4800", "9600", "14400", "19200", "38400", "57600",
        "115200", "128000", "230400", "256000", "460800", "512000", "921600",
        "1000000", "1500000", "2000000", "3000000", "4000000", "6000000", "12000000",
        "自定义…",
    ];

    public static int[] StandardBaudRates { get; } =
    [
        9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600, 1500000, 2000000, 3000000, 4000000, 6000000, 12000000,
    ];

    public static int[] DataBitsOptions { get; } = [5, 6, 7, 8];
    public static string[] DraftDataBitsOptions { get; } = ["5", "6", "7", "8"];
    public static string[] DraftStopBitsOptions { get; } = ["1", "1.5", "2"];
    public static SerialParity[] ParityOptions { get; } = Enum.GetValues<SerialParity>();
    public static SerialStopBits[] StopBitsOptions { get; } = Enum.GetValues<SerialStopBits>();
    public static SerialFlowControl[] FlowControlOptions { get; } = Enum.GetValues<SerialFlowControl>();
    public static FramingMode[] FramingModes { get; } = Enum.GetValues<FramingMode>();
    public static MockThroughputPreset[] MockPresets { get; } =
    [
        MockThroughputPreset.LoopbackOnly,
        MockThroughputPreset.Low50KBps,
        MockThroughputPreset.Medium500KBps,
        MockThroughputPreset.High2MBps,
        MockThroughputPreset.Extreme10MBps,
    ];

    public static string[] LineEndingOptions { get; } = ["None", "LF", "CR", "CRLF"];
    public static string[] ChecksumOptions => ChecksumCalculator.SupportedModes;
    public static LogFileFormat[] LogFormatOptions { get; } = Enum.GetValues<LogFileFormat>();
    public static FileTransferProtocol[] TransferProtocolOptions { get; } = Enum.GetValues<FileTransferProtocol>();

    public SessionDocumentViewModel(
        SerialPortInfo? initialPort,
        SerialPortSettings initialSettings,
        FramingOptions initialFraming,
        int ringBufferSizeMb,
        HighlightEngine highlightEngine,
        ProtocolParserEngine protocolParser,
        AutoResponderService autoResponder,
        IDeviceHotPlugMonitor? hotPlugMonitor,
        Action<ParsedFrameResult> onParsedFrame,
        Action<string> onHistoryAdded,
        Action<SessionDocumentViewModel> onCloseRequested,
        MockThroughputPreset initialMockPreset = MockThroughputPreset.High2MBps)
    {
        Id = $"Session_{Guid.NewGuid():N}";

        _highlightEngine = highlightEngine;
        _protocolParser = protocolParser;
        _autoResponder = autoResponder;
        _onParsedFrame = onParsedFrame;
        _onHistoryAdded = onHistoryAdded;
        _onCloseRequested = onCloseRequested;

        _selectedPort = initialPort;
        _baudRate = initialSettings.BaudRate;
        var baudStr = initialSettings.BaudRate.ToString(CultureInfo.InvariantCulture);
        _selectedBaudPreset = BaudRatePresets.Contains(baudStr) ? baudStr : "自定义…";
        _customBaudText = baudStr;
        _dataBits = initialSettings.DataBits;
        _parity = initialSettings.Parity;
        _stopBits = initialSettings.StopBits;
        _flowControl = initialSettings.FlowControl;
        _dtrEnabled = initialSettings.DtrEnable;
        _rtsEnabled = initialSettings.RtsEnable;
        _autoOpenOnStartup = initialSettings.AutoOpenOnStartup;
        _autoReconnect = initialSettings.AutoReconnect;
        _mockPreset = initialMockPreset;

        _framingMode = initialFraming.Mode;
        _framingTimeoutMs = initialFraming.TimeoutMs;
        _framingFixedLength = initialFraming.FixedLengthBytes;
        _framingHeaderHex = PayloadCodec.ToSpacedHex(initialFraming.HeaderBytes);
        _framingFooterHex = PayloadCodec.ToSpacedHex(initialFraming.FooterBytes);

        _logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "HaGemiSerialLogs");
        _logFilePath = Path.Combine(
            _logDirectory,
            $"{(initialPort?.PortName ?? "session").Replace(" ", "_")}.log");

        _session = new Lazy<SerialSession>(() =>
        {
            var mb = Math.Clamp(ringBufferSizeMb, 1, 256);
            var slabSize = mb == 1 ? 512 * 1024 : 1024 * 1024;
            var slabCount = mb == 1 ? 2 : mb;
            var maxFrames = Math.Clamp(mb * 4096, 16_384, 500_000);
            var buffer = new SlabRingBuffer(maxFrames, slabSize, slabCount);
            var session = new SerialSession(CreateTransport, buffer, BuildFramingOptions(), hotPlugMonitor);
            session.StateChanged += OnSessionStateChanged;
            session.PinStatesChanged += OnSessionPinStatesChanged;
            session.FramesBatchProcessed += OnFramesBatchProcessed;
            return session;
        });

        UpdateTitleAndSummaries();
    }

    public string Id { get; }
    public SlabRingBuffer RingBuffer => Session.RingBuffer;
    public HighlightEngine HighlightEngine => _highlightEngine;
    public SerialSession Session => _session.Value;
    public event EventHandler? FirstOpened;

    [ObservableProperty] private string _title = string.Empty;

    private int _immediateRefreshQueued;

    public bool ImmediateRenderEnabled { get; set; }

    public event EventHandler? RequestJumpToBottom;
    public event EventHandler? RequestTerminalRefresh;
    public event EventHandler? RequestFocusFindBox;
    public event EventHandler<(string Query, bool Forward)>? RequestSearch;
    public event EventHandler<bool>? RequestNavigateSearch;

    // Port & Connection Config
    [ObservableProperty] private bool _isActiveTab;
    [ObservableProperty] private SerialPortInfo? _selectedPort;
    [ObservableProperty] private bool _isDraft = true;
    public bool HasTerminal => !IsDraft;
    public string DraftDataBits
    {
        get => DataBits.ToString(CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var dataBits))
            {
                DataBits = dataBits;
            }
        }
    }

    public string DraftStopBits
    {
        get => StopBits switch
        {
            SerialStopBits.One => "1",
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            _ => "1",
        };
        set => StopBits = value switch
        {
            "1.5" => SerialStopBits.OnePointFive,
            "2" => SerialStopBits.Two,
            _ => SerialStopBits.One,
        };
    }
    public string PortDetailsText => FormatPortDetails(SelectedPort);

    public static string FormatPortDetails(SerialPortInfo? port)
    {
        if (port is null)
        {
            return LocalizationService.IsChinese ? "未检测到串口" : "No serial ports detected";
        }

        var kind = !string.IsNullOrWhiteSpace(port.Vid) && !string.IsNullOrWhiteSpace(port.Pid)
            ? "USB"
            : (LocalizationService.IsChinese ? "串口" : "Serial");
        var details = new List<string> { $"{port.PortName} [{kind}]" };
        if (!string.IsNullOrWhiteSpace(port.Vid) && !string.IsNullOrWhiteSpace(port.Pid))
        {
            details.Add($"VID:PID {port.VidPidDisplay}");
        }
        if (!string.IsNullOrWhiteSpace(port.Manufacturer)) details.Add($"{(LocalizationService.IsChinese ? "厂商" : "Vendor")} {port.Manufacturer}");
        if (!string.IsNullOrWhiteSpace(port.ProductName)) details.Add($"{(LocalizationService.IsChinese ? "产品" : "Product")} {port.ProductName}");
        if (!string.IsNullOrWhiteSpace(port.SerialNumber)) details.Add($"{(LocalizationService.IsChinese ? "序列号" : "SN")} {port.SerialNumber}");
        return string.Join(' ', details);
    }
    [ObservableProperty] private string _selectedBaudPreset = "115200";
    [ObservableProperty] private string _customBaudText = "115200";
    [ObservableProperty] private int _baudRate;
    [ObservableProperty] private int _dataBits;
    [ObservableProperty] private SerialParity _parity;
    [ObservableProperty] private SerialStopBits _stopBits;
    [ObservableProperty] private SerialFlowControl _flowControl;
    [ObservableProperty] private bool _autoOpenOnStartup;
    [ObservableProperty] private bool _autoReconnect;
    [ObservableProperty] private MockThroughputPreset _mockPreset;

    // Connection State & Live Badges
    [ObservableProperty] private SessionConnectionState _connectionState = SessionConnectionState.Disconnected;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private IBrush _statusDotBrush = new SolidColorBrush(Color.Parse("#6E7781"));
    [ObservableProperty] private string _durationText = "—";
    [ObservableProperty] private string _connectionErrorText = string.Empty;

    // Signal Lines
    [ObservableProperty] private bool _dtrEnabled;
    [ObservableProperty] private bool _rtsEnabled;
    [ObservableProperty] private bool _ctsHigh;
    [ObservableProperty] private bool _dsrHigh;
    [ObservableProperty] private bool _dcdHigh;
    [ObservableProperty] private bool _riHigh;

    // Framing
    [ObservableProperty] private FramingMode _framingMode;
    [ObservableProperty] private int _framingTimeoutMs;
    [ObservableProperty] private int _framingFixedLength;
    [ObservableProperty] private string _framingHeaderHex;
    [ObservableProperty] private string _framingFooterHex;

    // Accordion Right-Side Summaries
    [ObservableProperty] private string _portSummary = string.Empty;
    [ObservableProperty] private string _paramsSummary = string.Empty;
    [ObservableProperty] private string _pinsSummary = string.Empty;
    [ObservableProperty] private string _framingSummary = string.Empty;

    // Terminal Controls
    [ObservableProperty] private int _lineCount;
    [ObservableProperty] private bool _isHexDisplay;
    [ObservableProperty] private bool _showTimestamp = true;
    [ObservableProperty] private bool _isLineMode = true;
    [ObservableProperty] private bool _isTerminalMode;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _isAtBottom = true;
    [ObservableProperty] private bool _isFindBarOpen;
    [ObservableProperty] private bool _isPlotterOpen;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _searchMatchBadge = "—";
    [ObservableProperty] private string _selectionInspectorText = string.Empty;
    private int _bookmarkCounter;
    public PlotDataBuffer PlotData { get; } = new();

    // Enhanced Send Panel (FeiyuSerial collapsible TX card + inline quick-send + live byte preview + history popover)
    [ObservableProperty] private bool _isTxCollapsed;
    [ObservableProperty] private bool _isHistoryPopoverOpen;
    [ObservableProperty] private string _quickSendText = string.Empty;
    [ObservableProperty] private string _sendText = string.Empty;
    [ObservableProperty] private string _txPreviewText = string.Empty;
    [ObservableProperty] private IBrush _txPreviewBrush = new SolidColorBrush(Color.Parse("#8F8F8F"));
    private int _historyCursor = -1;
    private string _historyDraftBackup = string.Empty;
    [ObservableProperty] private bool _sendIsHex;
    [ObservableProperty] private string _selectedLineEnding = "CRLF";
    [ObservableProperty] private bool _enableEscape = true;
    [ObservableProperty] private string _selectedChecksum = "None";
    [ObservableProperty] private bool _isLoopSending;
    [ObservableProperty] private int _loopIntervalMs = 500;
    [ObservableProperty] private string _sendErrorText = string.Empty;

    // Throughput Stats
    [ObservableProperty] private string _rxRateText = "0 B/s";
    [ObservableProperty] private string _txRateText = "0 B/s";
    [ObservableProperty] private string _rxTotalText = "RX: 0 B (0)";
    [ObservableProperty] private string _txTotalText = "TX: 0 B (0)";
    [ObservableProperty] private string _statusRxBytesText = "0 B";
    [ObservableProperty] private string _statusTxBytesText = "0 B";
    [ObservableProperty] private long _statusRxFrames;
    [ObservableProperty] private long _statusTxFrames;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusDroppedFrames))] private long _droppedFrames;
    public long StatusDroppedFrames => DroppedFrames;
    public bool HasDroppedFrames => DroppedFrames > 0;
    public string StatusDroppedFramesText => DroppedFrames.ToString("N0", CultureInfo.CurrentCulture);
    public bool IsStatusDurationVisible => IsConnected;
    public string StatusConnectionText => ConnectionState switch
    {
        SessionConnectionState.Connected => SelectedPort?.PortName ?? (LocalizationService.IsChinese ? "已连接" : "Connected"),
        SessionConnectionState.Reconnecting => LocalizationService.IsChinese ? "等待设备回来…" : "Waiting for the device…",
        SessionConnectionState.Faulted => LocalizationService.IsChinese ? "已断开" : "Disconnected",
        _ => LocalizationService.IsChinese ? "未连接" : "Not connected",
    };
    public string StatusConfigText => IsConnected ? $" · {BuildCurrentSettings().ToShortSummary()}" : string.Empty;

    // Disk Logging (aligned with FeiyuSerial Recording view)
    public static string[] LogTextFormatOptions { get; } = ["ASCII（原样）", "HEX（每行 16 字节）"];

    [ObservableProperty] private bool _isLoggingToDisk;
    [ObservableProperty] private bool _isLoggingPaused;
    [ObservableProperty] private string _logDirectory;
    [ObservableProperty] private string _logFilePath = string.Empty;
    [ObservableProperty] private bool _logWriteRaw = true;
    [ObservableProperty] private bool _logWriteText = true;
    [ObservableProperty] private bool _logWriteDisplay;
    [ObservableProperty] private bool _logAppendMode;
    [ObservableProperty] private int _logTextFormatIndex;
    [ObservableProperty] private LogFileFormat _logFormat = LogFileFormat.RawBinary;
    [ObservableProperty] private int _logMaxFileSizeMb;
    [ObservableProperty] private string _loggedBytesText = "0 B";
    [ObservableProperty] private string _loggedSkippedBytesText = "0 B";
    [ObservableProperty] private long _loggedDroppedChunks;
    [ObservableProperty] private string _logErrorText = string.Empty;
    [ObservableProperty] private string _activeLogFilePath = string.Empty;

    public string LogRawPathDisplay => LogPathDeriver.DerivePaths(EffectiveLogBasePath, LogWriteRaw, LogWriteText, LogWriteDisplay).RawPath ?? "—";
    public string LogTextPathDisplay => LogPathDeriver.DerivePaths(EffectiveLogBasePath, LogWriteRaw, LogWriteText, LogWriteDisplay).TextPath ?? "—";
    public string LogDisplayPathDisplay => LogPathDeriver.DerivePaths(EffectiveLogBasePath, LogWriteRaw, LogWriteText, LogWriteDisplay).DisplayPath ?? "—";
    public bool CanRevealRawLog => LogWriteRaw && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);
    public bool CanRevealTextLog => LogWriteText && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);
    public bool CanRevealDisplayLog => LogWriteDisplay && !string.IsNullOrWhiteSpace(EffectiveLogBasePath);

    private string EffectiveLogBasePath => !string.IsNullOrWhiteSpace(ActiveLogFilePath)
        ? ActiveLogFilePath
        : (!string.IsNullOrWhiteSpace(LogFilePath)
            ? LogFilePath
            : Path.Combine(
                string.IsNullOrWhiteSpace(LogDirectory)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HaGemiSerialLogs")
                    : LogDirectory,
                $"{(SelectedPort?.PortName ?? "session").Replace(" ", "_")}.log"));

    partial void OnLogFilePathChanged(string value) => NotifyLogPathProperties();
    partial void OnLogDirectoryChanged(string value) => NotifyLogPathProperties();
    partial void OnActiveLogFilePathChanged(string value) => NotifyLogPathProperties();
    partial void OnLogWriteRawChanged(bool value) => NotifyLogPathProperties();
    partial void OnLogWriteTextChanged(bool value) => NotifyLogPathProperties();
    partial void OnLogWriteDisplayChanged(bool value) => NotifyLogPathProperties();

    partial void OnLogTextFormatIndexChanged(int value)
    {
        LogFormat = value == 1 ? LogFileFormat.FormattedHex : LogFileFormat.FormattedText;
    }

    private void NotifyLogPathProperties()
    {
        OnPropertyChanged(nameof(LogRawPathDisplay));
        OnPropertyChanged(nameof(LogTextPathDisplay));
        OnPropertyChanged(nameof(LogDisplayPathDisplay));
        OnPropertyChanged(nameof(CanRevealRawLog));
        OnPropertyChanged(nameof(CanRevealTextLog));
        OnPropertyChanged(nameof(CanRevealDisplayLog));
    }

    // File Transfer
    [ObservableProperty] private FileTransferProtocol _transferProtocol = FileTransferProtocol.XModem1K;
    [ObservableProperty] private string _transferFilePath = string.Empty;
    [ObservableProperty] private bool _isTransferring;
    [ObservableProperty] private double _transferPercent;
    [ObservableProperty] private string _transferStatusText = string.Empty;

    public bool IsMockPort => SelectedPort?.IsMock == true;
    public bool IsCustomBaudSelected => SelectedBaudPreset == "自定义…";
    public string TabDisplayLabel => IsDraft
        ? (LocalizationService.IsChinese ? "新建连接" : "New connection")
        : (SelectedPort is { Alias.Length: > 0 } aliased
            ? $"{aliased.PortName} ({aliased.Alias}) @ {BaudRate}"
            : $"{SelectedPort?.PortName} @ {BaudRate}") + (ConnectionState switch
        {
            SessionConnectionState.Disconnected => LocalizationService.IsChinese ? " · 已关闭" : " · closed",
            SessionConnectionState.Reconnecting => LocalizationService.IsChinese ? " · 等待重连" : " · reconnecting",
            SessionConnectionState.Faulted => LocalizationService.IsChinese ? " · 已断开" : " · disconnected",
            _ => string.Empty
        });
    public string DraftSummary => SelectedPort is null
        ? (LocalizationService.IsChinese ? "未检测到串口，插入设备后自动刷新" : "No port detected; the list refreshes when one is plugged in")
        : (LocalizationService.IsChinese ? $"将以 {SelectedPort.PortName} {ParamsSummary} 打开（参数在左侧）"
            : $"Open {SelectedPort.PortName} {ParamsSummary} (parameters in the sidebar)");

    public string OpenCloseButtonLabel => IsConnected
        ? (LocalizationService.IsChinese ? "关闭串口" : "Close Port")
        : (LocalizationService.IsChinese ? "打开串口" : "Open Port");

    partial void OnSelectedBaudPresetChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomBaudSelected));
        if (value != "自定义…" && int.TryParse(value, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            BaudRate = parsed;
            CustomBaudText = value;
        }
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        UpdateTitleAndSummaries();
    }

    partial void OnCustomBaudTextChanged(string value)
    {
        if (int.TryParse(value?.Trim(), CultureInfo.InvariantCulture, out var parsed) && parsed >= 110)
        {
            BaudRate = parsed;
        }
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        UpdateTitleAndSummaries();
    }

    partial void OnSendTextChanged(string value) => UpdateTxBytePreview();
    partial void OnSendIsHexChanged(bool value) => UpdateTxBytePreview();
    partial void OnEnableEscapeChanged(bool value) => UpdateTxBytePreview();
    partial void OnSelectedLineEndingChanged(string value) => UpdateTxBytePreview();
    partial void OnSelectedChecksumChanged(string value) => UpdateTxBytePreview();

    public void UpdateTxBytePreview()
    {
        if (string.IsNullOrEmpty(SendText))
        {
            TxPreviewText = string.Empty;
            TxPreviewBrush = new SolidColorBrush(Color.Parse("#8F8F8F"));
            return;
        }

        try
        {
            if (SendIsHex && !TryValidateHexTokens(SendText, out var badIndex, out var badToken))
            {
                TxPreviewText = $"HEX 第 {badIndex} 个字节无效: \"{badToken}\"";
                TxPreviewBrush = new SolidColorBrush(Color.Parse("#F14C4C"));
                return;
            }

            var bytes = PayloadCodec.EncodeSendPayload(SendText, SendIsHex, EnableEscape, SelectedLineEnding, SelectedChecksum);
            var hex = PayloadCodec.ToSpacedHex(bytes, 12);
            var suffix = bytes.Length > 12 ? " …" : string.Empty;
            TxPreviewText = bytes.Length > 0 ? $"{bytes.Length} B：{hex}{suffix}" : string.Empty;
            TxPreviewBrush = new SolidColorBrush(Color.Parse("#8F8F8F"));
        }
        catch (Exception ex)
        {
            TxPreviewText = ex.Message;
            TxPreviewBrush = new SolidColorBrush(Color.Parse("#F14C4C"));
        }
    }

    public static bool TryValidateHexTokens(string input, out int badIndex, out string badToken)
    {
        badIndex = 0;
        badToken = string.Empty;
        var tokens = input.Split([' ', '\t', '\r', '\n', ',', ';', '-'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var raw = tokens[i];
            var tok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
            if (tok.Length == 0 || tok.Length % 2 != 0)
            {
                badIndex = i + 1;
                badToken = raw;
                return false;
            }

            for (var c = 0; c < tok.Length; c++)
            {
                if (!Uri.IsHexDigit(tok[c]))
                {
                    badIndex = i + 1;
                    badToken = raw;
                    return false;
                }
            }
        }

        return true;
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
            TxPreviewBrush = new SolidColorBrush(Color.Parse("#F14C4C"));
        }
    }

    [RelayCommand]
    public void TogglePlotter()
    {
        if (IsDraft) return;
        IsPlotterOpen = !IsPlotterOpen;
    }

    [RelayCommand]
    public void ClearPlotter()
    {
        PlotData.Clear();
        RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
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

        var next = _historyCursor + step;
        if (next < -1)
        {
            next = -1;
        }
        else if (next >= history.Count)
        {
            next = history.Count - 1;
        }

        _historyCursor = next;
        SendText = _historyCursor == -1 ? _historyDraftBackup : history[_historyCursor];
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

    partial void OnSelectedPortChanged(SerialPortInfo? value)
    {
        if (value?.IsMock == true)
        {
            MockPreset = value.PortName switch
            {
                "MOCK-10M" => MockThroughputPreset.Extreme10MBps,
                "MOCK-LB" => MockThroughputPreset.LoopbackOnly,
                _ => MockThroughputPreset.High2MBps,
            };
        }
        ConnectionErrorText = string.Empty;
        OnPropertyChanged(nameof(IsMockPort));
        OnPropertyChanged(nameof(PortDetailsText));
        OnPropertyChanged(nameof(StatusConnectionText));
        OnPropertyChanged(nameof(StatusConfigText));
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        UpdateTitleAndSummaries();
    }

    partial void OnBaudRateChanged(int value) => UpdateTitleAndSummaries();
    partial void OnDataBitsChanged(int value)
    {
        OnPropertyChanged(nameof(DraftDataBits));
        UpdateTitleAndSummaries();
    }
    partial void OnParityChanged(SerialParity value) => UpdateTitleAndSummaries();
    partial void OnStopBitsChanged(SerialStopBits value)
    {
        OnPropertyChanged(nameof(DraftStopBits));
        UpdateTitleAndSummaries();
    }
    partial void OnMockPresetChanged(MockThroughputPreset value) => UpdateTitleAndSummaries();
    partial void OnFramingModeChanged(FramingMode value) => ApplyFramingLive();
    partial void OnFramingTimeoutMsChanged(int value) => ApplyFramingLive();
    partial void OnFramingFixedLengthChanged(int value) => ApplyFramingLive();
    partial void OnFramingHeaderHexChanged(string value) => ApplyFramingLive();
    partial void OnFramingFooterHexChanged(string value) => ApplyFramingLive();

    partial void OnDtrEnabledChanged(bool value)
    {
        UpdateTitleAndSummaries();
        if (IsConnected)
        {
            _ = SetDtrSafeAsync(value);
        }
    }

    partial void OnRtsEnabledChanged(bool value)
    {
        UpdateTitleAndSummaries();
        if (IsConnected)
        {
            _ = SetRtsSafeAsync(value);
        }
    }

    private async Task SetDtrSafeAsync(bool enabled)
    {
        try { await Session.SetDtrAsync(enabled).ConfigureAwait(false); }
        catch { /* ignore disconnect race during pin toggle */ }
    }

    private async Task SetRtsSafeAsync(bool enabled)
    {
        try { await Session.SetRtsAsync(enabled).ConfigureAwait(false); }
        catch { /* ignore disconnect race during pin toggle */ }
    }

    partial void OnIsLoopSendingChanged(bool value)
    {
        if (value)
        {
            StartLoopSend();
        }
        else
        {
            CancelLoopSendToken();
        }
    }

    private bool CanToggleConnection() => IsConnected || ConnectionState == SessionConnectionState.Reconnecting
        || (SelectedPort is not null && (!IsCustomBaudSelected ||
            (int.TryParse(CustomBaudText, CultureInfo.InvariantCulture, out var baud) && baud >= 110)));

    [RelayCommand(CanExecute = nameof(CanToggleConnection))]
    public async Task ToggleConnectionAsync()
    {
        if (!CanToggleConnection()) return;
        ConnectionErrorText = string.Empty;
        if (IsConnected || ConnectionState == SessionConnectionState.Reconnecting)
        {
            StopLoopSend();
            await Session.DisconnectAsync();
            UpdateConnectionState(Session.State);
            return;
        }

        try
        {
            ApplyFramingLive();
            var settings = BuildCurrentSettings();
            await Session.ConnectAsync(settings);
            UpdateConnectionState(Session.State);
            if (IsDraft)
            {
                IsDraft = false;
                OnPropertyChanged(nameof(HasTerminal));
                UpdateTitleAndSummaries();
                FirstOpened?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            ConnectionErrorText = ex.Message;
        }
    }

    [RelayCommand]
    public void CloseSession() => _onCloseRequested(this);

    [RelayCommand]
    public async Task SendCurrentPayloadAsync()
    {
        await SendCustomPayloadAsync(SendText, SendIsHex, EnableEscape, SelectedLineEnding, SelectedChecksum, recordHistory: true);
    }

    public async Task SendCustomPayloadAsync(
        string payloadText,
        bool isHex,
        bool enableEscape,
        string lineEnding,
        string checksumMode,
        bool recordHistory = false)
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

            await Session.SendAsync(bytes);
            if (recordHistory && !string.IsNullOrWhiteSpace(payloadText))
            {
                _onHistoryAdded(payloadText);
                _historyCursor = -1;
            }

            var hexPrev = PayloadCodec.ToSpacedHex(bytes, 12) + (bytes.Length > 12 ? " …" : string.Empty);
            TxPreviewText = (LocalizationService.IsChinese ? "已发送 " : "Sent ") + $"{bytes.Length} B: {hexPrev}";
            TxPreviewBrush = new SolidColorBrush(Color.Parse("#89D185"));
        }
        catch (Exception ex)
        {
            SendErrorText = ex.Message;
            TxPreviewText = ex.Message;
            TxPreviewBrush = new SolidColorBrush(Color.Parse("#F14C4C"));
        }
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

    public async Task SendRawTerminalBytesAsync(byte[] bytes)
    {
        if (!IsConnected || bytes.Length == 0)
        {
            return;
        }

        try
        {
            await Session.SendAsync(bytes);
            if (IsTerminalMode)
            {
                Session.TerminalScreen.Feed(bytes);
            }
            RequestTerminalRefresh?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            SendErrorText = ex.Message;
        }
    }

    [RelayCommand]
    public void SetSendAscii() => SendIsHex = false;

    [RelayCommand]
    public void SetSendHex() => SendIsHex = true;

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
    public void ToggleTxCollapsed() => IsTxCollapsed = !IsTxCollapsed;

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

    [RelayCommand]
    public void ExecuteSearch() => RequestSearch?.Invoke(this, (SearchQuery, true));

    [RelayCommand]
    public void SearchPrevious() => RequestNavigateSearch?.Invoke(this, false);

    [RelayCommand]
    public void SearchNext() => RequestNavigateSearch?.Invoke(this, true);

    [RelayCommand]
    public async Task ToggleDiskLoggingAsync()
    {
        if (IsDraft) return;
        LogErrorText = string.Empty;
        if (IsLoggingToDisk)
        {
            await Session.StopDiskLoggingAsync();
            IsLoggingToDisk = false;
            IsLoggingPaused = false;
            LoggedSkippedBytesText = "0 B";
            LoggedDroppedChunks = 0;
            return;
        }

        if (!LogWriteRaw && !LogWriteText && !LogWriteDisplay)
        {
            LogErrorText = "请至少勾选一种输出格式（原始数据 / 文本日志 / 显示文本）";
            return;
        }

        var targetPath = EffectiveLogBasePath;
        var dir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = string.IsNullOrWhiteSpace(LogDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "HaGemiSerialLogs")
                : LogDirectory;
        }
        else
        {
            LogDirectory = dir;
        }

        var filePrefix = Path.GetFileNameWithoutExtension(targetPath);
        if (string.IsNullOrWhiteSpace(filePrefix))
        {
            filePrefix = SelectedPort?.PortName.Replace(" ", "_") ?? "serial";
        }

        var (rawPath, textPath, displayPath) = LogPathDeriver.DerivePaths(targetPath, LogWriteRaw, LogWriteText, LogWriteDisplay);
        var textFormat = LogTextFormatIndex == 1 ? LogFileFormat.FormattedHex : LogFileFormat.FormattedText;

        Session.StartDiskLogging(new LogWriterOptions
        {
            DirectoryPath = dir,
            FilePrefix = filePrefix,
            Format = LogWriteText ? textFormat : LogFileFormat.RawBinary,
            RawFilePath = rawPath,
            TextFilePath = textPath,
            DisplayFilePath = displayPath,
            TextFormat = textFormat,
            AppendMode = LogAppendMode,
            StreamBufferBytes = 128 * 1024,
            FlushIntervalMs = 200,
            MaxFileSizeBytes = LogMaxFileSizeMb <= 0 ? long.MaxValue : LogMaxFileSizeMb * 1024L * 1024L,
        });
        ActiveLogFilePath = targetPath;
        IsLoggingToDisk = true;
        IsLoggingPaused = false;
        NotifyLogPathProperties();
    }

    [RelayCommand]
    public void RevealLogFile(string? kind)
    {
        var path = kind switch
        {
            "raw" => !string.IsNullOrWhiteSpace(Session.CurrentLogRawPath) ? Session.CurrentLogRawPath : LogRawPathDisplay,
            "display" => !string.IsNullOrWhiteSpace(Session.CurrentLogDisplayPath) ? Session.CurrentLogDisplayPath : LogDisplayPathDisplay,
            _ => !string.IsNullOrWhiteSpace(Session.CurrentLogTextPath) ? Session.CurrentLogTextPath : LogTextPathDisplay,
        };

        if (string.IsNullOrWhiteSpace(path) || path == "—")
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true,
                });
                return;
            }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true,
                });
            }
        }
        catch
        {
            // Ignore shell open failure
        }
    }

    [RelayCommand]
    public void TogglePauseLogging()
    {
        if (!IsLoggingToDisk || !_session.IsValueCreated)
        {
            return;
        }

        var next = !IsLoggingPaused;
        Session.SetLoggingPaused(next);
        IsLoggingPaused = next;
    }

    [RelayCommand]
    public async Task StartFileTransferAsync()
    {
        if (IsTransferring)
        {
            return;
        }

        if (!IsConnected)
        {
            TransferStatusText = LocalizationService.IsChinese ? "请先打开串口" : "Open port first";
            return;
        }

        if (string.IsNullOrWhiteSpace(TransferFilePath) || !File.Exists(TransferFilePath))
        {
            TransferStatusText = LocalizationService.IsChinese ? "请选择有效文件" : "Select a valid file";
            return;
        }

        IsTransferring = true;
        TransferPercent = 0;
        TransferStatusText = LocalizationService.IsChinese ? "正在传输..." : "Transferring...";
        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _transferCts, cts);
        prevCts?.Cancel();
        prevCts?.Dispose();

        var progress = new Progress<FileTransferProgress>(p =>
        {
            TransferPercent = p.Percent;
            TransferStatusText = $"{p.StatusText} ({p.Percent:F1}% · {FormatRate(p.BytesPerSecond)} · Retries:{p.Retries})";
        });

        try
        {
            await Session.RunExclusiveTransportAsync(
                (transport, ct) => SerialFileTransferEngine.SendFileAsync(
                    transport,
                    TransferFilePath,
                    TransferProtocol,
                    progress,
                    ct),
                cts.Token);
        }
        catch (OperationCanceledException)
        {
            TransferStatusText = LocalizationService.IsChinese ? "已取消传输" : "Transfer canceled";
        }
        catch (Exception ex)
        {
            TransferStatusText = $"Error: {ex.Message}";
        }
        finally
        {
            IsTransferring = false;
            if (ReferenceEquals(Interlocked.CompareExchange(ref _transferCts, null, cts), cts))
            {
                cts.Dispose();
            }
        }
    }

    [RelayCommand]
    public void CancelFileTransfer()
    {
        var cts = Volatile.Read(ref _transferCts);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Refreshes both numeric stats and the terminal viewport.
    /// </summary>
    public void RefreshUiTick()
    {
        RefreshStatsTick();
        RefreshTerminalFrame();
    }

    /// <summary>
    /// Low-frequency stats update (~12.5 Hz) to avoid per-frame string formatting and binding churn.
    /// </summary>
    public void RefreshStatsTick()
    {
        if (IsDraft) return;
        var st = Session.SampleStats();
        LineCount = RingBuffer.GetStats().Count;
        RxRateText = FormatRate(st.RxBytesPerSecond);
        TxRateText = FormatRate(st.TxBytesPerSecond);
        StatusRxBytesText = FormatBytes(st.TotalRxBytes);
        StatusTxBytesText = FormatBytes(st.TotalTxBytes);
        StatusRxFrames = st.TotalRxFrames;
        StatusTxFrames = st.TotalTxFrames;
        RxTotalText = $"RX: {StatusRxBytesText} ({st.TotalRxFrames:N0})";
        TxTotalText = $"TX: {StatusTxBytesText} ({st.TotalTxFrames:N0})";
        DroppedFrames = st.DroppedFrames;
        DurationText = IsConnected ? FormatDuration(st.ConnectedDuration) : "—";
        OnPropertyChanged(nameof(StatusDroppedFramesText));
        OnPropertyChanged(nameof(HasDroppedFrames));
        IsLoggingToDisk = st.IsLoggingToDisk;
        LoggedBytesText = FormatBytes(st.LoggedBytes);
        if (st.IsLoggingToDisk)
        {
            IsLoggingPaused = Session.IsLoggingPaused;
            LoggedSkippedBytesText = FormatBytes(Session.LoggedSkippedBytes);
            LoggedDroppedChunks = Session.LoggedDroppedChunks;
            var logErr = Session.LogLastError;
            if (!string.IsNullOrEmpty(logErr))
            {
                LogErrorText = $"记录写入异常：{logErr}";
            }
        }
    }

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
        Interlocked.Exchange(ref _immediateRefreshQueued, 0);
        RefreshTerminalFrame();
    }

    public void UpdateTitleAndSummaries()
    {
        var statusDot = ConnectionState switch
        {
            SessionConnectionState.Connected => "●",
            SessionConnectionState.Reconnecting => "◐",
            _ => "○",
        };

        Title = IsDraft ? TabDisplayLabel : $"{statusDot} {TabDisplayLabel}";
        OnPropertyChanged(nameof(TabDisplayLabel));
        PortSummary = SelectedPort is { IsMock: true }
            ? $"{SelectedPort.PortName} · {MockPreset}"
            : SelectedPort?.PortName ?? "—";
        var baudText = IsDraft && IsCustomBaudSelected
            ? (string.IsNullOrWhiteSpace(CustomBaudText) ? "?" : CustomBaudText.Trim()) : null;
        ParamsSummary = BuildCurrentSettings().ToShortSummary(baudText);
        OnPropertyChanged(nameof(DraftSummary));

        var hi = LocalizationService.IsChinese ? "高" : "H";
        var lo = LocalizationService.IsChinese ? "低" : "L";
        PinsSummary = $"DTR {(DtrEnabled ? hi : lo)} · RTS {(RtsEnabled ? hi : lo)}";
        FramingSummary = BuildFramingOptions().ToShortSummary(LocalizationService.IsChinese);
        OnPropertyChanged(nameof(OpenCloseButtonLabel));
    }

    public SerialPortSettings BuildCurrentSettings() => new()
    {
        PortName = SelectedPort?.PortName ?? string.Empty,
        BaudRate = BaudRate,
        DataBits = DataBits,
        Parity = Parity,
        StopBits = StopBits,
        FlowControl = FlowControl,
        DtrEnable = DtrEnabled,
        RtsEnable = RtsEnabled,
        AutoOpenOnStartup = AutoOpenOnStartup,
        AutoReconnect = AutoReconnect,
    };

    public FramingOptions BuildFramingOptions()
    {
        byte[] header;
        byte[] footer;
        try { header = PayloadCodec.ParseHex(FramingHeaderHex); } catch { header = [0xAA, 0x55]; }
        try { footer = PayloadCodec.ParseHex(FramingFooterHex); } catch { footer = [0x0D, 0x0A]; }

        return new FramingOptions
        {
            Mode = FramingMode,
            TimeoutMs = Math.Clamp(FramingTimeoutMs, 1, 5000),
            FixedLengthBytes = Math.Clamp(FramingFixedLength, 1, 65536),
            HeaderBytes = header,
            FooterBytes = footer,
        };
    }

    private Task? _autoReplyWorkerTask;
    private int _disposed;

    public void PrepareForCloseOnUiThread()
    {
        CancelLoopSendToken();
        if (IsLoopSending)
        {
            IsLoopSending = false;
        }

        CancelFileTransfer();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        CancelLoopSendToken();
        CancelFileTransfer();

        // Unsubscribe & stop SerialSession FIRST so OnFramesBatchProcessed can no longer touch _autoReplyCts
        if (_session.IsValueCreated)
        {
            Session.StateChanged -= OnSessionStateChanged;
            Session.PinStatesChanged -= OnSessionPinStatesChanged;
            Session.FramesBatchProcessed -= OnFramesBatchProcessed;
            await Session.DisposeAsync().ConfigureAwait(false);
        }

        _autoReplyChannel.Writer.TryComplete();
        await _autoReplyCts.CancelAsync().ConfigureAwait(false);
        if (_autoReplyWorkerTask is not null)
        {
            try { await _autoReplyWorkerTask.ConfigureAwait(false); } catch { /* normal cancel */ }
            _autoReplyWorkerTask = null;
        }

        _autoReplyCts.Dispose();
    }

    private void OnSessionStateChanged(object? sender, SessionConnectionState state)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) == 0) UpdateConnectionState(state);
        });
    }

    private void OnSessionPinStatesChanged(object? sender, SerialPinStates pins)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) == 0) ApplyPinStates(pins);
        });
    }

    private ISerialTransport CreateTransport()
    {
        ISerialTransport transport = SelectedPort is { IsMock: true }
            ? new MockSerialTransport(new MockSerialOptions
            {
                PortName = SelectedPort.PortName,
                Preset = MockPreset,
                ChunkSizeBytes = MockPreset == MockThroughputPreset.Extreme10MBps ? 32 * 1024 : 16 * 1024,
                EnableLoopback = true,
                UseAsciiTelemetryLines = true,
            })
            : new Win32SerialTransport();

        _activeTransportRef = transport;
        return transport;
    }

    private void ApplyFramingLive()
    {
        if (_session.IsValueCreated) Session.UpdateFraming(BuildFramingOptions());
        UpdateTitleAndSummaries();
    }

    private void UpdateConnectionState(SessionConnectionState state)
    {
        ConnectionState = state;
        IsConnected = state == SessionConnectionState.Connected;
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        StatusDotBrush = state switch
        {
            SessionConnectionState.Connected => new SolidColorBrush(Color.Parse("#3FB950")),
            SessionConnectionState.Reconnecting => new SolidColorBrush(Color.Parse("#E89B3C")),
            SessionConnectionState.Faulted => new SolidColorBrush(Color.Parse("#F85149")),
            _ => new SolidColorBrush(Color.Parse("#6E7781")),
        };

        OnPropertyChanged(nameof(StatusConnectionText));
        OnPropertyChanged(nameof(StatusConfigText));
        OnPropertyChanged(nameof(IsStatusDurationVisible));

        UpdateTitleAndSummaries();
    }

    private void ApplyPinStates(SerialPinStates pins)
    {
        CtsHigh = pins.Cts;
        DsrHigh = pins.Dsr;
        DcdHigh = pins.Dcd;
        RiHigh = pins.Ri;
    }

    private void OnFramesBatchProcessed(ReadOnlySpan<byte> payload, ReadOnlySpan<FrameSlice> slices, FrameDirection direction)
    {
        if (ImmediateRenderEnabled && !IsDraft && Interlocked.CompareExchange(ref _immediateRefreshQueued, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(FlushImmediateTerminalRefresh, DispatcherPriority.Render);
        }

        if (direction != FrameDirection.Rx)
        {
            return;
        }

        // Sample up to 8 frames per batch for protocol/auto-reply to preserve 10 MB/s pipeline headroom
        var limit = Math.Min(slices.Length, 8);
        for (var i = 0; i < limit; i++)
        {
            var slice = slices[i];
            var frame = payload.Slice(slice.Offset, slice.Length);

            if (_protocolParser.TryParse(frame, out var parsed) && parsed is not null)
            {
                _onParsedFrame(parsed);
                if (IsPlotterOpen)
                {
                    foreach (var f in parsed.Fields)
                    {
                        if (double.TryParse(f.DisplayValue, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num))
                        {
                            PlotData.FeedNamedValue(f.Name, num);
                        }
                    }
                }
            }

            if (IsPlotterOpen && frame.Length <= 256)
            {
                var textLine = System.Text.Encoding.UTF8.GetString(frame);
                PlotData.FeedTextLine(textLine);
            }

            var actions = _autoResponder.EvaluateRxFrame(frame);
            if (actions.Count > 0)
            {
                EnsureAutoReplyWorkerStarted();
                foreach (var act in actions)
                {
                    _autoReplyChannel.Writer.TryWrite(act);
                }
            }
        }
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

                        if (Session.IsConnected)
                        {
                            await Session.SendAsync(act.Payload, ct).ConfigureAwait(false);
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

    private void StartLoopSend()
    {
        // Only cancel any previous loop token; do NOT reset IsLoopSending to false here!
        CancelLoopSendToken();
        var cts = new CancellationTokenSource();
        _loopSendCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var delay = Math.Clamp(LoopIntervalMs, 20, 60_000);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    if (IsConnected)
                    {
                        await Dispatcher.UIThread.InvokeAsync(SendCurrentPayloadAsync);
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

    private static string FormatRate(double bps) => bps switch
    {
        >= 1024 * 1024 => $"{bps / (1024 * 1024):F2} MB/s",
        >= 1024 => $"{bps / 1024:F1} KB/s",
        _ => $"{bps:F0} B/s",
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):F2} MB",
        >= 1024L => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes} B",
    };

    private static string FormatDuration(TimeSpan duration) =>
        $"{(long)duration.TotalHours}:{duration.Minutes:D2}:{duration.Seconds:D2}";
}
