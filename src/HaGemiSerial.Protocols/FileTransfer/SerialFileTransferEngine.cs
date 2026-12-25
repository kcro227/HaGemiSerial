using System.Diagnostics;
using System.Globalization;
using System.Text;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Protocols.Checksums;

namespace HaGemiSerial.Protocols.FileTransfer;

public enum FileTransferProtocol
{
    RawBinary = 0,
    XModem128 = 1,
    XModem1K = 2,
    YModem = 3,
    ZModem = 4,
}

public sealed record FileTransferProgress(
    long BytesSent,
    long TotalBytes,
    int PacketNumber,
    int Retries,
    double BytesPerSecond,
    string StatusText)
{
    public double Percent => TotalBytes > 0 ? Math.Clamp(BytesSent * 100.0 / TotalBytes, 0, 100) : 0;
}

/// <summary>
/// Industrial serial file transfer engine supporting Raw Binary streaming plus standard
/// XModem (128B / 1K + CRC16), YModem (Batch), and ZModem (ZBIN/ZHEX + ZDLE escaping).
/// </summary>
public static class SerialFileTransferEngine
{
    public const byte SOH = 0x01;
    public const byte STX = 0x02;
    public const byte EOT = 0x04;
    public const byte ACK = 0x06;
    public const byte NAK = 0x15;
    public const byte CAN = 0x18;
    public const byte SUB = 0x1A;
    public const byte CharC = (byte)'C';

    // ZModem framing constants
    public const byte ZPAD = (byte)'*';
    public const byte ZDLE = 0x18;
    public const byte ZBIN = (byte)'A';
    public const byte ZHEX = (byte)'B';
    public const byte ZBIN32 = (byte)'C';
    public const byte ZRQINIT = 0;
    public const byte ZRINIT = 1;
    public const byte ZFILE = 4;
    public const byte ZFIN = 8;
    public const byte ZRPOS = 9;
    public const byte ZDATA = 10;
    public const byte ZEOF = 11;
    public const byte ZCRCG = (byte)'i';
    public const byte ZCRCE = (byte)'h';
    public const byte ZCRCW = (byte)'k';

    public static async Task SendFileAsync(
        ISerialTransport transport,
        string filePath,
        FileTransferProtocol protocol,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException("Transfer source file not found.", filePath);
        }

        var fileBytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
        var fileName = Path.GetFileName(filePath);

