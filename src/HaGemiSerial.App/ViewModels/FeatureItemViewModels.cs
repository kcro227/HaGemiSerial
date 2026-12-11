using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using HaGemiSerial.App.Services;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Highlighting;

namespace HaGemiSerial.App.ViewModels;

public sealed partial class HighlightRuleItemViewModel : ObservableObject
{
    public string Id { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _groupName;
    [ObservableProperty] private string _pattern;
    [ObservableProperty] private HighlightMatchMode _matchMode;
    [ObservableProperty] private bool _caseSensitive;
    [ObservableProperty] private HighlightScope _scope;
    [ObservableProperty] private string _foregroundHex;
    [ObservableProperty] private string _backgroundHex;
    [ObservableProperty] private bool _isBold;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private int _priority;

    public static HighlightMatchMode[] MatchModes { get; } = Enum.GetValues<HighlightMatchMode>();
    public static HighlightScope[] Scopes { get; } = Enum.GetValues<HighlightScope>();

    public IBrush ForegroundSwatch => new SolidColorBrush(ThemeService.TryParseColor(ForegroundHex, Color.Parse("#FF7B72")));
    public IBrush BackgroundSwatch => new SolidColorBrush(ThemeService.TryParseColor(BackgroundHex, Color.Parse("#28F85149")));

    public HighlightRuleItemViewModel(HighlightRule rule)
    {
        Id = rule.Id;
        _name = rule.Name;
        _groupName = rule.GroupName;
        _pattern = rule.Pattern;
        _matchMode = rule.MatchMode;
        _caseSensitive = rule.CaseSensitive;
        _scope = rule.Scope;
        _foregroundHex = rule.ForegroundHex;
        _backgroundHex = rule.BackgroundHex;
        _isBold = rule.IsBold;
        _isEnabled = rule.IsEnabled;
        _priority = rule.Priority;
    }

    partial void OnForegroundHexChanged(string value) => OnPropertyChanged(nameof(ForegroundSwatch));
    partial void OnBackgroundHexChanged(string value) => OnPropertyChanged(nameof(BackgroundSwatch));

    public HighlightRule ToModel() => new()
    {
        Id = Id,
        Name = Name,
        GroupName = GroupName,
        Pattern = Pattern,
        MatchMode = MatchMode,
        CaseSensitive = CaseSensitive,
        Scope = Scope,
        ForegroundHex = ForegroundHex,
        BackgroundHex = BackgroundHex,
        IsBold = IsBold,
        IsEnabled = IsEnabled,
        Priority = Priority,
    };
}

public sealed partial class QuickCommandItemViewModel : ObservableObject
{
    public string Id { get; }

    [ObservableProperty] private string _groupName;
    [ObservableProperty] private string _name;
    [ObservableProperty] private string _payload;
    [ObservableProperty] private bool _isHex;
    [ObservableProperty] private string _lineEnding;
    [ObservableProperty] private bool _enableEscape;
    [ObservableProperty] private string _checksumMode;

    public QuickCommandItemViewModel(QuickCommandItem item)
    {
        Id = item.Id;
        _groupName = item.GroupName;
        _name = item.Name;
        _payload = item.Payload;
        _isHex = item.IsHex;
        _lineEnding = item.LineEnding;
        _enableEscape = item.EnableEscape;
        _checksumMode = item.ChecksumMode;
    }

    public string FormatBadge => IsHex ? "HEX" : "ASCII";

    public QuickCommandItem ToModel() => new()
    {
        Id = Id,
        GroupName = GroupName,
        Name = Name,
        Payload = Payload,
        IsHex = IsHex,
        LineEnding = LineEnding,
        EnableEscape = EnableEscape,
        ChecksumMode = ChecksumMode,
    };
}

public sealed partial class AutoReplyRuleItemViewModel : ObservableObject
{
    public string Id { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private string _matchMode;
    [ObservableProperty] private string _matchPattern;
    [ObservableProperty] private int _delayMs;
    [ObservableProperty] private bool _useScript;
    [ObservableProperty] private string _replyPayload;
    [ObservableProperty] private bool _replyIsHex;
    [ObservableProperty] private string _scriptCode;
    [ObservableProperty] private int _maxTriggersPerSecond;

    public static string[] MatchModes { get; } = ["PlainText", "Hex", "Regex"];

    public AutoReplyRuleItemViewModel(AutoReplyRuleConfig cfg)
    {
        Id = cfg.Id;
        _name = cfg.Name;
        _isEnabled = cfg.IsEnabled;
        _matchMode = cfg.MatchMode;
        _matchPattern = cfg.MatchPattern;
        _delayMs = cfg.DelayMs;
        _useScript = cfg.UseScript;
        _replyPayload = cfg.ReplyPayload;
        _replyIsHex = cfg.ReplyIsHex;
        _scriptCode = cfg.ScriptCode;
        _maxTriggersPerSecond = cfg.MaxTriggersPerSecond;
    }

    public AutoReplyRuleConfig ToModel() => new()
    {
        Id = Id,
        Name = Name,
        IsEnabled = IsEnabled,
        MatchMode = MatchMode,
        MatchPattern = MatchPattern,
        DelayMs = DelayMs,
        UseScript = UseScript,
        ReplyPayload = ReplyPayload,
        ReplyIsHex = ReplyIsHex,
        ScriptCode = ScriptCode,
        MaxTriggersPerSecond = MaxTriggersPerSecond,
    };
}

public sealed record ParsedFieldRowDisplay(
    string Time,
    string RuleName,
    string FieldName,
    string ValueWithUnit,
    string RawHex,
    string CrcStatus);
