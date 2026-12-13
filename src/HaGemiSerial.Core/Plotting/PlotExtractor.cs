using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HaGemiSerial.Core.Plotting;

public enum PlotExtractMode
{
    Auto = 0,
    Regex = 1,
    Delimiter = 2,
    Binary = 3,
}

public sealed record PlotExtractorConfig
{
    public PlotExtractMode Mode { get; init; } = PlotExtractMode.Auto;
    public string KeyFilter { get; init; } = string.Empty;
    public string RegexPattern { get; init; } = @"TEMP=(?<temp>[+-]?\d+(?:\.\d+)?)\D+VOLT=(?<volt>[+-]?\d+(?:\.\d+)?)";
    public string Delimiter { get; init; } = ",";
    public string ColumnIndices { get; init; } = "0, 1";
    public string ChannelNames { get; init; } = string.Empty;
    public string BinaryHeaderHex { get; init; } = string.Empty;
    public string BinaryFieldSpec { get; init; } = "CH1@0:f32le, CH2@4:f32le";
    public double Scale { get; init; } = 1.0;
    public double Offset { get; init; }
}

/// <summary>
/// Thread-safe, lock-free-on-RX-hot-path waveform extractor supporting:
/// <list type="bullet">
/// <item><description><see cref="PlotExtractMode.Auto"/>: key:val / key=val (auto-strips trailing units like C/V/mA/%), JSON flat numbers, or plain CSV + optional channel whitelist.</description></item>
/// <item><description><see cref="PlotExtractMode.Regex"/>: named capture groups (?&lt;name&gt;...) or numbered capture groups mapped to custom channel names, compiled with a 150ms ReDoS timeout.</description></item>
/// <item><description><see cref="PlotExtractMode.Delimiter"/>: split by custom delimiter and extract 0-based column indices with optional names.</description></item>
/// <item><description><see cref="PlotExtractMode.Binary"/>: zero-allocation binary/HEX offset extraction (<c>Name@Offset:Type[*Scale][+Offset]</c>) with optional HEX frame header match.</description></item>
/// </list>
/// </summary>
public sealed class PlotExtractorEngine
{
    private const int MaxTextFrameBytes = 4096;
    private const int MaxConsecutiveRegexTimeouts = 3;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(20);

    private sealed record BinaryFieldDescriptor(
        string Name,
        int ByteOffset,
        string TypeCode,
        int ByteLength,
        double Scale,
        double Offset);

    private sealed class CompiledPlan
    {
        public PlotExtractorConfig Config { get; init; } = new();
        public HashSet<string>? AutoKeyWhitelist { get; init; }
        public Regex? CompiledRegex { get; init; }
        public string[] RegexNamedGroups { get; init; } = [];
        public string[] CustomChannelNames { get; init; } = [];
        public string Delimiter { get; init; } = ",";
        public int[] ColumnIndices { get; init; } = [];
        public byte[] BinaryHeader { get; init; } = [];
        public BinaryFieldDescriptor[] BinaryFields { get; init; } = [];
        public double Scale { get; init; } = 1.0;
        public double Offset { get; init; }
        public string? ValidationError { get; init; }
        public int RegexTimeouts;
    }

    private CompiledPlan _plan = Compile(new PlotExtractorConfig());

    public PlotExtractorConfig CurrentConfig => Volatile.Read(ref _plan).Config;
    public string? ValidationError => Volatile.Read(ref _plan).ValidationError;

    public string? UpdateConfig(PlotExtractorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var compiled = Compile(config);
        Volatile.Write(ref _plan, compiled);
        return compiled.ValidationError;
    }

    public int Extract(ReadOnlySpan<byte> frame, PlotDataBuffer target)
    {
        if (frame.IsEmpty)
        {
            return 0;
        }

        var plan = Volatile.Read(ref _plan);
        if (!string.IsNullOrEmpty(plan.ValidationError))
        {
            return 0;
        }

        var batch = new List<(string Name, double Value)>(8);
        if (plan.Config.Mode == PlotExtractMode.Binary)
        {
            ExtractBinary(frame, plan, target: null, previewOut: batch);
        }
        else
        {
            if (frame.Length > MaxTextFrameBytes)
            {
                return 0;
            }

            var text = Encoding.UTF8.GetString(frame);
            ExtractText(text, plan, target: null, previewOut: batch);
        }

        if (batch.Count > 0)
        {
            target.FeedBatch(batch);
        }

        return batch.Count;
    }

