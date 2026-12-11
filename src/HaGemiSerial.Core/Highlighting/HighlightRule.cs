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
}

public sealed record HighlightRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "New Rule";
    public string GroupName { get; init; } = "Default";
    public string Pattern { get; init; } = string.Empty;
    public HighlightMatchMode MatchMode { get; init; } = HighlightMatchMode.PlainText;
    public bool CaseSensitive { get; init; }
    public HighlightScope Scope { get; init; } = HighlightScope.MatchedText;
    public string ForegroundHex { get; init; } = "#FF6B6B";
    public string BackgroundHex { get; init; } = "#33FF6B6B";
    public bool IsBold { get; init; } = true;
    public bool IsEnabled { get; init; } = true;
    public int Priority { get; init; }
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
