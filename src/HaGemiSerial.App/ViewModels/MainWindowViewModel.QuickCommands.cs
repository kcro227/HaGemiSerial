using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Quick Commands CRUD & Conditional Sequence Runner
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

        var targetDoc = ActiveSession;
        if (targetDoc is null)
        {
            return;
        }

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
                if (!targetDoc.IsConnected || !Sessions.Contains(targetDoc))
                {
                    ShowToast("目标连接已关闭或断开，已停止顺序发送", ToastKind.Warn);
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
}