    /// <summary>
    /// Evaluates a sample against the already-compiled live plan without recompiling Regex/specs.
    /// </summary>
    public (List<(string Name, double Value)> Points, string? Error) TestExtractWithCurrentPlan(string sampleInput)
    {
        var plan = Volatile.Read(ref _plan);
        if (!string.IsNullOrEmpty(plan.ValidationError))
        {
            return ([], plan.ValidationError);
        }

        if (string.IsNullOrWhiteSpace(sampleInput))
        {
            return ([], null);
        }

        var results = new List<(string Name, double Value)>(8);
        if (plan.Config.Mode == PlotExtractMode.Binary)
        {
            if (!TryParseHexBytes(sampleInput, out var bytes))
            {
                return ([], "二进制测试样本需为有效 HEX 字节（如 AA 55 00 00 F0 09）");
            }

            ExtractBinary(bytes, plan, target: null, previewOut: results);
            return (results, null);
        }

        ExtractText(sampleInput, plan, target: null, previewOut: results);
        return (results, null);
    }

    /// <summary>
    /// Evaluates a user-provided test sample against the given <paramref name="config"/> without mutating any live buffer.
    /// </summary>
    public static (List<(string Name, double Value)> Points, string? Error) TestExtract(
        PlotExtractorConfig config,
        string sampleInput)
    {
        var plan = Compile(config);
        if (!string.IsNullOrEmpty(plan.ValidationError))
        {
            return ([], plan.ValidationError);
        }

        if (string.IsNullOrWhiteSpace(sampleInput))
        {
            return ([], null);
        }

        var results = new List<(string Name, double Value)>(8);
        if (config.Mode == PlotExtractMode.Binary)
        {
            if (!TryParseHexBytes(sampleInput, out var bytes))
            {
                return ([], "二进制测试样本需为有效 HEX 字节（如 AA 55 00 00 F0 09）");
            }

            ExtractBinary(bytes, plan, target: null, previewOut: results);
            return (results, null);
        }

        ExtractText(sampleInput, plan, target: null, previewOut: results);
        return (results, null);
    }

