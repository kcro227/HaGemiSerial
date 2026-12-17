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
    public int FlushIntervalMs { get; init; } = 200;
    public long MaxFileSizeBytes { get; init; } = 100L * 1024 * 1024;
    public int ChannelCapacity { get; init; } = 4096;

    // Optional explicit multi-stream paths (FeiyuSerial parity: concurrent .raw + text + .display.txt + append)
    public string? RawFilePath { get; init; }
    public string? TextFilePath { get; init; }
    public string? DisplayFilePath { get; init; }
    public LogFileFormat TextFormat { get; init; } = LogFileFormat.FormattedText;
    public bool AppendMode { get; init; }
}

/// <summary>
/// Non-blocking high-throughput background disk logger supporting concurrent 3-stream output
/// (.raw binary, ASCII/HEX text log, and WYSIWYG .display.txt), append mode, FileShare.ReadWrite
/// for live tailing, periodic flushing, and automatic size-based rotation.
/// </summary>
public sealed class AsyncLogWriter : IAsyncDisposable
{
    private readonly record struct PooledLogChunk(
        byte[] Buffer,
        int Length,
        FrameDirection Direction,
        DateTime TimestampUtc);

    private sealed class RotatingTarget : IAsyncDisposable
    {
        private readonly string? _explicitBasePath;
        private readonly string _legacyDir;
        private readonly string _legacyPrefix;
        private readonly string _legacyStamp;
        private readonly string _legacyExt;
        private readonly int _bufferSize;
        private readonly long _maxFileBytes;
        private readonly bool _appendFirstPart;

        private FileStream? _stream;
        private long _currentFileBytes;
        private int _part;
        private string _currentPath = string.Empty;

        public RotatingTarget(
            string? explicitBasePath,
            string legacyDir,
            string legacyPrefix,
            string legacyStamp,
            string legacyExt,
            int bufferSize,
            long maxFileBytes,
            bool appendFirstPart)
        {
            _explicitBasePath = explicitBasePath;
            _legacyDir = legacyDir;
            _legacyPrefix = legacyPrefix;
            _legacyStamp = legacyStamp;
            _legacyExt = legacyExt;
            _bufferSize = Math.Max(64 * 1024, bufferSize);
            _maxFileBytes = maxFileBytes;
            _appendFirstPart = appendFirstPart;
        }

        public int RotatedCount => Volatile.Read(ref _part);
        public string CurrentPath => Volatile.Read(ref _currentPath);

