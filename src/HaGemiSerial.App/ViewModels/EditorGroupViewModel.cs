using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.Core.Configuration;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Represents one VS Code editor pane (group) inside the recursive split tree, owning its own
/// tab strip and hosting peer workspace documents (serial sessions and independent waveform views).
/// </summary>
public sealed partial class EditorGroupViewModel : ViewModelBase
{
    private readonly Action<EditorGroupViewModel, WorkspaceDocumentViewModel> _onSelectTab;
    private readonly Action<EditorGroupViewModel> _onNewTab;
    private readonly Action<EditorGroupViewModel> _onNewWaveform;
    private readonly Action<EditorGroupViewModel, SplitDropDirection> _onSplitNewWaveform;
    private readonly Action<EditorGroupViewModel, WorkspaceDocumentViewModel> _onCloseTab;
    private readonly Action<EditorGroupViewModel, WorkspaceDocumentViewModel?, SplitDropDirection> _onSplitTab;
    private readonly Action<EditorGroupViewModel> _onMergeGroupAway;
    private readonly Action<EditorGroupViewModel, FloatingTabDockPosition>? _onFloatingTabDockChanged;
    private readonly Action<EditorGroupViewModel>? _onTitleBarHostingChanged;
    private readonly Func<SessionDocumentViewModel> _emptyToolbarSession;
    private bool _lastVisibleInTitleBar;

