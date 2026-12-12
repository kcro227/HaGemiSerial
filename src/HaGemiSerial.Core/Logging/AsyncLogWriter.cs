using System.Buffers;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using HaGemiSerial.Core.Models;

namespace HaGemiSerial.Core.Logging;

public enum LogFileFormat
{
    RawBinary = 0,
    FormattedText = 1,
    FormattedHex = 2,
}

public sealed record LogWriterOptions
{
    public required string DirectoryPath { get; init; }
    public string FilePrefix { get; init; } = "serial";
    public LogFileFormat Format { get; init; } = LogFileFormat.RawBinary;
    public int StreamBufferBytes { get; init; } = 128 * 1024;
    public int FlushIntervalMs { get; init; } = 500;
    public long MaxFileSizeBytes { get; init; } = 100L * 1024 * 1024;
    public int ChannelCapacity { get; init; } = 4096;
}

/// <summary>
/// Non-blocking high-throughput background disk logger with pooled chunks, 64KB+ buffered streaming,
/// periodic flushing, and automatic size-based file rotation.
/// </summary>
public sealed class AsyncLogWriter : IAsyncDisposable
{
    private readonly record struct PooledLogChunk(
        byte[] Buffer,
        int Length,
        FrameDirection Direction,
        DateTime TimestampUtc);

    private readonly LogWriterOptions _options;
    private readonly Channel<PooledLogChunk> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writerTask;
    private readonly string _sessionStamp;

    private FileStream? _stream;
    private long _currentFileBytes;
    private int _fileSequence;
    private long _totalBytesWritten;
    private long _totalChunksWritten;
    private long _droppedChunks;
    private long _skippedBytes;
    private int _paused;
    private int _disposed;
    private string _currentFilePath = string.Empty;
    private string? _lastError;

    public event Action<Exception>? WriteFaulted;

