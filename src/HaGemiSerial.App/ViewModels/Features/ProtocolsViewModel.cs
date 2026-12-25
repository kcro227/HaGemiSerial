using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Parsing;

namespace HaGemiSerial.App.ViewModels.Features;

/// <summary>
/// Owns protocol parser live field table and auto-reply / Jint script rule management.
/// </summary>
public sealed partial class ProtocolsViewModel : ViewModelBase
{
    private const int MaxPendingParsedFrames = 200;
    private readonly ProtocolParserEngine _protocolParser;
    private readonly AutoResponderService _autoResponder;
    private readonly Action _saveSettings;
    private readonly ConcurrentQueue<ParsedFrameResult> _pendingParsedFrames = new();
    private readonly Stack<ParsedFrameResult> _drainFramesScratch = new(MaxPendingParsedFrames);
    private readonly List<ParsedFieldRowDisplay> _drainRowsScratch = new(MaxPendingParsedFrames);
    private int _pendingCount;

    public ProtocolsViewModel(
        ProtocolParserEngine protocolParser,
        AutoResponderService autoResponder,
        Action saveSettings,
        IDialogService dialogs)
    {
        _protocolParser = protocolParser;
        _autoResponder = autoResponder;
        _saveSettings = saveSettings;
        _dialogs = dialogs;
    }

    public ObservableCollection<AutoReplyRuleItemViewModel> AutoReplyRules { get; } = [];
    public ObservableCollection<ParsedFieldRowDisplay> ParsedFields { get; } = [];
    public bool HasPendingParsedFields => !_pendingParsedFrames.IsEmpty;

    [ObservableProperty] private long _autoReplyTriggerCount;

    private bool _suppressRuleSync;

    public void LoadFrom(AppSettings settings)
    {
        _suppressRuleSync = true;
        try
        {
            Rules.Clear();
            foreach (var rule in settings.ProtocolRules) Rules.Add(rule);
            _protocolParser.UpdateRules(Rules);
            ResetPreview();
            ClearParsedFields();
            foreach (var existing in AutoReplyRules)
            {
                existing.PropertyChanged -= OnAutoReplyRuleItemChanged;
            }
            AutoReplyRules.Clear();
            foreach (var ar in settings.AutoReplyRules)
            {
                var item = new AutoReplyRuleItemViewModel(ar);
                item.PropertyChanged += OnAutoReplyRuleItemChanged;
                AutoReplyRules.Add(item);
            }
        }
        finally
        {
            _suppressRuleSync = false;
        }

        ApplyToEngine();
    }

    private void OnAutoReplyRuleItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressRuleSync) return;
        ApplyToEngine();
        _saveSettings();
    }

    public List<AutoReplyRuleConfig> ExportAutoReplyModels() => [.. AutoReplyRules.Select(r => r.ToModel())];

    public void RefreshTriggerCount() => AutoReplyTriggerCount = _autoResponder.TotalTriggered;

    public void OnParsedFrameReceived(ParsedFrameResult parsed)
    {
        // Enqueue before incrementing so _pendingCount never drifts if UI drains concurrently.
        _pendingParsedFrames.Enqueue(parsed);
        if (Interlocked.Increment(ref _pendingCount) > MaxPendingParsedFrames
            && _pendingParsedFrames.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _pendingCount);
        }
    }

    public void DrainPendingParsedFields()
    {
        if (_pendingParsedFrames.IsEmpty) return;
        // Bound UI notifications by rows as well as frames. A single plugin may define 64 fields.
        _drainFramesScratch.Clear();
        while (_drainFramesScratch.Count < MaxPendingParsedFrames && _pendingParsedFrames.TryDequeue(out var pending))
        {
            Interlocked.Decrement(ref _pendingCount);
            _drainFramesScratch.Push(pending);
        }

        _drainRowsScratch.Clear();
        foreach (var parsed in _drainFramesScratch)
        {
            var stamp = parsed.TimestampLocal.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var crc = parsed.ChecksumValid ? "OK" : "BAD";
            foreach (var f in parsed.Fields)
            {
                var val = string.IsNullOrEmpty(f.Unit) ? f.DisplayValue : $"{f.DisplayValue} {f.Unit}";
                _drainRowsScratch.Add(new ParsedFieldRowDisplay(stamp, parsed.RuleName, f.Name, val, f.RawHex, crc));
                if (_drainRowsScratch.Count == 200) break;
            }
            if (_drainRowsScratch.Count == 200) break;
        }
        _drainFramesScratch.Clear();

        if (_drainRowsScratch.Count == 0) return;
        if (_drainRowsScratch.Count == 200)
        {
            ParsedFields.Clear();
            for (var i = 0; i < _drainRowsScratch.Count; i++) ParsedFields.Add(_drainRowsScratch[i]);
            _drainRowsScratch.Clear();
            return;
        }

        while (ParsedFields.Count + _drainRowsScratch.Count > 200) ParsedFields.RemoveAt(ParsedFields.Count - 1);
        for (var i = _drainRowsScratch.Count - 1; i >= 0; i--) ParsedFields.Insert(0, _drainRowsScratch[i]);
        _drainRowsScratch.Clear();
    }

    [RelayCommand]
    public void AddAutoReplyRule()
    {
        var item = new AutoReplyRuleItemViewModel(new AutoReplyRuleConfig
        {
            Name = "STATUS → OK",
            IsEnabled = false,
            MatchMode = "PlainText",
            MatchPattern = "STATUS",
            DelayMs = 10,
            UseScript = true,
            ScriptCode = "return 'OK' + '\\r\\n';",
            MaxTriggersPerSecond = 10,
        });
        item.PropertyChanged += OnAutoReplyRuleItemChanged;
        AutoReplyRules.Add(item);

        ApplyToEngine();
        _saveSettings();
    }

    [RelayCommand]
    public void DeleteAutoReplyRule(AutoReplyRuleItemViewModel? item)
    {
        if (item is not null && AutoReplyRules.Remove(item))
        {
            item.PropertyChanged -= OnAutoReplyRuleItemChanged;
            ApplyToEngine();
            _saveSettings();
        }
    }

    [RelayCommand]
    public void ApplyAutoReplyRules()
    {
        ApplyToEngine();
        _saveSettings();
    }

    [RelayCommand]
    public void ClearParsedFields()
    {
        // Drop the bounded backlog too, otherwise cleared rows reappear on the next UI tick.
        var backlog = Math.Min(MaxPendingParsedFrames, Volatile.Read(ref _pendingCount));
        for (var i = 0; i < backlog && _pendingParsedFrames.TryDequeue(out _); i++)
            Interlocked.Decrement(ref _pendingCount);
        ParsedFields.Clear();
    }

    [ObservableProperty] private bool _hasInvalidReplies;

    public void ApplyToEngine()
    {
        _autoResponder.UpdateRules(AutoReplyRules.Select(r => r.ToModel()));
        HasInvalidReplies = _autoResponder.ActiveRuleCount != AutoReplyRules.Count(r => r.IsEnabled);
    }
}
