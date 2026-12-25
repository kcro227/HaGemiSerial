using System.Buffers.Binary;

namespace HaGemiSerial.Protocols.Checksums;

public sealed class Crc16ModbusAlgorithm : IChecksumAlgorithm
{
    public string Name => "CRC16-Modbus";
    public int OutputLength => 2;

    public void Compute(ReadOnlySpan<byte> input, Span<byte> destination) =>
        BinaryPrimitives.WriteUInt16LittleEndian(destination, ChecksumCalculator.ComputeCrc16Modbus(input));
}

public sealed class Crc16CcittAlgorithm : IChecksumAlgorithm
{
    public string Name => "CRC16-CCITT";
    public int OutputLength => 2;

    public void Compute(ReadOnlySpan<byte> input, Span<byte> destination) =>
        BinaryPrimitives.WriteUInt16BigEndian(destination, ChecksumCalculator.ComputeCrc16Ccitt(input));
}

public sealed class Crc32Algorithm : IChecksumAlgorithm
{
    public string Name => "CRC32";
    public int OutputLength => 4;

    public void Compute(ReadOnlySpan<byte> input, Span<byte> destination) =>
        BinaryPrimitives.WriteUInt32LittleEndian(destination, ChecksumCalculator.ComputeCrc32(input));
}

public sealed class Sum8Algorithm : IChecksumAlgorithm
{
    public string Name => "Sum8";
    public int OutputLength => 1;

    public void Compute(ReadOnlySpan<byte> input, Span<byte> destination) =>
        destination[0] = ChecksumCalculator.ComputeSum8(input);
}

public sealed class XorLrcAlgorithm : IChecksumAlgorithm
{
    public string Name => "XOR/LRC";
    public int OutputLength => 1;

    public void Compute(ReadOnlySpan<byte> input, Span<byte> destination) =>
        destination[0] = ChecksumCalculator.ComputeXorLrc(input);
}

public static class ChecksumCalculator
{
    private static readonly Lock RegistryLock = new();
    private static readonly List<string> OrderedModeNames = ["None"];
    private static readonly Dictionary<string, IChecksumAlgorithm> Algorithms = new(StringComparer.OrdinalIgnoreCase);
    private static volatile string[] _supportedModesSnapshot = ["None"];
    private static readonly ushort[] Crc16ModbusTable = BuildCrc16ModbusTable();
    private static readonly ushort[] Crc16CcittTable = BuildCrc16CcittTable();
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static ushort[] BuildCrc16ModbusTable()
    {
        var table = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (ushort)i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x0001) != 0 ? (ushort)((crc >> 1) ^ 0xA001) : (ushort)(crc >> 1);
            }
            table[i] = crc;
        }
        return table;
    }

    private static ushort[] BuildCrc16CcittTable()
    {
        var table = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            var crc = (ushort)(i << 8);
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
            table[i] = crc;
        }
        return table;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            table[i] = crc;
        }
        return table;
    }

    static ChecksumCalculator()
    {
        Register(new Crc16ModbusAlgorithm());
        Register(new Crc16CcittAlgorithm());
        Register(new Crc32Algorithm());
        Register(new Sum8Algorithm());
        Register(new XorLrcAlgorithm());
    }

    public static string[] SupportedModes => _supportedModesSnapshot;

    /// <summary>
    /// Registers or replaces a named <see cref="IChecksumAlgorithm"/> so it becomes available
    /// across TX encoding, protocol verification, and UI mode selectors.
    /// </summary>
    public static void Register(IChecksumAlgorithm algorithm)
    {
        ArgumentNullException.ThrowIfNull(algorithm);
        ArgumentException.ThrowIfNullOrWhiteSpace(algorithm.Name);
        if (algorithm.Name.Trim().Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Algorithm name 'None' is reserved.", nameof(algorithm));
        }
        if (algorithm.OutputLength <= 0 || algorithm.OutputLength > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(algorithm), "Checksum output length must be between 1 and 64 bytes.");
        }

        using (RegistryLock.EnterScope())
        {
            if (!Algorithms.ContainsKey(algorithm.Name))
            {
                OrderedModeNames.Add(algorithm.Name);
            }

            Algorithms[algorithm.Name] = algorithm;
            _supportedModesSnapshot = [.. OrderedModeNames];
        }
    }

    public static bool TryGetAlgorithm(string? mode, out IChecksumAlgorithm? algorithm)
    {
        if (string.IsNullOrWhiteSpace(mode) || mode.Equals("None", StringComparison.OrdinalIgnoreCase))
        {
            algorithm = null;
            return false;
        }

        using (RegistryLock.EnterScope())
        {
            return Algorithms.TryGetValue(mode, out algorithm);
        }
    }

    public static ushort ComputeCrc16Modbus(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        var table = Crc16ModbusTable;
        for (var i = 0; i < data.Length; i++)
        {
            crc = (ushort)((crc >> 8) ^ table[(crc ^ data[i]) & 0xFF]);
        }

        return crc;
    }

    public static ushort ComputeCrc16Ccitt(ReadOnlySpan<byte> data, ushort initial = 0xFFFF)
    {
        var crc = initial;
        var table = Crc16CcittTable;
        for (var i = 0; i < data.Length; i++)
        {
            crc = (ushort)((crc << 8) ^ table[((crc >> 8) ^ data[i]) & 0xFF]);
        }

        return crc;
    }

    public static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        var table = Crc32Table;
        for (var i = 0; i < data.Length; i++)
        {
            crc = (crc >> 8) ^ table[(crc ^ data[i]) & 0xFF];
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

    public static int GetChecksumByteLength(string? mode) =>
        TryGetAlgorithm(mode, out var algo) && algo is not null ? algo.OutputLength : 0;

    public static byte[] AppendChecksum(ReadOnlySpan<byte> payload, string? mode)
    {
        if (!TryGetAlgorithm(mode, out var algo) || algo is null)
        {
            return payload.ToArray();
        }

        var result = new byte[payload.Length + algo.OutputLength];
        payload.CopyTo(result);
        algo.Compute(payload, result.AsSpan(payload.Length, algo.OutputLength));
        return result;
    }

    public static bool VerifyChecksum(ReadOnlySpan<byte> fullFrame, string? mode)
    {
        if (!TryGetAlgorithm(mode, out var algo) || algo is null)
        {
            return true;
        }

        var checkLen = algo.OutputLength;
        if (fullFrame.Length <= checkLen)
        {
            return false;
        }

        var body = fullFrame[..^checkLen];
        var tail = fullFrame[^checkLen..];
        Span<byte> expected = stackalloc byte[checkLen];
        algo.Compute(body, expected);
        return tail.SequenceEqual(expected);
    }
}
