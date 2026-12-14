using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
    private int _pendingCount;

    public ProtocolsViewModel(
        ProtocolParserEngine protocolParser,
        AutoResponderService autoResponder,
        Action saveSettings)
    {
        _protocolParser = protocolParser;
        _autoResponder = autoResponder;
        _saveSettings = saveSettings;
    }

    public ObservableCollection<AutoReplyRuleItemViewModel> AutoReplyRules { get; } = [];
    public ObservableCollection<ParsedFieldRowDisplay> ParsedFields { get; } = [];

    [ObservableProperty] private long _autoReplyTriggerCount;

    private bool _suppressRuleSync;

    public void LoadFrom(AppSettings settings)
    {
        _suppressRuleSync = true;
        try
        {
            _protocolParser.UpdateRules(settings.ProtocolRules);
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
        var drained = 0;
        while (drained < 40 && _pendingParsedFrames.TryDequeue(out var parsed))
        {
            Interlocked.Decrement(ref _pendingCount);
            drained++;
            var stamp = parsed.TimestampLocal.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var crc = parsed.ChecksumValid ? "OK" : "BAD";
            foreach (var f in parsed.Fields)
            {
                var val = string.IsNullOrEmpty(f.Unit) ? f.DisplayValue : $"{f.DisplayValue} {f.Unit}";
                ParsedFields.Insert(0, new ParsedFieldRowDisplay(stamp, parsed.RuleName, f.Name, val, f.RawHex, crc));
            }
        }

        while (ParsedFields.Count > 200)
        {
            ParsedFields.RemoveAt(ParsedFields.Count - 1);
        }
    }

    [RelayCommand]
    public void AddAutoReplyRule()
    {
        var item = new AutoReplyRuleItemViewModel(new AutoReplyRuleConfig
        {
            Name = "Script Echo Rule",
            IsEnabled = true,
            MatchMode = "PlainText",
            MatchPattern = "STATUS",
            DelayMs = 10,
            UseScript = true,
            ScriptCode = "return 'OK: ' + text.trim() + '\\r\\n';",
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
    public void ClearParsedFields() => ParsedFields.Clear();

    public void ApplyToEngine() => _autoResponder.UpdateRules(AutoReplyRules.Select(r => r.ToModel()));
}