    public AsyncLogWriter(LogWriterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.DirectoryPath))
        {
            throw new ArgumentException("DirectoryPath must not be empty.", nameof(options));
        }

        _options = options;
        Directory.CreateDirectory(options.DirectoryPath);
        _sessionStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

        _channel = Channel.CreateBounded<PooledLogChunk>(new BoundedChannelOptions(Math.Max(64, options.ChannelCapacity))
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        });

        _writerTask = Task.Factory.StartNew(
            RunWriterLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    public long TotalBytesWritten => Volatile.Read(ref _totalBytesWritten);
    public long TotalChunksWritten => Volatile.Read(ref _totalChunksWritten);
    public long DroppedChunks => Volatile.Read(ref _droppedChunks);
    public long SkippedBytes => Volatile.Read(ref _skippedBytes);
    public bool IsPaused
    {
        get => Volatile.Read(ref _paused) != 0;
        set => Volatile.Write(ref _paused, value ? 1 : 0);
    }
    public int RotatedFileCount => Volatile.Read(ref _fileSequence);
    public string CurrentFilePath => Volatile.Read(ref _currentFilePath);
    public string? LastError => Volatile.Read(ref _lastError);
    public bool IsFaulted => Volatile.Read(ref _lastError) is not null;

    /// <summary>
    /// Enqueues bytes for background disk persistence. Never blocks the caller thread.
    /// </summary>
    public bool TryEnqueue(ReadOnlySpan<byte> data, FrameDirection direction, DateTime? timestampUtc = null)
    {
        if (data.IsEmpty || Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        if (Volatile.Read(ref _paused) != 0)
        {
            Interlocked.Add(ref _skippedBytes, data.Length);
            return false;
        }

        var rented = ArrayPool<byte>.Shared.Rent(data.Length);
        data.CopyTo(rented);
        var chunk = new PooledLogChunk(rented, data.Length, direction, timestampUtc ?? DateTime.UtcNow);

        if (_channel.Writer.TryWrite(chunk))
        {
            return true;
        }

        ArrayPool<byte>.Shared.Return(rented);
        Interlocked.Increment(ref _droppedChunks);
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel.Writer.TryComplete();
        try
        {
            await _writerTask.ConfigureAwait(false);
        }
        finally
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
        }
    }

    private async Task RunWriterLoopAsync()
    {
        var flushInterval = TimeSpan.FromMilliseconds(Math.Max(50, _options.FlushIntervalMs));
        var lastFlushUtc = DateTime.UtcNow;
        var formatBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

        try
        {
            OpenNextFile();

            var reader = _channel.Reader;
            while (await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var chunk))
                {
                    try
                    {
                        await WriteChunkAsync(chunk, formatBuffer).ConfigureAwait(false);
                        Interlocked.Increment(ref _totalChunksWritten);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                    }

                    var now = DateTime.UtcNow;
                    if (now - lastFlushUtc >= flushInterval && _stream is not null)
                    {
                        await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                        lastFlushUtc = now;
                    }
                }

                if (_stream is not null && DateTime.UtcNow - lastFlushUtc >= flushInterval)
                {
                    await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    lastFlushUtc = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastError, ex.Message);
            try { WriteFaulted?.Invoke(ex); } catch { /* isolate callback */ }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(formatBuffer);
            if (_stream is not null)
            {
                try
                {
                    await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort flush on faulted/closing stream
                }

                await _stream.DisposeAsync().ConfigureAwait(false);
                _stream = null;
            }
        }
    }

    private async ValueTask WriteChunkAsync(PooledLogChunk chunk, byte[] formatBuffer)
    {
        if (_stream is null)
        {
            OpenNextFile();
        }

        if (_options.Format == LogFileFormat.RawBinary)
        {
            await RotateIfNeededAsync(chunk.Length).ConfigureAwait(false);
            await _stream!.WriteAsync(chunk.Buffer.AsMemory(0, chunk.Length), CancellationToken.None).ConfigureAwait(false);
            _currentFileBytes += chunk.Length;
            Interlocked.Add(ref _totalBytesWritten, chunk.Length);
            return;
        }

        var localTime = chunk.TimestampUtc.ToLocalTime();
        var dirTag = chunk.Direction switch
        {
            FrameDirection.Rx => "RX",
            FrameDirection.Tx => "TX",
            _ => "SYS",
        };

        string lineText;
        if (_options.Format == LogFileFormat.FormattedHex)
        {
            var hex = Convert.ToHexString(chunk.Buffer.AsSpan(0, chunk.Length));
            lineText = $"[{localTime:HH:mm:ss.fff}] [{dirTag}] {hex}{Environment.NewLine}";
        }
        else
        {
            var text = Encoding.UTF8.GetString(chunk.Buffer, 0, chunk.Length);
            if (!text.EndsWith('\n'))
            {
                lineText = $"[{localTime:HH:mm:ss.fff}] [{dirTag}] {text}{Environment.NewLine}";
            }
            else
            {
                lineText = $"[{localTime:HH:mm:ss.fff}] [{dirTag}] {text}";
            }
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(lineText.Length);
        byte[]? oversized = null;
        var target = maxBytes <= formatBuffer.Length
            ? formatBuffer
            : (oversized = ArrayPool<byte>.Shared.Rent(maxBytes));

        try
        {
            var encodedLen = Encoding.UTF8.GetBytes(lineText, target);
            await RotateIfNeededAsync(encodedLen).ConfigureAwait(false);
            await _stream!.WriteAsync(target.AsMemory(0, encodedLen), CancellationToken.None).ConfigureAwait(false);
            _currentFileBytes += encodedLen;
            Interlocked.Add(ref _totalBytesWritten, encodedLen);
        }
        finally
        {
            if (oversized is not null)
            {
                ArrayPool<byte>.Shared.Return(oversized);
            }
        }
    }

    private async ValueTask RotateIfNeededAsync(int incomingBytes)
    {
        if (_stream is null)
        {
            OpenNextFile();
            return;
        }

        if (_options.MaxFileSizeBytes > 0 && _currentFileBytes > 0 && _currentFileBytes + incomingBytes > _options.MaxFileSizeBytes)
        {
            await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            await _stream.DisposeAsync().ConfigureAwait(false);
            _stream = null;
            OpenNextFile();
        }
    }

    private void OpenNextFile()
    {
        var seq = Interlocked.Increment(ref _fileSequence);
        var ext = _options.Format == LogFileFormat.RawBinary ? "bin" : "log";
        var fileName = $"{_options.FilePrefix}_{_sessionStamp}_{seq:D3}.{ext}";
        var fullPath = Path.Combine(_options.DirectoryPath, fileName);

        var bufferSize = Math.Max(64 * 1024, _options.StreamBufferBytes);
        _stream = new FileStream(
            fullPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: bufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        _currentFileBytes = 0;
        Volatile.Write(ref _currentFilePath, fullPath);
    }
}
