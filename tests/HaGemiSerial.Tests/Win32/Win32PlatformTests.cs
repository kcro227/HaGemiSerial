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

    [Fact]
    public async Task HardwarePorts_ParallelReceiveAndDiskLog_WhenConfigured()
    {
        var portList = Environment.GetEnvironmentVariable("HAGEMISERIAL_HARDWARE_PORTS");
        if (string.IsNullOrWhiteSpace(portList))
        {
            output.WriteLine("Skipped hardware port test (set HAGEMISERIAL_HARDWARE_PORTS=COM31,COM32 to run).");
            return;
        }

        var baud = int.TryParse(Environment.GetEnvironmentVariable("HAGEMISERIAL_HARDWARE_BAUD"), out var b) ? b : 115200;
        var names = portList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var enumerator = new Win32DeviceEnumerator();
        var detected = enumerator.EnumeratePorts();
        var logDir = Directory.CreateTempSubdirectory("hagemi-hw-log-");
        try
        {
            var sessions = new List<(string Name, HaGemiSerial.Core.Sessions.SerialSession Session)>();
            foreach (var name in names)
            {
                Assert.Contains(detected, p => string.Equals(p.PortName, name, StringComparison.OrdinalIgnoreCase));
                var ring = new HaGemiSerial.Core.Buffers.SlabRingBuffer(50_000, 512 * 1024, 16);
                var session = new HaGemiSerial.Core.Sessions.SerialSession(
                    () => new Win32SerialTransport(),
                    ring,
                    new HaGemiSerial.Core.Framing.FramingOptions { Mode = HaGemiSerial.Core.Framing.FramingMode.NewLine });

                await session.ConnectAsync(new SerialPortSettings { PortName = name, BaudRate = baud });
                Assert.True(session.IsConnected, $"{name} failed to connect.");
                session.StartDiskLogging(new HaGemiSerial.Core.Logging.LogWriterOptions
                {
                    DirectoryPath = logDir.FullName,
                    FilePrefix = name,
                    Format = HaGemiSerial.Core.Logging.LogFileFormat.RawBinary,
                    FlushIntervalMs = 100,
                });
                sessions.Add((name, session));
            }

            await Task.Delay(2000);

            foreach (var (name, session) in sessions)
            {
                var st = session.SampleStats();
                await session.StopDiskLoggingAsync();
                await session.DisconnectAsync();
                await session.DisposeAsync();
                output.WriteLine($"[HW {name} @ {baud}] RxBytes={st.TotalRxBytes}, RxFrames={st.TotalRxFrames}, DroppedFrames={st.DroppedFrames}, LoggedBytes={st.LoggedBytes}");
                Assert.True(st.TotalRxBytes > 0, $"{name} received 0 bytes in 2s.");
                Assert.True(st.TotalRxFrames > 0, $"{name} framed 0 frames in 2s.");
                Assert.Equal(0, st.DroppedFrames);
                Assert.True(st.LoggedBytes > 0, $"{name} logged 0 bytes.");
            }
        }
        finally
        {
            logDir.Delete(recursive: true);
        }
    }
}
