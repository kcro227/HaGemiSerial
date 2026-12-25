using System.Text;
using Avalonia;
using Avalonia.Media;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Routing;
using HaGemiSerial.Core.Terminal;
using HaGemiSerial.Protocols;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Protocols.Checksums;
using HaGemiSerial.Protocols.Escaping;
using HaGemiSerial.Protocols.Parsing;
using HaGemiSerial.Tests.App;
using Xunit;

namespace HaGemiSerial.Tests;

[Collection("Isolated app profile")]
public sealed class AuditFixesRegressionTests
{
    private sealed class FakeNoneChecksum : IChecksumAlgorithm
    {
        public string Name => "None";
        public int OutputLength => 1;
        public void Compute(ReadOnlySpan<byte> input, Span<byte> destination) => destination[0] = 0;
    }

    [Fact]
    public void AppConfigStore_DuplicateCasePortAliases_AndWorkspaceDock_SanitizeCleanly()
    {
        const string json = """
        {
          "floatingTabDock": 999,
          "portAliases": {
            "com3": "OldSensor",
            "COM3": "PrimarySensor"
          },
          "workspace": {
            "floatingTabDock": 999
          }
        }
        """;

        var sanitized = AppConfigStore.ImportSettingsJson(json);
        Assert.Single(sanitized.PortAliases);
        Assert.Equal("PrimarySensor", sanitized.PortAliases["COM3"]);
        Assert.Equal(FloatingTabDockPosition.TopRight, sanitized.FloatingTabDock);
        Assert.Null(sanitized.Workspace?.FloatingTabDock);
    }

    [Fact]
    public void StreamFramer_DelimiterHeaderEqualsMaxFrameLength_NoFooter_EmitsCleanly()
    {
        var framer = new StreamFramer(new FramingOptions
        {
            Mode = FramingMode.Delimiter,
            HeaderBytes = [0xAA, 0x55],
            FooterBytes = [],
            MaxFrameLength = 2,
        });

        var frames = new List<byte[]>();
        framer.Feed([0x01, 0xAA, 0x55, 0xAA, 0x55], 100, (span, _) => frames.Add(span.ToArray()));

        Assert.NotEmpty(frames);
        Assert.All(frames, f => Assert.Equal(new byte[] { 0xAA, 0x55 }, f));
    }

    [Fact]
    public async Task AsyncLogWriter_SharedDisplayPathCollision_PreservesDisplayTxtCompoundExtension()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"hg-log-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var baseDisplay = Path.Combine(dir, "session.display.txt");
            await using var w1 = new AsyncLogWriter(new LogWriterOptions
            {
                DirectoryPath = dir,
                FilePrefix = "COM3",
                DisplayFilePath = baseDisplay,
            });
            for (var i = 0; i < 50 && string.IsNullOrEmpty(w1.CurrentDisplayPath); i++)
            {
                await Task.Delay(10);
            }

            await using var w2 = new AsyncLogWriter(new LogWriterOptions
            {
                DirectoryPath = dir,
                FilePrefix = "COM4",
                DisplayFilePath = baseDisplay,
            });
            for (var i = 0; i < 50 && string.IsNullOrEmpty(w2.CurrentDisplayPath); i++)
            {
                await Task.Delay(10);
            }

