using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace HaGemiSerial.App.ViewModels;

/// <summary>
/// Represents one FeiyuSerial / VS Code editor pane (group) owning its own tab strip,
/// active session, RX viewport, Find bar, and collapsible TX send card.
/// </summary>
public sealed partial class EditorGroupViewModel : ViewModelBase
{
    private readonly Action<EditorGroupViewModel, SessionDocumentViewModel> _onSelectTab;
    private readonly Action<EditorGroupViewModel> _onNewTab;
    private readonly Action<EditorGroupViewModel, SessionDocumentViewModel> _onCloseTab;
    private readonly Action<EditorGroupViewModel, SessionDocumentViewModel> _onSplitTabRight;
    private readonly Action<EditorGroupViewModel> _onMergeGroupAway;
    private readonly Func<SessionDocumentViewModel> _emptyToolbarSession;

    public EditorGroupViewModel(
        string groupId,
        bool isSecondaryPane,
        Func<SessionDocumentViewModel> emptyToolbarSession,
        Action<EditorGroupViewModel, SessionDocumentViewModel> onSelectTab,
        Action<EditorGroupViewModel> onNewTab,
        Action<EditorGroupViewModel, SessionDocumentViewModel> onCloseTab,
        Action<EditorGroupViewModel, SessionDocumentViewModel> onSplitTabRight,
        Action<EditorGroupViewModel> onMergeGroupAway)
    {
        GroupId = groupId;
        IsSecondaryPane = isSecondaryPane;
        _emptyToolbarSession = emptyToolbarSession;
        _onSelectTab = onSelectTab;
        _onNewTab = onNewTab;
        _onCloseTab = onCloseTab;
        _onSplitTabRight = onSplitTabRight;
        _onMergeGroupAway = onMergeGroupAway;
        Tabs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowTabBar));
    }

    public string GroupId { get; }
    public bool IsSecondaryPane { get; }

    public ObservableCollection<SessionDocumentViewModel> Tabs { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowTabBar))]
    private bool _isSplitActive;

    /// <summary>
    /// Hide the tab strip in single-pane single-tab mode so the RX terminal stretches right under the title bar.
    /// Automatically appears when 2+ tabs exist or split-pane mode is active.
    /// </summary>
    public bool ShowTabBar => IsSecondaryPane || IsSplitActive || Tabs.Count > 1;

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
    public void SplitTabRight(SessionDocumentViewModel? tab)
    {
        if (tab is not null)
        {
            _onSplitTabRight(this, tab);
        }
    }

    [RelayCommand]
    public void MergePaneAway() => _onMergeGroupAway(this);
}
