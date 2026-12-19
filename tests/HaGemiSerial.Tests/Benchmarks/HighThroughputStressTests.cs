using System.Diagnostics;
using System.Text;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using Xunit;
using Xunit.Abstractions;

namespace HaGemiSerial.Tests.Benchmarks;

public sealed class HighThroughputStressTests(ITestOutputHelper output)
{
    private sealed class FakeHotPlugMonitor : IDeviceHotPlugMonitor
    {
        public event EventHandler<DeviceChangeEventArgs>? DeviceChanged;
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
        public void TriggerArrival(string portName) =>
            DeviceChanged?.Invoke(this, new DeviceChangeEventArgs(DeviceChangeKind.Arrived, portName));
    }

    [Fact]
    public async Task LoopbackSession_TransmitsAndReceivesExactFrame()
    {
        var mockOptions = new MockSerialOptions
        {
            PortName = "MOCK_LB",
            Preset = MockThroughputPreset.LoopbackOnly,
            EnableLoopback = true,
        };

        await using var session = new SerialSession(
            () => new MockSerialTransport(mockOptions),
            new SlabRingBuffer(entryCapacity: 1024, slabSizeBytes: 64 * 1024, slabCount: 4),
            new FramingOptions { Mode = FramingMode.NewLine });

        await session.ConnectAsync(new SerialPortSettings { PortName = "MOCK_LB", AutoReconnect = false });
        await session.SendAsync("PING_HAGEMI_12345\r\n"u8.ToArray());

        // Wait up to 1s for loopback frame
        var sw = Stopwatch.StartNew();
        while (session.SampleStats().TotalRxFrames < 1 && sw.ElapsedMilliseconds < 1000)
        {
            await Task.Delay(10);
        }

        var stats = session.SampleStats();
        Assert.Equal(1, stats.TotalRxFrames);
        Assert.Equal(0, stats.DroppedFrames);

        // Ring buffer has: [0]=SYS connected, [1]=TX ping, [2]=RX ping
        var buf = new byte[128];
        var foundRx = false;
        var rbStats = session.RingBuffer.GetStats();
        for (var i = 0; i < rbStats.Count; i++)
        {
            if (session.RingBuffer.TryCopyFrame(i, buf, out var rec, out var len) && rec.Direction == FrameDirection.Rx)
            {
                Assert.Equal("PING_HAGEMI_12345\r\n", Encoding.ASCII.GetString(buf, 0, len));
                foundRx = true;
            }
        }

        Assert.True(foundRx);
    }

    [Fact]
    public async Task AutoReconnect_RecoversImmediatelyOnHotPlugArrival()
    {
        MockSerialTransport? latestTransport = null;
        var openCount = 0;
        var hotPlug = new FakeHotPlugMonitor();

        await using var session = new SerialSession(
            () =>
            {
                Interlocked.Increment(ref openCount);
                latestTransport = new MockSerialTransport(new MockSerialOptions
                {
                    PortName = "MOCK_RC",
                    Preset = MockThroughputPreset.LoopbackOnly,
                });
                return latestTransport;
            },
            new SlabRingBuffer(1024, 64 * 1024, 2),
            new FramingOptions { Mode = FramingMode.NewLine },
            hotPlug);

        await session.ConnectAsync(new SerialPortSettings { PortName = "MOCK_RC", AutoReconnect = true });
        Assert.Equal(SessionConnectionState.Connected, session.State);
        Assert.NotNull(latestTransport);

        // Simulate abrupt USB unplug
        latestTransport!.SimulateDisconnect();

        var sw = Stopwatch.StartNew();
        while (session.State != SessionConnectionState.Reconnecting && sw.ElapsedMilliseconds < 1000)
        {
            await Task.Delay(10);
        }

        Assert.Equal(SessionConnectionState.Reconnecting, session.State);

        // Simulate USB re-plug event -> should wake reconnect loop immediately
        hotPlug.TriggerArrival("MOCK_RC");

        sw.Restart();
        while (session.State != SessionConnectionState.Connected && sw.ElapsedMilliseconds < 1500)
        {
            await Task.Delay(15);
        }

        Assert.Equal(SessionConnectionState.Connected, session.State);
        Assert.True(Volatile.Read(ref openCount) >= 2);
    }

