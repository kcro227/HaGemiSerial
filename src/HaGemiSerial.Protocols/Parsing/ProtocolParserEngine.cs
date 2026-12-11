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
    string Unit);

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

        foreach (var cfg in rules.Where(r => r.IsEnabled))
        {
            try
            {
                var header = PayloadCodec.ParseHex(cfg.HeaderHex);
                list.Add(new CompiledProtocolRule(cfg, header));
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
                if (f.ByteOffset < 0 || f.ByteOffset >= frame.Length)
                {
                    continue;
                }

                var fieldLen = ResolveFieldLength(f);
                if (f.ByteOffset + fieldLen > frame.Length)
                {
                    continue;
                }

                var slice = frame.Slice(f.ByteOffset, fieldLen);
                var valueText = DecodeFieldValue(slice, f);
                fields.Add(new ParsedFieldValue(
                    f.Name,
                    f.DataType,
                    PayloadCodec.ToSpacedHex(slice),
                    valueText,
                    f.Unit));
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

    private static int ResolveFieldLength(ProtocolFieldConfig field) => field.DataType.ToLowerInvariant() switch
    {
        "uint8" or "int8" => 1,
        "uint16" or "int16" => 2,
        "uint32" or "int32" or "float32" => 4,
        "float64" => 8,
        _ => Math.Max(1, field.Length),
    };

    private static string DecodeFieldValue(ReadOnlySpan<byte> slice, ProtocolFieldConfig field)
    {
        var type = field.DataType.ToLowerInvariant();
        var scale = Math.Abs(field.Scale) < 1e-12 ? 1.0 : field.Scale;
        var hasScale = Math.Abs(scale - 1.0) > 1e-12;

        switch (type)
        {
            case "uint8":
                return FormatNumeric(slice[0], scale, hasScale);
            case "int8":
                return FormatNumeric((sbyte)slice[0], scale, hasScale);
            case "uint16":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadUInt16BigEndian(slice)
                    : BinaryPrimitives.ReadUInt16LittleEndian(slice);
                return FormatNumeric(raw, scale, hasScale);
            }
            case "int16":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadInt16BigEndian(slice)
                    : BinaryPrimitives.ReadInt16LittleEndian(slice);
                return FormatNumeric(raw, scale, hasScale);
            }
            case "uint32":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadUInt32BigEndian(slice)
                    : BinaryPrimitives.ReadUInt32LittleEndian(slice);
                return FormatNumeric(raw, scale, hasScale);
            }
            case "int32":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadInt32BigEndian(slice)
                    : BinaryPrimitives.ReadInt32LittleEndian(slice);
                return FormatNumeric(raw, scale, hasScale);
            }
            case "float32":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadSingleBigEndian(slice)
                    : BinaryPrimitives.ReadSingleLittleEndian(slice);
                return (raw * scale).ToString("F3", CultureInfo.InvariantCulture);
            }
            case "float64":
            {
                var raw = field.BigEndian
                    ? BinaryPrimitives.ReadDoubleBigEndian(slice)
                    : BinaryPrimitives.ReadDoubleLittleEndian(slice);
                return (raw * scale).ToString("F4", CultureInfo.InvariantCulture);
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
