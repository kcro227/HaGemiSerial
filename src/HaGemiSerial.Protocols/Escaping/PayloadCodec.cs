using System.Globalization;
using System.Text;
using HaGemiSerial.Protocols.Checksums;

namespace HaGemiSerial.Protocols.Escaping;

public static class PayloadCodec
{
    public static byte[] ParseHex(string? hexInput)
    {
        if (string.IsNullOrWhiteSpace(hexInput))
        {
            return [];
        }

        var cleaned = new List<char>(hexInput.Length);
        var span = hexInput.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            var c = span[i];
            if (char.IsWhiteSpace(c) || c is ',' or ';' or '-' or ':')
            {
                i++;
                continue;
            }

            // Skip optional 0x / 0X prefix
            if (c == '0' && i + 1 < span.Length && (span[i + 1] == 'x' || span[i + 1] == 'X'))
            {
                i += 2;
                continue;
            }

            if (!Uri.IsHexDigit(c))
            {
                throw new FormatException($"Invalid HEX character '{c}' at position {i}.");
            }

            cleaned.Add(c);
            i++;
        }

        if (cleaned.Count % 2 != 0)
        {
            throw new FormatException("HEX payload must contain an even number of hexadecimal digits.");
        }

        var bytes = new byte[cleaned.Count / 2];
        for (var b = 0; b < bytes.Length; b++)
        {
            Span<char> pair = [cleaned[b * 2], cleaned[b * 2 + 1]];
            bytes[b] = byte.Parse(pair, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return bytes;
    }

    public static bool TryValidateHexTokens(string input, out int badIndex, out string badToken)
    {
        badIndex = 0;
        badToken = string.Empty;
        var tokens = input.Split([' ', '\t', '\r', '\n', ',', ';', '-'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var raw = tokens[i];
            var tok = raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? raw[2..] : raw;
            if (tok.Length == 0 || tok.Length % 2 != 0)
            {
                badIndex = i + 1;
                badToken = raw;
                return false;
            }

            for (var c = 0; c < tok.Length; c++)
            {
                if (!Uri.IsHexDigit(tok[c]))
                {
                    badIndex = i + 1;
                    badToken = raw;
                    return false;
                }
            }
        }

        return true;
    }

    public static byte[] UnescapeToBytes(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return [];
        }

        using var ms = new MemoryStream(input.Length);
        Span<byte> utf8Buf = stackalloc byte[4];
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == '\\' && i + 1 < input.Length)
            {
                var next = input[i + 1];
                switch (next)
                {
                    case 'r':
                        ms.WriteByte((byte)'\r');
                        i++;
                        continue;
                    case 'n':
                        ms.WriteByte((byte)'\n');
                        i++;
                        continue;
                    case 't':
                        ms.WriteByte((byte)'\t');
                        i++;
                        continue;
                    case '0':
                        ms.WriteByte(0);
                        i++;
                        continue;
                    case '\\':
                        ms.WriteByte((byte)'\\');
                        i++;
                        continue;
                    case 'x' when i + 3 < input.Length &&
                                  Uri.IsHexDigit(input[i + 2]) &&
                                  Uri.IsHexDigit(input[i + 3]):
                        var hexVal = byte.Parse(input.AsSpan(i + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        ms.WriteByte(hexVal);
                        i += 3;
                        continue;
                }
            }

            if (c < 128)
            {
                ms.WriteByte((byte)c);
            }
            else if (char.IsHighSurrogate(c) && i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
            {
                Span<char> pair = [c, input[i + 1]];
                var len = Encoding.UTF8.GetBytes(pair, utf8Buf);
                ms.Write(utf8Buf[..len]);
                i++;
            }
            else
            {
                Span<char> single = [c];
                var len = Encoding.UTF8.GetBytes(single, utf8Buf);
                ms.Write(utf8Buf[..len]);
            }
        }

        return ms.ToArray();
    }

    public static byte[] EncodeSendPayload(
        string input,
        bool isHex,
        bool enableEscape,
        string? lineEnding,
        string? checksumMode)
    {
        byte[] body;
        if (isHex)
        {
            body = ParseHex(input);
        }
        else if (enableEscape)
        {
            body = UnescapeToBytes(input);
        }
        else
        {
            body = Encoding.UTF8.GetBytes(input ?? string.Empty);
        }

        ReadOnlySpan<byte> eol = lineEnding switch
        {
            "LF" => "\n"u8,
            "CR" => "\r"u8,
            "CRLF" => "\r\n"u8,
            _ => [],
        };

        byte[] withEol;
        if (eol.IsEmpty)
        {
            withEol = body;
        }
        else
        {
            withEol = new byte[body.Length + eol.Length];
            body.CopyTo(withEol, 0);
            eol.CopyTo(withEol.AsSpan(body.Length));
        }

        return ChecksumCalculator.AppendChecksum(withEol, checksumMode);
    }

    public static string ToSpacedHex(ReadOnlySpan<byte> data, int maxBytes = 0)
    {
        if (data.IsEmpty)
        {
            return string.Empty;
        }

        var len = maxBytes > 0 ? Math.Min(data.Length, maxBytes) : data.Length;
        var chars = new char[len * 3 - 1];
        const string HexChars = "0123456789ABCDEF";
        var pos = 0;
        for (var i = 0; i < len; i++)
        {
            if (i > 0)
            {
                chars[pos++] = ' ';
            }

            var b = data[i];
            chars[pos++] = HexChars[b >> 4];
            chars[pos++] = HexChars[b & 0x0F];
        }

        return new string(chars);
    }
}
