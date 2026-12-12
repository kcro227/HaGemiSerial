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
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ManualResetEventSlim _allIoDrained = new(true);
    private readonly CancelTarget _readCancelTarget = new();
    private readonly CancelTarget _writeCancelTarget = new();

    private nint _handle = Kernel32Serial.INVALID_HANDLE_VALUE;
    private nint _readEvent;
    private nint _writeEvent;
    private nint _modemEvent;
    private int _activeIoCount;

    private CancellationTokenSource? _modemWatchCts;
    private Task? _modemWatchTask;

    private SerialPortSettings _currentSettings = new();
    private SerialPinStates _pinStates;
    private volatile bool _isOpen;
    private int _disconnectRaised;

    public string PortName => _currentSettings.PortName;
    public bool IsOpen => _isOpen;
    public SerialPortSettings CurrentSettings => _currentSettings;
    public SerialPinStates PinStates => _pinStates;

    public event EventHandler<SerialPinStates>? PinStatesChanged;
    public event EventHandler<Exception?>? Disconnected;

    public Task OpenAsync(SerialPortSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settings.PortName))
        {
            throw new ArgumentException("PortName must not be empty.", nameof(settings));
        }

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

            if (readEv == nint.Zero || writeEv == nint.Zero || modemEv == nint.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to allocate Win32 overlapped event handles.");
            }

            using (_handleLock.EnterScope())
            {
                _handle = handle;
                _readEvent = readEv;
                _writeEvent = writeEv;
                _modemEvent = modemEv;
                _currentSettings = settings;
                _disconnectRaised = 0;
                _isOpen = true;
            }

            // Apply initial DTR/RTS and sample modem status lines
            Kernel32Serial.EscapeCommFunction(handle, settings.DtrEnable ? Kernel32Serial.SETDTR : Kernel32Serial.CLRDTR);
            if (settings.FlowControl != SerialFlowControl.RtsCts)
            {
                Kernel32Serial.EscapeCommFunction(handle, settings.RtsEnable ? Kernel32Serial.SETRTS : Kernel32Serial.CLRRTS);
            }

            RefreshModemStatus(handle, settings.DtrEnable, settings.RtsEnable);

            _modemWatchCts = new CancellationTokenSource();
            var watchCt = _modemWatchCts.Token;
            _modemWatchTask = Task.Factory.StartNew(
                () => RunModemWatchLoop(handle, modemEv, watchCt),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            return Task.CompletedTask;
        }
        catch
        {
            if (readEv != nint.Zero)
            {
                Kernel32Serial.CloseHandle(readEv);
            }

            if (writeEv != nint.Zero)
            {
                Kernel32Serial.CloseHandle(writeEv);
            }

            if (modemEv != nint.Zero)
            {
                Kernel32Serial.CloseHandle(modemEv);
            }

            Kernel32Serial.CloseHandle(handle);
            throw;
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        nint handleToClose;
        nint readEv;
        nint writeEv;
        nint modemEv;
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
            watchCts = _modemWatchCts;
            _modemWatchCts = null;
            watchTask = _modemWatchTask;
            _modemWatchTask = null;
        }

        if (watchCts is not null)
        {
            await watchCts.CancelAsync().ConfigureAwait(false);
        }

        if (handleToClose != Kernel32Serial.INVALID_HANDLE_VALUE && handleToClose != nint.Zero)
        {
            CancelAllIo(handleToClose);
        }

        if (watchTask is not null)
        {
            try
            {
                await watchTask.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        // Wait for all in-flight ReadFile/WriteFile overlapped operations to exit before closing handles
        if (!_allIoDrained.IsSet)
        {
            await Task.Run(() => _allIoDrained.Wait(TimeSpan.FromSeconds(2)), CancellationToken.None).ConfigureAwait(false);
        }

        watchCts?.Dispose();

        if (handleToClose != Kernel32Serial.INVALID_HANDLE_VALUE && handleToClose != nint.Zero)
        {
            Kernel32Serial.CloseHandle(handleToClose);
        }

        if (readEv != nint.Zero)
        {
            Kernel32Serial.CloseHandle(readEv);
        }

        if (writeEv != nint.Zero)
        {
            Kernel32Serial.CloseHandle(writeEv);
        }

        if (modemEv != nint.Zero)
        {
            Kernel32Serial.CloseHandle(modemEv);
        }
    }

    private bool TryEnterIo(bool isRead, out nint handle, out nint ev)
    {
        using (_handleLock.EnterScope())
        {
            if (!_isOpen || _handle == Kernel32Serial.INVALID_HANDLE_VALUE)
            {
                handle = Kernel32Serial.INVALID_HANDLE_VALUE;
                ev = nint.Zero;
                return false;
            }

            ev = isRead ? _readEvent : _writeEvent;
            if (ev == nint.Zero)
            {
                handle = Kernel32Serial.INVALID_HANDLE_VALUE;
                return false;
            }

            handle = _handle;
            if (Interlocked.Increment(ref _activeIoCount) == 1)
            {
                _allIoDrained.Reset();
            }

            return true;
        }
    }

    private void ExitIo()
    {
        if (Interlocked.Decrement(ref _activeIoCount) == 0)
        {
            _allIoDrained.Set();
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return ValueTask.FromResult(0);
        }

        if (!TryEnterIo(isRead: true, out var handle, out var readEvent))
        {
            throw new InvalidOperationException("Serial port is not open.");
        }

        try
        {
            return ValueTask.FromResult(ReadOverlappedSync(handle, readEvent, buffer, cancellationToken));
        }
        finally
        {
            ExitIo();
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
            if (!TryEnterIo(isRead: false, out var handle, out var writeEvent))
            {
                throw new InvalidOperationException("Serial port handle is closed.");
            }

            try
            {
                // Run blocking WaitForSingleObject off the caller/UI thread so flow-control stalls never freeze UI
                await Task.Run(
                    () => WriteOverlappedSync(handle, writeEvent, buffer, cancellationToken),
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                ExitIo();
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SetDtrAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var handle = _handle;
        if (!_isOpen || handle == Kernel32Serial.INVALID_HANDLE_VALUE)
        {
            return Task.CompletedTask;
        }

        if (!Kernel32Serial.EscapeCommFunction(handle, enabled ? Kernel32Serial.SETDTR : Kernel32Serial.CLRDTR))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set DTR line.");
        }

        RefreshModemStatus(handle, enabled, _pinStates.Rts);
        return Task.CompletedTask;
    }

    public Task SetRtsAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var handle = _handle;
        if (!_isOpen || handle == Kernel32Serial.INVALID_HANDLE_VALUE)
        {
            return Task.CompletedTask;
        }

        if (!Kernel32Serial.EscapeCommFunction(handle, enabled ? Kernel32Serial.SETRTS : Kernel32Serial.CLRRTS))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set RTS line.");
        }

        RefreshModemStatus(handle, _pinStates.Dtr, enabled);
        return Task.CompletedTask;
    }

    public Task PurgeAsync(CancellationToken cancellationToken = default)
    {
        var handle = _handle;
        if (_isOpen && handle != Kernel32Serial.INVALID_HANDLE_VALUE)
        {
            Kernel32Serial.PurgeComm(handle, Kernel32Serial.PURGE_RXCLEAR | Kernel32Serial.PURGE_TXCLEAR);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _writeLock.Dispose();
        _allIoDrained.Dispose();
    }

    private static unsafe void CancelAllIo(nint handle)
    {
        Kernel32Serial.CancelIoEx(handle, null);
    }

#pragma warning disable CA1517 // ReadFile writes directly into the pinned memory buffer
    private unsafe int ReadOverlappedSync(nint handle, nint readEvent, Memory<byte> buffer, CancellationToken ct)
#pragma warning restore CA1517
    {
        ct.ThrowIfCancellationRequested();
        Kernel32Serial.ResetEvent(readEvent);

        var overlapped = new Kernel32Serial.OVERLAPPED { hEvent = readEvent };
        using var pin = buffer.Pin();

        // Zero-allocation targeted CancelIoEx(&overlapped) so cancelling a read never aborts writes or modem watch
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
                out var bytesRead,
                &overlapped);

            if (ok)
            {
                return (int)bytesRead;
            }

            var err = Marshal.GetLastWin32Error();
            if (err == Kernel32Serial.ERROR_IO_PENDING)
            {
                var waitResult = Kernel32Serial.WaitForSingleObject(readEvent, Kernel32Serial.INFINITE);
                if (waitResult != Kernel32Serial.WAIT_OBJECT_0)
                {
                    // Ensure kernel IRP is cancelled & drained before stack-allocated OVERLAPPED goes out of scope
                    Kernel32Serial.CancelIoEx(handle, &overlapped);
                    Kernel32Serial.GetOverlappedResult(handle, &overlapped, out _, true);
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "WaitForSingleObject failed on serial read.");
                }

                if (Kernel32Serial.GetOverlappedResult(handle, &overlapped, out bytesRead, false))
                {
                    return (int)bytesRead;
                }

                err = Marshal.GetLastWin32Error();
            }

            if (err == Kernel32Serial.ERROR_OPERATION_ABORTED && (ct.IsCancellationRequested || !_isOpen))
            {
                throw new OperationCanceledException(ct);
            }

            var ex = new Win32Exception(err, $"Serial read failed on {PortName} (Win32 error {err}).");
            if (IsDisconnectError(err))
            {
                RaiseDisconnectedOnce(ex);
            }

            throw ex;
        }
        finally
        {
            Volatile.Write(ref _readCancelTarget.OverlappedPtr, nint.Zero);
            Volatile.Write(ref _readCancelTarget.Handle, nint.Zero);
        }
    }

    private unsafe void WriteOverlappedSync(nint handle, nint writeEvent, ReadOnlyMemory<byte> buffer, CancellationToken ct)
    {
        var totalWritten = 0;
        using var pin = buffer.Pin();
        var basePtr = (byte*)pin.Pointer;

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
                    out written,
                    &overlapped);

                if (!ok)
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err == Kernel32Serial.ERROR_IO_PENDING)
                    {
                        var waitResult = Kernel32Serial.WaitForSingleObject(writeEvent, Kernel32Serial.INFINITE);
                        if (waitResult != Kernel32Serial.WAIT_OBJECT_0)
                        {
                            Kernel32Serial.CancelIoEx(handle, &overlapped);
                            Kernel32Serial.GetOverlappedResult(handle, &overlapped, out _, true);
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "WaitForSingleObject failed on serial write.");
                        }

                        if (!Kernel32Serial.GetOverlappedResult(handle, &overlapped, out written, false))
                        {
                            err = Marshal.GetLastWin32Error();
                            if (err == Kernel32Serial.ERROR_OPERATION_ABORTED && (ct.IsCancellationRequested || !_isOpen))
                            {
                                throw new OperationCanceledException(ct);
                            }

                            var ex = new Win32Exception(err, $"Serial write failed on {PortName} (Win32 error {err}).");
                            if (IsDisconnectError(err))
                            {
                                RaiseDisconnectedOnce(ex);
                            }

                            throw ex;
                        }
                    }
                    else
                    {
                        var ex = new Win32Exception(err, $"Serial write failed on {PortName} (Win32 error {err}).");
                        if (IsDisconnectError(err))
                        {
                            RaiseDisconnectedOnce(ex);
                        }

                        throw ex;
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

    private unsafe void RunModemWatchLoop(nint handle, nint modemEvent, CancellationToken ct)
    {
        const uint mask = Kernel32Serial.EV_CTS | Kernel32Serial.EV_DSR |
                          Kernel32Serial.EV_RLSD | Kernel32Serial.EV_RING | Kernel32Serial.EV_ERR;

        if (!Kernel32Serial.SetCommMask(handle, mask))
        {
            return;
        }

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
                    var wait = Kernel32Serial.WaitForSingleObject(modemEvent, Kernel32Serial.INFINITE);
                    if (wait != Kernel32Serial.WAIT_OBJECT_0 || ct.IsCancellationRequested || !_isOpen)
                    {
                        break;
                    }

                    if (!Kernel32Serial.GetOverlappedResult(handle, &overlapped, out _, false))
                    {
                        err = Marshal.GetLastWin32Error();
                        if (IsDisconnectError(err))
                        {
                            RaiseDisconnectedOnce(new Win32Exception(err, $"Device disconnected on {PortName}."));
                        }

                        break;
                    }
                }
                else
                {
                    if (IsDisconnectError(err))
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

            RefreshModemStatus(handle, _pinStates.Dtr, _pinStates.Rts);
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

        if (next != _pinStates)
        {
            _pinStates = next;
            PinStatesChanged?.Invoke(this, next);
        }
    }

    private void RaiseDisconnectedOnce(Exception ex)
    {
        if (Interlocked.Exchange(ref _disconnectRaised, 1) == 0)
        {
            _isOpen = false;
            Disconnected?.Invoke(this, ex);
        }
    }

    private static bool IsDisconnectError(int win32Error) =>
        win32Error is Kernel32Serial.ERROR_ACCESS_DENIED
            or Kernel32Serial.ERROR_INVALID_HANDLE
            or Kernel32Serial.ERROR_BAD_COMMAND
            or Kernel32Serial.ERROR_GEN_FAILURE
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
