using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.Logging;

public sealed class AsyncLogWriterTests
{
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
}
