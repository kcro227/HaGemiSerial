namespace HaGemiSerial.Transports.Win32;

/// <summary>
/// Phase 0 module anchor for the Windows Overlapped / SetupAPI / WM_DEVICECHANGE transport layer.
/// Full implementations are scheduled for Phase 1.
/// </summary>
public static class Win32TransportModule
{
    public static bool IsSupportedOnCurrentOs => OperatingSystem.IsWindows();
    public static bool SupportsNativeMica => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    public static bool SupportsNativeAcrylic => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362);
    public static bool SupportsWinUIComposition => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362);
}