        await SendBytesAsync(transport, fileName, fileBytes, protocol, progress, cancellationToken).ConfigureAwait(false);
    }

    public static Task SendBytesAsync(
        ISerialTransport transport,
        string fileName,
        ReadOnlyMemory<byte> data,
        FileTransferProtocol protocol,
        IProgress<FileTransferProgress>? progress = null,
        CancellationToken cancellationToken = default) => protocol switch
    {
        FileTransferProtocol.RawBinary => SendRawAsync(transport, data, progress, cancellationToken),
        FileTransferProtocol.XModem128 => SendXOrYModemAsync(transport, fileName, data, blockSize: 128, isYModem: false, progress, cancellationToken),
        FileTransferProtocol.XModem1K => SendXOrYModemAsync(transport, fileName, data, blockSize: 1024, isYModem: false, progress, cancellationToken),
        FileTransferProtocol.YModem => SendXOrYModemAsync(transport, fileName, data, blockSize: 1024, isYModem: true, progress, cancellationToken),
        FileTransferProtocol.ZModem => SendZModemAsync(transport, fileName, data, progress, cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
    };

    private static async Task SendRawAsync(
        ISerialTransport transport,
        ReadOnlyMemory<byte> data,
        IProgress<FileTransferProgress>? progress,
        CancellationToken ct)
    {
        const int chunkSize = 4096;
        var sw = Stopwatch.StartNew();
        var offset = 0;
        var packet = 0;

        while (offset < data.Length)
        {
            ct.ThrowIfCancellationRequested();
            var len = Math.Min(chunkSize, data.Length - offset);
            await transport.WriteAsync(data.Slice(offset, len), ct).ConfigureAwait(false);
            offset += len;
            packet++;
            var bps = offset / Math.Max(0.001, sw.Elapsed.TotalSeconds);
            progress?.Report(new FileTransferProgress(offset, data.Length, packet, 0, bps, "Sending Raw Binary..."));
        }

        progress?.Report(new FileTransferProgress(data.Length, data.Length, packet, 0, data.Length / Math.Max(0.001, sw.Elapsed.TotalSeconds), "Completed"));
    }

    private static async Task SendXOrYModemAsync(
        ISerialTransport transport,
        string fileName,
        ReadOnlyMemory<byte> data,
        int blockSize,
        bool isYModem,
        IProgress<FileTransferProgress>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var retries = 0;
        var oneByte = new byte[1];
        progress?.Report(new FileTransferProgress(0, data.Length, 0, 0, 0, "Waiting for receiver 'C' / NAK..."));

        var startByte = await WaitForHandshakeByteAsync(transport, oneByte, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        var useCrc = startByte == CharC;

        // YModem block 0: filename\0size\0 (truncate ONLY filename if needed so decimal byte size is never corrupted)
        if (isYModem)
        {
            var headerPayload = new byte[128];
            var sizeBytes = Encoding.ASCII.GetBytes(data.Length.ToString(CultureInfo.InvariantCulture));
            var maxNameBytes = Math.Max(1, 128 - sizeBytes.Length - 2);
            var rawNameBytes = Encoding.ASCII.GetBytes(fileName);
            var nameLen = Math.Min(rawNameBytes.Length, maxNameBytes);
            rawNameBytes.AsSpan(0, nameLen).CopyTo(headerPayload);
            headerPayload[nameLen] = 0;
            sizeBytes.CopyTo(headerPayload.AsSpan(nameLen + 1));
            headerPayload[nameLen + 1 + sizeBytes.Length] = 0;

            retries += await SendModemBlockWithRetriesAsync(transport, oneByte, blockNumber: 0, headerPayload, useCrc, ct).ConfigureAwait(false);

            // Receiver sends 'C' after ACKing block 0 (skip any stray banner/CRLF bytes)
            var ready = await WaitForHandshakeByteAsync(transport, oneByte, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            useCrc = ready == CharC;
        }

        var packetNum = 1;
        var offset = 0;
        var blockBuf = new byte[blockSize];

        while (offset < data.Length)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = data.Length - offset;
            var actualLen = Math.Min(blockSize, remaining);
            data.Span.Slice(offset, actualLen).CopyTo(blockBuf);
            if (actualLen < blockSize)
            {
                // Both XModem and YModem pad partial data blocks with CPMEOF (0x1A / SUB)
                blockBuf.AsSpan(actualLen).Fill(SUB);
            }

            retries += await SendModemBlockWithRetriesAsync(transport, oneByte, (byte)(packetNum & 0xFF), blockBuf, useCrc, ct).ConfigureAwait(false);

            offset += actualLen;
            var bps = offset / Math.Max(0.001, sw.Elapsed.TotalSeconds);
            progress?.Report(new FileTransferProgress(offset, data.Length, packetNum, retries, bps, $"Transferring block #{packetNum}..."));
            packetNum++;
        }

        // Send EOT
        var eotAcked = false;
        var eotPacket = new[] { EOT };
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await transport.WriteAsync(eotPacket, ct).ConfigureAwait(false);
            byte resp;
            try
            {
                resp = await ReadSingleControlByteAsync(transport, oneByte, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                retries++;
                continue;
            }

            if (resp == ACK)
            {
                eotAcked = true;
                break;
            }

            if (resp == NAK)
            {
                retries++;
            }
        }

        if (!eotAcked)
        {
            throw new IOException("Receiver did not ACK EOT.");
        }

        if (isYModem)
        {
            // Final empty block 0 terminates YModem batch; some embedded bootloaders finish immediately after ACKing EOT
            byte nextC;
            try
            {
                nextC = await WaitForHandshakeByteAsync(transport, oneByte, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                nextC = 0;
            }

            if (nextC is CharC or NAK)
            {
                var emptyHeader = new byte[128];
                retries += await SendModemBlockWithRetriesAsync(transport, oneByte, 0, emptyHeader, nextC == CharC, ct).ConfigureAwait(false);
            }
        }

        progress?.Report(new FileTransferProgress(data.Length, data.Length, packetNum - 1, retries, data.Length / Math.Max(0.001, sw.Elapsed.TotalSeconds), "Completed"));
    }

    private static async Task<int> SendModemBlockWithRetriesAsync(
        ISerialTransport transport,
        byte[] oneByte,
        byte blockNumber,
        byte[] payload,
        bool useCrc,
        CancellationToken ct)
    {
        var headerByte = payload.Length == 1024 ? STX : SOH;
        var trailerLen = useCrc ? 2 : 1;
        var frame = new byte[3 + payload.Length + trailerLen];
        frame[0] = headerByte;
        frame[1] = blockNumber;
        frame[2] = (byte)(0xFF - blockNumber);
        payload.CopyTo(frame, 3);

        if (useCrc)
        {
            var crc = ChecksumCalculator.ComputeCrc16Ccitt(payload, initial: 0x0000);
            frame[^2] = (byte)(crc >> 8);
            frame[^1] = (byte)(crc & 0xFF);
        }
        else
        {
            frame[^1] = ChecksumCalculator.ComputeSum8(payload);
        }

        var retries = 0;
        var consecutiveCan = 0;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            await transport.WriteAsync(frame, ct).ConfigureAwait(false);
            byte resp;
            try
            {
                resp = await ReadSingleControlByteAsync(transport, oneByte, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                retries++;
                continue;
            }

            if (resp == ACK)
            {
                return retries;
            }

            if (resp == CAN)
            {
                consecutiveCan++;
                if (consecutiveCan < 2)
                {
                    // Check immediately for a second buffered CAN before retransmitting the entire block
                    try
                    {
                        var confirm = await ReadSingleControlByteAsync(transport, oneByte, TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
                        if (confirm == CAN) consecutiveCan++;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // Single stray CAN -> fall through to retry
                    }
                }

                if (consecutiveCan >= 2)
                {
                    throw new OperationCanceledException("Transfer canceled by remote receiver (CAN).");
                }
            }
            else
            {
                consecutiveCan = 0;
            }

            retries++;
        }

        throw new IOException($"Block {blockNumber} exceeded maximum retries.");
    }

    private static async Task SendZModemAsync(
        ISerialTransport transport,
        string fileName,
        ReadOnlyMemory<byte> data,
        IProgress<FileTransferProgress>? progress,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var oneByte = new byte[1];
        progress?.Report(new FileTransferProgress(0, data.Length, 0, 0, 0, "ZModem: Sending ZRQINIT..."));

        // 1. Send ZRQINIT hex header
        await transport.WriteAsync(BuildZHexHeader(ZRQINIT, 0), ct).ConfigureAwait(false);

        // 2. Expect ZRINIT
        var (hdrType, _) = await ReadZHeaderAsync(transport, oneByte, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (hdrType != ZRINIT)
        {
            throw new IOException($"ZModem: Expected ZRINIT (1), received frame type {hdrType}.");
        }

        // 3. Send ZFILE binary header + file info subpacket
        await transport.WriteAsync(BuildZBinHeader(ZFILE, 0), ct).ConfigureAwait(false);
        var fileMeta = Encoding.ASCII.GetBytes($"{fileName}\0{data.Length.ToString(CultureInfo.InvariantCulture)}\0");
        await transport.WriteAsync(BuildZDataSubpacket(fileMeta, ZCRCW), ct).ConfigureAwait(false);

        // 4. Expect ZRPOS
        var (posType, startPos) = await ReadZHeaderAsync(transport, oneByte, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (posType != ZRPOS)
        {
            throw new IOException($"ZModem: Expected ZRPOS (9), received frame type {posType}.");
        }

        // 5. Send ZDATA header + ZDLE-escaped 1024B subpackets (skip ZDATA for 0-byte files)
        var offset = (int)Math.Clamp(startPos, 0, data.Length);
        var packet = 0;
        if (offset < data.Length)
        {
            await transport.WriteAsync(BuildZBinHeader(ZDATA, (uint)offset), ct).ConfigureAwait(false);

            const int subpacketSize = 1024;
            while (offset < data.Length)
            {
                ct.ThrowIfCancellationRequested();
                var len = Math.Min(subpacketSize, data.Length - offset);
                var isLast = offset + len >= data.Length;
                var subpacket = BuildZDataSubpacket(data.Span.Slice(offset, len), isLast ? ZCRCE : ZCRCG);
                await transport.WriteAsync(subpacket, ct).ConfigureAwait(false);
                offset += len;
                packet++;

                var bps = offset / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                progress?.Report(new FileTransferProgress(offset, data.Length, packet, 0, bps, $"ZModem: Subpacket #{packet}"));
            }
        }

        // 6. Send ZEOF and await ZRINIT
        await transport.WriteAsync(BuildZHexHeader(ZEOF, (uint)data.Length), ct).ConfigureAwait(false);
        var (eofResp, _) = await ReadZHeaderAsync(transport, oneByte, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        if (eofResp != ZRINIT)
        {
            throw new IOException($"ZModem: Expected ZRINIT after ZEOF, got {eofResp}.");
        }

        // 7. Send ZFIN and finish with "OO"
        await transport.WriteAsync(BuildZHexHeader(ZFIN, 0), ct).ConfigureAwait(false);
        _ = await ReadZHeaderAsync(transport, oneByte, TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        await transport.WriteAsync("OO"u8.ToArray(), ct).ConfigureAwait(false);

        progress?.Report(new FileTransferProgress(data.Length, data.Length, packet, 0, data.Length / Math.Max(0.001, sw.Elapsed.TotalSeconds), "ZModem Completed"));
    }

    public static byte[] BuildZHexHeader(byte type, uint param)
    {
        Span<byte> raw =
        [
            type,
            (byte)(param & 0xFF),
            (byte)((param >> 8) & 0xFF),
            (byte)((param >> 16) & 0xFF),
            (byte)((param >> 24) & 0xFF),
        ];

        var crc = ChecksumCalculator.ComputeCrc16Ccitt(raw, initial: 0x0000);
        var sb = new StringBuilder(24);
        sb.Append("**");
        sb.Append((char)ZDLE);
        sb.Append((char)ZHEX);
        for (var i = 0; i < raw.Length; i++)
        {
            sb.Append(raw[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        sb.Append(((byte)(crc >> 8)).ToString("x2", CultureInfo.InvariantCulture));
        sb.Append(((byte)(crc & 0xFF)).ToString("x2", CultureInfo.InvariantCulture));
        sb.Append("\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    public static byte[] BuildZBinHeader(byte type, uint param)
    {
        Span<byte> raw =
        [
            type,
            (byte)(param & 0xFF),
            (byte)((param >> 8) & 0xFF),
            (byte)((param >> 16) & 0xFF),
            (byte)((param >> 24) & 0xFF),
        ];

        var crc = ChecksumCalculator.ComputeCrc16Ccitt(raw, initial: 0x0000);
        using var ms = new MemoryStream(20);
        ms.WriteByte(ZPAD);
        ms.WriteByte(ZDLE);
        ms.WriteByte(ZBIN);
        WriteZdleEscaped(ms, raw);
        Span<byte> crcBytes = [(byte)(crc >> 8), (byte)(crc & 0xFF)];
        WriteZdleEscaped(ms, crcBytes);
        return ms.ToArray();
    }

    public static byte[] BuildZDataSubpacket(ReadOnlySpan<byte> payload, byte frameEnd)
    {
        // ZModem CRC covers payload + frameEnd byte
        var crcBuf = new byte[payload.Length + 1];
        payload.CopyTo(crcBuf);
        crcBuf[^1] = frameEnd;
        var crc = ChecksumCalculator.ComputeCrc16Ccitt(crcBuf, initial: 0x0000);

        using var ms = new MemoryStream(payload.Length + 32);
        WriteZdleEscaped(ms, payload);
        ms.WriteByte(ZDLE);
        ms.WriteByte(frameEnd);
        Span<byte> crcBytes = [(byte)(crc >> 8), (byte)(crc & 0xFF)];
        WriteZdleEscaped(ms, crcBytes);
        return ms.ToArray();
    }

    private static void WriteZdleEscaped(MemoryStream ms, ReadOnlySpan<byte> data)
    {
        for (var i = 0; i < data.Length; i++)
        {
            var b = data[i];
            if (b is ZDLE or 0x10 or 0x11 or 0x13 or 0x90 or 0x91 or 0x93)
            {
                ms.WriteByte(ZDLE);
                ms.WriteByte((byte)(b ^ 0x40));
            }
            else
            {
                ms.WriteByte(b);
            }
        }
    }

    private static async Task<(byte Type, uint Param)> ReadZHeaderAsync(
        ISerialTransport transport,
        byte[] oneByte,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            // Scan for ZDLE followed by ZHEX ('B'), ZBIN ('A'), or ZBIN32 ('C')
            var consecutiveCan = 0;
            while (true)
            {
                var b = await ReadOneByteAsync(transport, oneByte, timeoutCts.Token).ConfigureAwait(false);
                if (b != ZDLE)
                {
                    consecutiveCan = 0;
                    continue;
                }

                if (++consecutiveCan >= 5)
                {
                    throw new OperationCanceledException("ZModem transfer canceled by remote receiver (ZCAN).");
                }

                var kind = await ReadOneByteAsync(transport, oneByte, timeoutCts.Token).ConfigureAwait(false);
                if (kind == ZDLE)
                {
                    if (++consecutiveCan >= 5)
                    {
                        throw new OperationCanceledException("ZModem transfer canceled by remote receiver (ZCAN).");
                    }
                    continue;
                }

                consecutiveCan = 0;
                if (kind == ZHEX)
                {
                    var hexChars = new byte[14];
                    for (var i = 0; i < 14; i++)
                    {
                        hexChars[i] = await ReadOneByteAsync(transport, oneByte, timeoutCts.Token).ConfigureAwait(false);
                    }

                    byte[] raw;
                    try
                    {
                        raw = Convert.FromHexString(Encoding.ASCII.GetString(hexChars));
                    }
                    catch (FormatException)
                    {
                        continue;
                    }

                    var expectedCrc = (ushort)((raw[5] << 8) | raw[6]);
                    var actualCrc = ChecksumCalculator.ComputeCrc16Ccitt(raw.AsSpan(0, 5), initial: 0x0000);
                    if (expectedCrc != actualCrc)
                    {
                        throw new IOException("ZModem ZHEX header CRC mismatch.");
                    }

                    var param = (uint)(raw[1] | (raw[2] << 8) | (raw[3] << 16) | (raw[4] << 24));
                    return (raw[0], param);
                }

                if (kind == ZBIN)
                {
                    var raw = new byte[7];
                    for (var i = 0; i < 7; i++)
                    {
                        raw[i] = await ReadZdleByteAsync(transport, oneByte, timeoutCts.Token).ConfigureAwait(false);
                    }

                    var expectedCrc = (ushort)((raw[5] << 8) | raw[6]);
                    var actualCrc = ChecksumCalculator.ComputeCrc16Ccitt(raw.AsSpan(0, 5), initial: 0x0000);
                    if (expectedCrc != actualCrc)
                    {
                        throw new IOException("ZModem ZBIN header CRC mismatch.");
                    }

                    var param = (uint)(raw[1] | (raw[2] << 8) | (raw[3] << 16) | (raw[4] << 24));
                    return (raw[0], param);
                }

                if (kind == ZBIN32)
                {
                    var raw = new byte[9];
                    for (var i = 0; i < 9; i++)
                    {
                        raw[i] = await ReadZdleByteAsync(transport, oneByte, timeoutCts.Token).ConfigureAwait(false);
                    }

                    var expectedCrc = (uint)(raw[5] | (raw[6] << 8) | (raw[7] << 16) | (raw[8] << 24));
                    var actualCrc = ChecksumCalculator.ComputeCrc32(raw.AsSpan(0, 5));
                    if (expectedCrc != actualCrc)
                    {
                        throw new IOException("ZModem ZBIN32 header CRC mismatch.");
                    }

                    var param = (uint)(raw[1] | (raw[2] << 8) | (raw[3] << 16) | (raw[4] << 24));
                    return (raw[0], param);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for ZModem receiver header.");
        }
    }

    private static async Task<byte> ReadZdleByteAsync(ISerialTransport transport, byte[] oneByte, CancellationToken ct)
    {
        var b = await ReadOneByteAsync(transport, oneByte, ct).ConfigureAwait(false);
        if (b == ZDLE)
        {
            var next = await ReadOneByteAsync(transport, oneByte, ct).ConfigureAwait(false);
            return next switch
            {
                (byte)'l' => 0x7F, // ZRUB0
                (byte)'m' => 0xFF, // ZRUB1
                ZDLE => throw new OperationCanceledException("ZModem transfer canceled by remote receiver (ZCAN)."),
                _ => (byte)(next ^ 0x40),
            };
        }

        return b;
    }

    private static async Task<byte> WaitForHandshakeByteAsync(ISerialTransport transport, byte[] oneByte, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        var consecutiveCan = 0;
        while (true)
        {
            byte b;
            try
            {
                b = await ReadOneByteAsync(transport, oneByte, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for receiver handshake ('C' / NAK).");
            }

            if (b is CharC or NAK)
            {
                return b;
            }

            if (b == CAN && ++consecutiveCan >= 2)
            {
                throw new OperationCanceledException("Transfer canceled by remote receiver (CAN).");
            }

            if (b != CAN)
            {
                consecutiveCan = 0;
            }
        }
    }

    private static async Task<byte> ReadSingleControlByteAsync(ISerialTransport transport, byte[] oneByte, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        return await ReadOneByteAsync(transport, oneByte, timeoutCts.Token).ConfigureAwait(false);
    }

    private static async Task<byte> ReadOneByteAsync(ISerialTransport transport, byte[] oneByte, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var n = await transport.ReadAsync(oneByte, ct).ConfigureAwait(false);
            if (n > 0)
            {
                return oneByte[0];
            }

            // Win32 ReadFile returns 0 after ReadTotalTimeoutConstant (12ms) when remote MCU is silent;
            // only treat as EOF when the transport is actually closed, and yield briefly to avoid 100% CPU spin.
            if (!transport.IsOpen)
            {
                throw new EndOfStreamException("Serial transport is closed.");
            }

            await Task.Delay(5, ct).ConfigureAwait(false);
        }
    }
}
