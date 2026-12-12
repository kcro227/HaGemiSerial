using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Checksums;
using HaGemiSerial.Protocols.Escaping;
using HaGemiSerial.Protocols.FileTransfer;
using HaGemiSerial.Protocols.Parsing;
using Xunit;
using Xunit.Abstractions;

namespace HaGemiSerial.Tests.Protocols;

[Collection("Isolated app profile")]
public sealed class ProtocolsAndHighlightingTests(ITestOutputHelper output)
{
    [Fact]
    public void Checksums_MatchStandardVectors()
    {
        var check = "123456789"u8;

        Assert.Equal((ushort)0x4B37, ChecksumCalculator.ComputeCrc16Modbus(check));
        Assert.Equal((ushort)0x29B1, ChecksumCalculator.ComputeCrc16Ccitt(check, 0xFFFF));
        Assert.Equal(0xCBF43926u, ChecksumCalculator.ComputeCrc32(check));

        foreach (var mode in ChecksumCalculator.SupportedModes)
        {
            var framed = ChecksumCalculator.AppendChecksum(check, mode);
            Assert.True(ChecksumCalculator.VerifyChecksum(framed, mode), $"Verify failed for {mode}");
        }
    }

    [Fact]
    public void PayloadCodec_ParsesHexEscapesAndAppendsChecksum()
    {
        var hex = PayloadCodec.ParseHex("0xAA, 55 01 02-FF");
        Assert.Equal([0xAA, 0x55, 0x01, 0x02, 0xFF], hex);

        var escaped = PayloadCodec.UnescapeToBytes(@"AT\r\n\x01\x7F");
        Assert.Equal([(byte)'A', (byte)'T', (byte)'\r', (byte)'\n', 0x01, 0x7F], escaped);

        var modbus = PayloadCodec.EncodeSendPayload("01 03 00 00 00 04", isHex: true, enableEscape: false, "None", "CRC16-Modbus");
        Assert.Equal(8, modbus.Length);
        Assert.True(ChecksumCalculator.VerifyChecksum(modbus, "CRC16-Modbus"));
    }

