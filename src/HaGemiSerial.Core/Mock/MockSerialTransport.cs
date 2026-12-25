using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Models;

namespace HaGemiSerial.Core.Mock;

public enum MockThroughputPreset
{
    LoopbackOnly = 0,
    Low50KBps = 1,
    Medium500KBps = 2,
    High2MBps = 3,
    Extreme10MBps = 4,
    Custom = 5,
}

public sealed record MockSerialOptions
{
    public string PortName { get; init; } = "MOCK1";
    public MockThroughputPreset Preset { get; init; } = MockThroughputPreset.High2MBps;
    public long CustomBytesPerSecond { get; init; } = 2L * 1024 * 1024;
    public int ChunkSizeBytes { get; init; } = 16 * 1024;
    public bool EnableLoopback { get; init; } = true;
    public bool UseAsciiTelemetryLines { get; init; } = true;

    public long ResolveTargetBytesPerSecond() => Preset switch
    {
        MockThroughputPreset.LoopbackOnly => 0,
        MockThroughputPreset.Low50KBps => 50L * 1024,
        MockThroughputPreset.Medium500KBps => 500L * 1024,
        MockThroughputPreset.High2MBps => 2L * 1024 * 1024,
        MockThroughputPreset.Extreme10MBps => 10L * 1024 * 1024,
        MockThroughputPreset.Custom => Math.Max(0, CustomBytesPerSecond),
        _ => 0,
    };
}

/// <summary>
/// Built-in high-speed mock serial transport supporting 50 KB/s up to 10 MB/s+ continuous streams
/// plus full-duplex loopback for hardware-free stress testing and protocol verification.
/// </summary>
public sealed class MockSerialTransport : ISerialTransport
{
    private readonly Lock _loopbackRemainderLock = new();
    private readonly MockSerialOptions _options;
    private byte[]? _patternBlock;
    private readonly Channel<(byte[] Buffer, int Length)> _loopbackChannel;

    private byte[]? _pendingLoopbackBuffer;
    private int _pendingLoopbackOffset;
    private int _pendingLoopbackLength;

    private SerialPortSettings _currentSettings = new();
    private SerialPinStates _pinStates = new(Dtr: true, Rts: true, Cts: true, Dsr: true, Dcd: true, Ri: false);
    private CancellationTokenSource? _sessionCts;
    private volatile bool _isOpen;

    private long _startTimestamp;
    private long _generatedBytes;
    private int _patternOffset;

