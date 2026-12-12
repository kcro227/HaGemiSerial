using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Parsing;
using HaGemiSerial.Transports.Win32;

namespace HaGemiSerial.App.ViewModels;

public enum SplitDropDirection
{
    None,
    Left,
    Right,
    Top,
    Bottom,
}

public enum ToastKind
{
    Info = 0,
    Success = 1,
    Warn = 2,
    Error = 3,
}

public sealed class ToastNotificationItem(string message, ToastKind kind)
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Message { get; } = message;
    public ToastKind Kind { get; } = kind;
    public IBrush AccentBrush { get; } = kind switch
    {
        ToastKind.Success => new SolidColorBrush(Color.Parse("#89D185")),
        ToastKind.Warn => new SolidColorBrush(Color.Parse("#CCA700")),
        ToastKind.Error => new SolidColorBrush(Color.Parse("#F14C4C")),
        _ => new SolidColorBrush(Color.Parse("#007ACC")),
    };
}

public sealed partial class CommandPaletteEntry(string title, string shortcut, Action execute) : ObservableObject
{
    public string Title { get; } = title;
    public string Shortcut { get; } = shortcut;
    public Action Execute { get; } = execute;

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class MainWindowViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly AppConfigStore _configStore;
    private readonly Win32DeviceEnumerator _deviceEnumerator = new();
    private readonly Win32HotPlugMonitor? _hotPlugMonitor;
    private readonly SerialPortInfo[]? _validationPorts;
    private readonly HighlightEngine _highlightEngine = new();
    private readonly ProtocolParserEngine _protocolParser = new();
    private readonly AutoResponderService _autoResponder = new();
    private readonly DispatcherTimer _uiRefreshTimer;
    private bool _renderLoopRunning;
    private long _lastTerminalRenderTimestamp;
    private EventHandler? _hostWindowOpened;

    private Window? _hostWindow;
    private AppSettings _settings;
    private int _mockCounter = 1;
    private readonly List<CommandPaletteEntry> _allPaletteCommands = [];
    private int _paletteSelectedIndex;
    private EditorGroupViewModel _focusedGroup;
    private SessionDocumentViewModel? _idleDraft;
    private readonly DispatcherTimer _sidebarSettingsSaveTimer;
    private EventHandler<SizeChangedEventArgs>? _hostWindowSizeChanged;
    private bool _applyingAdaptiveSidebarWidth;

    private static readonly string ApplicationVersion =
        typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    private const double InitialWindowWidth = 1280.0;

    public static string[] ThemePresetNames => ThemeService.ThemePresetNames;
    public static IReadOnlyList<ThemeService.ThemePresetDefinition> ThemePresets => ThemeService.ThemePresets;
    public static string[] AccentPresetNames { get; } = ["TechBlue", "iOSBlue", "CyanTeal", "AmberWarm", "AuroraViolet", "NordicBlue", "RoseQuartz", "Custom"];
    public static AppBackdropMode[] BackdropModes { get; } = Enum.GetValues<AppBackdropMode>();
    public static string[] BackgroundStretchOptions { get; } = ["UniformToFill", "Uniform", "Fill", "None"];
    public static string[] DisplayEncodingOptions { get; } = ["UTF-8", "GBK / GB18030", "Latin-1"];
    public static string[] TimestampFormatOptions { get; } = ["10:04:05.123", "10:04:05", "2026-02-14 10:04:05.123", "自定义模板…", "不显示"];
    public static string[] RefreshCapOptions { get; } = ["无上限", "跟随刷新率", "120 / 秒", "60 / 秒", "30 / 秒"];
    public static string[] HighlightPresetColors { get; } =
        ["#F14C4C", "#FF8C42", "#FFD166", "#7AD17A", "#38D1C0", "#4DA3FF", "#A78BFA", "#FF7AB6", "#C9D1D9"];
    public static string[] HighlightRuleKindOptions { get; } = ["高亮", "过滤（只看匹配行）"];
    public static string[] HighlightWholeLineOptions { get; } = ["不整行", "整行底色", "整行字体"];
    public static double[] AvailableFontSizes { get; } = [10, 11, 12, 13, 14, 15, 16, 18, 20, 22, 24];

    public IReadOnlyList<string> AvailableUiFonts { get; }
    public IReadOnlyList<string> AvailableTerminalFonts { get; }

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

    // Supplying a port list creates a deterministic UI-validation instance that never starts
    // physical-device enumeration or the Windows hot-plug watcher.
    public MainWindowViewModel(IReadOnlyList<SerialPortInfo>? validationPorts = null)
    {
        _validationPorts = validationPorts?.ToArray();
        _hotPlugMonitor = validationPorts is null ? new Win32HotPlugMonitor() : null;
        _configStore = new AppConfigStore();
        _settings = _configStore.Load();

        // Sync initial settings fields
        _isDarkTheme = _settings.IsDarkTheme;
        _selectedThemePreset = string.IsNullOrWhiteSpace(_settings.ThemePreset)
            ? (_settings.IsDarkTheme ? "VS Code Dark+" : "VS Code Light+")
            : _settings.ThemePreset;
        _selectedAccentPreset = _settings.AccentPreset;
        _customAccentHex = _settings.CustomAccentHex;
        _rxColorHex = _settings.RxColorHex;
        _txColorHex = _settings.TxColorHex;
        _sysColorHex = _settings.SysColorHex;
        _timestampColorHex = _settings.TimestampColorHex;
        _rxMarkColorHex = _settings.RxMarkColorHex;
        _txMarkColorHex = _settings.TxMarkColorHex;
        _selectedBackdropMode = _settings.BackdropMode;
        _backgroundImagePath = _settings.BackgroundImagePath;
        _backgroundImageOpacity = Math.Clamp(_settings.BackgroundImageOpacity, 0.02, 0.85);
        _backgroundImageBlurRadius = Math.Clamp(_settings.BackgroundImageBlurRadius, 0.0, 30.0);
        _backgroundImageStretch = string.IsNullOrWhiteSpace(_settings.BackgroundImageStretch) ? "UniformToFill" : _settings.BackgroundImageStretch;
        _panelGlassOpacity = Math.Clamp(_settings.PanelGlassOpacity, 0.35, 1.0);
        _uiFontFamily = _settings.UiFontFamily;
        _terminalFontFamily = _settings.TerminalFontFamily;
        _terminalFontSize = _settings.TerminalFontSize;
        AvailableUiFonts = BuildFontList(_uiFontFamily,
            ["Segoe UI, Microsoft YaHei UI, Inter", "Microsoft YaHei UI", "Segoe UI", "Microsoft YaHei", "PingFang SC", "Noto Sans SC", "SimHei", "Arial"]);
        AvailableTerminalFonts = BuildFontList(_terminalFontFamily,
            ["Cascadia Mono, Consolas, Courier New", "Cascadia Mono", "Cascadia Code", "JetBrains Mono", "Consolas", "Sarasa Mono SC", "Fira Code", "Source Code Pro", "Courier New", "SimSun"]);
        _ringBufferCapacity = _settings.RingBufferCapacity;
        _ringBufferSizeMb = Math.Clamp(_settings.RingBufferSizeMb, 1, 256);
        _isLeftDrawerOpen = _settings.IsLeftDrawerOpen;
        _txPaneHeight = Math.Clamp(_settings.TxPaneHeight, 64.0, 480.0);
        _isTxPaneCollapsed = _settings.IsTxPaneCollapsed;
        _savedWindowWidth = Math.Clamp(_settings.WindowWidth, 720.0, 3840.0);
        _savedWindowHeight = Math.Clamp(_settings.WindowHeight, 480.0, 2160.0);
        _savedWindowMaximized = _settings.IsWindowMaximized;
        _displayEncoding = _settings.EncodingName switch
        {
            "gbk" => "GBK / GB18030",
            "latin1" => "Latin-1",
            _ => "UTF-8",
        };
        _enableAnsiColors = _settings.EnableAnsiColors;
        _showTimestamp = _settings.ShowTimestamp;
        _timestampFormat = _settings.TimestampFormat switch
        {
            "hms" => "10:04:05",
            "full" => "2026-02-14 10:04:05.123",
            "custom" => "自定义模板…",
            "none" => "不显示",
            _ => "10:04:05.123",
        };
        _timestampCustomTemplate = _settings.TimestampCustomTemplate;
        _showGapMarker = _settings.ShowGapMarker;
        _showFramingReason = _settings.ShowFramingReason;
        _showDeltaTime = _settings.ShowDeltaTime;
        _wordWrap = _settings.WordWrap;
        _filterOnlyMatching = _settings.FilterOnlyMatching;
        _showTxInRx = _settings.ShowTxInRx;
        _txMark = _settings.TxMark;
        _rxMark = _settings.RxMark;
        _refreshCap = _settings.RefreshFpsCap switch
        {
            0 => "无上限",
            -1 => "跟随刷新率",
            120 => "120 / 秒",
            60 => "60 / 秒",
            30 => "30 / 秒",
            _ => "无上限",
        };
        _applicationTitle = GetApplicationTitle(_settings.Language);
        _versionBadge = $"v{ApplicationVersion}";
        _isFocusMode = _settings.IsFocusMode;

        // Populate observable collections from persisted settings
        _highlightRulesEnabled = _settings.HighlightRulesEnabled;
        if (_settings.HighlightRuleGroups is { Count: > 0 })
        {
            foreach (var grp in _settings.HighlightRuleGroups)
            {
                AddGroupWithHook(new HighlightRuleGroupViewModel(grp));
            }
        }
        else if (_settings.HighlightRules is { Count: > 0 })
        {
            // Migrate legacy flat rules into groups seamlessly
            foreach (var grp in _settings.HighlightRules.GroupBy(r => string.IsNullOrWhiteSpace(r.GroupName) ? "默认" : r.GroupName))
            {
                AddGroupWithHook(new HighlightRuleGroupViewModel(new HighlightRuleGroup
                {
                    Name = grp.Key,
                    IsEnabled = true,
                    IsCollapsed = false,
                    Rules = [.. grp],
                }));
            }
        }

        SyncFlatHighlightRules();

        foreach (var cmd in _settings.QuickCommands)
        {
            QuickCommands.Add(new QuickCommandItemViewModel(cmd));
        }
        RefreshFilteredQuickCommands();

        foreach (var ar in _settings.AutoReplyRules)
        {
            AutoReplyRules.Add(new AutoReplyRuleItemViewModel(ar));
        }

        foreach (var h in _settings.SendHistory)
        {
            SendHistory.Add(h);
        }

        ApplyHighlightRulesToEngine();
        _protocolParser.UpdateRules(_settings.ProtocolRules);
        ApplyAutoReplyRulesToEngine();

        // Initialize FeiyuSerial single/split Editor Groups (Primary + Secondary)
        PrimaryGroup = new EditorGroupViewModel(
            "g1",
            isSecondaryPane: false,
            () => IdleDraft,
            OnGroupSelectTab,
            OnGroupAddTab,
            OnGroupCloseTab,
            OnGroupSplitTabRight,
            _ => { });

        SecondaryGroup = new EditorGroupViewModel(
            "g2",
            isSecondaryPane: true,
            () => IdleDraft,
            OnGroupSelectTab,
            OnGroupAddTab,
            OnGroupCloseTab,
            OnGroupSplitTabRight,
            _ => MergeSecondaryPaneAway());

        _focusedGroup = PrimaryGroup;
        _sidebarWidth = _settings.SidebarWidthUser == true
            ? Math.Clamp(_settings.LeftDrawerWidth, 190, 620)
            : GetAdaptiveSidebarWidth(InitialWindowWidth);

        // Enumerate real Win32 COM ports + Mock stress ports
        RefreshAvailablePorts();
        SyncSidebarSelectedPortFromActive();

        // Start WM_DEVICECHANGE hot-plug monitoring
        if (_hotPlugMonitor is not null)
        {
            _hotPlugMonitor.DeviceChanged += (_, _) => Dispatcher.UIThread.Post(RefreshAvailablePorts);
            _hotPlugMonitor.Start();
        }

        // Low-frequency stats refresh timer (~12.5 Hz) decoupled from unlimited/VSync terminal rendering
        _uiRefreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(80),
        };
        _uiRefreshTimer.Tick += OnUiRefreshTimerTick;
        _uiRefreshTimer.Start();

        _sidebarSettingsSaveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _sidebarSettingsSaveTimer.Tick += (_, _) =>
        {
            _sidebarSettingsSaveTimer.Stop();
            SaveSettingsQuietly();
        };

