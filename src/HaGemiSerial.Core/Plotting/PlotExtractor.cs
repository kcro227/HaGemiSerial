using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HaGemiSerial.Core.Plotting;

public enum PlotExtractMode
{
    Auto = 0,
    Regex = 1,
    Delimiter = 2,
    Binary = 3,
    Scanf = 4,
    Json = 5,
}

public sealed record PlotExtractRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = string.Empty;
    public bool IsEnabled { get; init; } = true;
    public PlotExtractMode Mode { get; init; } = PlotExtractMode.Auto;
    public string KeyFilter { get; init; } = string.Empty;
    public string RegexPattern { get; init; } = @"TEMP=(?<temp>[+-]?\d+(?:\.\d+)?)\D+VOLT=(?<volt>[+-]?\d+(?:\.\d+)?)";
    public string ScanfFormat { get; init; } = "TEMP=%fC VOLT=%fV";
    public string JsonPaths { get; init; } = string.Empty;
    public string Delimiter { get; init; } = ",";
    public string ColumnIndices { get; init; } = "0, 1";
    public string ChannelNames { get; init; } = string.Empty;
    public string BinaryHeaderHex { get; init; } = string.Empty;
    public string BinaryFieldSpec { get; init; } = "CH1@0:f32le, CH2@4:f32le";
    public double Scale { get; init; } = 1.0;
    public double Offset { get; init; }

    public PlotExtractorConfig ToSingleRuleConfig() => new()
    {
        Mode = Mode,
        KeyFilter = KeyFilter,
        RegexPattern = RegexPattern,
        ScanfFormat = ScanfFormat,
        JsonPaths = JsonPaths,
        Delimiter = Delimiter,
        ColumnIndices = ColumnIndices,
        ChannelNames = ChannelNames,
        BinaryHeaderHex = BinaryHeaderHex,
        BinaryFieldSpec = BinaryFieldSpec,
        Scale = Scale,
        Offset = Offset,
    };

    public static PlotExtractRule FromLegacyConfig(PlotExtractorConfig config) => new()
    {
        Id = "rule-1",
        Name = string.Empty,
        IsEnabled = true,
        Mode = config.Mode,
        KeyFilter = config.KeyFilter ?? string.Empty,
        RegexPattern = config.RegexPattern ?? string.Empty,
        ScanfFormat = config.ScanfFormat ?? string.Empty,
        JsonPaths = config.JsonPaths ?? string.Empty,
        Delimiter = config.Delimiter ?? ",",
        ColumnIndices = config.ColumnIndices ?? "0, 1",
        ChannelNames = config.ChannelNames ?? string.Empty,
        BinaryHeaderHex = config.BinaryHeaderHex ?? string.Empty,
        BinaryFieldSpec = config.BinaryFieldSpec ?? "CH1@0:f32le, CH2@4:f32le",
        Scale = config.Scale,
        Offset = config.Offset,
    };
}

public sealed record PlotExtractorConfig
{
    public string XAxisMode { get; init; } = "Samples";
    public PlotYRange? FixedRange { get; init; }
    public PlotExtractMode Mode { get; init; } = PlotExtractMode.Auto;
    public string KeyFilter { get; init; } = string.Empty;
    public string RegexPattern { get; init; } = @"TEMP=(?<temp>[+-]?\d+(?:\.\d+)?)\D+VOLT=(?<volt>[+-]?\d+(?:\.\d+)?)";
    public string ScanfFormat { get; init; } = "TEMP=%fC VOLT=%fV";
    public string JsonPaths { get; init; } = string.Empty;
    public string Delimiter { get; init; } = ",";
    public string ColumnIndices { get; init; } = "0, 1";
    public string ChannelNames { get; init; } = string.Empty;
    public string BinaryHeaderHex { get; init; } = string.Empty;
    public string BinaryFieldSpec { get; init; } = "CH1@0:f32le, CH2@4:f32le";
    public double Scale { get; init; } = 1.0;
    public double Offset { get; init; }
    public int MaxPoints { get; init; } = 600;
    public bool ShowPointMarkers { get; init; }
    public double PointMarkerRadius { get; init; } = 2.5;
    public bool ShowAreaFill { get; init; } = true;
    public bool IsStepLine { get; init; }
    public bool IsStackedLayout { get; init; }
    public bool ShowRightEdgeValues { get; init; } = true;
    /// <summary>
    /// Optional list of independent extraction rules evaluated against every incoming frame.
    /// When null or empty, the legacy top-level fields above act as the single enabled rule.
    /// </summary>
    public List<PlotExtractRule>? Rules { get; init; }

    public IReadOnlyList<PlotExtractRule> GetEffectiveRules() =>
        Rules is { Count: > 0 } ? Rules : [PlotExtractRule.FromLegacyConfig(this)];
}

/// <summary>
/// Thread-safe, lock-free-on-RX-hot-path waveform extractor supporting:
/// <list type="bullet">
/// <item><description><see cref="PlotExtractMode.Auto"/>: key:val / key=val (auto-strips trailing units like C/V/mA/%), JSON flat numbers, or plain CSV + optional channel whitelist.</description></item>
/// <item><description><see cref="PlotExtractMode.Regex"/>: named capture groups (?&lt;name&gt;...) or numbered capture groups mapped to custom channel names, compiled with a 100ms ReDoS timeout.</description></item>
/// <item><description><see cref="PlotExtractMode.Delimiter"/>: split by custom delimiter and extract 0-based column indices with optional names.</description></item>
/// <item><description><see cref="PlotExtractMode.Binary"/>: zero-allocation binary/HEX offset extraction (<c>Name@Offset:Type[*Scale][+Offset]</c>) with optional HEX frame header match.</description></item>
/// <item><description><see cref="PlotExtractMode.Scanf"/>: C scanf-style format string with numeric conversions, optional suppressed fields and named placeholders.</description></item>
/// <item><description><see cref="PlotExtractMode.Json"/>: JSON field paths or automatic numeric leaf extraction with stable channel slots.</description></item>
/// </list>
/// </summary>
public sealed class PlotExtractorEngine
{
    private const int MaxTextFrameBytes = 4096;
    private const int MaxSpanStackChars = 512;
    private const int MaxConsecutiveRegexTimeouts = 3;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly string[] DefaultChannelNames = ["CH1", "CH2", "CH3", "CH4", "CH5", "CH6", "CH7", "CH8"];

    private sealed record BinaryFieldDescriptor(
        string Name,
        int ByteOffset,
        string TypeCode,
        int ByteLength,
        double Scale,
        double Offset);

    private enum ScanfNumberBase
    {
        Decimal,
        Hex,
        Auto,
    }

    private sealed record ScanfCaptureDescriptor(
        string? ExplicitName,
        ScanfNumberBase NumberBase);

