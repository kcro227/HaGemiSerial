using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using Xunit;

namespace HaGemiSerial.Tests.Logging;

public sealed class AsyncLogWriterTests
{
    private sealed class ClosingReadTransport : ISerialTransport
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PortName => "MOCK-CLOSE";
        public bool IsOpen { get; private set; }
        public SerialPortSettings CurrentSettings { get; private set; } = new();
        public SerialPinStates PinStates => default;
        public event EventHandler<SerialPinStates>? PinStatesChanged { add { } remove { } }
        public event EventHandler<Exception?>? Disconnected { add { } remove { } }

        public Task OpenAsync(SerialPortSettings settings, CancellationToken cancellationToken = default)
        {
            CurrentSettings = settings;
            IsOpen = true;
            return Task.CompletedTask;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            // Simulate an in-flight driver read completing with data after cancellation was requested.
            await _closed.Task;
            await Task.Delay(50, CancellationToken.None);
            "LAST\n"u8.CopyTo(buffer.Span);
            return 5;
        }

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            IsOpen = false;
            _closed.TrySetResult();
            return Task.CompletedTask;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public Task SetDtrAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetRtsAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PurgeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Disconnect_DrainsLastCompletedReadIntoLogWithoutTriggeringAutoReply()
    {
        var directory = Directory.CreateTempSubdirectory("HaGemiSerial_LogClose_");
        try
        {
            var path = Path.Combine(directory.FullName, "closing.raw");
            var transport = new ClosingReadTransport();
            await using var session = new SerialSession(() => transport, new SlabRingBuffer(16, 4096, 2));
            var callbacks = 0;
            session.FramesBatchProcessed += (_, _, _) => Interlocked.Increment(ref callbacks);
            await session.StartDiskLoggingAsync(new LogWriterOptions { DirectoryPath = directory.FullName, RawFilePath = path });
            await session.ConnectAsync(new SerialPortSettings { PortName = transport.PortName });
            await transport.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await session.DisconnectAsync();
            await session.StopDiskLoggingAsync();
            Assert.Equal(5, session.SampleStats().TotalRxBytes);
            Assert.Equal("LAST\n", await File.ReadAllTextAsync(path));
            Assert.Equal(0, callbacks);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentStarts_ReserveNormalizedNamesAndReleaseThemAfterStop()
    {
        var directory = Directory.CreateTempSubdirectory("HaGemiSerial_LogRace_");
        try
        {
            var path = Path.Combine(directory.FullName, "run.raw");
            var preserved = Path.Combine(directory.FullName, "run-conn.raw");
            await File.WriteAllTextAsync(preserved, "KEEP");
            var options = new LogWriterOptions { DirectoryPath = directory.FullName, RawFilePath = path };
            await using var left = new SerialSession(() => new MockSerialTransport(), new SlabRingBuffer(16, 4096, 2));
            await using var right = new SerialSession(() => new MockSerialTransport(), new SlabRingBuffer(16, 4096, 2));
            await Task.WhenAll(left.StartDiskLoggingAsync(options), right.StartDiskLoggingAsync(options with
            {
                RawFilePath = Path.Combine(directory.FullName, ".", "RUN.raw"),
            }));
            var paths = new[] { left.CurrentLogRawPath, right.CurrentLogRawPath };
            Assert.Contains(path, paths, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(Path.Combine(directory.FullName, "run-conn-2.raw"), paths, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(3, directory.GetFiles().Length);
            await Task.WhenAll(left.StopDiskLoggingAsync(), right.StopDiskLoggingAsync());
            Assert.Equal("KEEP", await File.ReadAllTextAsync(preserved));
            await left.StartDiskLoggingAsync(options);
            Assert.Equal(path, left.CurrentLogRawPath);
            await left.DisposeAsync();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => left.StartDiskLoggingAsync(options));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RotationDuringStop_PreservesOtherSessionAndReportsFinalPart()
    {
        var directory = Directory.CreateTempSubdirectory("HaGemiSerial_LogParts_");
        try
        {
            var path = Path.Combine(directory.FullName, "run.raw");
            var part2 = LogPathDeriver.RotatedPath(path, 2);
            var options = new LogWriterOptions { DirectoryPath = directory.FullName, RawFilePath = path, MaxFileSizeBytes = 2 };
            await using var other = new SerialSession(() => new MockSerialTransport(), new SlabRingBuffer(16, 4096, 2));
            await other.StartDiskLoggingAsync(options with { RawFilePath = part2 });
            await using var session = new SerialSession(() => new MockSerialTransport(
                new MockSerialOptions { Preset = MockThroughputPreset.LoopbackOnly, EnableLoopback = false }),
                new SlabRingBuffer(16, 4096, 2));
            await session.ConnectAsync(new SerialPortSettings { PortName = "MOCK-LB" });
            await session.StartDiskLoggingAsync(options);
            await session.SendAsync("AB"u8.ToArray());
            await session.SendAsync("CD"u8.ToArray());
            await session.StopDiskLoggingAsync();
            var final = session.GetRecordingPaths().RawPath;
            Assert.Equal(Path.Combine(directory.FullName, "run.002-MOCK-LB.raw"), final);
            Assert.True(other.SampleStats().IsLoggingToDisk);
            await other.StopDiskLoggingAsync();
            Assert.Equal("AB", await File.ReadAllTextAsync(path));
            Assert.Equal("CD", await File.ReadAllTextAsync(final));
            Assert.Empty(await File.ReadAllBytesAsync(part2));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FullQueue_ReportsRejectedChunksAndPersistsAcceptedBytes()
    {
        var directory = Directory.CreateTempSubdirectory("HaGemiSerial_LogQueue_");
        try
        {
            // Rotate on each chunk so a burst of producers can fill the bounded queue.
            await using var writer = new AsyncLogWriter(new LogWriterOptions
            {
                DirectoryPath = directory.FullName,
                ChannelCapacity = 64,
                MaxFileSizeBytes = 1,
            });
            const int attempts = 512;
            var accepted = 0;
            Parallel.For(0, attempts, _ =>
            {
                if (writer.TryEnqueue("x"u8, FrameDirection.Rx))
                    Interlocked.Increment(ref accepted);
            });
            await writer.DisposeAsync();
            Assert.InRange(accepted, 1, attempts - 1);
            Assert.Equal(attempts - accepted, writer.DroppedChunks);
            Assert.Equal(accepted, directory.EnumerateFiles().Sum(file => file.Length));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RawBinaryLog_WritesAllBytesAndRotatesBySize()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"HaGemiSerial_LogTest_{Guid.NewGuid():N}");
        try
        {
            var options = new LogWriterOptions
            {
                DirectoryPath = dir,
                FilePrefix = "stress",
                Format = LogFileFormat.RawBinary,
                StreamBufferBytes = 64 * 1024,
                FlushIntervalMs = 50,
                MaxFileSizeBytes = 2048,
            };

            var chunk = new byte[512];
            for (var i = 0; i < chunk.Length; i++)
            {
                chunk[i] = (byte)(i & 0xFF);
            }

            await using (var writer = new AsyncLogWriter(options))
            {
                for (var i = 0; i < 10; i++)
                {
                    Assert.True(writer.TryEnqueue(chunk, FrameDirection.Rx));
                }

                await writer.DisposeAsync();
                Assert.Equal(5120, writer.TotalBytesWritten);
                Assert.Equal(0, writer.DroppedChunks);
                Assert.True(writer.RotatedFileCount >= 3);
            }

            var files = Directory.GetFiles(dir, "stress_*.bin");
            Assert.True(files.Length >= 3);
            var totalOnDisk = files.Sum(f => new FileInfo(f).Length);
            Assert.Equal(5120, totalOnDisk);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MultiStreamLog_StatsCountPayloadOnceAndDisplayLines()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"HaGemiSerial_LogStats_{Guid.NewGuid():N}");
        try
        {
            var basePath = Path.Combine(dir, "rec.log");
            var (raw, text, display) = LogPathDeriver.DerivePaths(basePath, true, true, true);
            var options = new LogWriterOptions
            {
                DirectoryPath = dir,
                RawFilePath = raw,
                TextFilePath = text,
                DisplayFilePath = display,
                TextFormat = LogFileFormat.FormattedText,
                FlushIntervalMs = 50,
            };

            await using var writer = new AsyncLogWriter(options);
            Assert.True(writer.TryEnqueue("a\nb\n"u8, FrameDirection.Rx)); // 4 bytes, 2 lines
            Assert.True(writer.TryEnqueue("tail"u8, FrameDirection.Tx));   // 4 bytes, 1 line (newline appended)
            await writer.DisposeAsync();

            // Payload counted once even though three files were written.
            Assert.Equal(8, writer.PayloadBytesWritten);
            Assert.True(writer.TotalBytesWritten > writer.PayloadBytesWritten);
            Assert.Equal(3, writer.DisplayLinesWritten);
            Assert.True(writer.Elapsed > TimeSpan.Zero);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