        BuildCommandPalette();
        ReloadBackgroundImage();
    }

    public AppSettings CurrentSettings => _settings;
    public EditorGroupViewModel PrimaryGroup { get; }
    public EditorGroupViewModel SecondaryGroup { get; }
    public HighlightEngine HighlightEngine => _highlightEngine;

    public ObservableCollection<SerialPortInfo> AvailablePorts { get; } = [];
    public int PhysicalPortCount => AvailablePorts.Count(port => !port.IsMock);
    public ObservableCollection<SessionDocumentViewModel> Sessions { get; } = [];
    public ObservableCollection<SessionDocumentViewModel> OpenedSessions { get; } = [];
    public bool HasOpenedSessions => OpenedSessions.Count > 0;
    private SessionDocumentViewModel IdleDraft => _idleDraft ??= CreateDraft(AvailablePorts.FirstOrDefault(p => !p.IsMock));
    public SessionDocumentViewModel SidebarSession => ActiveSession ?? IdleDraft;
    public ObservableCollection<HighlightRuleGroupViewModel> HighlightRuleGroups { get; } = [];
    public ObservableCollection<HighlightRuleItemViewModel> HighlightRules { get; } = [];
    public ObservableCollection<QuickCommandItemViewModel> QuickCommands { get; } = [];
    public ObservableCollection<QuickCommandItemViewModel> FilteredQuickCommands { get; } = [];
    public ObservableCollection<AutoReplyRuleItemViewModel> AutoReplyRules { get; } = [];
    public ObservableCollection<ParsedFieldRowDisplay> ParsedFields { get; } = [];
    public ObservableCollection<string> SendHistory { get; } = [];
    public ObservableCollection<CommandPaletteEntry> FilteredPaletteCommands { get; } = [];
    public ObservableCollection<ToastNotificationItem> Toasts { get; } = [];

    [ObservableProperty] private string _applicationTitle = "HaGemiSerial";
    [ObservableProperty] private string _versionBadge = "v1.0.0";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SidebarSession))] private SessionDocumentViewModel? _activeSession;

    // Navigation & Shell State
    [ObservableProperty] private int _activeActivityIndex;
    [ObservableProperty] private bool _isLeftDrawerOpen = true;
    [ObservableProperty] private double _sidebarWidth = 285.0;
    [ObservableProperty] private bool _isSplitActive;
    [ObservableProperty] private bool _isVerticalSplit;
    [ObservableProperty] private bool _isFocusMode;
    [ObservableProperty] private bool _isWindowMaximized;

    // Sidebar Accordion States
    [ObservableProperty] private bool _isPortExpanded = true;
    [ObservableProperty] private bool _isParamsExpanded;
    [ObservableProperty] private bool _isPinsExpanded;
    [ObservableProperty] private bool _isFramingExpanded;

    // VS Code Command Palette (Ctrl+Shift+P)
    [ObservableProperty] private bool _isCommandPaletteOpen;
    [ObservableProperty] private string _commandPaletteQuery = string.Empty;

    // Toast Notification
    [ObservableProperty] private string _toastMessage = string.Empty;
    [ObservableProperty] private bool _isToastVisible;

    // Theme, Material & Fonts
    private bool _applyingThemePreset;
    [ObservableProperty] private bool _isDarkTheme;
    [ObservableProperty] private string _selectedThemePreset = "VS Code Dark+";
    [ObservableProperty] private string _selectedAccentPreset;
    [ObservableProperty] private string _customAccentHex;
    [ObservableProperty] private string _rxColorHex;
    [ObservableProperty] private string _txColorHex;
    [ObservableProperty] private string _sysColorHex;
    [ObservableProperty] private string _timestampColorHex = "#6A9955";
    [ObservableProperty] private string _rxMarkColorHex = "#8F8F8F";
    [ObservableProperty] private string _txMarkColorHex = "#569CD6";

    public IBrush RxColorSwatch => new SolidColorBrush(ThemeService.TryParseColor(RxColorHex, Color.Parse("#E7E7E7")));
    public IBrush TxColorSwatch => new SolidColorBrush(ThemeService.TryParseColor(TxColorHex, Color.Parse("#569CD6")));
    public IBrush SysColorSwatch => new SolidColorBrush(ThemeService.TryParseColor(SysColorHex, Color.Parse("#8F8F8F")));
    public IBrush TimestampColorSwatch => new SolidColorBrush(ThemeService.TryParseColor(TimestampColorHex, Color.Parse("#6A9955")));
    public IBrush RxMarkColorSwatch => new SolidColorBrush(ThemeService.TryParseColor(RxMarkColorHex, Color.Parse("#8F8F8F")));
    public IBrush TxMarkColorSwatch => new SolidColorBrush(ThemeService.TryParseColor(TxMarkColorHex, Color.Parse("#569CD6")));
    [ObservableProperty] private AppBackdropMode _selectedBackdropMode;
    [ObservableProperty] private string _backgroundImagePath = string.Empty;
    [ObservableProperty] private double _backgroundImageOpacity = 0.22;
    [ObservableProperty] private double _backgroundImageBlurRadius;
    [ObservableProperty] private string _backgroundImageStretch = "UniformToFill";
    [ObservableProperty] private double _panelGlassOpacity = 0.84;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasBackgroundImage))] private Bitmap? _backgroundImageBitmap;
    [ObservableProperty] private string _uiFontFamily;

    public bool HasBackgroundImage => BackgroundImageBitmap is not null;
    public Stretch BackgroundImageStretchMode => BackgroundImageStretch switch
    {
        "Uniform" => Stretch.Uniform,
        "Fill" => Stretch.Fill,
        "None" => Stretch.None,
        _ => Stretch.UniformToFill,
    };
    // Layout persistence state
    [ObservableProperty] private double _txPaneHeight = 124.0;
    [ObservableProperty] private bool _isTxPaneCollapsed;
    private double _savedWindowWidth = 1280.0;
    private double _savedWindowHeight = 800.0;
    private bool _savedWindowMaximized;

    // Sidebar independent port selector (FeiyuSerial behavior: switching port opens a new tab without closing the active port)
    private bool _syncingSidebarPort;
    [ObservableProperty] private SerialPortInfo? _sidebarSelectedPort;

    public string SidebarOpenCloseButtonLabel
    {
        get
        {
            var picked = SidebarSelectedPort?.PortName;
            if (!string.IsNullOrWhiteSpace(picked))
            {
                var existing = Sessions.FirstOrDefault(s =>
                    string.Equals(s.SelectedPort?.PortName, picked, StringComparison.OrdinalIgnoreCase));
                if (existing is not null && existing.IsConnected)
                {
                    return existing == ActiveSession
                        ? (LocalizationService.IsChinese ? "关闭串口" : "Close Port")
                        : (LocalizationService.IsChinese ? $"切到 {picked}" : $"Focus {picked}");
                }

                return LocalizationService.IsChinese ? "打开串口" : "Open Port";
            }

            return SidebarSession.OpenCloseButtonLabel;
        }
    }

    public string SidebarPortDetailsText => SessionDocumentViewModel.FormatPortDetails(SidebarSelectedPort ?? SidebarSession.SelectedPort);

    partial void OnSidebarSelectedPortChanged(SerialPortInfo? value)
    {
        SidebarPortAliasInput = value?.Alias ?? string.Empty;
        if (!_syncingSidebarPort && value is not null)
        {
            // Only mutate SidebarSession.SelectedPort when it is NOT already connected;
            // if the current tab is already open, keep it untouched so opening the new port creates a new tab!
            if (!SidebarSession.IsConnected && SidebarSession.ConnectionState != SessionConnectionState.Reconnecting)
            {
                SidebarSession.SelectedPort = value;
            }
        }

        OnPropertyChanged(nameof(SidebarOpenCloseButtonLabel));
        OnPropertyChanged(nameof(SidebarPortDetailsText));
    }

    [RelayCommand]
    public void SavePortAlias()
    {
        var port = SidebarSelectedPort;
        if (port is null) return;
        var trimmed = SidebarPortAliasInput?.Trim() ?? string.Empty;
        var map = new Dictionary<string, string>(_settings.PortAliases, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(trimmed))
        {
            map.Remove(port.DeviceIdentityKey);
            map.Remove(port.PortName);
        }
        else
        {
            map[port.DeviceIdentityKey] = trimmed;
        }

        _settings = _settings with { PortAliases = map };
        SaveSettingsQuietly();
        RefreshAvailablePorts();
        foreach (var s in Sessions) s.UpdateTitleAndSummaries();
        ShowToast(string.IsNullOrEmpty(trimmed) ? $"已清除 {port.PortName} 备注" : $"已保存备注：{port.PortName} · {trimmed}", ToastKind.Success);
    }

    [RelayCommand]
    public void SyncClearAllPanes()
    {
        foreach (var s in Sessions) s.ClearTerminal();
        ShowToast("已同步清空所有分栏接收区");
    }

    [RelayCommand]
    public void SyncTogglePauseAllPanes()
    {
        var targetPaused = !(ActiveSession?.IsPaused ?? false);
        foreach (var s in Sessions) s.IsPaused = targetPaused;
        ShowToast(targetPaused ? "已同步暂停所有分栏" : "已同步继续所有分栏");
    }

    [RelayCommand]
    public void SyncInsertBookmarkAllPanes()
    {
        foreach (var s in Sessions) s.InsertBookmark();
        ShowToast("已在所有分栏插入同步书签");
    }

    private void SyncSidebarSelectedPortFromActive()
    {
        _syncingSidebarPort = true;
        try
        {
            var target = (ActiveSession ?? _idleDraft)?.SelectedPort ?? AvailablePorts.FirstOrDefault(p => !p.IsMock) ?? AvailablePorts.FirstOrDefault();
            SidebarSelectedPort = target;
        }
        finally
        {
            _syncingSidebarPort = false;
        }
        OnPropertyChanged(nameof(SidebarOpenCloseButtonLabel));
        OnPropertyChanged(nameof(SidebarPortDetailsText));
    }

    [RelayCommand]
    public async Task SidebarToggleConnectionAsync()
    {
        var picked = SidebarSelectedPort ?? SidebarSession.SelectedPort;
        if (picked is null)
        {
            return;
        }

        // 1. Check if this port already has a session tab
        var existing = Sessions.FirstOrDefault(s =>
            string.Equals(s.SelectedPort?.PortName, picked.PortName, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            var wasConnected = existing.IsConnected;
            if (existing == ActiveSession)
            {
                await existing.ToggleConnectionCommand.ExecuteAsync(null);
            }
            else
            {
                // Activate existing tab; if closed, reopen it
                if (PrimaryGroup.Tabs.Contains(existing))
                {
                    PrimaryGroup.ActiveTab = existing;
                    _focusedGroup = PrimaryGroup;
                }
                else if (SecondaryGroup.Tabs.Contains(existing))
                {
                    SecondaryGroup.ActiveTab = existing;
                    _focusedGroup = SecondaryGroup;
                }
                ActiveSession = existing;
                if (!existing.IsConnected)
                {
                    await existing.ToggleConnectionCommand.ExecuteAsync(null);
                }
            }

            EmitConnectionToast(existing, wasConnected);
            OnPropertyChanged(nameof(SidebarOpenCloseButtonLabel));
            return;
        }

        // 2. If current SidebarSession is already connected to a DIFFERENT port,
        //    create a brand-new session for the newly picked port and open it WITHOUT closing the old one!
        if (SidebarSession.IsConnected || SidebarSession.ConnectionState == SessionConnectionState.Reconnecting)
        {
            var newDoc = CreateDraft(picked, settingsSource: SidebarSession);
            AddToGroup(newDoc, _focusedGroup);
            await newDoc.ToggleConnectionCommand.ExecuteAsync(null);
            EmitConnectionToast(newDoc, wasConnected: false);
            OnPropertyChanged(nameof(SidebarOpenCloseButtonLabel));
            return;
        }

        // 3. Otherwise open in place on the current draft/closed session
        var targetSession = SidebarSession;
        var prevConnected = targetSession.IsConnected;
        targetSession.SelectedPort = picked;
        await targetSession.ToggleConnectionCommand.ExecuteAsync(null);
        EmitConnectionToast(targetSession, prevConnected);
        OnPropertyChanged(nameof(SidebarOpenCloseButtonLabel));
    }

    private void EmitConnectionToast(SessionDocumentViewModel session, bool wasConnected)
    {
        if (!string.IsNullOrWhiteSpace(session.ConnectionErrorText))
        {
            ShowToast(session.ConnectionErrorText, ToastKind.Error);
        }
        else if (!wasConnected && session.IsConnected)
        {
            var port = session.SelectedPort?.PortName ?? string.Empty;
            ShowToast(
                LocalizationService.IsChinese ? $"已打开 {port} @ {session.BaudRate}" : $"Opened {port} @ {session.BaudRate}",
                ToastKind.Success);
        }
        else if (wasConnected && !session.IsConnected)
        {
            var port = session.SelectedPort?.PortName ?? string.Empty;
            ShowToast(
                LocalizationService.IsChinese ? $"已关闭 {port}" : $"Closed {port}",
                ToastKind.Info);
        }
    }

    public void SplitOrMoveTabByDirection(SessionDocumentViewModel tab, SplitDropDirection direction)
    {
        if (direction == SplitDropDirection.None)
        {
            return;
        }

        var wantVertical = direction is SplitDropDirection.Top or SplitDropDirection.Bottom;
        var inPrimary = PrimaryGroup.Tabs.Contains(tab);
        var inSecondary = SecondaryGroup.Tabs.Contains(tab);

        // Dropping onto Primary side (Left in horizontal, Top in vertical) when already split
        if (IsSplitActive && inSecondary && ((wantVertical && direction == SplitDropDirection.Top) || (!wantVertical && direction == SplitDropDirection.Left)))
        {
            MoveOrSplitTabToPane(tab, toSecondaryPane: false);
            return;
        }

        // Dropping onto Secondary side (Right in horizontal, Bottom in vertical)
        if (direction is SplitDropDirection.Right or SplitDropDirection.Bottom)
        {
            IsVerticalSplit = wantVertical;
            if (!IsSplitActive)
            {
                OnGroupSplitTabRight(PrimaryGroup, tab);
            }
            else if (inPrimary)
            {
                MoveOrSplitTabToPane(tab, toSecondaryPane: true);
            }
            return;
        }

        // Dynamic Left / Top split when not yet split: dragged tab lands in Primary (Left/Top), other tabs move to Secondary (Right/Bottom)
        if (!IsSplitActive && inPrimary)
        {
            IsVerticalSplit = wantVertical;
            if (PrimaryGroup.Tabs.Count <= 1)
            {
                // Keep dragged tab in Left/Top, open a new session in Right/Bottom
                var port = AvailablePorts.FirstOrDefault(p => p.PortName == "MOCK-10M") ?? AvailablePorts.FirstOrDefault();
                IsSplitActive = true;
                var newDoc = CreateDraft(port, MockThroughputPreset.Extreme10MBps);
                Sessions.Add(newDoc);
                SecondaryGroup.Tabs.Add(newDoc);
                SecondaryGroup.ActiveTab = newDoc;
                PrimaryGroup.ActiveTab = tab;
                _focusedGroup = PrimaryGroup;
                ActiveSession = tab;
                return;
            }

            var others = PrimaryGroup.Tabs.Where(t => t != tab).ToList();
            foreach (var other in others)
            {
                PrimaryGroup.Tabs.Remove(other);
                SecondaryGroup.Tabs.Add(other);
            }

            PrimaryGroup.ActiveTab = tab;
            SecondaryGroup.ActiveTab = SecondaryGroup.Tabs.LastOrDefault();
            IsSplitActive = true;
            _focusedGroup = PrimaryGroup;
            ActiveSession = tab;
            return;
        }

        // Already split: switching orientation (Horizontal <-> Vertical) when dropping on perpendicular edge
        if (IsSplitActive)
        {
            IsVerticalSplit = wantVertical;
        }
    }

    public void MoveOrSplitTabToPane(SessionDocumentViewModel tab, bool toSecondaryPane)
    {
        if (toSecondaryPane)
        {
            if (!IsSplitActive)
            {
                OnGroupSplitTabRight(PrimaryGroup, tab);
                return;
            }

            if (PrimaryGroup.Tabs.Count <= 1)
            {
                return;
            }

            if (PrimaryGroup.Tabs.Remove(tab))
            {
                if (PrimaryGroup.ActiveTab == tab)
                {
                    PrimaryGroup.ActiveTab = PrimaryGroup.Tabs.LastOrDefault();
                }
                SecondaryGroup.Tabs.Add(tab);
                SecondaryGroup.ActiveTab = tab;
                _focusedGroup = SecondaryGroup;
                ActiveSession = tab;
            }
        }
        else if (SecondaryGroup.Tabs.Remove(tab))
        {
            if (SecondaryGroup.ActiveTab == tab)
            {
                SecondaryGroup.ActiveTab = SecondaryGroup.Tabs.LastOrDefault();
            }
            PrimaryGroup.Tabs.Add(tab);
            PrimaryGroup.ActiveTab = tab;
            _focusedGroup = PrimaryGroup;
            ActiveSession = tab;
            if (SecondaryGroup.Tabs.Count == 0)
            {
                IsSplitActive = false;
            }
        }
    }

    public void UpdateTxLayout(double height, bool isCollapsed)
    {
        var clamped = Math.Clamp(height, 64.0, 480.0);
        if (Math.Abs(TxPaneHeight - clamped) > 0.5)
        {
            TxPaneHeight = clamped;
        }
        if (IsTxPaneCollapsed != isCollapsed)
        {
            IsTxPaneCollapsed = isCollapsed;
        }
        _sidebarSettingsSaveTimer.Stop();
        _sidebarSettingsSaveTimer.Start();
    }

    [ObservableProperty] private string _terminalFontFamily;
    [ObservableProperty] private double _terminalFontSize;
    [ObservableProperty] private int _ringBufferCapacity;
    [ObservableProperty] private int _ringBufferSizeMb = 64;
    [ObservableProperty] private string _settingsStatusMessage = string.Empty;

    // Display View Settings (FeiyuSerial Display Panel)
    [ObservableProperty] private string _displayEncoding = "UTF-8";
    [ObservableProperty] private bool _enableAnsiColors = true;
    [ObservableProperty] private bool _showTimestamp = true;
    [ObservableProperty] private string _timestampFormat = "10:04:05.123";
    [ObservableProperty] private string _timestampCustomTemplate = "%h:%m:%s.%f";
    [ObservableProperty] private bool _showGapMarker = true;
    [ObservableProperty] private bool _showFramingReason = true;
    [ObservableProperty] private bool _showDeltaTime;
    [ObservableProperty] private bool _wordWrap;
    [ObservableProperty] private bool _filterOnlyMatching;
    [ObservableProperty] private string _sidebarPortAliasInput = string.Empty;
    [ObservableProperty] private bool _showTxInRx = true;
    [ObservableProperty] private string _txMark = "»";
    [ObservableProperty] private string _rxMark = "«";
    [ObservableProperty] private string _refreshCap = "无上限";

    public bool IsCustomTimestampSelected => TimestampFormat == "自定义模板…";

    // Quick Command Draft Inputs
    [ObservableProperty] private string _quickCommandSearchQuery = string.Empty;
    [ObservableProperty] private string _newCmdGroup = "Custom";
    [ObservableProperty] private string _newCmdName = "New Command";
    [ObservableProperty] private string _newCmdPayload = "AT";
    [ObservableProperty] private bool _newCmdIsHex;
    [ObservableProperty] private string _newCmdWaitKeyword = string.Empty;
    [ObservableProperty] private int _newCmdWaitTimeoutMs = 1000;
    [ObservableProperty] private bool _isSequenceRunning;
    [ObservableProperty] private string _sequenceStatusText = string.Empty;
    private CancellationTokenSource? _sequenceCts;

    // Highlight Rules & FeiyuSerial-style Group Editor state
    [ObservableProperty] private bool _highlightRulesEnabled = true;
    [ObservableProperty] private bool _isRuleEditorOpen;
    [ObservableProperty] private HighlightRuleGroupViewModel? _editingRuleTargetGroup;
    [ObservableProperty] private string _editingRulePattern = string.Empty;
    [ObservableProperty] private int _editingRuleKindIndex;
    [ObservableProperty] private string _editingRuleColorHex = "#F14C4C";
    [ObservableProperty] private int _editingRuleWholeLineIndex;
    [ObservableProperty] private bool _editingRuleIsRegex;
    [ObservableProperty] private bool _editingRuleCaseSensitive;
    private HighlightRuleItemViewModel? _editingRuleItem;

    public bool IsEditingRuleHighlight => EditingRuleKindIndex == 0;
    public IBrush EditingRuleColorBrush => new SolidColorBrush(ThemeService.TryParseColor(EditingRuleColorHex, Color.Parse("#F14C4C")));
    public bool HasHighlightRuleGroups => HighlightRuleGroups.Count > 0;
    public bool HasNoHighlightRuleGroups => HighlightRuleGroups.Count == 0;

    // Highlight JSON status
    [ObservableProperty] private string _highlightJsonBuffer = string.Empty;
    [ObservableProperty] private string _highlightStatusMessage = string.Empty;

    // Auto-reply trigger counter display
    [ObservableProperty] private long _autoReplyTriggerCount;

    public bool IsConnectionsTab => ActiveActivityIndex == 0;
    public bool IsQuickCommandsTab => ActiveActivityIndex == 1;
    public bool IsProtocolsTab => ActiveActivityIndex == 2;
    public bool IsFilesTab => ActiveActivityIndex == 3;
    public bool IsHighlightsTab => ActiveActivityIndex == 4;
    public bool IsSettingsTab => ActiveActivityIndex == 5;
    public bool IsPluginsTab => ActiveActivityIndex == 6;
    public bool IsExtensionTab => ActiveActivityIndex == 7;
    public bool IsAboutTab => ActiveActivityIndex == 8;
    public double TitleBarHeight => IsFocusMode ? 30.0 : 38.0;

    public string StatusRxBytesText => ActiveSession?.StatusRxBytesText ?? "0 B";
    public string StatusTxBytesText => ActiveSession?.StatusTxBytesText ?? "0 B";
    public long StatusRxFrames => ActiveSession?.StatusRxFrames ?? 0;
    public long StatusDroppedFrames => ActiveSession?.StatusDroppedFrames ?? 0;
    public string StatusDroppedFramesText => ActiveSession?.StatusDroppedFramesText ?? "0";
    public bool HasDroppedFrames => ActiveSession?.HasDroppedFrames ?? false;
    public string StatusRxRateText => ActiveSession?.RxRateText ?? "0 B/s";
    public string StatusTxRateText => ActiveSession?.TxRateText ?? "0 B/s";
    public string StatusConnectionText => ActiveSession?.StatusConnectionText
        ?? (LocalizationService.IsChinese ? "未连接" : "Not connected");
    public string StatusConfigText => ActiveSession?.StatusConfigText ?? string.Empty;
    public string StatusDurationText => ActiveSession?.DurationText ?? "—";
    public bool StatusIsConnected => ActiveSession?.IsConnected ?? false;
    public bool StatusIsLoggingToDisk => ActiveSession?.IsLoggingToDisk ?? false;
    public string StatusLoggedBytesText => ActiveSession?.LoggedBytesText ?? "0 B";

    public string BackdropCapabilityHint => _backdropCapabilityHint;
    private readonly string _backdropCapabilityHint = Win32TransportModule.SupportsNativeMica
        ? "Windows 11 Native Mica Supported"
        : "Windows 10 Detected (Mica auto-maps to Acrylic)";

    public string SettingsFilePath => _configStore.SettingsFilePath;
    public string DataDirectoryPath => Path.GetDirectoryName(_configStore.SettingsFilePath) ?? string.Empty;

    // Product identity is HaGemiSerial (README / assembly). Reference-app branding is intentionally not used.
    private static string GetApplicationTitle(string language) => "HaGemiSerial";

    private static double GetAdaptiveSidebarWidth(double windowWidth) =>
        Math.Round(Math.Clamp(windowWidth * 0.23, 200.0, 320.0));

    private void ApplyAdaptiveSidebarWidth(double windowWidth)
    {
        _applyingAdaptiveSidebarWidth = true;
        SidebarWidth = GetAdaptiveSidebarWidth(windowWidth);
        _applyingAdaptiveSidebarWidth = false;
    }

    public void AttachHostWindow(Window window)
    {
        if (_hostWindow is not null && _hostWindowSizeChanged is not null)
        {
            _hostWindow.SizeChanged -= _hostWindowSizeChanged;
        }

        if (_hostWindow is not null && _hostWindowOpened is not null)
        {
            _hostWindow.Opened -= _hostWindowOpened;
            _hostWindowOpened = null;
        }

        _hostWindow = window;
        if (App.VisualVerification is null)
        {
            if (_savedWindowWidth >= 720 && _savedWindowHeight >= 480)
            {
                window.Width = _savedWindowWidth;
                window.Height = _savedWindowHeight;
            }

            if (_savedWindowMaximized)
            {
                window.WindowState = WindowState.Maximized;
            }
        }

        _hostWindowSizeChanged = (_, e) =>
        {
            if (_settings.SidebarWidthUser != true)
            {
                ApplyAdaptiveSidebarWidth(e.NewSize.Width);
            }

            if (App.VisualVerification is null && window.WindowState == WindowState.Normal
                && e.NewSize.Width >= 720 && e.NewSize.Height >= 480)
            {
                _savedWindowWidth = Math.Round(e.NewSize.Width);
                _savedWindowHeight = Math.Round(e.NewSize.Height);
                _sidebarSettingsSaveTimer.Stop();
                _sidebarSettingsSaveTimer.Start();
            }
        };
        window.SizeChanged += _hostWindowSizeChanged;
        _hostWindowOpened = (_, _) => StartRenderLoop();
        window.Opened += _hostWindowOpened;
        if (window.IsLoaded)
        {
            StartRenderLoop();
        }
        SyncSessionRefreshMode();
        if (_settings.SidebarWidthUser != true)
        {
            ApplyAdaptiveSidebarWidth(window.ClientSize.Width > 0 ? window.ClientSize.Width : window.Width);
        }

        LocalizationService.ApplyLanguage(_settings.Language);
        ThemeService.ApplyTheme(_settings, _hostWindow);
        _idleDraft?.UpdateTitleAndSummaries();
        foreach (var s in Sessions)
        {
            s.UpdateTitleAndSummaries();
        }
    }

    partial void OnActiveActivityIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsConnectionsTab));
        OnPropertyChanged(nameof(IsQuickCommandsTab));
        OnPropertyChanged(nameof(IsProtocolsTab));
        OnPropertyChanged(nameof(IsFilesTab));
        OnPropertyChanged(nameof(IsHighlightsTab));
        OnPropertyChanged(nameof(IsSettingsTab));
        OnPropertyChanged(nameof(IsPluginsTab));
        OnPropertyChanged(nameof(IsExtensionTab));
        OnPropertyChanged(nameof(IsAboutTab));
    }

    partial void OnActiveSessionChanged(SessionDocumentViewModel? oldValue, SessionDocumentViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnActiveSessionPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnActiveSessionPropertyChanged;
        }

        NotifyStatusBarProperties();
        SyncSidebarSelectedPortFromActive();
    }

    partial void OnSelectedThemePresetChanged(string value)
    {
        if (_applyingThemePreset) return;
        var preset = ThemeService.FindThemePreset(value);
        if (preset is null) return;
        _applyingThemePreset = true;
        try
        {
            IsDarkTheme = preset.IsDark;
            SelectedAccentPreset = preset.AccentPreset;
            SelectedBackdropMode = preset.BackdropMode;
            PanelGlassOpacity = preset.PanelGlassOpacity;
        }
        finally
        {
            _applyingThemePreset = false;
        }
        ApplyAndNotifyTheme();
        SaveSettingsQuietly();
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        if (_applyingThemePreset) return;
        ApplyAndNotifyTheme();
        SaveSettingsQuietly();
    }
    partial void OnSelectedAccentPresetChanged(string value)
    {
        if (_applyingThemePreset) return;
        ApplyAndNotifyTheme();
        SaveSettingsQuietly();
    }
    partial void OnCustomAccentHexChanged(string value) => ApplyAndNotifyTheme();
    partial void OnRxColorHexChanged(string value) { OnPropertyChanged(nameof(RxColorSwatch)); ApplyAndNotifyTheme(); SaveSettingsQuietly(); }
    partial void OnTxColorHexChanged(string value) { OnPropertyChanged(nameof(TxColorSwatch)); ApplyAndNotifyTheme(); SaveSettingsQuietly(); }
    partial void OnSysColorHexChanged(string value) { OnPropertyChanged(nameof(SysColorSwatch)); ApplyAndNotifyTheme(); SaveSettingsQuietly(); }
    partial void OnTimestampColorHexChanged(string value) { OnPropertyChanged(nameof(TimestampColorSwatch)); ApplyAndNotifyTheme(); SaveSettingsQuietly(); }
    partial void OnRxMarkColorHexChanged(string value) { OnPropertyChanged(nameof(RxMarkColorSwatch)); ApplyAndNotifyTheme(); SaveSettingsQuietly(); }
    partial void OnTxMarkColorHexChanged(string value) { OnPropertyChanged(nameof(TxMarkColorSwatch)); ApplyAndNotifyTheme(); SaveSettingsQuietly(); }
    partial void OnSelectedBackdropModeChanged(AppBackdropMode value)
    {
        if (_applyingThemePreset) return;
        ApplyAndNotifyTheme();
        SaveSettingsQuietly();
    }
    partial void OnRingBufferSizeMbChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, 256);
        if (clamped != value)
        {
            RingBufferSizeMb = clamped;
            return;
        }
        SaveSettingsQuietly();
    }
    partial void OnBackgroundImagePathChanged(string value)
    {
        ReloadBackgroundImage();
        ApplyAndNotifyTheme();
        SaveSettingsQuietly();
    }
    partial void OnBackgroundImageOpacityChanged(double value) => SaveSettingsQuietly();
    partial void OnBackgroundImageBlurRadiusChanged(double value) => SaveSettingsQuietly();
    partial void OnBackgroundImageStretchChanged(string value)
    {
        OnPropertyChanged(nameof(BackgroundImageStretchMode));
        SaveSettingsQuietly();
    }
    partial void OnPanelGlassOpacityChanged(double value)
    {
        ApplyAndNotifyTheme();
        SaveSettingsQuietly();
    }
    partial void OnUiFontFamilyChanged(string value) => ApplyAndNotifyTheme();
    partial void OnTerminalFontFamilyChanged(string value) => ApplyAndNotifyTheme();
    partial void OnTerminalFontSizeChanged(double value) => ApplyAndNotifyTheme();
    partial void OnDisplayEncodingChanged(string value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnEnableAnsiColorsChanged(bool value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnShowTimestampChanged(bool value)
    {
        foreach (var s in Sessions)
        {
            s.ShowTimestamp = value;
        }
        SaveSettingsQuietly();
        ThemeService.ApplyTheme(_settings, _hostWindow);
    }
    partial void OnTimestampFormatChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomTimestampSelected));
        SaveSettingsQuietly();
        ThemeService.ApplyTheme(_settings, _hostWindow);
    }
    partial void OnTimestampCustomTemplateChanged(string value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnShowGapMarkerChanged(bool value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnShowFramingReasonChanged(bool value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnShowDeltaTimeChanged(bool value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnWordWrapChanged(bool value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnFilterOnlyMatchingChanged(bool value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnShowTxInRxChanged(bool value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnTxMarkChanged(string value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnRxMarkChanged(string value) { SaveSettingsQuietly(); ThemeService.ApplyTheme(_settings, _hostWindow); }
    partial void OnRefreshCapChanged(string value)
    {
        _lastTerminalRenderTimestamp = 0;
        SyncSessionRefreshMode();
        SaveSettingsQuietly();
    }

    private bool IsUnlimitedRefreshCap => RefreshCap == "无上限";

    private double? GetRefreshMinIntervalMs() => RefreshCap switch
    {
        "无上限" => null,
        "跟随刷新率" => null,
        "120 / 秒" => 1000.0 / 120.0,
        "60 / 秒" => 1000.0 / 60.0,
        "30 / 秒" => 1000.0 / 30.0,
        _ => null,
    };

    private void SyncSessionRefreshMode()
    {
        var immediate = IsUnlimitedRefreshCap;
        if (_idleDraft is not null)
        {
            _idleDraft.ImmediateRenderEnabled = immediate;
        }

        for (var i = 0; i < Sessions.Count; i++)
        {
            Sessions[i].ImmediateRenderEnabled = immediate;
        }
    }

    private void StartRenderLoop()
    {
        if (_renderLoopRunning || _hostWindow is null)
        {
            return;
        }

        _renderLoopRunning = true;
        _hostWindow.RequestAnimationFrame(OnAnimationFrame);
    }

    private void OnAnimationFrame(TimeSpan _)
    {
        if (!_renderLoopRunning || _hostWindow is null)
        {
            return;
        }

        var minIntervalMs = GetRefreshMinIntervalMs();
        if (minIntervalMs is null)
        {
            RefreshAllTerminals();
        }
        else
        {
            var now = Stopwatch.GetTimestamp();
            var elapsedMs = _lastTerminalRenderTimestamp == 0
                ? double.MaxValue
                : (now - _lastTerminalRenderTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (elapsedMs >= minIntervalMs.Value)
            {
                _lastTerminalRenderTimestamp = now;
                RefreshAllTerminals();
            }
        }

        _hostWindow.RequestAnimationFrame(OnAnimationFrame);
    }

    private void RefreshAllTerminals()
    {
        for (var i = 0; i < Sessions.Count; i++)
        {
            Sessions[i].RefreshTerminalFrame();
        }
    }
    partial void OnSidebarWidthChanged(double value)
    {
        if (_applyingAdaptiveSidebarWidth)
        {
            return;
        }

        _settings = _settings with
        {
            LeftDrawerWidth = Math.Clamp(value, 190, 620),
            SidebarWidthUser = true,
        };
        _sidebarSettingsSaveTimer.Stop();
        _sidebarSettingsSaveTimer.Start();
    }

    partial void OnIsFocusModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSidebar));
        OnPropertyChanged(nameof(TitleBarHeight));
        _settings = _settings with { IsFocusMode = value };
        SaveSettingsQuietly();
    }

    private void OnActiveSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionDocumentViewModel.StatusRxBytesText)
            or nameof(SessionDocumentViewModel.StatusTxBytesText)
            or nameof(SessionDocumentViewModel.StatusRxFrames)
            or nameof(SessionDocumentViewModel.StatusDroppedFrames)
            or nameof(SessionDocumentViewModel.StatusDroppedFramesText)
            or nameof(SessionDocumentViewModel.HasDroppedFrames)
            or nameof(SessionDocumentViewModel.RxRateText)
            or nameof(SessionDocumentViewModel.TxRateText)
            or nameof(SessionDocumentViewModel.StatusConnectionText)
            or nameof(SessionDocumentViewModel.StatusConfigText)
            or nameof(SessionDocumentViewModel.DurationText)
            or nameof(SessionDocumentViewModel.IsConnected)
            or nameof(SessionDocumentViewModel.IsLoggingToDisk)
            or nameof(SessionDocumentViewModel.LoggedBytesText))
        {
            NotifyStatusBarProperties();
        }
    }

    private void NotifyStatusBarProperties()
    {
        OnPropertyChanged(nameof(StatusRxBytesText));
        OnPropertyChanged(nameof(StatusTxBytesText));
        OnPropertyChanged(nameof(StatusRxFrames));
        OnPropertyChanged(nameof(StatusDroppedFrames));
        OnPropertyChanged(nameof(StatusDroppedFramesText));
        OnPropertyChanged(nameof(HasDroppedFrames));
        OnPropertyChanged(nameof(StatusRxRateText));
        OnPropertyChanged(nameof(StatusTxRateText));
        OnPropertyChanged(nameof(StatusConnectionText));
        OnPropertyChanged(nameof(StatusConfigText));
        OnPropertyChanged(nameof(StatusDurationText));
        OnPropertyChanged(nameof(StatusIsConnected));
        OnPropertyChanged(nameof(StatusIsLoggingToDisk));
        OnPropertyChanged(nameof(StatusLoggedBytesText));
        OnPropertyChanged(nameof(SidebarOpenCloseButtonLabel));
    }

    [RelayCommand]
    public void SelectActivity(string indexStr)
    {
        if (!int.TryParse(indexStr, CultureInfo.InvariantCulture, out var idx))
        {
            return;
        }

        if (ActiveActivityIndex == idx && IsLeftDrawerOpen)
        {
            IsLeftDrawerOpen = false;
        }
        else
        {
            ActiveActivityIndex = idx;
            IsLeftDrawerOpen = true;
        }
    }

    [RelayCommand]
    public void ToggleLanguage()
    {
        var next = LocalizationService.ToggleLanguage();
        _settings = _settings with { Language = next };
        ApplicationTitle = GetApplicationTitle(next);
        _idleDraft?.UpdateTitleAndSummaries();
        foreach (var s in Sessions)
        {
            s.UpdateTitleAndSummaries();
        }

        NotifyStatusBarProperties();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    [RelayCommand]
    public void SelectThemePreset(string? presetName)
    {
        if (!string.IsNullOrWhiteSpace(presetName))
        {
            SelectedThemePreset = presetName;
            ShowToast(
                LocalizationService.IsChinese ? $"已切换主题：{presetName}" : $"Theme: {presetName}",
                ToastKind.Success);
        }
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

    public bool ShowSidebar => IsLeftDrawerOpen && !IsFocusMode;
    // The window frame line is painted by the overlay border grid in MainWindow.axaml (FrameTop/
    // FrameLeft/...). It must NOT reserve layout space, otherwise the whole body shifts down 1px
    // versus the reference (golden titlebar occupies rows 0..37 and the body begins at y=38).
    public Avalonia.Thickness WindowFrameBorderThickness => IsWindowMaximized ? default : new Avalonia.Thickness(0);

    partial void OnIsLeftDrawerOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSidebar));
        _sidebarSettingsSaveTimer.Stop();
        _sidebarSettingsSaveTimer.Start();
    }
    partial void OnIsWindowMaximizedChanged(bool value)
    {
        OnPropertyChanged(nameof(WindowFrameBorderThickness));
        if (App.VisualVerification is null)
        {
            _savedWindowMaximized = value;
            _sidebarSettingsSaveTimer.Stop();
            _sidebarSettingsSaveTimer.Start();
        }
    }
    partial void OnCommandPaletteQueryChanged(string value) => RefreshFilteredPaletteCommands();
    partial void OnQuickCommandSearchQueryChanged(string value) => RefreshFilteredQuickCommands();

    public void ShowToast(string message, ToastKind kind = ToastKind.Info)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        void Enqueue()
        {
            var item = new ToastNotificationItem(message, kind);
            while (Toasts.Count >= 5)
            {
                Toasts.RemoveAt(0);
            }

            Toasts.Add(item);
            ToastMessage = message;
            IsToastVisible = true;

            var delayMs = kind == ToastKind.Error ? 6000 : 3200;
            _ = Task.Run(async () =>
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => DismissToast(item));
            });
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            Enqueue();
        }
        else
        {
            Dispatcher.UIThread.Post(Enqueue);
        }
    }

    [RelayCommand]
    public void DismissToast(ToastNotificationItem? item)
    {
        if (item is not null)
        {
            Toasts.Remove(item);
        }

        IsToastVisible = Toasts.Count > 0;
    }

    [RelayCommand]
    public void ShowTerminalModeUnavailable() => ShowToast("VT/ANSI 串口终端尚未实现");

    [RelayCommand]
    public void ToggleSidebar()
    {
        if (IsFocusMode)
        {
            IsFocusMode = false;
            IsLeftDrawerOpen = true;
            return;
        }

        IsLeftDrawerOpen = !IsLeftDrawerOpen;
    }

    [RelayCommand]
    public void OpenPlugins() => SelectActivity("6");

    [RelayCommand]
    public void OpenExtension() => SelectActivity("7");

    [RelayCommand]
    public void OpenAbout() => SelectActivity("8");

    [RelayCommand]
    public void CollapseAllGroups()
    {
        var anyOpen = IsPortExpanded || IsParamsExpanded || IsPinsExpanded || IsFramingExpanded;
        IsPortExpanded = !anyOpen;
        IsParamsExpanded = false;
        IsPinsExpanded = false;
        IsFramingExpanded = false;
    }

    [RelayCommand]
    public void OpenCommandPalette()
    {
        CommandPaletteQuery = string.Empty;
        RefreshFilteredPaletteCommands();
        IsCommandPaletteOpen = true;
    }

    [RelayCommand]
    public void CloseCommandPalette() => IsCommandPaletteOpen = false;

    [RelayCommand]
    public void ExecutePaletteCommand(CommandPaletteEntry? entry)
    {
        IsCommandPaletteOpen = false;
        entry?.Execute();
    }

    [RelayCommand]
    public void ExecuteFirstPaletteCommand()
    {
        if (FilteredPaletteCommands.Count > 0)
        {
            var idx = Math.Clamp(_paletteSelectedIndex, 0, FilteredPaletteCommands.Count - 1);
            ExecutePaletteCommand(FilteredPaletteCommands[idx]);
        }
    }

    public void MovePaletteSelection(int delta)
    {
        if (FilteredPaletteCommands.Count == 0)
        {
            return;
        }

        _paletteSelectedIndex = (_paletteSelectedIndex + delta + FilteredPaletteCommands.Count) % FilteredPaletteCommands.Count;
        UpdatePaletteSelectionHighlight();
    }

    [RelayCommand]
    public void ClearSendHistory()
    {
        SendHistory.Clear();
        SaveSettingsQuietly();
        ShowToast("已清空发送历史");
    }

    [RelayCommand]
    public void OpenConfigDirectory()
    {
        var dir = Path.GetDirectoryName(_configStore.SettingsFilePath);
        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
    }

    [RelayCommand]
    public void OpenActiveLogDirectory()
    {
        var dir = ActiveSession?.LogDirectory;
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
    }

    public void FocusEditorGroup(EditorGroupViewModel group)
    {
        _focusedGroup = group;
        if (group.ActiveTab is not null)
        {
            ActiveSession = group.ActiveTab;
        }
    }

    // D1: Ctrl+1..9 counts only connection tabs (kind 'conn'); drafts are skipped, and an
    // out-of-range index leaves the current tab active so the key event can keep propagating.
    public bool SelectTabByIndex(int zeroBasedIndex)
    {
        var tabs = _focusedGroup.Tabs.Where(t => !t.IsDraft).ToList();
        if (zeroBasedIndex >= 0 && zeroBasedIndex < tabs.Count)
        {
            _focusedGroup.SelectTab(tabs[zeroBasedIndex]);
            return true;
        }

        return false;
    }

    public void CycleActiveTab(int delta)
    {
        var tabs = _focusedGroup.Tabs;
        if (tabs.Count <= 1 || _focusedGroup.ActiveTab is null)
        {
            return;
        }

        var idx = tabs.IndexOf(_focusedGroup.ActiveTab);
        var next = (idx + delta + tabs.Count) % tabs.Count;
        _focusedGroup.SelectTab(tabs[next]);
    }

    public void ResetTerminalFontSize()
    {
        TerminalFontSize = 13.0;
        ShowToast("已重置接收区字号为 13 px");
    }

    public void MergeSecondaryPaneAway()
    {
        if (!IsSplitActive)
        {
            return;
        }

        var moving = SecondaryGroup.Tabs.ToList();
        SecondaryGroup.Tabs.Clear();
        SecondaryGroup.ActiveTab = null;

        foreach (var tab in moving)
        {
            PrimaryGroup.Tabs.Add(tab);
        }

        if (moving.Count > 0)
        {
            PrimaryGroup.ActiveTab = moving[^1];
            ActiveSession = moving[^1];
        }

        IsSplitActive = false;
        _focusedGroup = PrimaryGroup;
        ShowToast("已收起分栏并合并标签");
    }

    [RelayCommand]
    public void ToggleFocusMode()
    {
        IsFocusMode = !IsFocusMode;
        ShowToast(IsFocusMode ? "专注接收模式（按 F11 或 Esc 退出）" : "已退出专注模式");
    }

    private void BuildCommandPalette()
    {
        _allPaletteCommands.Clear();
        _allPaletteCommands.AddRange(
        [
            new("连接：打开 / 关闭当前串口 (Open / Close Port)", "Alt+O", () => SidebarSession.ToggleConnectionCommand.Execute(null)),
            new("连接：刷新端口列表 (Refresh Ports)", "", RefreshAvailablePorts),
            new("连接：新建串口标签页 (New Session)", "Ctrl+N", AddNewSession),
            new("压测：新建 2 MB/s 模拟压测会话 (New Mock 2 MB/s)", "", AddMockStressSession),
            new("布局：向右分栏 (Split Right)", "", SplitNewSessionRight),
            new("布局：收起分栏并合并 (Merge Split Pane)", "", MergeSecondaryPaneAway),
            new("视图：切换左侧边栏 (Toggle Sidebar)", "Ctrl+B", ToggleSidebar),
            new("视图：专注接收模式 (Focus Mode)", "F11", ToggleFocusMode),
            new("插件：打开插件管理 (Plugins)", "", OpenPlugins),
            new("扩展：打开扩展视图 (Extensions)", "", OpenExtension),
            new("帮助：关于 HaGemiSerial (About)", "", OpenAbout),
            new("编辑：搜索接收区 (Find in Terminal)", "Ctrl+F", () => ActiveSession?.OpenFindBarCommand.Execute(null)),
            new("接收：暂停 / 继续画面刷新 (Pause / Resume)", "", () => ActiveSession?.TogglePauseCommand.Execute(null)),
            new("接收：清空终端缓冲 (Clear Terminal)", "", () => ActiveSession?.ClearTerminalCommand.Execute(null)),
            new("接收：切换 ASCII / HEX 显示", "", () => { if (ActiveSession is not null) { ActiveSession.IsHexDisplay = !ActiveSession.IsHexDisplay; } }),
            new("接收：字号增大 (+1 px)", "Ctrl+滚轮", () => { TerminalFontSize = Math.Min(32, TerminalFontSize + 1); ShowToast($"字号 {TerminalFontSize:F0} px"); }),
            new("接收：字号减小 (−1 px)", "Ctrl+滚轮", () => { TerminalFontSize = Math.Max(8, TerminalFontSize - 1); ShowToast($"字号 {TerminalFontSize:F0} px"); }),
            new("接收：重置字号 (13 px)", "Ctrl+0", ResetTerminalFontSize),
            new("发送：折叠 / 展开发送区卡片", "", () => ActiveSession?.ToggleTxCollapsedCommand.Execute(null)),
            new("外观：切换深色 / 浅色主题 (Toggle Theme)", "", ToggleTheme),
            new("外观：全局设置与自定义背景图片 (Settings & Wallpaper)", "", () => SelectActivity("5")),
            new("语言：切换中文 / English (Switch Language)", "", ToggleLanguage),
            new("配置：打开配置目录 (Open Config Folder)", "", OpenConfigDirectory),
            new("配置：立即保存全部配置 (Save Settings)", "", SaveAllSettings),
        ]);
        RefreshFilteredPaletteCommands();
    }

    private void RefreshFilteredPaletteCommands()
    {
        FilteredPaletteCommands.Clear();
        var q = CommandPaletteQuery?.Trim() ?? string.Empty;
        foreach (var cmd in _allPaletteCommands)
        {
            if (string.IsNullOrEmpty(q) || cmd.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPaletteCommands.Add(cmd);
            }
        }

        _paletteSelectedIndex = 0;
        UpdatePaletteSelectionHighlight();
    }

    private void UpdatePaletteSelectionHighlight()
    {
        for (var i = 0; i < FilteredPaletteCommands.Count; i++)
        {
            FilteredPaletteCommands[i].IsSelected = i == _paletteSelectedIndex;
        }
    }

    [RelayCommand]
    public void RefreshAvailablePorts()
    {
        var physical = _validationPorts ?? _deviceEnumerator.EnumeratePorts();
        var drafts = Sessions.ToList();
        if (_idleDraft is not null) drafts.Add(_idleDraft);
        var previousSelections = drafts.Select(doc => (doc, port: doc.SelectedPort)).ToArray();
        var updated = physical.ToList();

        // Always append built-in high-speed Mock stress ports so users can test 2–10 MB/s without hardware
        updated.Add(new SerialPortInfo
        {
            PortName = "MOCK-2M",
            FriendlyName = "HaGemi Stress Engine (2 MB/s)",
            Vid = "CAFE",
            Pid = "2000",
            Manufacturer = "HaGemiSerial Virtual",
            ProductName = "High-Throughput Mock UART (2 MB/s)",
            SerialNumber = "MOCK-2MBPS-01",
            IsMock = true,
        });
        updated.Add(new SerialPortInfo
        {
            PortName = "MOCK-10M",
            FriendlyName = "HaGemi Extreme Engine (10 MB/s)",
            Vid = "CAFE",
            Pid = "9999",
            Manufacturer = "HaGemiSerial Virtual",
            ProductName = "Extreme Mock UART (10 MB/s)",
            SerialNumber = "MOCK-10MBPS-01",
            IsMock = true,
        });
        updated.Add(new SerialPortInfo
        {
            PortName = "MOCK-LB",
            FriendlyName = "HaGemi Loopback Port",
            Vid = "CAFE",
            Pid = "0001",
            Manufacturer = "HaGemiSerial Virtual",
            ProductName = "Full-Duplex Loopback UART",
            SerialNumber = "MOCK-LOOP-01",
            IsMock = true,
        });

        // Apply saved device aliases by hardware identity (VID:PID:SN) or port name
        if (_settings.PortAliases is { Count: > 0 } aliasMap)
        {
            for (var i = 0; i < updated.Count; i++)
            {
                var p = updated[i];
                if (aliasMap.TryGetValue(p.DeviceIdentityKey, out var alias)
                    || aliasMap.TryGetValue(p.PortName, out alias))
                {
                    updated[i] = p with { Alias = alias };
                }
            }
        }

        if (AvailablePorts.SequenceEqual(updated)) return;
        for (var i = AvailablePorts.Count - 1; i >= 0; i--)
        {
            if (!updated.Contains(AvailablePorts[i])) AvailablePorts.RemoveAt(i);
        }
        for (var i = 0; i < updated.Count; i++)
        {
            var index = AvailablePorts.IndexOf(updated[i]);
            if (index < 0) AvailablePorts.Insert(i, updated[i]);
            else if (index != i) AvailablePorts.Move(index, i);
        }
        foreach (var (doc, port) in previousSelections)
        {
            var match = updated.FirstOrDefault(p => string.Equals(p.PortName, port?.PortName, StringComparison.OrdinalIgnoreCase));
            doc.SelectedPort = match ?? (doc.IsDraft ? (physical.Count > 0 ? physical[0] : null) : port);
        }
        OnPropertyChanged(nameof(PhysicalPortCount));
    }

    [RelayCommand]
    public void AddNewSession()
    {
        OnGroupAddTab(_focusedGroup);
    }

    [RelayCommand]
    public void AddMockStressSession()
    {
        var mockPort = AvailablePorts.FirstOrDefault(p => p.PortName == "MOCK-2M")
                       ?? new SerialPortInfo
                       {
                           PortName = $"MOCK-{_mockCounter++}",
                           FriendlyName = "HaGemi Mock Stress Port",
                           Vid = "CAFE",
                           Pid = "2000",
                           Manufacturer = "HaGemiSerial Virtual",
                           ProductName = "High-Throughput Mock UART",
                           SerialNumber = $"MOCK-{_mockCounter:D4}",
                           IsMock = true,
                       };

        AddToGroup(CreateDraft(mockPort, MockThroughputPreset.High2MBps), _focusedGroup);
    }

    [RelayCommand]
    public void SplitNewSessionRight()
    {
        var port = AvailablePorts.FirstOrDefault(p => p.PortName == "MOCK-10M") ?? AvailablePorts.FirstOrDefault();
        IsSplitActive = true;
        AddToGroup(CreateDraft(port, MockThroughputPreset.Extreme10MBps), SecondaryGroup);
    }

    [RelayCommand]
    public void ActivateSession(SessionDocumentViewModel? session)
    {
        if (session is null)
        {
            return;
        }

        if (PrimaryGroup.Tabs.Contains(session))
        {
            PrimaryGroup.ActiveTab = session;
            _focusedGroup = PrimaryGroup;
        }
        else if (SecondaryGroup.Tabs.Contains(session))
        {
            SecondaryGroup.ActiveTab = session;
            _focusedGroup = SecondaryGroup;
        }

        ActiveSession = session;
    }

    // Quick Commands CRUD
    [RelayCommand]
    public void AddQuickCommand()
    {
        if (string.IsNullOrWhiteSpace(NewCmdName) || string.IsNullOrWhiteSpace(NewCmdPayload))
        {
            return;
        }

        QuickCommands.Add(new QuickCommandItemViewModel(new QuickCommandItem
        {
            GroupName = string.IsNullOrWhiteSpace(NewCmdGroup) ? "Custom" : NewCmdGroup.Trim(),
            Name = NewCmdName.Trim(),
            Payload = NewCmdPayload,
            IsHex = NewCmdIsHex,
            LineEnding = NewCmdIsHex ? "None" : "CRLF",
            WaitForKeyword = NewCmdWaitKeyword?.Trim() ?? string.Empty,
            WaitTimeoutMs = Math.Clamp(NewCmdWaitTimeoutMs, 100, 30_000),
        }));

        NewCmdWaitKeyword = string.Empty;
        RefreshFilteredQuickCommands();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void CancelQuickCommandSequence()
    {
        _sequenceCts?.Cancel();
    }

    [RelayCommand]
    public async Task SendAllFilteredQuickCommandsAsync()
    {
        if (ActiveSession is null || !ActiveSession.IsConnected)
        {
            ShowToast("请先打开串口再批量发送");
            return;
        }

        if (IsSequenceRunning)
        {
            CancelQuickCommandSequence();
            return;
        }

        var items = FilteredQuickCommands.ToArray();
        if (items.Length == 0) return;

        _sequenceCts?.Dispose();
        _sequenceCts = new CancellationTokenSource();
        var ct = _sequenceCts.Token;
        var session = ActiveSession.Session;

        IsSequenceRunning = true;
        try
        {
            for (var i = 0; i < items.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = items[i];
                SequenceStatusText = $"[{i + 1}/{items.Length}] 发送 {item.Name}";

                TaskCompletionSource<bool>? waitTcs = null;
                SessionFramesBatchHandler? handler = null;
                var keyword = item.WaitForKeyword?.Trim();
                if (!string.IsNullOrEmpty(keyword))
                {
                    waitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    handler = (payload, slices, direction) =>
                    {
                        if (direction != FrameDirection.Rx || payload.Length == 0) return;
                        var text = System.Text.Encoding.UTF8.GetString(payload);
                        if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                        {
                            waitTcs.TrySetResult(true);
                        }
                    };
                    session.FramesBatchProcessed += handler;
                }

                try
                {
                    await SendQuickCommandAsync(item);
                    if (waitTcs is not null)
                    {
                        SequenceStatusText = $"[{i + 1}/{items.Length}] 等待 \"{keyword}\" ({item.WaitTimeoutMs}ms)...";
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        timeoutCts.CancelAfter(Math.Clamp(item.WaitTimeoutMs, 100, 30_000));
                        try
                        {
                            await waitTcs.Task.WaitAsync(timeoutCts.Token);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            ShowToast($"步骤 {i + 1} 等待 \"{keyword}\" 超时，继续下一步", ToastKind.Warn);
                        }
                    }
                    else
                    {
                        await Task.Delay(60, ct);
                    }
                }
                finally
                {
                    if (handler is not null)
                    {
                        session.FramesBatchProcessed -= handler;
                    }
                }
            }

            ShowToast($"已完成 {items.Length} 条顺序指令", ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
            ShowToast("已中止批量顺序发送", ToastKind.Info);
        }
        finally
        {
            IsSequenceRunning = false;
            SequenceStatusText = string.Empty;
        }
    }

    private void RefreshFilteredQuickCommands()
    {
        FilteredQuickCommands.Clear();
        var q = QuickCommandSearchQuery?.Trim() ?? string.Empty;
        foreach (var item in QuickCommands)
        {
            if (string.IsNullOrEmpty(q)
                || item.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Payload.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredQuickCommands.Add(item);
            }
        }
    }

    [RelayCommand]
    public async Task SendQuickCommandAsync(QuickCommandItemViewModel? item)
    {
        if (item is null || ActiveSession is null)
        {
            return;
        }

        await ActiveSession.SendCustomPayloadAsync(
            item.Payload,
            item.IsHex,
            item.EnableEscape,
            item.LineEnding,
            item.ChecksumMode,
            recordHistory: true);
    }

    [RelayCommand]
    public void DeleteQuickCommand(QuickCommandItemViewModel? item)
    {
        if (item is not null && QuickCommands.Remove(item))
        {
            RefreshFilteredQuickCommands();
            SaveSettingsQuietly();
        }
    }

    partial void OnHighlightRulesEnabledChanged(bool value)
    {
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    partial void OnEditingRuleKindIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsEditingRuleHighlight));
        if (value != 0)
        {
            EditingRuleWholeLineIndex = 0;
        }
    }

    partial void OnEditingRuleColorHexChanged(string value) => OnPropertyChanged(nameof(EditingRuleColorBrush));

    private void AddGroupWithHook(HighlightRuleGroupViewModel groupVm)
    {
        groupVm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(HighlightRuleGroupViewModel.IsEnabled) or nameof(HighlightRuleGroupViewModel.IsCollapsed) or nameof(HighlightRuleGroupViewModel.Name))
            {
                ApplyHighlightRulesToEngine();
                SaveSettingsQuietly();
            }
        };
        HighlightRuleGroups.Add(groupVm);
        OnPropertyChanged(nameof(HasHighlightRuleGroups));
        OnPropertyChanged(nameof(HasNoHighlightRuleGroups));
    }

    private void SyncFlatHighlightRules()
    {
        HighlightRules.Clear();
        var priority = 10_000;
        foreach (var grp in HighlightRuleGroups)
        {
            foreach (var r in grp.Rules)
            {
                r.GroupName = grp.Name;
                r.Priority = priority--;
                HighlightRules.Add(r);
            }
        }
    }

    [RelayCommand]
    public void AddHighlightGroup()
    {
        var n = HighlightRuleGroups.Count + 1;
        var grp = new HighlightRuleGroupViewModel(new HighlightRuleGroup
        {
            Name = $"分组 {n}",
            IsEnabled = true,
            IsCollapsed = false,
        });
        AddGroupWithHook(grp);
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public static void ToggleHighlightGroupCollapsed(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        group.IsCollapsed = !group.IsCollapsed;
    }

    [RelayCommand]
    public void BeginRenameHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        foreach (var g in HighlightRuleGroups) g.IsRenaming = false;
        group.RenameDraft = group.Name;
        group.IsRenaming = true;
    }

    [RelayCommand]
    public void CommitRenameHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        var next = group.RenameDraft.Trim();
        if (!string.IsNullOrEmpty(next))
        {
            group.Name = next;
        }
        group.IsRenaming = false;
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public static void CancelRenameHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null) return;
        group.IsRenaming = false;
    }

    [RelayCommand]
    public void DeleteHighlightGroup(HighlightRuleGroupViewModel? group)
    {
        if (group is null || !HighlightRuleGroups.Remove(group)) return;
        if (EditingRuleTargetGroup == group)
        {
            IsRuleEditorOpen = false;
            _editingRuleItem = null;
        }
        OnPropertyChanged(nameof(HasHighlightRuleGroups));
        OnPropertyChanged(nameof(HasNoHighlightRuleGroups));
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
        ShowToast($"已删除分组「{group.Name}」");
    }

    [RelayCommand]
    public void OpenNewRuleEditor(HighlightRuleGroupViewModel? group)
    {
        if (HighlightRuleGroups.Count == 0)
        {
            AddHighlightGroup();
        }
        var target = group ?? HighlightRuleGroups.First();
        target.IsCollapsed = false;
        _editingRuleItem = null;
        EditingRuleTargetGroup = target;
        EditingRulePattern = string.Empty;
        EditingRuleKindIndex = 0;
        EditingRuleColorHex = "#F14C4C";
        EditingRuleWholeLineIndex = 0;
        EditingRuleIsRegex = false;
        EditingRuleCaseSensitive = false;
        IsRuleEditorOpen = true;
    }

    [RelayCommand]
    public void OpenEditRuleEditor(HighlightRuleItemViewModel? rule)
    {
        if (rule is null) return;
        var owner = HighlightRuleGroups.FirstOrDefault(g => g.Rules.Contains(rule)) ?? HighlightRuleGroups.FirstOrDefault();
        _editingRuleItem = rule;
        EditingRuleTargetGroup = owner;
        EditingRulePattern = rule.Pattern;
        EditingRuleKindIndex = rule.Kind == HighlightRuleKind.Filter ? 1 : 0;
        EditingRuleColorHex = string.IsNullOrWhiteSpace(rule.ForegroundHex) ? "#F14C4C" : rule.ForegroundHex;
        EditingRuleWholeLineIndex = rule.Scope switch
        {
            HighlightScope.WholeLine => 1,
            HighlightScope.WholeLineText => 2,
            _ => 0,
        };
        EditingRuleIsRegex = rule.MatchMode == HighlightMatchMode.Regex;
        EditingRuleCaseSensitive = rule.CaseSensitive;
        IsRuleEditorOpen = true;
    }

    [RelayCommand]
    public void SelectPresetRuleColor(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            EditingRuleColorHex = hex;
        }
    }

    [RelayCommand]
    public void SaveRuleEditor()
    {
        if (string.IsNullOrEmpty(EditingRulePattern))
        {
            ShowToast("请输入关键词或正则表达式");
            return;
        }

        var targetGroup = EditingRuleTargetGroup ?? HighlightRuleGroups.FirstOrDefault();
        if (targetGroup is null)
        {
            AddHighlightGroup();
            targetGroup = HighlightRuleGroups[0];
        }

        var kind = EditingRuleKindIndex == 1 ? HighlightRuleKind.Filter : HighlightRuleKind.Highlight;
        var scope = kind == HighlightRuleKind.Filter
            ? HighlightScope.MatchedText
            : EditingRuleWholeLineIndex switch
            {
                1 => HighlightScope.WholeLine,
                2 => HighlightScope.WholeLineText,
                _ => HighlightScope.MatchedText,
            };
        var color = string.IsNullOrWhiteSpace(EditingRuleColorHex) ? "#F14C4C" : EditingRuleColorHex.Trim();
        var model = new HighlightRule
        {
            Id = _editingRuleItem?.Id ?? Guid.NewGuid().ToString("N"),
            Name = EditingRulePattern,
            GroupName = targetGroup.Name,
            Pattern = EditingRulePattern,
            Kind = kind,
            MatchMode = EditingRuleIsRegex ? HighlightMatchMode.Regex : HighlightMatchMode.PlainText,
            CaseSensitive = EditingRuleCaseSensitive,
            Scope = scope,
            ForegroundHex = color,
            BackgroundHex = string.Empty,
            IsBold = false,
            IsEnabled = _editingRuleItem?.IsEnabled ?? true,
        };

        if (_editingRuleItem is not null)
        {
            foreach (var g in HighlightRuleGroups)
            {
                var idx = g.Rules.IndexOf(_editingRuleItem);
                if (idx >= 0)
                {
                    if (g == targetGroup)
                    {
                        g.Rules[idx] = new HighlightRuleItemViewModel(model);
                    }
                    else
                    {
                        g.Rules.RemoveAt(idx);
                        targetGroup.Rules.Add(new HighlightRuleItemViewModel(model));
                    }
                    break;
                }
            }
        }
        else
        {
            targetGroup.Rules.Add(new HighlightRuleItemViewModel(model));
        }

        _editingRuleItem = null;
        IsRuleEditorOpen = false;
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
        ShowToast("规则已保存");
    }

    [RelayCommand]
    public void CancelRuleEditor()
    {
        _editingRuleItem = null;
        IsRuleEditorOpen = false;
    }

    [RelayCommand]
    public void ToggleSingleRuleEnabled(HighlightRuleItemViewModel? item)
    {
        if (item is null) return;
        item.IsEnabled = !item.IsEnabled;
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    // Highlight Rules CRUD & Priority & JSON Import/Export
    [RelayCommand]
    public void AddHighlightRule()
    {
        if (HighlightRuleGroups.Count == 0)
        {
            AddHighlightGroup();
        }
        var target = HighlightRuleGroups[0];
        var ruleVm = new HighlightRuleItemViewModel(new HighlightRule
        {
            Name = "TEMP=",
            GroupName = target.Name,
            Pattern = "TEMP=",
            Kind = HighlightRuleKind.Highlight,
            MatchMode = HighlightMatchMode.PlainText,
            Scope = HighlightScope.MatchedText,
            ForegroundHex = "#4DA3FF",
            BackgroundHex = string.Empty,
            IsBold = false,
            IsEnabled = true,
        });
        target.Rules.Insert(0, ruleVm);
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void DeleteHighlightRule(HighlightRuleItemViewModel? item)
    {
        if (item is null) return;
        foreach (var g in HighlightRuleGroups)
        {
            if (g.Rules.Remove(item))
            {
                break;
            }
        }
        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void MoveHighlightRuleUp(HighlightRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var idx = HighlightRules.IndexOf(item);
        if (idx > 0)
        {
            HighlightRules.Move(idx, idx - 1);
            RecomputeHighlightPriorities();
            ApplyHighlightRulesToEngine();
            SaveSettingsQuietly();
        }
    }

    [RelayCommand]
    public void MoveHighlightRuleDown(HighlightRuleItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var idx = HighlightRules.IndexOf(item);
        if (idx >= 0 && idx < HighlightRules.Count - 1)
        {
            HighlightRules.Move(idx, idx + 1);
            RecomputeHighlightPriorities();
            ApplyHighlightRulesToEngine();
            SaveSettingsQuietly();
        }
    }

    [RelayCommand]
    public void ApplyHighlightRules()
    {
        ApplyHighlightRulesToEngine();
        SaveSettingsQuietly();
        HighlightStatusMessage = LocalizationService.IsChinese
            ? $"已热更新 {_highlightEngine.ActiveRuleCount} 条生效规则"
            : $"Applied {_highlightEngine.ActiveRuleCount} active rules";
    }

    [RelayCommand]
    public void ExportHighlightRulesJson()
    {
        HighlightJsonBuffer = AppConfigStore.ExportHighlightRules(HighlightRules.Select(r => r.ToModel()));
        HighlightStatusMessage = LocalizationService.IsChinese ? "已导出至下方 JSON 文本框" : "Exported to JSON box below";
    }

    [RelayCommand]
    public void ImportHighlightRulesJson()
    {
        if (string.IsNullOrWhiteSpace(HighlightJsonBuffer))
        {
            return;
        }

        try
        {
            var imported = AppConfigStore.ImportHighlightRules(HighlightJsonBuffer);
            if (imported.Count == 0)
            {
                HighlightStatusMessage = LocalizationService.IsChinese ? "未解析到有效规则" : "No valid rules found";
                return;
            }

            HighlightRules.Clear();
            foreach (var r in imported)
            {
                HighlightRules.Add(new HighlightRuleItemViewModel(r));
            }

            ApplyHighlightRulesToEngine();
            SaveSettingsQuietly();
            HighlightStatusMessage = LocalizationService.IsChinese
                ? $"成功导入 {imported.Count} 条规则"
                : $"Imported {imported.Count} rules";
        }
        catch (Exception ex)
        {
            HighlightStatusMessage = $"JSON Error: {ex.Message}";
        }
    }

    // Auto-Reply / Script CRUD
    [RelayCommand]
    public void AddAutoReplyRule()
    {
        AutoReplyRules.Add(new AutoReplyRuleItemViewModel(new AutoReplyRuleConfig
        {
            Name = "Script Echo Rule",
            IsEnabled = true,
            MatchMode = "PlainText",
            MatchPattern = "STATUS",
            DelayMs = 10,
            UseScript = true,
            ScriptCode = "return 'OK: ' + text.trim() + '\\r\\n';",
            MaxTriggersPerSecond = 10,
        }));

        ApplyAutoReplyRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void DeleteAutoReplyRule(AutoReplyRuleItemViewModel? item)
    {
        if (item is not null && AutoReplyRules.Remove(item))
        {
            ApplyAutoReplyRulesToEngine();
            SaveSettingsQuietly();
        }
    }

    [RelayCommand]
    public void ApplyAutoReplyRules()
    {
        ApplyAutoReplyRulesToEngine();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void ClearParsedFields() => ParsedFields.Clear();

    [RelayCommand]
    public void SaveAllSettings()
    {
        SaveSettingsQuietly();
        SettingsStatusMessage = LocalizationService.IsChinese
            ? $"配置已保存至 {_configStore.SettingsFilePath}"
            : $"Saved to {_configStore.SettingsFilePath}";
        ShowToast(LocalizationService.IsChinese ? "配置已保存" : "Settings saved");
    }

    public void SelectHistoryItem(string? text)
    {
        if (!string.IsNullOrEmpty(text) && ActiveSession is not null)
        {
            ActiveSession.SendText = text;
        }
    }

    [RelayCommand]
    public void ClearBackgroundImage()
    {
        BackgroundImagePath = string.Empty;
        ShowToast("已清除自定义背景图片");
    }

    public async Task ExportAllSettingsToFileAsync(string filePath)
    {
        SaveSettingsQuietly();
        var json = AppConfigStore.ExportSettingsJson(_settings);
        await File.WriteAllTextAsync(filePath, json);
        SettingsStatusMessage = $"已导出配置至 {Path.GetFileName(filePath)}";
        ShowToast(SettingsStatusMessage, ToastKind.Success);
    }

    public async Task ImportAllSettingsFromFileAsync(string filePath)
    {
        var json = await File.ReadAllTextAsync(filePath);
        var imported = AppConfigStore.ImportSettingsJson(json);
        _configStore.Save(imported);
        _settings = imported;

        IsDarkTheme = imported.IsDarkTheme;
        SelectedThemePreset = string.IsNullOrWhiteSpace(imported.ThemePreset)
            ? (imported.IsDarkTheme ? "VS Code Dark+" : "VS Code Light+")
            : imported.ThemePreset;
        SelectedAccentPreset = imported.AccentPreset;
        CustomAccentHex = imported.CustomAccentHex;
        RxColorHex = imported.RxColorHex;
        TxColorHex = imported.TxColorHex;
        SysColorHex = imported.SysColorHex;
        TimestampColorHex = imported.TimestampColorHex;
        RxMarkColorHex = imported.RxMarkColorHex;
        TxMarkColorHex = imported.TxMarkColorHex;
        SelectedBackdropMode = imported.BackdropMode;
        PanelGlassOpacity = Math.Clamp(imported.PanelGlassOpacity, 0.35, 1.0);
        UiFontFamily = imported.UiFontFamily;
        TerminalFontFamily = imported.TerminalFontFamily;
        TerminalFontSize = imported.TerminalFontSize;
        RingBufferSizeMb = Math.Clamp(imported.RingBufferSizeMb, 1, 256);

        QuickCommands.Clear();
        foreach (var qc in imported.QuickCommands) QuickCommands.Add(new QuickCommandItemViewModel(qc));
        RefreshFilteredQuickCommands();

        AutoReplyRules.Clear();
        foreach (var ar in imported.AutoReplyRules) AutoReplyRules.Add(new AutoReplyRuleItemViewModel(ar));
        ApplyAutoReplyRulesToEngine();

        HighlightRuleGroups.Clear();
        HighlightRulesEnabled = imported.HighlightRulesEnabled;
        if (imported.HighlightRuleGroups is { Count: > 0 })
        {
            foreach (var grp in imported.HighlightRuleGroups)
            {
                AddGroupWithHook(new HighlightRuleGroupViewModel(grp));
            }
        }
        else if (imported.HighlightRules is { Count: > 0 })
        {
            foreach (var grp in imported.HighlightRules.GroupBy(r => string.IsNullOrWhiteSpace(r.GroupName) ? "默认" : r.GroupName))
            {
                AddGroupWithHook(new HighlightRuleGroupViewModel(new HighlightRuleGroup
                {
                    Name = grp.Key,
                    IsEnabled = true,
                    IsCollapsed = false,
                    Rules = [.. grp],
                }));
            }
        }

        SyncFlatHighlightRules();
        ApplyHighlightRulesToEngine();
        ApplyAndNotifyTheme();

        SettingsStatusMessage = $"已导入配置：{Path.GetFileName(filePath)}";
        ShowToast(SettingsStatusMessage, ToastKind.Success);
    }

    private void ReloadBackgroundImage()
    {
        var old = BackgroundImageBitmap;
        Bitmap? next = null;
        if (!string.IsNullOrWhiteSpace(BackgroundImagePath) && File.Exists(BackgroundImagePath))
        {
            try
            {
                using var stream = File.OpenRead(BackgroundImagePath);
                next = Bitmap.DecodeToWidth(stream, 1920);
            }
            catch
            {
                next = null;
            }
        }

        BackgroundImageBitmap = next;
        old?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        BackgroundImageBitmap?.Dispose();
        BackgroundImageBitmap = null;
        _renderLoopRunning = false;
        if (_hostWindow is not null && _hostWindowSizeChanged is not null)
        {
            _hostWindow.SizeChanged -= _hostWindowSizeChanged;
            _hostWindowSizeChanged = null;
        }

        if (_hostWindow is not null && _hostWindowOpened is not null)
        {
            _hostWindow.Opened -= _hostWindowOpened;
            _hostWindowOpened = null;
        }

        _uiRefreshTimer.Stop();
        _sidebarSettingsSaveTimer.Stop();
        _sequenceCts?.Cancel();
        _sequenceCts?.Dispose();
        _sequenceCts = null;
        _hotPlugMonitor?.Dispose();
        SaveSettingsQuietly();

        foreach (var s in Sessions.ToArray())
        {
            s.FirstOpened -= OnFirstOpened;
            await s.DisposeAsync().ConfigureAwait(false);
        }
        if (_idleDraft is not null)
        {
            _idleDraft.FirstOpened -= OnFirstOpened;
            await _idleDraft.DisposeAsync().ConfigureAwait(false);
        }
    }

    private SessionDocumentViewModel CreateDraft(SerialPortInfo? port, MockThroughputPreset? presetOverride = null,
        SessionDocumentViewModel? settingsSource = null)
    {
        var preset = presetOverride ?? port?.PortName switch
        {
            "MOCK-10M" => MockThroughputPreset.Extreme10MBps,
            "MOCK-LB" => MockThroughputPreset.LoopbackOnly,
            _ => MockThroughputPreset.High2MBps,
        };

        var sessionVm = new SessionDocumentViewModel(
            port,
            settingsSource?.BuildCurrentSettings() ?? _settings.DefaultPortSettings,
            settingsSource?.BuildFramingOptions() ?? _settings.DefaultFramingOptions,
            RingBufferSizeMb,
            _highlightEngine,
            _protocolParser,
            _autoResponder,
            _hotPlugMonitor,
            OnParsedFrameReceived,
            OnHistoryRecorded,
            OnCloseSessionRequested,
            preset);

        sessionVm.IsTxCollapsed = IsTxPaneCollapsed;
        sessionVm.ImmediateRenderEnabled = IsUnlimitedRefreshCap;
        if (settingsSource is not null)
        {
            sessionVm.LogFilePath = settingsSource.LogFilePath;
            sessionVm.LogWriteRaw = settingsSource.LogWriteRaw;
            sessionVm.LogWriteText = settingsSource.LogWriteText;
            sessionVm.LogWriteDisplay = settingsSource.LogWriteDisplay;
            sessionVm.LogAppendMode = settingsSource.LogAppendMode;
            sessionVm.LogTextFormatIndex = settingsSource.LogTextFormatIndex;
            sessionVm.LogMaxFileSizeMb = settingsSource.LogMaxFileSizeMb;
        }
        sessionVm.FirstOpened += OnFirstOpened;
        return sessionVm;
    }

    private void OnFirstOpened(object? sender, EventArgs e)
    {
        if (sender is not SessionDocumentViewModel session) return;
        if (session == _idleDraft)
        {
            _idleDraft = null;
            AddToGroup(session, _focusedGroup);
        }
        if (!OpenedSessions.Contains(session))
        {
            OpenedSessions.Add(session);
            OnPropertyChanged(nameof(HasOpenedSessions));
        }
    }

    private void AddToGroup(SessionDocumentViewModel sessionVm, EditorGroupViewModel targetGroup)
    {
        Sessions.Add(sessionVm);
        targetGroup.Tabs.Add(sessionVm);
        targetGroup.ActiveTab = sessionVm;
        _focusedGroup = targetGroup;
        ActiveSession = sessionVm;
    }

    private void OnGroupSelectTab(EditorGroupViewModel group, SessionDocumentViewModel tab)
    {
        _focusedGroup = group;
        ActiveSession = tab;
    }

    private void OnGroupAddTab(EditorGroupViewModel group)
    {
        var source = SidebarSession;
        var draft = source == _idleDraft ? source : CreateDraft(source.SelectedPort, settingsSource: source);
        if (draft == _idleDraft) _idleDraft = null;
        AddToGroup(draft, group);
    }

    private void OnGroupCloseTab(EditorGroupViewModel group, SessionDocumentViewModel tab)
    {
        OnCloseSessionRequested(tab);
    }

    private void OnGroupSplitTabRight(EditorGroupViewModel sourceGroup, SessionDocumentViewModel tab)
    {
        if (sourceGroup == SecondaryGroup)
        {
            return;
        }

        if (PrimaryGroup.Tabs.Count <= 1)
        {
            // If only 1 tab exists, open a new Mock/port tab in SecondaryGroup right away
            SplitNewSessionRight();
            return;
        }

        PrimaryGroup.Tabs.Remove(tab);
        PrimaryGroup.ActiveTab = PrimaryGroup.Tabs.LastOrDefault();
        IsSplitActive = true;
        SecondaryGroup.Tabs.Add(tab);
        SecondaryGroup.ActiveTab = tab;
        _focusedGroup = SecondaryGroup;
        ActiveSession = tab;
    }

    private void OnCloseSessionRequested(SessionDocumentViewModel doc)
    {
        doc.FirstOpened -= OnFirstOpened;
        if (PrimaryGroup.Tabs.Remove(doc))
        {
            if (PrimaryGroup.ActiveTab == doc)
            {
                PrimaryGroup.ActiveTab = PrimaryGroup.Tabs.LastOrDefault();
            }

            if (PrimaryGroup.Tabs.Count == 0 && IsSplitActive && SecondaryGroup.Tabs.Count > 0)
            {
                var moved = SecondaryGroup.Tabs.ToList();
                SecondaryGroup.ActiveTab = null;
                SecondaryGroup.Tabs.Clear();
                foreach (var t in moved)
                {
                    PrimaryGroup.Tabs.Add(t);
                }

                PrimaryGroup.ActiveTab = PrimaryGroup.Tabs.LastOrDefault();
                IsSplitActive = false;
                _focusedGroup = PrimaryGroup;
            }
        }
        else if (SecondaryGroup.Tabs.Remove(doc))
        {
            if (SecondaryGroup.ActiveTab == doc)
            {
                SecondaryGroup.ActiveTab = SecondaryGroup.Tabs.LastOrDefault();
            }

            if (SecondaryGroup.Tabs.Count == 0)
            {
                IsSplitActive = false;
                _focusedGroup = PrimaryGroup;
            }
        }

        Sessions.Remove(doc);
        if (OpenedSessions.Remove(doc)) OnPropertyChanged(nameof(HasOpenedSessions));
        _ = Task.Run(async () => await doc.DisposeAsync().ConfigureAwait(false));
        ActiveSession = _focusedGroup.ActiveTab ?? Sessions.FirstOrDefault();
    }

    private void OnParsedFrameReceived(ParsedFrameResult parsed)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var stamp = parsed.TimestampLocal.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var crc = parsed.ChecksumValid ? "OK" : "BAD";
            foreach (var f in parsed.Fields)
            {
                var val = string.IsNullOrEmpty(f.Unit) ? f.DisplayValue : $"{f.DisplayValue} {f.Unit}";
                ParsedFields.Insert(0, new ParsedFieldRowDisplay(stamp, parsed.RuleName, f.Name, val, f.RawHex, crc));
            }

            while (ParsedFields.Count > 200)
            {
                ParsedFields.RemoveAt(ParsedFields.Count - 1);
            }
        }, DispatcherPriority.Background);
    }

    private void OnHistoryRecorded(string payload)
    {
        void Record() => HaGemiSerial.Core.SendHistoryPolicy.Apply(SendHistory, payload, _settings.SendHistoryLimit);
        if (Dispatcher.UIThread.CheckAccess())
        {
            Record();
        }
        else
        {
            Dispatcher.UIThread.Post(Record);
        }
    }

    private void OnUiRefreshTimerTick(object? sender, EventArgs e)
    {
        for (var i = 0; i < Sessions.Count; i++)
        {
            Sessions[i].RefreshStatsTick();
            if (!_renderLoopRunning)
            {
                Sessions[i].RefreshTerminalFrame();
            }
        }

        AutoReplyTriggerCount = _autoResponder.TotalTriggered;
    }

    private void ApplyAndNotifyTheme()
    {
        _settings = _settings with
        {
            IsDarkTheme = IsDarkTheme,
            ThemePreset = SelectedThemePreset,
            AccentPreset = SelectedAccentPreset,
            CustomAccentHex = CustomAccentHex,
            RxColorHex = RxColorHex,
            TxColorHex = TxColorHex,
            SysColorHex = SysColorHex,
            TimestampColorHex = TimestampColorHex,
            RxMarkColorHex = RxMarkColorHex,
            TxMarkColorHex = TxMarkColorHex,
            BackdropMode = SelectedBackdropMode,
            BackgroundImagePath = BackgroundImagePath,
            BackgroundImageOpacity = BackgroundImageOpacity,
            BackgroundImageBlurRadius = BackgroundImageBlurRadius,
            BackgroundImageStretch = BackgroundImageStretch,
            PanelGlassOpacity = PanelGlassOpacity,
            UiFontFamily = UiFontFamily,
            TerminalFontFamily = TerminalFontFamily,
            TerminalFontSize = TerminalFontSize,
            RingBufferCapacity = RingBufferCapacity,
        };

        ThemeService.ApplyTheme(_settings, _hostWindow);
    }

    private void ApplyHighlightRulesToEngine()
    {
        _highlightEngine.UpdateGroups(HighlightRuleGroups.Select(g => g.ToModel()), HighlightRulesEnabled);
        ThemeService.ApplyTheme(_settings, _hostWindow);
    }

    private void ApplyAutoReplyRulesToEngine()
    {
        _autoResponder.UpdateRules(AutoReplyRules.Select(r => r.ToModel()));
    }

    private void RecomputeHighlightPriorities()
    {
        var p = HighlightRules.Count * 10;
        foreach (var r in HighlightRules)
        {
            r.Priority = p;
            p -= 10;
        }
    }

    private void SaveSettingsQuietly()
    {
        try
        {
            _settings = _settings with
            {
                IsDarkTheme = IsDarkTheme,
                ThemePreset = SelectedThemePreset,
                AccentPreset = SelectedAccentPreset,
                CustomAccentHex = CustomAccentHex,
                RxColorHex = RxColorHex,
                TxColorHex = TxColorHex,
                SysColorHex = SysColorHex,
                TimestampColorHex = TimestampColorHex,
                RxMarkColorHex = RxMarkColorHex,
                TxMarkColorHex = TxMarkColorHex,
                BackdropMode = SelectedBackdropMode,
                BackgroundImagePath = BackgroundImagePath,
                BackgroundImageOpacity = BackgroundImageOpacity,
                BackgroundImageBlurRadius = BackgroundImageBlurRadius,
                BackgroundImageStretch = BackgroundImageStretch,
                PanelGlassOpacity = PanelGlassOpacity,
                UiFontFamily = UiFontFamily,
                TerminalFontFamily = TerminalFontFamily,
                TerminalFontSize = TerminalFontSize,
                RingBufferCapacity = RingBufferCapacity,
                RingBufferSizeMb = RingBufferSizeMb,
                EncodingName = DisplayEncoding switch
                {
                    "GBK / GB18030" => "gbk",
                    "Latin-1" => "latin1",
                    _ => "utf8",
                },
                EnableAnsiColors = EnableAnsiColors,
                ShowTimestamp = ShowTimestamp,
                TimestampFormat = TimestampFormat switch
                {
                    "10:04:05" => "hms",
                    "2026-02-14 10:04:05.123" => "full",
                    "自定义模板…" => "custom",
                    "不显示" => "none",
                    _ => "hmsms",
                },
                TimestampCustomTemplate = TimestampCustomTemplate,
                ShowGapMarker = ShowGapMarker,
                ShowFramingReason = ShowFramingReason,
                ShowDeltaTime = ShowDeltaTime,
                WordWrap = WordWrap,
                FilterOnlyMatching = FilterOnlyMatching,
                ShowTxInRx = ShowTxInRx,
                TxMark = TxMark,
                RxMark = RxMark,
                RefreshFpsCap = RefreshCap switch
                {
                    "无上限" => 0,
                    "跟随刷新率" => -1,
                    "120 / 秒" => 120,
                    "60 / 秒" => 60,
                    "30 / 秒" => 30,
                    _ => 0,
                },
                LeftDrawerWidth = SidebarWidth,
                SidebarWidthUser = _settings.SidebarWidthUser ?? false,
                IsLeftDrawerOpen = IsLeftDrawerOpen,
                TxPaneHeight = TxPaneHeight,
                IsTxPaneCollapsed = IsTxPaneCollapsed,
                WindowWidth = _savedWindowWidth,
                WindowHeight = _savedWindowHeight,
                IsWindowMaximized = _savedWindowMaximized,
                IsFocusMode = IsFocusMode,
                DefaultPortSettings = (ActiveSession ?? _idleDraft)?.BuildCurrentSettings() ?? _settings.DefaultPortSettings,
                DefaultFramingOptions = (ActiveSession ?? _idleDraft)?.BuildFramingOptions() ?? _settings.DefaultFramingOptions,
                HighlightRulesEnabled = HighlightRulesEnabled,
                HighlightRuleGroups = [.. HighlightRuleGroups.Select(g => g.ToModel())],
                HighlightRules = [.. HighlightRules.Select(r => r.ToModel())],
                QuickCommands = [.. QuickCommands.Select(c => c.ToModel())],
                AutoReplyRules = [.. AutoReplyRules.Select(a => a.ToModel())],
                SendHistory = [.. SendHistory],
            };

            _configStore.Save(_settings);
        }
        catch
        {
            // Never crash UI on disk settings write error
        }
    }
}
