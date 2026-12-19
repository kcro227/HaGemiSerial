using System.ComponentModel;
using System.Runtime.InteropServices;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Transports.Win32.Interop;

namespace HaGemiSerial.Transports.Win32;

/// <summary>
/// High-throughput Windows Overlapped asynchronous serial transport built directly on Win32
/// CreateFile / SetupComm / SetCommState / ReadFile / WriteFile / WaitCommEvent.
/// Avoids System.IO.Ports.SerialPort DataReceived contention and USB hot-unplug hangs.
/// </summary>
public sealed class Win32SerialTransport : ISerialTransport
{
    private sealed class CancelTarget
    {
        public nint Handle;
        public nint OverlappedPtr;

        public unsafe void Cancel()
        {
            var h = Volatile.Read(ref Handle);
            var ov = Volatile.Read(ref OverlappedPtr);
            if (h != nint.Zero && h != Kernel32Serial.INVALID_HANDLE_VALUE && ov != nint.Zero)
            {
                Kernel32Serial.CancelIoEx(h, (Kernel32Serial.OVERLAPPED*)ov);
            }
        }
    }

    private readonly Lock _handleLock = new();
    private readonly Lock _pinLock = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ManualResetEventSlim _allIoDrained = new(true);
    private readonly CancelTarget _readCancelTarget = new();
    private readonly CancelTarget _writeCancelTarget = new();

    private nint _handle = Kernel32Serial.INVALID_HANDLE_VALUE;
    private nint _readEvent;
    private nint _writeEvent;
    private nint _modemEvent;
    private nint _stopEvent;
    private int _activeIoCount;
    private int _readBusy;

    private CancellationTokenSource? _modemWatchCts;
    private Task? _modemWatchTask;

    private SerialPortSettings _currentSettings = new();
    private SerialPinStates _pinStates;
    private volatile bool _isOpen;
    private bool _disposed;
    private int _disconnectRaised;

    public string PortName => _currentSettings.PortName;
    public bool IsOpen => _isOpen;
    public SerialPortSettings CurrentSettings => _currentSettings;
    public SerialPinStates PinStates
    {
        get
        {
            using (_pinLock.EnterScope())
            {
                return _pinStates;
            }
        }
    }

    public event EventHandler<SerialPinStates>? PinStatesChanged;
    public event EventHandler<Exception?>? Disconnected;

