using System.Text.RegularExpressions;

namespace HaGemiSerial.Core.Routing;

public enum ChannelRuleMatchMode
{
    PlainText = 0,
    Regex = 1,
}

public sealed record ChannelRouteRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Pattern { get; init; } = string.Empty;
    public ChannelRuleMatchMode MatchMode { get; init; } = ChannelRuleMatchMode.PlainText;
    public bool CaseSensitive { get; init; }
    public bool IsEnabled { get; init; } = true;
}

public sealed record ChannelPaneConfig
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Title { get; init; } = string.Empty;
    public double? FontSize { get; init; }
    public List<ChannelRouteRule> Rules { get; init; } = [];
}

public sealed record SessionSplitChannelsConfig
{
    public bool IsEnabled { get; init; }
    public bool IsVertical { get; init; }
    public List<ChannelPaneConfig> Panes { get; init; } = [];
}

/// <summary>
/// Independent rule matcher for single-session multi-window channel routing (#1 catch-all, #2..#N matched panes).
/// Completely decoupled from HighlightEngine so highlight/filter rules never interfere with channel routing.
/// </summary>
public sealed class ChannelRuleRouter
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(20);
    private const int CircuitBreakerTimeoutLimit = 3;

    private sealed class CompiledRule(string pattern, Regex? regex, StringComparison comparison)
    {
        public string Pattern { get; } = pattern;
        public Regex? Regex { get; } = regex;
        public StringComparison Comparison { get; } = comparison;
        private int _timeoutCount;

        public bool IsTripped => Volatile.Read(ref _timeoutCount) >= CircuitBreakerTimeoutLimit;
        public bool RecordTimeout() => Interlocked.Increment(ref _timeoutCount) == CircuitBreakerTimeoutLimit;
    }

    private sealed record RouterSnapshot(CompiledRule[][] Panes);

    private volatile RouterSnapshot _snapshot = new([]);
    private long _version;

    public long Version => Volatile.Read(ref _version);
    public int RulePaneCount => _snapshot.Panes.Length;

    public void UpdatePanes(IReadOnlyList<ChannelPaneConfig> panes)
    {
        ArgumentNullException.ThrowIfNull(panes);
        var compiledPanes = new CompiledRule[panes.Count][];
        for (var i = 0; i < panes.Count; i++)
        {
            var pane = panes[i];
            if (pane?.Rules is not { Count: > 0 } rules)
            {
                compiledPanes[i] = [];
                continue;
            }

            var list = new List<CompiledRule>(rules.Count);
            for (var r = 0; r < rules.Count; r++)
            {
                var rule = rules[r];
                if (rule is null || !rule.IsEnabled || string.IsNullOrEmpty(rule.Pattern))
                {
                    continue;
                }

                if (rule.MatchMode == ChannelRuleMatchMode.Regex)
                {
                    var rx = TryCreateSafeRegex(rule.Pattern, rule.CaseSensitive, out _);
                    if (rx is not null)
                    {
                        list.Add(new CompiledRule(rule.Pattern, rx, StringComparison.Ordinal));
                    }
                }
                else
                {
                    var cmp = rule.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                    list.Add(new CompiledRule(rule.Pattern, null, cmp));
                }
            }

            compiledPanes[i] = [.. list];
        }

        _snapshot = new RouterSnapshot(compiledPanes);
        Interlocked.Increment(ref _version);
    }

    /// <summary>
    /// Validates a single rule pattern without mutating router state.
    /// </summary>
    public static bool ValidatePattern(string? pattern, ChannelRuleMatchMode mode, bool caseSensitive, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(pattern) || mode != ChannelRuleMatchMode.Regex)
        {
            return true;
        }

        return TryCreateSafeRegex(pattern, caseSensitive, out error) is not null;
    }

    /// <summary>
    /// Returns true if <paramref name="lineText"/> should be shown in pane #1 (unmatched by all rule panes #2..#N).
    /// </summary>
    public bool MatchesCatchAll(string lineText)
    {
        var panes = _snapshot.Panes;
        for (var i = 0; i < panes.Length; i++)
        {
            if (MatchesCompiledPane(panes[i], lineText))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="lineText"/> matches any enabled rule in the 0-based rule pane
    /// (0 = #2, 1 = #3, ...).
    /// </summary>
    public bool MatchesPane(int rulePaneIndex, string lineText)
    {
        var panes = _snapshot.Panes;
        if ((uint)rulePaneIndex >= (uint)panes.Length)
        {
            return false;
        }

        return MatchesCompiledPane(panes[rulePaneIndex], lineText);
    }

    private bool MatchesCompiledPane(CompiledRule[] rules, string lineText)
    {
        if (rules.Length == 0 || string.IsNullOrEmpty(lineText))
        {
            return false;
        }

        for (var i = 0; i < rules.Length; i++)
        {
            var entry = rules[i];
            if (entry.Regex is not null)
            {
                if (entry.IsTripped) continue;
                try
                {
                    if (entry.Regex.IsMatch(lineText))
                    {
                        return true;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    if (entry.RecordTimeout()) Interlocked.Increment(ref _version);
                }
            }
            else if (lineText.IndexOf(entry.Pattern, 0, entry.Comparison) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static Regex? TryCreateSafeRegex(string pattern, bool caseSensitive, out string? error)
    {
        error = null;
        var baseOpts = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        try
        {
            return new Regex(pattern, baseOpts | RegexOptions.NonBacktracking, RegexTimeout);
        }
        catch (NotSupportedException)
        {
            try
            {
                return new Regex(pattern, baseOpts | RegexOptions.Compiled, RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return null;
            }
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return null;
        }
    }
}