    [Fact]
    public void HighlightEngine_MatchesPriorityWholeLineAndJsonRoundTrip()
    {
        var engine = new HighlightEngine();
        var rules = HighlightEngine.CreateDefaultRules();
        engine.UpdateRules(rules);

        var spans = new List<HighlightSpan>();
        engine.EvaluateLine("[ERROR] SEQ=000012 TEMP=25.42C CRC=OK", spans, out var wholeLine);
        Assert.NotNull(wholeLine);
        Assert.Contains("ERROR", wholeLine!.Name, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(spans); // "OK" span also matched

        var json = AppConfigStore.ExportHighlightRules(rules);
        var restored = AppConfigStore.ImportHighlightRules(json);
        Assert.Equal(rules.Count, restored.Count);
        Assert.Equal(rules[0].Pattern, restored[0].Pattern);
    }

    [Fact]
    public void ProtocolParser_DecodesStructuredBinaryTelemetryAndValidatesCrc()
    {
        var def = AppSettings.CreateDefault();
        var parser = new ProtocolParserEngine();
        parser.UpdateRules(def.ProtocolRules);

        // Build AA 55 | Len(6) | Seq(42 LE) | Temp(2542 -> 25.42C LE) | Volt(3301 -> 3.301V LE) | CRC16-Modbus
        var body = new byte[9];
        body[0] = 0xAA;
        body[1] = 0x55;
        body[2] = 6;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(3, 2), 42);
        BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(5, 2), 2542);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(7, 2), 3301);
        var frame = ChecksumCalculator.AppendChecksum(body, "CRC16-Modbus");

        Assert.True(parser.TryParse(frame, out var result));
        Assert.NotNull(result);
        Assert.True(result!.ChecksumValid);
        Assert.Equal(3, result.Fields.Count);
        Assert.Equal("42", result.Fields[0].DisplayValue);
        Assert.Equal("25.420", result.Fields[1].DisplayValue);
        Assert.Equal("3.301", result.Fields[2].DisplayValue);
    }

    [Fact]
    public void AutoResponder_EvaluatesJintSandboxAndEnforcesRateLimit()
    {
        var svc = new AutoResponderService();
        svc.UpdateRules(
        [
            new AutoReplyRuleConfig
            {
                Name = "JS Echo",
                IsEnabled = true,
                MatchMode = "PlainText",
                MatchPattern = "HELLO",
                DelayMs = 0,
                UseScript = true,
                ScriptCode = "return 'REPLY:' + text.trim();",
                MaxTriggersPerSecond = 2,
            },
            new AutoReplyRuleConfig
            {
                Name = "Infinite Loop Guard",
                IsEnabled = true,
                MatchMode = "PlainText",
                MatchPattern = "LOOP",
                DelayMs = 0,
                UseScript = true,
                ScriptCode = "while(true) {}",
                MaxTriggersPerSecond = 5,
            },
        ]);

        var a1 = svc.EvaluateRxFrame("HELLO 1\r\n"u8);
        var a2 = svc.EvaluateRxFrame("HELLO 2\r\n"u8);
        var a3 = svc.EvaluateRxFrame("HELLO 3\r\n"u8); // rate limited!

        Assert.Single(a1);
        Assert.Equal("REPLY:HELLO 1", Encoding.UTF8.GetString(a1[0].Payload));
        Assert.Single(a2);
        Assert.Empty(a3);

        // Infinite JS loop must be aborted safely by Jint statement/timeout sandbox
        var loopRes = svc.EvaluateRxFrame("LOOP"u8);
        Assert.Empty(loopRes);
    }

    [Fact]
    public async Task FileTransfer_XModemYModemZModem_CompleteCleanlyOverInMemoryPair()
    {
        var sampleData = new byte[2500];
        Random.Shared.NextBytes(sampleData);

        // 1. XModem-1K
        await using (var pair = new PairedMemoryTransport())
        {
            var receiverTask = Task.Run(async () =>
            {
                // Initiate CRC mode
                await pair.PeerWriteAsync(new[] { SerialFileTransferEngine.CharC });
                var received = new MemoryStream();
                while (true)
                {
                    var hdr = await pair.PeerReadExactAsync(1);
                    if (hdr[0] == SerialFileTransferEngine.EOT)
                    {
                        await pair.PeerWriteAsync(new[] { SerialFileTransferEngine.ACK });
                        break;
                    }

                    var blockSize = hdr[0] == SerialFileTransferEngine.STX ? 1024 : 128;
                    var rest = await pair.PeerReadExactAsync(2 + blockSize + 2);
                    received.Write(rest, 2, blockSize);
                    await pair.PeerWriteAsync(new[] { SerialFileTransferEngine.ACK });
                }

                return received.ToArray();
            });

            await SerialFileTransferEngine.SendBytesAsync(pair, "firmware.bin", sampleData, FileTransferProtocol.XModem1K);
            var rxBytes = await receiverTask;
            Assert.True(rxBytes.AsSpan(0, sampleData.Length).SequenceEqual(sampleData));
        }

        // 2. ZModem
        await using (var pair = new PairedMemoryTransport())
        {
            var receiverTask = Task.Run(async () =>
            {
                // Read ZRQINIT -> reply ZRINIT
                _ = await pair.PeerReadUntilAsync((byte)'\n');
                await pair.PeerWriteAsync(SerialFileTransferEngine.BuildZHexHeader(SerialFileTransferEngine.ZRINIT, 0));
                // Read ZFILE + subpacket -> reply ZRPOS(0)
                await Task.Delay(30);
                await pair.PeerDrainAvailableAsync();
                await pair.PeerWriteAsync(SerialFileTransferEngine.BuildZHexHeader(SerialFileTransferEngine.ZRPOS, 0));
                // Wait for ZDATA + ZEOF -> reply ZRINIT
                await Task.Delay(50);
                await pair.PeerDrainAvailableAsync();
                await pair.PeerWriteAsync(SerialFileTransferEngine.BuildZHexHeader(SerialFileTransferEngine.ZRINIT, 0));
                // Wait for ZFIN -> reply ZFIN
                await Task.Delay(30);
                await pair.PeerDrainAvailableAsync();
                await pair.PeerWriteAsync(SerialFileTransferEngine.BuildZHexHeader(SerialFileTransferEngine.ZFIN, 0));
            });

            await SerialFileTransferEngine.SendBytesAsync(pair, "image.bin", sampleData, FileTransferProtocol.ZModem);
            await receiverTask;
        }
    }

    [Fact]
    public async Task Phase5_Combined10MBps_With10HighlightRulesAndDiskLogging_PassesHardLimits()
    {
        var logDir = Path.Combine(Path.GetTempPath(), $"HaGemiSerial_Phase5_{Guid.NewGuid():N}");
        try
        {
            var ring = new SlabRingBuffer(entryCapacity: 250_000, slabSizeBytes: 1024 * 1024, slabCount: 32);
            var mockOptions = new MockSerialOptions
            {
                PortName = "MOCK_P5",
                Preset = MockThroughputPreset.Extreme10MBps,
                ChunkSizeBytes = 32 * 1024,
                UseAsciiTelemetryLines = true,
            };

            var hl = new HighlightEngine();
            var rules = HighlightEngine.CreateDefaultRules().ToList();
            for (var i = 0; i < 6; i++)
            {
                rules.Add(new HighlightRule
                {
                    Name = $"ExtraRule{i}",
                    Pattern = i % 2 == 0 ? @"TEMP=\d+\.\d+C" : "VOLT=3.301V",
                    MatchMode = i % 2 == 0 ? HighlightMatchMode.Regex : HighlightMatchMode.PlainText,
                    Priority = 10 + i,
                });
            }

            hl.UpdateRules(rules);
            Assert.Equal(10, hl.ActiveRuleCount);

            await using var session = new SerialSession(
                () => new MockSerialTransport(mockOptions),
                ring,
                new FramingOptions { Mode = FramingMode.NewLine },
                batchChannelCapacity: 1024);

            session.StartDiskLogging(new LogWriterOptions
            {
                DirectoryPath = logDir,
                FilePrefix = "phase5",
                Format = LogFileFormat.RawBinary,
                StreamBufferBytes = 256 * 1024,
                FlushIntervalMs = 250,
                MaxFileSizeBytes = 50L * 1024 * 1024,
            });

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            var gen2Before = GC.CollectionCount(2);

            var sw = Stopwatch.StartNew();
            await session.ConnectAsync(new SerialPortSettings { PortName = "MOCK_P5", AutoReconnect = false });

            var copyBuf = new byte[512];
            var spans = new List<HighlightSpan>(32);
            var frameEvalTimesMs = new List<double>();
            while (sw.ElapsedMilliseconds < 2000)
            {
                var frameSw = Stopwatch.StartNew();
                var rbStats = ring.GetStats();
                var startRow = Math.Max(0, rbStats.Count - 50);
                for (var r = startRow; r < rbStats.Count; r++)
                {
                    if (ring.TryCopyFrame(r, copyBuf, out _, out var len))
                    {
                        var text = Encoding.UTF8.GetString(copyBuf, 0, len);
                        hl.EvaluateLine(text, spans, out _);
                    }
                }

                frameSw.Stop();
                frameEvalTimesMs.Add(frameSw.Elapsed.TotalMilliseconds);
                await Task.Delay(16);
            }

            await session.DisconnectAsync();
            sw.Stop();
            var stats = session.SampleStats();
            await session.StopDiskLoggingAsync();

            var gen2Delta = GC.CollectionCount(2) - gen2Before;
            var mbps = stats.TotalRxBytes / (1024.0 * 1024.0) / sw.Elapsed.TotalSeconds;
            var avgFrameMs = frameEvalTimesMs.Average();

            output.WriteLine(
                $"[Phase 5 Combined 10MB/s + 10 HL Rules + DiskLog] Throughput={mbps:F2} MB/s, RxFrames={stats.TotalRxFrames:N0}, " +
                $"Dropped={stats.DroppedFrames}, AvgVisible50RowEval={avgFrameMs:F3} ms/frame, Gen2GC={gen2Delta}");

            Assert.True(mbps >= 8.5, $"Expected >= 8.5 MB/s, actual {mbps:F2} MB/s");
            Assert.Equal(0, stats.DroppedFrames);
            Assert.True(avgFrameMs < 3.0, $"Expected <3ms per 50-row viewport highlight pass, actual {avgFrameMs:F3}ms");
            Assert.True(gen2Delta <= 2, $"Expected <=2 Gen2 GC, actual {gen2Delta}");
        }
        finally
        {
            if (Directory.Exists(logDir))
            {
                Directory.Delete(logDir, recursive: true);
            }
        }
    }

    private sealed class PairedMemoryTransport : ISerialTransport
    {
        private readonly Channel<byte> _txToPeer = Channel.CreateUnbounded<byte>();
        private readonly Channel<byte> _peerToRx = Channel.CreateUnbounded<byte>();

        public string PortName => "MEM_PAIR";
        public bool IsOpen => true;
        public SerialPortSettings CurrentSettings => new();
        public SerialPinStates PinStates => default;
        public event EventHandler<SerialPinStates>? PinStatesChanged { add { } remove { } }
        public event EventHandler<Exception?>? Disconnected { add { } remove { } }

        public Task OpenAsync(SerialPortSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetDtrAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetRtsAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PurgeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var first = await _peerToRx.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            buffer.Span[0] = first;
            var count = 1;
            while (count < buffer.Length && _peerToRx.Reader.TryRead(out var b))
            {
                buffer.Span[count++] = b;
            }

            return count;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var span = buffer.Span;
            for (var i = 0; i < span.Length; i++)
            {
                _txToPeer.Writer.TryWrite(span[i]);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask PeerWriteAsync(ReadOnlyMemory<byte> data)
        {
            var span = data.Span;
            for (var i = 0; i < span.Length; i++)
            {
                _peerToRx.Writer.TryWrite(span[i]);
            }

            return ValueTask.CompletedTask;
        }

        public async Task<byte[]> PeerReadExactAsync(int count)
        {
            var res = new byte[count];
            for (var i = 0; i < count; i++)
            {
                res[i] = await _txToPeer.Reader.ReadAsync().ConfigureAwait(false);
            }

            return res;
        }

        public async Task<byte[]> PeerReadUntilAsync(byte sentinel)
        {
            var list = new List<byte>();
            while (true)
            {
                var b = await _txToPeer.Reader.ReadAsync().ConfigureAwait(false);
                list.Add(b);
                if (b == sentinel)
                {
                    return [.. list];
                }
            }
        }

        public Task PeerDrainAvailableAsync()
        {
            while (_txToPeer.Reader.TryRead(out _))
            {
            }

            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _txToPeer.Writer.TryComplete();
            _peerToRx.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
