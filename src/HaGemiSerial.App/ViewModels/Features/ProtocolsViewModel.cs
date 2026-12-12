using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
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
    private readonly ProtocolParserEngine _protocolParser;
    private readonly AutoResponderService _autoResponder;
    private readonly Action _saveSettings;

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

    public void LoadFrom(AppSettings settings)
    {
        _protocolParser.UpdateRules(settings.ProtocolRules);
        AutoReplyRules.Clear();
        foreach (var ar in settings.AutoReplyRules)
        {
            AutoReplyRules.Add(new AutoReplyRuleItemViewModel(ar));
        }

        ApplyToEngine();
    }

    public List<AutoReplyRuleConfig> ExportAutoReplyModels() => [.. AutoReplyRules.Select(r => r.ToModel())];

    public void RefreshTriggerCount() => AutoReplyTriggerCount = _autoResponder.TotalTriggered;

    public void OnParsedFrameReceived(ParsedFrameResult parsed)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var stamp = parsed.TimestampLocal.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            var crc = parsed.ChecksumValid ? "OK" : "BAD";
            foreach (var f in parsed.Fields)
            {
                var val = string.IsNullOrEmpty(f.Unit) ? f.DisplayValue : $"{f.DisplayValue} {f.Unit}";
                ParsedFields.Insert(0, new ParsedFieldRowDisplay(stamp, parsed.RuleName, f.Name, val, f.RawHex, crc));
            }

            while (ParsedFields.Count > 200)
            {
                ParsedFields.RemoveAt(ParsedFields.Count - 1);
            }
        }, DispatcherPriority.Background);
    }

    [RelayCommand]
    public void AddAutoReplyRule()
    {
        AutoReplyRules.Add(new AutoReplyRuleItemViewModel(new AutoReplyRuleConfig
        {
            Name = "Script Echo Rule",
            IsEnabled = true,
            MatchMode = "PlainText",
            MatchPattern = "STATUS",
            DelayMs = 10,
            UseScript = true,
            ScriptCode = "return 'OK: ' + text.trim() + '\\r\\n';",
            MaxTriggersPerSecond = 10,
        }));

        ApplyToEngine();
        _saveSettings();
    }

    [RelayCommand]
    public void DeleteAutoReplyRule(AutoReplyRuleItemViewModel? item)
    {
        if (item is not null && AutoReplyRules.Remove(item))
        {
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
