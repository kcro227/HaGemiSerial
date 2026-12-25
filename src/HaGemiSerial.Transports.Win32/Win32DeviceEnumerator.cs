using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Transports.Win32.Interop;

namespace HaGemiSerial.Transports.Win32;

/// <summary>
/// Enumerates Windows COM ports using SetupAPI + CfgMgr32 to extract full USB hardware metadata
/// (COMx, VID:PID, manufacturer, product description, and USB serial number).
/// </summary>
public sealed unsafe partial class Win32DeviceEnumerator : ISerialDeviceEnumerator
{
    [GeneratedRegex(@"VID_([0-9A-Fa-f]{4})", RegexOptions.CultureInvariant)]
    private static partial Regex VidRegex();

    [GeneratedRegex(@"PID_([0-9A-Fa-f]{4})", RegexOptions.CultureInvariant)]
    private static partial Regex PidRegex();

    [GeneratedRegex(@"MI_([0-9A-Fa-f]{2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MiRegex();

    [GeneratedRegex(@"^COM(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComNumberRegex();

    public IReadOnlyList<SerialPortInfo> EnumeratePorts()
    {
        var results = new List<SerialPortInfo>();
        var comGuid = SetupApiInterop.GUID_DEVINTERFACE_COMPORT;

        var hDevInfo = SetupApiInterop.SetupDiGetClassDevs(
            ref comGuid,
            null,
            nint.Zero,
            SetupApiInterop.DIGCF_PRESENT | SetupApiInterop.DIGCF_DEVICEINTERFACE);

        if (hDevInfo == Kernel32Serial.INVALID_HANDLE_VALUE || hDevInfo == nint.Zero)
        {
            return results;
        }

        try
        {
            uint index = 0;
            while (true)
            {
                var devInfo = new SetupApiInterop.SP_DEVINFO_DATA
                {
                    cbSize = (uint)sizeof(SetupApiInterop.SP_DEVINFO_DATA),
                };

                if (!SetupApiInterop.SetupDiEnumDeviceInfo(hDevInfo, index++, ref devInfo))
                {
                    break;
                }

                var portName = ReadPortName(hDevInfo, ref devInfo);
                if (string.IsNullOrWhiteSpace(portName))
                {
                    continue;
                }

                var friendlyName = ReadDeviceStringProperty(hDevInfo, ref devInfo, SetupApiInterop.SPDRP_FRIENDLYNAME) ?? portName;
                var manufacturer = ReadDeviceStringProperty(hDevInfo, ref devInfo, SetupApiInterop.SPDRP_MFG);
                var description = ReadDeviceStringProperty(hDevInfo, ref devInfo, SetupApiInterop.SPDRP_DEVICEDESC);
                var hardwareId = ReadDeviceStringProperty(hDevInfo, ref devInfo, SetupApiInterop.SPDRP_HARDWAREID);
                var instanceId = GetDeviceInstanceId(devInfo.DevInst);

                var (vid, pid, serialNumber) = ExtractUsbDetails(devInfo.DevInst, instanceId, hardwareId);

                results.Add(new SerialPortInfo
                {
                    PortName = portName.Trim(),
                    FriendlyName = friendlyName.Trim(),
                    Vid = vid,
                    Pid = pid,
                    Manufacturer = manufacturer?.Trim(),
                    ProductName = description?.Trim(),
                    SerialNumber = serialNumber?.Trim(),
                    DeviceInstanceId = instanceId,
                    IsMock = false,
                });
            }
        }
        finally
        {
            SetupApiInterop.SetupDiDestroyDeviceInfoList(hDevInfo);
        }

        results.Sort(ComparePortNames);
        return results;
    }

    private static string? ReadPortName(nint hDevInfo, ref SetupApiInterop.SP_DEVINFO_DATA devInfo)
    {
        var hKey = SetupApiInterop.SetupDiOpenDevRegKey(
            hDevInfo,
            ref devInfo,
            SetupApiInterop.DICS_FLAG_GLOBAL,
            0,
            SetupApiInterop.DIREG_DEV,
            SetupApiInterop.KEY_READ);

        if (hKey == Kernel32Serial.INVALID_HANDLE_VALUE || hKey == nint.Zero)
        {
            return null;
        }

        try
        {
            var buf = stackalloc byte[256];
            uint size = 256;
            if (SetupApiInterop.RegQueryValueEx(hKey, "PortName", nint.Zero, out var type, buf, ref size) == 0
                && (type == 1 || type == 2) // REG_SZ or REG_EXPAND_SZ
                && size >= 2)
            {
                var raw = Marshal.PtrToStringUni((nint)buf, (int)(size / 2));
                var nul = raw.IndexOf('\0');
                return nul >= 0 ? raw[..nul] : raw;
            }

            return null;
        }
        finally
        {
            _ = SetupApiInterop.RegCloseKey(hKey);
        }
    }

    private static string? ReadDeviceStringProperty(nint hDevInfo, ref SetupApiInterop.SP_DEVINFO_DATA devInfo, uint property)
    {
        var stackBuf = stackalloc byte[1024];
        if (SetupApiInterop.SetupDiGetDeviceRegistryProperty(
                hDevInfo,
                ref devInfo,
                property,
                out var regType,
                stackBuf,
                1024,
                out var requiredSize))
        {
            return DecodeRegistryString(stackBuf, (int)Math.Min(requiredSize, 1024), regType);
        }

        var err = Marshal.GetLastWin32Error();
        if (err != Kernel32Serial.ERROR_INSUFFICIENT_BUFFER || requiredSize < 2 || requiredSize > 65536)
        {
            return null;
        }

        var heapBuf = new byte[requiredSize];
        fixed (byte* pHeap = heapBuf)
        {
            if (!SetupApiInterop.SetupDiGetDeviceRegistryProperty(
                    hDevInfo,
                    ref devInfo,
                    property,
                    out regType,
                    pHeap,
                    requiredSize,
                    out var actualSize))
            {
                return null;
            }

            return DecodeRegistryString(pHeap, (int)Math.Min(actualSize, requiredSize), regType);
        }
    }

    private static string? DecodeRegistryString(byte* buffer, int byteCount, uint regType)
    {
        var charLen = byteCount / 2;
        if (charLen <= 0)
        {
            return null;
        }

        var raw = Marshal.PtrToStringUni((nint)buffer, charLen);
        if (regType == 7) // REG_MULTI_SZ: join all NUL-separated entries with spaces so VID/PID scanners see all IDs
        {
            var joined = raw.Replace('\0', ' ').Trim();
            return joined.Length > 0 ? joined : null;
        }

        var nul = raw.IndexOf('\0');
        return nul >= 0 ? raw[..nul] : raw;
    }

    private static string? GetDeviceInstanceId(uint devInst)
    {
        var buf = stackalloc char[512];
        if (SetupApiInterop.CM_Get_Device_ID(devInst, buf, 512, 0) == SetupApiInterop.CR_SUCCESS)
        {
            return new string(buf);
        }

        return null;
    }

    private static (string? Vid, string? Pid, string? SerialNumber) ExtractUsbDetails(
        uint devInst,
        string? instanceId,
        string? hardwareId)
    {
        string? vid = null;
        string? pid = null;
        string? serial = null;
        string? miTag = null;

        TryParseVidPid(instanceId, ref vid, ref pid);
        TryParseVidPid(hardwareId, ref vid, ref pid);
        TryParseMiTag(instanceId, ref miTag);
        TryParseMiTag(hardwareId, ref miTag);
        TryParseSerial(instanceId, ref serial);

        // Walk parent USB device nodes (for composite USB-CDC / FTDI / CP210x / CH340 devices)
        var current = devInst;
        for (var depth = 0; depth < 3 && (vid is null || pid is null || serial is null); depth++)
        {
            if (SetupApiInterop.CM_Get_Parent(out var parent, current, 0) != SetupApiInterop.CR_SUCCESS || parent == 0)
            {
                break;
            }

            var parentId = GetDeviceInstanceId(parent);
            TryParseVidPid(parentId, ref vid, ref pid);
            TryParseSerial(parentId, ref serial);
            current = parent;
        }

        // Preserve interface suffix (MI_00 / MI_02) on composite USB-CDC adapters so dual-COM boards never share one DeviceIdentityKey
        if (!string.IsNullOrWhiteSpace(serial) && !string.IsNullOrWhiteSpace(miTag)
            && !serial.Contains("MI_", StringComparison.OrdinalIgnoreCase))
        {
            serial = $"{serial}:{miTag}";
        }

        return (vid, pid, serial);
    }

    private static void TryParseMiTag(string? source, ref string? miTag)
    {
        if (miTag is not null || string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        var m = MiRegex().Match(source);
        if (m.Success)
        {
            miTag = $"MI_{m.Groups[1].Value.ToUpperInvariant()}";
        }
    }

    private static void TryParseVidPid(string? source, ref string? vid, ref string? pid)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        if (vid is null)
        {
            var m = VidRegex().Match(source);
            if (m.Success)
            {
                vid = m.Groups[1].Value.ToUpperInvariant();
            }
        }

        if (pid is null)
        {
            var m = PidRegex().Match(source);
            if (m.Success)
            {
                pid = m.Groups[1].Value.ToUpperInvariant();
            }
        }
    }

    private static void TryParseSerial(string? instanceId, ref string? serial)
    {
        if (serial is not null || string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        // Format: USB\VID_XXXX&PID_YYYY\<SERIAL> or FTDIBUS\VID_XXXX+PID_YYYY+<SERIAL>\0000
        var parts = instanceId.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3)
        {
            if (parts[0].Equals("FTDIBUS", StringComparison.OrdinalIgnoreCase))
            {
                var ftdiParts = parts[1].Split('+', StringSplitOptions.RemoveEmptyEntries);
                if (ftdiParts.Length >= 3)
                {
                    // Preserve FTDI channel suffix (A/B/C/D on FT2232H/FT4232H) so multi-channel adapters get distinct identity keys
                    serial = ftdiParts[2];
                    return;
                }
            }

            var tail = parts[^1];
            // Windows auto-generated instance IDs contain '&' (e.g. "6&12ab34cd&0&0002"); true USB serials do not
            if (!tail.Contains('&') && tail.Length >= 3 && !tail.Equals("0000", StringComparison.Ordinal))
            {
                serial = tail;
            }
        }
    }

    private static int ComparePortNames(SerialPortInfo a, SerialPortInfo b)
    {
        var ma = ComNumberRegex().Match(a.PortName);
        var mb = ComNumberRegex().Match(b.PortName);
        if (ma.Success && mb.Success &&
            int.TryParse(ma.Groups[1].Value, CultureInfo.InvariantCulture, out var na) &&
            int.TryParse(mb.Groups[1].Value, CultureInfo.InvariantCulture, out var nb))
        {
            return na.CompareTo(nb);
        }

        return string.Compare(a.PortName, b.PortName, StringComparison.OrdinalIgnoreCase);
    }
}