    public MockSerialTransport(MockSerialOptions? options = null)
    {
        _options = options ?? new MockSerialOptions();
        _loopbackChannel = Channel.CreateBounded<(byte[], int)>(new BoundedChannelOptions(2048)
        {
            SingleReader = false,
            SingleWriter = false,
            // TryWrite returns false immediately on overflow so the producer can return the pooled buffer.
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public string PortName => string.IsNullOrWhiteSpace(_currentSettings.PortName)
        ? _options.PortName
        : _currentSettings.PortName;

    public bool IsOpen => _isOpen;
    public SerialPortSettings CurrentSettings => _currentSettings;
    public SerialPinStates PinStates => _pinStates;
    public MockSerialOptions MockOptions => _options;

    public event EventHandler<SerialPinStates>? PinStatesChanged;
    public event EventHandler<Exception?>? Disconnected;

    public Task OpenAsync(SerialPortSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _currentSettings = settings;
        var prevCts = Interlocked.Exchange(ref _sessionCts, new CancellationTokenSource());
        prevCts?.Cancel();
        prevCts?.Dispose();
        DrainLoopback();
        _startTimestamp = Stopwatch.GetTimestamp();
        _generatedBytes = 0;
        _patternOffset = 0;
        _pinStates = new SerialPinStates(
            Dtr: settings.DtrEnable,
            Rts: settings.RtsEnable,
            Cts: settings.RtsEnable,
            Dsr: settings.DtrEnable,
            Dcd: true,
            Ri: false);
        _isOpen = true;
        PinStatesChanged?.Invoke(this, _pinStates);
        return Task.CompletedTask;
    }

    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (!_isOpen)
        {
            return Task.CompletedTask;
        }

        _isOpen = false;
        _sessionCts?.Cancel();
        DrainLoopback();
        return Task.CompletedTask;
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_isOpen)
        {
            throw new InvalidOperationException("MockSerialTransport is not open.");
        }

        var sessionToken = CancellationToken.None;
        var cts = Volatile.Read(ref _sessionCts);
        CancellationTokenSource? linked = null;
        CancellationToken ct;
        try
        {
            if (cts is not null)
            {
                sessionToken = cts.Token;
            }

            if (!cancellationToken.CanBeCanceled)
            {
                ct = sessionToken;
            }
            else if (!sessionToken.CanBeCanceled)
            {
                ct = cancellationToken;
            }
            else
            {
                linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionToken);
                ct = linked.Token;
            }
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        using var linkedScope = linked;

        // Prioritize unread remainder from a previous partial loopback read, then newly queued loopback data
        if (TryReadPendingLoopback(buffer.Span, out var remCount))
        {
            return remCount;
        }

        if (_loopbackChannel.Reader.TryRead(out var echoed))
        {
            return CopyOrStashLoopback(echoed, buffer.Span);
        }

        var targetBps = _options.ResolveTargetBytesPerSecond();
        if (targetBps <= 0)
        {
            // Pure loopback mode: wait until WriteAsync supplies bytes
            var item = await _loopbackChannel.Reader.ReadAsync(ct).ConfigureAwait(false);
            return CopyOrStashLoopback(item, buffer.Span);
        }

        // Token-bucket pacing with high-resolution Stopwatch
        var maxChunk = Math.Min(buffer.Length, Math.Max(64, _options.ChunkSizeBytes));
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (TryReadPendingLoopback(buffer.Span, out remCount))
            {
                return remCount;
            }

            if (_loopbackChannel.Reader.TryRead(out var loopbackItem))
            {
                return CopyOrStashLoopback(loopbackItem, buffer.Span);
            }

            var elapsedSec = (Stopwatch.GetTimestamp() - _startTimestamp) / (double)Stopwatch.Frequency;
            var allowedTotalBytes = (long)(elapsedSec * targetBps);
            var budget = allowedTotalBytes - _generatedBytes;

            if (budget >= 64)
            {
                var toEmit = (int)Math.Min(budget, maxChunk);
                FillFromPattern(buffer.Span[..toEmit]);
                _generatedBytes += toEmit;
                return toEmit;
            }

            // Pace in ~4ms bursts so High2MBps / Extreme10MBps never busy-spin a CPU core at 100%
            var desiredBurst = Math.Clamp(targetBps / 250, 64, maxChunk);
            var bytesNeeded = Math.Max(64, desiredBurst) - budget;
            var waitMs = (bytesNeeded * 1000.0) / targetBps;
            if (waitMs >= 1.5)
            {
                await Task.Delay((int)Math.Clamp(Math.Round(waitMs), 1, 15), ct).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(1, ct).ConfigureAwait(false);
            }
        }
    }

