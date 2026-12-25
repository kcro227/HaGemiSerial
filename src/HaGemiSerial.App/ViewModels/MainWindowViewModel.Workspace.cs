using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;

namespace HaGemiSerial.App.ViewModels;

public enum SplitDropDirection
{
    None,
    Left,
    Right,
    Top,
    Bottom,
    Center,
}

/// <summary>
/// Workspace, multi-pane split/merge, tab routing, and sidebar port selection logic for <see cref="MainWindowViewModel"/>.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private bool _syncingSidebarPort;
    [ObservableProperty] private SerialPortInfo? _sidebarSelectedPort;
    [ObservableProperty] private string _sidebarPortAliasInput = string.Empty;

    // A duplicate draft must never mask an open port or divert another draft's edits.
    private SessionDocumentViewModel? FindSidebarTarget(string portName)
    {
        bool Matches(SessionDocumentViewModel session) =>
            string.Equals(session.SelectedPort?.PortName, portName, StringComparison.OrdinalIgnoreCase);
        return Sessions.FirstOrDefault(s => Matches(s) && (s.IsConnected || s.ConnectionState == SessionConnectionState.Reconnecting))
            ?? (ActiveSession is { } current && Matches(current) ? current : Sessions.FirstOrDefault(Matches));
    }

    [RelayCommand]
    private void PreparePort(SerialPortInfo? port)
    {
        if (port is null || !AvailablePorts.Contains(port)) return;
        if (FindSidebarTarget(port.PortName) is { } existing)
        {
            ActivateSession(existing);
            return;
        }

        SidebarSelectedPort = port;
        AddNewSession();
    }

    public string SidebarOpenCloseButtonLabel
    {
        get
        {
            var picked = SidebarSelectedPort?.PortName;
            if (!string.IsNullOrWhiteSpace(picked))
            {
                var existing = FindSidebarTarget(picked);
                if (existing is not null && (existing.IsConnected || existing.ConnectionState == SessionConnectionState.Reconnecting))
                {
                    if (existing == ActiveSession)
                    {
                        return existing.OpenCloseButtonLabel;
                    }

                    return LocalizationService.IsChinese ? $"切到 {picked}" : $"Focus {picked}";
                }

                return LocalizationService.IsChinese ? "打开串口" : "Open Port";
            }

            return SidebarSession.OpenCloseButtonLabel;
        }
    }

    public bool IsSidebarCloseAction
    {
        get
        {
            var picked = SidebarSelectedPort?.PortName;
            if (!string.IsNullOrWhiteSpace(picked))
            {
                var existing = FindSidebarTarget(picked);
                return existing is not null
                    && (existing.IsConnected || existing.ConnectionState == SessionConnectionState.Reconnecting)
                    && existing == ActiveSession;
            }

            return SidebarSession.IsConnected || SidebarSession.ConnectionState == SessionConnectionState.Reconnecting;
        }
    }

    public bool IsSidebarSwitchAction
    {
        get
        {
            var picked = SidebarSelectedPort?.PortName;
            if (!string.IsNullOrWhiteSpace(picked))
            {
                var existing = FindSidebarTarget(picked);
                return existing is not null
                    && (existing.IsConnected || existing.ConnectionState == SessionConnectionState.Reconnecting)
                    && existing != ActiveSession;
            }

            return false;
        }
    }

    public string SidebarPortDetailsText => SessionDocumentViewModel.FormatPortDetails(SidebarSelectedPort ?? SidebarSession.SelectedPort);

    private void NotifySidebarActionButton()
    {
        OnPropertyChanged(nameof(SidebarOpenCloseButtonLabel));
        OnPropertyChanged(nameof(IsSidebarCloseAction));
        OnPropertyChanged(nameof(IsSidebarSwitchAction));
    }

    partial void OnSidebarSelectedPortChanged(SerialPortInfo? value)
    {
        SidebarPortAliasInput = value?.Alias ?? string.Empty;
        if (!_syncingSidebarPort && value is not null)
        {
            if (!SidebarSession.IsConnected && SidebarSession.ConnectionState != SessionConnectionState.Reconnecting)
            {
                SidebarSession.SelectedPort = value;
            }
        }

        NotifySidebarActionButton();
        OnPropertyChanged(nameof(SidebarPortDetailsText));
    }

    private SerialPortInfo? FindPreferredStartupPort()
    {
        if (_settings.PreferredPortKey is { Length: > 0 } key)
        {
            var device = AvailablePorts.FirstOrDefault(port => string.Equals(port.DeviceIdentityKey, key, StringComparison.OrdinalIgnoreCase));
            if (device is not null) return device;
        }
        var savedName = _settings.DefaultPortSettings.PortName;
        if (!string.IsNullOrWhiteSpace(savedName))
        {
            var exact = AvailablePorts.FirstOrDefault(p =>
                string.Equals(p.PortName, savedName, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return AvailablePorts.FirstOrDefault(p => !p.IsMock)
            ?? AvailablePorts.FirstOrDefault();
    }

    public async Task<bool> TryAutoOpenStartupPortAsync()
    {
        if (Volatile.Read(ref _uiShutdownDone) != 0 || _pendingImportedWorkspace) return false;
        if (RestoreWorkspace && _settings.Workspace is { Tabs.Length: > 0 } or { Children.Length: > 0 })
        {
            var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var session in Sessions.ToArray())
            {
                if (Volatile.Read(ref _uiShutdownDone) != 0) break;
                if (!Sessions.Contains(session) || !session.IsDraft || !session.AutoOpenOnStartup ||
                    session.SelectedPort is not { } port || !AvailablePorts.Contains(port) || !attempted.Add(port.PortName)) continue;
                await session.ToggleConnectionCommand.ExecuteAsync(null);
                EmitConnectionToast(session, false);
            }
            return Sessions.Any(session => session.IsConnected);
        }
        if (!_settings.DefaultPortSettings.AutoOpenOnStartup
            || Sessions.Any(s => s.IsConnected))
        {
            return false;
        }

        var savedName = _settings.DefaultPortSettings.PortName;
        SerialPortInfo? target;
        if (!string.IsNullOrWhiteSpace(savedName))
        {
            target = AvailablePorts.FirstOrDefault(port => _settings.PreferredPortKey is { Length: > 0 } key
                ? string.Equals(port.DeviceIdentityKey, key, StringComparison.OrdinalIgnoreCase)
                : string.Equals(port.PortName, savedName, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                ShowToast($"启动自动连接：未检测到串口 {savedName}", ToastKind.Warn);
                return false;
            }
        }
        else return false;

        SidebarSelectedPort = target;
        SidebarSession.SelectedPort = target;
        await SidebarToggleConnectionAsync();
        return ActiveSession?.IsConnected == true;
    }

    private void SyncSidebarSelectedPortFromActive()
    {
        _syncingSidebarPort = true;
        try
        {
            var target = ActiveSession is { RestoredPortKey: not null } restored ? restored.SelectedPort
                : (ActiveSession ?? _idleDraft)?.SelectedPort ?? FindPreferredStartupPort();
            SidebarSelectedPort = target;
        }
        finally
        {
            _syncingSidebarPort = false;
        }

        NotifySidebarActionButton();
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
        RefreshWaveformDataSources();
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

    [RelayCommand]
    public async Task SidebarToggleConnectionAsync()
    {
        var picked = SidebarSelectedPort ?? SidebarSession.SelectedPort;
        if (picked is null) return;

        var existing = FindSidebarTarget(picked.PortName);

        if (existing is not null)
        {
            var wasConnected = existing.IsConnected;
            if (existing == ActiveSession)
            {
                await existing.ToggleConnectionCommand.ExecuteAsync(null);
            }
            else
            {
                ActivateSession(existing);
                if (!existing.IsConnected && existing.ConnectionState != SessionConnectionState.Reconnecting)
                {
                    await existing.ToggleConnectionCommand.ExecuteAsync(null);
                }
            }

            EmitConnectionToast(existing, wasConnected);
            NotifySidebarActionButton();
            return;
        }

        if (SidebarSession.IsConnected || SidebarSession.ConnectionState == SessionConnectionState.Reconnecting)
        {
            var newDoc = CreateDraft(picked, settingsSource: SidebarSession);
            AddToGroup(newDoc, _focusedGroup);
            await newDoc.ToggleConnectionCommand.ExecuteAsync(null);
            EmitConnectionToast(newDoc, wasConnected: false);
            NotifySidebarActionButton();
            return;
        }

        var targetSession = SidebarSession;
        var prevConnected = targetSession.IsConnected;
        targetSession.SelectedPort = picked;
        await targetSession.ToggleConnectionCommand.ExecuteAsync(null);
        EmitConnectionToast(targetSession, prevConnected);
        NotifySidebarActionButton();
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

    [RelayCommand]
    public void RefreshAvailablePorts()
    {
        var physical = _services.DeviceEnumerator.EnumeratePorts();
        var drafts = Sessions.ToList();
        if (_idleDraft is not null) drafts.Add(_idleDraft);
        var previousSelections = drafts.Select(doc => (doc, port: doc.SelectedPort)).ToArray();
        var updated = physical.ToList();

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
        var fallbackPort = updated.FirstOrDefault(p => !p.IsMock) ?? updated.FirstOrDefault();
        foreach (var (doc, port) in previousSelections)
        {
            if (doc.IsDraft && doc.RestoredPortKey is { } key)
            {
                doc.SelectedPort = updated.FirstOrDefault(item => string.Equals(item.DeviceIdentityKey, key, StringComparison.OrdinalIgnoreCase));
                continue;
            }
            var match = updated.FirstOrDefault(p => string.Equals(p.PortName, port?.PortName, StringComparison.OrdinalIgnoreCase));
            doc.SelectedPort = match ?? (doc.IsDraft ? fallbackPort : port);
        }

        _syncingSidebarPort = true;
        try
        {
            var prevSidebarPort = SidebarSelectedPort;
            var sidebarMatch = prevSidebarPort is not null
                ? updated.FirstOrDefault(p => string.Equals(p.PortName, prevSidebarPort.PortName, StringComparison.OrdinalIgnoreCase))
                : null;
            SidebarSelectedPort = ActiveSession is { IsDraft: true, RestoredPortKey: not null } restored
                ? restored.SelectedPort : sidebarMatch ?? fallbackPort;
        }
        finally
        {
            _syncingSidebarPort = false;
        }

        OnPropertyChanged(nameof(PhysicalPortCount));
    }

    private const int MaxSplitPanes = 8;

    private EditorGroupViewModel CreateEditorGroup(bool isSecondaryPane, string? groupIdOverride = null)
    {
        var id = groupIdOverride ?? $"g{++_nextGroupSeq}";
        return new EditorGroupViewModel(
            id,
            isSecondaryPane,
            () => IdleDraft,
            OnGroupSelectTab,
            OnGroupAddTab,
            OnGroupAddWaveform,
            OnGroupSplitNewWaveform,
            OnGroupCloseTab,
            OnGroupSplitTab,
            MergeGroupAway,
            OnGroupFloatingTabDockChanged,
            OnGroupTitleBarHostingChanged)
        {
            IsFocusMode = IsFocusMode,
            UseFloatingTabs = UseFloatingTabs,
            FloatingTabDock = DefaultFloatingTabDock,
        };
    }

    private void SyncSplitTreeState(bool notifyLayoutChanged = true)
    {
        var leaves = new List<EditorGroupViewModel>(8);
        RootSplitNode.CollectLeaves(leaves);

        EditorGroups.Clear();
        for (var i = 0; i < leaves.Count; i++)
        {
            EditorGroups.Add(leaves[i]);
        }

        if (!leaves.Contains(_focusedGroup) && leaves.Count > 0)
        {
            _focusedGroup = leaves[0];
        }

        var split = leaves.Count > 1;
        for (var i = 0; i < leaves.Count; i++)
        {
            leaves[i].IsSplitActive = split;
            leaves[i].IsFocusedGroup = ReferenceEquals(leaves[i], _focusedGroup);
            leaves[i].IsFocusMode = IsFocusMode;
            leaves[i].UseFloatingTabs = UseFloatingTabs;
        }

        IsSplitActive = split;
        IsVerticalSplit = RootSplitNode is WorkspaceSplitGroupNode { IsVertical: true };
        OnPropertyChanged(nameof(PrimaryGroup));
        OnPropertyChanged(nameof(SecondaryGroup));
        OnPropertyChanged(nameof(PaneCount));
        OnPropertyChanged(nameof(FocusedActiveTab));
        SyncTitleBarTabGroups();

        if (notifyLayoutChanged)
        {
            SplitLayoutChanged?.Invoke(this, EventArgs.Empty);
            ScheduleDeferredSettingsSave();
        }
    }

    private void SyncFocusedGroupFlags()
    {
        for (var i = 0; i < EditorGroups.Count; i++)
        {
            EditorGroups[i].IsFocusedGroup = ReferenceEquals(EditorGroups[i], _focusedGroup);
        }

        OnPropertyChanged(nameof(FocusedActiveTab));
        OnPropertyChanged(nameof(FloatingTabDockIndex));
        OnPropertyChanged(nameof(ShowSplitFocusChip));
    }

    private SerialPortInfo? PickNextAvailablePort()
    {
        var usedPorts = new HashSet<string>(
            Sessions.Where(s => s.SelectedPort is not null).Select(s => s.SelectedPort!.PortName),
            StringComparer.OrdinalIgnoreCase);
        return AvailablePorts.FirstOrDefault(p => !usedPorts.Contains(p.PortName))
            ?? AvailablePorts.FirstOrDefault();
    }

    internal EditorGroupViewModel? FindGroupForTab(WorkspaceDocumentViewModel tab) => FindGroupContaining(tab);

    public void SelectWorkspaceTab(WorkspaceDocumentViewModel? tab)
    {
        if (tab is null) return;
        var owner = FindGroupContaining(tab);
        if (owner is not null)
        {
            owner.SelectTab(tab);
        }
        else if (tab is SessionDocumentViewModel session)
        {
            ActivateSession(session);
        }
        else if (tab is WaveformDocumentViewModel waveform)
        {
            ActivateWaveform(waveform);
        }
    }

    public void CloseWorkspaceTab(WorkspaceDocumentViewModel? tab)
    {
        if (tab is null) return;
        var owner = FindGroupContaining(tab);
        if (owner is not null)
        {
            owner.CloseTab(tab);
        }
        else if (tab is SessionDocumentViewModel session)
        {
            OnCloseSessionRequested(session);
        }
        else if (tab is WaveformDocumentViewModel waveform)
        {
            OnCloseWaveformRequested(waveform);
        }
    }

    public void SplitWorkspaceTab(WorkspaceDocumentViewModel? tab, SplitDropDirection direction)
    {
        if (tab is null || direction == SplitDropDirection.None) return;
        SplitOrMoveTabByDirection(tab, direction);
    }

    public void MergeWorkspaceTabPaneAway(WorkspaceDocumentViewModel? tab)
    {
        if (tab is null) return;
        if (FindGroupContaining(tab) is { } owner)
        {
            MergeGroupAway(owner);
        }
    }

    private EditorGroupViewModel? FindGroupContaining(WorkspaceDocumentViewModel tab)
    {
        for (var i = 0; i < EditorGroups.Count; i++)
        {
            if (EditorGroups[i].Tabs.Contains(tab))
            {
                return EditorGroups[i];
            }
        }

        return null;
    }

    private static WorkspaceSplitNode InsertSiblingInTree(
        WorkspaceSplitNode node,
        EditorGroupViewModel target,
        WorkspaceLeafNode newLeaf,
        bool isVertical,
        bool placeBefore)
    {
        if (node is WorkspaceLeafNode leaf)
        {
            if (!ReferenceEquals(leaf.Group, target)) return node;
            return new WorkspaceSplitGroupNode(
                isVertical,
                placeBefore ? [newLeaf, leaf] : [leaf, newLeaf]);
        }

        if (node is WorkspaceSplitGroupNode group)
        {
            // Same-orientation split: insert sibling directly and equalize to 1/N (e.g. 33% | 33% | 33%)
            if (group.IsVertical == isVertical)
            {
                for (var i = 0; i < group.Children.Count; i++)
                {
                    if (group.Children[i] is WorkspaceLeafNode directLeaf && ReferenceEquals(directLeaf.Group, target))
                    {
                        var insertAt = placeBefore ? i : i + 1;
                        group.Children.Insert(insertAt, newLeaf);
                        group.EqualizeWeights();
                        return group;
                    }
                }
            }

            for (var i = 0; i < group.Children.Count; i++)
            {
                if (group.Children[i].ContainsGroup(target))
                {
                    group.Children[i] = InsertSiblingInTree(group.Children[i], target, newLeaf, isVertical, placeBefore);
                    break;
                }
            }
        }

        return node;
    }

    private static WorkspaceSplitNode? RemoveLeafFromTree(WorkspaceSplitNode node, EditorGroupViewModel target)
    {
        if (node is WorkspaceLeafNode leaf)
        {
            return ReferenceEquals(leaf.Group, target) ? null : node;
        }

        if (node is WorkspaceSplitGroupNode group)
        {
            for (var i = 0; i < group.Children.Count; i++)
            {
                if (!group.Children[i].ContainsGroup(target)) continue;

                var nextChild = RemoveLeafFromTree(group.Children[i], target);
                if (nextChild is null)
                {
                    group.Children.RemoveAt(i);
                    if (i < group.Weights.Count) group.Weights.RemoveAt(i);
                    group.NormalizeWeights();
                }
                else if (nextChild is WorkspaceSplitGroupNode nested && nested.IsVertical == group.IsVertical)
                {
                    // Flatten redundant nested same-orientation groups
                    var parentWeight = i < group.Weights.Count ? group.Weights[i] : 1.0 / group.Children.Count;
                    group.Children.RemoveAt(i);
                    if (i < group.Weights.Count) group.Weights.RemoveAt(i);
                    for (var j = 0; j < nested.Children.Count; j++)
                    {
                        group.Children.Insert(i + j, nested.Children[j]);
                        group.Weights.Insert(i + j, parentWeight * (j < nested.Weights.Count ? nested.Weights[j] : 1.0 / nested.Children.Count));
                    }
                    group.NormalizeWeights();
                }
                else
                {
                    group.Children[i] = nextChild;
                }

                break;
            }

            if (group.Children.Count == 0) return null;
            if (group.Children.Count == 1) return group.Children[0];
        }

        return node;
    }

    private static EditorGroupViewModel? FindNearestSiblingGroup(WorkspaceSplitNode root, EditorGroupViewModel target)
    {
        if (root is WorkspaceSplitGroupNode group)
        {
            for (var i = 0; i < group.Children.Count; i++)
            {
                if (group.Children[i] is WorkspaceLeafNode leaf && ReferenceEquals(leaf.Group, target))
                {
                    // Prefer immediate previous sibling, otherwise immediate next sibling
                    if (i > 0)
                    {
                        var prevLeaves = new List<EditorGroupViewModel>();
                        group.Children[i - 1].CollectLeaves(prevLeaves);
                        return prevLeaves.LastOrDefault();
                    }

                    if (i + 1 < group.Children.Count)
                    {
                        var nextLeaves = new List<EditorGroupViewModel>();
                        group.Children[i + 1].CollectLeaves(nextLeaves);
                        return nextLeaves.FirstOrDefault();
                    }
                }
                else if (group.Children[i].ContainsGroup(target))
                {
                    return FindNearestSiblingGroup(group.Children[i], target);
                }
            }
        }

        return null;
    }

    private void PruneEmptyGroupIfNeeded(EditorGroupViewModel group)
    {
        if (group.Tabs.Count > 0 || EditorGroups.Count <= 1) return;

        var sibling = FindNearestSiblingGroup(RootSplitNode, group);
        var nextRoot = RemoveLeafFromTree(RootSplitNode, group);
        if (nextRoot is not null)
        {
            RootSplitNode = nextRoot;
            if (ReferenceEquals(_focusedGroup, group) && sibling is not null)
            {
                _focusedGroup = sibling;
            }
        }
    }

    [RelayCommand]
    public void AddNewSession() => OnGroupAddTab(_focusedGroup);

    [RelayCommand]
    public void SplitNewSessionRight() => SplitPaneByDirection(_focusedGroup, sourceTab: null, SplitDropDirection.Right);

    [RelayCommand]
    public void SplitFocusedPaneRight() => SplitPaneByDirection(_focusedGroup, sourceTab: null, SplitDropDirection.Right);

    [RelayCommand]
    public void SplitFocusedPaneDown() => SplitPaneByDirection(_focusedGroup, sourceTab: null, SplitDropDirection.Bottom);

    [RelayCommand]
    public void ResetToSinglePane()
    {
        if (EditorGroups.Count <= 1) return;

        var target = PrimaryGroup;
        WorkspaceDocumentViewModel? lastMoved = ActiveSession;
        for (var i = 1; i < EditorGroups.Count; i++)
        {
            var g = EditorGroups[i];
            var moving = g.Tabs.ToList();
            g.Tabs.Clear();
            g.ActiveTab = null;
            foreach (var tab in moving)
            {
                target.Tabs.Add(tab);
                lastMoved = tab;
            }
        }

        RootSplitNode = new WorkspaceLeafNode(target);
        _focusedGroup = target;
        if (lastMoved is not null && target.Tabs.Contains(lastMoved))
        {
            target.ActiveTab = lastMoved;
            ApplyFocusedDocument(lastMoved);
        }

        SyncSplitTreeState();
        ShowToast("已合并全部分栏为单栏");
    }

    private void ApplyFocusedDocument(WorkspaceDocumentViewModel? doc)
    {
        if (doc is SessionDocumentViewModel session)
        {
            ActiveSession = session;
        }
        else if (doc is WaveformDocumentViewModel waveform)
        {
            ActiveWaveform = waveform;
        }
    }

    [RelayCommand]
    public void ActivateSession(SessionDocumentViewModel? session)
    {
        if (session is null) return;

        var owner = FindGroupContaining(session);
        if (owner is not null)
        {
            owner.ActiveTab = session;
            _focusedGroup = owner;
            SyncFocusedGroupFlags();
        }

        ActiveSession = session;
    }

    public void FocusEditorGroup(EditorGroupViewModel group)
    {
        if (_focusedGroup != group) ScheduleDeferredSettingsSave();
        _focusedGroup = group;
        SyncFocusedGroupFlags();
        ApplyFocusedDocument(group.ActiveTab);
    }

    public bool SelectTabByIndex(int zeroBasedIndex)
    {
        var tabs = _focusedGroup.Tabs.Where(t => !t.IsDraftDocument).ToList();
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
        if (tabs.Count <= 1 || _focusedGroup.ActiveTab is null) return;
        var idx = tabs.IndexOf(_focusedGroup.ActiveTab);
        var next = (idx + delta + tabs.Count) % tabs.Count;
        _focusedGroup.SelectTab(tabs[next]);
    }

    public void MergeGroupAway(EditorGroupViewModel? group)
    {
        if (group is null || EditorGroups.Count <= 1) return;

        var sibling = FindNearestSiblingGroup(RootSplitNode, group)
            ?? EditorGroups.FirstOrDefault(g => !ReferenceEquals(g, group));
        if (sibling is null) return;

        var moving = group.Tabs.ToList();
        group.Tabs.Clear();
        group.ActiveTab = null;

        foreach (var tab in moving)
        {
            sibling.Tabs.Add(tab);
        }

        var nextRoot = RemoveLeafFromTree(RootSplitNode, group);
        if (nextRoot is not null)
        {
            RootSplitNode = nextRoot;
        }

        if (moving.Count > 0)
        {
            sibling.ActiveTab = moving[^1];
            ApplyFocusedDocument(moving[^1]);
        }
        else if (sibling.ActiveTab is not null)
        {
            ApplyFocusedDocument(sibling.ActiveTab);
        }

        _focusedGroup = sibling;
        SyncSplitTreeState();
        ShowToast("已收起分栏并合并标签");
    }

    public void MergeSecondaryPaneAway()
    {
        if (EditorGroups.Count <= 1) return;
        MergeGroupAway(SecondaryGroup);
    }

    /// <summary>
    /// VS Code-style recursive multi-pane split or cross-pane move.
    /// Supports Center (move into target pane) and 4-way edge splits (Left/Right/Top/Bottom)
    /// on ANY pane in the tree up to <see cref="MaxSplitPanes"/> for both serial sessions and waveforms.
    /// </summary>
    public void SplitPaneByDirection(
        EditorGroupViewModel targetGroup,
        WorkspaceDocumentViewModel? sourceTab,
        SplitDropDirection direction)
    {
        if (direction == SplitDropDirection.None) return;

        var sourceGroup = sourceTab is not null ? FindGroupContaining(sourceTab) : null;

        // Center drop: move tab into targetGroup (merge if from another pane)
        if (direction == SplitDropDirection.Center)
        {
            if (sourceTab is null || sourceGroup is null || ReferenceEquals(sourceGroup, targetGroup)) return;

            sourceGroup.Tabs.Remove(sourceTab);
            if (sourceGroup.ActiveTab == sourceTab) sourceGroup.ActiveTab = sourceGroup.Tabs.LastOrDefault();
            targetGroup.Tabs.Add(sourceTab);
            targetGroup.ActiveTab = sourceTab;
            _focusedGroup = targetGroup;
            ApplyFocusedDocument(sourceTab);
            PruneEmptyGroupIfNeeded(sourceGroup);
            SyncSplitTreeState();
            return;
        }

        // Edge drop: split targetGroup into 2 sub-panes
        if (EditorGroups.Count >= MaxSplitPanes)
        {
            ShowToast($"最多支持 {MaxSplitPanes} 个分栏");
            return;
        }

        // Dropping the only tab of a pane onto its own pane edge when already split: no-op
        if (sourceTab is not null && ReferenceEquals(sourceGroup, targetGroup) && targetGroup.Tabs.Count <= 1 && EditorGroups.Count > 1)
        {
            return;
        }

        var isVertical = direction is SplitDropDirection.Top or SplitDropDirection.Bottom;
        var placeNewFirst = direction is SplitDropDirection.Left or SplitDropDirection.Top;
        var newGroup = CreateEditorGroup(isSecondaryPane: true);

        if (sourceTab is not null && sourceGroup is not null)
        {
            if (ReferenceEquals(sourceGroup, targetGroup))
            {
                if (targetGroup.Tabs.Count > 1)
                {
                    targetGroup.Tabs.Remove(sourceTab);
                    if (targetGroup.ActiveTab == sourceTab) targetGroup.ActiveTab = targetGroup.Tabs.LastOrDefault();
                    newGroup.Tabs.Add(sourceTab);
                    newGroup.ActiveTab = sourceTab;
                }
                else
                {
                    // Single tab in single pane: open a new peer draft (or waveform if dragging a waveform)
                    if (sourceTab is WaveformDocumentViewModel)
                    {
                        var wf = CreateWaveformDocument();
                        newGroup.Tabs.Add(wf);
                        newGroup.ActiveTab = wf;
                    }
                    else
                    {
                        var draft = CreateDraft(PickNextAvailablePort());
                        Sessions.Add(draft);
                        newGroup.Tabs.Add(draft);
                        newGroup.ActiveTab = draft;
                        RefreshWaveformDataSources();
                    }
                }
            }
            else
            {
                // Cross-pane drag onto edge of another pane: move sourceTab into new split beside targetGroup
                sourceGroup.Tabs.Remove(sourceTab);
                if (sourceGroup.ActiveTab == sourceTab) sourceGroup.ActiveTab = sourceGroup.Tabs.LastOrDefault();
                newGroup.Tabs.Add(sourceTab);
                newGroup.ActiveTab = sourceTab;
                PruneEmptyGroupIfNeeded(sourceGroup);
            }
        }
        else if (targetGroup.Tabs.Count >= 2 && targetGroup.ActiveTab is { } activeTabToSplit)
        {
            // Smart split button: if this pane already has 2+ tabs, move the active tab straight into the new split pane!
            targetGroup.Tabs.Remove(activeTabToSplit);
            targetGroup.ActiveTab = targetGroup.Tabs.LastOrDefault();
            newGroup.Tabs.Add(activeTabToSplit);
            newGroup.ActiveTab = activeTabToSplit;
        }
        else
        {
            // Triggered from Split Right / Split Down button with 0-1 tabs: open a fresh draft pre-selecting next unused port
            if (targetGroup.Tabs.Count == 0)
            {
                var baseDraft = CreateDraft(PickNextAvailablePort());
                Sessions.Add(baseDraft);
                targetGroup.Tabs.Add(baseDraft);
                targetGroup.ActiveTab = baseDraft;
            }

            var newDraft = CreateDraft(PickNextAvailablePort());
            Sessions.Add(newDraft);
            newGroup.Tabs.Add(newDraft);
            newGroup.ActiveTab = newDraft;
            RefreshWaveformDataSources();
        }

        var newLeaf = new WorkspaceLeafNode(newGroup);
        RootSplitNode = InsertSiblingInTree(RootSplitNode, targetGroup, newLeaf, isVertical, placeNewFirst);
        _focusedGroup = newGroup;
        ApplyFocusedDocument(newGroup.ActiveTab ?? targetGroup.ActiveTab);
        SyncSplitTreeState();
    }

    public void SplitOrMoveTabByDirection(WorkspaceDocumentViewModel tab, SplitDropDirection direction)
    {
        if (direction == SplitDropDirection.None) return;
        var owner = FindGroupContaining(tab) ?? _focusedGroup;
        SplitPaneByDirection(owner, tab, direction);
    }

    public void MoveOrSplitTabToPane(WorkspaceDocumentViewModel tab, bool toSecondaryPane)
    {
        if (toSecondaryPane)
        {
            if (!IsSplitActive)
            {
                SplitPaneByDirection(PrimaryGroup, tab, SplitDropDirection.Right);
                return;
            }

            if (PrimaryGroup.Tabs.Count <= 1) return;
            SplitPaneByDirection(SecondaryGroup, tab, SplitDropDirection.Center);
        }
        else
        {
            if (EditorGroups.Count < 2) return;
            SplitPaneByDirection(PrimaryGroup, tab, SplitDropDirection.Center);
        }
    }

    private SessionDocumentViewModel CreateDraft(
        SerialPortInfo? port,
        MockThroughputPreset? presetOverride = null,
        SessionDocumentViewModel? settingsSource = null)
    {
        var preset = presetOverride ?? port?.PortName switch
        {
            "MOCK-10M" => MockThroughputPreset.Extreme10MBps,
            "MOCK-LB" => MockThroughputPreset.LoopbackOnly,
            _ => MockThroughputPreset.High2MBps,
        };

        var deps = new SessionDependencies(
            _services.TransportFactory,
            _services.HighlightEngine,
            _services.HotPlugMonitor,
            _services.DialogService,
            AvailablePorts,
            _frameProcessors,
            OnHistoryRecorded,
            OnCloseSessionRequested,
            () => _services.ConfigStore.DataDirectoryPath,
            WakeRenderLoop);

        var profile = FindProfile(port);
        var defaults = settingsSource?.BuildCurrentSettings() ?? _settings.DefaultPortSettings;
        if (port?.PortName != defaults.PortName || (_settings.PreferredPortKey is { } key &&
            !string.Equals(port?.DeviceIdentityKey, key, StringComparison.OrdinalIgnoreCase)))
            defaults = defaults with { AutoOpenOnStartup = false };
        var sessionVm = new SessionDocumentViewModel(
            port,
            profile?.Port ?? defaults,
            profile?.Framing ?? settingsSource?.BuildFramingOptions() ?? _settings.DefaultFramingOptions,
            Display.RingBufferSizeMb,
            deps,
            presetOverride ?? profile?.MockPreset ?? preset);

        sessionVm.TerminalFontSizeOverride = profile?.FontSize;
        sessionVm.ShowTimestamp = Display.ShowTimestamp;
        sessionVm.IsHexDisplay = profile?.Hex ?? false;
        sessionVm.IsLineMode = profile?.LineMode ?? true;
        sessionVm.PortChanged += OnPortChanged;

        sessionVm.TxBodyHeight = TxPaneHeight;
        sessionVm.PlotterHeight = PlotterHeight;
        sessionVm.IsTxCollapsed = IsTxPaneCollapsed;
        sessionVm.IsTxHidden = IsTxPaneHidden;
        sessionVm.ImmediateRenderEnabled = Display.IsUnlimitedRefreshCap;
        sessionVm.UseHostFramePacing = IsHostFramePacingActive;
        sessionVm.IsUiRenderingPaused = _isWindowMinimized;
        if (profile?.Recording is not null)
        {
            sessionVm.ApplyRecordingOptions(profile.Recording, _settings.Recording);
        }
        else if (settingsSource is not null)
        {
            sessionVm.ApplyRecordingOptions(settingsSource.BuildRecordingOptions(), _settings.Recording);
        }
        else
        {
            sessionVm.ApplyRecordingOptions(_settings.Recording);
        }
        if (profile?.SplitChannels is not null)
        {
            sessionVm.ApplySplitChannelsConfig(profile.SplitChannels);
        }
        else if (settingsSource is not null)
        {
            sessionVm.ApplySplitChannelsConfig(settingsSource.BuildSplitChannelsConfig());
        }
        sessionVm.FirstOpened += OnFirstOpened;
        sessionVm.SettingsModified += OnSessionSettingsModified;
        return sessionVm;
    }

    private void OnSessionSettingsModified(object? sender, EventArgs e)
    {
        if (_applyingProfile || _isApplyingSettings || sender is not SessionDocumentViewModel session) return;
        RememberPort(session);
        if (session == ActiveSession || session == _idleDraft) NotifyPortFont();
        ScheduleDeferredSettingsSave();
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

        RefreshWaveformDataSources();
        UpdateUiRefreshTimerState();
        ScheduleDeferredSettingsSave();
    }

    private void AddToGroup(SessionDocumentViewModel sessionVm, EditorGroupViewModel targetGroup)
    {
        Sessions.Add(sessionVm);
        targetGroup.Tabs.Add(sessionVm);
        targetGroup.ActiveTab = sessionVm;
        _focusedGroup = targetGroup;
        SyncFocusedGroupFlags();
        ActiveSession = sessionVm;
        RefreshWaveformDataSources();
        ScheduleDeferredSettingsSave();
    }

    private void OnGroupSelectTab(EditorGroupViewModel group, WorkspaceDocumentViewModel tab)
    {
        _focusedGroup = group;
        SyncFocusedGroupFlags();
        ApplyFocusedDocument(tab);
        ScheduleDeferredSettingsSave();
    }

    private void OnGroupAddTab(EditorGroupViewModel group)
    {
        var source = SidebarSession;
        var draft = source == _idleDraft ? source : CreateDraft(source.SelectedPort, settingsSource: source);
        if (draft == _idleDraft) _idleDraft = null;
        AddToGroup(draft, group);
    }

    private void OnGroupAddWaveform(EditorGroupViewModel group) =>
        OpenWaveformInGroup(group);

    private void OnGroupSplitNewWaveform(EditorGroupViewModel group, SplitDropDirection direction) =>
        SplitNewWaveformFromGroup(group, direction);

    private void OnGroupCloseTab(EditorGroupViewModel group, WorkspaceDocumentViewModel tab)
    {
        if (tab is SessionDocumentViewModel session)
        {
            OnCloseSessionRequested(session);
        }
        else if (tab is WaveformDocumentViewModel waveform)
        {
            OnCloseWaveformRequested(waveform);
        }
    }

    private void OnGroupSplitTab(EditorGroupViewModel sourceGroup, WorkspaceDocumentViewModel? tab, SplitDropDirection direction) =>
        SplitPaneByDirection(sourceGroup, tab, direction);

    private void OnCloseSessionRequested(SessionDocumentViewModel doc)
    {
        RememberPort(doc);
        doc.PortChanged -= OnPortChanged;
        ScheduleDeferredSettingsSave();
        doc.FirstOpened -= OnFirstOpened;
        doc.SettingsModified -= OnSessionSettingsModified;
        var owner = FindGroupContaining(doc);
        if (owner is not null && owner.Tabs.Remove(doc))
        {
            if (owner.ActiveTab == doc) owner.ActiveTab = owner.Tabs.LastOrDefault();
            if (owner.Tabs.Count == 0 && EditorGroups.Count > 1)
            {
                PruneEmptyGroupIfNeeded(owner);
                SyncSplitTreeState();
            }
        }

        Sessions.Remove(doc);
        if (OpenedSessions.Remove(doc)) OnPropertyChanged(nameof(HasOpenedSessions));
        foreach (var wf in Waveforms)
        {
            if (string.Equals(wf.SourceSessionId, doc.Id, StringComparison.Ordinal))
            {
                wf.SourceSessionId = WaveformDataSourceOption.ActiveSessionId;
            }
        }
        RefreshWaveformDataSources();
        doc.PrepareForCloseOnUiThread();
        Task? disposeTask = null;
        disposeTask = Task.Run(async () =>
        {
            try { await doc.DisposeAsync().ConfigureAwait(false); }
            catch { /* isolate background tab disposal faults */ }
            finally
            {
                if (disposeTask is not null) _pendingTabDisposals.TryRemove(disposeTask, out _);
            }
        });
        _pendingTabDisposals[disposeTask] = 0;
        ActiveSession = _focusedGroup.ActiveSessionTab ?? Sessions.FirstOrDefault();
        if (_focusedGroup.ActiveWaveformTab is { } revealedWf)
        {
            ActiveWaveform = revealedWf;
        }
    }

    // ==================== INDEPENDENT PEER WAVEFORM WORKSPACE ====================

    private void RouteWaveformFrame(string sessionId, ReadOnlySpan<byte> frame)
    {
        var waveforms = Volatile.Read(ref _waveformSnapshot);
        if (waveforms.Length == 0 || frame.IsEmpty)
        {
            return;
        }

        for (var i = 0; i < waveforms.Length; i++)
        {
            waveforms[i].ProcessRxFrame(sessionId, frame);
        }
    }

    private void RouteProtocolFieldToWaveforms(string sessionId, string fieldName, double value)
    {
        var waveforms = Volatile.Read(ref _waveformSnapshot);
        if (waveforms.Length == 0)
        {
            return;
        }

        for (var i = 0; i < waveforms.Length; i++)
        {
            waveforms[i].FeedProtocolValue(sessionId, fieldName, value);
        }
    }

    private void SyncWaveformSnapshot()
    {
        Volatile.Write(ref _waveformSnapshot, [.. Waveforms]);
        OnPropertyChanged(nameof(HasWaveforms));
    }

    private string ResolveWaveformSourceLabel(string sourceSessionId)
    {
        var zh = LocalizationService.IsChinese;
        if (string.Equals(sourceSessionId, WaveformDataSourceOption.AllSessionsId, StringComparison.Ordinal))
        {
            return zh ? "全部串口" : "All Ports";
        }

        if (string.Equals(sourceSessionId, WaveformDataSourceOption.ActiveSessionId, StringComparison.Ordinal))
        {
            return zh ? "跟随焦点串口" : "Follow Active";
        }

        var match = Sessions.FirstOrDefault(s => string.Equals(s.Id, sourceSessionId, StringComparison.Ordinal));
        if (match is not null)
        {
            return match.SelectedPort is { Alias.Length: > 0 } aliased
                ? $"{aliased.PortName} ({aliased.Alias})"
                : (match.SelectedPort?.PortName ?? match.TabDisplayLabel);
        }

        return zh ? "跟随焦点串口" : "Follow Active";
    }

    public void RefreshWaveformDataSources()
    {
        var zh = LocalizationService.IsChinese;
        var desired = new List<WaveformDataSourceOption>
        {
            new(WaveformDataSourceOption.ActiveSessionId, zh ? "自动跟随当前焦点串口" : "Follow Focused Serial Port"),
            new(WaveformDataSourceOption.AllSessionsId, zh ? "全部已打开串口" : "All Open Serial Ports"),
        };

        for (var i = 0; i < Sessions.Count; i++)
        {
            var s = Sessions[i];
            var label = s.IsDraft
                ? (s.SelectedPort is not null
                    ? $"{s.SelectedPort.PortName} ({(zh ? "未打开" : "draft")})"
                    : s.TabDisplayLabel)
                : s.TabDisplayLabel;
            desired.Add(new WaveformDataSourceOption(s.Id, label));
        }

        _syncingWaveformSource = true;
        try
        {
            if (!WaveformDataSources.SequenceEqual(desired))
            {
                WaveformDataSources.Clear();
                for (var i = 0; i < desired.Count; i++)
                {
                    WaveformDataSources.Add(desired[i]);
                }
            }

            for (var i = 0; i < Waveforms.Count; i++)
            {
                Waveforms[i].RefreshSourceLabel();
            }
        }
        finally
        {
            _syncingWaveformSource = false;
        }

        OnPropertyChanged(nameof(SelectedWaveformDataSource));
    }

    private WaveformDocumentViewModel CreateWaveformDocument(string? sourceSessionId = null)
    {
        var resolvedSource = sourceSessionId
            ?? (ActiveSession is { HasTerminal: true } active ? active.Id : WaveformDataSourceOption.ActiveSessionId);
        var templateCfg = (ActiveWaveform?.Extractor ?? PlotExtractorPanel).BuildConfig();
        WaveformDocumentViewModel? created = null;
        created = new WaveformDocumentViewModel(
            ++_nextWaveformSeq,
            templateCfg,
            () =>
            {
                if (created is not null && ReferenceEquals(created, ActiveWaveform))
                {
                    ScheduleDeferredSettingsSave();
                }
            },
            OnCloseWaveformRequested,
            ResolveWaveformSourceLabel,
            resolvedSource);

        created.SetActiveSession(ActiveSession?.Id);
        Waveforms.Add(created);
        SyncWaveformSnapshot();
        return created;
    }

    private WaveformDocumentViewModel OpenWaveformInGroup(EditorGroupViewModel targetGroup, string? sourceSessionId = null)
    {
        var wf = CreateWaveformDocument(sourceSessionId);
        targetGroup.Tabs.Add(wf);
        targetGroup.ActiveTab = wf;
        _focusedGroup = targetGroup;
        SyncFocusedGroupFlags();
        ActiveWaveform = wf;
        RefreshWaveformDataSources();
        ScheduleDeferredSettingsSave();
        return wf;
    }

    private WaveformDocumentViewModel SplitNewWaveformFromGroup(
        EditorGroupViewModel targetGroup,
        SplitDropDirection direction,
        string? sourceSessionId = null)
    {
        if (targetGroup.Tabs.Count == 0)
        {
            return OpenWaveformInGroup(targetGroup, sourceSessionId);
        }

        if (EditorGroups.Count >= MaxSplitPanes)
        {
            ShowToast($"最多支持 {MaxSplitPanes} 个分栏");
            return OpenWaveformInGroup(targetGroup, sourceSessionId);
        }

        var isVertical = direction is SplitDropDirection.Top or SplitDropDirection.Bottom;
        var placeNewFirst = direction is SplitDropDirection.Left or SplitDropDirection.Top;
        var newGroup = CreateEditorGroup(isSecondaryPane: true);
        var wf = CreateWaveformDocument(sourceSessionId);
        newGroup.Tabs.Add(wf);
        newGroup.ActiveTab = wf;

        var newLeaf = new WorkspaceLeafNode(newGroup);
        RootSplitNode = InsertSiblingInTree(RootSplitNode, targetGroup, newLeaf, isVertical, placeNewFirst);
        _focusedGroup = newGroup;
        ActiveWaveform = wf;
        SyncSplitTreeState();
        RefreshWaveformDataSources();
        return wf;
    }

    [RelayCommand]
    public void OpenWaveformInCurrentPane() =>
        OpenWaveformInGroup(_focusedGroup);

    [RelayCommand]
    public void SplitWaveformRight() =>
        SplitNewWaveformFromGroup(_focusedGroup, SplitDropDirection.Right);

    [RelayCommand]
    public void SplitWaveformDown() =>
        SplitNewWaveformFromGroup(_focusedGroup, SplitDropDirection.Bottom);

    public WaveformDocumentViewModel AddWaveformToCurrentPane(string? sourceSessionId = null) =>
        OpenWaveformInGroup(_focusedGroup, sourceSessionId);

    public WaveformDocumentViewModel AddWaveformSplitRight(string? sourceSessionId = null) =>
        SplitNewWaveformFromGroup(_focusedGroup, SplitDropDirection.Right, sourceSessionId);

    public WaveformDocumentViewModel AddWaveformSplitDown(string? sourceSessionId = null) =>
        SplitNewWaveformFromGroup(_focusedGroup, SplitDropDirection.Bottom, sourceSessionId);

    [RelayCommand]
    public void ActivateWaveform(WaveformDocumentViewModel? waveform)
    {
        if (waveform is null)
        {
            return;
        }

        var owner = FindGroupContaining(waveform);
        if (owner is not null)
        {
            owner.ActiveTab = waveform;
            _focusedGroup = owner;
            SyncFocusedGroupFlags();
        }

        ActiveWaveform = waveform;
    }

    [RelayCommand]
    public void SplitExistingWaveformRight(WaveformDocumentViewModel? waveform)
    {
        if (waveform is null)
        {
            SplitWaveformRight();
            return;
        }

        var owner = FindGroupContaining(waveform) ?? _focusedGroup;
        if (owner.Tabs.Count > 1)
        {
            SplitPaneByDirection(owner, waveform, SplitDropDirection.Right);
        }
        else
        {
            SplitNewWaveformFromGroup(owner, SplitDropDirection.Right, waveform.SourceSessionId);
        }
    }

    [RelayCommand]
    public void SplitExistingWaveformDown(WaveformDocumentViewModel? waveform)
    {
        if (waveform is null)
        {
            SplitWaveformDown();
            return;
        }

        var owner = FindGroupContaining(waveform) ?? _focusedGroup;
        if (owner.Tabs.Count > 1)
        {
            SplitPaneByDirection(owner, waveform, SplitDropDirection.Bottom);
        }
        else
        {
            SplitNewWaveformFromGroup(owner, SplitDropDirection.Bottom, waveform.SourceSessionId);
        }
    }

    [RelayCommand]
    public void CloseWaveform(WaveformDocumentViewModel? waveform)
    {
        if (waveform is not null)
        {
            OnCloseWaveformRequested(waveform);
        }
    }

    private void OnCloseWaveformRequested(WaveformDocumentViewModel waveform)
    {
        ScheduleDeferredSettingsSave();
        var owner = FindGroupContaining(waveform);
        if (owner is not null && owner.Tabs.Remove(waveform))
        {
            if (owner.ActiveTab == waveform)
            {
                owner.ActiveTab = owner.Tabs.LastOrDefault();
            }

            if (owner.Tabs.Count == 0 && EditorGroups.Count > 1)
            {
                PruneEmptyGroupIfNeeded(owner);
                SyncSplitTreeState();
            }
        }

        Waveforms.Remove(waveform);
        if (Waveforms.Count == 0)
        {
            PlotExtractorPanel.LoadFrom(waveform.Extractor.BuildConfig());
        }
        SyncWaveformSnapshot();
        waveform.Dispose();

        if (ReferenceEquals(ActiveWaveform, waveform))
        {
            ActiveWaveform = _focusedGroup.ActiveWaveformTab ?? Waveforms.LastOrDefault();
        }

        if (_focusedGroup.ActiveSessionTab is { } focusedSession)
        {
            ActiveSession = focusedSession;
        }
    }

    private void OnHistoryRecorded(string payload)
    {
        void Record() => HaGemiSerial.Core.SendHistoryPolicy.Apply(SendHistory, payload, _settings.SendHistoryLimit);
        if (Dispatcher.UIThread.CheckAccess()) Record();
        else Dispatcher.UIThread.Post(Record);
    }
}
