using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Checksums;
using HaGemiSerial.Protocols.Escaping;
using HaGemiSerial.Protocols.FileTransfer;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class SessionDocumentViewModel : WorkspaceDocumentViewModel, IAsyncDisposable
{
    private static readonly IBrush BrushStatusConnected = new SolidColorBrush(Color.Parse("#3FB950")).ToImmutable();
    private static readonly IBrush BrushStatusReconnecting = new SolidColorBrush(Color.Parse("#E89B3C")).ToImmutable();
    private static readonly IBrush BrushStatusFaulted = new SolidColorBrush(Color.Parse("#F85149")).ToImmutable();

    private readonly SessionDependencies _deps;
    private readonly Lazy<SerialSession> _session;
    private readonly Lock _liveControlLock = new();
    private SerialPortSettings? _pendingLiveSettings;
    private bool? _pendingDtrValue;
    private bool? _pendingRtsValue;
    private bool _liveControlPumpRunning;
    private int _disposed;
    private bool _isConnectionTransitioning;
    private long _lastStatRxBytes = -1;
    private long _lastStatTxBytes = -1;
    private long _lastStatRxFrames = -1;
    private long _lastStatTxFrames = -1;
    private long _lastStatLoggedBytes = -1;
    private long _lastStatLoggedSkippedBytes = -1;
    private long _lastStatConnectedSeconds = -1;
    private long _lastStatLoggedSeconds = -1;
    private double _lastStatRxRate = -1;
    private double _lastStatTxRate = -1;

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
        SessionDependencies dependencies,
        MockThroughputPreset initialMockPreset = MockThroughputPreset.High2MBps)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        Id = $"Session_{Guid.NewGuid():N}";
        _deps = dependencies;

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
            var session = new SerialSession(CreateTransport, buffer, BuildFramingOptions(), _deps.HotPlugMonitor);
            session.StateChanged += OnSessionStateChanged;
            session.PinStatesChanged += OnSessionPinStatesChanged;
            session.FramesBatchProcessed += OnFramesBatchProcessed;
            session.TerminalScreenUpdated += OnTerminalScreenUpdated;
            return session;
        });

        UpdateTitleAndSummaries();
    }

    public override string Id { get; }
    public override bool IsSession => true;
    public override bool IsDraftDocument => IsDraft;
    public override bool HasTerminalDocument => HasTerminal;
    public ObservableCollection<SerialPortInfo> AvailablePorts => _deps.AvailablePorts;
    public SlabRingBuffer RingBuffer => Session.RingBuffer;
    public HighlightEngine HighlightEngine => _deps.HighlightEngine;
    public SerialSession Session => _session.Value;
    public event EventHandler? FirstOpened;
    public event EventHandler? SettingsModified;

    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private SerialPortInfo? _selectedPort;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasTerminal)), NotifyPropertyChangedFor(nameof(IsDraftDocument)), NotifyPropertyChangedFor(nameof(HasTerminalDocument)), NotifyPropertyChangedFor(nameof(ShowTxCard)), NotifyPropertyChangedFor(nameof(ShowSplitChannels))]
    private bool _isDraft = true;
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
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTimeoutFraming), nameof(IsFixedLengthFraming), nameof(IsDelimiterFraming))]
    private FramingMode _framingMode;
    [ObservableProperty] private int _framingTimeoutMs;
    [ObservableProperty] private int _framingFixedLength;
    [ObservableProperty] private string _framingHeaderHex;
    [ObservableProperty] private string _framingFooterHex;

    public bool IsTimeoutFraming => FramingMode == FramingMode.Timeout;
    public bool IsFixedLengthFraming => FramingMode == FramingMode.FixedLength;
    public bool IsDelimiterFraming => FramingMode == FramingMode.Delimiter;

    // Accordion Right-Side Summaries
    [ObservableProperty] private string _portSummary = string.Empty;
    [ObservableProperty] private string _paramsSummary = string.Empty;
    [ObservableProperty] private string _pinsSummary = string.Empty;
    [ObservableProperty] private string _framingSummary = string.Empty;

    // Updated only on the existing UI statistics tick. No per-frame allocations.
    public RateHistory ReceiveHistory { get; } = new();
    public RateHistory TransmitHistory { get; } = new();

    // Throughput Stats
    [ObservableProperty] private string _rxRateText = "0 B/s";
    [ObservableProperty] private string _txRateText = "0 B/s";
    [ObservableProperty] private string _rxTotalText = "RX: 0 B (0)";
    [ObservableProperty] private string _txTotalText = "TX: 0 B (0)";
    [ObservableProperty] private long _statusRxBytes;
    [ObservableProperty] private string _statusRxBytesText = "0 B";
    [ObservableProperty] private string _statusTxBytesText = "0 B";
    [ObservableProperty] private long _statusRxFrames;
    [ObservableProperty] private long _statusTxFrames;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusDroppedFrames)), NotifyPropertyChangedFor(nameof(StatusDroppedFramesText)), NotifyPropertyChangedFor(nameof(HasDroppedFrames))]
    private long _droppedFrames;
    [ObservableProperty] private double? _terminalFontSizeOverride;

    public double ResolveTerminalFontSize(double globalDefault) =>
        Math.Clamp(TerminalFontSizeOverride ?? globalDefault, 8.0, 32.0);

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

    public bool IsMockPort => SelectedPort?.IsMock == true;
    public bool IsRtsManualControlEnabled => FlowControl != SerialFlowControl.RtsCts;
    public bool IsCustomBaudSelected => SelectedBaudPreset == "自定义…";
    internal string? RestoredPortKey { get; set; }
    internal string? RestoredPortName { get; set; }
    public override string TabDisplayLabel => IsDraft
        ? (RestoredPortName is { Length: > 0 } name ? $"{name} @ {BaudRate}" : LocalizationService.IsChinese ? "新建连接" : "New connection")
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
        : $"{SelectedPort.PortName} · {ParamsSummary}";

    public string OpenCloseButtonLabel => ConnectionState switch
    {
        SessionConnectionState.Connected => LocalizationService.IsChinese ? "关闭串口" : "Close Port",
        SessionConnectionState.Reconnecting => LocalizationService.IsChinese ? "取消重连" : "Cancel Reconnect",
        _ => LocalizationService.IsChinese ? "打开串口" : "Open Port",
    };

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

    internal event Action<SessionDocumentViewModel, SerialPortInfo?>? PortChanged;

    internal void ApplyProfile(PortProfile profile)
    {
        var port = profile.Port;
        var baud = port.BaudRate.ToString(CultureInfo.InvariantCulture);
        SelectedBaudPreset = BaudRatePresets.Contains(baud) ? baud : "自定义…";
        CustomBaudText = baud;
        BaudRate = port.BaudRate;
        DataBits = port.DataBits;
        StopBits = port.StopBits;
        FlowControl = port.FlowControl;
        Parity = port.Parity;
        DtrEnabled = port.DtrEnable;
        RtsEnabled = port.RtsEnable;
        AutoReconnect = port.AutoReconnect;
        AutoOpenOnStartup = port.AutoOpenOnStartup;
        FramingMode = profile.Framing.Mode;
        FramingTimeoutMs = profile.Framing.TimeoutMs;
        FramingFixedLength = profile.Framing.FixedLengthBytes;
        FramingHeaderHex = PayloadCodec.ToSpacedHex(profile.Framing.HeaderBytes);
        FramingFooterHex = PayloadCodec.ToSpacedHex(profile.Framing.FooterBytes);
        TerminalFontSizeOverride = profile.FontSize;
        IsHexDisplay = profile.Hex;
        IsLineMode = profile.LineMode;
        if (IsMockPort && profile.MockPreset is { } preset) MockPreset = preset;
        if (profile.Recording is not null) ApplyRecordingOptions(profile.Recording);
        ApplySplitChannelsConfig(profile.SplitChannels);
    }

    partial void OnTerminalFontSizeOverrideChanged(double? value) => SettingsModified?.Invoke(this, EventArgs.Empty);
    partial void OnIsHexDisplayChanged(bool value) => SettingsModified?.Invoke(this, EventArgs.Empty);
    partial void OnIsLineModeChanged(bool value) => SettingsModified?.Invoke(this, EventArgs.Empty);

    partial void OnSelectedPortChanged(SerialPortInfo? oldValue, SerialPortInfo? newValue)
    {
        if (newValue is not null && RestoredPortKey is not null)
        {
            RestoredPortKey = newValue.DeviceIdentityKey;
            RestoredPortName = newValue.PortName;
        }
        var changed = !string.Equals(oldValue?.DeviceIdentityKey, newValue?.DeviceIdentityKey, StringComparison.OrdinalIgnoreCase);
        if (changed && newValue?.IsMock == true)
        {
            MockPreset = newValue.PortName switch
            {
                "MOCK-10M" => MockThroughputPreset.Extreme10MBps,
                "MOCK-LB" => MockThroughputPreset.LoopbackOnly,
                _ => MockThroughputPreset.High2MBps,
            };
        }
        if (changed) PortChanged?.Invoke(this, newValue);
        ConnectionErrorText = string.Empty;
        OnPropertyChanged(nameof(IsMockPort));
        OnPropertyChanged(nameof(PortDetailsText));
        OnPropertyChanged(nameof(StatusConnectionText));
        OnPropertyChanged(nameof(StatusConfigText));
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        UpdateTitleAndSummaries();
    }

    partial void OnBaudRateChanged(int value) { UpdateTitleAndSummaries(); SettingsModified?.Invoke(this, EventArgs.Empty); ApplyPortSettingsLive(); }
    partial void OnDataBitsChanged(int value) { OnPropertyChanged(nameof(DraftDataBits)); UpdateTitleAndSummaries(); SettingsModified?.Invoke(this, EventArgs.Empty); ApplyPortSettingsLive(); }
    partial void OnParityChanged(SerialParity value) { UpdateTitleAndSummaries(); SettingsModified?.Invoke(this, EventArgs.Empty); ApplyPortSettingsLive(); }
    partial void OnStopBitsChanged(SerialStopBits value) { OnPropertyChanged(nameof(DraftStopBits)); UpdateTitleAndSummaries(); SettingsModified?.Invoke(this, EventArgs.Empty); ApplyPortSettingsLive(); }
    partial void OnFlowControlChanged(SerialFlowControl value)
    {
        OnPropertyChanged(nameof(IsRtsManualControlEnabled));
        UpdateTitleAndSummaries();
        SettingsModified?.Invoke(this, EventArgs.Empty);
        ApplyPortSettingsLive();
    }
    partial void OnAutoOpenOnStartupChanged(bool value) => SettingsModified?.Invoke(this, EventArgs.Empty);
    partial void OnAutoReconnectChanged(bool value)
    {
        SettingsModified?.Invoke(this, EventArgs.Empty);
        ApplyPortSettingsLive();
    }

    private void ApplyPortSettingsLive()
    {
        if (!_session.IsValueCreated || Volatile.Read(ref _disposed) != 0) return;
        if (!IsConnected && ConnectionState != SessionConnectionState.Reconnecting) return;
        EnqueueLiveControl(settings: BuildCurrentSettings());
    }

    private void EnqueueLiveControl(SerialPortSettings? settings = null, bool? dtr = null, bool? rts = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        bool startPump;
        using (_liveControlLock.EnterScope())
        {
            if (settings is not null) _pendingLiveSettings = settings;
            if (dtr.HasValue) _pendingDtrValue = dtr;
            if (rts.HasValue) _pendingRtsValue = rts;
            startPump = !_liveControlPumpRunning;
            if (startPump) _liveControlPumpRunning = true;
        }

        if (startPump)
        {
            _ = DrainLiveControlQueueAsync();
        }
    }

    private async Task DrainLiveControlQueueAsync()
    {
        while (Volatile.Read(ref _disposed) == 0)
        {
            SerialPortSettings? settings;
            bool? dtr;
            bool? rts;
            using (_liveControlLock.EnterScope())
            {
                settings = _pendingLiveSettings;
                _pendingLiveSettings = null;
                dtr = _pendingDtrValue;
                _pendingDtrValue = null;
                rts = _pendingRtsValue;
                _pendingRtsValue = null;
                if (settings is null && !dtr.HasValue && !rts.HasValue)
                {
                    _liveControlPumpRunning = false;
                    return;
                }
            }

            if (settings is not null)
            {
                try
                {
                    await Session.UpdatePortSettingsAsync(settings).ConfigureAwait(false);
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (Volatile.Read(ref _disposed) == 0) ConnectionErrorText = string.Empty;
                        });
                    }
                }
                catch (Exception ex)
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (Volatile.Read(ref _disposed) == 0) ConnectionErrorText = $"实时更新串口参数失败：{ex.Message}";
                        });
                    }
                }
            }

            if (dtr.HasValue && Volatile.Read(ref _disposed) == 0)
            {
                try { await Session.SetDtrAsync(dtr.Value).ConfigureAwait(false); }
                catch { /* ignore disconnect race during pin toggle */ }
            }

            if (rts.HasValue && Volatile.Read(ref _disposed) == 0)
            {
                try { await Session.SetRtsAsync(rts.Value).ConfigureAwait(false); }
                catch { /* ignore disconnect race during pin toggle */ }
            }
        }

        using (_liveControlLock.EnterScope())
        {
            _liveControlPumpRunning = false;
        }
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
        if (IsConnected) EnqueueLiveControl(dtr: value);
        SettingsModified?.Invoke(this, EventArgs.Empty);
    }

    partial void OnRtsEnabledChanged(bool value)
    {
        UpdateTitleAndSummaries();
        if (IsConnected) EnqueueLiveControl(rts: value);
        SettingsModified?.Invoke(this, EventArgs.Empty);
    }

    private bool CanToggleConnection() => !_isConnectionTransitioning
        && ConnectionState != SessionConnectionState.Connecting
        && (IsConnected || ConnectionState == SessionConnectionState.Reconnecting
            || (SelectedPort is not null && (!IsCustomBaudSelected ||
                (int.TryParse(CustomBaudText, CultureInfo.InvariantCulture, out var baud) && baud >= 110))));

    [RelayCommand(CanExecute = nameof(CanToggleConnection))]
    public async Task ToggleConnectionAsync()
    {
        if (!CanToggleConnection() || Volatile.Read(ref _disposed) != 0) return;
        _isConnectionTransitioning = true;
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        ConnectionErrorText = string.Empty;
        try
        {
            if (IsConnected || ConnectionState == SessionConnectionState.Reconnecting)
            {
                StopLoopSend();
                CancelFileTransfer();
                await Session.DisconnectAsync();
                if (Volatile.Read(ref _disposed) == 0) UpdateConnectionState(Session.State);
                return;
            }

            ApplyFramingLive();
            var settings = BuildCurrentSettings();
            await Session.ConnectAsync(settings);
            if (Volatile.Read(ref _disposed) != 0)
            {
                await Session.DisconnectAsync().ConfigureAwait(false);
                return;
            }

            UpdateConnectionState(Session.State);
            if (IsDraft)
            {
                IsDraft = false;
                UpdateTitleAndSummaries();
                FirstOpened?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                ConnectionErrorText = ex.Message;
            }
        }
        finally
        {
            _isConnectionTransitioning = false;
            if (Volatile.Read(ref _disposed) == 0)
            {
                ToggleConnectionCommand.NotifyCanExecuteChanged();
            }
        }
    }

    [RelayCommand]
    public void CloseSession() => _deps.OnCloseRequested(this);

    public void RefreshUiTick()
    {
        RefreshStatsTick();
        RefreshTerminalFrame();
    }

    private void ResetRates()
    {
        ReceiveHistory.Clear();
        TransmitHistory.Clear();
        _lastStatRxRate = -1;
        _lastStatTxRate = -1;
        RxRateText = TxRateText = "0 B/s";
    }

    private void ResetStatFormattingCache()
    {
        _lastStatRxBytes = -1;
        _lastStatTxBytes = -1;
        _lastStatRxFrames = -1;
        _lastStatTxFrames = -1;
        _lastStatLoggedBytes = -1;
        _lastStatLoggedSkippedBytes = -1;
        _lastStatConnectedSeconds = -1;
        _lastStatLoggedSeconds = -1;
        _lastStatRxRate = -1;
        _lastStatTxRate = -1;
    }

    public void RefreshStatsTick(bool updateRateHistory = true)
    {
        if (IsDraft || !_session.IsValueCreated) return;
        var st = Session.SampleStats();
        LineCount = RingBuffer.GetStats().Count;
        if (IsConnected)
        {
            if (st.RxBytesPerSecond != _lastStatRxRate)
            {
                _lastStatRxRate = st.RxBytesPerSecond;
                RxRateText = DisplayFormatters.FormatRate(st.RxBytesPerSecond);
            }

            if (st.TxBytesPerSecond != _lastStatTxRate)
            {
                _lastStatTxRate = st.TxBytesPerSecond;
                TxRateText = DisplayFormatters.FormatRate(st.TxBytesPerSecond);
            }

            if (updateRateHistory)
            {
                ReceiveHistory.Push(st.RxBytesPerSecond);
                TransmitHistory.Push(st.TxBytesPerSecond);
            }
        }

        if (st.TotalRxBytes != _lastStatRxBytes || st.TotalRxFrames != _lastStatRxFrames)
        {
            if (st.TotalRxBytes != _lastStatRxBytes)
            {
                StatusRxBytes = st.TotalRxBytes;
                StatusRxBytesText = DisplayFormatters.FormatBytes(st.TotalRxBytes);
            }

            StatusRxFrames = st.TotalRxFrames;
            RxTotalText = $"RX: {StatusRxBytesText} ({st.TotalRxFrames:N0})";
            _lastStatRxBytes = st.TotalRxBytes;
            _lastStatRxFrames = st.TotalRxFrames;
        }

        if (st.TotalTxBytes != _lastStatTxBytes || st.TotalTxFrames != _lastStatTxFrames)
        {
            if (st.TotalTxBytes != _lastStatTxBytes)
            {
                StatusTxBytesText = DisplayFormatters.FormatBytes(st.TotalTxBytes);
            }

            StatusTxFrames = st.TotalTxFrames;
            TxTotalText = $"TX: {StatusTxBytesText} ({st.TotalTxFrames:N0})";
            _lastStatTxBytes = st.TotalTxBytes;
            _lastStatTxFrames = st.TotalTxFrames;
        }

        DroppedFrames = st.DroppedFrames;

        if (IsConnected)
        {
            var connectedSec = (long)st.ConnectedDuration.TotalSeconds;
            if (connectedSec != _lastStatConnectedSeconds)
            {
                _lastStatConnectedSeconds = connectedSec;
                DurationText = DisplayFormatters.FormatDuration(st.ConnectedDuration);
            }
        }
        else if (_lastStatConnectedSeconds != -1 || DurationText != "—")
        {
            _lastStatConnectedSeconds = -1;
            DurationText = "—";
        }

        if (IsLogTransitioning) return;
        var wasLogging = IsLoggingToDisk;
        IsLoggingToDisk = st.IsLoggingToDisk;
        if (st.LoggedBytes != _lastStatLoggedBytes)
        {
            _lastStatLoggedBytes = st.LoggedBytes;
            LoggedBytesText = DisplayFormatters.FormatBytes(st.LoggedBytes);
        }

        LoggedDisplayLines = st.LoggedDisplayLines;
        var loggedSec = (long)st.LoggingDuration.TotalSeconds;
        if (loggedSec != _lastStatLoggedSeconds)
        {
            _lastStatLoggedSeconds = loggedSec;
            LogDurationText = DisplayFormatters.FormatDuration(st.LoggingDuration);
        }

        if (st.IsLoggingToDisk)
        {
            RefreshRecordingPaths();
            IsLoggingPaused = Session.IsLoggingPaused;
            var skipped = Session.LoggedSkippedBytes;
            if (skipped != _lastStatLoggedSkippedBytes)
            {
                _lastStatLoggedSkippedBytes = skipped;
                LoggedSkippedBytesText = DisplayFormatters.FormatBytes(skipped);
            }
            LoggedDroppedChunks = Session.LoggedDroppedChunks;
            var logErr = Session.LogLastError;
            if (!string.IsNullOrEmpty(logErr))
            {
                LogErrorText = $"记录写入异常：{logErr}";
            }
        }
        else if (wasLogging)
        {
            IsLoggingPaused = false;
            ActiveLogFilePath = string.Empty;
            _lastStatLoggedSkippedBytes = -1;
            var logErr = Session.LogLastError;
            if (!string.IsNullOrEmpty(logErr))
            {
                LogErrorText = $"记录写入失败已自动停止：{logErr}";
            }
        }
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
        if (_loopSendTask is { } loopTask)
        {
            try { await loopTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { /* normal cancel */ }
            _loopSendTask = null;
        }
        CancelFileTransfer();

        // Unsubscribe & stop SerialSession FIRST so OnFramesBatchProcessed can no longer touch _autoReplyCts
        if (_session.IsValueCreated)
        {
            Session.StateChanged -= OnSessionStateChanged;
            Session.PinStatesChanged -= OnSessionPinStatesChanged;
            Session.FramesBatchProcessed -= OnFramesBatchProcessed;
            Session.TerminalScreenUpdated -= OnTerminalScreenUpdated;
            await Session.DisposeAsync().ConfigureAwait(false);
        }

        await DisposeAutoReplyWorkerAsync().ConfigureAwait(false);
    }

    private void OnSessionStateChanged(object? sender, SessionConnectionState state)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            // A synchronous open may have finished before its queued Connecting event.
            if (Volatile.Read(ref _disposed) == 0 && Session.State == state && ConnectionState != state)
                UpdateConnectionState(state);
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

    private ISerialTransport CreateTransport() =>
        _deps.TransportFactory.CreateTransport(new SerialTransportCreationContext(SelectedPort, MockPreset));

    private void ApplyFramingLive()
    {
        if (_session.IsValueCreated) Session.UpdateFraming(BuildFramingOptions());
        UpdateTitleAndSummaries();
        SettingsModified?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateConnectionState(SessionConnectionState state)
    {
        ConnectionState = state;
        var connected = state == SessionConnectionState.Connected;
        if (!connected)
        {
            ResetRates();
            if (IsLoopSending)
            {
                StopLoopSend();
            }

            // Flush final disconnect/fault notice before notifying IsConnected=false so idle timer stops cleanly.
            if (!IsUiRenderingPaused && HasPendingRenderData())
            {
                RefreshTerminalFrame();
            }
        }

        IsConnected = connected;
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        StatusDotBrush = state switch
        {
            SessionConnectionState.Connected => BrushStatusConnected,
            SessionConnectionState.Reconnecting => BrushStatusReconnecting,
            SessionConnectionState.Faulted => BrushStatusFaulted,
            _ => BrushStatusDisconnected,
        };

        OnPropertyChanged(nameof(StatusConnectionText));
        OnPropertyChanged(nameof(StatusConfigText));
        OnPropertyChanged(nameof(IsStatusDurationVisible));

        UpdateTitleAndSummaries();
        if (state is SessionConnectionState.Connected or SessionConnectionState.Reconnecting)
        {
            _deps.WakeRenderLoop?.Invoke();
        }
    }

    private void ApplyPinStates(SerialPinStates pins)
    {
        CtsHigh = pins.Cts;
        DsrHigh = pins.Dsr;
        DcdHigh = pins.Dcd;
        RiHigh = pins.Ri;
    }
}
