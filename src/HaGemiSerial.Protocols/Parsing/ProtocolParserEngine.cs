using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Protocols.Checksums;
using HaGemiSerial.Protocols.Escaping;

namespace HaGemiSerial.Protocols.Parsing;

public sealed record ParsedFieldValue(
    string Name,
    string DataType,
    string RawHex,
    string DisplayValue,
    string Unit,
    double? NumericValue = null);

public sealed record ParsedFrameResult(
    DateTime TimestampLocal,
    string RuleName,
    bool ChecksumValid,
    string RawPreviewHex,
    IReadOnlyList<ParsedFieldValue> Fields);

/// <summary>
/// Structured binary/mixed protocol frame parser supporting custom headers, length validation,
/// checksum verification, and typed little/big endian scalar extraction.
/// </summary>
public sealed class ProtocolParserEngine
{
    private sealed record CompiledProtocolRule(ProtocolRuleConfig Config, byte[] HeaderBytes);

    private volatile CompiledProtocolRule[] _rules = [];

    public void UpdateRules(IEnumerable<ProtocolRuleConfig> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var list = new List<CompiledProtocolRule>();

        foreach (var cfg in rules.Where(r => r is not null && r.IsEnabled))
        {
            try
            {
                var header = PayloadCodec.ParseHex(cfg.HeaderHex);
                var safeCfg = cfg with { Fields = (cfg.Fields ?? []).Where(f => f is not null).ToList() };
                list.Add(new CompiledProtocolRule(safeCfg, header));
            }
            catch (FormatException)
            {
                // Ignore malformed header definition safely
            }
        }

        _rules = [.. list];
    }

    public bool TryParse(ReadOnlySpan<byte> frame, out ParsedFrameResult? result)
    {
        result = null;
        var rules = _rules;
        if (rules.Length == 0 || frame.IsEmpty)
        {
            return false;
        }

        for (var i = 0; i < rules.Length; i++)
        {
            var compiled = rules[i];
            var cfg = compiled.Config;
            if (frame.Length < Math.Max(cfg.MinFrameLength, compiled.HeaderBytes.Length))
            {
                continue;
            }

            if (compiled.HeaderBytes.Length > 0 && !frame[..compiled.HeaderBytes.Length].SequenceEqual(compiled.HeaderBytes))
            {
                continue;
            }

            var checksumOk = ChecksumCalculator.VerifyChecksum(frame, cfg.ChecksumMode);
            var fields = new List<ParsedFieldValue>(cfg.Fields.Count);

            foreach (var f in cfg.Fields)
            {
                if (f is null || f.ByteOffset < 0 || f.ByteOffset >= frame.Length)
                {
                    continue;
                }

                var fieldLen = ResolveFieldLength(f);
                // Avoid signed 32-bit overflow when f.ByteOffset + fieldLen exceeds int.MaxValue
                if (fieldLen > frame.Length - f.ByteOffset)
                {
                    continue;
                }

                var slice = frame.Slice(f.ByteOffset, fieldLen);
                var valueText = DecodeFieldValue(slice, f, out var numericValue);
                fields.Add(new ParsedFieldValue(
                    f.Name ?? string.Empty,
                    f.DataType ?? "hex",
                    PayloadCodec.ToSpacedHex(slice),
                    valueText,
                    f.Unit ?? string.Empty,
                    numericValue));
            }

            result = new ParsedFrameResult(
                DateTime.Now,
                cfg.Name,
                checksumOk,
                PayloadCodec.ToSpacedHex(frame, 32),
                fields);
            return true;
        }

        return false;
    }

    // Keep legacy settings readable. Apply strict checks to newly installed extensions only.
    public static bool IsValidExtension(ProtocolRuleConfig rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 128 ||
            rule.MinFrameLength is < 1 or > 1048576 || rule.Fields is not { Count: > 0 and <= 64 } ||
            !ChecksumCalculator.SupportedModes.Contains(rule.ChecksumMode, StringComparer.OrdinalIgnoreCase))
            return false;

        var payloadLength = rule.MinFrameLength - ChecksumCalculator.GetChecksumByteLength(rule.ChecksumMode);
        try
        {
            var header = PayloadCodec.ParseHex(rule.HeaderHex);
            if (header.Length == 0 || header.Length > payloadLength) return false;
        }
        catch (FormatException) { return false; }

