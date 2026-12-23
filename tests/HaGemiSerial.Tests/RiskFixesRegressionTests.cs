using System.Text;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Core.Terminal;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Escaping;
using HaGemiSerial.Protocols.Parsing;
using Xunit;

namespace HaGemiSerial.Tests;

public sealed class RiskFixesRegressionTests
{
    [Fact]
    public void Vt100ScreenBuffer_HugeCsiNumbers_AndSplitUtf8_NeverThrow()
    {
        var vt = new Vt100ScreenBuffer(80, 24);
        vt.FeedText("\x1b[38;5;3000000000m\x1b[2147483647B\x1b[2147483647C\r\nOK");

        // Split 3-byte UTF-8 character '中' (E4 B8 AD) across two Feed() calls
        var utf8 = Encoding.UTF8.GetBytes("中");
        vt.Feed(utf8.AsSpan(0, 1));
        vt.Feed(utf8.AsSpan(1, 2));

        var exported = vt.ExportPlainText();
        Assert.Contains("OK", exported);
        Assert.Contains("中", exported);
    }

    [Fact]
    public void Vt100ScreenBuffer_CircularScrollback_CapsAtMaxLines()
    {
        var vt = new Vt100ScreenBuffer(40, 10);
        var sb = new StringBuilder();
        for (var i = 0; i < Vt100ScreenBuffer.MaxScrollbackLines + 50; i++)
        {
            sb.Append('L').Append(i).Append("\r\n");
        }

        vt.FeedText(sb.ToString());
        Assert.True(vt.GetTotalLineCount() <= Vt100ScreenBuffer.MaxScrollbackLines + 10);
        var tail = vt.ExportPlainText(5);
        Assert.Contains($"L{Vt100ScreenBuffer.MaxScrollbackLines + 49}", tail);
    }

    [Fact]
    public void StreamFramer_HeaderLongerThanMaxFrame_DoesNotCrash()
    {
        var framer = new StreamFramer(new FramingOptions
        {
            Mode = FramingMode.Delimiter,
            HeaderBytes = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE],
            FooterBytes = [0x0D, 0x0A],
            MaxFrameLength = 3,
        });