    public async Task OpenAsync(SerialPortSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settings.PortName))
        {
            throw new ArgumentException("PortName must not be empty.", nameof(settings));
        }

        cancellationToken.ThrowIfCancellationRequested();

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using (_handleLock.EnterScope())
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_isOpen || _handle != Kernel32Serial.INVALID_HANDLE_VALUE)
                {
                    throw new InvalidOperationException($"Serial port {PortName} is already open.");
                }
            }

            // Offload blocking Win32 kernel calls (CreateFile / SetCommState / PurgeComm / EscapeCommFunction)
            // off the caller/UI thread so slow or stalled USB-CDC / Bluetooth / CH340 drivers never freeze the UI.
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                var devicePath = settings.PortName.StartsWith(@"\\.\", StringComparison.Ordinal)
                    ? settings.PortName
                    : $@"\\.\{settings.PortName}";

                var handle = Kernel32Serial.CreateFile(
                    devicePath,
                    Kernel32Serial.GENERIC_READ | Kernel32Serial.GENERIC_WRITE,
                    0,
                    nint.Zero,
                    Kernel32Serial.OPEN_EXISTING,
                    Kernel32Serial.FILE_FLAG_OVERLAPPED,
                    nint.Zero);

                if (handle == Kernel32Serial.INVALID_HANDLE_VALUE || handle == nint.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open serial port {settings.PortName}.");
                }

                nint readEv = nint.Zero;
                nint writeEv = nint.Zero;
                nint modemEv = nint.Zero;
                nint stopEv = nint.Zero;
                CancellationTokenSource? watchCts = null;

                try
                {
                    // Configure 256KB~1MB driver buffers for 2–12 Mbps burst stability
                    var rxBuf = (uint)Math.Clamp(settings.DriverReadBufferBytes, 256 * 1024, 4 * 1024 * 1024);
                    var txBuf = (uint)Math.Clamp(settings.DriverWriteBufferBytes, 64 * 1024, 2 * 1024 * 1024);
                    Kernel32Serial.SetupComm(handle, rxBuf, txBuf);

                    ConfigureDcb(handle, settings);
                    ConfigureTimeouts(handle);

                    Kernel32Serial.PurgeComm(
                        handle,
                        Kernel32Serial.PURGE_RXCLEAR | Kernel32Serial.PURGE_TXCLEAR |
                        Kernel32Serial.PURGE_RXABORT | Kernel32Serial.PURGE_TXABORT);

                    readEv = Kernel32Serial.CreateEvent(nint.Zero, true, false, null);
                    writeEv = Kernel32Serial.CreateEvent(nint.Zero, true, false, null);
                    modemEv = Kernel32Serial.CreateEvent(nint.Zero, true, false, null);
                    stopEv = Kernel32Serial.CreateEvent(nint.Zero, true, false, null);

                    if (readEv == nint.Zero || writeEv == nint.Zero || modemEv == nint.Zero || stopEv == nint.Zero)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to allocate Win32 overlapped event handles.");
                    }

                    // Apply initial DTR/RTS and sample initial modem status BEFORE starting WaitCommEvent loop
                    Kernel32Serial.EscapeCommFunction(handle, settings.DtrEnable ? Kernel32Serial.SETDTR : Kernel32Serial.CLRDTR);
                    if (settings.FlowControl != SerialFlowControl.RtsCts)
                    {
                        Kernel32Serial.EscapeCommFunction(handle, settings.RtsEnable ? Kernel32Serial.SETRTS : Kernel32Serial.CLRRTS);
                    }

                    try
                    {
                        RefreshModemStatus(handle, settings.DtrEnable, settings.RtsEnable);
                    }
                    catch
                    {
                        // Do not fail open due to modem status query or subscriber callback faults
                    }

                    watchCts = new CancellationTokenSource();
                    var watchCt = watchCts.Token;

                    using (_handleLock.EnterScope())
                    {
                        _handle = handle;
                        _readEvent = readEv;
                        _writeEvent = writeEv;
                        _modemEvent = modemEv;
                        _stopEvent = stopEv;
                        _currentSettings = settings;
                        _disconnectRaised = 0;
                        _isOpen = true;
                        _modemWatchCts = watchCts;
                        _modemWatchTask = Task.Factory.StartNew(
                            () => RunModemWatchLoop(handle, modemEv, stopEv, watchCt),
                            CancellationToken.None,
                            TaskCreationOptions.LongRunning,
                            TaskScheduler.Default);
                    }
                }
                catch
                {
                    watchCts?.Dispose();
                    CloseHandleIfValid(readEv);
                    CloseHandleIfValid(writeEv);
                    CloseHandleIfValid(modemEv);
                    CloseHandleIfValid(stopEv);
                    CloseHandleIfValid(handle);
                    throw;
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await CloseCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task CloseCoreAsync()
    {
        nint handleToClose;
        nint readEv;
        nint writeEv;
        nint modemEv;
        nint stopEv;
        CancellationTokenSource? watchCts;
        Task? watchTask;

        using (_handleLock.EnterScope())
        {
            if (!_isOpen && _handle == Kernel32Serial.INVALID_HANDLE_VALUE)
            {
                return;
            }

            _isOpen = false;
            handleToClose = _handle;
            _handle = Kernel32Serial.INVALID_HANDLE_VALUE;
            readEv = _readEvent;
            _readEvent = nint.Zero;
            writeEv = _writeEvent;
            _writeEvent = nint.Zero;
            modemEv = _modemEvent;
            _modemEvent = nint.Zero;
            stopEv = _stopEvent;
            _stopEvent = nint.Zero;
            watchCts = _modemWatchCts;
            _modemWatchCts = null;
            watchTask = _modemWatchTask;
            _modemWatchTask = null;
        }

        // Signal stopEvent BEFORE CancelIoEx so no thread can miss cancellation and enter an infinite wait
        if (stopEv != nint.Zero)
        {
            Kernel32Serial.SetEvent(stopEv);
        }

        if (watchCts is not null)
        {
            await watchCts.CancelAsync().ConfigureAwait(false);
        }

        if (handleToClose != Kernel32Serial.INVALID_HANDLE_VALUE && handleToClose != nint.Zero)
        {
            // Offload SetCommMask / CancelIoEx so a stalled USB-CDC driver never blocks the UI thread on close.
            await Task.Run(() =>
            {
                Kernel32Serial.SetCommMask(handleToClose, 0);
                CancelAllIo(handleToClose);
            }, CancellationToken.None).ConfigureAwait(false);
        }

        var watchDrained = true;
        if (watchTask is not null)
        {
            try
            {
                await watchTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                watchDrained = watchTask.IsCompleted;
            }
        }

        // Wait for all in-flight ReadFile/WriteFile/Control operations to exit before closing handles
        var ioDrained = true;
        if (!_allIoDrained.IsSet)
        {
            ioDrained = await Task.Run(() => _allIoDrained.Wait(TimeSpan.FromSeconds(6)), CancellationToken.None).ConfigureAwait(false);
        }

        watchCts?.Dispose();

        // Never close the raw Win32 handle while a stalled driver thread still holds it (avoids kernel handle-reuse corruption).
        if (ioDrained && watchDrained)
        {
            CloseHandleIfValid(handleToClose);
        }

        // Only close Win32 event handles once every waiter has exited (never close a handle under active WaitForMultipleObjects)
        if (ioDrained)
        {
            CloseHandleIfValid(readEv);
            CloseHandleIfValid(writeEv);
        }

        if (watchDrained)
        {
            CloseHandleIfValid(modemEv);
        }

        if (ioDrained && watchDrained)
        {
            CloseHandleIfValid(stopEv);
        }
    }

    private bool TryEnterIo(bool isRead, out nint handle, out nint ev, out nint stopEv)
    {
        using (_handleLock.EnterScope())
        {
            if (!_isOpen || _handle == Kernel32Serial.INVALID_HANDLE_VALUE || _stopEvent == nint.Zero)
            {
                handle = Kernel32Serial.INVALID_HANDLE_VALUE;
                ev = nint.Zero;
                stopEv = nint.Zero;
                return false;
            }

            ev = isRead ? _readEvent : _writeEvent;
            if (ev == nint.Zero)
            {
                handle = Kernel32Serial.INVALID_HANDLE_VALUE;
                stopEv = nint.Zero;
                return false;
            }

            handle = _handle;
            stopEv = _stopEvent;
            if (++_activeIoCount == 1)
            {
                _allIoDrained.Reset();
            }

            return true;
        }
    }

    private bool TryEnterControlIo(out nint handle)
    {
        using (_handleLock.EnterScope())
        {
            if (!_isOpen || _handle == Kernel32Serial.INVALID_HANDLE_VALUE)
            {
                handle = Kernel32Serial.INVALID_HANDLE_VALUE;
                return false;
            }

            handle = _handle;
            if (++_activeIoCount == 1)
            {
                _allIoDrained.Reset();
            }

            return true;
        }
    }

    private void ExitIo()
    {
        using (_handleLock.EnterScope())
        {
            if (--_activeIoCount == 0)
            {
                _allIoDrained.Set();
            }
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return ValueTask.FromResult(0);
        }

        if (Interlocked.Exchange(ref _readBusy, 1) != 0)
        {
            throw new InvalidOperationException("Concurrent ReadAsync calls on the same Win32SerialTransport are not supported.");
        }

        try
        {
            if (!TryEnterIo(isRead: true, out var handle, out var readEvent, out var stopEvent))
            {
                throw new InvalidOperationException("Serial port is not open.");
            }

            try
            {
                return ValueTask.FromResult(ReadOverlappedSync(handle, readEvent, stopEvent, buffer, cancellationToken));
            }
            finally
            {
                ExitIo();
            }
        }
        finally
        {
            Volatile.Write(ref _readBusy, 0);
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_isOpen)
        {
            throw new InvalidOperationException("Serial port is not open.");
        }

        if (buffer.IsEmpty)
        {
            return;
        }

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Enter I/O tracking inside the worker right before WriteFile so there is no Task.Run scheduling gap
            await Task.Run(() =>
            {
                if (!TryEnterIo(isRead: false, out var handle, out var writeEvent, out var stopEvent))
                {
                    throw new InvalidOperationException("Serial port handle is closed.");
                }

                try
                {
                    WriteOverlappedSync(handle, writeEvent, stopEvent, buffer, cancellationToken);
                }
                finally
                {
                    ExitIo();
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SetDtrAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (!TryEnterControlIo(out var handle))
            {
                return;
            }

            try
            {
                if (!Kernel32Serial.EscapeCommFunction(handle, enabled ? Kernel32Serial.SETDTR : Kernel32Serial.CLRDTR))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set DTR line.");
                }

                RefreshModemStatus(handle, enabled, PinStates.Rts);
            }
            finally
            {
                ExitIo();
            }
        }, CancellationToken.None);

    public Task SetRtsAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (!TryEnterControlIo(out var handle))
            {
                return;
            }

            try
            {
                // Windows serial.sys rejects manual EscapeCommFunction(SETRTS/CLRRTS) under RTS_CONTROL_HANDSHAKE
                if (_currentSettings.FlowControl == SerialFlowControl.RtsCts)
                {
                    return;
                }

                if (!Kernel32Serial.EscapeCommFunction(handle, enabled ? Kernel32Serial.SETRTS : Kernel32Serial.CLRRTS))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set RTS line.");
                }

                RefreshModemStatus(handle, PinStates.Dtr, enabled);
            }
            finally
            {
                ExitIo();
            }
        }, CancellationToken.None);

    public Task PurgeAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (!TryEnterControlIo(out var handle))
            {
                return;
            }

            try
            {
                Kernel32Serial.PurgeComm(handle, Kernel32Serial.PURGE_RXCLEAR | Kernel32Serial.PURGE_TXCLEAR);
            }
            finally
            {
                ExitIo();
            }
        }, CancellationToken.None);

    public Task ReconfigureAsync(SerialPortSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Task.Run(() =>
        {
            if (!TryEnterControlIo(out var handle))
            {
                return;
            }

            try
            {
                ConfigureDcb(handle, settings);
                Kernel32Serial.EscapeCommFunction(handle, settings.DtrEnable ? Kernel32Serial.SETDTR : Kernel32Serial.CLRDTR);
                if (settings.FlowControl != SerialFlowControl.RtsCts)
                {
                    Kernel32Serial.EscapeCommFunction(handle, settings.RtsEnable ? Kernel32Serial.SETRTS : Kernel32Serial.CLRRTS);
                }

                _currentSettings = settings;
                RefreshModemStatus(handle, settings.DtrEnable, settings.RtsEnable);
            }
            finally
            {
                ExitIo();
            }
        }, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await CloseCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        // Only dispose synchronization primitives when all in-flight I/O threads have cleanly drained.
        if (_allIoDrained.IsSet)
        {
            _allIoDrained.Dispose();
            try { _writeLock.Dispose(); } catch (ObjectDisposedException) { }
        }

        _lifecycleLock.Dispose();
    }

    private static void CloseHandleIfValid(nint handle)
    {
        if (handle != nint.Zero && handle != Kernel32Serial.INVALID_HANDLE_VALUE)
        {
            Kernel32Serial.CloseHandle(handle);
        }
    }

    private static unsafe void CancelAllIo(nint handle)
    {
        Kernel32Serial.CancelIoEx(handle, null);
    }

#pragma warning disable CA1517 // ReadFile writes directly into the pinned memory buffer
    private unsafe int ReadOverlappedSync(nint handle, nint readEvent, nint stopEvent, Memory<byte> buffer, CancellationToken ct)
#pragma warning restore CA1517
    {
        ct.ThrowIfCancellationRequested();
        Kernel32Serial.ResetEvent(readEvent);

        var overlapped = new Kernel32Serial.OVERLAPPED { hEvent = readEvent };
        using var pin = buffer.Pin();

        Volatile.Write(ref _readCancelTarget.Handle, handle);
        Volatile.Write(ref _readCancelTarget.OverlappedPtr, (nint)(&overlapped));
        using var cancelReg = ct.CanBeCanceled
            ? ct.UnsafeRegister(static state => ((CancelTarget)state!).Cancel(), _readCancelTarget)
            : default;

        try
        {
            var ok = Kernel32Serial.ReadFile(
                handle,
                (byte*)pin.Pointer,
                (uint)buffer.Length,
                null,
                &overlapped);

            uint bytesRead;
            if (ok)
            {
                if (Kernel32Serial.GetOverlappedResult(handle, &overlapped, out bytesRead, true))
                {
                    return (int)bytesRead;
                }

                var syncErr = Marshal.GetLastWin32Error();
                throw ClassifyIoFailure(syncErr, isRead: true, ct);
            }

            var err = Marshal.GetLastWin32Error();
            if (err == Kernel32Serial.ERROR_IO_PENDING)
            {
                // Close the race window where ct canceled between UnsafeRegister and ReadFile entering the kernel.
                if (ct.IsCancellationRequested)
                {
                    Kernel32Serial.CancelIoEx(handle, &overlapped);
                }

                nint* waitHandles = stackalloc nint[2];
                waitHandles[0] = readEvent;
                waitHandles[1] = stopEvent;

                var waitResult = Kernel32Serial.WaitForMultipleObjects(2, waitHandles, false, Kernel32Serial.INFINITE);
                if (waitResult != Kernel32Serial.WAIT_OBJECT_0)
                {
                    var waitErr = waitResult == Kernel32Serial.WAIT_OBJECT_0 + 1
                        ? Kernel32Serial.ERROR_OPERATION_ABORTED
                        : Marshal.GetLastWin32Error();

                    // Cancel & drain kernel IRP synchronously BEFORE unpinning buffer and popping stack OVERLAPPED
                    Kernel32Serial.CancelIoEx(handle, &overlapped);
                    Kernel32Serial.GetOverlappedResult(handle, &overlapped, out _, true);

                    if (waitResult == Kernel32Serial.WAIT_OBJECT_0 + 1 || ct.IsCancellationRequested || !_isOpen)
                    {
                        throw new OperationCanceledException(ct);
                    }

                    throw new Win32Exception(waitErr, "WaitForMultipleObjects failed on serial read.");
                }

                // Always pass bWait: true so the IRP is guaranteed complete before returning
                if (Kernel32Serial.GetOverlappedResult(handle, &overlapped, out bytesRead, true))
                {
                    return (int)bytesRead;
                }

                err = Marshal.GetLastWin32Error();
            }

            throw ClassifyIoFailure(err, isRead: true, ct);
        }
        finally
        {
            Volatile.Write(ref _readCancelTarget.OverlappedPtr, nint.Zero);
            Volatile.Write(ref _readCancelTarget.Handle, nint.Zero);
        }
    }

    private unsafe void WriteOverlappedSync(nint handle, nint writeEvent, nint stopEvent, ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        var totalWritten = 0;
        using var pin = buffer.Pin();
        var basePtr = (byte*)pin.Pointer;
        nint* waitHandles = stackalloc nint[2];
        waitHandles[0] = writeEvent;
        waitHandles[1] = stopEvent;

        while (totalWritten < buffer.Length)
        {
            ct.ThrowIfCancellationRequested();
            Kernel32Serial.ResetEvent(writeEvent);

            var overlapped = new Kernel32Serial.OVERLAPPED { hEvent = writeEvent };
            var remaining = (uint)(buffer.Length - totalWritten);

            Volatile.Write(ref _writeCancelTarget.Handle, handle);
            Volatile.Write(ref _writeCancelTarget.OverlappedPtr, (nint)(&overlapped));
            using var cancelReg = ct.CanBeCanceled
                ? ct.UnsafeRegister(static state => ((CancelTarget)state!).Cancel(), _writeCancelTarget)
                : default;

            uint written;
            try
            {
                var ok = Kernel32Serial.WriteFile(
                    handle,
                    basePtr + totalWritten,
                    remaining,
                    null,
                    &overlapped);

                if (ok)
                {
                    if (!Kernel32Serial.GetOverlappedResult(handle, &overlapped, out written, true))
                    {
                        var syncErr = Marshal.GetLastWin32Error();
                        throw ClassifyIoFailure(syncErr, isRead: false, ct);
                    }
                }
                else
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err == Kernel32Serial.ERROR_IO_PENDING)
                    {
                        // Close the race window where ct canceled between UnsafeRegister and WriteFile entering the kernel.
                        if (ct.IsCancellationRequested)
                        {
                            Kernel32Serial.CancelIoEx(handle, &overlapped);
                        }

                        var waitResult = Kernel32Serial.WaitForMultipleObjects(2, waitHandles, false, Kernel32Serial.INFINITE);
                        if (waitResult != Kernel32Serial.WAIT_OBJECT_0)
                        {
                            var waitErr = waitResult == Kernel32Serial.WAIT_OBJECT_0 + 1
                                ? Kernel32Serial.ERROR_OPERATION_ABORTED
                                : Marshal.GetLastWin32Error();

                            Kernel32Serial.CancelIoEx(handle, &overlapped);
                            Kernel32Serial.GetOverlappedResult(handle, &overlapped, out _, true);

                            if (waitResult == Kernel32Serial.WAIT_OBJECT_0 + 1 || ct.IsCancellationRequested || !_isOpen)
                            {
                                throw new OperationCanceledException(ct);
                            }

                            throw new Win32Exception(waitErr, "WaitForMultipleObjects failed on serial write.");
                        }

                        if (!Kernel32Serial.GetOverlappedResult(handle, &overlapped, out written, true))
                        {
                            err = Marshal.GetLastWin32Error();
                            throw ClassifyIoFailure(err, isRead: false, ct);
                        }
                    }
                    else
                    {
                        throw ClassifyIoFailure(err, isRead: false, ct);
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _writeCancelTarget.OverlappedPtr, nint.Zero);
                Volatile.Write(ref _writeCancelTarget.Handle, nint.Zero);
            }

            if (written == 0)
            {
                throw new TimeoutException($"Serial write timed out on {PortName}.");
            }

            totalWritten += (int)written;
        }
    }

    private Exception ClassifyIoFailure(int err, bool isRead, CancellationToken ct)
    {
        if (err == Kernel32Serial.ERROR_OPERATION_ABORTED && (ct.IsCancellationRequested || !_isOpen))
        {
            return new OperationCanceledException(ct);
        }

        var op = isRead ? "read" : "write";
        var ex = new Win32Exception(err, $"Serial {op} failed on {PortName} (Win32 error {err}).");
        if (IsDisconnectError(err) || (err == Kernel32Serial.ERROR_OPERATION_ABORTED && !ct.IsCancellationRequested && _isOpen))
        {
            RaiseDisconnectedOnce(ex);
        }

        return ex;
    }

    private unsafe void RunModemWatchLoop(nint handle, nint modemEvent, nint stopEvent, CancellationToken ct)
    {
        const uint mask = Kernel32Serial.EV_CTS | Kernel32Serial.EV_DSR |
                          Kernel32Serial.EV_RLSD | Kernel32Serial.EV_RING | Kernel32Serial.EV_ERR;

        if (!Kernel32Serial.SetCommMask(handle, mask))
        {
            return;
        }

        nint* waitHandles = stackalloc nint[2];
        waitHandles[0] = modemEvent;
        waitHandles[1] = stopEvent;

        while (!ct.IsCancellationRequested && _isOpen)
        {
            Kernel32Serial.ResetEvent(modemEvent);
            uint evtMask = 0;
            var overlapped = new Kernel32Serial.OVERLAPPED { hEvent = modemEvent };

            var ok = Kernel32Serial.WaitCommEvent(handle, &evtMask, &overlapped);
            if (!ok)
            {
                var err = Marshal.GetLastWin32Error();
                if (err == Kernel32Serial.ERROR_IO_PENDING)
                {
                    var wait = Kernel32Serial.WaitForMultipleObjects(2, waitHandles, false, Kernel32Serial.INFINITE);
                    if (wait != Kernel32Serial.WAIT_OBJECT_0 || ct.IsCancellationRequested || !_isOpen)
                    {
                        // Drain pending WaitCommEvent IRP before stack-allocated evtMask & overlapped leave scope
                        Kernel32Serial.CancelIoEx(handle, &overlapped);
                        Kernel32Serial.SetCommMask(handle, 0);
                        Kernel32Serial.GetOverlappedResult(handle, &overlapped, out _, true);
                        break;
                    }

                    if (!Kernel32Serial.GetOverlappedResult(handle, &overlapped, out _, true))
                    {
                        err = Marshal.GetLastWin32Error();
                        if (IsDisconnectError(err) || (err == Kernel32Serial.ERROR_OPERATION_ABORTED && !ct.IsCancellationRequested && _isOpen))
                        {
                            RaiseDisconnectedOnce(new Win32Exception(err, $"Device disconnected on {PortName}."));
                        }

                        break;
                    }
                }
                else
                {
                    if (IsDisconnectError(err) || (err == Kernel32Serial.ERROR_OPERATION_ABORTED && !ct.IsCancellationRequested && _isOpen))
                    {
                        RaiseDisconnectedOnce(new Win32Exception(err, $"Device disconnected on {PortName}."));
                    }

                    break;
                }
            }

            if ((evtMask & Kernel32Serial.EV_ERR) != 0)
            {
                Kernel32Serial.ClearCommError(handle, out _, out _);
            }

            var currentPins = PinStates;
            RefreshModemStatus(handle, currentPins.Dtr, currentPins.Rts);
        }
    }

    private void RefreshModemStatus(nint handle, bool dtr, bool rts)
    {
        if (!Kernel32Serial.GetCommModemStatus(handle, out var stat))
        {
            return;
        }

        var next = new SerialPinStates(
            Dtr: dtr,
            Rts: rts,
            Cts: (stat & Kernel32Serial.MS_CTS_ON) != 0,
            Dsr: (stat & Kernel32Serial.MS_DSR_ON) != 0,
            Dcd: (stat & Kernel32Serial.MS_RLSD_ON) != 0,
            Ri: (stat & Kernel32Serial.MS_RING_ON) != 0);

        bool changed;
        using (_pinLock.EnterScope())
        {
            changed = next != _pinStates;
            if (changed)
            {
                _pinStates = next;
            }
        }

        if (changed)
        {
            try { PinStatesChanged?.Invoke(this, next); } catch { /* isolate subscriber fault so modem watch loop stays alive */ }
        }
    }

    private void RaiseDisconnectedOnce(Exception ex)
    {
        if (Interlocked.Exchange(ref _disconnectRaised, 1) == 0)
        {
            _isOpen = false;
            try { Disconnected?.Invoke(this, ex); } catch { /* isolate subscriber fault */ }
        }
    }

    private static bool IsDisconnectError(int win32Error) =>
        win32Error is Kernel32Serial.ERROR_FILE_NOT_FOUND
            or Kernel32Serial.ERROR_ACCESS_DENIED
            or Kernel32Serial.ERROR_INVALID_HANDLE
            or Kernel32Serial.ERROR_NOT_READY
            or Kernel32Serial.ERROR_BAD_COMMAND
            or Kernel32Serial.ERROR_GEN_FAILURE
            or Kernel32Serial.ERROR_NO_SUCH_DEVICE
            or Kernel32Serial.ERROR_IO_DEVICE
            or Kernel32Serial.ERROR_DEVICE_NOT_CONNECTED;

    private static unsafe void ConfigureDcb(nint handle, SerialPortSettings settings)
    {
        var dcb = new Kernel32Serial.DCB
        {
            DCBlength = (uint)sizeof(Kernel32Serial.DCB),
        };

        if (!Kernel32Serial.GetCommState(handle, ref dcb))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetCommState failed.");
        }

        dcb.BaudRate = (uint)settings.BaudRate;
        dcb.ByteSize = (byte)Math.Clamp(settings.DataBits, 5, 8);
        dcb.Parity = (byte)settings.Parity;
        dcb.StopBits = (byte)settings.StopBits;

        // Build DCB flags cleanly
        uint flags = 0x00000001; // fBinary = 1 (required on Windows)
        if (settings.Parity != SerialParity.None)
        {
            flags |= 0x00000002; // fParity
        }

        // DTR control (bits 4..5)
        if (settings.DtrEnable)
        {
            flags |= 1u << 4; // DTR_CONTROL_ENABLE
        }

        // Flow control & RTS control (bits 12..13)
        switch (settings.FlowControl)
        {
            case SerialFlowControl.RtsCts:
                flags |= 0x00000004; // fOutxCtsFlow
                flags |= 2u << 12;   // RTS_CONTROL_HANDSHAKE
                break;
            case SerialFlowControl.XOnXOff:
                flags |= 0x00000100; // fOutX
                flags |= 0x00000200; // fInX
                if (settings.RtsEnable)
                {
                    flags |= 1u << 12; // RTS_CONTROL_ENABLE
                }
                break;
            default:
                if (settings.RtsEnable)
                {
                    flags |= 1u << 12; // RTS_CONTROL_ENABLE
                }
                break;
        }

        dcb.Flags = flags;
        dcb.XonChar = 0x11;
        dcb.XoffChar = 0x13;

        if (!Kernel32Serial.SetCommState(handle, ref dcb))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"SetCommState failed for {settings.PortName} @ {settings.BaudRate}.");
        }
    }

    private static void ConfigureTimeouts(nint handle)
    {
        // Low-latency (2ms inter-byte, 12ms max continuous-stream flush => ~83+ Hz even at 115200 continuous stream)
        // while still saturating 64KB chunks at multi-megabaud bursts (2–12 Mbps).
        var timeouts = new Kernel32Serial.COMMTIMEOUTS
        {
            ReadIntervalTimeout = 2,
            ReadTotalTimeoutMultiplier = 0,
            ReadTotalTimeoutConstant = 12,
            WriteTotalTimeoutMultiplier = 0,
            WriteTotalTimeoutConstant = 5000,
        };

        if (!Kernel32Serial.SetCommTimeouts(handle, ref timeouts))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetCommTimeouts failed.");
        }
    }
}