        var decodedBytes = 0;
        foreach (var field in rule.Fields)
        {
            if (field is null || string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > 128 ||
                field.DataType?.ToLowerInvariant() is not ("uint8" or "int8" or "uint16" or "int16" or
                    "uint32" or "int32" or "float32" or "float64" or "ascii" or "hex") ||
                field.ByteOffset < 0 || field.Length <= 0 || ResolveFieldLength(field) > payloadLength - field.ByteOffset ||
                field.Unit?.Length > 64 || (decodedBytes += ResolveFieldLength(field)) > 4096 ||
                !double.IsFinite(field.Scale) || Math.Abs(field.Scale) < 1e-12) return false;
        }

        return true;
    }

    private static int ResolveFieldLength(ProtocolFieldConfig field) => (field.DataType ?? string.Empty).ToLowerInvariant() switch
    {
        "uint8" or "int8" => 1,
        "uint16" or "int16" => 2,
        "uint32" or "int32" or "float32" => 4,
        "float64" => 8,
        _ => Math.Max(1, field.Length),
    };

    private static string DecodeFieldValue(ReadOnlySpan<byte> slice, ProtocolFieldConfig field, out double? numericValue)
    {
        numericValue = null;
        var type = (field.DataType ?? string.Empty).ToLowerInvariant();
        var scale = !double.IsFinite(field.Scale) || Math.Abs(field.Scale) < 1e-12 ? 1.0 : field.Scale;
        var hasScale = Math.Abs(scale - 1.0) > 1e-12;

        switch (type)
        {
            case "uint8":
            {
                var scaled = slice[0] * scale;
                if (double.IsFinite(scaled)) numericValue = scaled;
                return FormatNumeric(slice[0], scale, hasScale);
            }
            case "int8":
            {
                var raw = (sbyte)slice[0];
                var scaled = raw * scale;
                if (double.IsFinite(scaled)) numericValue = scaled;
                return FormatNumeric(raw, scale, hasScale);
            }
            case "uint16":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadUInt16BigEndian(slice)
                    : BinaryPrimitives.ReadUInt16LittleEndian(slice);
                var scaled = raw * scale;
                if (double.IsFinite(scaled)) numericValue = scaled;
                return FormatNumeric(raw, scale, hasScale);
            }
            case "int16":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadInt16BigEndian(slice)
                    : BinaryPrimitives.ReadInt16LittleEndian(slice);
                var scaled = raw * scale;
                if (double.IsFinite(scaled)) numericValue = scaled;
                return FormatNumeric(raw, scale, hasScale);
            }
            case "uint32":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadUInt32BigEndian(slice)
                    : BinaryPrimitives.ReadUInt32LittleEndian(slice);
                var scaled = raw * scale;
                if (double.IsFinite(scaled)) numericValue = scaled;
                return FormatNumeric(raw, scale, hasScale);
            }
            case "int32":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadInt32BigEndian(slice)
                    : BinaryPrimitives.ReadInt32LittleEndian(slice);
                var scaled = raw * scale;
                if (double.IsFinite(scaled)) numericValue = scaled;
                return FormatNumeric(raw, scale, hasScale);
            }
            case "float32":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadSingleBigEndian(slice)
                    : BinaryPrimitives.ReadSingleLittleEndian(slice);
                var scaled = raw * scale;
                if (double.IsFinite(scaled)) numericValue = scaled;
                return scaled.ToString("F3", CultureInfo.InvariantCulture);
            }
            case "float64":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadDoubleBigEndian(slice)
                    : BinaryPrimitives.ReadDoubleLittleEndian(slice);
                var scaled = raw * scale;
                if (double.IsFinite(scaled)) numericValue = scaled;
                return scaled.ToString("F4", CultureInfo.InvariantCulture);
            }
            case "ascii":
                return Encoding.UTF8.GetString(slice).TrimEnd('\0');
            default:
                return PayloadCodec.ToSpacedHex(slice);
        }
    }

    private static string FormatNumeric(double raw, double scale, bool hasScale) =>
        hasScale
            ? (raw * scale).ToString("F3", CultureInfo.InvariantCulture)
            : raw.ToString("F0", CultureInfo.InvariantCulture);
}
