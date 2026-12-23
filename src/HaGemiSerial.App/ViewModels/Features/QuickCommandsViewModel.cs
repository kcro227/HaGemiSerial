using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.App.ViewModels.Features;

/// <summary>
/// Owns Quick Commands catalog, grouped display, search filtering, collapsible create/edit form,
/// JSON import/export, click-to-send, and conditional RX-waiting sequence execution.
/// </summary>
public sealed partial class QuickCommandsViewModel : ViewModelBase, IDisposable
{
    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly IReadOnlyList<FileFilterOption> JsonFileFilters =
    [
        new FileFilterOption("JSON", ["*.json"]),
    ];

    public static string[] EditorModeOptions { get; } = ["ASCII", "HEX"];
    public static string[] EditorLineEndingOptions { get; } = ["None", "LF", "CR", "CRLF"];

    private readonly Func<SessionDocumentViewModel?> _getActiveSession;
    private readonly Func<SessionDocumentViewModel, bool> _isSessionAlive;
    private readonly IToastService _toastService;
    private readonly Action _saveSettings;
    private readonly IDialogService? _dialogService;
    private CancellationTokenSource? _sequenceCts;
    private QuickCommandItemViewModel? _editingCommand;

    public QuickCommandsViewModel(
        Func<SessionDocumentViewModel?> getActiveSession,
        Func<SessionDocumentViewModel, bool> isSessionAlive,
        IToastService toastService,
        Action saveSettings,
        IDialogService? dialogService = null)
    {
        _getActiveSession = getActiveSession;
        _isSessionAlive = isSessionAlive;
        _toastService = toastService;
        _saveSettings = saveSettings;
        _dialogService = dialogService;
    }

    public ObservableCollection<QuickCommandItemViewModel> Commands { get; } = [];
    public ObservableCollection<QuickCommandItemViewModel> FilteredCommands { get; } = [];
    public ObservableCollection<QuickCommandGroupViewModel> GroupedFilteredCommands { get; } = [];

    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private bool _isEditorOpen;
    [ObservableProperty] private string _newCmdGroup = string.Empty;
    [ObservableProperty] private string _newCmdName = string.Empty;
    [ObservableProperty] private string _newCmdPayload = string.Empty;
    [ObservableProperty] private bool _newCmdIsHex;
    [ObservableProperty] private string _newCmdLineEnding = "CRLF";
    [ObservableProperty] private string _newCmdWaitKeyword = string.Empty;
    [ObservableProperty] private int _newCmdWaitTimeoutMs = 1000;
    [ObservableProperty] private bool _isSequenceRunning;
    [ObservableProperty] private string _sequenceStatusText = string.Empty;

    public int EditorModeIndex
    {
        get => NewCmdIsHex ? 1 : 0;
        set
        {
            var isHex = value == 1;
            if (NewCmdIsHex != isHex)
            {
                NewCmdIsHex = isHex;
                if (isHex && NewCmdLineEnding == "CRLF")
                {
                    NewCmdLineEnding = "None";
                }
            }
        }
    }

    public bool HasCommands => Commands.Count > 0;
    public bool HasFilteredCommands => FilteredCommands.Count > 0;
    public bool IsEditingExisting => _editingCommand is not null;

    public string EmptyStateText => Commands.Count == 0
        ? (LocalizationService.IsChinese ? "还没有指令，点右上角 + 新建一条" : "No commands yet — click + to add one")
        : (LocalizationService.IsChinese ? "没有匹配的指令" : "No matching commands");

    partial void OnSearchQueryChanged(string value) => RefreshFiltered();

    partial void OnNewCmdIsHexChanged(bool value) => OnPropertyChanged(nameof(EditorModeIndex));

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
    public void OpenNewEditor()
    {
        if (IsEditorOpen && _editingCommand is null)
        {
            CancelEditor();
            return;
        }

        _editingCommand = null;
        NewCmdName = string.Empty;
        NewCmdPayload = string.Empty;
        NewCmdIsHex = false;
        NewCmdLineEnding = "CRLF";
        NewCmdGroup = string.Empty;
        NewCmdWaitKeyword = string.Empty;
        NewCmdWaitTimeoutMs = 1000;
        OnPropertyChanged(nameof(IsEditingExisting));
        IsEditorOpen = true;
    }