    public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_isOpen)
        {
            throw new InvalidOperationException("MockSerialTransport is not open.");
        }

        if (_options.EnableLoopback && !buffer.IsEmpty)
        {
            var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
            buffer.Span.CopyTo(rented);
            if (!_loopbackChannel.Writer.TryWrite((rented, buffer.Length)))
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return ValueTask.CompletedTask;
    }

    public Task SetDtrAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        _pinStates = _pinStates with { Dtr = enabled, Dsr = enabled };
        PinStatesChanged?.Invoke(this, _pinStates);
        return Task.CompletedTask;
    }

    public Task SetRtsAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        _pinStates = _pinStates with { Rts = enabled, Cts = enabled };
        PinStatesChanged?.Invoke(this, _pinStates);
        return Task.CompletedTask;
    }

    public Task PurgeAsync(CancellationToken cancellationToken = default)
    {
        DrainLoopback();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Simulates an unexpected USB unplug event for testing auto-reconnect pipelines.
    /// </summary>
    public void SimulateDisconnect(Exception? error = null)
    {
        if (!_isOpen)
        {
            return;
        }

        _isOpen = false;
        _sessionCts?.Cancel();
        Disconnected?.Invoke(this, error ?? new IOException("Simulated USB serial device disconnect."));
    }

    public ValueTask DisposeAsync()
    {
        _isOpen = false;
        _loopbackChannel.Writer.TryComplete();
        var cts = Interlocked.Exchange(ref _sessionCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        DrainLoopback();
        return ValueTask.CompletedTask;
    }

    private bool TryReadPendingLoopback(Span<byte> destination, out int bytesCopied)
    {
        using (_loopbackRemainderLock.EnterScope())
        {
            if (_pendingLoopbackBuffer is null)
            {
                bytesCopied = 0;
                return false;
            }

            var avail = _pendingLoopbackLength - _pendingLoopbackOffset;
            var take = Math.Min(avail, destination.Length);
            _pendingLoopbackBuffer.AsSpan(_pendingLoopbackOffset, take).CopyTo(destination);
            _pendingLoopbackOffset += take;
            if (_pendingLoopbackOffset >= _pendingLoopbackLength)
            {
                ArrayPool<byte>.Shared.Return(_pendingLoopbackBuffer);
                _pendingLoopbackBuffer = null;
                _pendingLoopbackOffset = 0;
                _pendingLoopbackLength = 0;
            }

            bytesCopied = take;
            return true;
        }
    }

    private int CopyOrStashLoopback((byte[] Buffer, int Length) item, Span<byte> destination)
    {
        var count = Math.Min(item.Length, destination.Length);
        item.Buffer.AsSpan(0, count).CopyTo(destination);
        if (count < item.Length)
        {
            using (_loopbackRemainderLock.EnterScope())
            {
                if (_pendingLoopbackBuffer is not null)
                {
                    ArrayPool<byte>.Shared.Return(_pendingLoopbackBuffer);
                }

                _pendingLoopbackBuffer = item.Buffer;
                _pendingLoopbackOffset = count;
                _pendingLoopbackLength = item.Length;
            }
        }
        else
        {
            ArrayPool<byte>.Shared.Return(item.Buffer);
        }

        return count;
    }

    private void FillFromPattern(Span<byte> destination)
    {
        var block = _patternBlock ??= BuildPatternBlock(_options.UseAsciiTelemetryLines);
        var written = 0;
        while (written < destination.Length)
        {
            var available = block.Length - _patternOffset;
            var take = Math.Min(available, destination.Length - written);
            block.AsSpan(_patternOffset, take).CopyTo(destination.Slice(written, take));
            written += take;
            _patternOffset += take;
            if (_patternOffset >= block.Length)
            {
                _patternOffset = 0;
            }
        }
    }

    private void DrainLoopback()
    {
        using (_loopbackRemainderLock.EnterScope())
        {
            if (_pendingLoopbackBuffer is not null)
            {
                ArrayPool<byte>.Shared.Return(_pendingLoopbackBuffer);
                _pendingLoopbackBuffer = null;
                _pendingLoopbackOffset = 0;
                _pendingLoopbackLength = 0;
            }
        }

        while (_loopbackChannel.Reader.TryRead(out var item))
        {
            ArrayPool<byte>.Shared.Return(item.Buffer);
        }
    }

    private static byte[] BuildPatternBlock(bool asciiLines)
    {
        if (!asciiLines)
        {
            var bin = new byte[64 * 1024];
            for (var i = 0; i < bin.Length; i++)
            {
                bin[i] = (byte)(i & 0xFF);
            }

            return bin;
        }

        var sb = new StringBuilder(64 * 1024);
        var lineIndex = 0;
        while (sb.Length < 60 * 1024)
        {
            var level = (lineIndex % 20) switch
            {
                0 => "WARN",
                7 => "ERROR",
                13 => "DEBUG",
                _ => "INFO",
            };
            sb.Append('[');
            sb.Append(level);
            sb.Append("] SEQ=");
            sb.Append(lineIndex.ToString("D6", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(" TEMP=25.42C VOLT=3.301V RPM=4820 CRC=OK\r\n");
            lineIndex++;
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}
