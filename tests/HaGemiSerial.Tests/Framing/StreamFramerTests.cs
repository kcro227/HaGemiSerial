using System.Diagnostics;
using System.Text;
using HaGemiSerial.Core.Framing;
using Xunit;

namespace HaGemiSerial.Tests.Framing;

public sealed class StreamFramerTests
{
    [Fact]
    public void NewLineMode_HandlesSplitAndMergedChunks()
    {
        var framer = new StreamFramer(new FramingOptions { Mode = FramingMode.NewLine });
        var emitted = new List<string>();

        framer.Feed("hel"u8, 1, (f, _) => emitted.Add(Encoding.ASCII.GetString(f)));
        Assert.Empty(emitted);

        framer.Feed("lo\nworld\r\npar"u8, 2, (f, _) => emitted.Add(Encoding.ASCII.GetString(f)));
        Assert.Equal(["hello\n", "world\r\n"], emitted);

        framer.Feed("tial\n"u8, 3, (f, _) => emitted.Add(Encoding.ASCII.GetString(f)));
        Assert.Equal(["hello\n", "world\r\n", "partial\n"], emitted);
    }

    [Fact]
    public void FixedLengthMode_SplitsExactPacketSizes()
    {
        var framer = new StreamFramer(new FramingOptions { Mode = FramingMode.FixedLength, FixedLengthBytes = 4 });
        var frames = new List<byte[]>();

        framer.Feed([1, 2, 3, 4, 5, 6], 1, (f, _) => frames.Add(f.ToArray()));
        Assert.Single(frames);
        Assert.Equal([1, 2, 3, 4], frames[0]);

        framer.Feed([7, 8, 9, 10, 11, 12], 2, (f, _) => frames.Add(f.ToArray()));
        Assert.Equal(3, frames.Count);
        Assert.Equal([5, 6, 7, 8], frames[1]);
        Assert.Equal([9, 10, 11, 12], frames[2]);
    }

    [Fact]
    public void DelimiterMode_IgnoresLeadingNoiseAndExtractsFramedPacket()
    {
        var framer = new StreamFramer(new FramingOptions
        {
            Mode = FramingMode.Delimiter,
            HeaderBytes = [0xAA, 0x55],
            FooterBytes = [0x0D, 0x0A],
        });

        var frames = new List<byte[]>();
        // Leading garbage 0x99, 0x88, then split header+body+footer
        framer.Feed([0x99, 0x88, 0xAA], 1, (f, _) => frames.Add(f.ToArray()));
        framer.Feed([0x55, 0x01, 0x02, 0x0D], 2, (f, _) => frames.Add(f.ToArray()));
        framer.Feed([0x0A, 0xAA, 0x55, 0x03, 0x0D, 0x0A], 3, (f, _) => frames.Add(f.ToArray()));

        Assert.Equal(2, frames.Count);
        Assert.Equal([0xAA, 0x55, 0x01, 0x02, 0x0D, 0x0A], frames[0]);
        Assert.Equal([0xAA, 0x55, 0x03, 0x0D, 0x0A], frames[1]);
    }

    [Fact]
    public void TimeoutMode_FlushesAfterElapsedInterval()
    {
        var framer = new StreamFramer(new FramingOptions { Mode = FramingMode.Timeout, TimeoutMs = 20 });
        var frames = new List<byte[]>();

        var t0 = Stopwatch.GetTimestamp();
        framer.Feed([0x10, 0x20], t0, (f, _) => frames.Add(f.ToArray()));
        Assert.Empty(frames);

        var t1 = t0 + (long)(0.005 * Stopwatch.Frequency);
        framer.FlushIfTimedOut(t1, (f, _) => frames.Add(f.ToArray()));
        Assert.Empty(frames);

        var t2 = t0 + (long)(0.030 * Stopwatch.Frequency);
        framer.FlushIfTimedOut(t2, (f, _) => frames.Add(f.ToArray()));
        Assert.Single(frames);
        Assert.Equal([0x10, 0x20], frames[0]);
    }
}
