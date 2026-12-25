using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Terminal;

namespace HaGemiSerial.Core.Sessions;

public delegate void SessionFramesBatchHandler(ReadOnlySpan<byte> batchPayload, ReadOnlySpan<FrameSlice> slices, FrameDirection direction);

/// <summary>
/// High-throughput decoupled serial session orchestrating:
/// Dedicated read loop -> StreamFramer -> Pooled FrameBatch bounded Channel -> Consumer (SlabRingBuffer + AsyncLogWriter + Protocol hooks)
/// plus exponential-backoff auto-reconnect accelerated by hot-plug notifications.
/// </summary>
public sealed class SerialSession : IAsyncDisposable
{
    private readonly record struct PooledFrameBatch(
        byte[] PayloadBuffer,
        int PayloadLength,
        FrameSlice[] Slices,
        int SliceCount,
        FrameDirection Direction,
        byte FramingReasonFlag) : IDisposable
    {
        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(PayloadBuffer);
            ArrayPool<FrameSlice>.Shared.Return(Slices);
        }
    }

    private sealed class ReadBatchStaging : IDisposable
    {
        private const int DefaultPayloadCapacity = 64 * 1024;
        private const int DefaultSliceCapacity = 1024;

        public byte[] Payload = ArrayPool<byte>.Shared.Rent(DefaultPayloadCapacity);
        public FrameSlice[] Slices = ArrayPool<FrameSlice>.Shared.Rent(DefaultSliceCapacity);
        public int PayloadLength;
        public int SliceCount;
        public readonly FrameEmittedHandler CollectCallback;

        public ReadBatchStaging()
        {
            CollectCallback = Collect;
        }

        private void Collect(ReadOnlySpan<byte> frame, long ts)
        {
            if (frame.IsEmpty)
            {
                return;
            }

            if (PayloadLength + frame.Length > Payload.Length)
            {
                var grown = ArrayPool<byte>.Shared.Rent(Math.Max(Payload.Length * 2, PayloadLength + frame.Length));
                Payload.AsSpan(0, PayloadLength).CopyTo(grown);
                ArrayPool<byte>.Shared.Return(Payload);
                Payload = grown;
            }

            if (SliceCount >= Slices.Length)
            {
                var grownSlices = ArrayPool<FrameSlice>.Shared.Rent(Slices.Length * 2);
                Slices.AsSpan(0, SliceCount).CopyTo(grownSlices);
                ArrayPool<FrameSlice>.Shared.Return(Slices);
                Slices = grownSlices;
            }

            frame.CopyTo(Payload.AsSpan(PayloadLength, frame.Length));
            Slices[SliceCount++] = new FrameSlice(PayloadLength, frame.Length, ts);
            PayloadLength += frame.Length;
        }

        public PooledFrameBatch DetachBatch(FrameDirection direction, byte framingReasonFlag)
        {
            var batch = new PooledFrameBatch(Payload, PayloadLength, Slices, SliceCount, direction, framingReasonFlag);
            Payload = ArrayPool<byte>.Shared.Rent(DefaultPayloadCapacity);
            Slices = ArrayPool<FrameSlice>.Shared.Rent(DefaultSliceCapacity);
            PayloadLength = 0;
            SliceCount = 0;
            return batch;
        }

        public void ResetCounts()
        {
            PayloadLength = 0;
            SliceCount = 0;
        }

        public void Dispose()
        {
            var payload = Interlocked.Exchange(ref Payload!, null!);
            if (payload is not null) ArrayPool<byte>.Shared.Return(payload);
            var slices = Interlocked.Exchange(ref Slices!, null!);
            if (slices is not null) ArrayPool<FrameSlice>.Shared.Return(slices);
        }
    }

    private readonly Func<ISerialTransport> _transportFactory;
    private readonly IDeviceHotPlugMonitor? _hotPlugMonitor;
    private readonly SlabRingBuffer _ringBuffer;
    private readonly StreamFramer _framer;
    private readonly Channel<PooledFrameBatch> _batchChannel;
    // Normal sends may overlap. File transfers own both directions and reject unrelated writes.
    private int _activeWrites;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _reconnectWakeSignal = new(0, 1);
    private readonly SemaphoreSlim _logLifecycle = new(1, 1);
    private readonly Lock _reconnectLock = new();
    private readonly Lock _statsLock = new();

    private volatile ISerialTransport? _transport;
    // Only start/stop take the gate. RX, TX and the UI can read the published writer
    // without waiting for a slow disk. TryEnqueue handles a racing channel close.
    private volatile AsyncLogWriter? _logWriter;
    private sealed record ClosedLog(string RawPath, string TextPath, string DisplayPath, string? Error);
    private volatile ClosedLog? _closedLog;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _readLoopCts;
    private CancellationTokenSource? _reconnectCts;
    private volatile Task? _readTask;
    private Task? _consumerTask;
    private Task? _reconnectTask;
    private Task? _unexpectedCleanupTask;
    private volatile FramingOptions? _pendingFramingOptions;

    private readonly Lock _settingsLock = new();
    private volatile SerialPortSettings _settings = new();
    private SerialPinStates _pinStates;
    private SessionConnectionState _state = SessionConnectionState.Disconnected;
    private long _connectedStartTimestamp;
    private int _disposed;

    // Atomic counters
    private long _totalRxBytes;
    private long _totalTxBytes;
    private long _totalRxFrames;
    private long _totalTxFrames;
    private long _droppedBatches;
    private long _droppedFrames;

    // Rate sampling window
    private long _lastRateSampleTicks = Stopwatch.GetTimestamp();
    private long _lastSampleRxBytes;
    private long _lastSampleTxBytes;
    private double _rxBytesPerSecond;
    private double _txBytesPerSecond;

    public SerialSession(
        Func<ISerialTransport> transportFactory,
        SlabRingBuffer? ringBuffer = null,
        FramingOptions? framingOptions = null,
        IDeviceHotPlugMonitor? hotPlugMonitor = null,
        int batchChannelCapacity = 512)
    {
        ArgumentNullException.ThrowIfNull(transportFactory);
        _transportFactory = transportFactory;
        _ringBuffer = ringBuffer ?? new SlabRingBuffer();
        _framer = new StreamFramer(framingOptions);
        _hotPlugMonitor = hotPlugMonitor;

        _batchChannel = Channel.CreateBounded<PooledFrameBatch>(new BoundedChannelOptions(Math.Max(32, batchChannelCapacity))
        {
            SingleReader = true,
            SingleWriter = false,
            // TryWrite returns false immediately on overflow so the producer can return the pooled buffer.
            FullMode = BoundedChannelFullMode.Wait,
        });

        if (_hotPlugMonitor is not null)
        {
            _hotPlugMonitor.DeviceChanged += OnHotPlugDeviceChanged;
        }
    }

    public SlabRingBuffer RingBuffer => _ringBuffer;
    public Vt100ScreenBuffer TerminalScreen { get; } = new();
    public bool TerminalScreenEnabled
    {
        get => Volatile.Read(ref _terminalScreenEnabled) != 0;
        set
        {
            // The skipped log-mode bytes may have completed a partial UTF-8 or CSI sequence.
            if (value && !TerminalScreenEnabled) TerminalScreen.ResetInputStream();
            Volatile.Write(ref _terminalScreenEnabled, value ? 1 : 0);
        }
    }
    private int _terminalScreenEnabled;
    public FramingOptions FramingOptions => _pendingFramingOptions ?? _framer.Options;
    public SerialPortSettings CurrentSettings => _settings;
    public SerialPinStates PinStates
    {
        get
        {
            using (_settingsLock.EnterScope())
            {
                return _pinStates;
            }
        }
    }
    public SessionConnectionState State => (SessionConnectionState)Volatile.Read(ref _stateAsInt);
    public bool IsConnected => State == SessionConnectionState.Connected;
    private long _connectionGeneration;
    public long ConnectionGeneration => Volatile.Read(ref _connectionGeneration);

    private int _stateAsInt;
    private readonly Lock _framerLock = new();

    public event EventHandler<SessionConnectionState>? StateChanged;
    public event EventHandler<SerialPinStates>? PinStatesChanged;
    public event SessionFramesBatchHandler? FramesBatchProcessed;
    public event Action? TerminalScreenUpdated;

    public void UpdateFraming(FramingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Apply on the RunReadLoopAsync thread between reads, or directly under _framerLock when idle.
        _pendingFramingOptions = options;
        if (!IsConnected && _readTask is null)
        {
            using (_framerLock.EnterScope())
            {
                var latest = Interlocked.Exchange(ref _pendingFramingOptions, null);
                if (latest is not null)
                {
                    _framer.UpdateOptions(latest);
                }
            }
        }
    }

    /// <summary>
    /// Temporarily pauses the background RX read loop and grants the caller exclusive access
    /// to the underlying transport (used by XMODEM/YMODEM/ZMODEM file transfers so handshake bytes
    /// are never stolen by RunReadLoopAsync and Win32 single-reader overlapped semantics are preserved).
    /// </summary>
    public Task RunExclusiveTransportAsync(
        Func<ISerialTransport, CancellationToken, Task> operation,
        CancellationToken cancellationToken = default)
        => RunExclusiveTransportAsync(async (t, ct) => { await operation(t, ct).ConfigureAwait(false); return true; }, cancellationToken);

    public async Task<T> RunExclusiveTransportAsync<T>(
        Func<ISerialTransport, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _activeWrites, -1, 0) != 0)
        {
            _lifecycleLock.Release();
            throw new InvalidOperationException("A serial write is in progress. Retry after it completes.");
        }
        try
        {
            var transport = _transport;
            if (transport is null || !transport.IsOpen || State != SessionConnectionState.Connected)
            {
                throw new InvalidOperationException("Serial session is not connected.");
            }

            // Pause RunReadLoopAsync cleanly while keeping _transport and _consumerTask alive
            if (_readLoopCts is not null)
            {
                await _readLoopCts.CancelAsync().ConfigureAwait(false);
            }

            if (_readTask is not null)
            {
                try { await _readTask.ConfigureAwait(false); } catch { /* expected cancellation */ }
                _readTask = null;
            }

            _readLoopCts?.Dispose();
            _readLoopCts = null;

            try
            {
                return await operation(transport, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Restart RunReadLoopAsync if session is still connected and not disposed
                if (Volatile.Read(ref _disposed) == 0 && ReferenceEquals(_transport, transport) && transport.IsOpen && _sessionCts is not null && !_sessionCts.IsCancellationRequested)
                {
                    _readLoopCts = CancellationTokenSource.CreateLinkedTokenSource(_sessionCts.Token);
                    var readCt = _readLoopCts.Token;
                    _readTask = Task.Factory.StartNew(
                        () => RunReadLoopAsync(transport, readCt),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default).Unwrap();
                }
            }
        }
        finally
        {
            Volatile.Write(ref _activeWrites, 0);
            _lifecycleLock.Release();
        }
    }

    public async Task ConnectAsync(SerialPortSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DisconnectInternalAsync(stopReconnect: true).ConfigureAwait(false);
            _settings = settings;
            SetState(SessionConnectionState.Connecting);
            await OpenTransportAndStartLoopsAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            SetState(SessionConnectionState.Faulted);
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Transition state BEFORE closing transport so teardown cannot trigger a zombie AutoReconnect
            SetState(SessionConnectionState.Disconnected);
            await DisconnectInternalAsync(stopReconnect: true).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        SendOnConnectionAsync(payload, ConnectionGeneration, cancellationToken);

    public async ValueTask SendOnConnectionAsync(ReadOnlyMemory<byte> payload, long expectedConnection,
        CancellationToken cancellationToken = default)
    {
        if (payload.IsEmpty)
        {
            return;
        }

        var transport = _transport;
        if (expectedConnection != ConnectionGeneration)
        {
            throw new OperationCanceledException("The serial connection changed before sending.");
        }
        if (transport is null || !transport.IsOpen)
        {
            throw new InvalidOperationException("Serial session is not connected.");
        }

        int writers;
        do
        {
            writers = Volatile.Read(ref _activeWrites);
            if (writers < 0) throw new InvalidOperationException("File transfer in progress.");
        } while (Interlocked.CompareExchange(ref _activeWrites, writers + 1, writers) != writers);

        try
        {
            await transport.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activeWrites);
        }
        if (expectedConnection != ConnectionGeneration)
        {
            // A late completion from an old handle must not enter the new session log.
            throw new OperationCanceledException("The serial connection changed during sending.");
        }
        var nowTicks = Stopwatch.GetTimestamp();
        Interlocked.Add(ref _totalTxBytes, payload.Length);
        Interlocked.Increment(ref _totalTxFrames);

        _ringBuffer.Append(payload.Span, FrameDirection.Tx, nowTicks);

        _logWriter?.TryEnqueue(payload.Span, FrameDirection.Tx);
    }

    public void InsertBookmark(string? note = null)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        var label = string.IsNullOrWhiteSpace(note)
            ? $"──── {stamp} 书签 ────"
            : $"──── {stamp} {note.Trim()} ────";
        var bytes = System.Text.Encoding.UTF8.GetBytes(label);
        _ringBuffer.Append(bytes, FrameDirection.System, Stopwatch.GetTimestamp());
        if (Volatile.Read(ref _terminalScreenEnabled) != 0)
        {
            TerminalScreen.FeedText($"\r\n\x1b[36m{label}\x1b[0m\r\n");
        }
    }

    public async Task SetDtrAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        using (_settingsLock.EnterScope())
        {
            _settings = _settings with { DtrEnable = enabled };
        }
        if (_transport is { IsOpen: true } transport)
        {
            await transport.SetDtrAsync(enabled, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task SetRtsAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        using (_settingsLock.EnterScope())
        {
            _settings = _settings with { RtsEnable = enabled };
        }
        if (_transport is { IsOpen: true } transport)
        {
            await transport.SetRtsAsync(enabled, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task UpdatePortSettingsAsync(SerialPortSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using (_settingsLock.EnterScope())
        {
            _settings = settings;
        }
        if (_transport is { IsOpen: true } transport)
        {
            await transport.ReconfigureAsync(settings, cancellationToken).ConfigureAwait(false);
        }
    }

    // Compatibility entry for synchronous callers. The desktop command awaits the async version.
    public void StartDiskLogging(LogWriterOptions options) =>
        StartDiskLoggingAsync(options).GetAwaiter().GetResult();

    public async Task StartDiskLoggingAsync(LogWriterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DirectoryPath);
        await _logLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await StopWriterAsync().ConfigureAwait(false);
            _closedLog = null;
            var writer = await AsyncLogWriter.OpenAsync(options, _settings.PortName).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0)
            {
                await writer.DisposeAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(SerialSession));
            }
            _logWriter = writer;
        }
        finally
        {
            _logLifecycle.Release();
        }
    }

    public string? LogLastError => _logWriter?.LastError ?? _closedLog?.Error;
    public string CurrentLogRawPath => _logWriter?.CurrentRawPath ?? string.Empty;
    public string CurrentLogTextPath => _logWriter?.CurrentTextPath ?? string.Empty;
    public string CurrentLogDisplayPath => _logWriter?.CurrentDisplayPath ?? string.Empty;

    // The last queued chunk can rotate the file while StopDiskLoggingAsync drains the writer.
    public (string RawPath, string TextPath, string DisplayPath) GetRecordingPaths()
    {
        if (_logWriter is { } writer)
            return (writer.CurrentRawPath, writer.CurrentTextPath, writer.CurrentDisplayPath);
        return _closedLog is { } log
            ? (log.RawPath, log.TextPath, log.DisplayPath)
            : (string.Empty, string.Empty, string.Empty);
    }

    public async Task StopDiskLoggingAsync()
    {
        await _logLifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopWriterAsync().ConfigureAwait(false);
        }
        finally
        {
            _logLifecycle.Release();
        }
    }

    private async Task StopWriterAsync()
    {
        var writer = _logWriter;
        if (writer is null) return;
        _logWriter = null;
        await writer.DisposeAsync().ConfigureAwait(false);
        _closedLog = new ClosedLog(writer.CurrentRawPath, writer.CurrentTextPath, writer.CurrentDisplayPath, writer.LastError);
    }

    public bool IsLoggingPaused => _logWriter?.IsPaused ?? false;
    public long LoggedSkippedBytes => _logWriter?.SkippedBytes ?? 0;
    public long LoggedDroppedChunks => _logWriter?.DroppedChunks ?? 0;

    public void SetLoggingPaused(bool paused)
    {
        if (_logWriter is { } writer) writer.IsPaused = paused;
    }

    public void ResetStats()
    {
        Interlocked.Exchange(ref _totalRxBytes, 0);
        Interlocked.Exchange(ref _totalTxBytes, 0);
        Interlocked.Exchange(ref _totalRxFrames, 0);
        Interlocked.Exchange(ref _totalTxFrames, 0);
        Interlocked.Exchange(ref _droppedBatches, 0);
        Interlocked.Exchange(ref _droppedFrames, 0);
        using (_statsLock.EnterScope())
        {
            _lastSampleRxBytes = 0;
            _lastSampleTxBytes = 0;
            _rxBytesPerSecond = 0;
            _txBytesPerSecond = 0;
            _lastRateSampleTicks = Stopwatch.GetTimestamp();
        }
    }

    public SessionThroughputSnapshot SampleStats()
    {
        var rxBytes = Volatile.Read(ref _totalRxBytes);
        var txBytes = Volatile.Read(ref _totalTxBytes);
        var nowTicks = Stopwatch.GetTimestamp();
        double rxRate;
        double txRate;
        using (_statsLock.EnterScope())
        {
            var elapsedSec = (nowTicks - _lastRateSampleTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec >= 0.15)
            {
                var deltaRx = Math.Max(0, rxBytes - _lastSampleRxBytes);
                var deltaTx = Math.Max(0, txBytes - _lastSampleTxBytes);
                _rxBytesPerSecond = deltaRx / elapsedSec;
                _txBytesPerSecond = deltaTx / elapsedSec;
                _lastSampleRxBytes = rxBytes;
                _lastSampleTxBytes = txBytes;
                _lastRateSampleTicks = nowTicks;
            }

            rxRate = _rxBytesPerSecond;
            txRate = _txBytesPerSecond;
        }

        var state = State;
        var connectedStart = Volatile.Read(ref _connectedStartTimestamp);
        var connectedDuration = state == SessionConnectionState.Connected && connectedStart > 0 && nowTicks >= connectedStart
            ? TimeSpan.FromSeconds((nowTicks - connectedStart) / (double)Stopwatch.Frequency)
            : TimeSpan.Zero;

        var writer = _logWriter;

        return new SessionThroughputSnapshot(
            TotalRxBytes: rxBytes,
            TotalTxBytes: txBytes,
            TotalRxFrames: Volatile.Read(ref _totalRxFrames),
            TotalTxFrames: Volatile.Read(ref _totalTxFrames),
            DroppedBatches: Volatile.Read(ref _droppedBatches),
            DroppedFrames: Volatile.Read(ref _droppedFrames),
            RxBytesPerSecond: rxRate,
            TxBytesPerSecond: txRate,
            ConnectedDuration: connectedDuration,
            State: state,
            IsLoggingToDisk: writer is { IsFaulted: false },
            LoggedBytes: writer?.PayloadBytesWritten ?? 0,
            LoggedDisplayLines: writer?.DisplayLinesWritten ?? 0,
            LoggingDuration: writer?.Elapsed ?? TimeSpan.Zero);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_hotPlugMonitor is not null)
        {
            _hotPlugMonitor.DeviceChanged -= OnHotPlugDeviceChanged;
        }

        await DisconnectAsync().ConfigureAwait(false);
        Task? pendingCleanup;
        using (_reconnectLock.EnterScope())
        {
            pendingCleanup = _unexpectedCleanupTask;
            _unexpectedCleanupTask = null;
        }
        if (pendingCleanup is not null)
        {
            try { await pendingCleanup.ConfigureAwait(false); } catch { /* best-effort teardown */ }
        }
        await StopDiskLoggingAsync().ConfigureAwait(false);

        _batchChannel.Writer.TryComplete();
        while (_batchChannel.Reader.TryRead(out var leftover))
        {
            leftover.Dispose();
        }
        // SemaphoreSlim without AvailableWaitHandle holds no OS kernel handle; keeping it alive avoids
        // ObjectDisposedException races with late async callbacks during teardown.
    }

    private async Task OpenTransportAndStartLoopsAsync(SerialPortSettings settings, CancellationToken ct)
    {
        var transport = _transportFactory();
        transport.PinStatesChanged += OnTransportPinStatesChanged;
        transport.Disconnected += OnTransportDisconnected;

        try
        {
            await transport.OpenAsync(settings, ct).ConfigureAwait(false);
        }
        catch
        {
            transport.PinStatesChanged -= OnTransportPinStatesChanged;
            transport.Disconnected -= OnTransportDisconnected;
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (Interlocked.Increment(ref _connectionGeneration) > 1) TerminalScreen.ResetDeviceState();
        _transport = transport;
        using (_settingsLock.EnterScope())
        {
            _pinStates = transport.PinStates;
        }
        Volatile.Write(ref _connectedStartTimestamp, Stopwatch.GetTimestamp());
        using (_framerLock.EnterScope())
        {
            _framer.Reset();
        }

        _sessionCts = new CancellationTokenSource();
        var loopCt = _sessionCts.Token;
        _readLoopCts = CancellationTokenSource.CreateLinkedTokenSource(loopCt);
        var readCt = _readLoopCts.Token;

        // Publish Connected BEFORE starting _readTask so an immediate first-read disconnect cannot be
        // overwritten back to Connected by this method.
        SetState(SessionConnectionState.Connected);
        AppendSystemNotice($"Connected {settings.PortName} ({settings.ToShortSummary()})");

        _consumerTask = Task.Factory.StartNew(
            () => RunConsumerLoopAsync(loopCt),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();

        _readTask = Task.Factory.StartNew(
            () => RunReadLoopAsync(transport, readCt),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    private async Task DisconnectInternalAsync(bool stopReconnect)
    {
        if (stopReconnect)
        {
            CancellationTokenSource? reconnectCts;
            Task? reconnectTask;
            using (_reconnectLock.EnterScope())
            {
                reconnectCts = _reconnectCts;
                _reconnectCts = null;
                reconnectTask = _reconnectTask;
                _reconnectTask = null;
            }

            if (reconnectCts is not null)
            {
                await reconnectCts.CancelAsync().ConfigureAwait(false);
                if (reconnectTask is not null)
                {
                    try
                    {
                        await reconnectTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                reconnectCts.Dispose();
            }
        }

        if (_readLoopCts is not null)
        {
            await _readLoopCts.CancelAsync().ConfigureAwait(false);
        }

        var transport = Interlocked.Exchange(ref _transport, null);
        if (transport is not null)
        {
            transport.PinStatesChanged -= OnTransportPinStatesChanged;
            transport.Disconnected -= OnTransportDisconnected;
            try
            {
                await transport.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore transport close faults during teardown
            }

            // Give any in-flight SendOnConnectionAsync a brief window to observe close and decrement _activeWrites
            var drainDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            while (Volatile.Read(ref _activeWrites) > 0 && Stopwatch.GetTimestamp() < drainDeadline)
            {
                await Task.Delay(5).ConfigureAwait(false);
            }

            await transport.DisposeAsync().ConfigureAwait(false);
        }

        if (_readTask is not null)
        {
            try
            {
                await _readTask.ConfigureAwait(false);
            }
            catch
            {
            }

            _readTask = null;
        }

        // A cancelled driver read can still complete with bytes. Keep the consumer alive
        // until that last batch is queued, then drain it before the log writer is stopped.
        if (_sessionCts is not null)
        {
            await _sessionCts.CancelAsync().ConfigureAwait(false);
        }

        if (_consumerTask is not null)
        {
            try
            {
                await _consumerTask.ConfigureAwait(false);
            }
            catch
            {
            }

            _consumerTask = null;
        }

        _readLoopCts?.Dispose();
        _readLoopCts = null;
        _sessionCts?.Dispose();
        _sessionCts = null;
        Volatile.Write(ref _connectedStartTimestamp, 0);
    }

    private async Task RunReadLoopAsync(ISerialTransport transport, CancellationToken ct)
    {
        var readBuffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        using var staging = new ReadBatchStaging();

        try
        {
            while (!ct.IsCancellationRequested && transport.IsOpen)
            {
                var readStartTicks = Stopwatch.GetTimestamp();
                int bytesRead;
                try
                {
                    bytesRead = await transport.ReadAsync(readBuffer.AsMemory(0, 64 * 1024), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    HandleUnexpectedDisconnect(ex);
                    break;
                }

                var nowTicks = Stopwatch.GetTimestamp();
                // Guard against quirky USB-CDC drivers returning 0 bytes immediately without honoring ReadTotalTimeoutConstant.
                if (bytesRead == 0 && (nowTicks - readStartTicks) * 1000.0 / Stopwatch.Frequency < 1.0)
                {
                    try { await Task.Delay(2, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                    nowTicks = Stopwatch.GetTimestamp();
                }
                if (bytesRead == 0 && _framer.PendingBytes == 0 && _pendingFramingOptions is null)
                {
                    continue;
                }

                staging.ResetCounts();
                var vtUpdated = false;
                byte reasonFlag;
                using (_framerLock.EnterScope())
                {
                    var queuedOpts = Interlocked.Exchange(ref _pendingFramingOptions, null);
                    if (queuedOpts is not null)
                    {
                        _framer.UpdateOptions(queuedOpts);
                    }

                    reasonFlag = ResolveFramingReasonFlag(_framer.Options.Mode);
                    if (bytesRead > 0)
                    {
                        Interlocked.Add(ref _totalRxBytes, bytesRead);
                        // Interactive VT100 terminal mode must receive unframed raw keystroke/prompt bytes immediately
                        // (without waiting for NewLine framing). Vt100ScreenBuffer.Feed now parses zero-alloc Span<char>.
                        if (Volatile.Read(ref _terminalScreenEnabled) != 0)
                        {
                            try
                            {
                                TerminalScreen.Feed(readBuffer.AsSpan(0, bytesRead));
                                vtUpdated = true;
                            }
                            catch
                            {
                                /* isolate terminal parser */
                            }
                        }

                        try { _framer.Feed(readBuffer.AsSpan(0, bytesRead), nowTicks, staging.CollectCallback); } catch { _framer.Reset(); }
                    }
                    else
                    {
                        try { _framer.FlushIfTimedOut(nowTicks, staging.CollectCallback); } catch { _framer.Reset(); }
                    }
                }

                if (vtUpdated)
                {
                    try { TerminalScreenUpdated?.Invoke(); } catch { /* isolate UI wake callback */ }
                }

                if (staging.SliceCount > 0)
                {
                    var batch = staging.DetachBatch(FrameDirection.Rx, reasonFlag);
                    if (!_batchChannel.Writer.TryWrite(batch))
                    {
                        Interlocked.Increment(ref _droppedBatches);
                        Interlocked.Add(ref _droppedFrames, batch.SliceCount);
                        batch.Dispose();
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }
    }

    private static byte ResolveFramingReasonFlag(FramingMode mode) => (byte)(mode switch
    {
        FramingMode.NewLine => FramingReason.NewLine,
        FramingMode.Timeout => FramingReason.IdleTimeout,
        FramingMode.FixedLength => FramingReason.FixedChunk,
        FramingMode.Delimiter => FramingReason.CustomDelimiter,
        _ => FramingReason.None,
    });

    private async Task RunConsumerLoopAsync(CancellationToken ct)
    {
        void ProcessBatch(PooledFrameBatch batch, bool notifySubscribers)
        {
            try
            {
                var payloadSpan = batch.PayloadBuffer.AsSpan(0, batch.PayloadLength);
                var slicesSpan = batch.Slices.AsSpan(0, batch.SliceCount);

                _ringBuffer.AppendBatch(payloadSpan, slicesSpan, batch.Direction, batch.FramingReasonFlag);
                Interlocked.Add(ref _totalRxFrames, batch.SliceCount);

                if (_logWriter is { } writer && batch.PayloadLength > 0)
                {
                    writer.TryEnqueue(payloadSpan, batch.Direction);
                }

                if (notifySubscribers)
                {
                    try
                    {
                        FramesBatchProcessed?.Invoke(payloadSpan, slicesSpan, batch.Direction);
                    }
                    catch
                    {
                        // Isolate subscriber faults so the consumer pipeline never dies or leaks pooled batches
                    }
                }
            }
            finally
            {
                batch.Dispose();
            }
        }

        try
        {
            var reader = _batchChannel.Reader;
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var batch))
                {
                    // Closing the transport must not schedule a new auto-reply during drain.
                    ProcessBatch(batch, notifySubscribers: _transport is not null);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Drain any remaining items cleanly on shutdown (including disk log flush) so no frames are lost
            while (_batchChannel.Reader.TryRead(out var batch))
            {
                ProcessBatch(batch, notifySubscribers: false);
            }
        }
    }

    private void OnTransportPinStatesChanged(object? sender, SerialPinStates e)
    {
        using (_settingsLock.EnterScope())
        {
            _pinStates = e;
        }
        PinStatesChanged?.Invoke(this, e);
    }

    private void OnTransportDisconnected(object? sender, Exception? ex)
    {
        HandleUnexpectedDisconnect(ex);
    }

    private void HandleUnexpectedDisconnect(Exception? ex)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        bool shouldStartReconnect;
        using (_reconnectLock.EnterScope())
        {
            if (State is SessionConnectionState.Disconnected or SessionConnectionState.Reconnecting)
            {
                return;
            }

            AppendSystemNotice($"Disconnected: {ex?.Message ?? "Device removed"}");
            if (_settings.AutoReconnect)
            {
                SetState(SessionConnectionState.Reconnecting);
                shouldStartReconnect = true;
            }
            else
            {
                SetState(SessionConnectionState.Disconnected);
                shouldStartReconnect = false;
            }
        }

        if (shouldStartReconnect)
        {
            StartReconnectLoop();
        }
        else
        {
            // Release stale Win32 COM handle & background threads immediately so replugged USB-CDC ports reopen cleanly.
            var cleanup = CleanupAfterUnexpectedDisconnectAsync();
            using (_reconnectLock.EnterScope())
            {
                _unexpectedCleanupTask = cleanup;
            }
        }
    }

    private async Task CleanupAfterUnexpectedDisconnectAsync()
    {
        try
        {
            await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _disposed) == 0 && State == SessionConnectionState.Disconnected)
                {
                    await DisconnectInternalAsync(stopReconnect: false).ConfigureAwait(false);
                }
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }
        catch
        {
            // Best-effort cleanup after surprise removal
        }
    }

    private void StartReconnectLoop()
    {
        using (_reconnectLock.EnterScope())
        {
            if (Volatile.Read(ref _disposed) != 0 || State != SessionConnectionState.Reconnecting)
            {
                return;
            }

            if (_reconnectCts is not null && !_reconnectCts.IsCancellationRequested)
            {
                return;
            }

            _reconnectCts?.Dispose();
            _reconnectCts = new CancellationTokenSource();
            var ct = _reconnectCts.Token;
            _reconnectTask = Task.Run(() => RunReconnectLoopAsync(ct), CancellationToken.None);
        }
    }

    private async Task RunReconnectLoopAsync(CancellationToken ct)
    {
        var delayMs = 300;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _reconnectWakeSignal.WaitAsync(delayMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ct.IsCancellationRequested || State != SessionConnectionState.Reconnecting)
                {
                    return;
                }

                await DisconnectInternalAsync(stopReconnect: false).ConfigureAwait(false);
                await OpenTransportAndStartLoopsAsync(_settings, ct).ConfigureAwait(false);
                AppendSystemNotice($"Reconnected {_settings.PortName}");
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                delayMs = Math.Min(delayMs * 2, 5000);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }
    }

    private void OnHotPlugDeviceChanged(object? sender, DeviceChangeEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (e.Kind == DeviceChangeKind.Arrived && State == SessionConnectionState.Reconnecting)
        {
            try
            {
                if (_reconnectWakeSignal.CurrentCount == 0)
                {
                    _reconnectWakeSignal.Release();
                }
            }
            catch (SemaphoreFullException)
            {
                // Concurrent hot-plug arrival already signaled wake
            }
            catch (ObjectDisposedException)
            {
                // Session disposed concurrently
            }
        }
    }

    private void AppendSystemNotice(string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message + "\n");
        _ringBuffer.Append(bytes, FrameDirection.System, Stopwatch.GetTimestamp());
    }

    private void SetState(SessionConnectionState newState)
    {
        var prev = (SessionConnectionState)Interlocked.Exchange(ref _stateAsInt, (int)newState);
        _state = newState;
        if (prev != newState)
        {
            StateChanged?.Invoke(this, newState);
        }
    }
}
