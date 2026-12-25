using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels.Features;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Sessions;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Slim top-level Shell Coordinator assembling Navigation, Workspace Groups, Feature ViewModels,
/// Render Loop, and Settings Persistence through <see cref="AppServices"/>.
/// </summary>
public sealed partial class MainWindowViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly DispatcherTimer _sidebarSettingsSaveTimer;
    private readonly IReadOnlyList<ISessionFrameProcessor> _frameProcessors;
    private readonly PlotExtractorEngine _plotExtractorEngine = new();
    private WaveformDocumentViewModel[] _waveformSnapshot = [];
    private int _nextWaveformSeq;
    private bool _syncingWaveformSource;
    private EventHandler<HaGemiSerial.Core.Abstractions.DeviceChangeEventArgs>? _hotPlugDeviceChangedHandler;
    private bool _suppressStatsStatusBarFanout;
    private readonly HashSet<string> _dirtyStatusProperties = new(StringComparer.Ordinal);
    private bool _sidebarActionButtonDirty;
    private long _lastNotifiedTotalRxBytes;
    private int _lastNotifiedTotalLineCount;

    private Window? _hostWindow;
    private bool _hostWindowOpen;
    private EventHandler? _hostWindowOpened;
    private EventHandler<SizeChangedEventArgs>? _hostWindowSizeChanged;
    private AppSettings _settings;
    private EditorGroupViewModel _focusedGroup;
    private SessionDocumentViewModel? _idleDraft;
    private volatile bool _renderLoopRunning;
    private volatile bool _uiRefreshTimerRunning;
    private volatile bool _isWindowMinimized;
    private bool _appResourcesPrepared;
    internal bool IsRenderLoopRunning => _renderLoopRunning;
    internal bool IsUiRefreshTimerRunning => _uiRefreshTimerRunning;
    private int _renderWakePosted;
    private int _idleFrames;
    private readonly Action<TimeSpan> _renderFrame;
    private bool _glassFramePending;
    private bool _resizingSidebar;
    private bool _sidebarWidthChanged;
    private bool _resizingTx;
    private long _lastTerminalRenderTimestamp;
    private bool _applyingAdaptiveSidebarWidth;
    private bool _isApplyingSettings;
    private int _uiShutdownDone;
    private SessionDocumentViewModel[]? _sessionsToDispose;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte> _pendingTabDisposals = new();
    private readonly Lock _bgSaveLock = new();
    private AppSettings? _pendingBgSaveSnapshot;
    private Task? _bgSaveTask;

    private static readonly string ApplicationVersion =
        typeof(MainWindowViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    private const double InitialWindowWidth = 1280.0;

    // Default entry point for desktop startup & deterministic UI tests
    public MainWindowViewModel(IReadOnlyList<SerialPortInfo>? validationPorts = null, bool deferBackgroundImage = false)
        : this(AppServices.CreateDefault(validationPorts), deferBackgroundImage)
    {
    }

    public MainWindowViewModel(AppServices services, bool deferBackgroundImage = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        _renderFrame = OnAnimationFrame;
        _settings = _services.ConfigStore.Load();
        _restoreWorkspace = _settings.RestoreWorkspace;

        // Compose feature ViewModels
        CommandPalette = new CommandPaletteViewModel();

        Protocols = new ProtocolsViewModel(
            _services.ProtocolParser,
            _services.AutoResponder,
            ScheduleDeferredSettingsSave,
            _services.DialogService);

        Highlights = new HighlightRulesViewModel(
            _services.HighlightEngine,
            _services.ToastService,
            ThemeService.NotifyThemeUpdated,
            SaveSettingsQuietly);

        QuickCommandsPanel = new QuickCommandsViewModel(
            () => ActiveSession,
            doc => Sessions.Contains(doc),
            _services.ToastService,
            SaveSettingsQuietly,
            _services.DialogService);

        PlotExtractorPanel = new PlotExtractorViewModel(
            _plotExtractorEngine,
            ScheduleDeferredSettingsSave);

        Display = new DisplaySettingsViewModel(
            onDisplayOptionsChanged: ApplyAndNotifyDisplayOptions,
            onShowTimestampChanged: value => { foreach (var s in Sessions) s.ShowTimestamp = value; },
            onRefreshCapChanged: () => { _lastTerminalRenderTimestamp = 0; SyncSessionRefreshMode(); SaveSettingsQuietly(); },
            onRingBufferSizeChanged: SaveSettingsQuietly);

        Appearance = new AppearanceSettingsViewModel(
            _services.ToastService,
            _services.DialogService,
            ApplyAndNotifyTheme,
            ScheduleDeferredSettingsSave,
            () => _settings,
            customThemes => _settings = _settings with { CustomThemes = customThemes },
            ExportAllSettingsToFileAsync,
            ImportAllSettingsFromFileAsync,
            ApplyAndNotifyTerminalStyle,
            ScheduleGlassTheme,
            SaveDebouncedSettings);

        // Compose extensible RX frame processing pipeline
        var processors = new List<ISessionFrameProcessor>
        {
            new ProtocolParserFrameProcessor(
                _services.ProtocolParser,
                Protocols.OnParsedFrameReceived,
                () => _plotExtractorEngine.HasAutoRule,
                RouteProtocolFieldToWaveforms,
                hasWaveformConsumers: () => Volatile.Read(ref _waveformSnapshot).Length > 0),
            new PlotterTextFrameProcessor(_plotExtractorEngine, RouteWaveformFrame),
            new AutoResponderFrameProcessor(_services.AutoResponder),
        };
        processors.AddRange(_services.CustomFrameProcessors);
        _frameProcessors = processors;

        // Hydrate shell layout and feature states from persisted settings
        _isLeftDrawerOpen = _settings.IsLeftDrawerOpen;
        _txPaneHeight = Math.Clamp(_settings.TxPaneHeight, 52.0, 480.0);
        _plotterHeight = double.IsFinite(_settings.PlotterHeight) && _settings.PlotterHeight > 0
            ? Math.Clamp(_settings.PlotterHeight, 90.0, 560.0)
            : 180.0;
        _isTxPaneCollapsed = _settings.IsTxPaneCollapsed;
        _isTxPaneHidden = _settings.IsTxPaneHidden;
        _savedWindowWidth = Math.Clamp(_settings.WindowWidth, 720.0, 3840.0);
        _savedWindowHeight = Math.Clamp(_settings.WindowHeight, 480.0, 2160.0);
        _savedWindowMaximized = _settings.IsWindowMaximized;
        _applicationTitle = GetApplicationTitle(_settings.Language);
        _versionBadge = $"v{ApplicationVersion}";
        _isFocusMode = _settings.IsFocusMode;
        _useFloatingTabs = _settings.UseFloatingTabs;
        _defaultFloatingTabDock = _settings.FloatingTabDock;

        Appearance.LoadFrom(_settings, initializeFonts: true, deferBackgroundImage: deferBackgroundImage);
        Display.LoadFrom(_settings);
        Highlights.LoadFrom(_settings);
        QuickCommandsPanel.LoadFrom(_settings.QuickCommands);
        PlotExtractorPanel.LoadFrom(_settings.PlotExtractor);
        Protocols.LoadFrom(_settings);

        foreach (var h in _settings.SendHistory)
        {
            SendHistory.Add(h);
        }

        // Forward key child property changes for convenience/façade bindings
        Appearance.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppearanceSettingsViewModel.BackgroundImageBitmap)
                or nameof(AppearanceSettingsViewModel.HasBackgroundImage)
                or nameof(AppearanceSettingsViewModel.BackgroundImageOpacity)
                or nameof(AppearanceSettingsViewModel.BackgroundImageBlurRadius)
                or nameof(AppearanceSettingsViewModel.BackgroundImageStretchMode))
            {
                OnPropertyChanged(e.PropertyName);
            }
            else if (e.PropertyName == nameof(AppearanceSettingsViewModel.TerminalFontSize))
            {
                OnPropertyChanged(nameof(TerminalFontSize));
                NotifyPortFont();
            }
        };
        Display.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DisplaySettingsViewModel.RefreshCap)) OnPropertyChanged(nameof(RefreshCap));
            else if (e.PropertyName == nameof(DisplaySettingsViewModel.RingBufferSizeMb)) OnPropertyChanged(nameof(RingBufferSizeMb));
        };
        CommandPalette.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CommandPaletteViewModel.IsOpen)) OnPropertyChanged(nameof(IsCommandPaletteOpen));
        };

        // Initialize VS Code-style recursive multi-pane editor split tree
        _standbySecondaryGroup = CreateEditorGroup(isSecondaryPane: true, groupIdOverride: "g_standby");
        var initialGroup = CreateEditorGroup(isSecondaryPane: false);
        RootSplitNode = new WorkspaceLeafNode(initialGroup);
        _focusedGroup = initialGroup;
        SyncSplitTreeState(notifyLayoutChanged: false);
        _sidebarWidth = _settings.SidebarWidthUser == true
            ? Math.Clamp(_settings.LeftDrawerWidth, 190, 620)
            : GetAdaptiveSidebarWidth(InitialWindowWidth);

        // Enumerate devices & hook hot-plug monitor
        RefreshAvailablePorts();
        SyncSidebarSelectedPortFromActive();
        RefreshWaveformDataSources();

        if (_services.HotPlugMonitor is not null)
        {
            _hotPlugDeviceChangedHandler = (_, _) =>
            {
                if (Volatile.Read(ref _uiShutdownDone) == 0)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (Volatile.Read(ref _uiShutdownDone) == 0) RefreshAvailablePorts();
                    });
                }
            };
            _services.HotPlugMonitor.DeviceChanged += _hotPlugDeviceChangedHandler;
            _services.HotPlugMonitor.Start();
        }

        // Low-frequency stats refresh timer (5 Hz, matching 150ms rate sample window), started on demand
        _uiRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _uiRefreshTimer.Tick += OnUiRefreshTimerTick;
        Sessions.CollectionChanged += (_, _) =>
        {
            NotifyStatusBarProperties();
            NotifyTitleBarTabVisibility();
            UpdateUiRefreshTimerState();
        };
        Waveforms.CollectionChanged += (_, _) =>
        {
            NotifyTitleBarTabVisibility();
            UpdateUiRefreshTimerState();
        };

        _sidebarSettingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _sidebarSettingsSaveTimer.Tick += (_, _) => SaveDebouncedSettings();

        RestoreSavedWorkspace();
        RegisterBuiltInPaletteCommands();
        UpdateUiRefreshTimerState();
    }

    // Sub-ViewModels & Services
    public AppServices Services => _services;
    public AppSettings CurrentSettings => _settings;
    public HighlightEngine HighlightEngine => _services.HighlightEngine;
    public IDialogService DialogService => _services.DialogService;
    public IToastService ToastService => _services.ToastService;
    public CommandPaletteViewModel CommandPalette { get; }
    public AppearanceSettingsViewModel Appearance { get; }
    public DisplaySettingsViewModel Display { get; }
    public HighlightRulesViewModel Highlights { get; }
    public QuickCommandsViewModel QuickCommandsPanel { get; }
    public PlotExtractorViewModel PlotExtractorPanel { get; }
    public ProtocolsViewModel Protocols { get; }

    private int _nextGroupSeq;
    private readonly EditorGroupViewModel _standbySecondaryGroup;

    public WorkspaceSplitNode RootSplitNode { get; private set; }
    public ObservableCollection<EditorGroupViewModel> EditorGroups { get; } = [];
    public int PaneCount => EditorGroups.Count;
    public event EventHandler? SplitLayoutChanged;

    public EditorGroupViewModel PrimaryGroup => EditorGroups.Count > 0 ? EditorGroups[0] : _standbySecondaryGroup;
    public EditorGroupViewModel SecondaryGroup => EditorGroups.Count >= 2 ? EditorGroups[1] : _standbySecondaryGroup;

    public ObservableCollection<SerialPortInfo> AvailablePorts { get; } = [];
    public int PhysicalPortCount => AvailablePorts.Count(port => !port.IsMock);
    public ObservableCollection<SessionDocumentViewModel> Sessions { get; } = [];
    public ObservableCollection<SessionDocumentViewModel> OpenedSessions { get; } = [];
    public bool HasOpenedSessions => OpenedSessions.Count > 0;
    public ObservableCollection<WaveformDocumentViewModel> Waveforms { get; } = [];
    public bool HasWaveforms => Waveforms.Count > 0;
    public ObservableCollection<WaveformDataSourceOption> WaveformDataSources { get; } = [];
    public PlotExtractorViewModel ActivePlotExtractor => ActiveWaveform?.Extractor ?? PlotExtractorPanel;
    private SessionDocumentViewModel IdleDraft => _idleDraft ??= CreateDraft(FindPreferredStartupPort());
    public SessionDocumentViewModel SidebarSession => ActiveSession ?? IdleDraft;
    public SessionDocumentViewModel ToolbarSession => ActiveSession ?? IdleDraft;
    public ObservableCollection<string> SendHistory { get; } = [];
    public ObservableCollection<ToastNotificationItem> Toasts => _services.ToastService.Toasts;

    // Convenience forwarding properties (keeps existing tests and root bindings clean)
    public bool IsCommandPaletteOpen => CommandPalette.IsOpen;
    public string QuickCommandSearchQuery
    {
        get => QuickCommandsPanel.SearchQuery;
        set => QuickCommandsPanel.SearchQuery = value;
    }
    public ObservableCollection<QuickCommandItemViewModel> FilteredQuickCommands => QuickCommandsPanel.FilteredCommands;
    public string RefreshCap
    {
        get => Display.RefreshCap;
        set => Display.RefreshCap = value;
    }
    public int RingBufferSizeMb
    {
        get => Display.RingBufferSizeMb;
        set => Display.RingBufferSizeMb = value;
    }
    public double TerminalFontSize
    {
        get => Appearance.TerminalFontSize;
        set => Appearance.TerminalFontSize = value;
    }
    public Avalonia.Media.IImage? BackgroundImageBitmap => Appearance.BackgroundImageBitmap;
    public bool HasBackgroundImage => Appearance.HasBackgroundImage;
    public double BackgroundImageOpacity => Appearance.BackgroundImageOpacity;
    public double BackgroundImageBlurRadius => Appearance.BackgroundImageBlurRadius;
    public Avalonia.Media.Stretch BackgroundImageStretchMode => Appearance.BackgroundImageStretchMode;

    // Shell Properties
    [ObservableProperty] private string _applicationTitle = "HaGemiSerial";
    [ObservableProperty] private string _versionBadge = "v1.0.0";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SidebarSession)), NotifyPropertyChangedFor(nameof(ToolbarSession))]
    private SessionDocumentViewModel? _activeSession;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ActivePlotExtractor)), NotifyPropertyChangedFor(nameof(SelectedWaveformDataSource))]
    private WaveformDocumentViewModel? _activeWaveform;

    public WaveformDataSourceOption? SelectedWaveformDataSource
    {
        get
        {
            var id = ActiveWaveform?.SourceSessionId ?? WaveformDataSourceOption.ActiveSessionId;
            return WaveformDataSources.FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.Ordinal))
                ?? WaveformDataSources.FirstOrDefault();
        }
        set
        {
            if (_syncingWaveformSource || value is null || ActiveWaveform is null)
            {
                return;
            }

            if (!string.Equals(ActiveWaveform.SourceSessionId, value.Id, StringComparison.Ordinal))
            {
                ActiveWaveform.SourceSessionId = value.Id;
                OnPropertyChanged(nameof(SelectedWaveformDataSource));
            }
        }
    }

    [ObservableProperty] private SidebarActivity _activeActivity = SidebarActivity.Connections;
    public int ActiveActivityIndex => (int)ActiveActivity;

    [ObservableProperty] private bool _isLeftDrawerOpen = true;
    [ObservableProperty] private double _sidebarWidth = 285.0;
    [ObservableProperty] private bool _isSplitActive;
    [ObservableProperty] private bool _isVerticalSplit;
    [ObservableProperty] private bool _isFocusMode;
    [ObservableProperty] private bool _useFloatingTabs = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FloatingTabDockIndex))] private FloatingTabDockPosition _defaultFloatingTabDock = FloatingTabDockPosition.Auto;
    [ObservableProperty] private bool _isWindowMaximized;

    // Sidebar Accordion States
    [ObservableProperty] private bool _isPortExpanded = true;
    [ObservableProperty] private bool _isParamsExpanded;
    [ObservableProperty] private bool _isPinsExpanded;
    [ObservableProperty] private bool _isFramingExpanded;

    // Layout persistence state
    [ObservableProperty] private double _txPaneHeight = 124.0;
    [ObservableProperty] private double _plotterHeight = 180.0;
    [ObservableProperty] private bool _isTxPaneCollapsed;
    [ObservableProperty] private bool _isTxPaneHidden;
    private bool _syncingTxLayout;
    private double _savedWindowWidth = 1280.0;
    private double _savedWindowHeight = 800.0;
    private bool _savedWindowMaximized;

    public bool IsConnectionsTab => ActiveActivity == SidebarActivity.Connections;
    public bool IsQuickCommandsTab => ActiveActivity == SidebarActivity.QuickCommands;
    public bool IsProtocolsTab => ActiveActivity == SidebarActivity.Protocols;
    public bool IsFilesTab => ActiveActivity == SidebarActivity.Files;
    public bool IsHighlightsTab => ActiveActivity == SidebarActivity.Highlights;
    public bool IsSettingsTab => ActiveActivity == SidebarActivity.Settings;
    public bool IsPluginSection => IsPluginsTab || IsExtensionTab;
    public bool IsPluginsTab => ActiveActivity == SidebarActivity.Plugins;
    public bool IsExtensionTab => ActiveActivity == SidebarActivity.Extensions;
    public bool IsAboutTab => ActiveActivity == SidebarActivity.About;
    public bool IsWaveformTab => ActiveActivity == SidebarActivity.Waveform;
    public double TitleBarHeight => IsFocusMode ? 28.0 : 38.0;
    public bool HasWorkspaceTabs => Sessions.Count > 0 || Waveforms.Count > 0;
    public bool ShowTitleBarTabs => HasWorkspaceTabs && HasAnyTitleBarHostedGroup();
    public bool ShowTitleBarDockHandle => ShowTitleBarTabs && !IsFocusMode;
    public bool ShowTitleBarBrandText => !ShowTitleBarTabs;
    public bool ShowFocusStatusChip => IsFocusMode && !ShowTitleBarTabs;
    public bool ShowSplitFocusChip => IsSplitActive && !IsFocusMode && !_focusedGroup.IsVisibleInTitleBarTabs;
    public bool ShowTitleBarTxToggle => !IsFocusMode && ToolbarSession.HasTerminal;
    public WorkspaceDocumentViewModel? FocusedActiveTab => _focusedGroup.ActiveTab;

    private bool HasAnyTitleBarHostedGroup()
    {
        for (var i = 0; i < EditorGroups.Count; i++)
        {
            if (EditorGroups[i].IsVisibleInTitleBarTabs)
            {
                return true;
            }
        }

        return false;
    }
    public bool ShowSidebar => IsLeftDrawerOpen && !IsFocusMode;
    public bool ShowSharedTxPane =>
        !IsFocusMode && ActiveSession is { HasTerminal: true, IsTerminalMode: false, IsTxHidden: false };
    public bool ShowSharedTxRestoreEdge =>
        !IsFocusMode && ActiveSession is { HasTerminal: true, IsTerminalMode: false, IsTxHidden: true };
    public Avalonia.Thickness WindowFrameBorderThickness => IsWindowMaximized ? default : new Avalonia.Thickness(0);

    // Status bar bindings delegated to ActiveSession
    public string StatusRxBytesText => ActiveSession?.StatusRxBytesText ?? "0 B";
    public string StatusRxBytesTotalText => DisplayFormatters.FormatBytes(GetTotalRxBytes());
    public string FocusedLineCountText => (ActiveSession?.LineCount ?? 0).ToString("N0", CultureInfo.CurrentCulture);
    public string TotalLineCountText => GetTotalLineCount().ToString("N0", CultureInfo.CurrentCulture);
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

    public string SettingsFilePath => _services.ConfigStore.SettingsFilePath;
    public string DataDirectoryPath => Path.GetDirectoryName(_services.ConfigStore.SettingsFilePath) ?? string.Empty;

    private static string GetApplicationTitle(string language) => "HaGemiSerial";

    private static double GetAdaptiveSidebarWidth(double windowWidth) =>
        Math.Round(Math.Clamp(windowWidth * 0.23, 200.0, 320.0));

    private void ApplyAdaptiveSidebarWidth(double windowWidth)
    {
        _applyingAdaptiveSidebarWidth = true;
        SidebarWidth = GetAdaptiveSidebarWidth(windowWidth);
        _applyingAdaptiveSidebarWidth = false;
    }

    /// <summary>
    /// Applies language and theme dictionaries to <see cref="Avalonia.Application.Current"/>
    /// before <see cref="Views.MainWindow"/> is constructed so the visual tree resolves resources once.
    /// </summary>
    public void PrepareApplicationResources()
    {
        LocalizationService.ApplyLanguage(_settings.Language);
        ThemeService.ApplyTheme(_settings, mainWindow: null);
        _appResourcesPrepared = true;
    }

    public void SetWindowMinimized(bool minimized)
    {
        if (_isWindowMinimized == minimized)
        {
            return;
        }

        _isWindowMinimized = minimized;
        if (_idleDraft is not null) _idleDraft.IsUiRenderingPaused = minimized;
        for (var i = 0; i < Sessions.Count; i++)
        {
            Sessions[i].IsUiRenderingPaused = minimized;
        }

        if (minimized)
        {
            _renderLoopRunning = false;
            StopUiRefreshTimer();
        }
        else if (Volatile.Read(ref _uiShutdownDone) == 0)
        {
            UpdateUiRefreshTimerState();
            StartRenderLoop();
            if (HasActiveStatsWork())
            {
                OnUiRefreshTimerTick(null, EventArgs.Empty);
            }
        }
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
        _hostWindowOpen = window.IsLoaded;
        _services.DialogService.AttachWindow(window);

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
            if (!_resizingSidebar && _settings.SidebarWidthUser != true)
            {
                ApplyAdaptiveSidebarWidth(e.NewSize.Width);
            }

            if (App.VisualVerification is null && window.WindowState == WindowState.Normal
                && e.NewSize.Width >= 720 && e.NewSize.Height >= 480)
            {
                _savedWindowWidth = Math.Round(e.NewSize.Width);
                _savedWindowHeight = Math.Round(e.NewSize.Height);
                ScheduleDeferredSettingsSave();
            }
        };
        window.SizeChanged += _hostWindowSizeChanged;
        _hostWindowOpened = (_, _) =>
        {
            _hostWindowOpen = true;
            SyncSessionRefreshMode();
            StartRenderLoop();
        };
        window.Opened += _hostWindowOpened;
        if (window.IsLoaded)
        {
            _hostWindowOpen = true;
            StartRenderLoop();
        }

        SyncSessionRefreshMode();
        SetWindowMinimized(window.WindowState == WindowState.Minimized);
        if (_settings.SidebarWidthUser != true)
        {
            ApplyAdaptiveSidebarWidth(window.ClientSize.Width > 0 ? window.ClientSize.Width : window.Width);
        }

        if (_appResourcesPrepared)
        {
            ThemeService.ApplyBackdrop(_hostWindow, _settings);
        }
        else
        {
            LocalizationService.ApplyLanguage(_settings.Language);
            ThemeService.ApplyTheme(_settings, _hostWindow);
        }
        _idleDraft?.UpdateTitleAndSummaries();
        foreach (var s in Sessions)
        {
            s.UpdateTitleAndSummaries();
        }
    }

    partial void OnActiveActivityChanged(SidebarActivity value)
    {
        OnPropertyChanged(nameof(ActiveActivityIndex));
        OnPropertyChanged(nameof(IsConnectionsTab));
        OnPropertyChanged(nameof(IsQuickCommandsTab));
        OnPropertyChanged(nameof(IsProtocolsTab));
        OnPropertyChanged(nameof(IsFilesTab));
        OnPropertyChanged(nameof(IsHighlightsTab));
        OnPropertyChanged(nameof(IsSettingsTab));
        OnPropertyChanged(nameof(IsPluginSection));
        OnPropertyChanged(nameof(IsPluginsTab));
        OnPropertyChanged(nameof(IsExtensionTab));
        OnPropertyChanged(nameof(IsAboutTab));
        OnPropertyChanged(nameof(IsWaveformTab));
    }

    partial void OnActiveWaveformChanged(WaveformDocumentViewModel? oldValue, WaveformDocumentViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnActiveWaveformPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnActiveWaveformPropertyChanged;
        }

        OnPropertyChanged(nameof(ActivePlotExtractor));
        OnPropertyChanged(nameof(SelectedWaveformDataSource));
        OnPropertyChanged(nameof(FocusedActiveTab));
    }

    private void OnActiveWaveformPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WaveformDocumentViewModel.SourceSessionId))
        {
            OnPropertyChanged(nameof(SelectedWaveformDataSource));
        }
    }

    partial void OnActiveSessionChanged(SessionDocumentViewModel? oldValue, SessionDocumentViewModel? newValue)
    {
        NotifyPortFont();
        foreach (var waveform in Waveforms) waveform.SetActiveSession(newValue?.Id);
        if (oldValue is not null) oldValue.PropertyChanged -= OnActiveSessionPropertyChanged;
        if (newValue is not null)
        {
            newValue.PropertyChanged += OnActiveSessionPropertyChanged;
            // Keep the single shared TX pane geometry stable when switching focus between split panes.
            if (!_syncingTxLayout)
            {
                _syncingTxLayout = true;
                try
                {
                    if (Math.Abs(newValue.TxBodyHeight - TxPaneHeight) > 0.5) newValue.TxBodyHeight = TxPaneHeight;
                    if (newValue.IsTxCollapsed != IsTxPaneCollapsed) newValue.IsTxCollapsed = IsTxPaneCollapsed;
                    if (newValue.IsTxHidden != IsTxPaneHidden) newValue.IsTxHidden = IsTxPaneHidden;
                }
                finally
                {
                    _syncingTxLayout = false;
                }
            }
        }

        NotifyStatusBarProperties();
        NotifySharedTxProperties();
        SyncSidebarSelectedPortFromActive();
        OnPropertyChanged(nameof(FocusedActiveTab));
    }

    internal void BeginSidebarResize()
    {
        _resizingSidebar = true;
        _sidebarWidthChanged = false;
    }

    internal void CommitSidebarResize()
    {
        if (!_resizingSidebar) return;
        _resizingSidebar = false;
        if (_sidebarWidthChanged) PersistSidebarWidth(SidebarWidth);
        else ScheduleDeferredSettingsSave(); // A collapse can change visibility alone.
    }

    partial void OnSidebarWidthChanged(double value)
    {
        if (_applyingAdaptiveSidebarWidth || _isApplyingSettings) return;
        if (_resizingSidebar) _sidebarWidthChanged = true;
        else PersistSidebarWidth(value);
    }

    private void PersistSidebarWidth(double value)
    {
        _settings = _settings with
        {
            LeftDrawerWidth = Math.Clamp(value, 190, 620),
            SidebarWidthUser = true,
        };
        ScheduleDeferredSettingsSave();
    }

    partial void OnIsSplitActiveChanged(bool value)
    {
        for (var i = 0; i < EditorGroups.Count; i++)
        {
            EditorGroups[i].IsSplitActive = value;
        }

        OnPropertyChanged(nameof(ShowSplitFocusChip));
    }

    partial void OnIsFocusModeChanged(bool value)
    {
        _standbySecondaryGroup.IsFocusMode = value;
        for (var i = 0; i < EditorGroups.Count; i++)
        {
            EditorGroups[i].IsFocusMode = value;
        }

        OnPropertyChanged(nameof(ShowSidebar));
        OnPropertyChanged(nameof(TitleBarHeight));
        SyncTitleBarTabGroups();
        NotifySharedTxProperties();
        _settings = _settings with { IsFocusMode = value };
        SaveSettingsQuietly();
    }

    partial void OnIsLeftDrawerOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSidebar));
        if (!_resizingSidebar) ScheduleDeferredSettingsSave();
    }

    partial void OnIsWindowMaximizedChanged(bool value)
    {
        OnPropertyChanged(nameof(WindowFrameBorderThickness));
        if (App.VisualVerification is null)
        {
            _savedWindowMaximized = value;
            ScheduleDeferredSettingsSave();
        }
    }

    internal void BeginTxResize() => _resizingTx = true;

    internal void CommitTxLayoutAfterResize()
    {
        if (!_resizingTx) return;
        _resizingTx = false;
        UpdateTxLayout(TxPaneHeight, !IsTxPaneHidden && IsTxPaneCollapsed, IsTxPaneHidden);
    }

    public void UpdateTxLayout(double height, bool isCollapsed, bool? isHidden = null)
    {
        var visibilityChanged = isHidden.HasValue && IsTxPaneHidden != isHidden.Value;
        var clamped = Math.Clamp(height, 52.0, 480.0);
        if (Math.Abs(TxPaneHeight - clamped) > 0.5) TxPaneHeight = clamped;
        if (IsTxPaneCollapsed != isCollapsed) IsTxPaneCollapsed = isCollapsed;
        if (visibilityChanged) IsTxPaneHidden = isHidden.GetValueOrDefault();

        // ToolbarSession already owns the visible card height. Only mirror to other tabs on release.
        if (!_resizingTx && !_syncingTxLayout)
        {
            _syncingTxLayout = true;
            try
            {
                foreach (var s in Sessions)
                {
                    if (Math.Abs(s.TxBodyHeight - TxPaneHeight) > 0.5) s.TxBodyHeight = TxPaneHeight;
                    if (s.IsTxCollapsed != IsTxPaneCollapsed) s.IsTxCollapsed = IsTxPaneCollapsed;
                    if (s.IsTxHidden != IsTxPaneHidden) s.IsTxHidden = IsTxPaneHidden;
                }
            }
            finally
            {
                _syncingTxLayout = false;
            }
        }

        if (visibilityChanged) NotifySharedTxProperties();
        if (!_resizingTx) ScheduleDeferredSettingsSave();
    }

    public void UpdatePlotterHeight(double height)
    {
        var clamped = double.IsFinite(height) ? Math.Clamp(height, 90.0, 560.0) : 180.0;
        if (Math.Abs(PlotterHeight - clamped) > 0.5) PlotterHeight = clamped;
        foreach (var s in Sessions)
        {
            if (Math.Abs(s.PlotterHeight - PlotterHeight) > 0.5) s.PlotterHeight = PlotterHeight;
        }
        if (_idleDraft is not null && Math.Abs(_idleDraft.PlotterHeight - PlotterHeight) > 0.5)
        {
            _idleDraft.PlotterHeight = PlotterHeight;
        }

        ScheduleDeferredSettingsSave();
    }

    private void NotifyTitleBarTabVisibility()
    {
        OnPropertyChanged(nameof(HasWorkspaceTabs));
        OnPropertyChanged(nameof(ShowTitleBarTabs));
        OnPropertyChanged(nameof(ShowTitleBarDockHandle));
        OnPropertyChanged(nameof(ShowTitleBarBrandText));
        OnPropertyChanged(nameof(ShowFocusStatusChip));
        OnPropertyChanged(nameof(ShowSplitFocusChip));
    }

    private void NotifySharedTxProperties()
    {
        OnPropertyChanged(nameof(ShowSharedTxPane));
        OnPropertyChanged(nameof(ShowSharedTxRestoreEdge));
        OnPropertyChanged(nameof(ShowTitleBarTxToggle));
    }

    private void SaveDebouncedSettings()
    {
        _sidebarSettingsSaveTimer.Stop();
        // An older queued save must not persist an intermediate drag. Release schedules the final save.
        if (!_resizingSidebar && !_resizingTx && Volatile.Read(ref _uiShutdownDone) == 0)
            SaveSettingsQuietly();
    }

    internal void ScheduleDeferredSettingsSave()
    {
        if (_isApplyingSettings || Volatile.Read(ref _uiShutdownDone) != 0) return;
        _sidebarSettingsSaveTimer.Stop();
        _sidebarSettingsSaveTimer.Start();
    }

    public void ShowToast(string message, ToastKind kind = ToastKind.Info) => _services.ToastService.Show(message, kind);

    [RelayCommand]
    public void DismissToast(ToastNotificationItem? item) => _services.ToastService.Dismiss(item);

    [RelayCommand]
    public void SelectActivity(string? activityKey)
    {
        if (!SidebarActivityParser.TryParse(activityKey, out var target))
        {
            return;
        }

        if (ActiveActivity == target && IsLeftDrawerOpen)
        {
            IsLeftDrawerOpen = false;
        }
        else
        {
            ActiveActivity = target;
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
        foreach (var s in Sessions) s.UpdateTitleAndSummaries();
        RefreshWaveformDataSources();
        NotifyStatusBarProperties();
        SaveSettingsQuietly();
    }

    [RelayCommand]
    public void ToggleTheme() => Appearance.ToggleTheme();

    [RelayCommand]
    public void SelectThemePreset(string? presetName) => Appearance.SelectThemePreset(presetName);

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
    public void OpenPlugins() => SelectActivity(nameof(SidebarActivity.Plugins));

    [RelayCommand]
    public void OpenExtension() => SelectActivity(nameof(SidebarActivity.Extensions));

    [RelayCommand]
    public void OpenAbout() => SelectActivity(nameof(SidebarActivity.About));

    [RelayCommand]
    public void OpenWaveformSidebar() => SelectActivity(nameof(SidebarActivity.Waveform));

    [RelayCommand]
    public void OpenWaveformWorkspace()
    {
        if (Waveforms.Count == 0)
        {
            if (_focusedGroup.Tabs.Count > 0 && EditorGroups.Count < MaxSplitPanes)
            {
                SplitWaveformRight();
            }
            else
            {
                OpenWaveformInCurrentPane();
            }

            ActiveActivity = SidebarActivity.Waveform;
            IsLeftDrawerOpen = true;
            return;
        }

        var target = ActiveWaveform ?? Waveforms[0];
        ActivateWaveform(target);
        if (ActiveActivity == SidebarActivity.Waveform && IsLeftDrawerOpen)
        {
            IsLeftDrawerOpen = false;
        }
        else
        {
            ActiveActivity = SidebarActivity.Waveform;
            IsLeftDrawerOpen = true;
        }
    }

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
    public void OpenCommandPalette() => CommandPalette.Open();

    [RelayCommand]
    public void CloseCommandPalette() => CommandPalette.Close();

    [RelayCommand]
    public void ClearSendHistory()
    {
        SendHistory.Clear();
        SaveSettingsQuietly();
        ShowToast("已清空发送历史");
    }

    [RelayCommand]
    public void OpenConfigDirectory() => _services.DialogService.OpenDirectoryInShell(DataDirectoryPath);

    [RelayCommand]
    public async Task BrowseConfigDirectoryAsync()
    {
        try
        {
            var picked = await _services.DialogService.PickFolderAsync("选择配置保存目录");
            if (string.IsNullOrWhiteSpace(picked))
            {
                return;
            }

            if (!TrySaveSettings()) return;
            var hadExisting = _services.ConfigStore.SetDataDirectory(picked, _settings);
            if (hadExisting)
            {
                ApplyFullSettingsSnapshot(_services.ConfigStore.Load(), saveAfter: false);
            }

            OnPropertyChanged(nameof(DataDirectoryPath));
            OnPropertyChanged(nameof(SettingsFilePath));
            Appearance.SettingsStatusMessage = hadExisting
                ? $"已切换配置目录并加载已有配置：{DataDirectoryPath}"
                : $"配置目录已切换并迁移当前配置：{DataDirectoryPath}";
            ShowToast(Appearance.SettingsStatusMessage, ToastKind.Success);
        }
        catch (Exception ex)
        {
            ShowToast($"设置配置目录失败：{ex.Message}", ToastKind.Error);
        }
    }

    [RelayCommand]
    public void ResetConfigDirectory()
    {
        try
        {
            if (!TrySaveSettings()) return;
            var hadExisting = _services.ConfigStore.SetDataDirectory(null, _settings);
            if (hadExisting)
            {
                ApplyFullSettingsSnapshot(_services.ConfigStore.Load(), saveAfter: false);
            }

            OnPropertyChanged(nameof(DataDirectoryPath));
            OnPropertyChanged(nameof(SettingsFilePath));
            Appearance.SettingsStatusMessage = hadExisting
                ? $"已恢复默认配置目录并加载原有配置：{DataDirectoryPath}"
                : $"已恢复默认配置目录：{DataDirectoryPath}";
            ShowToast(Appearance.SettingsStatusMessage, ToastKind.Info);
        }
        catch (Exception ex)
        {
            ShowToast($"恢复默认目录失败：{ex.Message}", ToastKind.Error);
        }
    }

    [RelayCommand]
    public void OpenActiveLogDirectory()
    {
        var dir = ActiveSession?.LogDirectory;
        if (!string.IsNullOrEmpty(dir))
        {
            _services.DialogService.OpenDirectoryInShell(dir, createIfMissing: true);
        }
    }

    [RelayCommand]
    public void ToggleFocusMode()
    {
        IsFocusMode = !IsFocusMode;
        if (IsFocusMode)
        {
            foreach (var s in Sessions) s.IsHistoryPopoverOpen = false;
            if (_idleDraft is not null) _idleDraft.IsHistoryPopoverOpen = false;
        }
        ShowToast(IsFocusMode ? "专注接收模式（按 F11 或 Esc 退出）" : "已退出专注模式");
    }

    [RelayCommand]
    public void SaveAllSettings()
    {
        if (!TrySaveSettings(synchronous: true))
        {
            ShowToast(Appearance.SettingsStatusMessage, ToastKind.Error);
            return;
        }
        Appearance.SettingsStatusMessage = LocalizationService.IsChinese
            ? $"配置已保存至 {_services.ConfigStore.SettingsFilePath}"
            : $"Saved to {_services.ConfigStore.SettingsFilePath}";
        ShowToast(LocalizationService.IsChinese ? "配置已保存" : "Settings saved");
    }

    public double AdjustFocusedTerminalFontSize(double step)
    {
        if (ActiveSession is { HasTerminal: true } active)
        {
            if (active.ShowSplitChannels && active.FocusedChannelPane is { } pane)
            {
                var nextPaneSize = pane.AdjustFontSize(step, Appearance.TerminalFontSize);
                ShowToast($"{pane.BadgeText} 字号 {nextPaneSize:F0} px（Ctrl+0 复位）");
                return nextPaneSize;
            }

            var current = active.ResolveTerminalFontSize(Appearance.TerminalFontSize);
            var next = Math.Clamp(Math.Round(current + step), 8.0, 32.0);
            if (Math.Abs(next - current) > 0.1)
            {
                active.TerminalFontSizeOverride = next;
                var prefix = active.ShowSplitChannels ? "#1 " : (IsSplitActive ? $"{active.TabDisplayLabel} " : string.Empty);
                ShowToast($"{prefix}字号 {next:F0} px（Ctrl+0 复位）");
            }

            return next;
        }

        var fallbackNext = Math.Clamp(Math.Round(Appearance.TerminalFontSize + step), 8.0, 32.0);
        if (Math.Abs(fallbackNext - Appearance.TerminalFontSize) > 0.1)
        {
            Appearance.TerminalFontSize = fallbackNext;
            ShowToast($"字号 {fallbackNext:F0} px（Ctrl+0 复位）");
        }

        return fallbackNext;
    }

    public void ResetTerminalFontSize()
    {
        if (ActiveSession is { HasTerminal: true } active)
        {
            if (active.ShowSplitChannels && active.FocusedChannelPane is { } pane)
            {
                if (pane.HasFontSizeOverride)
                {
                    pane.ResetFontSize(Appearance.TerminalFontSize);
                    ShowToast($"{pane.BadgeText} 字号已重置为 {Appearance.TerminalFontSize:F0} px");
                    return;
                }

                ShowToast($"{pane.BadgeText} {Appearance.TerminalFontSize:F0} px");
                return;
            }

            var prefix = active.ShowSplitChannels ? "#1 " : (IsSplitActive ? $"{active.TabDisplayLabel} " : string.Empty);
            if (active.TerminalFontSizeOverride.HasValue)
            {
                active.TerminalFontSizeOverride = null;
                ShowToast($"{prefix}字号已重置为 {Appearance.TerminalFontSize:F0} px");
                return;
            }

            ShowToast($"{prefix}{Appearance.TerminalFontSize:F0} px");
            return;
        }

        Appearance.TerminalFontSize = 13.0;
        ShowToast("已重置接收区字号为 13 px");
    }

    public async Task ExportAllSettingsToFileAsync(string filePath)
    {
        if (!TrySaveSettings()) throw new IOException(Appearance.SettingsStatusMessage);
        var json = AppConfigStore.ExportSettingsJson(_settings);
        await File.WriteAllTextAsync(filePath, json);
        Appearance.SettingsStatusMessage = $"已导出配置至 {Path.GetFileName(filePath)}";
        ShowToast(Appearance.SettingsStatusMessage, ToastKind.Success);
    }

    public async Task ImportAllSettingsFromFileAsync(string filePath)
    {
        var json = await File.ReadAllTextAsync(filePath);
        var imported = AppConfigStore.ImportSettingsJson(json);
        ApplyFullSettingsSnapshot(imported, saveAfter: true);

        Appearance.SettingsStatusMessage = (LocalizationService.IsChinese ? "已导入配置：" : "Imported: ") + Path.GetFileName(filePath);
        if (_pendingImportedWorkspace) Appearance.SettingsStatusMessage += LocalizationService.IsChinese
            ? "。串口和分栏将在重启后应用，当前工作区不会覆盖导入配置。"
            : ". Ports and panes will be restored on restart. The current workspace will not overwrite the import.";
        ShowToast(Appearance.SettingsStatusMessage, ToastKind.Success);
    }

    private void ApplyFullSettingsSnapshot(AppSettings imported, bool saveAfter)
    {
        _isApplyingSettings = true;
        try
        {
            _settings = imported;
            RestoreWorkspace = imported.RestoreWorkspace;
            LocalizationService.ApplyLanguage(imported.Language);
            ApplicationTitle = GetApplicationTitle(imported.Language);

            SidebarWidth = Math.Clamp(imported.LeftDrawerWidth, 190.0, 620.0);
            IsLeftDrawerOpen = imported.IsLeftDrawerOpen;
            TxPaneHeight = Math.Clamp(imported.TxPaneHeight, 52.0, 480.0);
            PlotterHeight = double.IsFinite(imported.PlotterHeight) && imported.PlotterHeight > 0
                ? Math.Clamp(imported.PlotterHeight, 90.0, 560.0)
                : 180.0;
            IsTxPaneCollapsed = imported.IsTxPaneCollapsed;
            IsTxPaneHidden = imported.IsTxPaneHidden;
            IsFocusMode = imported.IsFocusMode;
            UseFloatingTabs = imported.UseFloatingTabs;
            DefaultFloatingTabDock = imported.FloatingTabDock;
            for (var i = 0; i < EditorGroups.Count; i++)
            {
                EditorGroups[i].ApplyFloatingTabDockSilently(imported.FloatingTabDock);
            }
            _savedWindowWidth = Math.Clamp(imported.WindowWidth, 720.0, 3840.0);
            _savedWindowHeight = Math.Clamp(imported.WindowHeight, 480.0, 2160.0);
            _savedWindowMaximized = imported.IsWindowMaximized;

            Appearance.LoadFrom(imported, initializeFonts: false);
            Display.LoadFrom(imported);

            SendHistory.Clear();
            foreach (var h in imported.SendHistory) SendHistory.Add(h);

            QuickCommandsPanel.LoadFrom(imported.QuickCommands);
            PlotExtractorPanel.LoadFrom(imported.PlotExtractor);
            foreach (var wf in Waveforms) wf.Extractor.LoadFrom(imported.PlotExtractor);
            Protocols.LoadFrom(imported);
            Highlights.LoadFrom(imported);
            ApplyImportedPorts();

            foreach (var s in Sessions)
            {
                s.ShowTimestamp = imported.ShowTimestamp;
                s.TxBodyHeight = TxPaneHeight;
                s.PlotterHeight = PlotterHeight;
                s.IsTxCollapsed = IsTxPaneCollapsed;
                s.IsTxHidden = IsTxPaneHidden;
            }

            if (_idleDraft is not null)
            {
                _idleDraft.ShowTimestamp = imported.ShowTimestamp;
                _idleDraft.TxBodyHeight = TxPaneHeight;
                _idleDraft.PlotterHeight = PlotterHeight;
                _idleDraft.IsTxCollapsed = IsTxPaneCollapsed;
                _idleDraft.IsTxHidden = IsTxPaneHidden;
            }
        }
        finally
        {
            _isApplyingSettings = false;
        }

        NotifySharedTxProperties();
        SyncSessionRefreshMode();
        Highlights.ApplyToEngine();
        ApplyAndNotifyTheme();
        RefreshAvailablePorts();
        if (saveAfter && !TrySaveSettings(synchronous: true)) throw new IOException(Appearance.SettingsStatusMessage);
    }

    private void RegisterBuiltInPaletteCommands()
    {
        CommandPalette.Clear();
        CommandPalette.RegisterRange(
        [
            new("连接：打开 / 关闭当前串口 (Open / Close Port)", "Alt+O", () => SidebarToggleConnectionCommand.Execute(null)),
            new("连接：刷新端口列表 (Refresh Ports)", "", RefreshAvailablePorts),
            new("连接：新建串口标签页 (New Session)", "Ctrl+N", AddNewSession),
            new("波形：新建波形视图 (New Waveform)", "", () => OpenWaveformInCurrentPane()),
            new("波形：向右分栏打开波形 (Split Waveform Right)", "", () => SplitWaveformRight()),
            new("波形：向下分栏打开波形 (Split Waveform Down)", "", () => SplitWaveformDown()),
            new("布局：向右拆分新分栏 (Split Right)", "", SplitFocusedPaneRight),
            new("布局：向下拆分新分栏 (Split Down)", "", SplitFocusedPaneDown),
            new("布局：收起当前分栏并合并 (Merge Current Pane)", "", () => MergeGroupAway(_focusedGroup)),
            new("布局：合并全部分栏为单栏 (Reset to Single Pane)", "", ResetToSinglePane),
            new("视图：切换左侧边栏 (Toggle Sidebar)", "Ctrl+B", ToggleSidebar),
            new("视图：专注接收模式 (Focus Mode)", "F11", ToggleFocusMode),
            new("视图：切换悬浮标签 / 经典标签栏 (Toggle Floating Tabs)", "", () => UseFloatingTabs = !UseFloatingTabs),
            new("视图：切换当前分栏悬浮标签停靠位置 (Cycle Floating Tab Dock)", "", () => { if (UseFloatingTabs) _focusedGroup.CycleFloatingTabDock(); }),
            new("协议解析与自动应答 (Protocols & Auto Reply)", "", () => SelectActivity(nameof(SidebarActivity.Protocols))),
            new("插件：打开插件管理 (Plugins)", "", OpenPlugins),
            new("扩展：打开扩展视图 (Extensions)", "", OpenExtension),
            new("帮助：关于 HaGemiSerial (About)", "", OpenAbout),
            new("编辑：搜索接收区 (Find in Terminal)", "Ctrl+F", () => ActiveSession?.OpenFindBarCommand.Execute(null)),
            new("接收：暂停 / 继续画面刷新 (Pause / Resume)", "", () => ActiveSession?.TogglePauseCommand.Execute(null)),
            new("接收：清空终端缓冲 (Clear Terminal)", "", () => ActiveSession?.ClearTerminalCommand.Execute(null)),
            new("接收：切换 ASCII / HEX 显示", "", () => { if (ActiveSession is not null) { ActiveSession.IsHexDisplay = !ActiveSession.IsHexDisplay; } }),
            new("接收：切换单串口规则分窗 (#1 / #2)", "", () => ActiveSession?.ToggleSplitChannelsCommand.Execute(null)),
            new("接收：添加独立规则分窗 (#N)", "", () => ActiveSession?.AddChannelPaneCommand.Execute(null)),
            new("接收：字号增大 (+1 px)", "Ctrl+滚轮", () => AdjustFocusedTerminalFontSize(+1)),
            new("接收：字号减小 (−1 px)", "Ctrl+滚轮", () => AdjustFocusedTerminalFontSize(-1)),
            new("接收：恢复默认字号 (Reset font size)", "Ctrl+0", ResetTerminalFontSize),
            new("发送：显示 / 隐藏发送区 (Toggle Send Panel)", "Ctrl+J", () => { if (!IsFocusMode && ActiveSession is { HasTerminal: true, IsTerminalMode: false } s) s.ToggleTxHiddenCommand.Execute(null); }),
            new("发送：精简折叠 / 展开发送区卡片", "", () => { if (!IsFocusMode && ActiveSession is { HasTerminal: true, IsTerminalMode: false } s) s.ToggleTxCollapsedCommand.Execute(null); }),
            new("外观：切换深色 / 浅色主题 (Toggle Theme)", "", ToggleTheme),
            new("外观：全局设置与自定义背景图片 (Settings & Wallpaper)", "", () => SelectActivity(nameof(SidebarActivity.Settings))),
            new("语言：切换中文 / English (Switch Language)", "", ToggleLanguage),
            new("配置：打开配置目录 (Open Config Folder)", "", OpenConfigDirectory),
            new("配置：立即保存全部配置 (Save Settings)", "", SaveAllSettings),
        ]);
    }

    private bool IsHostFramePacingActive => _hostWindowOpen && _hostWindow is not null && Volatile.Read(ref _uiShutdownDone) == 0;

    private void SyncSessionRefreshMode()
    {
        var immediate = Display.IsUnlimitedRefreshCap;
        var hostPaced = IsHostFramePacingActive;
        if (_idleDraft is not null)
        {
            _idleDraft.ImmediateRenderEnabled = immediate;
            _idleDraft.UseHostFramePacing = hostPaced;
        }
        for (var i = 0; i < Sessions.Count; i++)
        {
            Sessions[i].ImmediateRenderEnabled = immediate;
            Sessions[i].UseHostFramePacing = hostPaced;
        }
    }

    private bool HasAnyDirtyRenderData()
    {
        for (var i = 0; i < Sessions.Count; i++)
        {
            if (Sessions[i].HasPendingRenderData()) return true;
        }

        for (var i = 0; i < Waveforms.Count; i++)
        {
            if (Waveforms[i].HasPendingRenderData) return true;
        }

        return false;
    }

    private bool HasActiveStatsWork()
    {
        if (Protocols.HasPendingParsedFields || HasAnyDirtyRenderData())
        {
            return true;
        }

        for (var i = 0; i < Waveforms.Count; i++)
        {
            if (Waveforms[i].HasPendingStatsData)
            {
                return true;
            }
        }

        for (var i = 0; i < Sessions.Count; i++)
        {
            var s = Sessions[i];
            if (!s.IsDraft && (s.IsConnected
                || s.ConnectionState == SessionConnectionState.Reconnecting
                || s.IsLoggingToDisk
                || s.ReceiveHistory.IsActive
                || s.TransmitHistory.IsActive))
            {
                return true;
            }
        }

        return false;
    }

    internal void UpdateUiRefreshTimerState()
    {
        if (Volatile.Read(ref _uiShutdownDone) != 0 || _isWindowMinimized)
        {
            StopUiRefreshTimer();
            return;
        }

        if (HasActiveStatsWork())
        {
            EnsureUiRefreshTimerRunning();
        }
        else
        {
            StopUiRefreshTimer();
        }
    }

    private void EnsureUiRefreshTimerRunning()
    {
        if (_uiRefreshTimerRunning || _isWindowMinimized || Volatile.Read(ref _uiShutdownDone) != 0)
        {
            return;
        }

        _uiRefreshTimerRunning = true;
        _uiRefreshTimer.Start();
    }

    private void StopUiRefreshTimer()
    {
        if (!_uiRefreshTimerRunning)
        {
            return;
        }

        _uiRefreshTimerRunning = false;
        _uiRefreshTimer.Stop();
    }

    // Called from the batch consumer. Never enumerate UI collections on this thread.
    private void WakeRenderLoop()
    {
        if ((_renderLoopRunning && _uiRefreshTimerRunning) || _isWindowMinimized || Volatile.Read(ref _uiShutdownDone) != 0 ||
            Interlocked.Exchange(ref _renderWakePosted, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _renderWakePosted, 0);
            if (Volatile.Read(ref _uiShutdownDone) != 0 || _isWindowMinimized) return;
            UpdateUiRefreshTimerState();
            StartRenderLoop();
        }, DispatcherPriority.Background);
    }

    private void StartRenderLoop()
    {
        if (_renderLoopRunning || _isWindowMinimized || _hostWindow is null || Volatile.Read(ref _uiShutdownDone) != 0 ||
            !HasAnyDirtyRenderData()) return;
        _renderLoopRunning = true;
        _idleFrames = 0;
        _hostWindow.RequestAnimationFrame(_renderFrame);
    }

    private void OnAnimationFrame(TimeSpan _)
    {
        if (!_renderLoopRunning || _isWindowMinimized || _hostWindow is null)
        {
            _renderLoopRunning = false;
            return;
        }
        if (HasAnyDirtyRenderData())
        {
            _idleFrames = 0;
            var now = Stopwatch.GetTimestamp();
            var minIntervalMs = Display.GetRefreshMinIntervalMs();
            if (minIntervalMs is null || _lastTerminalRenderTimestamp == 0 ||
                Stopwatch.GetElapsedTime(_lastTerminalRenderTimestamp, now).TotalMilliseconds >= minIntervalMs.Value)
            {
                _lastTerminalRenderTimestamp = now;
                RefreshDirtyViews();
            }
        }
        else if (++_idleFrames >= 2)
        {
            _renderLoopRunning = false;
            // Close the race with a producer that observed the loop running during the last scan.
            StartRenderLoop();
            return;
        }

        _hostWindow.RequestAnimationFrame(_renderFrame);
    }

    private void RefreshDirtyViews()
    {
        for (var i = 0; i < Sessions.Count; i++)
        {
            var session = Sessions[i];
            if (session.HasPendingRenderData()) session.RefreshTerminalFrame();
        }
        for (var i = 0; i < Waveforms.Count; i++)
        {
            var waveform = Waveforms[i];
            if (waveform.HasPendingRenderData) waveform.RefreshPlotFrame();
        }
    }

    private void OnUiRefreshTimerTick(object? sender, EventArgs e)
    {
        if (_isWindowMinimized || Volatile.Read(ref _uiShutdownDone) != 0)
        {
            StopUiRefreshTimer();
            return;
        }

        if (_hostWindow is null) RefreshDirtyViews();
        else StartRenderLoop(); // Covers VT updates without a completed batch and independent plots.

        var activeSession = ActiveSession;
        var sparklineVisible = ShowSidebar && IsConnectionsTab;

        _suppressStatsStatusBarFanout = true;
        _dirtyStatusProperties.Clear();
        _sidebarActionButtonDirty = false;
        try
        {
            for (var i = 0; i < Sessions.Count; i++)
            {
                var session = Sessions[i];
                session.RefreshStatsTick(updateRateHistory: sparklineVisible && ReferenceEquals(session, activeSession));
            }

            for (var i = 0; i < Waveforms.Count; i++)
            {
                Waveforms[i].RefreshStatsTick();
            }
        }
        finally
        {
            _suppressStatsStatusBarFanout = false;
        }

        if (_dirtyStatusProperties.Count > 0)
        {
            foreach (var prop in _dirtyStatusProperties)
            {
                OnPropertyChanged(prop);
            }
            _dirtyStatusProperties.Clear();
        }

        if (_sidebarActionButtonDirty)
        {
            _sidebarActionButtonDirty = false;
            NotifySidebarActionButton();
        }

        var totalRx = GetTotalRxBytes();
        if (totalRx != _lastNotifiedTotalRxBytes)
        {
            _lastNotifiedTotalRxBytes = totalRx;
            OnPropertyChanged(nameof(StatusRxBytesTotalText));
        }

        var totalLines = GetTotalLineCount();
        if (totalLines != _lastNotifiedTotalLineCount)
        {
            _lastNotifiedTotalLineCount = totalLines;
            OnPropertyChanged(nameof(TotalLineCountText));
        }

        Protocols.DrainPendingParsedFields();
        Protocols.RefreshTriggerCount();

        if (!HasActiveStatsWork())
        {
            StopUiRefreshTimer();
        }
    }

    private void OnActiveSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var mappedStatusProp = e.PropertyName switch
        {
            nameof(SessionDocumentViewModel.StatusRxBytes) => nameof(StatusRxBytesTotalText),
            nameof(SessionDocumentViewModel.StatusRxBytesText) => nameof(StatusRxBytesText),
            nameof(SessionDocumentViewModel.StatusTxBytesText) => nameof(StatusTxBytesText),
            nameof(SessionDocumentViewModel.StatusRxFrames) => nameof(StatusRxFrames),
            nameof(SessionDocumentViewModel.LineCount) => nameof(FocusedLineCountText),
            nameof(SessionDocumentViewModel.StatusDroppedFrames) => nameof(StatusDroppedFrames),
            nameof(SessionDocumentViewModel.StatusDroppedFramesText) => nameof(StatusDroppedFramesText),
            nameof(SessionDocumentViewModel.HasDroppedFrames) => nameof(HasDroppedFrames),
            nameof(SessionDocumentViewModel.RxRateText) => nameof(StatusRxRateText),
            nameof(SessionDocumentViewModel.TxRateText) => nameof(StatusTxRateText),
            nameof(SessionDocumentViewModel.StatusConnectionText) => nameof(StatusConnectionText),
            nameof(SessionDocumentViewModel.StatusConfigText) => nameof(StatusConfigText),
            nameof(SessionDocumentViewModel.DurationText) => nameof(StatusDurationText),
            nameof(SessionDocumentViewModel.IsConnected) => nameof(StatusIsConnected),
            nameof(SessionDocumentViewModel.IsLoggingToDisk) => nameof(StatusIsLoggingToDisk),
            nameof(SessionDocumentViewModel.LoggedBytesText) => nameof(StatusLoggedBytesText),
            _ => null,
        };

        if (mappedStatusProp is not null)
        {
            if (_suppressStatsStatusBarFanout)
            {
                // StatusRxBytesTotalText is coalesced across all sessions right after the tick loop.
                if (e.PropertyName != nameof(SessionDocumentViewModel.StatusRxBytes))
                {
                    _dirtyStatusProperties.Add(mappedStatusProp);
                }
                if (e.PropertyName is nameof(SessionDocumentViewModel.IsConnected) or nameof(SessionDocumentViewModel.StatusConnectionText))
                {
                    _sidebarActionButtonDirty = true;
                }
            }
            else
            {
                OnPropertyChanged(mappedStatusProp);
                if (e.PropertyName == nameof(SessionDocumentViewModel.StatusRxBytes))
                {
                    _lastNotifiedTotalRxBytes = GetTotalRxBytes();
                }
                else if (e.PropertyName == nameof(SessionDocumentViewModel.LineCount))
                {
                    _lastNotifiedTotalLineCount = GetTotalLineCount();
                    OnPropertyChanged(nameof(TotalLineCountText));
                }
                else if (e.PropertyName is nameof(SessionDocumentViewModel.IsConnected) or nameof(SessionDocumentViewModel.StatusConnectionText))
                {
                    NotifySidebarActionButton();
                }
            }

            if (e.PropertyName is nameof(SessionDocumentViewModel.IsConnected) or nameof(SessionDocumentViewModel.IsLoggingToDisk))
            {
                UpdateUiRefreshTimerState();
            }
        }

        if (e.PropertyName is nameof(SessionDocumentViewModel.TxBodyHeight)
            or nameof(SessionDocumentViewModel.IsTxCollapsed)
            or nameof(SessionDocumentViewModel.IsTxHidden))
        {
            if (!_syncingTxLayout && ActiveSession is { } active)
            {
                UpdateTxLayout(active.TxBodyHeight, active.IsTxCollapsed, active.IsTxHidden);
            }
        }
        else if (e.PropertyName is nameof(SessionDocumentViewModel.HasTerminal)
                 or nameof(SessionDocumentViewModel.IsTerminalMode))
        {
            NotifySharedTxProperties();
        }
    }

    private void NotifyStatusBarProperties()
    {
        _lastNotifiedTotalRxBytes = GetTotalRxBytes();
        _lastNotifiedTotalLineCount = GetTotalLineCount();
        OnPropertyChanged(nameof(StatusRxBytesText));
        OnPropertyChanged(nameof(StatusRxBytesTotalText));
        OnPropertyChanged(nameof(FocusedLineCountText));
        OnPropertyChanged(nameof(TotalLineCountText));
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
        NotifySidebarActionButton();
    }

    private long GetTotalRxBytes()
    {
        long total = 0;
        for (var i = 0; i < Sessions.Count; i++) total += Sessions[i].StatusRxBytes;
        return total;
    }

    private int GetTotalLineCount()
    {
        var total = 0;
        for (var i = 0; i < Sessions.Count; i++) total += Sessions[i].LineCount;
        return total;
    }

    private void ScheduleGlassTheme()
    {
        if (_glassFramePending || Volatile.Read(ref _uiShutdownDone) != 0) return;
        if (_hostWindow is null)
        {
            ApplyAndNotifyTheme();
            return;
        }
        _glassFramePending = true;
        _hostWindow.RequestAnimationFrame(_ =>
        {
            if (_glassFramePending && Volatile.Read(ref _uiShutdownDone) == 0) ApplyAndNotifyTheme();
        });
    }

    private void ApplyAndNotifyTheme()
    {
        _glassFramePending = false;
        if (_isApplyingSettings) return;
        _settings = Appearance.ApplyTo(_settings);
        ThemeService.ApplyTheme(_settings, _hostWindow);
    }

    private void ApplyAndNotifyTerminalStyle()
    {
        if (_isApplyingSettings) return;
        _settings = Appearance.ApplyTo(_settings);
        ThemeService.NotifyThemeUpdated();
    }

    private void ApplyAndNotifyDisplayOptions()
    {
        if (_isApplyingSettings) return;
        _settings = Display.ApplyTo(_settings);
        ScheduleDeferredSettingsSave();
        ThemeService.NotifyThemeUpdated();
    }

    private void SaveSettingsQuietly() => TrySaveSettings(synchronous: !_hostWindowOpen || Volatile.Read(ref _uiShutdownDone) != 0);

    private void EnqueueBackgroundSettingsSave(AppSettings snapshot)
    {
        using (_bgSaveLock.EnterScope())
        {
            _pendingBgSaveSnapshot = snapshot;
            if (_bgSaveTask is not null && !_bgSaveTask.IsCompleted)
            {
                return;
            }

            _bgSaveTask = Task.Run(DrainBackgroundSettingsSaves);
        }
    }

    private void DrainBackgroundSettingsSaves()
    {
        while (true)
        {
            AppSettings? next;
            using (_bgSaveLock.EnterScope())
            {
                next = _pendingBgSaveSnapshot;
                _pendingBgSaveSnapshot = null;
                if (next is null)
                {
                    return;
                }
            }

            try
            {
                _services.ConfigStore.Save(next);
            }
            catch (Exception error)
            {
                if (Volatile.Read(ref _uiShutdownDone) == 0)
                {
                    var msg = (LocalizationService.IsChinese ? "保存失败：" : "Save failed: ") + error.Message;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (Volatile.Read(ref _uiShutdownDone) == 0) Appearance.SettingsStatusMessage = msg;
                    });
                }
            }
        }
    }

    private void WaitPendingBackgroundSave()
    {
        Task? pending;
        using (_bgSaveLock.EnterScope())
        {
            _pendingBgSaveSnapshot = null;
            pending = _bgSaveTask;
        }

        if (pending is not null && !pending.IsCompleted)
        {
            try { pending.Wait(TimeSpan.FromSeconds(2)); } catch { /* best-effort flush */ }
        }
    }

    private bool TrySaveSettings(bool synchronous = false)
    {
        if (_isApplyingSettings) return false;
        try
        {
            foreach (var session in Sessions) RememberPort(session);
            if (ActiveSession is { } activeSession) RememberPort(activeSession);
            else if (_idleDraft is not null) RememberPort(_idleDraft);
            var preserveWorkspace = _pendingImportedWorkspace || (_waitingForSavedPort && Sessions.Count == 0 && Waveforms.Count == 0);
            var defaults = preserveWorkspace ? null : ActiveSession ?? _idleDraft;
            var updated = Appearance.ApplyTo(_settings);
            updated = Display.ApplyTo(updated);
            var snapshot = updated with
            {
                LeftDrawerWidth = SidebarWidth,
                Workspace = preserveWorkspace ? _settings.Workspace : CapturePane(RootSplitNode),
                ActiveSessionId = preserveWorkspace ? _settings.ActiveSessionId : ActiveSession?.Id,
                PreferredPortKey = defaults?.SelectedPort?.DeviceIdentityKey ?? _settings.PreferredPortKey,
                RestoreWorkspace = RestoreWorkspace,
                SidebarWidthUser = _settings.SidebarWidthUser ?? false,
                IsLeftDrawerOpen = IsLeftDrawerOpen,
                TxPaneHeight = TxPaneHeight,
                PlotterHeight = PlotterHeight,
                IsTxPaneCollapsed = IsTxPaneCollapsed,
                IsTxPaneHidden = IsTxPaneHidden,
                WindowWidth = _savedWindowWidth,
                WindowHeight = _savedWindowHeight,
                IsWindowMaximized = _savedWindowMaximized,
                IsFocusMode = IsFocusMode,
                UseFloatingTabs = UseFloatingTabs,
                FloatingTabDock = DefaultFloatingTabDock,
                DefaultPortSettings = defaults?.BuildCurrentSettings() ?? _settings.DefaultPortSettings,
                DefaultFramingOptions = defaults?.BuildFramingOptions() ?? _settings.DefaultFramingOptions,
                Recording = defaults?.BuildRecordingOptions() ?? _settings.Recording,
                HighlightRulesEnabled = Highlights.RulesEnabled,
                HighlightRuleGroups = Highlights.ExportGroupModels(),
                HighlightRules = Highlights.ExportFlatModels(),
                QuickCommands = QuickCommandsPanel.ExportModels(),
                PlotExtractor = (ActiveWaveform?.Extractor ?? PlotExtractorPanel).BuildConfig(),
                ProtocolRules = [.. Protocols.Rules],
                AutoReplyRules = Protocols.ExportAutoReplyModels(),
                SendHistory = [.. SendHistory],
            };
            _settings = snapshot;

            if (synchronous)
            {
                WaitPendingBackgroundSave();
                _services.ConfigStore.Save(snapshot);
            }
            else
            {
                EnqueueBackgroundSettingsSave(snapshot);
            }

            return true;
        }
        catch (Exception error)
        {
            Appearance.SettingsStatusMessage = (LocalizationService.IsChinese ? "保存失败：" : "Save failed: ") + error.Message;
            return false;
        }
    }

    public void ShutdownUiOnMainThread()
    {
        if (Interlocked.Exchange(ref _uiShutdownDone, 1) != 0) return;

        _renderLoopRunning = false;
        _hostWindowOpen = false;
        StopUiRefreshTimer();
        _sidebarSettingsSaveTimer.Stop();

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

        if (_services.HotPlugMonitor is not null && _hotPlugDeviceChangedHandler is not null)
        {
            _services.HotPlugMonitor.DeviceChanged -= _hotPlugDeviceChangedHandler;
            _hotPlugDeviceChangedHandler = null;
        }

        _services.DialogService.AttachWindow(null);
        if (ActiveSession is { } active)
        {
            active.PropertyChanged -= OnActiveSessionPropertyChanged;
        }
        if (ActiveWaveform is { } activeWf)
        {
            activeWf.PropertyChanged -= OnActiveWaveformPropertyChanged;
        }

        // Persist final settings BEFORE disposing child ViewModels (Waveforms/Appearance/PlotExtractor)
        TrySaveSettings(synchronous: true);

        Volatile.Write(ref _waveformSnapshot, []);
        foreach (var wf in Waveforms.ToArray())
        {
            wf.Dispose();
        }
        Appearance.Dispose();
        QuickCommandsPanel.Dispose();
        PlotExtractorPanel.Dispose();
        _services.ToastService.Dispose();

        var snapshot = Sessions.ToArray();
        foreach (var s in snapshot)
        {
            s.FirstOpened -= OnFirstOpened;
            s.PortChanged -= OnPortChanged;
            s.SettingsModified -= OnSessionSettingsModified;
            s.PrepareForCloseOnUiThread();
        }

        if (_idleDraft is not null)
        {
            _idleDraft.FirstOpened -= OnFirstOpened;
            _idleDraft.PortChanged -= OnPortChanged;
            _idleDraft.SettingsModified -= OnSessionSettingsModified;
            _idleDraft.PrepareForCloseOnUiThread();
        }

        _sessionsToDispose = snapshot;
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _uiShutdownDone) == 0)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                ShutdownUiOnMainThread();
            }
            else if (Interlocked.Exchange(ref _uiShutdownDone, 1) == 0)
            {
                _renderLoopRunning = false;
                _hostWindowOpen = false;
                if (_services.HotPlugMonitor is not null && _hotPlugDeviceChangedHandler is not null)
                {
                    _services.HotPlugMonitor.DeviceChanged -= _hotPlugDeviceChangedHandler;
                    _hotPlugDeviceChangedHandler = null;
                }
                if (ActiveSession is { } active)
                {
                    active.PropertyChanged -= OnActiveSessionPropertyChanged;
                }
                if (ActiveWaveform is { } activeWf)
                {
                    activeWf.PropertyChanged -= OnActiveWaveformPropertyChanged;
                }

                TrySaveSettings(synchronous: true);

                Volatile.Write(ref _waveformSnapshot, []);
                foreach (var wf in Waveforms.ToArray())
                {
                    wf.Dispose();
                }
                QuickCommandsPanel.Dispose();
                PlotExtractorPanel.Dispose();
                _services.ToastService.Dispose();
                if (Avalonia.Application.Current is null)
                {
                    Appearance.Dispose();
                }
                else
                {
                    Dispatcher.UIThread.Post(Appearance.Dispose);
                }
            }
        }

        _services.HotPlugMonitor?.Dispose();

        var toDispose = _sessionsToDispose ?? Sessions.ToArray();
        foreach (var s in toDispose)
        {
            await s.DisposeAsync().ConfigureAwait(false);
        }

        if (_idleDraft is not null)
        {
            await _idleDraft.DisposeAsync().ConfigureAwait(false);
        }

        var inFlightDisposals = _pendingTabDisposals.Keys.ToArray();
        if (inFlightDisposals.Length > 0)
        {
            try
            {
                await Task.WhenAll(inFlightDisposals).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort wait for closing tabs on shutdown
            }
        }
    }
}