    public EditorGroupViewModel(
        string groupId,
        bool isSecondaryPane,
        Func<SessionDocumentViewModel> emptyToolbarSession,
        Action<EditorGroupViewModel, WorkspaceDocumentViewModel> onSelectTab,
        Action<EditorGroupViewModel> onNewTab,
        Action<EditorGroupViewModel> onNewWaveform,
        Action<EditorGroupViewModel, SplitDropDirection> onSplitNewWaveform,
        Action<EditorGroupViewModel, WorkspaceDocumentViewModel> onCloseTab,
        Action<EditorGroupViewModel, WorkspaceDocumentViewModel?, SplitDropDirection> onSplitTab,
        Action<EditorGroupViewModel> onMergeGroupAway,
        Action<EditorGroupViewModel, FloatingTabDockPosition>? onFloatingTabDockChanged = null,
        Action<EditorGroupViewModel>? onTitleBarHostingChanged = null)
    {
        GroupId = groupId;
        IsSecondaryPane = isSecondaryPane;
        _emptyToolbarSession = emptyToolbarSession;
        _onSelectTab = onSelectTab;
        _onNewTab = onNewTab;
        _onNewWaveform = onNewWaveform;
        _onSplitNewWaveform = onSplitNewWaveform;
        _onCloseTab = onCloseTab;
        _onSplitTab = onSplitTab;
        _onMergeGroupAway = onMergeGroupAway;
        _onFloatingTabDockChanged = onFloatingTabDockChanged;
        _onTitleBarHostingChanged = onTitleBarHostingChanged;
        Tabs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSingleTab));
            NotifyTabHostingState();
        };
    }

    public string GroupId { get; }
    public bool IsSecondaryPane { get; }

    public ObservableCollection<WorkspaceDocumentViewModel> Tabs { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTabBar)), NotifyPropertyChangedFor(nameof(CanMergePaneAway)), NotifyPropertyChangedFor(nameof(ShowFocusedPaneAccent)), NotifyPropertyChangedFor(nameof(IsHostedInWindowTitleBar)), NotifyPropertyChangedFor(nameof(IsVisibleInTitleBarTabs))]
    private bool _isSplitActive;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTabBar)), NotifyPropertyChangedFor(nameof(IsFloatingTabBar)), NotifyPropertyChangedFor(nameof(IsHostedInWindowTitleBar)), NotifyPropertyChangedFor(nameof(IsVisibleInTitleBarTabs))]
    private bool _isFocusMode;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFloatingTabBar)), NotifyPropertyChangedFor(nameof(ShowTabBar)), NotifyPropertyChangedFor(nameof(IsHostedInWindowTitleBar)), NotifyPropertyChangedFor(nameof(IsVisibleInTitleBarTabs))]
    private bool _useFloatingTabs = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTabBar))]
    [NotifyPropertyChangedFor(nameof(IsHostedInWindowTitleBar))]
    [NotifyPropertyChangedFor(nameof(IsVisibleInTitleBarTabs))]
    [NotifyPropertyChangedFor(nameof(IsFloatingDockLeft))]
    [NotifyPropertyChangedFor(nameof(IsFloatingDockCenter))]
    [NotifyPropertyChangedFor(nameof(IsFloatingDockRight))]
    [NotifyPropertyChangedFor(nameof(IsFloatingDockTop))]
    [NotifyPropertyChangedFor(nameof(IsFloatingDockBottom))]
    [NotifyPropertyChangedFor(nameof(IsDockAuto))]
    [NotifyPropertyChangedFor(nameof(IsDockTitleBar))]
    [NotifyPropertyChangedFor(nameof(IsDockTopLeft))]
    [NotifyPropertyChangedFor(nameof(IsDockTopCenter))]
    [NotifyPropertyChangedFor(nameof(IsDockTopRight))]
    [NotifyPropertyChangedFor(nameof(IsDockBottomLeft))]
    [NotifyPropertyChangedFor(nameof(IsDockBottomCenter))]
    [NotifyPropertyChangedFor(nameof(IsDockBottomRight))]
    private FloatingTabDockPosition _floatingTabDock = FloatingTabDockPosition.Auto;

    public bool IsFloatingTabBar => UseFloatingTabs && !IsFocusMode;
    public bool HasSingleTab => Tabs.Count == 1;
    public bool HasBuiltInPaneHeader =>
        IsActiveTabWaveform
        || (ActiveSessionTab?.ShowSplitChannels == true);

    /// <summary>
    /// True when this pane's tabs are hosted in the topmost Window Title Bar (Focus Mode, explicit TitleBar dock,
    /// or Smart Auto mode when no pane-local built-in header owns this pane).
    /// </summary>
    public bool IsHostedInWindowTitleBar
    {
        get
        {
            if (IsFocusMode) return true;
            if (!UseFloatingTabs) return false;
            if (FloatingTabDock == FloatingTabDockPosition.TitleBar) return true;
            if (FloatingTabDock == FloatingTabDockPosition.Auto)
            {
                if (HasBuiltInPaneHeader && (IsSplitActive || Tabs.Count <= 1))
                {
                    return false;
                }

                return true;
            }

            return false;
        }
    }

    public bool IsVisibleInTitleBarTabs => IsHostedInWindowTitleBar && Tabs.Count > 0;
    public bool IsFloatingDockLeft => FloatingTabDock is FloatingTabDockPosition.TopLeft or FloatingTabDockPosition.BottomLeft;
    public bool IsFloatingDockCenter => FloatingTabDock is FloatingTabDockPosition.TopCenter or FloatingTabDockPosition.BottomCenter;
    public bool IsFloatingDockRight => FloatingTabDock is FloatingTabDockPosition.Auto or FloatingTabDockPosition.TopRight or FloatingTabDockPosition.BottomRight;
    public bool IsFloatingDockTop => FloatingTabDock is FloatingTabDockPosition.Auto or FloatingTabDockPosition.TopLeft or FloatingTabDockPosition.TopCenter or FloatingTabDockPosition.TopRight;
    public bool IsFloatingDockBottom => FloatingTabDock is FloatingTabDockPosition.BottomLeft or FloatingTabDockPosition.BottomCenter or FloatingTabDockPosition.BottomRight;
    public bool IsDockAuto => FloatingTabDock == FloatingTabDockPosition.Auto;
    public bool IsDockTitleBar => FloatingTabDock == FloatingTabDockPosition.TitleBar;
    public bool IsDockTopLeft => FloatingTabDock == FloatingTabDockPosition.TopLeft;
    public bool IsDockTopCenter => FloatingTabDock == FloatingTabDockPosition.TopCenter;
    public bool IsDockTopRight => FloatingTabDock == FloatingTabDockPosition.TopRight;
    public bool IsDockBottomLeft => FloatingTabDock == FloatingTabDockPosition.BottomLeft;
    public bool IsDockBottomCenter => FloatingTabDock == FloatingTabDockPosition.BottomCenter;
    public bool IsDockBottomRight => FloatingTabDock == FloatingTabDockPosition.BottomRight;

    partial void OnIsSplitActiveChanged(bool value) => NotifyTitleBarHostingIfChanged();
    partial void OnIsFocusModeChanged(bool value) => NotifyTitleBarHostingIfChanged();
    partial void OnUseFloatingTabsChanged(bool value) => NotifyTitleBarHostingIfChanged();
    partial void OnFloatingTabDockChanged(FloatingTabDockPosition value) => NotifyTitleBarHostingIfChanged();

    private void NotifyTabHostingState()
    {
        OnPropertyChanged(nameof(HasBuiltInPaneHeader));
        OnPropertyChanged(nameof(IsHostedInWindowTitleBar));
        OnPropertyChanged(nameof(IsVisibleInTitleBarTabs));
        OnPropertyChanged(nameof(ShowTabBar));
        NotifyTitleBarHostingIfChanged();
    }

    private void NotifyTitleBarHostingIfChanged()
    {
        var visible = IsVisibleInTitleBarTabs;
        if (visible != _lastVisibleInTitleBar)
        {
            _lastVisibleInTitleBar = visible;
            _onTitleBarHostingChanged?.Invoke(this);
        }
    }

    public void ApplyFloatingTabDockSilently(FloatingTabDockPosition dock)
    {
        if (Enum.IsDefined(dock))
        {
            FloatingTabDock = dock;
        }
    }

    [ObservableProperty]
    private bool _showTitleBarGroupSeparator;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowFocusedPaneAccent))]
    private bool _isFocusedGroup;

    /// <summary>
    /// Subtle active-pane accent cue when multiple panes are open (just like VS Code's active editor group).
    /// </summary>
    public bool ShowFocusedPaneAccent => IsSplitActive && IsFocusedGroup;

    /// <summary>
    /// Hide the in-pane tab strip when hosted in the Window Title Bar (Focus Mode, TitleBar dock, or Smart Auto)
    /// and in single-pane single-terminal mode so the RX terminal stretches unobstructed.
    /// Keep drafts, waveforms, and split-channel panes closable even when they are the only document.
    /// </summary>
    public bool ShowTabBar => !IsHostedInWindowTitleBar && (IsSplitActive || Tabs.Count > 1 || IsActiveTabDraft || IsActiveTabWaveform || HasBuiltInPaneHeader);

    /// <summary>
    /// Any pane in a multi-pane split layout can be collapsed/merged into its neighbor.
    /// </summary>
    public bool CanMergePaneAway => IsSplitActive;

    public SessionDocumentViewModel ToolbarSession => ActiveSessionTab ?? _emptyToolbarSession();

    public SessionDocumentViewModel? ActiveSessionTab => ActiveTab as SessionDocumentViewModel;
    public WaveformDocumentViewModel? ActiveWaveformTab => ActiveTab as WaveformDocumentViewModel;
    public bool IsActiveTabSession => ActiveTab is SessionDocumentViewModel;
    public bool IsActiveTabDraft => ActiveTab is SessionDocumentViewModel { IsDraft: true };
    public bool IsActiveTabTerminal => ActiveTab is SessionDocumentViewModel { HasTerminal: true };
    public bool IsActiveTabWaveform => ActiveTab is WaveformDocumentViewModel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTabBar))]
    [NotifyPropertyChangedFor(nameof(HasBuiltInPaneHeader))]
    [NotifyPropertyChangedFor(nameof(IsHostedInWindowTitleBar))]
    [NotifyPropertyChangedFor(nameof(IsVisibleInTitleBarTabs))]
    [NotifyPropertyChangedFor(nameof(ToolbarSession))]
    [NotifyPropertyChangedFor(nameof(ActiveSessionTab))]
    [NotifyPropertyChangedFor(nameof(ActiveWaveformTab))]
    [NotifyPropertyChangedFor(nameof(IsActiveTabSession))]
    [NotifyPropertyChangedFor(nameof(IsActiveTabDraft))]
    [NotifyPropertyChangedFor(nameof(IsActiveTabTerminal))]
    [NotifyPropertyChangedFor(nameof(IsActiveTabWaveform))]
    private WorkspaceDocumentViewModel? _activeTab;

    partial void OnActiveTabChanged(WorkspaceDocumentViewModel? oldValue, WorkspaceDocumentViewModel? newValue)
    {
        if (oldValue is SessionDocumentViewModel oldSession)
        {
            oldSession.PropertyChanged -= OnActiveSessionTabPropertyChanged;
        }

        if (oldValue is not null)
        {
            oldValue.IsActiveTab = false;
        }

        if (newValue is not null)
        {
            newValue.IsActiveTab = true;
        }

        if (newValue is SessionDocumentViewModel newSession)
        {
            newSession.PropertyChanged += OnActiveSessionTabPropertyChanged;
        }

        NotifyTitleBarHostingIfChanged();
    }

    private void OnActiveSessionTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionDocumentViewModel.IsDraft)
            or nameof(SessionDocumentViewModel.HasTerminal)
            or nameof(SessionDocumentViewModel.ShowSplitChannels))
        {
            OnPropertyChanged(nameof(IsActiveTabDraft));
            OnPropertyChanged(nameof(IsActiveTabTerminal));
            NotifyTabHostingState();
        }
    }

    [RelayCommand]
    public void SelectTab(WorkspaceDocumentViewModel? tab)
    {
        if (tab is null)
        {
            return;
        }

        ActiveTab = tab;
        _onSelectTab(this, tab);
    }

    [RelayCommand]
    public void AddTab() => _onNewTab(this);

    [RelayCommand]
    public void AddWaveformTab() => _onNewWaveform(this);

    [RelayCommand]
    public void SplitNewWaveformRight() => _onSplitNewWaveform(this, SplitDropDirection.Right);

    [RelayCommand]
    public void SplitNewWaveformDown() => _onSplitNewWaveform(this, SplitDropDirection.Bottom);

    [RelayCommand]
    public void CloseTab(WorkspaceDocumentViewModel? tab)
    {
        if (tab is not null)
        {
            _onCloseTab(this, tab);
        }
    }

    [RelayCommand]
    public void SplitTabRight(WorkspaceDocumentViewModel? tab) =>
        _onSplitTab(this, tab, SplitDropDirection.Right);

    [RelayCommand]
    public void SplitTabDown(WorkspaceDocumentViewModel? tab) =>
        _onSplitTab(this, tab, SplitDropDirection.Bottom);

    [RelayCommand]
    public void SplitActiveTabRight() =>
        _onSplitTab(this, null, SplitDropDirection.Right);

    [RelayCommand]
    public void SplitActiveTabDown() =>
        _onSplitTab(this, null, SplitDropDirection.Bottom);

    [RelayCommand]
    public void MergePaneAway() => _onMergeGroupAway(this);

    [RelayCommand]
    public void SetFloatingTabDock(FloatingTabDockPosition dock)
    {
        if (!Enum.IsDefined(dock))
        {
            return;
        }

        FloatingTabDock = dock;
        _onFloatingTabDockChanged?.Invoke(this, dock);
    }

    [RelayCommand]
    public void CycleFloatingTabDock()
    {
        var next = FloatingTabDock switch
        {
            FloatingTabDockPosition.Auto => FloatingTabDockPosition.TitleBar,
            FloatingTabDockPosition.TitleBar => FloatingTabDockPosition.TopRight,
            FloatingTabDockPosition.TopRight => FloatingTabDockPosition.BottomRight,
            FloatingTabDockPosition.BottomRight => FloatingTabDockPosition.BottomCenter,
            FloatingTabDockPosition.BottomCenter => FloatingTabDockPosition.BottomLeft,
            FloatingTabDockPosition.BottomLeft => FloatingTabDockPosition.TopLeft,
            FloatingTabDockPosition.TopLeft => FloatingTabDockPosition.TopCenter,
            _ => FloatingTabDockPosition.Auto,
        };
        SetFloatingTabDock(next);
    }
}
