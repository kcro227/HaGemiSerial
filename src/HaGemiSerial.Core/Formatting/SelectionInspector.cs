using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace HaGemiSerial.Core.Formatting;

/// <summary>
/// Instant selection inspector: decodes selected RX text or HEX bytes into byte count,
/// HEX preview, and numeric interpretations (UInt16/Int16/UInt32/Int32/Float32 LE) for rapid protocol debugging.
/// </summary>
public static class SelectionInspector
{
    public static string? Inspect(string? selectedText, bool isHexDisplay, Encoding? encoding = null)
    {
        if (string.IsNullOrWhiteSpace(selectedText))
        {
            return null;
        }

        var trimmed = selectedText.Trim();
        byte[] bytes;
        var parsedAsHex = false;

        if (TryParseHexBytes(trimmed, isHexDisplay, out var hexBytes))
        {
            bytes = hexBytes;
            parsedAsHex = true;
        }
        else
        {
            bytes = (encoding ?? Encoding.UTF8).GetBytes(selectedText);
        }

        if (bytes.Length == 0)
        {
            return null;
        }

        var sb = new StringBuilder(128);
        sb.Append(CultureInfo.InvariantCulture, $"已选 {bytes.Length} B");

        if (bytes.Length <= 8)
        {
            sb.Append(" | HEX: ");
            for (var i = 0; i < bytes.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        if (bytes.Length == 1)
        {
            sb.Append(CultureInfo.InvariantCulture, $" | U8:{bytes[0]} I8:{(sbyte)bytes[0]}");
        }
        else if (bytes.Length == 2)
        {
            var u16 = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
            var i16 = BinaryPrimitives.ReadInt16LittleEndian(bytes);
            var u16Be = BinaryPrimitives.ReadUInt16BigEndian(bytes);
            sb.Append(CultureInfo.InvariantCulture, $" | LE U16:{u16} I16:{i16} | BE U16:{u16Be}");
        }
        else if (bytes.Length == 4)
        {
            var u32 = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            var i32 = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            var f32 = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            sb.Append(CultureInfo.InvariantCulture, $" | LE U32:{u32} I32:{i32} F32:{f32:G5}");
        }
        else if (bytes.Length == 8)
        {
            var u64 = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
            var f64 = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
            sb.Append(CultureInfo.InvariantCulture, $" | LE U64:{u64} F64:{f64:G6}");
        }
        else if (!parsedAsHex)
        {
            sb.Append(CultureInfo.InvariantCulture, $" | {selectedText.Length} 字符");
        }

        return sb.ToString();
    }

    private static bool TryParseHexBytes(string input, bool isHexDisplay, out byte[] bytes)
    {
        bytes = [];
        var tokens = input.Split([' ', '\t', '\r', '\n', ',', ';', '-', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || tokens.Length > 64)
        {
            return false;
        }

        // In ASCII text display mode, avoid misinterpreting plain words/numbers like "2026" or "DEAD"
        // as HEX bytes: require explicit "0x" prefix or multiple 2-char hex tokens.
        var hasExplicitPrefix = false;
        var allTwoCharTokens = true;
        var list = new List<byte>(tokens.Length);
        foreach (var rawTok in tokens)
        {
            var prefixed = rawTok.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            if (prefixed) hasExplicitPrefix = true;
            var tok = prefixed ? rawTok[2..] : rawTok;
            if (tok.Length == 2 && byte.TryParse(tok, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                list.Add(b);
            }
            else if (tok.Length > 2 && tok.Length % 2 == 0)
            {
                allTwoCharTokens = false;
                for (var i = 0; i < tok.Length; i += 2)
                {
                    if (!byte.TryParse(tok.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var part))
                    {
                        return false;
                    }
                    list.Add(part);
                }
            }
            else
            {
                return false;
            }
        }

        if (!isHexDisplay && !hasExplicitPrefix && !(allTwoCharTokens && tokens.Length >= 2))
        {
            return false;
        }

        bytes = [.. list];
        return bytes.Length > 0;
    }
}