    [RelayCommand]
    public void BeginEditQuickCommand(QuickCommandItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        _editingCommand = item;
        NewCmdName = item.Name;
        NewCmdPayload = item.Payload;
        NewCmdIsHex = item.IsHex;
        NewCmdLineEnding = QuickCommandItemViewModel.NormalizeLineEnding(item.LineEnding);
        NewCmdGroup = item.GroupName;
        NewCmdWaitKeyword = item.WaitForKeyword;
        NewCmdWaitTimeoutMs = item.WaitTimeoutMs > 0 ? item.WaitTimeoutMs : 1000;
        OnPropertyChanged(nameof(IsEditingExisting));
        IsEditorOpen = true;
    }

    [RelayCommand]
    public void CancelEditor()
    {
        _editingCommand = null;
        OnPropertyChanged(nameof(IsEditingExisting));
        IsEditorOpen = false;
    }

    [RelayCommand]
    public void SaveQuickCommand()
    {
        var payload = NewCmdPayload?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(payload))
        {
            _toastService.Show(
                LocalizationService.IsChinese ? "指令内容不能为空" : "Command body cannot be empty",
                ToastKind.Error);
            return;
        }

        var lineEnding = QuickCommandItemViewModel.NormalizeLineEnding(NewCmdLineEnding);
        var checksumMode = _editingCommand?.ChecksumMode ?? "None";
        var enableEscape = _editingCommand?.EnableEscape ?? false;

        try
        {
            var encoded = PayloadCodec.EncodeSendPayload(payload, NewCmdIsHex, enableEscape, lineEnding, checksumMode);
            if (encoded.Length == 0)
            {
                _toastService.Show(
                    LocalizationService.IsChinese ? "指令内容不能为空" : "Command body cannot be empty",
                    ToastKind.Error);
                return;
            }
        }
        catch (Exception ex)
        {
            _toastService.Show(
                (LocalizationService.IsChinese ? "指令内容有问题：" : "Bad command body: ") + ex.Message,
                ToastKind.Error);
            return;
        }

        var trimmedName = NewCmdName?.Trim();
        var finalName = string.IsNullOrEmpty(trimmedName)
            ? (payload.Length > 16 ? payload[..16] : payload)
            : trimmedName;
        var finalGroup = NewCmdGroup?.Trim() ?? string.Empty;
        var finalWait = NewCmdWaitKeyword?.Trim() ?? string.Empty;
        var finalTimeout = Math.Clamp(NewCmdWaitTimeoutMs, 100, 30_000);

        var wasEdit = _editingCommand is not null;
        if (_editingCommand is not null)
        {
            _editingCommand.UpdateFrom(finalGroup, finalName, payload, NewCmdIsHex, lineEnding, finalWait, finalTimeout);
        }
        else
        {
            Commands.Add(new QuickCommandItemViewModel(new QuickCommandItem
            {
                GroupName = finalGroup,
                Name = finalName,
                Payload = payload,
                IsHex = NewCmdIsHex,
                LineEnding = lineEnding,
                WaitForKeyword = finalWait,
                WaitTimeoutMs = finalTimeout,
            }));
        }