    private sealed class CompiledPlan
    {
        public PlotExtractorConfig Config { get; init; } = new();
        public HashSet<string>? AutoKeyWhitelist { get; init; }
        public Regex? CompiledRegex { get; init; }
        public string[] RegexNamedGroups { get; init; } = [];
        public ScanfCaptureDescriptor[] ScanfCaptures { get; init; } = [];
        public string[] JsonPaths { get; init; } = [];
        public string[][] JsonPathSegments { get; init; } = [];
        public string[] CustomChannelNames { get; init; } = [];
        public string Delimiter { get; init; } = ",";
        public int[] ColumnIndices { get; init; } = [];
        public string[] DefaultDelimiterColumnNames { get; init; } = [];
        public int MaxColumnIndex { get; init; }
        public byte[] BinaryHeader { get; init; } = [];
        public BinaryFieldDescriptor[] BinaryFields { get; init; } = [];
        public double Scale { get; init; } = 1.0;
        public double Offset { get; init; }
        public string? ValidationError { get; init; }
        public int RegexTimeouts;
        public ConcurrentDictionary<string, int> JsonLeafSlots { get; } = new(StringComparer.Ordinal);
        private readonly object _jsonLeafSlotLock = new();
        private int _nextJsonLeafSlot;
        private readonly Lock _keyInternLock = new();
        private volatile string[] _internedKeys = [];

        public string InternKey(ReadOnlySpan<char> keySpan)
        {
            var snapshot = _internedKeys;
            for (var i = 0; i < snapshot.Length; i++)
            {
                if (keySpan.SequenceEqual(snapshot[i].AsSpan()))
                {
                    return snapshot[i];
                }
            }

            if (snapshot.Length >= 64)
            {
                return keySpan.ToString();
            }

            using (_keyInternLock.EnterScope())
            {
                snapshot = _internedKeys;
                for (var i = 0; i < snapshot.Length; i++)
                {
                    if (keySpan.SequenceEqual(snapshot[i].AsSpan()))
                    {
                        return snapshot[i];
                    }
                }

                var created = keySpan.ToString();
                if (snapshot.Length < 64)
                {
                    var next = new string[snapshot.Length + 1];
                    snapshot.CopyTo(next, 0);
                    next[snapshot.Length] = created;
                    _internedKeys = next;
                }
                return created;
            }
        }

        public int GetOrAddJsonLeafSlot(string path)
        {
            if (JsonLeafSlots.TryGetValue(path, out var slot))
            {
                return slot;
            }

            lock (_jsonLeafSlotLock)
            {
                if (JsonLeafSlots.TryGetValue(path, out slot))
                {
                    return slot;
                }

                if (_nextJsonLeafSlot >= PlotDataBuffer.MaxChannels)
                {
                    JsonLeafSlots[path] = -1;
                    return -1;
                }

                slot = _nextJsonLeafSlot++;
                JsonLeafSlots[path] = slot;
                return slot;
            }
        }
    }

    private sealed class CompiledMultiPlan
    {
        public PlotExtractorConfig Config { get; init; } = new();
        public CompiledPlan[] RulePlans { get; init; } = [];
        public bool[] EnabledFlags { get; init; } = [];
        public string?[] RuleErrors { get; init; } = [];
        public string? ValidationError { get; init; }
        public bool HasTextRule { get; init; }
        public bool HasStringTextRule { get; init; }
        public bool HasBinaryRule { get; init; }
        public bool HasAutoRule { get; init; }
        public bool HasJsonAutoRule { get; init; }
        public bool HasValidEnabledRule { get; init; }
    }

    private CompiledMultiPlan _plan = CompileMulti(new PlotExtractorConfig());

    public PlotExtractorConfig CurrentConfig => Volatile.Read(ref _plan).Config;
    public string? ValidationError => Volatile.Read(ref _plan).ValidationError;
    public bool HasAutoRule => Volatile.Read(ref _plan).HasAutoRule;
    public bool HasJsonAutoRule => Volatile.Read(ref _plan).HasJsonAutoRule;
    public IReadOnlyList<string?> RuleValidationErrors => Volatile.Read(ref _plan).RuleErrors;

    public string? UpdateConfig(PlotExtractorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var compiled = CompileMulti(config);
        Volatile.Write(ref _plan, compiled);
        return compiled.ValidationError;
    }

    [ThreadStatic]
    private static List<(string Name, double Value)>? t_extractScratch;

    public int Extract(ReadOnlySpan<byte> frame, PlotDataBuffer target)
    {
        var scratch = t_extractScratch ??= new List<(string Name, double Value)>(8);
        scratch.Clear();
        Capture().ExtractBatchInto(frame, scratch);
        if (scratch.Count > 0)
        {
            target.FeedBatch(scratch);
        }

        return scratch.Count;
    }

    public ExtractionSnapshot Capture() => new(this);

    public readonly struct ExtractionSnapshot
    {
        private readonly CompiledMultiPlan _plan;

        internal ExtractionSnapshot(PlotExtractorEngine engine) => _plan = Volatile.Read(ref engine._plan);

        public IReadOnlyList<(string Name, double Value)> ExtractBatch(ReadOnlySpan<byte> frame) =>
            ExtractBatchCore(frame, _plan, existing: null) ?? [];

        public void ExtractBatchInto(ReadOnlySpan<byte> frame, List<(string Name, double Value)> destination)
        {
            ArgumentNullException.ThrowIfNull(destination);
            destination.Clear();
            ExtractBatchCore(frame, _plan, existing: destination);
        }
    }

    private static List<(string Name, double Value)>? ExtractBatchCore(
        ReadOnlySpan<byte> frame,
        CompiledMultiPlan? multiPlan,
        List<(string Name, double Value)>? existing)
    {
        if (frame.IsEmpty || multiPlan is null || !multiPlan.HasValidEnabledRule)
        {
            return existing;
        }

        var batch = existing;
        string? decodedText = null;
        var textDecoded = false;
        Span<char> stackChars = stackalloc char[MaxSpanStackChars + 1];
        var stackCharCount = -1;

        for (var i = 0; i < multiPlan.RulePlans.Length; i++)
        {
            if (!multiPlan.EnabledFlags[i]) continue;
            var rulePlan = multiPlan.RulePlans[i];
            if (!string.IsNullOrEmpty(rulePlan.ValidationError)) continue;

            if (rulePlan.Config.Mode == PlotExtractMode.Binary)
            {
                ExtractBinary(frame, rulePlan, target: null, ref batch);
            }
            else if (!multiPlan.HasStringTextRule
                && rulePlan.Config.Mode is PlotExtractMode.Auto or PlotExtractMode.Delimiter
                && frame.Length <= MaxSpanStackChars)
            {
                if (stackCharCount < 0)
                {
                    stackCharCount = Encoding.UTF8.GetChars(frame, stackChars);
                }

                if (stackCharCount > 0)
                {
                    ExtractSpanText(stackChars[..stackCharCount], rulePlan, target: null, ref batch);
                }
            }
            else
            {
                if (!textDecoded)
                {
                    textDecoded = true;
                    if (frame.Length <= MaxTextFrameBytes)
                    {
                        decodedText = Encoding.UTF8.GetString(frame);
                    }
                }

                if (decodedText is not null)
                {
                    ExtractText(decodedText, rulePlan, target: null, ref batch);
                }
            }
        }

        return batch;
    }

    /// <summary>
    /// Evaluates a sample against the already-compiled live plan without recompiling Regex/specs.
    /// </summary>
    public (List<(string Name, double Value)> Points, string? Error) TestExtractWithCurrentPlan(string sampleInput)
    {
        var multiPlan = Volatile.Read(ref _plan);
        return TestExtractMulti(multiPlan, sampleInput, isolateJsonAuto: true);
    }

