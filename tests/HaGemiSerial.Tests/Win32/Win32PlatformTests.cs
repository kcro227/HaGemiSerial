using System.ComponentModel;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Transports.Win32;
using Xunit;
using Xunit.Abstractions;

namespace HaGemiSerial.Tests.Win32;

public sealed class Win32PlatformTests(ITestOutputHelper output)
{
    [Fact]
    public void Win32DeviceEnumerator_EnumeratesWithoutError()
    {
        var enumerator = new Win32DeviceEnumerator();
        var ports = enumerator.EnumeratePorts();

        Assert.NotNull(ports);
        output.WriteLine($"Enumerated {ports.Count} COM port(s) on this machine.");
        foreach (var p in ports)
        {
            output.WriteLine($"  {p.PortName} | {p.FriendlyName} | VID:PID={p.VidPidDisplay} | Mfg={p.Manufacturer} | SN={p.SerialNumber}");
        }
    }

    [Fact]
    public void Win32HotPlugMonitor_StartsAndStopsCleanly()
    {
        using var monitor = new Win32HotPlugMonitor();
        monitor.Start();
        Assert.True(monitor.IsRunning);
        monitor.Stop();
        Assert.False(monitor.IsRunning);
    }

    [Fact]
    public async Task Win32SerialTransport_InvalidPort_ThrowsWin32Exception()
    {
        await using var transport = new Win32SerialTransport();
        var settings = new SerialPortSettings { PortName = "COM254" };

        await Assert.ThrowsAsync<Win32Exception>(() => transport.OpenAsync(settings));
        Assert.False(transport.IsOpen);
    }
}