    [Fact]
    public async Task Sustained2MBps_WithDiskLogging_ZeroDrops()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"HaGemiSerial_2MBps_{Guid.NewGuid():N}");
        try
        {
            var ring = new SlabRingBuffer(entryCapacity: 150_000, slabSizeBytes: 1024 * 1024, slabCount: 16);
            var mockOptions = new MockSerialOptions
            {
                PortName = "MOCK_2M",
                Preset = MockThroughputPreset.High2MBps,
                ChunkSizeBytes = 16 * 1024,
                UseAsciiTelemetryLines = true,
            };

            await using var session = new SerialSession(
                () => new MockSerialTransport(mockOptions),
                ring,
                new FramingOptions { Mode = FramingMode.NewLine });

            session.StartDiskLogging(new LogWriterOptions
            {
                DirectoryPath = logDir,
                FilePrefix = "bench2m",
                Format = LogFileFormat.RawBinary,
                StreamBufferBytes = 128 * 1024,
                FlushIntervalMs = 200,
                MaxFileSizeBytes = 50L * 1024 * 1024,
            });

            var sw = Stopwatch.StartNew();
            await session.ConnectAsync(new SerialPortSettings { PortName = "MOCK_2M", AutoReconnect = false });
            await Task.Delay(1500);
            await session.DisconnectAsync();
            sw.Stop();

            var stats = session.SampleStats();
            var droppedChunks = session.LoggedDroppedChunks;
            await session.StopDiskLoggingAsync();

            var mbps = stats.TotalRxBytes / (1024.0 * 1024.0) / sw.Elapsed.TotalSeconds;
            output.WriteLine($"[2 MB/s + Disk Log] Elapsed={sw.Elapsed.TotalSeconds:F2}s, RxBytes={stats.TotalRxBytes:N0}, RxFrames={stats.TotalRxFrames:N0}, Throughput={mbps:F2} MB/s, DroppedFrames={stats.DroppedFrames}, DroppedLogChunks={droppedChunks}");

            Assert.True(mbps >= 1.6, $"Expected >= 1.6 MB/s sustained throughput, actual {mbps:F2} MB/s");
            Assert.Equal(0, stats.DroppedBatches);
            Assert.Equal(0, stats.DroppedFrames);
            Assert.Equal(0, droppedChunks);
            Assert.Null(session.LogLastError);

            var files = Directory.GetFiles(logDir, "bench2m_*.bin");
            Assert.NotEmpty(files);
            var diskBytes = files.Sum(f => new FileInfo(f).Length);
            // Only the final incomplete ASCII telemetry line may remain in the newline framer.
            output.WriteLine($"DiskBytes={diskBytes:N0}, PendingBytes={stats.TotalRxBytes - diskBytes}");
            Assert.InRange(stats.TotalRxBytes - diskBytes, 0, 59);
        }
        finally
        {
            if (Directory.Exists(logDir))
            {
                Directory.Delete(logDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Sustained10MBps_With60HzViewportReads_ZeroDropsAndLowGc()
    {
        var ring = new SlabRingBuffer(entryCapacity: 250_000, slabSizeBytes: 1024 * 1024, slabCount: 32);
        var mockOptions = new MockSerialOptions
        {
            PortName = "MOCK_10M",
            Preset = MockThroughputPreset.Extreme10MBps,
            ChunkSizeBytes = 32 * 1024,
            UseAsciiTelemetryLines = true,
        };

        await using var session = new SerialSession(
            () => new MockSerialTransport(mockOptions),
            ring,
            new FramingOptions { Mode = FramingMode.NewLine },
            batchChannelCapacity: 1024);

        // Baseline GC before stress window
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var gen0Before = GC.CollectionCount(0);
        var gen1Before = GC.CollectionCount(1);
        var gen2Before = GC.CollectionCount(2);
        var heapBefore = GC.GetTotalMemory(false);

        var sw = Stopwatch.StartNew();
        await session.ConnectAsync(new SerialPortSettings { PortName = "MOCK_10M", AutoReconnect = false });

        // Simulate 60Hz Skia viewport reading 50 visible rows per frame during 10 MB/s flood
        var renderScratch = new byte[512];
        var viewportFramesRendered = 0;
        var visibleRowsCopied = 0;
        while (sw.ElapsedMilliseconds < 2000)
        {
            var rbStats = ring.GetStats();
            var startRow = Math.Max(0, rbStats.Count - 50);
            for (var r = startRow; r < rbStats.Count; r++)
            {
                if (ring.TryCopyFrame(r, renderScratch, out _, out _))
                {
                    visibleRowsCopied++;
                }
            }

            viewportFramesRendered++;
            await Task.Delay(16);
        }

        await session.DisconnectAsync();
        sw.Stop();

        var stats = session.SampleStats();
        var gen0Delta = GC.CollectionCount(0) - gen0Before;
        var gen1Delta = GC.CollectionCount(1) - gen1Before;
        var gen2Delta = GC.CollectionCount(2) - gen2Before;
        var heapDeltaMb = (GC.GetTotalMemory(false) - heapBefore) / (1024.0 * 1024.0);
        var mbps = stats.TotalRxBytes / (1024.0 * 1024.0) / sw.Elapsed.TotalSeconds;

        output.WriteLine(
            $"[10 MB/s Stress + 60Hz Viewport] Elapsed={sw.Elapsed.TotalSeconds:F2}s, RxBytes={stats.TotalRxBytes:N0}, " +
            $"RxFrames={stats.TotalRxFrames:N0}, Throughput={mbps:F2} MB/s, DroppedFrames={stats.DroppedFrames}, " +
            $"UIFrames={viewportFramesRendered}, RowsCopied={visibleRowsCopied}, " +
            $"GC(G0={gen0Delta}, G1={gen1Delta}, G2={gen2Delta}), HeapDelta={heapDeltaMb:F2} MB");

        Assert.True(mbps >= 8.5, $"Expected >= 8.5 MB/s sustained throughput, actual {mbps:F2} MB/s");
        Assert.Equal(0, stats.DroppedBatches);
        Assert.Equal(0, stats.DroppedFrames);
        Assert.True(gen2Delta <= 2, $"Expected low Gen2 GC pressure (<=2), actual {gen2Delta}");
    }
}