    private static (List<(string Name, double Value)> Points, string? Error) TestExtractMulti(
        CompiledMultiPlan multiPlan,
        string sampleInput,
        bool isolateJsonAuto)
    {
        if (multiPlan.RulePlans.Length == 1 && !string.IsNullOrEmpty(multiPlan.ValidationError))
        {
            return ([], multiPlan.ValidationError);
        }

        if (!multiPlan.HasValidEnabledRule)
        {
            return ([], multiPlan.ValidationError);
        }

        if (string.IsNullOrWhiteSpace(sampleInput))
        {
            return ([], null);
        }

        List<(string Name, double Value)>? results = new(8);
        var onlyBinary = multiPlan.HasBinaryRule && !multiPlan.HasTextRule;

        if (onlyBinary)
        {
            if (!TryParseHexBytes(sampleInput, out var bytes))
            {
                return ([], "二进制测试样本需为有效 HEX 字节（如 AA 55 00 00 F0 09）");
            }

            for (var i = 0; i < multiPlan.RulePlans.Length; i++)
            {
                if (!multiPlan.EnabledFlags[i]) continue;
                var rulePlan = multiPlan.RulePlans[i];
                if (string.IsNullOrEmpty(rulePlan.ValidationError))
                {
                    ExtractBinary(bytes, rulePlan, target: null, ref results);
                }
            }

            return (results ?? [], null);
        }

        string[]? sampleLines = null;
        for (var i = 0; i < multiPlan.RulePlans.Length; i++)
        {
            if (!multiPlan.EnabledFlags[i]) continue;
            var rulePlan = multiPlan.RulePlans[i];
            if (!string.IsNullOrEmpty(rulePlan.ValidationError)) continue;

            if (rulePlan.Config.Mode == PlotExtractMode.Binary)
            {
                if (TryParseHexBytes(sampleInput, out var allBytes))
                {
                    ExtractBinary(allBytes, rulePlan, target: null, ref results);
                }
                else
                {
                    sampleLines ??= sampleInput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in sampleLines)
                    {
                        if (TryParseHexBytes(line, out var lineBytes))
                        {
                            ExtractBinary(lineBytes, rulePlan, target: null, ref results);
                        }
                    }
                }
            }
            else
            {
                var previewPlan = isolateJsonAuto && rulePlan.Config.Mode == PlotExtractMode.Json && rulePlan.JsonPathSegments.Length == 0
                    ? CreateIsolatedPlan(rulePlan)
                    : rulePlan;
                ExtractText(sampleInput, previewPlan, target: null, ref results);
            }
        }

