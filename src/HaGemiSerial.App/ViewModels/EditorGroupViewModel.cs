using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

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
    private readonly Func<SessionDocumentViewModel> _emptyToolbarSession;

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
        Action<EditorGroupViewModel> onMergeGroupAway)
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
        Tabs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShowTabBar));
            OnPropertyChanged(nameof(HasSingleTab));
        };
    }

    public string GroupId { get; }
    public bool IsSecondaryPane { get; }

    public ObservableCollection<WorkspaceDocumentViewModel> Tabs { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTabBar)), NotifyPropertyChangedFor(nameof(CanMergePaneAway)), NotifyPropertyChangedFor(nameof(ShowFocusedPaneAccent))]
    private bool _isSplitActive;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTabBar)), NotifyPropertyChangedFor(nameof(IsFloatingTabBar))]
    private bool _isFocusMode;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFloatingTabBar))]
    private bool _useFloatingTabs = true;

    public bool IsFloatingTabBar => UseFloatingTabs && !IsFocusMode;
    public bool HasSingleTab => Tabs.Count == 1;

    [ObservableProperty]
    private bool _showTitleBarGroupSeparator;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowFocusedPaneAccent))]
    private bool _isFocusedGroup;

    /// <summary>
    /// Subtle active-pane accent cue when multiple panes are open (just like VS Code's active editor group).
    /// </summary>
    public bool ShowFocusedPaneAccent => IsSplitActive && IsFocusedGroup;

    /// <summary>
    /// Hide the pane tab strip in focus mode (tabs move into the title bar to maximize RX space)
    /// and in single-pane single-tab mode so the RX terminal stretches right under the title bar.
    /// Keep drafts and waveforms closable even when they are the only document in normal mode.
    /// </summary>
    public bool ShowTabBar => !IsFocusMode && (IsSplitActive || Tabs.Count > 1 || IsActiveTabDraft || IsActiveTabWaveform);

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
    }

    private void OnActiveSessionTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionDocumentViewModel.IsDraft) or nameof(SessionDocumentViewModel.HasTerminal))
        {
            OnPropertyChanged(nameof(ShowTabBar));
            OnPropertyChanged(nameof(IsActiveTabDraft));
            OnPropertyChanged(nameof(IsActiveTabTerminal));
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
}
