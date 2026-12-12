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
}

/// <summary>
/// Workspace, multi-pane split/merge, tab routing, and sidebar port selection logic for <see cref="MainWindowViewModel"/>.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private bool _syncingSidebarPort;
    [ObservableProperty] private SerialPortInfo? _sidebarSelectedPort;
    [ObservableProperty] private string _sidebarPortAliasInput = string.Empty;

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

    public bool IsSidebarCloseAction
    {
        get
        {
            var picked = SidebarSelectedPort?.PortName;
            if (!string.IsNullOrWhiteSpace(picked))
            {
                var existing = Sessions.FirstOrDefault(s =>
                    string.Equals(s.SelectedPort?.PortName, picked, StringComparison.OrdinalIgnoreCase));
                return existing is not null && existing.IsConnected && existing == ActiveSession;
            }

            return SidebarSession.IsConnected;
        }
    }

    public bool IsSidebarSwitchAction
    {
        get
        {
            var picked = SidebarSelectedPort?.PortName;
            if (!string.IsNullOrWhiteSpace(picked))
            {
                var existing = Sessions.FirstOrDefault(s =>
                    string.Equals(s.SelectedPort?.PortName, picked, StringComparison.OrdinalIgnoreCase));
                return existing is not null && existing.IsConnected && existing != ActiveSession;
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

    private void SyncSidebarSelectedPortFromActive()
    {
        _syncingSidebarPort = true;
        try
        {
            var target = (ActiveSession ?? _idleDraft)?.SelectedPort
                ?? AvailablePorts.FirstOrDefault(p => !p.IsMock)
                ?? AvailablePorts.FirstOrDefault();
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
                ActivateSession(existing);
                if (!existing.IsConnected)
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
        foreach (var (doc, port) in previousSelections)
        {
            var match = updated.FirstOrDefault(p => string.Equals(p.PortName, port?.PortName, StringComparison.OrdinalIgnoreCase));
            doc.SelectedPort = match ?? (doc.IsDraft ? (physical.Count > 0 ? physical[0] : null) : port);
        }

        _syncingSidebarPort = true;
        try
        {
            var prevSidebarPort = SidebarSelectedPort;
            var sidebarMatch = prevSidebarPort is not null
                ? updated.FirstOrDefault(p => string.Equals(p.PortName, prevSidebarPort.PortName, StringComparison.OrdinalIgnoreCase))
                : null;
            SidebarSelectedPort = sidebarMatch ?? (physical.Count > 0 ? physical[0] : updated.FirstOrDefault());
        }
        finally
        {
            _syncingSidebarPort = false;
        }

        OnPropertyChanged(nameof(PhysicalPortCount));
    }

    [RelayCommand]
    public void AddNewSession() => OnGroupAddTab(_focusedGroup);

    [RelayCommand]
    public void SplitNewSessionRight()
    {
        var port = AvailablePorts.FirstOrDefault();
        if (PrimaryGroup.Tabs.Count == 0) AddToGroup(CreateDraft(port), PrimaryGroup);
        IsSplitActive = true;
        AddToGroup(CreateDraft(port), SecondaryGroup);
    }

    [RelayCommand]
    public void ActivateSession(SessionDocumentViewModel? session)
    {
        if (session is null) return;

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

    public void FocusEditorGroup(EditorGroupViewModel group)
    {
        _focusedGroup = group;
        if (group.ActiveTab is not null) ActiveSession = group.ActiveTab;
    }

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
        if (tabs.Count <= 1 || _focusedGroup.ActiveTab is null) return;
        var idx = tabs.IndexOf(_focusedGroup.ActiveTab);
        var next = (idx + delta + tabs.Count) % tabs.Count;
        _focusedGroup.SelectTab(tabs[next]);
    }

    public void MergeSecondaryPaneAway()
    {
        if (!IsSplitActive) return;

        var moving = SecondaryGroup.Tabs.ToList();
        SecondaryGroup.Tabs.Clear();
        SecondaryGroup.ActiveTab = null;

        foreach (var tab in moving) PrimaryGroup.Tabs.Add(tab);

        if (moving.Count > 0)
        {
            PrimaryGroup.ActiveTab = moving[^1];
            ActiveSession = moving[^1];
        }

        IsSplitActive = false;
        _focusedGroup = PrimaryGroup;
        ShowToast("已收起分栏并合并标签");
    }

    public void SplitOrMoveTabByDirection(SessionDocumentViewModel tab, SplitDropDirection direction)
    {
        if (direction == SplitDropDirection.None) return;

        var wantVertical = direction is SplitDropDirection.Top or SplitDropDirection.Bottom;
        var inPrimary = PrimaryGroup.Tabs.Contains(tab);
        var inSecondary = SecondaryGroup.Tabs.Contains(tab);

        if (IsSplitActive && inSecondary && ((wantVertical && direction == SplitDropDirection.Top) || (!wantVertical && direction == SplitDropDirection.Left)))
        {
            MoveOrSplitTabToPane(tab, toSecondaryPane: false);
            return;
        }

        if (direction is SplitDropDirection.Right or SplitDropDirection.Bottom)
        {
            IsVerticalSplit = wantVertical;
            if (!IsSplitActive) OnGroupSplitTabRight(PrimaryGroup, tab);
            else if (inPrimary) MoveOrSplitTabToPane(tab, toSecondaryPane: true);
            return;
        }

        if (!IsSplitActive && inPrimary)
        {
            IsVerticalSplit = wantVertical;
            if (PrimaryGroup.Tabs.Count <= 1)
            {
                var port = AvailablePorts.FirstOrDefault();
                IsSplitActive = true;
                var newDoc = CreateDraft(port);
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

        if (IsSplitActive) IsVerticalSplit = wantVertical;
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

            if (PrimaryGroup.Tabs.Count <= 1) return;

            if (PrimaryGroup.Tabs.Remove(tab))
            {
                if (PrimaryGroup.ActiveTab == tab) PrimaryGroup.ActiveTab = PrimaryGroup.Tabs.LastOrDefault();
                SecondaryGroup.Tabs.Add(tab);
                SecondaryGroup.ActiveTab = tab;
                _focusedGroup = SecondaryGroup;
                ActiveSession = tab;
            }
        }
        else if (SecondaryGroup.Tabs.Remove(tab))
        {
            if (SecondaryGroup.ActiveTab == tab) SecondaryGroup.ActiveTab = SecondaryGroup.Tabs.LastOrDefault();
            PrimaryGroup.Tabs.Add(tab);
            PrimaryGroup.ActiveTab = tab;
            _focusedGroup = PrimaryGroup;
            ActiveSession = tab;
            if (SecondaryGroup.Tabs.Count == 0) IsSplitActive = false;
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
            _frameProcessors,
            OnHistoryRecorded,
            OnCloseSessionRequested);

        var sessionVm = new SessionDocumentViewModel(
            port,
            settingsSource?.BuildCurrentSettings() ?? _settings.DefaultPortSettings,
            settingsSource?.BuildFramingOptions() ?? _settings.DefaultFramingOptions,
            Display.RingBufferSizeMb,
            deps,
            preset);

        sessionVm.TxBodyHeight = TxPaneHeight;
        sessionVm.IsTxCollapsed = IsTxPaneCollapsed;
        sessionVm.IsTxHidden = IsTxPaneHidden;
        sessionVm.ImmediateRenderEnabled = Display.IsUnlimitedRefreshCap;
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

    private void OnGroupCloseTab(EditorGroupViewModel group, SessionDocumentViewModel tab) => OnCloseSessionRequested(tab);

    private void OnGroupSplitTabRight(EditorGroupViewModel sourceGroup, SessionDocumentViewModel tab)
    {
        if (sourceGroup == SecondaryGroup) return;

        if (PrimaryGroup.Tabs.Count <= 1)
        {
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
            if (PrimaryGroup.ActiveTab == doc) PrimaryGroup.ActiveTab = PrimaryGroup.Tabs.LastOrDefault();

            if (PrimaryGroup.Tabs.Count == 0 && IsSplitActive && SecondaryGroup.Tabs.Count > 0)
            {
                var moved = SecondaryGroup.Tabs.ToList();
                SecondaryGroup.ActiveTab = null;
                SecondaryGroup.Tabs.Clear();
                foreach (var t in moved) PrimaryGroup.Tabs.Add(t);
                PrimaryGroup.ActiveTab = PrimaryGroup.Tabs.LastOrDefault();
                IsSplitActive = false;
                _focusedGroup = PrimaryGroup;
            }
        }
        else if (SecondaryGroup.Tabs.Remove(doc))
        {
            if (SecondaryGroup.ActiveTab == doc) SecondaryGroup.ActiveTab = SecondaryGroup.Tabs.LastOrDefault();
            if (SecondaryGroup.Tabs.Count == 0)
            {
                IsSplitActive = false;
                _focusedGroup = PrimaryGroup;
            }
        }

        Sessions.Remove(doc);
        if (OpenedSessions.Remove(doc)) OnPropertyChanged(nameof(HasOpenedSessions));
        doc.PrepareForCloseOnUiThread();
        _ = Task.Run(async () =>
        {
            try { await doc.DisposeAsync().ConfigureAwait(false); }
            catch { /* isolate background tab disposal faults */ }
        });
        ActiveSession = _focusedGroup.ActiveTab ?? Sessions.FirstOrDefault();
    }

    private void OnHistoryRecorded(string payload)
    {
        void Record() => HaGemiSerial.Core.SendHistoryPolicy.Apply(SendHistory, payload, _settings.SendHistoryLimit);
        if (Dispatcher.UIThread.CheckAccess()) Record();
        else Dispatcher.UIThread.Post(Record);
    }
}
