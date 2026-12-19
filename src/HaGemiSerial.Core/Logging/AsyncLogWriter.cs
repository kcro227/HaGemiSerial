using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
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
    /// <summary>Reserve a fresh name even if an automatically suggested path already exists.</summary>
    public bool CreateNew { get; init; }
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
        // Keep FileShare.ReadWrite for live readers. Reserve names before opening, including
        // concurrent starts in other sessions. No filesystem calls run under a shared lock.
        private static readonly ConcurrentDictionary<string, byte> OpenPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly LogWriterOptions _options;
        private readonly string _portTag;
        private readonly string _requestedPath;
        private readonly string? _legacyStem;

        private FileStream? _stream;
        private long _currentFileBytes;
        private int _part;
        private bool _generatedName;
        private string _firstPath = string.Empty;
        private string _currentPath = string.Empty;

        public RotatingTarget(LogWriterOptions options, string portTag, string? path, string stamp, string extension)
        {
            _options = options;
            _portTag = portTag;
            if (path is null)
            {
                _legacyStem = Path.Combine(options.DirectoryPath, $"{SanitizeFilePrefix(options.FilePrefix)}_{stamp}");
                path = $"{_legacyStem}_001.{extension}";
            }
            _requestedPath = path;
        }

        public int RotatedCount => Volatile.Read(ref _part);
        public string CurrentPath => Volatile.Read(ref _currentPath);

        public void OpenFirst() => OpenNext();

        public void BeginOverwrite()
        {
            // Only truncate after every enabled output has opened successfully.
            if (!_options.AppendMode && _stream!.Length != 0)
            {
                _stream.SetLength(0);
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data)
        {
            if (_options.MaxFileSizeBytes > 0 && _currentFileBytes > 0 &&
                _currentFileBytes + data.Length > _options.MaxFileSizeBytes)
            {
                await _stream!.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                await _stream.DisposeAsync().ConfigureAwait(false);
                _stream = null;
                if (_currentPath != _firstPath) OpenPaths.TryRemove(_currentPath, out _);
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
                    if (_currentPath != _firstPath) OpenPaths.TryRemove(_currentPath, out _);
                }
            }

            if (_firstPath.Length != 0) OpenPaths.TryRemove(_firstPath, out _);
        }

        private void OpenNext()
        {
            var seq = _part + 1;
            var requested = seq == 1 ? Path.GetFullPath(_requestedPath)
                : _legacyStem is not null ? Path.GetFullPath($"{_legacyStem}_{seq:D3}{Path.GetExtension(_requestedPath)}")
                : LogPathDeriver.RotatedPath(_firstPath, seq);
            var parentDir = Path.GetDirectoryName(requested);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            for (var attempt = 0; ; attempt++)
            {
                var path = attempt == 0 ? requested : LogPathDeriver.WithPortTag(requested, _portTag, attempt);
                if (!OpenPaths.TryAdd(path, 0)) continue;

                // A generated alternative must never overwrite an existing recording.
                var mode = GetOpenMode(seq, attempt);
                try
                {
                    _stream = new FileStream(path, mode, FileAccess.Write, FileShare.ReadWrite,
                        Math.Max(64 * 1024, _options.StreamBufferBytes),
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                }
                catch (IOException ex) when (mode == FileMode.CreateNew && (ex.HResult & 0xffff) is 80 or 183)
                {
                    OpenPaths.TryRemove(path, out _);
                    continue;
                }
                catch
                {
                    OpenPaths.TryRemove(path, out _);
                    throw;
                }

                if (seq == 1)
                {
                    _firstPath = path;
                    _generatedName = attempt != 0;
                }
                Volatile.Write(ref _currentPath, path);
                Volatile.Write(ref _part, seq);
                _currentFileBytes = mode == FileMode.Append ? _stream.Length : 0;
                return;
            }
        }

        private FileMode GetOpenMode(int part, int attempt)
        {
            if (attempt > 0 || _generatedName || _options.CreateNew) return FileMode.CreateNew;
            if (part > 1) return _options.AppendMode ? FileMode.CreateNew : FileMode.Create;
            return _options.AppendMode ? FileMode.Append : FileMode.OpenOrCreate;
        }
    }

    private readonly LogWriterOptions _options;
    private readonly Channel<PooledLogChunk> _channel;
    private readonly TaskCompletionSource<Exception?> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _writerTask;

    private readonly RotatingTarget? _rawTarget;
    private readonly RotatingTarget? _textTarget;
    private readonly RotatingTarget? _displayTarget;

    private readonly long _startedTimestamp = Stopwatch.GetTimestamp();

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

    public AsyncLogWriter(LogWriterOptions options) : this(options, null) { }

    private AsyncLogWriter(LogWriterOptions options, string? portName)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.DirectoryPath))
        {
            throw new ArgumentException("DirectoryPath must not be empty.", nameof(options));
        }

        _options = options;
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var portTag = string.IsNullOrWhiteSpace(portName) ? "conn" : SanitizeFilePrefix(portName);

        var hasExplicit = !string.IsNullOrWhiteSpace(options.RawFilePath)
                          || !string.IsNullOrWhiteSpace(options.TextFilePath)
                          || !string.IsNullOrWhiteSpace(options.DisplayFilePath);

        if (hasExplicit)
        {
            if (!string.IsNullOrWhiteSpace(options.RawFilePath))
            {
                _rawTarget = new RotatingTarget(options, portTag, options.RawFilePath, stamp, "raw");
            }

            if (!string.IsNullOrWhiteSpace(options.TextFilePath))
            {
                _textTarget = new RotatingTarget(options, portTag, options.TextFilePath, stamp, "log");
            }

            if (!string.IsNullOrWhiteSpace(options.DisplayFilePath))
            {
                _displayTarget = new RotatingTarget(options, portTag, options.DisplayFilePath, stamp, "display.txt");
            }
        }
        else if (options.Format == LogFileFormat.RawBinary)
        {
            _rawTarget = new RotatingTarget(options, portTag, null, stamp, "bin");
        }
        else
        {
            _textTarget = new RotatingTarget(options, portTag, null, stamp, "log");
        }

        _channel = Channel.CreateBounded<PooledLogChunk>(new BoundedChannelOptions(Math.Max(64, options.ChannelCapacity))
        {
            SingleReader = true,
            SingleWriter = false,
            // TryWrite returns false immediately on overflow so the producer can return the pooled buffer.
            FullMode = BoundedChannelFullMode.Wait,
        });

        _writerTask = Task.Run(RunWriterLoopAsync);
    }

    internal static async Task<AsyncLogWriter> OpenAsync(LogWriterOptions options, string? portName)
    {
        var writer = new AsyncLogWriter(options, portName);
        if (await writer._opened.Task.ConfigureAwait(false) is { } error)
        {
            await writer.DisposeAsync().ConfigureAwait(false);
            ExceptionDispatchInfo.Throw(error);
        }
        return writer;
    }

    /// <summary>Sum of bytes physically written across all enabled output files (raw + text + display).</summary>
    public long TotalBytesWritten => Volatile.Read(ref _totalBytesWritten);

    /// <summary>Serial payload bytes persisted to disk, counted once per chunk regardless of how many outputs are enabled.</summary>
    public long PayloadBytesWritten => Volatile.Read(ref _payloadBytesWritten);

    /// <summary>Lines written to the .display.txt output (0 when display output is disabled).</summary>
    public long DisplayLinesWritten => Volatile.Read(ref _displayLinesWritten);

    /// <summary>Wall time since this recording started (keeps counting while paused).</summary>
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(_startedTimestamp);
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
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _channel.Writer.TryComplete();
        }

        await _writerTask.ConfigureAwait(false);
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
        byte[] formatBuffer = [];

        try
        {
            if (_textTarget is not null || _displayTarget is not null)
            {
                formatBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            }
            _rawTarget?.OpenFirst();
            _textTarget?.OpenFirst();
            _displayTarget?.OpenFirst();
            _rawTarget?.BeginOverwrite();
            _textTarget?.BeginOverwrite();
            _displayTarget?.BeginOverwrite();
            _opened.SetResult(null);

            while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                await WriteUntilFlushAsync(formatBuffer, flushInterval).ConfigureAwait(false);
                await FlushAllAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastError, ex.Message);
            _opened.TrySetResult(ex);
            try { WriteFaulted?.Invoke(ex); } catch { /* isolate callback */ }
        }
        finally
        {
            // Complete channel & drain any queued pooled buffers immediately so disk faults never leak ArrayPool memory
            _channel.Writer.TryComplete();
            DrainRemainingChunks();
            if (formatBuffer.Length != 0) ArrayPool<byte>.Shared.Return(formatBuffer);
            if (_rawTarget is not null) await _rawTarget.DisposeAsync().ConfigureAwait(false);
            if (_textTarget is not null) await _textTarget.DisposeAsync().ConfigureAwait(false);
            if (_displayTarget is not null) await _displayTarget.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask WriteUntilFlushAsync(byte[] formatBuffer, TimeSpan interval)
    {
        var reader = _channel.Reader;
        var started = Stopwatch.GetTimestamp();
        CancellationTokenSource? deadline = null;
        try
        {
            while (true)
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
                    if (Stopwatch.GetElapsedTime(started) >= interval) return;
                }

                // Reuse one deadline across bursts. A continuously busy queue needs no timer.
                var remaining = interval - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) return;
                deadline ??= new CancellationTokenSource(remaining);
                try
                {
                    if (!await reader.WaitToReadAsync(deadline.Token).ConfigureAwait(false)) return;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        finally
        {
            deadline?.Dispose();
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
