using System.Runtime.InteropServices;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Transports.Win32.Interop;

namespace HaGemiSerial.Transports.Win32;

/// <summary>
/// Monitors Windows USB/COM hot-plug events via a lightweight hidden HWND_MESSAGE window
/// subscribed to WM_DEVICECHANGE for GUID_DEVINTERFACE_COMPORT.
/// </summary>
public sealed unsafe class Win32HotPlugMonitor : IDeviceHotPlugMonitor
{
    private readonly Lock _sync = new();
    private readonly string _className = $"HaGemiSerialHotPlug_{Guid.NewGuid():N}";
    private readonly User32HotPlug.WndProcDelegate _wndProc;

    private Thread? _pumpThread;
    private ManualResetEventSlim? _readyEvent;
    private nint _hwnd;
    private nint _notifyHandle;
    private volatile bool _running;
    private bool _disposed;

    public Win32HotPlugMonitor()
    {
        _wndProc = WindowProc;
    }

    public event EventHandler<DeviceChangeEventArgs>? DeviceChanged;

    public bool IsRunning => _running;

    public void Start()
    {
        using (_sync.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running)
            {
                return;
            }

            _readyEvent = new ManualResetEventSlim(false);
            _running = true;
            _pumpThread = new Thread(RunMessageLoop)
            {
                IsBackground = true,
                Name = "HaGemiSerial-HotPlugPump",
            };
            _pumpThread.Start();
        }

        _readyEvent?.Wait(TimeSpan.FromSeconds(2));
    }

    public void Stop()
    {
        Thread? thread;
        nint hwnd;
        using (_sync.EnterScope())
        {
            if (!_running)
            {
                return;
            }

            _running = false;
            thread = _pumpThread;
            _pumpThread = null;
            hwnd = _hwnd;
        }

        if (hwnd != nint.Zero)
        {
            User32HotPlug.PostMessage(hwnd, User32HotPlug.WM_CLOSE, 0, nint.Zero);
        }

        thread?.Join(TimeSpan.FromSeconds(2));
        _readyEvent?.Dispose();
        _readyEvent = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private void RunMessageLoop()
    {
        var hInstance = User32HotPlug.GetModuleHandle(null);
        nint classNamePtr = nint.Zero;
        ushort atom = 0;

        try
        {
            classNamePtr = Marshal.StringToHGlobalUni(_className);
            var wndClass = new User32HotPlug.WNDCLASSEX
            {
                cbSize = (uint)sizeof(User32HotPlug.WNDCLASSEX),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = hInstance,
                lpszClassName = classNamePtr,
            };

            atom = User32HotPlug.RegisterClassEx(ref wndClass);
            if (atom == 0)
            {
                return;
            }

            _hwnd = User32HotPlug.CreateWindowEx(
                0,
                _className,
                "HaGemiSerialHotPlug",
                0,
                0,
                0,
                0,
                0,
                User32HotPlug.HWND_MESSAGE,
                nint.Zero,
                hInstance,
                nint.Zero);

            if (_hwnd == nint.Zero)
            {
                return;
            }

            var filter = new User32HotPlug.DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = (uint)sizeof(User32HotPlug.DEV_BROADCAST_DEVICEINTERFACE),
                dbcc_devicetype = User32HotPlug.DBT_DEVTYP_DEVICEINTERFACE,
                dbcc_classguid = SetupApiInterop.GUID_DEVINTERFACE_COMPORT,
            };

            _notifyHandle = User32HotPlug.RegisterDeviceNotification(
                _hwnd,
                &filter,
                User32HotPlug.DEVICE_NOTIFY_WINDOW_HANDLE);

            _readyEvent?.Set();

            while (User32HotPlug.GetMessage(out var msg, nint.Zero, 0, 0) > 0)
            {
                User32HotPlug.DispatchMessage(ref msg);
            }
        }
        finally
        {
            _readyEvent?.Set();

            if (_notifyHandle != nint.Zero)
            {
                User32HotPlug.UnregisterDeviceNotification(_notifyHandle);
                _notifyHandle = nint.Zero;
            }

            var hwnd = Interlocked.Exchange(ref _hwnd, nint.Zero);
            if (hwnd != nint.Zero)
            {
                User32HotPlug.DestroyWindow(hwnd);
            }

            if (atom != 0)
            {
                User32HotPlug.UnregisterClass(_className, hInstance);
            }

            if (classNamePtr != nint.Zero)
            {
                Marshal.FreeHGlobal(classNamePtr);
            }
        }
    }

    private nint WindowProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == User32HotPlug.WM_CLOSE)
        {
            var hwnd = Interlocked.Exchange(ref _hwnd, nint.Zero);
            if (hwnd != nint.Zero)
            {
                User32HotPlug.DestroyWindow(hwnd);
            }
            return nint.Zero;
        }

        if (msg == User32HotPlug.WM_DESTROY)
        {
            User32HotPlug.PostQuitMessage(0);
            return nint.Zero;
        }

        if (msg == User32HotPlug.WM_DEVICECHANGE)
        {
            HandleDeviceChange(wParam, lParam);
        }

        return User32HotPlug.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleDeviceChange(nuint wParam, nint lParam)
    {
        DeviceChangeKind? kind = wParam switch
        {
            User32HotPlug.DBT_DEVICEARRIVAL => DeviceChangeKind.Arrived,
            User32HotPlug.DBT_DEVICEREMOVECOMPLETE => DeviceChangeKind.Removed,
            _ => null,
        };

        if (kind is null)
        {
            return;
        }

        string? portName = null;
        if (lParam != nint.Zero)
        {
            var hdr = *(User32HotPlug.DEV_BROADCAST_HDR*)lParam;
            if (hdr.dbch_devicetype == User32HotPlug.DBT_DEVTYP_PORT)
            {
                var namePtr = lParam + sizeof(User32HotPlug.DEV_BROADCAST_HDR);
                portName = Marshal.PtrToStringUni(namePtr);
            }
        }

        try
        {
            DeviceChanged?.Invoke(this, new DeviceChangeEventArgs(kind.Value, portName));
        }
        catch
        {
            // Isolate subscriber faults so the Win32 message pump never terminates
        }
    }
}