        return (results ?? [], null);
    }

    private static CompiledMultiPlan CompileMulti(PlotExtractorConfig config)
    {
        var effectiveRules = config.GetEffectiveRules();
        var rulePlans = new CompiledPlan[effectiveRules.Count];
        var enabledFlags = new bool[effectiveRules.Count];
        var ruleErrors = new string?[effectiveRules.Count];
        var hasText = false;
        var hasStringText = false;
        var hasBinary = false;
        var hasAuto = false;
        var hasJsonAuto = false;
        var hasValidEnabled = false;
        List<string>? aggregatedErrors = null;

        for (var i = 0; i < effectiveRules.Count; i++)
        {
            var rule = effectiveRules[i] ?? new PlotExtractRule();
            var compiled = Compile(rule.ToSingleRuleConfig());
            rulePlans[i] = compiled;
            enabledFlags[i] = rule.IsEnabled;
            ruleErrors[i] = compiled.ValidationError;

            if (!rule.IsEnabled)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(compiled.ValidationError))
            {
                aggregatedErrors ??= [];
                aggregatedErrors.Add(effectiveRules.Count == 1
                    ? compiled.ValidationError!
                    : $"#{i + 1}: {compiled.ValidationError}");
                continue;
            }

            hasValidEnabled = true;
            if (rule.Mode == PlotExtractMode.Binary)
            {
                hasBinary = true;
            }
            else
            {
                hasText = true;
                if (rule.Mode is not (PlotExtractMode.Auto or PlotExtractMode.Delimiter)) hasStringText = true;
                if (rule.Mode == PlotExtractMode.Auto) hasAuto = true;
                if (rule.Mode == PlotExtractMode.Json && compiled.JsonPathSegments.Length == 0) hasJsonAuto = true;
            }
        }

        return new CompiledMultiPlan
        {
            Config = config,
            RulePlans = rulePlans,
            EnabledFlags = enabledFlags,
            RuleErrors = ruleErrors,
            ValidationError = aggregatedErrors is { Count: > 0 } ? string.Join("；", aggregatedErrors) : null,
            HasTextRule = hasText,
            HasStringTextRule = hasStringText,
            HasBinaryRule = hasBinary,
            HasAutoRule = hasAuto,
            HasJsonAutoRule = hasJsonAuto,
            HasValidEnabledRule = hasValidEnabled,
        };
    }

    private static CompiledPlan CreateIsolatedPlan(CompiledPlan plan) => new()
    {
        Config = plan.Config,
        AutoKeyWhitelist = plan.AutoKeyWhitelist,
        CompiledRegex = plan.CompiledRegex,
        RegexNamedGroups = plan.RegexNamedGroups,
        ScanfCaptures = plan.ScanfCaptures,
        JsonPaths = plan.JsonPaths,
        JsonPathSegments = plan.JsonPathSegments,
        CustomChannelNames = plan.CustomChannelNames,
        Delimiter = plan.Delimiter,
        ColumnIndices = plan.ColumnIndices,
        DefaultDelimiterColumnNames = plan.DefaultDelimiterColumnNames,
        MaxColumnIndex = plan.MaxColumnIndex,
        BinaryHeader = plan.BinaryHeader,
        BinaryFields = plan.BinaryFields,
        Scale = plan.Scale,
        Offset = plan.Offset,
        ValidationError = plan.ValidationError,
    };

    /// <summary>
    /// Evaluates a user-provided test sample against the given <paramref name="config"/> without mutating any live buffer.
    /// </summary>
    public static (List<(string Name, double Value)> Points, string? Error) TestExtract(
        PlotExtractorConfig config,
        string sampleInput)
    {
        var multiPlan = CompileMulti(config);
        return TestExtractMulti(multiPlan, sampleInput, isolateJsonAuto: false);
    }

    private static int ExtractSpanText(
        ReadOnlySpan<char> text,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        if (text.IsWhiteSpace())
        {
            return 0;
        }

        var total = 0;
        var pos = 0;
        while (pos < text.Length)
        {
            while (pos < text.Length && text[pos] is '\r' or '\n') pos++;
            if (pos >= text.Length) break;

            var start = pos;
            while (pos < text.Length && text[pos] is not ('\r' or '\n')) pos++;
            var line = text.Slice(start, pos - start);
            total += plan.Config.Mode switch
            {
                PlotExtractMode.Auto => ExtractAutoLineSpan(line, plan, target, ref previewOut),
                PlotExtractMode.Delimiter => ExtractDelimiterLineSpan(line, plan, target, ref previewOut),
                _ => 0,
            };
        }

        return total;
    }

    private static int ExtractText(
        string text,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        if (plan.Config.Mode is PlotExtractMode.Auto or PlotExtractMode.Delimiter)
        {
            return ExtractSpanText(text.AsSpan(), plan, target, ref previewOut);
        }

        var total = 0;
        var span = text.AsSpan();
        var pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && span[pos] is '\r' or '\n') pos++;
            if (pos >= span.Length) break;

            var start = pos;
            while (pos < span.Length && span[pos] is not ('\r' or '\n')) pos++;
            var line = start == 0 && pos == span.Length ? text : text.Substring(start, pos - start);
            total += plan.Config.Mode switch
            {
                PlotExtractMode.Regex => ExtractRegexLine(line, plan, target, ref previewOut),
                PlotExtractMode.Scanf => ExtractScanfLine(line, plan, target, ref previewOut),
                PlotExtractMode.Json => ExtractJsonLine(line, plan, target, ref previewOut),
                _ => 0,
            };
        }

        return total;
    }

    private static int ExtractAutoLineSpan(
        ReadOnlySpan<char> line,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        var namedCount = 0;
        Span<double> plainValues = stackalloc double[PlotDataBuffer.MaxChannels];
        var plainCount = 0;
        var pos = 0;

        while (pos < line.Length)
        {
            while (pos < line.Length && IsAutoSeparator(line[pos])) pos++;
            if (pos >= line.Length) break;

            var start = pos;
            while (pos < line.Length && !IsAutoSeparator(line[pos])) pos++;
            var raw = line.Slice(start, pos - start);

            var sep = raw.IndexOfAny(':', '=');
            if (sep > 0 && sep + 1 < raw.Length)
            {
                var keySpan = TrimQuotes(raw[..sep].Trim());
                var valSpan = raw[(sep + 1)..].Trim();
                if (IsValidChannelKey(keySpan) && TryParseLeadingNumber(valSpan, out var val))
                {
                    if (plan.AutoKeyWhitelist is null
                        || plan.AutoKeyWhitelist.GetAlternateLookup<ReadOnlySpan<char>>().Contains(keySpan))
                    {
                        Emit(plan.InternKey(keySpan), ApplyTransform(val, plan), target, ref previewOut);
                        namedCount++;
                    }

                    continue;
                }
            }

            if (namedCount == 0 && plan.AutoKeyWhitelist is null && TryParseLeadingNumber(raw.Trim(), out var plain))
            {
                if (plainCount < PlotDataBuffer.MaxChannels)
                {
                    plainValues[plainCount++] = ApplyTransform(plain, plan);
                }
            }
        }

        if (namedCount > 0)
        {
            return namedCount;
        }

        for (var i = 0; i < plainCount; i++)
        {
            var name = i < plan.CustomChannelNames.Length
                ? plan.CustomChannelNames[i]
                : (i < DefaultChannelNames.Length ? DefaultChannelNames[i] : $"CH{i + 1}");
            Emit(name, plainValues[i], target, ref previewOut);
        }

        return plainCount;
    }

    private static bool IsAutoSeparator(char ch) => ch is ',' or ';' or '\t' or ' ' or '{' or '}';

    private static ReadOnlySpan<char> TrimQuotes(ReadOnlySpan<char> span)
    {
        var start = 0;
        var end = span.Length;
        while (start < end && span[start] is '"' or '\'') start++;
        while (end > start && span[end - 1] is '"' or '\'') end--;
        return span[start..end];
    }

    private static int ExtractRegexLine(
        string line,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        if (plan.CompiledRegex is null || Volatile.Read(ref plan.RegexTimeouts) >= MaxConsecutiveRegexTimeouts)
        {
            return 0;
        }

        try
        {
            var matches = plan.CompiledRegex.Matches(line);
            if (matches.Count == 0)
            {
                if (Volatile.Read(ref plan.RegexTimeouts) != 0) Volatile.Write(ref plan.RegexTimeouts, 0);
                return 0;
            }

            var emitted = 0;
            var matchOrdinal = 0;
            foreach (Match m in matches)
            {
                if (!m.Success) continue;

                if (plan.RegexNamedGroups.Length > 0)
                {
                    foreach (var groupName in plan.RegexNamedGroups)
                    {
                        var g = m.Groups[groupName];
                        if (g.Success && TryParseLeadingNumber(g.ValueSpan, out var val))
                        {
                            Emit(groupName, ApplyTransform(val, plan), target, ref previewOut);
                            emitted++;
                        }
                    }
                }
                else if (m.Groups.Count > 1)
                {
                    for (var gi = 1; gi < m.Groups.Count; gi++)
                    {
                        var g = m.Groups[gi];
                        if (g.Success && TryParseLeadingNumber(g.ValueSpan, out var val))
                        {
                            var idx = gi - 1;
                            var chName = idx < plan.CustomChannelNames.Length
                                ? plan.CustomChannelNames[idx]
                                : (idx < DefaultChannelNames.Length ? DefaultChannelNames[idx] : $"CH{gi}");
                            Emit(chName, ApplyTransform(val, plan), target, ref previewOut);
                            emitted++;
                        }
                    }
                }
                else if (TryParseLeadingNumber(m.ValueSpan, out var wholeVal))
                {
                    var chName = matchOrdinal < plan.CustomChannelNames.Length
                        ? plan.CustomChannelNames[matchOrdinal]
                        : (matchOrdinal < DefaultChannelNames.Length ? DefaultChannelNames[matchOrdinal] : $"CH{matchOrdinal + 1}");
                    Emit(chName, ApplyTransform(wholeVal, plan), target, ref previewOut);
                    emitted++;
                    matchOrdinal++;
                }
            }

            if (Volatile.Read(ref plan.RegexTimeouts) != 0) Volatile.Write(ref plan.RegexTimeouts, 0);
            return emitted;
        }
        catch (RegexMatchTimeoutException)
        {
            Interlocked.Increment(ref plan.RegexTimeouts);
            return 0;
        }
    }

    private static int ExtractDelimiterLineSpan(
        ReadOnlySpan<char> line,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        if (plan.ColumnIndices.Length == 0)
        {
            return 0;
        }

        var neededParts = plan.MaxColumnIndex + 1;
        Span<Range> ranges = stackalloc Range[Math.Min(neededParts, 129)];
        var partCount = 0;

        if (plan.Delimiter == " ")
        {
            var pos = 0;
            while (pos < line.Length && partCount < ranges.Length)
            {
                while (pos < line.Length && line[pos] is ' ' or '\t') pos++;
                if (pos >= line.Length) break;
                var start = pos;
                while (pos < line.Length && line[pos] is not (' ' or '\t')) pos++;
                ranges[partCount++] = new Range(start, pos);
            }
        }
        else
        {
            var delim = plan.Delimiter.AsSpan();
            if (delim.IsEmpty) return 0;
            var pos = 0;
            while (partCount < ranges.Length)
            {
                var found = line[pos..].IndexOf(delim, StringComparison.Ordinal);
                if (found < 0)
                {
                    ranges[partCount++] = new Range(pos, line.Length);
                    break;
                }

                ranges[partCount++] = new Range(pos, pos + found);
                pos += found + delim.Length;
            }
        }

        var emitted = 0;
        for (var i = 0; i < plan.ColumnIndices.Length; i++)
        {
            var colIdx = plan.ColumnIndices[i];
            if (colIdx < 0 || colIdx >= partCount)
            {
                continue;
            }

            var cell = line[ranges[colIdx]].Trim();
            // Allow "key=12.3C" or "12.3C" cleanly
            var sep = cell.IndexOfAny(':', '=');
            var candidate = sep >= 0 && sep + 1 < cell.Length ? cell[(sep + 1)..].Trim() : cell;
            if (TryParseLeadingNumber(candidate, out var val))
            {
                string name;
                if (i < plan.CustomChannelNames.Length)
                {
                    name = plan.CustomChannelNames[i];
                }
                else if (sep > 0 && IsValidChannelKey(cell[..sep].Trim()))
                {
                    name = plan.InternKey(cell[..sep].Trim());
                }
                else
                {
                    name = plan.DefaultDelimiterColumnNames[i];
                }

                Emit(name, ApplyTransform(val, plan), target, ref previewOut);
                emitted++;
            }
        }

        return emitted;
    }

    private static int ExtractScanfLine(
        string line,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        if (plan.CompiledRegex is null || plan.ScanfCaptures.Length == 0
            || Volatile.Read(ref plan.RegexTimeouts) >= MaxConsecutiveRegexTimeouts)
        {
            return 0;
        }

        try
        {
            var m = plan.CompiledRegex.Match(line);
            if (Volatile.Read(ref plan.RegexTimeouts) != 0) Volatile.Write(ref plan.RegexTimeouts, 0);
            if (!m.Success)
            {
                return 0;
            }

            var emitted = 0;
            for (var i = 0; i < plan.ScanfCaptures.Length && i + 1 < m.Groups.Count; i++)
            {
                var g = m.Groups[i + 1];
                if (!g.Success) continue;

                var desc = plan.ScanfCaptures[i];
                if (!TryParseScanfNumber(g.ValueSpan, desc.NumberBase, out var val))
                {
                    continue;
                }

                var chName = !string.IsNullOrWhiteSpace(desc.ExplicitName)
                    ? desc.ExplicitName!
                    : (i < plan.CustomChannelNames.Length
                        ? plan.CustomChannelNames[i]
                        : (i < DefaultChannelNames.Length ? DefaultChannelNames[i] : $"CH{i + 1}"));
                Emit(chName, ApplyTransform(val, plan), target, ref previewOut);
                emitted++;
            }

            return emitted;
        }
        catch (RegexMatchTimeoutException)
        {
            Interlocked.Increment(ref plan.RegexTimeouts);
            return 0;
        }
    }

    private static bool TryParseScanfNumber(ReadOnlySpan<char> raw, ScanfNumberBase numberBase, out double value)
    {
        value = 0;
        var s = raw.Trim();
        if (s.Length == 0) return false;

        if (numberBase == ScanfNumberBase.Decimal)
        {
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        }

        var negative = false;
        var start = 0;
        if (s[0] is '+' or '-')
        {
            negative = s[0] == '-';
            start = 1;
        }

        if (start >= s.Length) return false;

        var digits = s[start..];
        var radix = 16;
        if (numberBase == ScanfNumberBase.Hex)
        {
            if (digits.Length > 2 && digits[0] == '0' && digits[1] is 'x' or 'X')
            {
                digits = digits[2..];
            }
        }
        else if (numberBase == ScanfNumberBase.Auto)
        {
            if (digits.Length > 2 && digits[0] == '0' && digits[1] is 'x' or 'X')
            {
                digits = digits[2..];
            }
            else if (digits.Length > 1 && digits[0] == '0')
            {
                radix = 8;
                digits = digits[1..];
            }
            else
            {
                radix = 10;
            }
        }

        if (digits.Length == 0 || !TryParseUnsignedDigits(digits, radix, out var magnitude))
        {
            return false;
        }

        value = negative ? -magnitude : magnitude;
        return double.IsFinite(value);
    }

    private static bool TryParseUnsignedDigits(ReadOnlySpan<char> digits, int radix, out double value)
    {
        value = 0;
        if (digits.Length == 0) return false;

        ulong magnitude = 0;
        foreach (var ch in digits)
        {
            var digit = ch switch
            {
                >= '0' and <= '9' => ch - '0',
                >= 'a' and <= 'f' => ch - 'a' + 10,
                >= 'A' and <= 'F' => ch - 'A' + 10,
                _ => -1,
            };
            if (digit < 0 || digit >= radix)
            {
                return false;
            }

            if (magnitude > (ulong.MaxValue - (ulong)digit) / (ulong)radix)
            {
                return false;
            }

            magnitude = magnitude * (ulong)radix + (ulong)digit;
        }

        value = magnitude;
        return true;
    }

    private static int ExtractJsonLine(
        string line,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        var start = line.IndexOf('{');
        var end = line.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return 0;
        }

        try
        {
            using var doc = JsonDocument.Parse(line.AsMemory(start, end - start + 1));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return 0;
            }

            var emitted = 0;
            if (plan.JsonPathSegments.Length > 0)
            {
                for (var i = 0; i < plan.JsonPathSegments.Length; i++)
                {
                    if (TryResolveJsonPath(root, plan.JsonPathSegments[i], out var elem)
                        && TryReadJsonNumber(elem, out var val))
                    {
                        var name = i < plan.CustomChannelNames.Length
                            ? plan.CustomChannelNames[i]
                            : plan.JsonPaths[i];
                        Emit(name, ApplyTransform(val, plan), target, ref previewOut);
                        emitted++;
                    }
                }
            }
            else
            {
                ExtractJsonNumericLeaves(root, string.Empty, plan, target, ref previewOut);
            }

            return emitted;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    private static bool TryResolveJsonPath(JsonElement root, string[] segments, out JsonElement result)
    {
        result = root;
        if (segments.Length == 0) return false;

        foreach (var seg in segments)
        {
            if (result.ValueKind == JsonValueKind.Object)
            {
                if (!result.TryGetProperty(seg, out var next))
                {
                    var found = false;
                    foreach (var prop in result.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, seg, StringComparison.OrdinalIgnoreCase))
                        {
                            next = prop.Value;
                            found = true;
                            break;
                        }
                    }

                    if (!found) return false;
                }

                result = next;
            }
            else if (result.ValueKind == JsonValueKind.Array
                     && int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                     && idx >= 0 && idx < result.GetArrayLength())
            {
                result = result[idx];
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static void ExtractJsonNumericLeaves(
        JsonElement element,
        string prefix,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                var key = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
                if (TryReadJsonNumber(prop.Value, out var val))
                {
                    EmitJsonLeaf(plan, key, val, target, ref previewOut);
                }
                else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    ExtractJsonNumericLeaves(prop.Value, key, plan, target, ref previewOut);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var idx = 0;
            foreach (var item in element.EnumerateArray())
            {
                var key = string.IsNullOrEmpty(prefix) ? $"CH{idx + 1}" : $"{prefix}[{idx}]";
                if (TryReadJsonNumber(item, out var val))
                {
                    EmitJsonLeaf(plan, key, val, target, ref previewOut);
                }
                else if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    ExtractJsonNumericLeaves(item, key, plan, target, ref previewOut);
                }
                idx++;
            }
        }
    }

    private static void EmitJsonLeaf(
        CompiledPlan plan,
        string key,
        double value,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        var slot = plan.GetOrAddJsonLeafSlot(key);
        if (slot < 0)
        {
            return;
        }

        var name = slot < plan.CustomChannelNames.Length ? plan.CustomChannelNames[slot] : key;
        Emit(name, ApplyTransform(value, plan), target, ref previewOut);
    }

    private static bool TryReadJsonNumber(JsonElement elem, out double value)
    {
        value = 0;
        if (elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out value) && double.IsFinite(value))
        {
            return true;
        }

        if (elem.ValueKind == JsonValueKind.String && elem.GetString() is { } s)
        {
            return TryParseLeadingNumber(s, out value);
        }

        return false;
    }

    private static int ExtractBinary(
        ReadOnlySpan<byte> frame,
        CompiledPlan plan,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        if (plan.BinaryFields.Length == 0)
        {
            return 0;
        }

        var slice = frame;
        if (plan.BinaryHeader.Length > 0)
        {
            var headerIdx = frame.IndexOf(plan.BinaryHeader);
            if (headerIdx < 0)
            {
                return 0;
            }

            slice = frame[headerIdx..];
        }

        var emitted = 0;
        foreach (var field in plan.BinaryFields)
        {
            if (field.ByteOffset < 0 || field.ByteOffset + field.ByteLength > slice.Length)
            {
                continue;
            }

            var span = slice.Slice(field.ByteOffset, field.ByteLength);
            double raw = field.TypeCode switch
            {
                "u8" => span[0],
                "i8" => (sbyte)span[0],
                "u16le" => BinaryPrimitives.ReadUInt16LittleEndian(span),
                "u16be" => BinaryPrimitives.ReadUInt16BigEndian(span),
                "i16le" => BinaryPrimitives.ReadInt16LittleEndian(span),
                "i16be" => BinaryPrimitives.ReadInt16BigEndian(span),
                "u32le" => BinaryPrimitives.ReadUInt32LittleEndian(span),
                "u32be" => BinaryPrimitives.ReadUInt32BigEndian(span),
                "i32le" => BinaryPrimitives.ReadInt32LittleEndian(span),
                "i32be" => BinaryPrimitives.ReadInt32BigEndian(span),
                "f32le" => BinaryPrimitives.ReadSingleLittleEndian(span),
                "f32be" => BinaryPrimitives.ReadSingleBigEndian(span),
                "f64le" => BinaryPrimitives.ReadDoubleLittleEndian(span),
                "f64be" => BinaryPrimitives.ReadDoubleBigEndian(span),
                _ => double.NaN,
            };

            if (double.IsFinite(raw))
            {
                var scaled = raw * field.Scale + field.Offset;
                if (double.IsFinite(scaled))
                {
                    Emit(field.Name, scaled, target, ref previewOut);
                    emitted++;
                }
            }
        }

        return emitted;
    }

    private static double ApplyTransform(double value, CompiledPlan plan) =>
        value * plan.Scale + plan.Offset;

    private static void Emit(
        string name,
        double value,
        PlotDataBuffer? target,
        ref List<(string Name, double Value)>? previewOut)
    {
        if (!double.IsFinite(value)) return;
        target?.FeedNamedValue(name, value);
        if (target is null)
        {
            previewOut ??= new List<(string Name, double Value)>(8);
            previewOut.Add((name, value));
        }
    }

    private static CompiledPlan Compile(PlotExtractorConfig config)
    {
        var scale = double.IsFinite(config.Scale) && Math.Abs(config.Scale) > 1e-12 ? config.Scale : 1.0;
        var offset = double.IsFinite(config.Offset) ? config.Offset : 0.0;
        var customNames = SplitList(config.ChannelNames);

        switch (config.Mode)
        {
            case PlotExtractMode.Auto:
            {
                var keys = SplitList(config.KeyFilter);
                HashSet<string>? whitelist = keys.Length > 0
                    ? new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase)
                    : null;
                return new CompiledPlan
                {
                    Config = config,
                    AutoKeyWhitelist = whitelist,
                    CustomChannelNames = customNames,
                    Scale = scale,
                    Offset = offset,
                };
            }

            case PlotExtractMode.Regex:
            {
                var pattern = config.RegexPattern?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(pattern))
                {
                    return new CompiledPlan { Config = config, ValidationError = "请输入正则表达式" };
                }

                try
                {
                    Regex rx;
                    try
                    {
                        rx = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, RegexTimeout);
                    }
                    catch (NotSupportedException)
                    {
                        rx = new Regex(pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
                    }

                    var namedGroups = rx.GetGroupNames()
                        .Where(n => !int.TryParse(n, CultureInfo.InvariantCulture, out _))
                        .ToArray();
                    return new CompiledPlan
                    {
                        Config = config,
                        CompiledRegex = rx,
                        RegexNamedGroups = namedGroups,
                        CustomChannelNames = customNames,
                        Scale = scale,
                        Offset = offset,
                    };
                }
                catch (ArgumentException ex)
                {
                    return new CompiledPlan { Config = config, ValidationError = $"正则语法错误: {ex.Message}" };
                }
            }

            case PlotExtractMode.Delimiter:
            {
                var delim = string.IsNullOrEmpty(config.Delimiter)
                    ? ","
                    : config.Delimiter.Replace("\\t", "\t", StringComparison.Ordinal);
                var tokens = SplitList(config.ColumnIndices);
                if (tokens.Length == 0)
                {
                    return new CompiledPlan { Config = config, ValidationError = "请填写列索引（如 0, 1）" };
                }

                var cols = new List<int>(tokens.Length);
                var defaultColNames = new List<string>(tokens.Length);
                var maxCol = 0;
                foreach (var t in tokens)
                {
                    if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) || idx < 0 || idx > 128)
                    {
                        return new CompiledPlan { Config = config, ValidationError = $"无效列索引: \"{t}\"（应为 >= 0 的整数）" };
                    }

                    cols.Add(idx);
                    defaultColNames.Add($"COL{idx}");
                    if (idx > maxCol) maxCol = idx;
                }

                return new CompiledPlan
                {
                    Config = config,
                    Delimiter = delim,
                    ColumnIndices = [.. cols],
                    DefaultDelimiterColumnNames = [.. defaultColNames],
                    MaxColumnIndex = maxCol,
                    CustomChannelNames = customNames,
                    Scale = scale,
                    Offset = offset,
                };
            }

            case PlotExtractMode.Binary:
            {
                byte[] header = [];
                if (!string.IsNullOrWhiteSpace(config.BinaryHeaderHex))
                {
                    if (!TryParseHexBytes(config.BinaryHeaderHex, out header))
                    {
                        return new CompiledPlan { Config = config, ValidationError = "帧头 HEX 格式无效（如 AA 55）" };
                    }
                }

                var specTokens = SplitList(config.BinaryFieldSpec);
                if (specTokens.Length == 0)
                {
                    return new CompiledPlan { Config = config, ValidationError = "请填写字段定义（如 Temp@4:i16le*0.01）" };
                }

                var fields = new List<BinaryFieldDescriptor>(specTokens.Length);
                foreach (var raw in specTokens)
                {
                    if (!TryParseBinaryField(raw, out var desc, out var err))
                    {
                        return new CompiledPlan { Config = config, ValidationError = err };
                    }

                    fields.Add(desc!);
                }

                return new CompiledPlan
                {
                    Config = config,
                    BinaryHeader = header,
                    BinaryFields = [.. fields],
                    Scale = 1.0,
                    Offset = 0.0,
                };
            }

            case PlotExtractMode.Scanf:
            {
                var fmt = config.ScanfFormat?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(fmt))
                {
                    return new CompiledPlan { Config = config, ValidationError = "请输入 C scanf 格式串（如 TEMP=%fC VOLT=%fV）" };
                }

                if (!TryCompileScanfFormat(fmt, out var rxPattern, out var captures, out var err))
                {
                    return new CompiledPlan { Config = config, ValidationError = err };
                }

                try
                {
                    Regex rx;
                    try
                    {
                        rx = new Regex(rxPattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, RegexTimeout);
                    }
                    catch (NotSupportedException)
                    {
                        rx = new Regex(rxPattern, RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexTimeout);
                    }

                    return new CompiledPlan
                    {
                        Config = config,
                        CompiledRegex = rx,
                        ScanfCaptures = captures,
                        CustomChannelNames = customNames,
                        Scale = scale,
                        Offset = offset,
                    };
                }
                catch (ArgumentException ex)
                {
                    return new CompiledPlan { Config = config, ValidationError = $"scanf 格式编译失败: {ex.Message}" };
                }
            }

            case PlotExtractMode.Json:
            {
                var paths = SplitList(config.JsonPaths);
                var segments = new string[paths.Length][];
                for (var i = 0; i < paths.Length; i++)
                {
                    segments[i] = paths[i].Split(['.', '[', ']'], StringSplitOptions.RemoveEmptyEntries);
                }

                return new CompiledPlan
                {
                    Config = config,
                    JsonPaths = paths,
                    JsonPathSegments = segments,
                    CustomChannelNames = customNames,
                    Scale = scale,
                    Offset = offset,
                };
            }

            default:
                return new CompiledPlan { Config = config };
        }
    }

    /// <summary>
    /// Compiles a C-style <c>scanf</c> format string (e.g. <c>[%*d] TEMP=%fC VOLT=%{Volt:f}V</c>)
    /// into a linear-time Regex and ordered capture descriptors.
    /// Supports <c>%f/%lf/%g/%e</c>, <c>%d/%i/%u/%ld/%lld</c>, <c>%x/%X</c>,
    /// suppressed <c>%*d/%*f/%*s/%*c</c>, inline named <c>%{Name:f}</c>, and <c>%%</c>.
    /// Whitespace in the format matches zero or more whitespace characters, matching C scanf.
    /// Matching is substring-based (not anchored to the beginning of the line) so log prefixes are accepted.
    /// Field width and length modifiers are parsed syntactically but do not truncate the captured token.
    /// <c>%i</c> selects decimal, <c>0x</c> hex or leading-zero octal; <c>%x</c> accepts an optional <c>0x</c> prefix.
    /// </summary>
    private static bool TryCompileScanfFormat(
        string format,
        out string regexPattern,
        out ScanfCaptureDescriptor[] captures,
        out string? error)
    {
        regexPattern = string.Empty;
        captures = [];
        error = null;

        var sb = new StringBuilder(format.Length * 2);
        var list = new List<ScanfCaptureDescriptor>(8);
        var i = 0;

        while (i < format.Length)
        {
            var ch = format[i];
            if (char.IsWhiteSpace(ch))
            {
                while (i < format.Length && char.IsWhiteSpace(format[i])) i++;
                sb.Append(@"\s*");
                continue;
            }

            if (ch != '%')
            {
                sb.Append(Regex.Escape(ch.ToString()));
                i++;
                continue;
            }

            i++; // skip '%'
            if (i >= format.Length)
            {
                error = "格式串末尾存在不完整的 '%'";
                return false;
            }

            if (format[i] == '%')
            {
                sb.Append('%');
                i++;
                continue;
            }

            // Optional inline channel name: %{Temp:f} or %{Volt:lf}
            string? explicitName = null;
            var braced = false;
            if (format[i] == '{')
            {
                var closeIdx = format.IndexOf('}', i + 1);
                var colonIdx = closeIdx > i ? format.IndexOf(':', i + 1) : -1;
                if (closeIdx <= i || colonIdx <= i + 1 || colonIdx >= closeIdx - 1)
                {
                    error = "命名占位符格式应为 %{名称:格式}（如 %{Temp:f}）";
                    return false;
                }

                explicitName = format[(i + 1)..colonIdx].Trim();
                i = colonIdx + 1;
                braced = true;
            }

            // Optional suppression '*'
            var suppress = false;
            if (i < format.Length && format[i] == '*')
            {
                suppress = true;
                i++;
            }

            // Optional field width digits (e.g. %10s, %4x)
            while (i < format.Length && char.IsDigit(format[i])) i++;

            // Optional C length modifiers (hh, h, ll, l, L, z, j, t)
            while (i < format.Length && format[i] is 'h' or 'l' or 'L' or 'z' or 'j' or 't') i++;

            if (i >= format.Length)
            {
                error = "不完整的 scanf 占位符（缺少类型如 %f / %d / %x）";
                return false;
            }

            var spec = format[i++];
            if (braced)
            {
                if (i >= format.Length || format[i] != '}')
                {
                    error = "命名占位符缺少右花括号 '}'";
                    return false;
                }

                i++; // skip '}'
            }

            string tokenRegex;
            var isNumericCapture = false;
            var numberBase = ScanfNumberBase.Decimal;

            switch (spec)
            {
                case 'f':
                case 'F':
                case 'e':
                case 'E':
                case 'g':
                case 'G':
                    tokenRegex = @"[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?";
                    isNumericCapture = !suppress;
                    break;
                case 'd':
                    tokenRegex = @"[+-]?\d+";
                    isNumericCapture = !suppress;
                    break;
                case 'i':
                    tokenRegex = @"[+-]?(?:0[xX][0-9a-fA-F]+|0[0-7]*|[1-9]\d*)";
                    isNumericCapture = !suppress;
                    numberBase = ScanfNumberBase.Auto;
                    break;
                case 'u':
                    tokenRegex = @"\d+";
                    isNumericCapture = !suppress;
                    break;
                case 'x':
                case 'X':
                    tokenRegex = @"[+-]?(?:0[xX])?[0-9a-fA-F]+";
                    isNumericCapture = !suppress;
                    numberBase = ScanfNumberBase.Hex;
                    break;
                case 's':
                    tokenRegex = @"\S+";
                    break;
                case 'c':
                    tokenRegex = ".";
                    break;
                default:
                    error = $"不支持的 scanf 占位符 '%{spec}'（支持 %f/%d/%i/%u/%x/%X/%s/%c，以及 %* 跳过项）";
                    return false;
            }

            if (isNumericCapture)
            {
                sb.Append('(').Append(tokenRegex).Append(')');
                list.Add(new ScanfCaptureDescriptor(explicitName, numberBase));
            }
            else
            {
                sb.Append("(?:").Append(tokenRegex).Append(')');
            }
        }

        if (list.Count == 0)
        {
            error = "scanf 格式串中至少需要一个数值占位符（如 %f、%d、%u 或 %x）";
            return false;
        }

        regexPattern = sb.ToString();
        captures = [.. list];
        return true;
    }

    private static bool TryParseBinaryField(string token, out BinaryFieldDescriptor? descriptor, out string? error)
    {
        descriptor = null;
        error = null;

        // Syntax: Name@Offset:Type[*Scale][+Offset|-Offset]
        // Example: Temp@4:i16le*0.01+0  or  CH1@0:f32le
        var atIdx = token.IndexOf('@');
        var colonIdx = atIdx >= 0 ? token.IndexOf(':', atIdx + 1) : -1;
        if (atIdx <= 0 || colonIdx <= atIdx + 1 || colonIdx + 1 >= token.Length)
        {
            error = $"字段格式应为 名称@偏移:类型（如 Temp@4:i16le*0.01），当前: \"{token}\"";
            return false;
        }

        var name = token[..atIdx].Trim();
        var offsetText = token[(atIdx + 1)..colonIdx].Trim();
        var typeAndMath = token[(colonIdx + 1)..].Trim();

        if (string.IsNullOrEmpty(name))
        {
            error = $"字段名称不能为空: \"{token}\"";
            return false;
        }

        if (!int.TryParse(offsetText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var byteOffset) || byteOffset < 0 || byteOffset > 4096)
        {
            error = $"无效字节偏移: \"{offsetText}\"";
            return false;
        }

        var fieldScale = 1.0;
        var fieldOffset = 0.0;
        var typeEnd = typeAndMath.IndexOfAny(['*', '+', '-']);
        var typeCode = (typeEnd >= 0 ? typeAndMath[..typeEnd] : typeAndMath).Trim().ToLowerInvariant();
        if (typeEnd >= 0)
        {
            var expr = typeAndMath[typeEnd..].Trim();
            if (!TryParseScaleOffsetExpr(expr, out fieldScale, out fieldOffset))
            {
                error = $"无效缩放/偏移表达式: \"{expr}\"（示例 *0.01 或 *0.1+20）";
                return false;
            }
        }

        var byteLength = typeCode switch
        {
            "u8" or "i8" => 1,
            "u16le" or "u16be" or "i16le" or "i16be" => 2,
            "u32le" or "u32be" or "i32le" or "i32be" or "f32le" or "f32be" => 4,
            "f64le" or "f64be" => 8,
            _ => 0,
        };

        if (byteLength == 0)
        {
            error = $"不支持的数据类型: \"{typeCode}\"（支持 u8/i8/u16le/u16be/i16le/i16be/u32le/u32be/i32le/i32be/f32le/f32be/f64le/f64be）";
            return false;
        }

        descriptor = new BinaryFieldDescriptor(name, byteOffset, typeCode, byteLength, fieldScale, fieldOffset);
        return true;
    }

    private static bool TryParseScaleOffsetExpr(string expr, out double scale, out double offset)
    {
        scale = 1.0;
        offset = 0.0;
        var span = expr.AsSpan().Trim();
        if (span.IsEmpty) return true;

        if (span[0] == '*')
        {
            span = span[1..];
            var plusMinus = FindAdditiveOperator(span);
            var scalePart = plusMinus >= 0 ? span[..plusMinus] : span;
            if (!double.TryParse(scalePart, NumberStyles.Float, CultureInfo.InvariantCulture, out scale) || !double.IsFinite(scale))
            {
                return false;
            }

            if (plusMinus >= 0)
            {
                var offPart = span[plusMinus..];
                if (!double.TryParse(offPart, NumberStyles.Float, CultureInfo.InvariantCulture, out offset) || !double.IsFinite(offset))
                {
                    return false;
                }
            }

            return true;
        }

        if (span[0] is '+' or '-')
        {
            return double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out offset) && double.IsFinite(offset);
        }

        return false;
    }

    private static int FindAdditiveOperator(ReadOnlySpan<char> span)
    {
        for (var i = 1; i < span.Length; i++)
        {
            if (span[i] is '+' or '-' && span[i - 1] is not ('e' or 'E'))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Parses a finite floating-point number allowing common trailing units (e.g. "25.42C", "3.301V", "60%", "120mA").
    /// </summary>
    public static bool TryParseLeadingNumber(string text, out double value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = 0;
            return false;
        }

        return TryParseLeadingNumber(text.AsSpan(), out value);
    }

    public static bool TryParseLeadingNumber(ReadOnlySpan<char> text, out double value)
    {
        value = 0;
        var s = TrimQuotes(text.Trim());
        if (s.Length == 0) return false;

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value))
        {
            return true;
        }

        var end = 0;
        if (s[0] is '+' or '-') end++;
        var hasDigit = false;
        var hasDot = false;
        var hasExp = false;

        while (end < s.Length)
        {
            var ch = s[end];
            if (char.IsDigit(ch))
            {
                hasDigit = true;
                end++;
            }
            else if (ch == '.' && !hasDot && !hasExp)
            {
                hasDot = true;
                end++;
            }
            else if ((ch is 'e' or 'E') && hasDigit && !hasExp && end + 1 < s.Length)
            {
                var next = s[end + 1];
                if (char.IsDigit(next) || ((next is '+' or '-') && end + 2 < s.Length && char.IsDigit(s[end + 2])))
                {
                    hasExp = true;
                    end += next is '+' or '-' ? 2 : 1;
                }
                else
                {
                    break;
                }
            }
            else
            {
                break;
            }
        }

        if (!hasDigit || end == 0) return false;

        // Only allow short unit suffixes (letters / ° / % / /), not random hex/code punctuation like "12:34:56".
        var tail = s[end..];
        if (tail.Length > 6) return false;
        foreach (var ch in tail)
        {
            if (!char.IsLetter(ch) && ch is not ('%' or '°' or '/' or 'Ω' or 'μ' or 'µ'))
            {
                return false;
            }
        }

        return double.TryParse(s[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value);
    }

    private static bool TryParseHexBytes(string text, out byte[] bytes)
    {
        var tokens = text.Split([' ', ',', ';', '-', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            bytes = [];
            return false;
        }

        var list = new List<byte>(tokens.Length);
        foreach (var raw in tokens)
        {
            var t = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
            if (t.Length == 0 || t.Length % 2 != 0)
            {
                bytes = [];
                return false;
            }

            for (var i = 0; i < t.Length; i += 2)
            {
                if (!byte.TryParse(t.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                {
                    bytes = [];
                    return false;
                }

                list.Add(b);
            }
        }

        bytes = [.. list];
        return bytes.Length > 0;
    }

    private static string[] SplitList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return text.Split([',', '，', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static bool IsValidChannelKey(ReadOnlySpan<char> key)
    {
        if (key.Length is 0 or > 24) return false;
        var hasLetter = false;
        foreach (var c in key)
        {
            if (char.IsLetter(c)) hasLetter = true;
            else if (!char.IsDigit(c) && c != '_' && c != '-' && c != '.') return false;
        }

        return hasLetter;
    }
}