            Assert.Equal(baseDisplay, w1.CurrentDisplayPath);
            Assert.NotNull(w2.CurrentDisplayPath);
            Assert.EndsWith("session-conn.display.txt", w2.CurrentDisplayPath, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Vt100ScreenBuffer_TrueColor_Xterm256_AndMalformedCsi_WorkCorrectly()
    {
        var vt = new Vt100ScreenBuffer(80, 10);
        vt.FeedText("\x1b[38;2;255;128;64mA\x1b[38;5;196mB\x1b[0m");

        var rows = new List<TerminalCell[]>();
        vt.SnapshotViewport(0, 1, rows, out _, out _, out _);
        Assert.Single(rows);
        Assert.Equal('A', rows[0][0].Glyph);
        Assert.Equal("#FF8040", rows[0][0].ForegroundHex);
        Assert.Equal('B', rows[0][1].Glyph);
        Assert.Equal(AnsiParser.Color256ToHex(196), rows[0][1].ForegroundHex);

        // Malformed CSI interrupted by CR/LF must not swallow the following text
        vt.FeedText("\x1b[31\r\nHello");
        var exported = vt.ExportPlainText();
        Assert.Contains("Hello", exported);
    }

    [Fact]
    public void ChannelRuleRouter_VersionCheckedCache_RejectsStaleRuleWrite()
    {
        var router = new ChannelRuleRouter();
        router.UpdatePanes(
        [
            new ChannelPaneConfig
            {
                Rules = [new ChannelRouteRule { Pattern = "ERR" }],
            },
        ]);

        var token = new object();
        var maskV1 = router.EvaluatePaneMask("ERR: boot", out var ver1);
        Assert.Equal(1UL, maskV1);

        // Rules mutate before the old scan stores its result
        router.UpdatePanes(
        [
            new ChannelPaneConfig
            {
                Rules = [new ChannelRouteRule { Pattern = "WARN" }],
            },
        ]);

        router.StoreCachedRoute(token, 0, 42, false, true, "utf8", (byte)FrameDirection.Rx, maskV1, ver1);
        var hit = router.TryGetCachedRoute(token, 0, 42, false, true, "utf8", out _, out _);
        Assert.False(hit);
    }

    [Fact]
    public void SelectionInspector_PlainAsciiNumbersAndHexLikeWords_NotMisclassifiedAsHexBytes()
    {
        var numericSummary = SelectionInspector.Inspect("2026", isHexDisplay: false, Encoding.UTF8);
        Assert.NotNull(numericSummary);
        Assert.Contains("4 B", numericSummary);
        Assert.Contains("32 30 32 36", numericSummary);

        var hexModeSummary = SelectionInspector.Inspect("AA 55", isHexDisplay: true, Encoding.UTF8);
        Assert.NotNull(hexModeSummary);
        Assert.Contains("2 B", hexModeSummary);
        Assert.Contains("AA 55", hexModeSummary);
    }

    [Fact]
    public void PayloadCodec_ColonHexValidation_AndStrictPrefixParsing()
    {
        Assert.True(PayloadCodec.TryValidateHexTokens("AA:55:01", out var badIndex, out var badToken));
        Assert.Equal(0, badIndex);
        Assert.Equal(string.Empty, badToken);
        Assert.Equal(new byte[] { 0xAA, 0x55, 0x01 }, PayloadCodec.ParseHex("AA:55:01"));

        Assert.False(PayloadCodec.TryValidateHexTokens("0x", out badIndex, out badToken));
        Assert.Equal(1, badIndex);
        Assert.Equal("0x", badToken);
        Assert.Throws<FormatException>(() => PayloadCodec.ParseHex("0x"));
    }

    [Fact]
    public void ChecksumCalculator_RejectsReservedNone_AndTableCrcsMatchStandardVectors()
    {
        Assert.Throws<ArgumentException>(() => ChecksumCalculator.Register(new FakeNoneChecksum()));

        var testVec = "123456789"u8;
        Assert.Equal((ushort)0x4B37, ChecksumCalculator.ComputeCrc16Modbus(testVec));
        Assert.Equal((ushort)0x29B1, ChecksumCalculator.ComputeCrc16Ccitt(testVec));
        Assert.Equal(0xCBF43926u, ChecksumCalculator.ComputeCrc32(testVec));
    }

    [Fact]
    public void ProtocolParserEngine_NonFiniteScale_FallsBackSafely_AndPopulatesNumericValue()
    {
        var engine = new ProtocolParserEngine();
        engine.UpdateRules(
        [
            new ProtocolRuleConfig
            {
                Name = "Sensor",
                IsEnabled = true,
                HeaderHex = "AA 55",
                MinFrameLength = 4,
                ChecksumMode = "None",
                Fields =
                [
                    new ProtocolFieldConfig { Name = "Temp", ByteOffset = 2, DataType = "uint16", BigEndian = false, Length = 2, Scale = double.NaN },
                ],
            },
        ]);

        Assert.True(engine.TryParse([0xAA, 0x55, 0x34, 0x12], out var frame));
        Assert.NotNull(frame);
        var field = Assert.Single(frame!.Fields);
        Assert.Equal(0x1234, field.NumericValue);
    }

    [Fact]
    public void AutoResponderService_NullJsReturn_DoesNotConsumeRateLimit()
    {
        var svc = new AutoResponderService();
        svc.UpdateRules(
        [
            new AutoReplyRuleConfig
            {
                Name = "Conditional",
                IsEnabled = true,
                MatchMode = "PlainText",
                MatchPattern = "CMD",
                UseScript = true,
                ScriptCode = "if (text.indexOf('OK') >= 0) return 'ACK'; return null;",
                MaxTriggersPerSecond = 1,
            },
        ]);

        var firstActions = svc.EvaluateRxFrame("CMD_IGNORE"u8);
        foreach (var act in firstActions)
        {
            Assert.Null(act.ResolvePayload());
        }
        Assert.Equal(0, svc.TotalTriggered);

        var secondActions = svc.EvaluateRxFrame("CMD_OK"u8);
        var reply = Assert.Single(secondActions).ResolvePayload();
        Assert.NotNull(reply);
        Assert.Equal("ACK", Encoding.UTF8.GetString(reply!));
        Assert.Equal(1, svc.TotalTriggered);
    }

    [Fact]
    public void TerminalSearchEngine_SearchRingBufferSequences_HandlesFramesOver8Kb_AndRowFilter()
    {
        var rb = new SlabRingBuffer(64);
        var longPayload = Encoding.UTF8.GetBytes(new string('x', 12_000) + "NEEDLE_AT_END\n");
        rb.Append(longPayload, FrameDirection.Rx, 100);
        rb.Append("HIDDEN_NEEDLE_AT_END\n"u8, FrameDirection.Tx, 200);

        var stats = rb.GetStats();
        var hits = TerminalSearchEngine.SearchRingBufferSequences(
            rb,
            "NEEDLE_AT_END",
            isHexMode: false,
            stripAnsi: true,
            Encoding.UTF8,
            stats.FirstSequenceId,
            stats.Count,
            maxScanRows: 1000,
            span => PayloadCodec.ToSpacedHex(span),
            rowFilter: (rec, _) => rec.Direction != FrameDirection.Tx);

        var hitSeq = Assert.Single(hits);
        Assert.Equal(stats.FirstSequenceId, hitSeq);
    }

    [Fact]
    public void HighlightEngine_EmptyLine_HonorsFilterRules()
    {
        var engine = new HighlightEngine();
        engine.UpdateRules(
        [
            new HighlightRule
            {
                Pattern = "^$",
                Kind = HighlightRuleKind.Filter,
                MatchMode = HighlightMatchMode.Regex,
                IsEnabled = true,
            },
        ]);

        var spans = new List<HighlightSpan>();
        engine.EvaluateLine(string.Empty, spans, out _, out var filteredOut);
        Assert.True(filteredOut);
    }

    [Fact]
    public void PlotDataBuffer_ExportCsv_ExportsCleanlyOutsideLock()
    {
        var buf = new PlotDataBuffer();
        Assert.Equal(2, buf.FeedTextLine("V=3.30 I=0.15"));
        Assert.Equal(2, buf.FeedTextLine("V=3.31 I=0.16"));

        var csv = buf.ExportCsv();
        Assert.Contains("V", csv);
        Assert.Contains("I", csv);
        Assert.Contains("3.31", csv);
        Assert.Contains("0.16", csv);
    }

    [Fact]
    public void WaveformDocumentViewModel_ClearPlotter_ResetsHiddenChannelNames()
    {
        var wf = new WaveformDocumentViewModel(1, new PlotExtractorConfig(), () => { }, _ => { }, _ => "All");
        wf.PlotData.FeedTextLine("V=3.3 I=0.2");
        wf.ToggleChannelVisibility("V");
        Assert.True(wf.HasAnyHiddenChannel);
        Assert.NotEqual(0u, wf.HiddenChannelMask);

        wf.ClearPlotter();
        Assert.False(wf.HasAnyHiddenChannel);
        Assert.Equal(0u, wf.HiddenChannelMask);

        // Re-feeding "V" after clear must start visible again
        wf.PlotData.FeedTextLine("V=5.0");
        wf.RefreshStatsTick();
        Assert.False(wf.HasAnyHiddenChannel);
        Assert.Equal(0u, wf.HiddenChannelMask);
    }

    [Fact]
    public Task ThemeService_DarkAndLightThemes_PopulateDistinctSemanticTokens() =>
        HeadlessTest.RunAsync(() =>
        {
            var darkSettings = new AppSettings { ThemePreset = "Signal Dark", IsDarkTheme = true };
            ThemeService.ApplyTheme(darkSettings);

            var res = Application.Current!.Resources;
            var darkSuccess = Assert.IsType<SolidColorBrush>(res["Brush.Success"]).Color;
            var darkWarning = Assert.IsType<SolidColorBrush>(res["Brush.Warning"]).Color;
            var darkFailure = Assert.IsType<SolidColorBrush>(res["Brush.Failure"]).Color;
            Assert.IsType<BoxShadows>(res["Shadow.Popover"]);
            Assert.IsType<BoxShadows>(res["Shadow.Floating"]);

            var lightSettings = new AppSettings { ThemePreset = "Signal Light", IsDarkTheme = false };
            ThemeService.ApplyTheme(lightSettings);

            var lightSuccess = Assert.IsType<SolidColorBrush>(res["Brush.Success"]).Color;
            var lightWarning = Assert.IsType<SolidColorBrush>(res["Brush.Warning"]).Color;
            var lightFailure = Assert.IsType<SolidColorBrush>(res["Brush.Failure"]).Color;

            Assert.NotEqual(darkSuccess, lightSuccess);
            Assert.NotEqual(darkWarning, lightWarning);
            Assert.NotEqual(darkFailure, lightFailure);

            // Restore default dark theme cleanly
            ThemeService.ApplyTheme(darkSettings);
            return Task.CompletedTask;
        });
}
