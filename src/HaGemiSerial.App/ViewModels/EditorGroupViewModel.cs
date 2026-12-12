using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Represents one VS Code editor pane (group) inside the recursive split tree, owning its own
/// tab strip, active session, RX viewport, Find bar, and bottom-docked TX send card.
/// </summary>
public sealed partial class EditorGroupViewModel : ViewModelBase
{
    private readonly Action<EditorGroupViewModel, SessionDocumentViewModel> _onSelectTab;
    private readonly Action<EditorGroupViewModel> _onNewTab;
    private readonly Action<EditorGroupViewModel, SessionDocumentViewModel> _onCloseTab;
    private readonly Action<EditorGroupViewModel, SessionDocumentViewModel?, SplitDropDirection> _onSplitTab;
    private readonly Action<EditorGroupViewModel> _onMergeGroupAway;
    private readonly Func<SessionDocumentViewModel> _emptyToolbarSession;

    public EditorGroupViewModel(
        string groupId,
        bool isSecondaryPane,
        Func<SessionDocumentViewModel> emptyToolbarSession,
        Action<EditorGroupViewModel, SessionDocumentViewModel> onSelectTab,
        Action<EditorGroupViewModel> onNewTab,
        Action<EditorGroupViewModel, SessionDocumentViewModel> onCloseTab,
        Action<EditorGroupViewModel, SessionDocumentViewModel?, SplitDropDirection> onSplitTab,
        Action<EditorGroupViewModel> onMergeGroupAway)
    {
        GroupId = groupId;
        IsSecondaryPane = isSecondaryPane;
        _emptyToolbarSession = emptyToolbarSession;
        _onSelectTab = onSelectTab;
        _onNewTab = onNewTab;
        _onCloseTab = onCloseTab;
        _onSplitTab = onSplitTab;
        _onMergeGroupAway = onMergeGroupAway;
        Tabs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowTabBar));
    }

    public string GroupId { get; }
    public bool IsSecondaryPane { get; }

    public ObservableCollection<SessionDocumentViewModel> Tabs { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTabBar)), NotifyPropertyChangedFor(nameof(CanMergePaneAway)), NotifyPropertyChangedFor(nameof(ShowFocusedPaneAccent))]
    private bool _isSplitActive;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowFocusedPaneAccent))]
    private bool _isFocusedGroup;

    /// <summary>
    /// Subtle active-pane accent cue when multiple panes are open (just like VS Code's active editor group).
    /// </summary>
    public bool ShowFocusedPaneAccent => IsSplitActive && IsFocusedGroup;

    /// <summary>
    /// Hide the tab strip in single-pane single-tab mode so the RX terminal stretches right under the title bar.
    /// Automatically appears when 2+ tabs exist or multi-pane split mode is active.
    /// </summary>
    public bool ShowTabBar => IsSplitActive || Tabs.Count > 1;

    /// <summary>
    /// Any pane in a multi-pane split layout can be collapsed/merged into its neighbor.
    /// </summary>
    public bool CanMergePaneAway => IsSplitActive;

    public SessionDocumentViewModel ToolbarSession => ActiveTab ?? _emptyToolbarSession();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ToolbarSession))]
    private SessionDocumentViewModel? _activeTab;

    partial void OnActiveTabChanged(SessionDocumentViewModel? oldValue, SessionDocumentViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsActiveTab = false;
        }

        if (newValue is not null)
        {
            newValue.IsActiveTab = true;
        }
    }

    [RelayCommand]
    public void SelectTab(SessionDocumentViewModel? tab)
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
    public void CloseTab(SessionDocumentViewModel? tab)
    {
        if (tab is not null)
        {
            _onCloseTab(this, tab);
        }
    }

    [RelayCommand]
    public void SplitTabRight(SessionDocumentViewModel? tab) =>
        _onSplitTab(this, tab, SplitDropDirection.Right);

    [RelayCommand]
    public void SplitTabDown(SessionDocumentViewModel? tab) =>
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
