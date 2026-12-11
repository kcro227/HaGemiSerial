using System.Text;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.Buffers;

public sealed class SlabRingBufferTests
{
    [Fact]
    public void AppendAndRead_PreservesPayloadDirectionAndTimestamp()
    {
        var ring = new SlabRingBuffer(entryCapacity: 64, slabSizeBytes: 4096, slabCount: 4);
        var payload = Encoding.UTF8.GetBytes("HELLO_HAGEMI\r\n");

        var seq = ring.Append(payload, FrameDirection.Rx, 123456789L);
        Assert.Equal(0, seq);

        var dest = new byte[64];
        Assert.True(ring.TryCopyFrame(0, dest, out var rec, out var copied));
        Assert.Equal(payload.Length, copied);
        Assert.Equal(FrameDirection.Rx, rec.Direction);
        Assert.Equal(123456789L, rec.TimestampTicks);
        Assert.Equal("HELLO_HAGEMI\r\n", Encoding.UTF8.GetString(dest, 0, copied));
    }

    [Fact]
    public void EntryWrapAround_EvictsOldestEntriesCleanly()
    {
        var ring = new SlabRingBuffer(entryCapacity: 32, slabSizeBytes: 8192, slabCount: 4);
        for (var i = 0; i < 100; i++)
        {
            var data = Encoding.ASCII.GetBytes($"LINE-{i:D4}\n");
            ring.Append(data, FrameDirection.Rx, i);
        }

        var stats = ring.GetStats();
        Assert.Equal(32, stats.Count);
        Assert.Equal(68, stats.FirstSequenceId);
        Assert.Equal(99, stats.LastSequenceId);

        var buf = new byte[32];
        Assert.True(ring.TryCopyFrame(0, buf, out var oldest, out var oldestLen));
        Assert.Equal(68, oldest.SequenceId);
        Assert.Equal("LINE-0068\n", Encoding.ASCII.GetString(buf, 0, oldestLen));

        Assert.True(ring.TryCopyFrame(31, buf, out var newest, out var newestLen));
        Assert.Equal(99, newest.SequenceId);
        Assert.Equal("LINE-0099\n", Encoding.ASCII.GetString(buf, 0, newestLen));
    }

    [Fact]
    public void ByteSlabWrapAround_EvictsOverwrittenSlabsWithoutCorruption()
    {
        // Small byte slabs (4KB * 2 = 8KB total) while entry capacity is huge (1000)
        var ring = new SlabRingBuffer(entryCapacity: 1000, slabSizeBytes: 4096, slabCount: 2);
        var payload = new byte[512];

        for (var i = 0; i < 40; i++)
        {
            Array.Fill(payload, (byte)(i & 0xFF));
            ring.Append(payload, FrameDirection.Rx, i);
        }

        var stats = ring.GetStats();
        Assert.True(stats.Count > 0 && stats.Count <= 16);

        var readBuf = new byte[512];
        for (var idx = 0; idx < stats.Count; idx++)
        {
            Assert.True(ring.TryCopyFrame(idx, readBuf, out var rec, out var len));
            Assert.Equal(512, len);
            var expectedByte = (byte)(rec.SequenceId & 0xFF);
            Assert.All(readBuf, b => Assert.Equal(expectedByte, b));
        }
    }

    [Fact]
    public void Clear_ResetsCountAndIncrementsVersion()
    {
        var ring = new SlabRingBuffer(entryCapacity: 64, slabSizeBytes: 4096, slabCount: 2);
        ring.Append("abc"u8, FrameDirection.Tx, 1);
        var v1 = ring.Version;
        ring.Clear();

        Assert.Equal(0, ring.GetStats().Count);
        Assert.True(ring.Version > v1);
    }
}
