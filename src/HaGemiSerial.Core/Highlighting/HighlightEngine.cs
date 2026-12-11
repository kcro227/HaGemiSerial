using System.Text.RegularExpressions;

namespace HaGemiSerial.Core.Highlighting;

/// <summary>
/// High-performance keyword highlighting engine designed to run ONLY on visible terminal rows (~30–60 lines/frame).
/// Precompiles regular expressions with strict ReDoS match timeouts (20ms).
/// </summary>
public sealed class HighlightEngine
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(20);

    private sealed record CompiledRule(HighlightRule Rule, Regex? CompiledRegex, StringComparison Comparison);

    private volatile CompiledRule[] _compiledRules = [];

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

    public int ActiveRuleCount => _compiledRules.Length;

    public void UpdateRules(IEnumerable<HighlightRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var compiled = new List<CompiledRule>();
        foreach (var rule in rules
            .Where(r => r.IsEnabled && !string.IsNullOrEmpty(r.Pattern))
            .OrderByDescending(r => r.Priority))
        {
            if (rule.MatchMode == HighlightMatchMode.Regex)
            {
                try
                {
                    var opts = RegexOptions.Compiled | RegexOptions.CultureInvariant;
                    if (!rule.CaseSensitive)
                    {
                        opts |= RegexOptions.IgnoreCase;
                    }

                    var rx = new Regex(rule.Pattern, opts, RegexTimeout);
                    compiled.Add(new CompiledRule(rule, rx, StringComparison.Ordinal));
                }
                catch (ArgumentException)
                {
                    // Skip malformed regex safely without crashing UI
                }
            }
            else
            {
                var cmp = rule.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                compiled.Add(new CompiledRule(rule, null, cmp));
            }
        }

        _compiledRules = [.. compiled];
    }

    /// <summary>
    /// Evaluates active highlight rules against a single visible line string, writing spans into <paramref name="output"/>.
    /// </summary>
    public void EvaluateLine(string lineText, List<HighlightSpan> output, out HighlightRule? wholeLineRule)
    {
        output.Clear();
        wholeLineRule = null;

        if (string.IsNullOrEmpty(lineText))
        {
            return;
        }

        var rules = _compiledRules;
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
                try
                {
                    var match = entry.CompiledRegex.Match(lineText);
                    if (!match.Success)
                    {
                        continue;
                    }

                    if (rule.Scope == HighlightScope.WholeLine)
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
                    // Protected against catastrophic backtracking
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

                if (rule.Scope == HighlightScope.WholeLine)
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
}