        public void EnsureOpen()
        {
            if (_stream is null)
            {
                OpenNext();
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data)
        {
            if (_stream is null)
            {
                OpenNext();
            }
            else if (_maxFileBytes > 0 && _currentFileBytes > 0 && _currentFileBytes + data.Length > _maxFileBytes)
            {
                await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                await _stream.DisposeAsync().ConfigureAwait(false);
                _stream = null;
                OpenNext();
            }

            await _stream!.WriteAsync(data, CancellationToken.None).ConfigureAwait(false);
            _currentFileBytes += data.Length;
        }

        public async ValueTask FlushAsync()
        {
            if (_stream is not null)
            {
                await _stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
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

                try
                {
                    await _stream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Never allow a faulted/disconnected volume to skip closing sibling targets
                }
                finally
                {
                    _stream = null;
                }
            }
        }

        private void OpenNext()
        {
            var seq = Interlocked.Increment(ref _part);
            string fullPath;
            if (!string.IsNullOrWhiteSpace(_explicitBasePath))
            {
                fullPath = LogPathDeriver.RotatedPath(_explicitBasePath, seq);
            }
            else
            {
                var safePrefix = SanitizeFilePrefix(_legacyPrefix);
                fullPath = Path.Combine(_legacyDir, $"{safePrefix}_{_legacyStamp}_{seq:D3}.{_legacyExt}");
            }

            var parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            var fileMode = _appendFirstPart && seq == 1 ? FileMode.Append : FileMode.Create;
            _stream = new FileStream(
                fullPath,
                fileMode,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: _bufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            _currentFileBytes = fileMode == FileMode.Append ? _stream.Length : 0;
            Volatile.Write(ref _currentPath, fullPath);
        }
    }

    private readonly LogWriterOptions _options;
    private readonly Channel<PooledLogChunk> _channel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _writerTask;
    private readonly string _sessionStamp;

    private readonly RotatingTarget? _rawTarget;
    private readonly RotatingTarget? _textTarget;
    private readonly RotatingTarget? _displayTarget;

    private readonly long _startedTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();

    private long _totalBytesWritten;
    private long _payloadBytesWritten;
    private long _displayLinesWritten;
    private long _totalChunksWritten;
    private long _droppedChunks;
    private long _skippedBytes;
    private int _paused;
    private int _disposed;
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

        var hasExplicit = !string.IsNullOrWhiteSpace(options.RawFilePath)
                          || !string.IsNullOrWhiteSpace(options.TextFilePath)
                          || !string.IsNullOrWhiteSpace(options.DisplayFilePath);

        if (hasExplicit)
        {
            if (!string.IsNullOrWhiteSpace(options.RawFilePath))
            {
                _rawTarget = new RotatingTarget(
                    options.RawFilePath, options.DirectoryPath, options.FilePrefix, _sessionStamp, "raw",
                    options.StreamBufferBytes, options.MaxFileSizeBytes, options.AppendMode);
            }

            if (!string.IsNullOrWhiteSpace(options.TextFilePath))
            {
                _textTarget = new RotatingTarget(
                    options.TextFilePath, options.DirectoryPath, options.FilePrefix, _sessionStamp, "log",
                    options.StreamBufferBytes, options.MaxFileSizeBytes, options.AppendMode);
            }

            if (!string.IsNullOrWhiteSpace(options.DisplayFilePath))
            {
                _displayTarget = new RotatingTarget(
                    options.DisplayFilePath, options.DirectoryPath, options.FilePrefix, _sessionStamp, "display.txt",
                    options.StreamBufferBytes, options.MaxFileSizeBytes, options.AppendMode);
            }
        }
        else if (options.Format == LogFileFormat.RawBinary)
        {
            _rawTarget = new RotatingTarget(
                null, options.DirectoryPath, options.FilePrefix, _sessionStamp, "bin",
                options.StreamBufferBytes, options.MaxFileSizeBytes, options.AppendMode);
        }
        else
        {
            _textTarget = new RotatingTarget(
                null, options.DirectoryPath, options.FilePrefix, _sessionStamp, "log",
                options.StreamBufferBytes, options.MaxFileSizeBytes, options.AppendMode);
        }

        _channel = Channel.CreateBounded<PooledLogChunk>(new BoundedChannelOptions(Math.Max(64, options.ChannelCapacity))
        {
            SingleReader = true,
            SingleWriter = false,
            // TryWrite returns false immediately on overflow so the producer can return the pooled buffer.
            FullMode = BoundedChannelFullMode.Wait,
        });

        _writerTask = Task.Factory.StartNew(
            RunWriterLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>Sum of bytes physically written across all enabled output files (raw + text + display).</summary>
    public long TotalBytesWritten => Volatile.Read(ref _totalBytesWritten);

    /// <summary>Serial payload bytes persisted to disk, counted once per chunk regardless of how many outputs are enabled.</summary>
    public long PayloadBytesWritten => Volatile.Read(ref _payloadBytesWritten);

    /// <summary>Lines written to the .display.txt output (0 when display output is disabled).</summary>
    public long DisplayLinesWritten => Volatile.Read(ref _displayLinesWritten);

    /// <summary>Wall time since this recording started (keeps counting while paused).</summary>
    public TimeSpan Elapsed => System.Diagnostics.Stopwatch.GetElapsedTime(_startedTimestamp);
    public long TotalChunksWritten => Volatile.Read(ref _totalChunksWritten);
    public long DroppedChunks => Volatile.Read(ref _droppedChunks);
    public long SkippedBytes => Volatile.Read(ref _skippedBytes);
    public bool IsPaused
    {
        get => Volatile.Read(ref _paused) != 0;
        set => Volatile.Write(ref _paused, value ? 1 : 0);
    }

    public int RotatedFileCount => Math.Max(
        _rawTarget?.RotatedCount ?? 0,
        Math.Max(_textTarget?.RotatedCount ?? 0, _displayTarget?.RotatedCount ?? 0));

    public string CurrentRawPath => _rawTarget?.CurrentPath ?? string.Empty;
    public string CurrentTextPath => _textTarget?.CurrentPath ?? string.Empty;
    public string CurrentDisplayPath => _displayTarget?.CurrentPath ?? string.Empty;

    public string CurrentFilePath =>
        !string.IsNullOrEmpty(CurrentTextPath) ? CurrentTextPath
        : !string.IsNullOrEmpty(CurrentRawPath) ? CurrentRawPath
        : CurrentDisplayPath;

    public string? LastError => Volatile.Read(ref _lastError);
    public bool IsFaulted => Volatile.Read(ref _lastError) is not null;

    /// <summary>
    /// Enqueues bytes for background disk persistence. Never blocks the caller thread.
    /// </summary>
    public bool TryEnqueue(ReadOnlySpan<byte> data, FrameDirection direction, DateTime? timestampUtc = null)
    {
        if (data.IsEmpty || Volatile.Read(ref _disposed) != 0 || IsFaulted)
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
            DrainRemainingChunks();
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
        }
    }

    private void DrainRemainingChunks()
    {
        while (_channel.Reader.TryRead(out var leftover))
        {
            ArrayPool<byte>.Shared.Return(leftover.Buffer);
        }
    }

    private static string SanitizeFilePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return "serial";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(prefix.Length);
        foreach (var ch in prefix.Trim())
        {
            if (ch is '/' or '\\' || Array.IndexOf(invalid, ch) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "serial" : cleaned;
    }

    private async Task RunWriterLoopAsync()
    {
        var flushInterval = TimeSpan.FromMilliseconds(Math.Max(50, _options.FlushIntervalMs));
        var lastFlushUtc = DateTime.UtcNow;
        var formatBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);

        try
        {
            _rawTarget?.EnsureOpen();
            _textTarget?.EnsureOpen();
            _displayTarget?.EnsureOpen();

            var reader = _channel.Reader;
            var hasUnflushed = false;
            while (true)
            {
                // Fast-path: drain all immediately available chunks with zero CTS/timer allocations under high load
                while (reader.TryRead(out var chunk))
                {
                    try
                    {
                        await WriteChunkAsync(chunk, formatBuffer).ConfigureAwait(false);
                        Interlocked.Increment(ref _totalChunksWritten);
                        hasUnflushed = true;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                    }

                    var now = DateTime.UtcNow;
                    if (now - lastFlushUtc >= flushInterval)
                    {
                        await FlushAllAsync().ConfigureAwait(false);
                        lastFlushUtc = now;
                        hasUnflushed = false;
                    }
                }

                bool hasMore;
                if (hasUnflushed)
                {
                    // Channel is genuinely empty with pending buffered bytes: wait up to remaining flushInterval
                    var remaining = flushInterval - (DateTime.UtcNow - lastFlushUtc);
                    if (remaining <= TimeSpan.Zero)
                    {
                        await FlushAllAsync().ConfigureAwait(false);
                        lastFlushUtc = DateTime.UtcNow;
                        hasUnflushed = false;
                        continue;
                    }

                    using var idleFlushCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    idleFlushCts.CancelAfter(remaining);
                    try
                    {
                        hasMore = await reader.WaitToReadAsync(idleFlushCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                    {
                        await FlushAllAsync().ConfigureAwait(false);
                        lastFlushUtc = DateTime.UtcNow;
                        hasUnflushed = false;
                        continue;
                    }
                }
                else
                {
                    hasMore = await reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false);
                }

                if (!hasMore)
                {
                    break;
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
            // Complete channel & drain any queued pooled buffers immediately so disk faults never leak ArrayPool memory
            _channel.Writer.TryComplete();
            DrainRemainingChunks();
            ArrayPool<byte>.Shared.Return(formatBuffer);
            if (_rawTarget is not null) await _rawTarget.DisposeAsync().ConfigureAwait(false);
            if (_textTarget is not null) await _textTarget.DisposeAsync().ConfigureAwait(false);
            if (_displayTarget is not null) await _displayTarget.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask FlushAllAsync()
    {
        if (_rawTarget is not null) await _rawTarget.FlushAsync().ConfigureAwait(false);
        if (_textTarget is not null) await _textTarget.FlushAsync().ConfigureAwait(false);
        if (_displayTarget is not null) await _displayTarget.FlushAsync().ConfigureAwait(false);
    }

    private async ValueTask WriteChunkAsync(PooledLogChunk chunk, byte[] formatBuffer)
    {
        long writtenThisChunk = 0;

        if (_rawTarget is not null)
        {
            await _rawTarget.WriteAsync(chunk.Buffer.AsMemory(0, chunk.Length)).ConfigureAwait(false);
            writtenThisChunk += chunk.Length;
        }

        if (_textTarget is not null || _displayTarget is not null)
        {
            var localTime = chunk.TimestampUtc.ToLocalTime();
            var dirTag = chunk.Direction switch
            {
                FrameDirection.Rx => "RX",
                FrameDirection.Tx => "TX",
                _ => "SYS",
            };

            if (_textTarget is not null)
            {
                var useHex = (_options.TextFilePath is not null ? _options.TextFormat : _options.Format) == LogFileFormat.FormattedHex;
                writtenThisChunk += await WriteFormattedChunkAsync(
                    _textTarget, chunk, localTime, dirTag, useHex,
                    includePrefix: _options.TextFilePath is null, formatBuffer).ConfigureAwait(false);
            }

            if (_displayTarget is not null)
            {
                var useHex = _options.TextFormat == LogFileFormat.FormattedHex;
                writtenThisChunk += await WriteFormattedChunkAsync(
                    _displayTarget, chunk, localTime, dirTag, useHex,
                    includePrefix: true, formatBuffer).ConfigureAwait(false);
                Interlocked.Add(ref _displayLinesWritten, CountFormattedLines(chunk.Buffer.AsSpan(0, chunk.Length), useHex));
            }
        }

        if (writtenThisChunk > 0)
        {
            Interlocked.Add(ref _totalBytesWritten, writtenThisChunk);
            Interlocked.Add(ref _payloadBytesWritten, chunk.Length);
        }
    }

    private static ReadOnlySpan<byte> HexAsciiBytes => "0123456789ABCDEF"u8;

    // Mirrors WriteFormattedChunkAsync: HEX emits one line per chunk; text keeps payload newlines and appends one if missing.
    private static long CountFormattedLines(ReadOnlySpan<byte> payload, bool useHex)
    {
        if (useHex)
        {
            return 1;
        }

        var lines = (long)payload.Count((byte)'\n');
        return payload.Length == 0 || payload[^1] != (byte)'\n' ? lines + 1 : lines;
    }

    private static int WritePrefixAscii(Span<byte> dest, DateTime localTime, string dirTag)
    {
        var pos = 0;
        dest[pos++] = (byte)'[';
        WriteTwoDigits(dest, ref pos, localTime.Hour);
        dest[pos++] = (byte)':';
        WriteTwoDigits(dest, ref pos, localTime.Minute);
        dest[pos++] = (byte)':';
        WriteTwoDigits(dest, ref pos, localTime.Second);
        dest[pos++] = (byte)'.';
        var ms = localTime.Millisecond;
        dest[pos++] = (byte)('0' + (ms / 100));
        dest[pos++] = (byte)('0' + ((ms / 10) % 10));
        dest[pos++] = (byte)('0' + (ms % 10));
        dest[pos++] = (byte)']';
        dest[pos++] = (byte)' ';
        dest[pos++] = (byte)'[';
        for (var i = 0; i < dirTag.Length; i++)
        {
            dest[pos++] = (byte)dirTag[i];
        }

        dest[pos++] = (byte)']';
        dest[pos++] = (byte)' ';
        return pos;
    }

    private static void WriteTwoDigits(Span<byte> dest, ref int pos, int value)
    {
        dest[pos++] = (byte)('0' + (value / 10));
        dest[pos++] = (byte)('0' + (value % 10));
    }

    private static async ValueTask<int> WriteFormattedChunkAsync(
        RotatingTarget target,
        PooledLogChunk chunk,
        DateTime localTime,
        string dirTag,
        bool useHex,
        bool includePrefix,
        byte[] formatBuffer)
    {
        var payload = chunk.Buffer.AsSpan(0, chunk.Length);
        if (!useHex && !includePrefix)
        {
            if (chunk.Length == 0) return 0;
            await target.WriteAsync(chunk.Buffer.AsMemory(0, chunk.Length)).ConfigureAwait(false);
            return chunk.Length;
        }

        var prefixCap = includePrefix ? 24 : 0;
        var bodyCap = useHex ? (payload.Length == 0 ? 0 : payload.Length * 3 - 1) : payload.Length;
        var needNewLine = useHex || (payload.Length == 0 || payload[^1] != (byte)'\n');
        var totalCap = prefixCap + bodyCap + (needNewLine ? 2 : 0);

        byte[]? oversized = null;
        var buf = totalCap <= formatBuffer.Length
            ? formatBuffer
            : (oversized = ArrayPool<byte>.Shared.Rent(totalCap));

        try
        {
            var span = buf.AsSpan();
            var pos = 0;
            if (includePrefix)
            {
                pos += WritePrefixAscii(span, localTime, dirTag);
            }

            if (useHex)
            {
                var hex = HexAsciiBytes;
                for (var i = 0; i < payload.Length; i++)
                {
                    if (i > 0) span[pos++] = (byte)' ';
                    var b = payload[i];
                    span[pos++] = hex[b >> 4];
                    span[pos++] = hex[b & 0x0F];
                }
            }
            else if (payload.Length > 0)
            {
                payload.CopyTo(span[pos..]);
                pos += payload.Length;
            }

            if (needNewLine)
            {
                span[pos++] = (byte)'\r';
                span[pos++] = (byte)'\n';
            }

            await target.WriteAsync(buf.AsMemory(0, pos)).ConfigureAwait(false);
            return pos;
        }
        finally
        {
            if (oversized is not null)
            {
                ArrayPool<byte>.Shared.Return(oversized);
            }
        }
    }
}
