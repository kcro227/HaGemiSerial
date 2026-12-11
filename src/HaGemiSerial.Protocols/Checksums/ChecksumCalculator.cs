using System.Buffers.Binary;

namespace HaGemiSerial.Protocols.Checksums;

public static class ChecksumCalculator
{
    public static readonly string[] SupportedModes =
    [
        "None",
        "CRC16-Modbus",
        "CRC16-CCITT",
        "CRC32",
        "Sum8",
        "XOR/LRC",
    ];

    public static ushort ComputeCrc16Modbus(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        for (var i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x0001) != 0
                    ? (ushort)((crc >> 1) ^ 0xA001)
                    : (ushort)(crc >> 1);
            }
        }

        return crc;
    }

    public static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data, ushort initial = 0xFFFF)
    {
        var crc = initial;
        for (var i = 0; i < data.Length; i++)
        {
            crc ^= (ushort)(data[i] << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0
                    ? (ushort)((crc << 1) ^ 0x1021)
                    : (ushort)(crc << 1);
            }
        }

        return crc;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        for (var i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0
                    ? (crc >> 1) ^ 0xEDB88320u
                    : crc >> 1;
            }
        }

        return ~crc;
    }

    public static byte ComputeSum8(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (var i = 0; i < data.Length; i++)
        {
            sum += data[i];
        }

        return (byte)(sum & 0xFF);
    }

    public static byte ComputeXorLrc(ReadOnlySpan<byte> data)
    {
        byte acc = 0;
        for (var i = 0; i < data.Length; i++)
        {
            acc ^= data[i];
        }

        return acc;
    }

    public static int GetChecksumByteLength(string? mode) => mode switch
    {
        "CRC16-Modbus" or "CRC16-CCITT" => 2,
        "CRC32" => 4,
        "Sum8" or "XOR/LRC" => 1,
        _ => 0,
    };

    public static byte[] AppendChecksum(ReadOnlySpan<byte> payload, string? mode)
    {
        var checkLen = GetChecksumByteLength(mode);
        if (checkLen == 0)
        {
            return payload.ToArray();
        }

        var result = new byte[payload.Length + checkLen];
        payload.CopyTo(result);
        var tail = result.AsSpan(payload.Length, checkLen);

        switch (mode)
        {
            case "CRC16-Modbus":
                BinaryPrimitives.WriteUInt16LittleEndian(tail, ComputeCrc16Modbus(payload));
                break;
            case "CRC16-CCITT":
                BinaryPrimitives.WriteUInt16BigEndian(tail, ComputeCrc16Ccitt(payload));
                break;
            case "CRC32":
                BinaryPrimitives.WriteUInt32LittleEndian(tail, ComputeCrc32(payload));
                break;
            case "Sum8":
                tail[0] = ComputeSum8(payload);
                break;
            case "XOR/LRC":
                tail[0] = ComputeXorLrc(payload);
                break;
        }

        return result;
    }

    public static bool VerifyChecksum(ReadOnlySpan<byte> fullFrame, string? mode)
    {
        var checkLen = GetChecksumByteLength(mode);
        if (checkLen == 0)
        {
            return true;
        }

        if (fullFrame.Length <= checkLen)
        {
            return false;
        }

        var body = fullFrame[..^checkLen];
        var tail = fullFrame[^checkLen..];

        return mode switch
        {
            "CRC16-Modbus" => BinaryPrimitives.ReadUInt16LittleEndian(tail) == ComputeCrc16Modbus(body),
            "CRC16-CCITT" => BinaryPrimitives.ReadUInt16BigEndian(tail) == ComputeCrc16Ccitt(body),
            "CRC32" => BinaryPrimitives.ReadUInt32LittleEndian(tail) == ComputeCrc32(body),
            "Sum8" => tail[0] == ComputeSum8(body),
            "XOR/LRC" => tail[0] == ComputeXorLrc(body),
            _ => true,
        };
    }
}
