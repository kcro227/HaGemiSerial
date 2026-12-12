using System.Collections.ObjectModel;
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
    [ObservableProperty] private HighlightRuleKind _kind;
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

    private IBrush _foregroundSwatch;
    private IBrush _backgroundSwatch;
    public IBrush ForegroundSwatch => _foregroundSwatch;
    public IBrush BackgroundSwatch => _backgroundSwatch;
    public string DisplayPattern => string.IsNullOrEmpty(Pattern) ? "(空)" : Pattern;
    public string ToggleGlyph => IsEnabled ? "●" : "○";
    public double ItemOpacity => IsEnabled ? 1.0 : 0.48;

    public string SummaryText
    {
        get
        {
            var bits = new List<string>(4)
            {
                Kind == HighlightRuleKind.Filter ? "过滤：只显示匹配行" : "高亮",
            };
            if (Kind != HighlightRuleKind.Filter)
            {
                if (Scope == HighlightScope.WholeLine) bits.Add("整行底色");
                else if (Scope == HighlightScope.WholeLineText) bits.Add("整行字体");
            }
            if (MatchMode == HighlightMatchMode.Regex) bits.Add("正则");
            if (CaseSensitive) bits.Add("区分大小写");
            return string.Join(" · ", bits);
        }
    }

    public HighlightRuleItemViewModel(HighlightRule rule)
    {
        Id = rule.Id;
        _name = rule.Name;
        _groupName = rule.GroupName;
        _pattern = rule.Pattern;
        _kind = rule.Kind;
        _matchMode = rule.MatchMode;
        _caseSensitive = rule.CaseSensitive;
        _scope = rule.Scope;
        _foregroundHex = rule.ForegroundHex;
        _backgroundHex = rule.BackgroundHex;
        _isBold = rule.IsBold;
        _isEnabled = rule.IsEnabled;
        _priority = rule.Priority;
        _foregroundSwatch = new SolidColorBrush(ThemeService.TryParseColor(rule.ForegroundHex, Color.Parse("#F14C4C")));
        _backgroundSwatch = new SolidColorBrush(ThemeService.TryParseColor(rule.BackgroundHex, Color.Parse("#28F14C4C")));
    }

    partial void OnForegroundHexChanged(string value)
    {
        _foregroundSwatch = new SolidColorBrush(ThemeService.TryParseColor(value, Color.Parse("#F14C4C")));
        OnPropertyChanged(nameof(ForegroundSwatch));
    }
    partial void OnBackgroundHexChanged(string value)
    {
        _backgroundSwatch = new SolidColorBrush(ThemeService.TryParseColor(value, Color.Parse("#28F14C4C")));
        OnPropertyChanged(nameof(BackgroundSwatch));
    }
    partial void OnPatternChanged(string value) => OnPropertyChanged(nameof(DisplayPattern));
    partial void OnKindChanged(HighlightRuleKind value) => OnPropertyChanged(nameof(SummaryText));
    partial void OnScopeChanged(HighlightScope value) => OnPropertyChanged(nameof(SummaryText));
    partial void OnMatchModeChanged(HighlightMatchMode value) => OnPropertyChanged(nameof(SummaryText));
    partial void OnCaseSensitiveChanged(bool value) => OnPropertyChanged(nameof(SummaryText));
    partial void OnIsEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(ToggleGlyph));
        OnPropertyChanged(nameof(ItemOpacity));
    }

    public HighlightRule ToModel() => new()
    {
        Id = Id,
        Name = Name,
        GroupName = GroupName,
        Pattern = Pattern,
        Kind = Kind,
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

public sealed partial class HighlightRuleGroupViewModel : ObservableObject
{
    public string Id { get; }

    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _isCollapsed;
    [ObservableProperty] private bool _isRenaming;
    [ObservableProperty] private string _renameDraft = string.Empty;

    public ObservableCollection<HighlightRuleItemViewModel> Rules { get; } = [];

    public string RuleCountText => $"{Rules.Count} 条";
    public bool HasRules => Rules.Count > 0;
    public bool IsEmpty => Rules.Count == 0;
    public bool IsExpanded => !IsCollapsed;
    public string ChevronGlyph => IsCollapsed ? "›" : "⌄";

    public HighlightRuleGroupViewModel(HighlightRuleGroup group)
    {
        Id = group.Id;
        _name = string.IsNullOrWhiteSpace(group.Name) ? "默认" : group.Name;
        _isEnabled = group.IsEnabled;
        _isCollapsed = group.IsCollapsed;
        foreach (var r in group.Rules)
        {
            Rules.Add(new HighlightRuleItemViewModel(r));
        }

        Rules.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(RuleCountText));
            OnPropertyChanged(nameof(HasRules));
            OnPropertyChanged(nameof(IsEmpty));
        };
    }

    partial void OnIsCollapsedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsExpanded));
        OnPropertyChanged(nameof(ChevronGlyph));
    }

    public HighlightRuleGroup ToModel() => new()
    {
        Id = Id,
        Name = Name,
        IsEnabled = IsEnabled,
        IsCollapsed = IsCollapsed,
        Rules = [.. Rules.Select(r => r.ToModel())],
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
    [ObservableProperty] private string _waitForKeyword;
    [ObservableProperty] private int _waitTimeoutMs;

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
        _waitForKeyword = item.WaitForKeyword;
        _waitTimeoutMs = item.WaitTimeoutMs > 0 ? item.WaitTimeoutMs : 1000;
    }

    public string FormatBadge => IsHex ? "HEX" : "ASCII";
    public bool HasWaitKeyword => !string.IsNullOrWhiteSpace(WaitForKeyword);
    public string WaitHint => HasWaitKeyword ? $"等待 \"{WaitForKeyword}\" ({WaitTimeoutMs}ms)" : string.Empty;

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
        WaitForKeyword = WaitForKeyword,
        WaitTimeoutMs = WaitTimeoutMs,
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
