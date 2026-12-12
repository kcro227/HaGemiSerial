using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;

namespace HaGemiSerial.App.ViewModels.Features;

/// <summary>
/// Owns Quick Commands catalog, search filtering, draft creation, and conditional RX-waiting sequence execution.
/// </summary>
public sealed partial class QuickCommandsViewModel : ViewModelBase, IDisposable
{
    private readonly Func<SessionDocumentViewModel?> _getActiveSession;
    private readonly Func<SessionDocumentViewModel, bool> _isSessionAlive;
    private readonly IToastService _toastService;
    private readonly Action _saveSettings;
    private CancellationTokenSource? _sequenceCts;

    public QuickCommandsViewModel(
        Func<SessionDocumentViewModel?> getActiveSession,
        Func<SessionDocumentViewModel, bool> isSessionAlive,
        IToastService toastService,
        Action saveSettings)
    {
        _getActiveSession = getActiveSession;
        _isSessionAlive = isSessionAlive;
        _toastService = toastService;
        _saveSettings = saveSettings;
    }

    public ObservableCollection<QuickCommandItemViewModel> Commands { get; } = [];
    public ObservableCollection<QuickCommandItemViewModel> FilteredCommands { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _newCmdGroup = "Custom";
    [ObservableProperty] private string _newCmdName = "New Command";
    [ObservableProperty] private string _newCmdPayload = "AT";
    [ObservableProperty] private bool _newCmdIsHex;
    [ObservableProperty] private string _newCmdWaitKeyword = string.Empty;
    [ObservableProperty] private int _newCmdWaitTimeoutMs = 1000;
    [ObservableProperty] private bool _isSequenceRunning;
    [ObservableProperty] private string _sequenceStatusText = string.Empty;

    partial void OnSearchQueryChanged(string value) => RefreshFiltered();

    public void LoadFrom(IEnumerable<QuickCommandItem> items)
    {
        Commands.Clear();
        foreach (var item in items)
        {
            Commands.Add(new QuickCommandItemViewModel(item));
        }

        RefreshFiltered();
    }

    public List<QuickCommandItem> ExportModels() => [.. Commands.Select(c => c.ToModel())];

    [RelayCommand]
    public void AddQuickCommand()
    {
        if (string.IsNullOrWhiteSpace(NewCmdName) || string.IsNullOrWhiteSpace(NewCmdPayload))
        {
            return;
        }

        Commands.Add(new QuickCommandItemViewModel(new QuickCommandItem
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
        RefreshFiltered();
        _saveSettings();
    }

    [RelayCommand]
    public void CancelQuickCommandSequence()
    {
        try { _sequenceCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    public async Task SendAllFilteredQuickCommandsAsync()
    {
        var active = _getActiveSession();
        if (active is null || !active.IsConnected)
        {
            _toastService.Show("请先打开串口再批量发送");
            return;
        }

        if (IsSequenceRunning)
        {
            CancelQuickCommandSequence();
            return;
        }

        var items = FilteredCommands.ToArray();
        if (items.Length == 0)
        {
            return;
        }

        var targetDoc = active;
        _sequenceCts?.Dispose();
        _sequenceCts = new CancellationTokenSource();
        var ct = _sequenceCts.Token;
        var session = targetDoc.Session;

        IsSequenceRunning = true;
        try
        {
            for (var i = 0; i < items.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!targetDoc.IsConnected || !_isSessionAlive(targetDoc))
                {
                    _toastService.Show("目标连接已关闭或断开，已停止顺序发送", ToastKind.Warn);
                    return;
                }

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
                    await targetDoc.SendCustomPayloadAsync(
                        item.Payload,
                        item.IsHex,
                        item.EnableEscape,
                        item.LineEnding,
                        item.ChecksumMode,
                        recordHistory: true);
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
                            _toastService.Show($"步骤 {i + 1} 等待 \"{keyword}\" 超时，继续下一步", ToastKind.Warn);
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

            _toastService.Show($"已完成 {items.Length} 条顺序指令", ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
            _toastService.Show("已中止批量顺序发送", ToastKind.Info);
        }
        finally
        {
            IsSequenceRunning = false;
            SequenceStatusText = string.Empty;
        }
    }

    [RelayCommand]
    public async Task SendQuickCommandAsync(QuickCommandItemViewModel? item)
    {
        var active = _getActiveSession();
        if (item is null || active is null)
        {
            return;
        }

        await active.SendCustomPayloadAsync(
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
        if (item is not null && Commands.Remove(item))
        {
            RefreshFiltered();
            _saveSettings();
        }
    }

    public void RefreshFiltered()
    {
        FilteredCommands.Clear();
        var q = SearchQuery?.Trim() ?? string.Empty;
        foreach (var item in Commands)
        {
            if (string.IsNullOrEmpty(q)
                || item.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Payload.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCommands.Add(item);
            }
        }
    }

    public void Dispose()
    {
        try { _sequenceCts?.Cancel(); } catch (ObjectDisposedException) { }
        _sequenceCts?.Dispose();
        _sequenceCts = null;
    }
}
