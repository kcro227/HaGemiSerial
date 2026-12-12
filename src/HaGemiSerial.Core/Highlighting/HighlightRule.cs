namespace HaGemiSerial.Core.Highlighting;

public enum HighlightMatchMode
{
    PlainText = 0,
    Regex = 1,
}

public enum HighlightScope
{
    MatchedText = 0,
    WholeLine = 1,
    WholeLineText = 2,
}

public enum HighlightRuleKind
{
    Highlight = 0,
    Filter = 1,
}

public sealed record HighlightRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "New Rule";
    public string GroupName { get; init; } = "默认";
    public string Pattern { get; init; } = string.Empty;
    public HighlightRuleKind Kind { get; init; } = HighlightRuleKind.Highlight;
    public HighlightMatchMode MatchMode { get; init; } = HighlightMatchMode.PlainText;
    public bool CaseSensitive { get; init; }
    public HighlightScope Scope { get; init; } = HighlightScope.MatchedText;
    public string ForegroundHex { get; init; } = "#F14C4C";
    public string BackgroundHex { get; init; } = string.Empty;
    public bool IsBold { get; init; }
    public bool IsEnabled { get; init; } = true;
    public int Priority { get; init; }
}

public sealed record HighlightRuleGroup
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "默认";
    public bool IsEnabled { get; init; } = true;
    public bool IsCollapsed { get; init; }
    public List<HighlightRule> Rules { get; init; } = [];
}

public readonly record struct HighlightSpan(
    int Start,
    int Length,
    string ForegroundHex,
    string BackgroundHex,
    bool IsBold,
    bool IsWholeLine);

public sealed record HighlightRuleSetExport
{
    public int SchemaVersion { get; init; } = 1;
    public List<HighlightRule> Rules { get; init; } = [];
}
