using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Transports.Win32.Interop;

namespace HaGemiSerial.Transports.Win32;

/// <summary>
/// Monitors Windows USB/COM hot-plug events via a lightweight hidden HWND_MESSAGE window
/// subscribed to WM_DEVICECHANGE for GUID_DEVINTERFACE_COMPORT.
/// </summary>
public sealed unsafe partial class Win32HotPlugMonitor : IDeviceHotPlugMonitor
{
    [GeneratedRegex(@"\bCOM\d+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComPortExtractRegex();

    private readonly Lock _sync = new();
    private readonly string _className = $"HaGemiSerialHotPlug_{Guid.NewGuid():N}";
    private readonly User32HotPlug.WndProcDelegate _wndProc;

    private Thread? _pumpThread;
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
        ManualResetEventSlim readyEvent;
        using (_sync.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running)
            {
                return;
            }

            readyEvent = new ManualResetEventSlim(false);
            _running = true;
            _pumpThread = new Thread(() => RunMessageLoop(readyEvent))
            {
                IsBackground = true,
                Name = "HaGemiSerial-HotPlugPump",
            };
            _pumpThread.Start();
        }

        // Wait on local event (never disposed out from under the background thread)
        readyEvent.Wait(TimeSpan.FromSeconds(2));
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
    }

    public void Dispose()
    {
        using (_sync.EnterScope())
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    private void RunMessageLoop(ManualResetEventSlim readyEvent)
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

            var createdHwnd = User32HotPlug.CreateWindowEx(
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

            if (createdHwnd == nint.Zero)
            {
                return;
            }

            // Atomically publish HWND and check whether Stop() already ran before HWND existed
            using (_sync.EnterScope())
            {
                _hwnd = createdHwnd;
                if (!_running)
                {
                    return;
                }
            }

            var filter = new User32HotPlug.DEV_BROADCAST_DEVICEINTERFACE
            {
                dbcc_size = (uint)sizeof(User32HotPlug.DEV_BROADCAST_DEVICEINTERFACE),
                dbcc_devicetype = User32HotPlug.DBT_DEVTYP_DEVICEINTERFACE,
                dbcc_classguid = SetupApiInterop.GUID_DEVINTERFACE_COMPORT,
            };

            _notifyHandle = User32HotPlug.RegisterDeviceNotification(
                createdHwnd,
                &filter,
                User32HotPlug.DEVICE_NOTIFY_WINDOW_HANDLE);

            readyEvent.Set();

            while (_running && User32HotPlug.GetMessage(out var msg, nint.Zero, 0, 0) > 0)
            {
                User32HotPlug.DispatchMessage(ref msg);
            }
        }
        finally
        {
            readyEvent.Set();

            var notify = Interlocked.Exchange(ref _notifyHandle, nint.Zero);
            if (notify != nint.Zero)
            {
                User32HotPlug.UnregisterDeviceNotification(notify);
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

            using (_sync.EnterScope())
            {
                _running = false;
                if (ReferenceEquals(_pumpThread, Thread.CurrentThread))
                {
                    _pumpThread = null;
                }
            }
        }
    }

    private nint WindowProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == User32HotPlug.WM_CLOSE)
        {
            var notify = Interlocked.Exchange(ref _notifyHandle, nint.Zero);
            if (notify != nint.Zero)
            {
                User32HotPlug.UnregisterDeviceNotification(notify);
            }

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
            if (hdr.dbch_devicetype == User32HotPlug.DBT_DEVTYP_PORT && hdr.dbch_size > (uint)sizeof(User32HotPlug.DEV_BROADCAST_HDR))
            {
                var maxChars = (int)((hdr.dbch_size - (uint)sizeof(User32HotPlug.DEV_BROADCAST_HDR)) / 2);
                var namePtr = lParam + sizeof(User32HotPlug.DEV_BROADCAST_HDR);
                var raw = Marshal.PtrToStringUni(namePtr, maxChars);
                var nul = raw.IndexOf('\0');
                portName = nul >= 0 ? raw[..nul] : raw;
            }
            else if (hdr.dbch_devicetype == User32HotPlug.DBT_DEVTYP_DEVICEINTERFACE)
            {
                // Offset of dbcc_name in DEV_BROADCAST_DEVICEINTERFACE is 28 bytes (size:4 + type:4 + reserved:4 + guid:16)
                const int dbccNameOffset = 28;
                if (hdr.dbch_size > dbccNameOffset)
                {
                    var maxChars = (int)((hdr.dbch_size - dbccNameOffset) / 2);
                    var raw = Marshal.PtrToStringUni(lParam + dbccNameOffset, maxChars);
                    var nul = raw.IndexOf('\0');
                    var devPath = nul >= 0 ? raw[..nul] : raw;
                    var m = ComPortExtractRegex().Match(devPath);
                    portName = m.Success ? m.Value.ToUpperInvariant() : devPath;
                }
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
