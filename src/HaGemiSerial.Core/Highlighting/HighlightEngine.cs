using System.Text.RegularExpressions;

namespace HaGemiSerial.Core.Highlighting;

/// <summary>
/// High-performance keyword highlighting engine designed to run ONLY on visible terminal rows (~30–60 lines/frame).
/// Precompiles regular expressions with strict ReDoS match timeouts (20ms).
/// </summary>
public sealed class HighlightEngine
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(20);
    private const int CircuitBreakerTimeoutLimit = 3;

    private sealed class CompiledRule(HighlightRule rule, Regex? compiledRegex, StringComparison comparison)
    {
        public HighlightRule Rule { get; } = rule;
        public Regex? CompiledRegex { get; } = compiledRegex;
        public StringComparison Comparison { get; } = comparison;
        private int _timeoutCount;

        public bool IsTripped => Volatile.Read(ref _timeoutCount) >= CircuitBreakerTimeoutLimit;
        public bool RecordTimeout() => Interlocked.Increment(ref _timeoutCount) == CircuitBreakerTimeoutLimit;
        public void ResetTimeouts()
        {
            if (Volatile.Read(ref _timeoutCount) != 0)
            {
                Volatile.Write(ref _timeoutCount, 0);
            }
        }
    }

    private sealed record EngineSnapshot(bool IsEnabled, CompiledRule[] HighlightRules, CompiledRule[] FilterRules);

    private volatile EngineSnapshot _snapshot = new(true, [], []);

    private long _version;
    public long Version => Volatile.Read(ref _version);

    public bool IsEnabled
    {
        get => _snapshot.IsEnabled;
        set
        {
            while (true)
            {
                var cur = _snapshot;
                if (cur.IsEnabled == value)
                {
                    return;
                }

                var updated = cur with { IsEnabled = value };
                if (ReferenceEquals(Interlocked.CompareExchange(ref _snapshot, updated, cur), cur))
                {
                    Interlocked.Increment(ref _version);
                    return;
                }
            }
        }
    }

    public bool HasActiveFilters
    {
        get
        {
            var snap = _snapshot;
            return snap.IsEnabled && snap.FilterRules.Length > 0;
        }
    }

    public static IReadOnlyList<HighlightRule> CreateDefaultRules() =>
    [
        new HighlightRule
        {
            Name = "ERROR / FAIL",
            GroupName = "Log Levels",
            Pattern = @"\b(ERROR|FAIL|FATAL|EXCEPTION|ERR)\b",
            MatchMode = HighlightMatchMode.Regex,
            CaseSensitive = false,
            Scope = HighlightScope.WholeLine,
            ForegroundHex = "#FF7B72",
            BackgroundHex = "#28F85149",
            IsBold = true,
            IsEnabled = true,
            Priority = 100,
        },
        new HighlightRule
        {
            Name = "WARN",
            GroupName = "Log Levels",
            Pattern = @"\b(WARN|WARNING|TIMEOUT)\b",
            MatchMode = HighlightMatchMode.Regex,
            CaseSensitive = false,
            Scope = HighlightScope.MatchedText,
            ForegroundHex = "#F2CC60",
            BackgroundHex = "#2AD29922",
            IsBold = true,
            IsEnabled = true,
            Priority = 80,
        },
        new HighlightRule
        {
            Name = "OK / PASS",
            GroupName = "Log Levels",
            Pattern = @"\b(OK|PASS|SUCCESS|READY)\b",
            MatchMode = HighlightMatchMode.Regex,
            CaseSensitive = false,
            Scope = HighlightScope.MatchedText,
            ForegroundHex = "#56D364",
            BackgroundHex = "#243FB950",
            IsBold = true,
            IsEnabled = true,
            Priority = 60,
        },
        new HighlightRule
        {
            Name = "DEBUG",
            GroupName = "Log Levels",
            Pattern = "[DEBUG]",
            MatchMode = HighlightMatchMode.PlainText,
            CaseSensitive = false,
            Scope = HighlightScope.MatchedText,
            ForegroundHex = "#79C0FF",
            BackgroundHex = "#2258A6FF",
            IsBold = false,
            IsEnabled = true,
            Priority = 40,
        },
    ];

    public int ActiveRuleCount
    {
        get
        {
            var snap = _snapshot;
            return snap.IsEnabled ? snap.HighlightRules.Length + snap.FilterRules.Length : 0;
        }
    }

    public void UpdateRules(IEnumerable<HighlightRule> rules, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var compiledHighlights = new List<CompiledRule>();
        var compiledFilters = new List<CompiledRule>();
        foreach (var rule in rules
            .Where(r => r is not null && r.IsEnabled && !string.IsNullOrEmpty(r.Pattern))
            .OrderByDescending(r => r.Priority))
        {
            CompiledRule? entry = null;
            if (rule.MatchMode == HighlightMatchMode.Regex)
            {
                var rx = TryCreateSafeRegex(rule.Pattern, rule.CaseSensitive);
                if (rx is not null)
                {
                    entry = new CompiledRule(rule, rx, StringComparison.Ordinal);
                }
            }
            else
            {
                var cmp = rule.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                entry = new CompiledRule(rule, null, cmp);
            }

            if (entry is null)
            {
                continue;
            }

            if (rule.Kind == HighlightRuleKind.Filter)
            {
                compiledFilters.Add(entry);
            }
            else
            {
                compiledHighlights.Add(entry);
            }
        }

        _snapshot = new EngineSnapshot(enabled, [.. compiledHighlights], [.. compiledFilters]);
        Interlocked.Increment(ref _version);
    }

    private static Regex? TryCreateSafeRegex(string pattern, bool caseSensitive)
    {
        var baseOpts = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        try
        {
            // Prefer NonBacktracking engine (guaranteed linear-time O(N), immune to catastrophic backtracking)
            return new Regex(pattern, baseOpts | RegexOptions.NonBacktracking, RegexTimeout);
        }
        catch (NotSupportedException)
        {
            // Fall back to standard compiled engine for lookarounds/backreferences, guarded by timeout + circuit-breaker
            try
            {
                return new Regex(pattern, baseOpts | RegexOptions.Compiled, RegexTimeout);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public void UpdateGroups(IEnumerable<HighlightRuleGroup> groups, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(groups);
        var flat = new List<HighlightRule>();
        var priority = 10_000;
        foreach (var g in groups)
        {
            if (g is null || !g.IsEnabled || g.Rules is null)
            {
                continue;
            }

            foreach (var r in g.Rules)
            {
                if (r is not null && r.IsEnabled)
                {
                    flat.Add(r with { GroupName = g.Name, Priority = priority-- });
                }
            }
        }

        UpdateRules(flat, enabled);
    }

    /// <summary>
    /// Evaluates active highlight rules against a single visible line string, writing spans into <paramref name="output"/>.
    /// </summary>
    public void EvaluateLine(string lineText, List<HighlightSpan> output, out HighlightRule? wholeLineRule)
        => EvaluateLine(lineText, output, out wholeLineRule, out _);

    public void EvaluateLine(string lineText, List<HighlightSpan> output, out HighlightRule? wholeLineRule, out bool isFilteredOut)
    {
        output.Clear();
        wholeLineRule = null;
        isFilteredOut = false;

        var snap = _snapshot;
        if (!snap.IsEnabled)
        {
            return;
        }

        if (string.IsNullOrEmpty(lineText))
        {
            if (snap.FilterRules.Length > 0)
            {
                isFilteredOut = true;
            }
            return;
        }

        var filters = snap.FilterRules;
        if (filters.Length > 0)
        {
            var matchedFilter = false;
            for (var f = 0; f < filters.Length; f++)
            {
                if (MatchesRule(filters[f], lineText))
                {
                    matchedFilter = true;
                    break;
                }
            }

            if (!matchedFilter)
            {
                isFilteredOut = true;
                return;
            }
        }

        var rules = snap.HighlightRules;
        if (rules.Length == 0)
        {
            return;
        }

        for (var r = 0; r < rules.Length; r++)
        {
            var entry = rules[r];
            var rule = entry.Rule;

            if (entry.CompiledRegex is not null)
            {
                if (entry.IsTripped)
                {
                    continue;
                }

                try
                {
                    var match = entry.CompiledRegex.Match(lineText);
                    entry.ResetTimeouts();
                    if (!match.Success)
                    {
                        continue;
                    }

                    if (rule.Scope is HighlightScope.WholeLine or HighlightScope.WholeLineText)
                    {
                        wholeLineRule ??= rule;
                        continue;
                    }

                    var count = 0;
                    while (match.Success && count < 64)
                    {
                        if (match.Length > 0)
                        {
                            output.Add(new HighlightSpan(
                                match.Index,
                                match.Length,
                                rule.ForegroundHex,
                                rule.BackgroundHex,
                                rule.IsBold,
                                false));
                        }

                        match = match.NextMatch();
                        count++;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    if (entry.RecordTimeout()) Interlocked.Increment(ref _version);
                }
            }
            else
            {
                var pattern = rule.Pattern;
                var idx = lineText.IndexOf(pattern, 0, entry.Comparison);
                if (idx < 0)
                {
                    continue;
                }

                if (rule.Scope is HighlightScope.WholeLine or HighlightScope.WholeLineText)
                {
                    wholeLineRule ??= rule;
                    continue;
                }

                var count = 0;
                while (idx >= 0 && count < 64)
                {
                    output.Add(new HighlightSpan(
                        idx,
                        pattern.Length,
                        rule.ForegroundHex,
                        rule.BackgroundHex,
                        rule.IsBold,
                        false));
                    idx = lineText.IndexOf(pattern, idx + pattern.Length, entry.Comparison);
                    count++;
                }
            }
        }
    }

    private bool MatchesRule(CompiledRule entry, string lineText)
    {
        if (entry.CompiledRegex is not null)
        {
            if (entry.IsTripped)
            {
                return false;
            }

            try
            {
                var matched = entry.CompiledRegex.IsMatch(lineText);
                entry.ResetTimeouts();
                return matched;
            }
            catch (RegexMatchTimeoutException)
            {
                if (entry.RecordTimeout()) Interlocked.Increment(ref _version);
                return false;
            }
        }

        return lineText.IndexOf(entry.Rule.Pattern, 0, entry.Comparison) >= 0;
    }
}