    private static int ExtractText(
        string text,
        CompiledPlan plan,
        PlotDataBuffer? target,
        List<(string Name, double Value)>? previewOut)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var total = 0;
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            total += plan.Config.Mode switch
            {
                PlotExtractMode.Auto => ExtractAutoLine(line, plan, target, previewOut),
                PlotExtractMode.Regex => ExtractRegexLine(line, plan, target, previewOut),
                PlotExtractMode.Delimiter => ExtractDelimiterLine(line, plan, target, previewOut),
                _ => 0,
            };
        }

        return total;
    }

    private static int ExtractAutoLine(
        string line,
        CompiledPlan plan,
        PlotDataBuffer? target,
        List<(string Name, double Value)>? previewOut)
    {
        var parts = line.Split([',', ';', '\t', ' ', '{', '}'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return 0;
        }

        var named = new List<(string Key, double Value)>(8);
        var plainValues = new List<double>(8);

        foreach (var raw in parts)
        {
            var sep = raw.IndexOfAny([':', '=']);
            if (sep > 0 && sep + 1 < raw.Length)
            {
                var key = raw[..sep].Trim().Trim('"', '\'');
                var valPart = raw[(sep + 1)..].Trim();
                if (IsValidChannelKey(key) && TryParseLeadingNumber(valPart, out var val))
                {
                    if (plan.AutoKeyWhitelist is null || plan.AutoKeyWhitelist.Contains(key))
                    {
                        named.Add((key, ApplyTransform(val, plan)));
                    }

                    continue;
                }
            }

            if (named.Count == 0 && plan.AutoKeyWhitelist is null && TryParseLeadingNumber(raw.Trim(), out var plain))
            {
                if (plainValues.Count < PlotDataBuffer.MaxChannels)
                {
                    plainValues.Add(ApplyTransform(plain, plan));
                }
            }
        }

        if (named.Count > 0)
        {
            foreach (var (k, v) in named)
            {
                Emit(k, v, target, previewOut);
            }

            return named.Count;
        }

        for (var i = 0; i < plainValues.Count; i++)
        {
            var name = i < plan.CustomChannelNames.Length ? plan.CustomChannelNames[i] : $"CH{i + 1}";
            Emit(name, plainValues[i], target, previewOut);
        }

        return plainValues.Count;
    }

    private static int ExtractRegexLine(
        string line,
        CompiledPlan plan,
        PlotDataBuffer? target,
        List<(string Name, double Value)>? previewOut)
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
                        if (g.Success && TryParseLeadingNumber(g.Value, out var val))
                        {
                            Emit(groupName, ApplyTransform(val, plan), target, previewOut);
                            emitted++;
                        }
                    }
                }
                else if (m.Groups.Count > 1)
                {
                    for (var gi = 1; gi < m.Groups.Count; gi++)
                    {
                        var g = m.Groups[gi];
                        if (g.Success && TryParseLeadingNumber(g.Value, out var val))
                        {
                            var idx = gi - 1;
                            var chName = idx < plan.CustomChannelNames.Length
                                ? plan.CustomChannelNames[idx]
                                : $"CH{gi}";
                            Emit(chName, ApplyTransform(val, plan), target, previewOut);
                            emitted++;
                        }
                    }
                }
                else if (TryParseLeadingNumber(m.Value, out var wholeVal))
                {
                    var chName = matchOrdinal < plan.CustomChannelNames.Length
                        ? plan.CustomChannelNames[matchOrdinal]
                        : $"CH{matchOrdinal + 1}";
                    Emit(chName, ApplyTransform(wholeVal, plan), target, previewOut);
                    emitted++;
                    matchOrdinal++;
                }
            }

            return emitted;
        }
        catch (RegexMatchTimeoutException)
        {
            Interlocked.Increment(ref plan.RegexTimeouts);
            return 0;
        }
    }

    private static int ExtractDelimiterLine(
        string line,
        CompiledPlan plan,
        PlotDataBuffer? target,
        List<(string Name, double Value)>? previewOut)
    {
        if (plan.ColumnIndices.Length == 0)
        {
            return 0;
        }

        var parts = plan.Delimiter == " "
            ? line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            : line.Split(plan.Delimiter, StringSplitOptions.None);

        var emitted = 0;
        for (var i = 0; i < plan.ColumnIndices.Length; i++)
        {
            var colIdx = plan.ColumnIndices[i];
            if (colIdx < 0 || colIdx >= parts.Length)
            {
                continue;
            }

            var cell = parts[colIdx].Trim();
            // Allow "key=12.3C" or "12.3C" cleanly
            var sep = cell.IndexOfAny([':', '=']);
            var candidate = sep >= 0 && sep + 1 < cell.Length ? cell[(sep + 1)..].Trim() : cell;
            if (TryParseLeadingNumber(candidate, out var val))
            {
                var name = i < plan.CustomChannelNames.Length
                    ? plan.CustomChannelNames[i]
                    : (sep > 0 && IsValidChannelKey(cell[..sep].Trim()) ? cell[..sep].Trim() : $"COL{colIdx}");
                Emit(name, ApplyTransform(val, plan), target, previewOut);
                emitted++;
            }
        }

        return emitted;
    }

    private static int ExtractBinary(
        ReadOnlySpan<byte> frame,
        CompiledPlan plan,
        PlotDataBuffer? target,
        List<(string Name, double Value)>? previewOut)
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
                    Emit(field.Name, scaled, target, previewOut);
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
        List<(string Name, double Value)>? previewOut)
    {
        if (!double.IsFinite(value)) return;
        target?.FeedNamedValue(name, value);
        previewOut?.Add((name, value));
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
                foreach (var t in tokens)
                {
                    if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx) || idx < 0 || idx > 128)
                    {
                        return new CompiledPlan { Config = config, ValidationError = $"无效列索引: \"{t}\"（应为 >= 0 的整数）" };
                    }

                    cols.Add(idx);
                }

                return new CompiledPlan
                {
                    Config = config,
                    Delimiter = delim,
                    ColumnIndices = [.. cols],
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

            default:
                return new CompiledPlan { Config = config };
        }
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
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var s = text.Trim().Trim('"', '\'');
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
        var tail = s.AsSpan(end);
        if (tail.Length > 6) return false;
        foreach (var ch in tail)
        {
            if (!char.IsLetter(ch) && ch is not ('%' or '°' or '/' or 'Ω' or 'μ' or 'µ'))
            {
                return false;
            }
        }

        return double.TryParse(s.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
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

    private static bool IsValidChannelKey(string key)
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