        _editingCommand = null;
        OnPropertyChanged(nameof(IsEditingExisting));
        IsEditorOpen = false;
        RefreshFiltered();
        _saveSettings();
        _toastService.Show(
            wasEdit
                ? (LocalizationService.IsChinese ? "已保存修改" : "Changes saved")
                : (LocalizationService.IsChinese ? "已新增指令" : "Command added"),
            ToastKind.Success);
    }

    [RelayCommand]
    public void AddQuickCommand() => SaveQuickCommand();

    [RelayCommand]
    public void CancelQuickCommandSequence()
    {
        try { _sequenceCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    [RelayCommand]
    public async Task SendAllFilteredQuickCommandsAsync()
    {
        if (IsSequenceRunning)
        {
            CancelQuickCommandSequence();
            return;
        }

        var active = _getActiveSession();
        if (active is null || !active.IsConnected)
        {
            _toastService.Show(
                LocalizationService.IsChinese ? "串口未打开，无法发送" : "Port is not open, cannot send",
                ToastKind.Error);
            return;
        }

        var items = FilteredCommands.Select(item => item.ToModel()).ToArray();
        if (items.Length == 0)
        {
            _toastService.Show(
                LocalizationService.IsChinese ? "没有可发送的指令" : "Nothing to send",
                ToastKind.Warn);
            return;
        }

        var targetDoc = active;
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _sequenceCts, cts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch (ObjectDisposedException) { }
        }
        var ct = cts.Token;
        var session = targetDoc.Session;
        var generation = session.ConnectionGeneration;
        void StopOnDisconnect(object? sender, SessionConnectionState state)
        {
            if (state == SessionConnectionState.Connected) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        session.StateChanged += StopOnDisconnect;

        IsSequenceRunning = true;
        try
        {
            for (var i = 0; i < items.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (!targetDoc.IsConnected || !_isSessionAlive(targetDoc) || session.ConnectionGeneration != generation)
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
                    var rollingLock = new Lock();
                    var decoder = Encoding.UTF8.GetDecoder();
                    var tail = string.Empty;
                    handler = (payload, slices, direction) =>
                    {
                        if (direction != FrameDirection.Rx || payload.Length == 0 || waitTcs.Task.IsCompleted) return;
                        using (rollingLock.EnterScope())
                        {
                            // Decode across batch boundaries, and search before trimming a large batch.
                            Span<char> chars = stackalloc char[1024];
                            while (!payload.IsEmpty)
                            {
                                decoder.Convert(payload, chars, false, out var consumed, out var written, out _);
                                var text = string.Concat(tail, chars[..written]);
                                if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                                {
                                    waitTcs.TrySetResult(true);
                                    break;
                                }
                                tail = text[Math.Max(0, text.Length - keyword.Length + 1)..];
                                payload = payload[consumed..];
                            }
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
                        recordHistory: true, expectedConnection: generation, cancellationToken: ct);
                    ct.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(targetDoc.SendErrorText))
                    {
                        _toastService.Show($"步骤 {i + 1} 发送失败：{targetDoc.SendErrorText}", ToastKind.Error);
                        return;
                    }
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
                        await Task.Delay(50, ct);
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

            _toastService.Show($"已依次发送 {items.Length} 条指令", ToastKind.Success);
        }
        catch (OperationCanceledException)
        {
            _toastService.Show("已中止批量顺序发送", ToastKind.Info);
        }
        finally
        {
            session.StateChanged -= StopOnDisconnect;
            Interlocked.CompareExchange(ref _sequenceCts, null, cts);
            cts.Dispose();
            IsSequenceRunning = false;
            SequenceStatusText = string.Empty;
        }
    }

    [RelayCommand]
    public async Task SendQuickCommandAsync(QuickCommandItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var active = _getActiveSession();
        if (active is null || !active.IsConnected)
        {
            _toastService.Show(
                LocalizationService.IsChinese ? "串口未打开，无法发送" : "Port is not open, cannot send",
                ToastKind.Error);
            return;
        }

        byte[] encoded;
        try
        {
            encoded = PayloadCodec.EncodeSendPayload(
                item.Payload,
                item.IsHex,
                item.EnableEscape,
                item.LineEnding,
                item.ChecksumMode);
            if (encoded.Length == 0)
            {
                _toastService.Show(
                    LocalizationService.IsChinese ? "指令内容不能为空" : "Command body cannot be empty",
                    ToastKind.Error);
                return;
            }
        }
        catch (Exception ex)
        {
            _toastService.Show(
                (LocalizationService.IsChinese ? "指令内容有问题：" : "Bad command body: ") + ex.Message,
                ToastKind.Error);
            return;
        }

        await active.SendCustomPayloadAsync(
            item.Payload,
            item.IsHex,
            item.EnableEscape,
            item.LineEnding,
            item.ChecksumMode,
            recordHistory: true);

        if (string.IsNullOrEmpty(active.SendErrorText))
        {
            _toastService.Show($"{item.DisplayName} → {encoded.Length}B", ToastKind.Success);
        }
        else
        {
            _toastService.Show(active.SendErrorText, ToastKind.Error);
        }
    }

    [RelayCommand]
    public void DeleteQuickCommand(QuickCommandItemViewModel? item)
    {
        if (item is not null && Commands.Remove(item))
        {
            if (ReferenceEquals(_editingCommand, item))
            {
                CancelEditor();
            }

            RefreshFiltered();
            _saveSettings();
            _toastService.Show(
                LocalizationService.IsChinese
                    ? $"已删除「{item.DisplayName}」"
                    : $"Deleted \"{item.DisplayName}\"",
                ToastKind.Info);
        }
    }

    [RelayCommand]
    public async Task ExportQuickCommandsAsync()
    {
        if (_dialogService is null)
        {
            return;
        }

        try
        {
            var path = await _dialogService.PickSaveFileAsync(
                LocalizationService.IsChinese ? "导出快捷指令为 JSON" : "Export Quick Commands as JSON",
                "hagemi-commands.json",
                "json");
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            await File.WriteAllTextAsync(path, ExportToJson(), Encoding.UTF8);
            _toastService.Show(
                (LocalizationService.IsChinese ? "已导出到 " : "Exported to ") + Path.GetFileName(path),
                ToastKind.Success);
        }
        catch (Exception ex)
        {
            _toastService.Show(
                (LocalizationService.IsChinese ? "导出失败：" : "Export failed: ") + ex.Message,
                ToastKind.Error);
        }
    }

    [RelayCommand]
    public async Task ImportQuickCommandsAsync()
    {
        if (_dialogService is null)
        {
            return;
        }

        try
        {
            var path = await _dialogService.PickOpenFileAsync(
                LocalizationService.IsChinese ? "从 JSON 文件导入快捷指令" : "Import Quick Commands from JSON",
                JsonFileFilters);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return;
            }

            var json = await File.ReadAllTextAsync(path, Encoding.UTF8);
            var added = ImportFromJson(json);
            if (added <= 0)
            {
                _toastService.Show(
                    LocalizationService.IsChinese ? "文件里没有可导入的指令" : "No commands to import in that file",
                    ToastKind.Warn);
                return;
            }

            _toastService.Show(
                LocalizationService.IsChinese ? $"已导入 {added} 条指令" : $"Imported {added} command(s)",
                ToastKind.Success);
        }
        catch (Exception ex)
        {
            _toastService.Show(
                (LocalizationService.IsChinese ? "导入失败：" : "Import failed: ") + ex.Message,
                ToastKind.Error);
        }
    }

    /// <summary>
    /// Serializes all quick commands into a versioned portable JSON document.
    /// </summary>
    public string ExportToJson()
    {
        var itemsArray = new JsonArray();
        foreach (var cmd in Commands)
        {
            var obj = new JsonObject
            {
                ["id"] = cmd.Id,
                ["name"] = cmd.Name,
                ["payload"] = cmd.Payload,
                ["body"] = cmd.Payload,
                ["isHex"] = cmd.IsHex,
                ["mode"] = cmd.IsHex ? "hex" : "ascii",
                ["lineEnding"] = cmd.LineEnding,
                ["eol"] = cmd.LineEnding.ToLowerInvariant(),
                ["groupName"] = cmd.GroupName,
                ["group"] = cmd.GroupName,
            };
            if (cmd.EnableEscape)
            {
                obj["enableEscape"] = true;
            }
            if (cmd.HasChecksumTag)
            {
                obj["checksumMode"] = cmd.ChecksumMode;
            }
            if (cmd.HasWaitKeyword)
            {
                obj["waitForKeyword"] = cmd.WaitForKeyword;
                obj["waitTimeoutMs"] = cmd.WaitTimeoutMs;
            }

            itemsArray.Add(obj);
        }

        var root = new JsonObject
        {
            ["version"] = 1,
            ["items"] = itemsArray,
        };
        return root.ToJsonString(ExportJsonOptions);
    }

    /// <summary>
    /// Imports commands from either <c>{ "version": 1, "items": [...] }</c> or a bare JSON array,
    /// accepting both HaGemiSerial (<c>payload/isHex/lineEnding/groupName</c>) and portable (<c>body/mode/eol/group</c>) fields.
    /// </summary>
    public int ImportFromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        JsonElement listEl;
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            listEl = doc.RootElement;
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object
                 && TryGetPropertyIgnoreCase(doc.RootElement, "items", out var itemsProp)
                 && itemsProp.ValueKind == JsonValueKind.Array)
        {
            listEl = itemsProp;
        }
        else
        {
            return 0;
        }

        var added = 0;
        foreach (var raw in listEl.EnumerateArray())
        {
            if (raw.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var payload = ReadString(raw, "payload") ?? ReadString(raw, "body");
            if (string.IsNullOrWhiteSpace(payload))
            {
                continue;
            }

            var isHex = ReadBool(raw, "isHex")
                ?? string.Equals(ReadString(raw, "mode"), "hex", StringComparison.OrdinalIgnoreCase);
            var lineEnding = QuickCommandItemViewModel.NormalizeLineEnding(
                ReadString(raw, "lineEnding") ?? ReadString(raw, "eol") ?? (isHex ? "None" : "CRLF"));
            var group = (ReadString(raw, "groupName") ?? ReadString(raw, "group") ?? string.Empty).Trim();
            var rawName = ReadString(raw, "name")?.Trim();
            var name = string.IsNullOrEmpty(rawName)
                ? (payload.Length > 16 ? payload[..16] : payload)
                : rawName;
            var enableEscape = ReadBool(raw, "enableEscape") ?? false;
            var checksumMode = ReadString(raw, "checksumMode") ?? "None";
            var waitKeyword = ReadString(raw, "waitForKeyword")?.Trim() ?? string.Empty;
            var waitTimeoutMs = ReadInt(raw, "waitTimeoutMs") ?? 1000;

            Commands.Add(new QuickCommandItemViewModel(new QuickCommandItem
            {
                Id = Guid.NewGuid().ToString("N"),
                GroupName = group,
                Name = name,
                Payload = payload,
                IsHex = isHex,
                LineEnding = lineEnding,
                EnableEscape = enableEscape,
                ChecksumMode = checksumMode,
                WaitForKeyword = waitKeyword,
                WaitTimeoutMs = Math.Clamp(waitTimeoutMs, 100, 30_000),
            }));
            added++;
        }

        if (added > 0)
        {
            RefreshFiltered();
            _saveSettings();
        }

        return added;
    }

    public void RefreshFiltered()
    {
        var q = SearchQuery?.Trim() ?? string.Empty;
        var matched = new List<QuickCommandItemViewModel>();
        foreach (var item in Commands)
        {
            if (string.IsNullOrEmpty(q)
                || item.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.GroupName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Payload.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(item);
            }
        }

        // Group by trimmed GroupName, sorting named groups alphabetically and ungrouped ("") last.
        var byGroup = new Dictionary<string, List<QuickCommandItemViewModel>>(StringComparer.Ordinal);
        foreach (var item in matched)
        {
            var key = item.GroupName?.Trim() ?? string.Empty;
            if (!byGroup.TryGetValue(key, out var bucket))
            {
                bucket = [];
                byGroup[key] = bucket;
            }

            bucket.Add(item);
        }

        var orderedKeys = byGroup.Keys
            .OrderBy(k => string.IsNullOrEmpty(k) ? 1 : 0)
            .ThenBy(k => k, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        FilteredCommands.Clear();
        GroupedFilteredCommands.Clear();

        for (var i = 0; i < orderedKeys.Count; i++)
        {
            var key = orderedKeys[i];
            var bucket = byGroup[key];
            GroupedFilteredCommands.Add(new QuickCommandGroupViewModel(key, isFirstGroup: i == 0, bucket));
            foreach (var item in bucket)
            {
                FilteredCommands.Add(item);
            }
        }

        OnPropertyChanged(nameof(HasCommands));
        OnPropertyChanged(nameof(HasFilteredCommands));
        OnPropertyChanged(nameof(EmptyStateText));
    }

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _sequenceCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool? ReadBool(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static int? ReadInt(JsonElement obj, string name) =>
        TryGetPropertyIgnoreCase(obj, name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;
}