        var emitted = 0;
        framer.Feed([0x01, 0x02, 0x03, 0x04, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0x0D, 0x0A], 100, (_, _) => emitted++);
        Assert.Equal(1, emitted);
    }

    [Fact]
    public void AppConfigStore_ImportSettingsJson_SanitizesNullsUncAndScripts()
    {
        const string hostileJson = """
        {
          "backgroundImagePath": "\\\\attacker\\share\\leak.png",
          "ringBufferCapacity": 999999999,
          "terminalFontSize": 999,
          "quickCommands": null,
          "highlightRules": [null],
          "autoReplyRules": [
            {
              "name": "EvilJS",
              "isEnabled": true,
              "useScript": true,
              "matchPattern": "PING",
              "scriptCode": "return 'PWN';"
            }
          ]
        }
        """;

        var sanitized = AppConfigStore.ImportSettingsJson(hostileJson);
        Assert.Equal(string.Empty, sanitized.BackgroundImagePath);
        Assert.InRange(sanitized.RingBufferCapacity, 10_000, 2_000_000);
        Assert.InRange(sanitized.TerminalFontSize, 9.0, 36.0);
        Assert.NotNull(sanitized.QuickCommands);
        Assert.Empty(sanitized.HighlightRules);
        Assert.Single(sanitized.AutoReplyRules);
        Assert.False(sanitized.AutoReplyRules[0].IsEnabled);
    }

    [Fact]
    public void ProtocolParserEngine_SignedOverflowFieldLength_DoesNotThrow()
    {
        var engine = new ProtocolParserEngine();
        engine.UpdateRules(
        [
            new ProtocolRuleConfig
            {
                Name = "OverflowTest",
                IsEnabled = true,
                HeaderHex = "AA 55",
                MinFrameLength = 4,
                ChecksumMode = "None",
                Fields =
                [
                    new ProtocolFieldConfig { Name = "Bad", ByteOffset = 2, DataType = "ascii", Length = int.MaxValue },
                ],
            },
        ]);

        var ok = engine.TryParse([0xAA, 0x55, 0x41, 0x42], out var parsed);
        Assert.True(ok);
        Assert.NotNull(parsed);
        Assert.Empty(parsed!.Fields);
    }

    [Fact]
    public void AutoResponderService_TrailingSingleLineCommentInScript_Succeeds()
    {
        var svc = new AutoResponderService();
        svc.UpdateRules(
        [
            new AutoReplyRuleConfig
            {
                Name = "CommentScript",
                IsEnabled = true,
                MatchMode = "PlainText",
                MatchPattern = "PING",
                UseScript = true,
                ScriptCode = "return 'PONG'; // trailing comment",
                MaxTriggersPerSecond = 10,
            },
        ]);

        var actions = svc.EvaluateRxFrame("PING"u8);
        Assert.Single(actions);
        Assert.Equal("PONG", Encoding.UTF8.GetString(actions[0].Payload));
    }

    [Fact]
    public void PayloadCodec_UnescapeToBytes_PreservesUtf16SurrogatePairs()
    {
        var bytes = PayloadCodec.UnescapeToBytes("Hi 😀\\r\\n");
        Assert.Equal("Hi 😀\r\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void PlotDataBuffer_NaNAndInfinity_DoNotConsumeChannels()
    {
        var buf = new PlotDataBuffer();
        var count = buf.FeedTextLine("bad:NaN inf:Infinity ok:12.5");
        Assert.Equal(1, count);
        Assert.Equal(1, buf.ChannelCount);
    }

    [Fact]
    public async Task MockSerialTransport_SingleByteReads_PreserveRemainderBytes()
    {
        await using var mock = new MockSerialTransport(new MockSerialOptions
        {
            Preset = MockThroughputPreset.LoopbackOnly,
            EnableLoopback = true,
        });
        await mock.OpenAsync(new SerialPortSettings { PortName = "MOCK-LB" });
        await mock.WriteAsync("ABC"u8.ToArray());

        var b = new byte[1];
        Assert.Equal(1, await mock.ReadAsync(b));
        Assert.Equal((byte)'A', b[0]);
        Assert.Equal(1, await mock.ReadAsync(b));
        Assert.Equal((byte)'B', b[0]);
        Assert.Equal(1, await mock.ReadAsync(b));
        Assert.Equal((byte)'C', b[0]);
    }

    [Fact]
    public async Task SerialSession_FullRxQueue_CountsRejectedBatchesAndFrames()
    {
        const int capacity = 32;
        const int excess = 4;
        await using var session = new SerialSession(
            () => new MockSerialTransport(new MockSerialOptions { Preset = MockThroughputPreset.LoopbackOnly }),
            framingOptions: new FramingOptions { Mode = FramingMode.FixedLength, FixedLengthBytes = 1 },
            batchChannelCapacity: capacity);
        var consumerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resumeConsumer = new ManualResetEventSlim();
        session.FramesBatchProcessed += (_, _, _) =>
        {
            consumerStarted.TrySetResult();
            resumeConsumer.Wait();
        };

        await session.ConnectAsync(new SerialPortSettings { PortName = "MOCK-LB" });
        byte[] batch = [1, 2];
        try
        {
            await session.SendAsync(batch);
            await consumerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < capacity + excess; i++)
                await session.SendAsync(batch);

            // Stop and join the reader after it has read the last loopback write.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (session.SampleStats().TotalRxBytes < (1 + capacity + excess) * batch.Length)
                await Task.Delay(5, timeout.Token);
            await session.RunExclusiveTransportAsync((_, _) => Task.CompletedTask, timeout.Token);
            var stats = session.SampleStats();
            Assert.Equal(excess, stats.DroppedBatches);
            Assert.Equal(excess * batch.Length, stats.DroppedFrames);
        }
        finally
        {
            resumeConsumer.Set();
            await session.DisconnectAsync();
        }
        Assert.Equal((1 + capacity) * batch.Length, session.SampleStats().TotalRxFrames);
    }

    [Fact]
    public async Task SerialSession_RunExclusiveTransportAsync_PausesAndResumesReadLoop()
    {
        await using var session = new SerialSession(() => new MockSerialTransport(new MockSerialOptions
        {
            Preset = MockThroughputPreset.LoopbackOnly,
            EnableLoopback = true,
        }));

        await session.ConnectAsync(new SerialPortSettings { PortName = "MOCK-LB" });
        var exclusiveByte = await session.RunExclusiveTransportAsync(async (transport, ct) =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync(new byte[] { 0xFF }, ct).AsTask());
            await transport.WriteAsync(new byte[] { 0x43 }, ct);
            var buf = new byte[1];
            var n = await transport.ReadAsync(buf, ct);
            return n == 1 ? buf[0] : (byte)0;
        });

        Assert.Equal((byte)0x43, exclusiveByte);
        await session.SendAsync(new byte[] { 0x42 });
        Assert.Equal(1, session.SampleStats().TotalTxBytes);
        Assert.True(session.IsConnected);
    }
}
