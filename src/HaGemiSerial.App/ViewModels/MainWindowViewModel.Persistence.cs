using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [ObservableProperty] private bool _restoreWorkspace;
    private bool _applyingProfile;
    private bool _pendingImportedWorkspace;
    private bool _waitingForSavedPort;

    partial void OnRestoreWorkspaceChanged(bool value) => ScheduleDeferredSettingsSave();

    public static readonly FloatingTabDockPosition[] FloatingTabDockChoices =
    [
        FloatingTabDockPosition.Auto,
        FloatingTabDockPosition.TitleBar,
        FloatingTabDockPosition.TopRight,
        FloatingTabDockPosition.TopCenter,
        FloatingTabDockPosition.TopLeft,
        FloatingTabDockPosition.BottomRight,
        FloatingTabDockPosition.BottomCenter,
        FloatingTabDockPosition.BottomLeft,
    ];

    partial void OnUseFloatingTabsChanged(bool value)
    {
        _standbySecondaryGroup.UseFloatingTabs = value;
        for (var i = 0; i < EditorGroups.Count; i++)
        {
            EditorGroups[i].UseFloatingTabs = value;
        }

        SyncTitleBarTabGroups();
        if (!_isApplyingSettings)
        {
            _settings = _settings with { UseFloatingTabs = value };
            ScheduleDeferredSettingsSave();
        }
    }

    partial void OnDefaultFloatingTabDockChanged(FloatingTabDockPosition value)
    {
        _standbySecondaryGroup.ApplyFloatingTabDockSilently(value);
        if (!_isApplyingSettings)
        {
            _settings = _settings with { FloatingTabDock = value };
            ScheduleDeferredSettingsSave();
        }
    }

    public int FloatingTabDockIndex
    {
        get
        {
            var idx = Array.IndexOf(FloatingTabDockChoices, _focusedGroup.FloatingTabDock);
            return idx >= 0 ? idx : 0;
        }
        set
        {
            if (value < 0 || value >= FloatingTabDockChoices.Length)
            {
                return;
            }

            var dock = FloatingTabDockChoices[value];
            _focusedGroup.ApplyFloatingTabDockSilently(dock);
            SyncTitleBarTabGroups();
            OnPropertyChanged(nameof(FloatingTabDockIndex));
            if (DefaultFloatingTabDock != dock)
            {
                DefaultFloatingTabDock = dock;
            }
            else if (!_isApplyingSettings)
            {
                ScheduleDeferredSettingsSave();
            }
        }
    }

    private void OnGroupFloatingTabDockChanged(EditorGroupViewModel group, FloatingTabDockPosition dock)
    {
        SyncTitleBarTabGroups();
        if (ReferenceEquals(group, _focusedGroup))
        {
            OnPropertyChanged(nameof(FloatingTabDockIndex));
        }

        if (DefaultFloatingTabDock != dock)
        {
            DefaultFloatingTabDock = dock;
        }
        else if (!_isApplyingSettings)
        {
            ScheduleDeferredSettingsSave();
        }
    }

    private void OnGroupTitleBarHostingChanged(EditorGroupViewModel group) => SyncTitleBarTabGroups();

    internal void SyncTitleBarTabGroups()
    {
        var seenVisible = false;
        for (var i = 0; i < EditorGroups.Count; i++)
        {
            var g = EditorGroups[i];
            var vis = g.IsVisibleInTitleBarTabs;
            g.ShowTitleBarGroupSeparator = vis && seenVisible;
            if (vis)
            {
                seenVisible = true;
            }
        }

        NotifyTitleBarTabVisibility();
    }

    public void SetWorkspaceTabDock(WorkspaceDocumentViewModel? tab, FloatingTabDockPosition dock)
    {
        var target = (tab is not null ? FindGroupContaining(tab) : null) ?? _focusedGroup;
        target.SetFloatingTabDock(dock);
    }

    public void SetFocusedGroupFloatingTabDock(FloatingTabDockPosition dock) =>
        _focusedGroup.SetFloatingTabDock(dock);

    public EditorGroupViewModel FocusedGroup => _focusedGroup;

    public double SelectedPortFontSize
    {
        get => SidebarSession.ResolveTerminalFontSize(Appearance.TerminalFontSize);
        set
        {
            if (value is >= 8 and <= 32 && value != SelectedPortFontSize)
                SidebarSession.TerminalFontSizeOverride = value;
        }
    }

    public bool HasPortFontOverride => SidebarSession.TerminalFontSizeOverride.HasValue;

    [RelayCommand]
    private void UseDefaultPortFont() => SidebarSession.TerminalFontSizeOverride = null;

    private void NotifyPortFont()
    {
        OnPropertyChanged(nameof(SelectedPortFontSize));
        OnPropertyChanged(nameof(HasPortFontOverride));
    }

    private PortProfile? FindProfile(SerialPortInfo? port) => port is null ? null :
        _settings.PortProfiles.GetValueOrDefault(port.DeviceIdentityKey);

    private static PortProfile CaptureProfile(SessionDocumentViewModel session) => new()
    {
        Port = session.BuildCurrentSettings(),
        Framing = session.BuildFramingOptions(),
        FontSize = session.TerminalFontSizeOverride,
        Hex = session.IsHexDisplay,
        LineMode = session.IsLineMode,
        MockPreset = session.IsMockPort ? session.MockPreset : null,
        Recording = session.BuildRecordingOptions(),
        SplitChannels = session.BuildSplitChannelsConfig(),
    };

    private void RememberPort(SessionDocumentViewModel session)
    {
        if (!_pendingImportedWorkspace && session.SelectedPort is { } port)
            _settings.PortProfiles[port.DeviceIdentityKey] = CaptureProfile(session);
    }

    private void ApplyImportedPorts()
    {
        _pendingImportedWorkspace = Sessions.Count > 0 || Waveforms.Count > 0;
        if (_pendingImportedWorkspace) return;
        var target = FindPreferredStartupPort();
        if (_idleDraft is { } draft)
        {
            draft.SelectedPort = target;
            draft.ApplyProfile(FindProfile(target) ?? new PortProfile
            {
                Port = _settings.DefaultPortSettings,
                Framing = _settings.DefaultFramingOptions,
            });
        }
        SyncSidebarSelectedPortFromActive();
        NotifyPortFont();
        RestoreSavedWorkspace();
        SplitLayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnPortChanged(SessionDocumentViewModel session, SerialPortInfo? current)
    {
        if (_isApplyingSettings || current is null || session.IsConnected || session.ConnectionState == SessionConnectionState.Reconnecting) return;
        _applyingProfile = true;
        try
        {
            if (FindProfile(current) is { } profile)
            {
                session.ApplyProfile(profile);
                if (profile.Recording is null)
                {
                    session.ApplyRecordingOptions(_settings.Recording);
                }
            }
            else
            {
                session.TerminalFontSizeOverride = null;
                session.AutoOpenOnStartup = false;
                session.ApplyRecordingOptions(_settings.Recording);
            }
        }
        finally { _applyingProfile = false; }
        if (session == ActiveSession || (ActiveSession is null && session == _idleDraft))
        {
            SyncSidebarSelectedPortFromActive();
            NotifyPortFont();
        }
        ScheduleDeferredSettingsSave();
    }

    private SavedPane CapturePane(WorkspaceSplitNode node, double weight = 1)
    {
        if (node is WorkspaceSplitGroupNode split)
            return new SavedPane
            {
                Weight = weight, Vertical = split.IsVertical,
                Children = split.Children.Select((child, index) => CapturePane(child, split.Weights[index])).ToArray(),
            };

        var group = ((WorkspaceLeafNode)node).Group;
        return new SavedPane
        {
            Weight = weight, Focused = group == _focusedGroup, ActiveTab = group.ActiveTab?.Id,
            FloatingTabDock = group.FloatingTabDock,
            Tabs = group.Tabs.Select(tab => tab is WaveformDocumentViewModel waveform
                ? new SavedTab { Id = tab.Id, Waveform = waveform.Extractor.BuildConfig(), Source = waveform.SourceSessionId }
                : CaptureSessionTab((SessionDocumentViewModel)tab)).ToArray(),
        };
    }

    private static SavedTab CaptureSessionTab(SessionDocumentViewModel session) => new()
    {
        Id = session.Id, PortKey = session.SelectedPort?.DeviceIdentityKey ?? session.RestoredPortKey,
    };

    private void RestoreSavedWorkspace()
    {
        _waitingForSavedPort = false;
        if (!RestoreWorkspace || _settings.Workspace is not { } root) return;
        if (root.Tabs is [{ PortKey: { } key }] && !AvailablePorts.Any(port =>
            string.Equals(port.DeviceIdentityKey, key, StringComparison.OrdinalIgnoreCase)))
        {
            _waitingForSavedPort = true;
            return;
        }
        var sessions = new Dictionary<string, SessionDocumentViewModel>();
        var sources = new List<(WaveformDocumentViewModel Waveform, string Source)>();
        var panes = 0;
        var remainingTabs = 128;

        WorkspaceSplitNode? Restore(SavedPane pane, int depth)
        {
            if (panes >= MaxSplitPanes || depth > MaxSplitPanes || remainingTabs <= 0) return null;
            if (pane.Children is { Length: > 0 })
            {
                var children = new List<WorkspaceSplitNode>();
                var weights = new List<double>();
                foreach (var child in pane.Children.Take(MaxSplitPanes))
                {
                    if (child is null || Restore(child, depth + 1) is not { } restored) continue;
                    children.Add(restored);
                    weights.Add(child.Weight is > 0 and <= 1 ? child.Weight : 1);
                }
                return children.Count < 2 ? children.FirstOrDefault() : new WorkspaceSplitGroupNode(pane.Vertical, children, weights);
            }

            var group = panes == 0 ? PrimaryGroup : CreateEditorGroup(isSecondaryPane: true);
            if (pane.FloatingTabDock is { } savedDock && Enum.IsDefined(savedDock))
            {
                group.ApplyFloatingTabDockSilently(savedDock);
            }
            foreach (var tab in pane.Tabs ?? [])
            {
                if (remainingTabs-- <= 0) break;
                if (tab is null || string.IsNullOrEmpty(tab.Id)) continue;
                WorkspaceDocumentViewModel document;
                if (tab.Waveform is { } config)
                {
                    var waveform = CreateWaveformDocument();
                    waveform.Extractor.LoadFrom(config);
                    if (tab.Source is { } source) sources.Add((waveform, source));
                    document = waveform;
                }
                else
                {
                    var port = AvailablePorts.FirstOrDefault(item => string.Equals(item.DeviceIdentityKey, tab.PortKey, StringComparison.OrdinalIgnoreCase));
                    var session = CreateDraft(port);
                    session.RestoredPortKey = tab.PortKey;
                    session.RestoredPortName = port?.PortName;
                    if (port is null && tab.PortKey is not null && _settings.PortProfiles.TryGetValue(tab.PortKey, out var saved))
                    {
                        session.RestoredPortName = saved.Port.PortName;
                        session.ApplyProfile(saved);
                    }
                    session.UpdateTitleAndSummaries();
                    Sessions.Add(session);
                    sessions[tab.Id] = session;
                    document = session;
                }
                group.Tabs.Add(document);
                if (tab.Id == pane.ActiveTab) group.ActiveTab = document;
            }
            if (group.Tabs.Count == 0) return null;
            panes++;
            group.ActiveTab ??= group.Tabs[0];
            if (pane.Focused) _focusedGroup = group;
            return new WorkspaceLeafNode(group);
        }

        if (Restore(root, 0) is not { } restoredRoot) return;
        RootSplitNode = restoredRoot;
        SyncSplitTreeState(notifyLayoutChanged: false);
        ActiveSession = _focusedGroup.ActiveSessionTab ?? sessions.GetValueOrDefault(_settings.ActiveSessionId ?? string.Empty) ?? Sessions.FirstOrDefault();
        foreach (var (waveform, source) in sources)
        {
            if (sessions.TryGetValue(source, out var owner)) waveform.SourceSessionId = owner.Id;
            else if (source == WaveformDataSourceOption.AllSessionsId) waveform.SourceSessionId = source;
            else if (source != WaveformDataSourceOption.ActiveSessionId) waveform.IsPaused = true;
        }
        ActiveWaveform = _focusedGroup.ActiveWaveformTab ?? Waveforms.FirstOrDefault();
        RefreshWaveformDataSources();
    }
}
