using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.Logging;

public sealed class AsyncLogWriterTests
{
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
