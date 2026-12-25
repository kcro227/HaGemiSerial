using Avalonia;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views.Interactions;
using HaGemiSerial.Core;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Formatting;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Logging;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Protocols.Automation;
using HaGemiSerial.Core.Plotting;
using HaGemiSerial.Core.Terminal;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class ParityBehaviorTests
{
    // ---------- D2 send history ----------
    [Fact]
    public void SendHistory_DedupMovesToFront_AndBoundsToLimit()
    {
        var history = new List<string>();
        SendHistoryPolicy.Apply(history, "A", 50);
        SendHistoryPolicy.Apply(history, "B", 50);
        SendHistoryPolicy.Apply(history, "A", 50);
        Assert.Collection(history, x => Assert.Equal("A", x), x => Assert.Equal("B", x));

        for (var i = 0; i < 60; i++)
        {
            SendHistoryPolicy.Apply(history, "X" + i, 50);
        }

        Assert.Equal(50, history.Count);
    }

    [Fact]
    public void SendHistory_CustomLimitTwo_KeepsNewestTwo()
    {
        var history = new List<string>();
        SendHistoryPolicy.Apply(history, "A", 2);
        SendHistoryPolicy.Apply(history, "B", 2);
        SendHistoryPolicy.Apply(history, "C", 2);
        Assert.Collection(history, x => Assert.Equal("C", x), x => Assert.Equal("B", x));
    }

    [Fact]
    public void AppSettings_DefaultSendHistoryLimitIs50() => Assert.Equal(50, new AppSettings().SendHistoryLimit);

    // ---------- F configuration compatibility ----------
    [Fact]
    public void ConfigStore_MissingFieldsUseDefaults_AndRoundTrips()
    {
        var dir = Directory.CreateTempSubdirectory("hagemi-cfg-tests-");
        try
        {
            var store = new AppConfigStore(dir.FullName);
            File.WriteAllText(store.SettingsFilePath, "{\"language\":\"en-US\"}");
            var loaded = store.Load();
            Assert.Equal("en-US", loaded.Language);
            Assert.True(loaded.IsDarkTheme);
            Assert.Equal(200_000, loaded.RingBufferCapacity);
            Assert.False(loaded.SidebarWidthUser);

            store.Save(loaded with { IsDarkTheme = false, LeftDrawerWidth = 275.5, SidebarWidthUser = true, SendHistory = new List<string> { "A", "B" } });
            var reloaded = new AppConfigStore(dir.FullName).Load();
            Assert.False(reloaded.IsDarkTheme);
            Assert.Equal(275.5, reloaded.LeftDrawerWidth, 3);
            Assert.True(reloaded.SidebarWidthUser);
            Assert.Collection(reloaded.SendHistory, x => Assert.Equal("A", x), x => Assert.Equal("B", x));
            Assert.Equal("en-US", reloaded.Language);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    // ---------- D1 shortcuts ----------
    [Fact]
    public async Task SelectTabByIndex_CountsOnlyConnections_SkipsDrafts()
    {
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        var profile = Directory.CreateTempSubdirectory("hagemi-d1-tests-");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            await using var ws = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock Loopback", IsMock = true },
            ]);
            ws.AddNewSession();
            var draft = ws.ActiveSession!;
            ws.AddNewSession();
            var connected = ws.ActiveSession!;
            connected.SelectedPort = ws.AvailablePorts.First(p => p.PortName == "MOCK-LB");
            await connected.ToggleConnectionAsync();

            Assert.True(ws.SelectTabByIndex(0));
            Assert.Same(connected, ws.ActiveSession);
            Assert.NotSame(draft, ws.ActiveSession);
            Assert.False(ws.SelectTabByIndex(8));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            profile.Delete(recursive: true);
        }
    }

    // ---------- C2 send routing & loopback isolation ----------
    [Fact]
    public async Task SendRoutes_ToOwnSession_AndLoopbackStaysIsolated()
    {
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        var profile = Directory.CreateTempSubdirectory("hagemi-c2-tests-");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            await using var ws = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock Loopback", IsMock = true },
            ]);
            ws.AddNewSession();
            var left = ws.ActiveSession!;
            left.SelectedPort = ws.AvailablePorts.First(p => p.PortName == "MOCK-LB");
            await left.ToggleConnectionAsync();
            left.SendText = "LEFT-101";
            await left.SendCurrentPayloadAsync();
            await Task.Delay(350);
            left.RefreshUiTick();
            Assert.Equal("10 B", left.StatusTxBytesText);
            Assert.Equal("10 B", left.StatusRxBytesText);

            ws.AddNewSession();
            var right = ws.ActiveSession!;
            right.SelectedPort = ws.AvailablePorts.First(p => p.PortName == "MOCK-LB");
            await right.ToggleConnectionAsync();
            right.SendText = "RIGHT-202";
            await right.SendCurrentPayloadAsync();
            await Task.Delay(350);
            right.RefreshUiTick();
            left.RefreshUiTick();
            Assert.Equal("11 B", right.StatusRxBytesText);
            Assert.Equal("10 B", left.StatusRxBytesText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            profile.Delete(recursive: true);
        }
    }

    // ---------- ANSI SGR & Terminal Mode ----------
    [Fact]
    public void AnsiParser_ParsesColorsBoldAndReset_Accurately()
    {
        var segments = new List<HaGemiSerial.Core.Formatting.AnsiSegment>();
        var plain = new System.Text.StringBuilder();
        HaGemiSerial.Core.Formatting.AnsiParser.ParseLine("\x1b[1;32mOK\x1b[0m plain", segments, plain);

        Assert.Equal("OK plain", plain.ToString());
        Assert.True(segments.Count >= 2);
        Assert.Equal("OK", segments[0].Text);
        Assert.True(segments[0].IsBold);
        Assert.False(string.IsNullOrEmpty(segments[0].ForegroundHex));
        Assert.Equal(" plain", segments[1].Text);
        Assert.False(segments[1].IsBold);
    }

    // ---------- Recording Pause / Resume ----------
    [Fact]
    public async Task AsyncLogWriter_PauseSkipsBytesAndCountsSkipped()
    {
        var dir = Directory.CreateTempSubdirectory("hagemi-rec-pause-");
        try
        {
            await using var writer = new HaGemiSerial.Core.Logging.AsyncLogWriter(new HaGemiSerial.Core.Logging.LogWriterOptions
            {
                DirectoryPath = dir.FullName,
                FilePrefix = "pause_test",
                Format = HaGemiSerial.Core.Logging.LogFileFormat.RawBinary,
                FlushIntervalMs = 50,
            });

            Assert.True(writer.TryEnqueue("HELLO"u8, HaGemiSerial.Core.Models.FrameDirection.Rx));
            writer.IsPaused = true;
            Assert.False(writer.TryEnqueue("SKIPPED!"u8, HaGemiSerial.Core.Models.FrameDirection.Rx));
            Assert.Equal(8, writer.SkippedBytes);
            writer.IsPaused = false;
            Assert.True(writer.TryEnqueue("WORLD"u8, HaGemiSerial.Core.Models.FrameDirection.Rx));

            await Task.Delay(150);
            Assert.Equal(10, writer.TotalBytesWritten);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    // ---------- Terminal Mode & QuickCommand Search ----------
    [Fact]
    public async Task TerminalModeToggle_And_QuickCommandSearchFilter_Work()
    {
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        var profile = Directory.CreateTempSubdirectory("hagemi-term-qc-");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            await using var ws = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock Loopback", IsMock = true },
            ]);
            ws.QuickCommandSearchQuery = "Modbus";
            Assert.All(ws.FilteredQuickCommands, c =>
                Assert.True(
                    c.Name.Contains("Modbus", StringComparison.OrdinalIgnoreCase)
                    || c.GroupName.Contains("Modbus", StringComparison.OrdinalIgnoreCase)
                    || c.Payload.Contains("Modbus", StringComparison.OrdinalIgnoreCase)));

            ws.AddNewSession();
            var doc = ws.ActiveSession!;
            doc.ToggleTerminalMode();
            Assert.False(doc.IsTerminalMode); // Draft cannot enter terminal mode

            doc.SelectedPort = ws.AvailablePorts.First(p => p.PortName == "MOCK-LB");
            await doc.ToggleConnectionAsync();
            doc.ToggleTerminalMode();
            Assert.True(doc.IsTerminalMode);
            await doc.SendRawTerminalBytesAsync("hi\r\n"u8.ToArray());
            await Task.Delay(250);
            doc.RefreshUiTick();
            Assert.Equal("4 B", doc.StatusTxBytesText);
            Assert.Equal("4 B", doc.StatusRxBytesText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RefreshCap_DefaultsToUnlimited_AndPersistsAllModes()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-fps-cap-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);

        try
        {
            Assert.Equal(0, new AppSettings().RefreshFpsCap);

            await using (var ws = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock Loopback", IsMock = true },
            ]))
            {
                Assert.Equal("无上限", ws.RefreshCap);
                ws.AddNewSession();
                Assert.True(ws.ActiveSession!.ImmediateRenderEnabled);

                ws.RefreshCap = "跟随刷新率";
                Assert.False(ws.ActiveSession.ImmediateRenderEnabled);
                Assert.Equal(-1, ws.CurrentSettings.RefreshFpsCap);
            }

            await using (var reloaded = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock Loopback", IsMock = true },
            ]))
            {
                Assert.Equal("跟随刷新率", reloaded.RefreshCap);
                reloaded.RefreshCap = "无上限";
                Assert.Equal(0, reloaded.CurrentSettings.RefreshFpsCap);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public void HighlightEngine_GroupsWholeLineTextAndFilterRules_WorkAsExpected()
    {
        var engine = new HighlightEngine();
        var groups = new[]
        {
            new HighlightRuleGroup
            {
                Name = "Modbus",
                IsEnabled = true,
                Rules =
                [
                    new HighlightRule { Pattern = "CRC", Scope = HighlightScope.WholeLineText, ForegroundHex = "#38D1C0", IsEnabled = true },
                    new HighlightRule { Pattern = "ERROR", Scope = HighlightScope.MatchedText, ForegroundHex = "#F14C4C", IsEnabled = true },
                    new HighlightRule { Pattern = "KEEP", Kind = HighlightRuleKind.Filter, IsEnabled = true },
                ],
            },
            new HighlightRuleGroup
            {
                Name = "DisabledGroup",
                IsEnabled = false,
                Rules =
                [
                    new HighlightRule { Pattern = "HIDDEN", Scope = HighlightScope.WholeLine, ForegroundHex = "#FFD166", IsEnabled = true },
                ],
            },
        };

        engine.UpdateGroups(groups, enabled: true);

        var spans = new List<HighlightSpan>();
        engine.EvaluateLine("boot ERROR without filter token", spans, out var whole1, out var filtered1);
        Assert.True(filtered1);
        Assert.Null(whole1);

        engine.EvaluateLine("KEEP CRC ok", spans, out var whole2, out var filtered2);
        Assert.False(filtered2);
        Assert.NotNull(whole2);
        Assert.Equal(HighlightScope.WholeLineText, whole2.Scope);
        Assert.Equal("#38D1C0", whole2.ForegroundHex);

        engine.EvaluateLine("KEEP boot ERROR disk", spans, out var whole3, out var filtered3);
        Assert.False(filtered3);
        Assert.Null(whole3);
        Assert.Single(spans);
        Assert.Equal("#F14C4C", spans[0].ForegroundHex);

        // Master switch disables all rules
        engine.UpdateGroups(groups, enabled: false);
        engine.EvaluateLine("boot ERROR without filter token", spans, out var whole4, out var filtered4);
        Assert.False(filtered4);
        Assert.Null(whole4);
        Assert.Empty(spans);
    }

    [Fact]
    public async Task SidebarSwitchPort_OpensNewTabWithoutClosingPrevious_AndPersistsLayoutAndBufferMb()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-v015-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);

        try
        {
            await using (var ws = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock LB", IsMock = true },
                new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Mock 2M", IsMock = true },
            ]))
            {
                ws.RingBufferSizeMb = 96;
                ws.UpdateTxLayout(188, isCollapsed: false);
                Assert.Equal(96, ws.CurrentSettings.RingBufferSizeMb);

                // Open first port (MOCK-LB)
                ws.SidebarSelectedPort = ws.AvailablePorts.First(p => p.PortName == "MOCK-LB");
                await ws.SidebarToggleConnectionAsync();
                Assert.Single(ws.Sessions);
                var first = ws.ActiveSession!;
                Assert.True(first.IsConnected);
                Assert.Equal("MOCK-LB", first.SelectedPort?.PortName);

                // Switch sidebar port to MOCK-2M and open: must open a NEW tab without closing MOCK-LB!
                ws.SidebarSelectedPort = ws.AvailablePorts.First(p => p.PortName == "MOCK-2M");
                Assert.Equal("MOCK-LB", first.SelectedPort?.PortName); // Old session untouched
                await ws.SidebarToggleConnectionAsync();

                Assert.Equal(2, ws.Sessions.Count);
                Assert.True(first.IsConnected); // Old port stays open!
                Assert.True(ws.ActiveSession!.IsConnected);
                Assert.Equal("MOCK-2M", ws.ActiveSession.SelectedPort?.PortName);

                // Drag-to-split right moves active tab into secondary pane
                ws.MoveOrSplitTabToPane(ws.ActiveSession, toSecondaryPane: true);
                Assert.True(ws.IsSplitActive);
                Assert.Contains(ws.ActiveSession, ws.SecondaryGroup.Tabs);

                // Dragging the only remaining primary tab right must NOT leave PrimaryGroup empty
                ws.MoveOrSplitTabToPane(first, toSecondaryPane: true);
                Assert.Single(ws.PrimaryGroup.Tabs);
                Assert.Contains(first, ws.PrimaryGroup.Tabs);

                // Closing the last tab in SecondaryGroup must collapse split view and focus PrimaryGroup
                ws.SecondaryGroup.CloseTab(ws.SecondaryGroup.ActiveTab);
                Assert.False(ws.IsSplitActive);
                Assert.Empty(ws.SecondaryGroup.Tabs);
                Assert.Equal(first, ws.ActiveSession);

                // Re-split and merge back via MergeSecondaryPaneAway
                ws.AddNewSession();
                var second = ws.ActiveSession!;
                ws.MoveOrSplitTabToPane(second, toSecondaryPane: true);
                Assert.True(ws.IsSplitActive);
                ws.MergeSecondaryPaneAway();
                Assert.False(ws.IsSplitActive);
                Assert.Empty(ws.SecondaryGroup.Tabs);
                Assert.Equal(2, ws.PrimaryGroup.Tabs.Count);

                // Dynamic 4-way split: Bottom -> Vertical split, Left -> Horizontal split with dragged tab on left
                ws.SplitOrMoveTabByDirection(second, SplitDropDirection.Bottom);
                Assert.True(ws.IsSplitActive);
                Assert.True(ws.IsVerticalSplit);
                Assert.Contains(second, ws.SecondaryGroup.Tabs);

                ws.MergeSecondaryPaneAway();
                ws.SplitOrMoveTabByDirection(second, SplitDropDirection.Left);
                Assert.True(ws.IsSplitActive);
                Assert.False(ws.IsVerticalSplit);
                Assert.Contains(second, ws.PrimaryGroup.Tabs);
                Assert.Contains(first, ws.SecondaryGroup.Tabs);
            }

            await using (var reloaded = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock LB", IsMock = true },
            ]))
            {
                Assert.Equal(96, reloaded.RingBufferSizeMb);
                Assert.Equal(188, reloaded.TxPaneHeight);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ThreeStreamAsyncLogWriter_DerivesPaths_Appends_AllowsConcurrentRead_AndExportsConfig()
    {
        // 1. Path derivation parity with FeiyuSerial
        var single = LogPathDeriver.DerivePaths(@"D:\logs\session.log", wantRaw: false, wantText: true, wantDisplay: false);
        Assert.Null(single.RawPath);
        Assert.Equal(@"D:\logs\session.log", single.TextPath);
        Assert.Null(single.DisplayPath);

        var triple = LogPathDeriver.DerivePaths(@"D:\logs\a.log.raw", wantRaw: true, wantText: true, wantDisplay: true);
        Assert.Equal(@"D:\logs\a.raw", triple.RawPath);
        Assert.Equal(@"D:\logs\a.log", triple.TextPath);
        Assert.Equal(@"D:\logs\a.display.txt", triple.DisplayPath);

        Assert.Equal(@"D:\logs\a.002.display.txt", LogPathDeriver.RotatedPath(@"D:\logs\a.display.txt", 2));
        Assert.Equal(@"D:\logs\a.display.txt", LogPathDeriver.RotatedPath(@"D:\logs\a.display.txt", 1));

        // 2. Concurrent 3-stream write + FileShare.ReadWrite + Append mode
        var dir = Directory.CreateTempSubdirectory("hagemi-rec3-");
        try
        {
            var basePath = Path.Combine(dir.FullName, "run.log");
            var (rawPath, textPath, dispPath) = LogPathDeriver.DerivePaths(basePath, true, true, true);

            await using (var writer = new AsyncLogWriter(new LogWriterOptions
            {
                DirectoryPath = dir.FullName,
                RawFilePath = rawPath,
                TextFilePath = textPath,
                DisplayFilePath = dispPath,
                TextFormat = LogFileFormat.FormattedText,
                AppendMode = false,
                FlushIntervalMs = 50,
            }))
            {
                writer.TryEnqueue("FIRST\n"u8, FrameDirection.Rx);
                await Task.Delay(120);
                // Live concurrent reader must succeed without sharing violation
                using var liveRead = new FileStream(textPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                Assert.True(liveRead.CanRead);
            }

            // Second session with AppendMode=true must preserve FIRST and append SECOND
            await using (var writer2 = new AsyncLogWriter(new LogWriterOptions
            {
                DirectoryPath = dir.FullName,
                RawFilePath = rawPath,
                TextFilePath = textPath,
                DisplayFilePath = dispPath,
                TextFormat = LogFileFormat.FormattedText,
                AppendMode = true,
                FlushIntervalMs = 50,
            }))
            {
                writer2.TryEnqueue("SECOND\n"u8, FrameDirection.Rx);
            }

            Assert.True(File.Exists(rawPath!));
            Assert.True(File.Exists(textPath!));
            Assert.True(File.Exists(dispPath!));
            Assert.Equal("FIRST\nSECOND\n", await File.ReadAllTextAsync(rawPath!));
            Assert.Contains("FIRST", await File.ReadAllTextAsync(textPath!));
            Assert.Contains("SECOND", await File.ReadAllTextAsync(textPath!));
            Assert.Contains("[RX] SECOND", await File.ReadAllTextAsync(dispPath!));

            // 3. Full config export / import round-trip & malformed JSON rejection
            var exported = AppConfigStore.ExportSettingsJson(AppSettings.CreateDefault() with { ThemePreset = "Ocean Glass", RingBufferSizeMb = 128 });
            var imported = AppConfigStore.ImportSettingsJson(exported);
            Assert.Equal("Ocean Glass", imported.ThemePreset);
            Assert.Equal(128, imported.RingBufferSizeMb);
            Assert.ThrowsAny<Exception>(() => AppConfigStore.ImportSettingsJson("{bad json"));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Vt100ScreenBuffer_HandlesCarriageReturnOverwrite_AnsiColor_SplitEscape_AndClearScreen()
    {
        var vt = new Vt100ScreenBuffer(cols: 40, rows: 10);

        // Progress bar overwrite with \r
        vt.FeedText("Progress 10%\rProgress 100%\r\n");
        // Split CSI color across two chunks + backspace
        vt.FeedText("\x1b[3");
        vt.FeedText("1mERRX\b!\x1b[0m");

        var snap = new List<TerminalCell[]>();
        vt.SnapshotViewport(0, 10, snap, out var total, out var curRow, out var curCol);
        Assert.Equal(2, total);
        Assert.Equal("Progress 100%", Vt100ScreenBuffer.RowToTrimmedString(snap[0]));
        Assert.Equal("ERR!", Vt100ScreenBuffer.RowToTrimmedString(snap[1]));
        Assert.Equal("#F14C4C", snap[1][0].ForegroundHex);
        Assert.Equal(1, curRow);
        Assert.Equal(4, curCol);

        // Clear screen CSI 2J
        vt.FeedText("\x1b[2JReady");
        vt.SnapshotViewport(0, 10, snap, out total, out curRow, out curCol);
        Assert.Equal(1, total);
        Assert.Equal("Ready", Vt100ScreenBuffer.RowToTrimmedString(snap[0]));
    }

    [Fact]
    public void SelectionInspector_DecodesFloat32_AndPortAliasPersistsByHardwareKey()
    {
        // IEEE 754 float32 1.0f = 00 00 80 3F (LE)
        var f32Summary = SelectionInspector.Inspect("00 00 80 3F", isHexDisplay: true);
        Assert.NotNull(f32Summary);
        Assert.Contains("4 B", f32Summary);
        Assert.Contains("F32:1", f32Summary);

        var u16Summary = SelectionInspector.Inspect("34 12", isHexDisplay: true);
        Assert.NotNull(u16Summary);
        Assert.Contains("U16:4660", u16Summary); // 0x1234

        var port = new SerialPortInfo
        {
            PortName = "COM31",
            FriendlyName = "USB Serial (COM31)",
            Vid = "1A86",
            Pid = "7523",
            SerialNumber = "SN001",
            Alias = "主控MCU",
        };
        Assert.Equal("1A86:7523:SN001", port.DeviceIdentityKey);
        Assert.Equal("COM31 · 主控MCU", port.DisplayTitle);
    }

    [Fact]
    public void PlotDataBuffer_ParsesNamedAndCsvSeries_AndHexValidatorPinpointsBadByte()
    {
        var plot = new PlotDataBuffer();
        Assert.Equal(2, plot.FeedTextLine("temp:25.4, hum=60.1"));
        Assert.Equal(2, plot.FeedTextLine("temp:26.0, hum=59.5"));

        var snaps = new List<PlotSeriesSnapshot>();
        plot.Snapshot(snaps, out var minVal, out var maxVal);
        Assert.Equal(2, snaps.Count);
        Assert.Equal("temp", snaps[0].Name);
        Assert.Equal(26.0, snaps[0].LatestValue);
        Assert.Equal(25.4, minVal, precision: 2);
        Assert.Equal(60.1, maxVal, precision: 2);

        plot.Clear();
        Assert.Equal(3, plot.FeedTextLine("1.5, 2.5, 3.5"));
        plot.Snapshot(snaps, out _, out _);
        Assert.Equal("CH1", snaps[0].Name);
        Assert.Equal(3.5, snaps[2].LatestValue);

        Assert.True(SessionDocumentViewModel.TryValidateHexTokens("AA 55 0x01 02", out _, out _));
        Assert.False(SessionDocumentViewModel.TryValidateHexTokens("AA 55 ZZ 01", out var badIdx, out var badTok));
        Assert.Equal(3, badIdx);
        Assert.Equal("ZZ", badTok);
    }

    [Fact]
    public async Task TerminalMode_LocalEchoDefaultsOff_PreventsDuplicateEchoOnLoopback()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-echo-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            var mockPort = new SerialPortInfo
            {
                PortName = "MOCK-LB",
                FriendlyName = "Loopback",
                IsMock = true,
            };
            await using var vm = new MainWindowViewModel([mockPort]);
            vm.SidebarSelectedPort = mockPort;
            await vm.SidebarToggleConnectionAsync();

            var session = vm.ActiveSession;
            Assert.NotNull(session);
            Assert.False(session!.TerminalLocalEcho);

            session.ToggleTerminalModeCommand.Execute(null);
            Assert.True(session.IsTerminalMode);
            session.Session.TerminalScreen.Clear();

            await session.SendRawTerminalBytesAsync("hi"u8.ToArray());
            await Task.Delay(120);

            var exported = HaGemiSerial.Core.Terminal.TerminalSearchEngine.ExportVt100ScreenText(session.Session.TerminalScreen);
            Assert.Contains("hi", exported);
            Assert.DoesNotContain("hhii", exported);
            Assert.DoesNotContain("hihi", exported);

            // Toggle local echo ON via command and verify it flips cleanly
            session.ToggleTerminalLocalEchoCommand.Execute(null);
            Assert.True(session.TerminalLocalEcho);
            session.ToggleTerminalLocalEchoCommand.Execute(null);
            Assert.False(session.TerminalLocalEcho);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            try { profile.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TxPane_CompleteHideLogic_ClosesPopoverTracksLoopAndPersists()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-txhide-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            var mock1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback", IsMock = true };
            var mock2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Mock 2M", IsMock = true };
            await using var vm = new MainWindowViewModel([mock1, mock2]);

            vm.SidebarSelectedPort = mock1;
            await vm.SidebarToggleConnectionAsync();
            var s1 = vm.ActiveSession!;
            Assert.False(s1.IsTxHidden);
            Assert.True(s1.IsTxVisible);

            // Open history popover + enable loop send, then completely hide TX
            s1.IsHistoryPopoverOpen = true;
            s1.IsLoopSending = true;
            s1.HideTxPaneCommand.Execute(null);

            Assert.True(s1.IsTxHidden);
            Assert.False(s1.IsTxVisible);
            Assert.False(s1.ShowTxCard);
            Assert.False(s1.IsHistoryPopoverOpen);       // Must auto-close orphaned popover
            Assert.True(s1.IsLoopSendingWhileTxHidden);  // Must warn user loop-send is still active

            // Verify bound TxCardHeight tracks TxBodyHeight 1:1 and switches to Auto (NaN) when compact-collapsed
            s1.TxBodyHeight = 200;
            Assert.Equal(200 + SessionDocumentViewModel.TxHeaderHeight, s1.TxCardHeight);
            s1.IsTxCollapsed = true;
            Assert.True(double.IsNaN(s1.TxCardHeight));
            s1.IsTxCollapsed = false;
            Assert.Equal(200 + SessionDocumentViewModel.TxHeaderHeight, s1.TxCardHeight);

            // Persist hidden preference & verify newly created tabs inherit height + hidden state
            vm.UpdateTxLayout(200, isCollapsed: false, isHidden: true);
            Assert.True(vm.IsTxPaneHidden);

            vm.SidebarSelectedPort = mock2;
            await vm.SidebarToggleConnectionAsync();
            var s2 = vm.ActiveSession!;
            Assert.True(s2.IsTxHidden);
            Assert.False(s2.ShowTxCard);
            Assert.Equal(200, s2.TxBodyHeight);

            // ToggleTxHidden restores TX cleanly
            s2.ToggleTxHiddenCommand.Execute(null);
            Assert.False(s2.IsTxHidden);
            Assert.True(s2.IsTxVisible);
            Assert.True(s2.ShowTxCard);

            // Cleanup loop send
            s1.IsLoopSending = false;
            Assert.False(s1.IsLoopSendingWhileTxHidden);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            try { profile.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MultiPaneSplitTree_Supports3And4PaneNestedLayoutsCrossPaneMoveAndReset()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-multipane-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            var mock1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback", IsMock = true };
            await using var vm = new MainWindowViewModel([mock1]);

            // 1 -> 2 panes (Horizontal: g1 | g2, weights 0.5 / 0.5)
            vm.SplitFocusedPaneRight();
            Assert.Equal(2, vm.PaneCount);
            Assert.True(vm.IsSplitActive);
            var g1 = vm.EditorGroups[0];
            var g2 = vm.EditorGroups[1];
            Assert.True(g2.IsFocusedGroup);
            Assert.False(g1.IsFocusedGroup);

            // 2 -> 3 equal columns (Horizontal: g1 | g2 | g3, weights 1/3 each!)
            vm.SplitPaneByDirection(g2, sourceTab: null, SplitDropDirection.Right);
            Assert.Equal(3, vm.PaneCount);
            var rootGroup = Assert.IsType<WorkspaceSplitGroupNode>(vm.RootSplitNode);
            Assert.False(rootGroup.IsVertical);
            Assert.Equal(3, rootGroup.Children.Count);
            Assert.All(rootGroup.Weights, w => Assert.InRange(w, 0.33, 0.34));

            // Close 3rd column -> back to 2 panes, then build VS Code L-layout (g1 | (g2 / g3))
            vm.MergeGroupAway(vm.EditorGroups[2]);
            Assert.Equal(2, vm.PaneCount);
            vm.SplitPaneByDirection(g2, sourceTab: null, SplitDropDirection.Bottom);
            Assert.Equal(3, vm.PaneCount);
            var g3 = vm.EditorGroups[2];
            Assert.Equal(2, rootGroup.Children.Count);
            var rightSubtree = Assert.IsType<WorkspaceSplitGroupNode>(rootGroup.Children[1]);
            Assert.True(rightSubtree.IsVertical);
            Assert.Equal(2, rightSubtree.Children.Count);

            // 3 -> 4 panes (2x2 Grid: (g1 / g4) | (g2 / g3))
            vm.SplitPaneByDirection(g1, sourceTab: null, SplitDropDirection.Bottom);
            Assert.Equal(4, vm.PaneCount);
            var g4 = vm.EditorGroups[1];
            Assert.IsType<WorkspaceSplitGroupNode>(rootGroup.Children[0]);

            // Cross-pane Center drop: move g4's only tab into g3 -> g4 automatically pruned (4 -> 3 panes)
            var g4Tab = Assert.Single(g4.Tabs);
            vm.SplitPaneByDirection(g3, g4Tab, SplitDropDirection.Center);
            Assert.Equal(3, vm.PaneCount);
            Assert.Contains(g4Tab, g3.Tabs);
            Assert.Equal(2, g3.Tabs.Count);

            // Merge g3 into its nearest sibling (g2) -> 3 -> 2 panes
            vm.MergeGroupAway(g3);
            Assert.Equal(2, vm.PaneCount);

            // ResetToSinglePane merges everything cleanly back to 1 pane
            vm.ResetToSinglePane();
            Assert.Equal(1, vm.PaneCount);
            Assert.False(vm.IsSplitActive);
            Assert.True(vm.PrimaryGroup.Tabs.Count >= 4);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            try { profile.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task QuickCommands_GroupingEditorValidationAndJsonRoundTrip_Work()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-qcmd-v0220-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            await using var vm = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback", IsMock = true },
            ]);
            var qc = vm.QuickCommandsPanel;

            // Default editor is collapsed; groups are populated and sorted alphabetically.
            Assert.False(qc.IsEditorOpen);
            Assert.True(qc.HasFilteredCommands);
            Assert.Equal(3, qc.GroupedFilteredCommands.Count);
            Assert.Equal(["AT Commands", "Diagnostics", "Modbus RTU"], qc.GroupedFilteredCommands.Select(g => g.GroupName).ToArray());

            // Create an ungrouped HEX command -> invalid HEX must be rejected without closing editor.
            qc.OpenNewEditor();
            Assert.True(qc.IsEditorOpen);
            qc.NewCmdName = "Bad Hex";
            qc.NewCmdPayload = "ZZ 1";
            qc.EditorModeIndex = 1; // HEX
            var beforeCount = qc.Commands.Count;
            qc.SaveQuickCommand();
            Assert.Equal(beforeCount, qc.Commands.Count);
            Assert.True(qc.IsEditorOpen);

            // Fix HEX payload -> saves cleanly, closes editor, ungrouped bucket sorts last.
            qc.NewCmdName = "Valid Frame";
            qc.NewCmdPayload = "AA 55 01";
            qc.NewCmdGroup = "";
            qc.SaveQuickCommand();
            Assert.False(qc.IsEditorOpen);
            Assert.Equal(beforeCount + 1, qc.Commands.Count);
            Assert.Equal(string.Empty, qc.GroupedFilteredCommands.Last().GroupName);
            Assert.False(qc.GroupedFilteredCommands.Last().HasGroupName);

            // Edit in-place updates tags and preserves Id.
            var created = qc.Commands.Last();
            var originalId = created.Id;
            qc.BeginEditQuickCommand(created);
            Assert.True(qc.IsEditorOpen);
            Assert.True(qc.IsEditingExisting);
            qc.NewCmdName = "Edited Frame";
            qc.NewCmdLineEnding = "LF";
            qc.NewCmdGroup = "Custom";
            qc.SaveQuickCommand();
            Assert.Equal(originalId, created.Id);
            Assert.Equal("Edited Frame", created.DisplayName);
            Assert.Equal("LF", created.EolTag);
            Assert.True(created.HasEolTag);

            // Export JSON + Import both HaGemiSerial and portable { body, mode, eol, group } schemas.
            var exported = qc.ExportToJson();
            Assert.Contains("\"version\": 1", exported, StringComparison.Ordinal);
            var portableJson = """
            {
              "version": 1,
              "items": [
                { "name": "Portable Ping", "body": "PING", "mode": "ascii", "eol": "crlf", "group": "Portable" },
                { "name": "Portable Hex", "body": "01 02 03", "mode": "hex", "eol": "none", "group": "" }
              ]
            }
            """;
            var importedCount = qc.ImportFromJson(portableJson);
            Assert.Equal(2, importedCount);
            Assert.Contains(qc.Commands, c => c.Name == "Portable Ping" && c.GroupName == "Portable" && c.EolTag == "CRLF");
            Assert.Contains(qc.Commands, c => c.Name == "Portable Hex" && c.IsHex && !c.HasEolTag);

            // Deleting the command currently open in editor closes the editor safely.
            var toDelete = qc.Commands.First(c => c.Name == "Portable Ping");
            qc.BeginEditQuickCommand(toDelete);
            Assert.True(qc.IsEditorOpen);
            qc.DeleteQuickCommand(toDelete);
            Assert.False(qc.IsEditorOpen);
            Assert.DoesNotContain(toDelete, qc.Commands);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            try { profile.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SharedTxPane_FollowsFocusedSplitPane_AndSyncsVisibilityWithoutGap()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-sharedtx-v0221-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            var mock1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Port A", IsMock = true };
            var mock2 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Port B", IsMock = true };
            await using var vm = new MainWindowViewModel([mock1, mock2]);

            // Draft tab has no shared TX card and no restore edge
            Assert.False(vm.ShowSharedTxPane);
            Assert.False(vm.ShowSharedTxRestoreEdge);

            // Open first connected session in primary pane
            vm.AddNewSession();
            var s1 = vm.ActiveSession!;
            s1.SelectedPort = mock1;
            await s1.ToggleConnectionAsync();
            Assert.True(vm.ShowSharedTxPane);
            Assert.False(vm.ShowSharedTxRestoreEdge);
            Assert.Same(s1, vm.ToolbarSession);

            // Split down and open second connected session in secondary pane
            vm.SplitFocusedPaneDown();
            var g1 = vm.EditorGroups[0];
            var g2 = vm.EditorGroups[1];
            var s2 = vm.ActiveSession!;
            s2.SelectedPort = mock2;
            await s2.ToggleConnectionAsync();
            Assert.Same(s2, vm.ToolbarSession);
            Assert.True(vm.ShowSharedTxPane);

            // Hiding TX via focused pane hides the single shared TX pane and syncs layout to g1 too
            s2.HideTxPaneCommand.Execute(null);
            Assert.False(vm.ShowSharedTxPane);
            Assert.True(vm.ShowSharedTxRestoreEdge);
            Assert.True(s1.IsTxHidden);
            Assert.True(s2.IsTxHidden);

            // Switching focus back to g1 keeps TX hidden (no jump) and retargets ToolbarSession to s1
            vm.FocusEditorGroup(g1);
            Assert.Same(s1, vm.ToolbarSession);
            Assert.False(vm.ShowSharedTxPane);
            Assert.True(vm.ShowSharedTxRestoreEdge);

            // Restoring TX via s1 makes shared TX visible and targets s1 exclusively
            s1.ToggleTxHiddenCommand.Execute(null);
            Assert.True(vm.ShowSharedTxPane);
            Assert.False(vm.ShowSharedTxRestoreEdge);
            Assert.False(s2.IsTxHidden);

            vm.ToolbarSession.SendText = "PING1";
            vm.ToolbarSession.SelectedLineEnding = "None";
            await vm.ToolbarSession.SendCurrentPayloadAsync();
            await Task.Delay(150);
            s1.RefreshUiTick();
            s2.RefreshUiTick();
            Assert.Equal("5 B", s1.StatusTxBytesText);
            Assert.Equal("0 B", s2.StatusTxBytesText);

            // Switch focus to g2 -> shared TX now sends to s2 exclusively
            vm.FocusEditorGroup(g2);
            Assert.Same(s2, vm.ToolbarSession);
            vm.ToolbarSession.SendText = "HI";
            vm.ToolbarSession.SelectedLineEnding = "None";
            await vm.ToolbarSession.SendCurrentPayloadAsync();
            await Task.Delay(150);
            s1.RefreshUiTick();
            s2.RefreshUiTick();
            Assert.Equal("5 B", s1.StatusTxBytesText);
            Assert.Equal("2 B", s2.StatusTxBytesText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            try { profile.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void OrthogonalSashHandle_DetectsAllTJunctionsAndFourPaneCrossIntersections()
    {
        // Sidebar vertical sash at X=290..296, Y=38..770
        var sidebarRect = new Rect(290, 38, 6, 732);
        // Top/Bottom vertical split divider at X=296..1276, Y=400..406 (meets sidebar on left!)
        var topBottomRect = new Rect(296, 400, 980, 6);
        // Left|Right split divider at X=780..786, Y=38..620
        var leftRightRect = new Rect(780, 38, 6, 582);
        // Shared bottom TX sash at X=296..1276, Y=620..626 (meets sidebar on left & leftRight in center!)
        var sharedTxRect = new Rect(296, 620, 980, 6);

        // 1. Sidebar ⟂ Top/Bottom split T-junction (exact user screenshot location!)
        var sidebarTopBottomJunction = new Point(293, 403);
        Assert.True(OrthogonalSashHandle.Intersects(topBottomRect, sidebarTopBottomJunction, barIsVerticalDrag: true));
        Assert.True(OrthogonalSashHandle.Intersects(sidebarRect, new Point(300, 403), barIsVerticalDrag: false));

        // 2. Left|Right split ⟂ Shared TX T-junction
        var splitTxJunction = new Point(783, 623);
        Assert.True(OrthogonalSashHandle.Intersects(sharedTxRect, splitTxJunction, barIsVerticalDrag: true));
        Assert.True(OrthogonalSashHandle.Intersects(leftRightRect, splitTxJunction, barIsVerticalDrag: false));

        // 3. 2x2 Grid '+' cross-intersection matches BOTH left and right horizontal dividers simultaneously
        var leftHoriz = new Rect(296, 350, 484, 6);
        var rightHoriz = new Rect(786, 350, 490, 6);
        var crossCenter = new Point(783, 353);
        Assert.True(OrthogonalSashHandle.Intersects(leftHoriz, crossCenter, barIsVerticalDrag: true));
        Assert.True(OrthogonalSashHandle.Intersects(rightHoriz, crossCenter, barIsVerticalDrag: true));

        // 4. Mid-bar points far from junctions must NOT trigger false 4-way cursor
        Assert.False(OrthogonalSashHandle.Intersects(topBottomRect, new Point(293, 200), barIsVerticalDrag: true));
        Assert.False(OrthogonalSashHandle.Intersects(sidebarRect, new Point(550, 403), barIsVerticalDrag: false));
    }

    [Fact]
    public async Task FocusedTerminalFontZoom_OnlyAffectsFocusedSplitPane_AndResetsIndependently()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-focuszoom-v0222-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            var mock1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Port A", IsMock = true };
            var mock2 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Port B", IsMock = true };
            await using var vm = new MainWindowViewModel([mock1, mock2]);

            vm.AddNewSession();
            var s1 = vm.ActiveSession!;
            s1.SelectedPort = mock1;
            await s1.ToggleConnectionAsync();

            vm.SplitFocusedPaneRight();
            var g1 = vm.EditorGroups[0];
            var g2 = vm.EditorGroups[1];
            var s2 = vm.ActiveSession!;
            s2.SelectedPort = mock2;
            await s2.ToggleConnectionAsync();

            // Focus is on g2 (s2): Ctrl+Wheel +2 zooms ONLY s2; s1 and global setting stay at 13
            Assert.Equal(13.0, vm.TerminalFontSize);
            vm.AdjustFocusedTerminalFontSize(+1);
            vm.AdjustFocusedTerminalFontSize(+1);
            Assert.Equal(15.0, s2.ResolveTerminalFontSize(vm.TerminalFontSize));
            Assert.Equal(13.0, s1.ResolveTerminalFontSize(vm.TerminalFontSize));
            Assert.Null(s1.TerminalFontSizeOverride);
            Assert.Equal(13.0, vm.TerminalFontSize);

            // Switch focus to g1 (s1): Ctrl+Wheel -2 zooms ONLY s1; s2 remains at 15
            vm.FocusEditorGroup(g1);
            vm.AdjustFocusedTerminalFontSize(-1);
            vm.AdjustFocusedTerminalFontSize(-1);
            Assert.Equal(11.0, s1.ResolveTerminalFontSize(vm.TerminalFontSize));
            Assert.Equal(15.0, s2.ResolveTerminalFontSize(vm.TerminalFontSize));

            // Ctrl+0 resets ONLY focused s1 back to 13; s2 stays at 15
            vm.ResetTerminalFontSize();
            Assert.Null(s1.TerminalFontSizeOverride);
            Assert.Equal(13.0, s1.ResolveTerminalFontSize(vm.TerminalFontSize));
            Assert.Equal(15.0, s2.ResolveTerminalFontSize(vm.TerminalFontSize));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            try { profile.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void PlotExtractorEngine_SupportsAutoUnitsRegexDelimiterAndBinaryCustomRules()
    {
        // 1. Auto mode strips units (C, V) and honors KeyFilter whitelist
        var autoCfg = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Auto,
            KeyFilter = "TEMP, VOLT",
        };
        var (autoPts, autoErr) = PlotExtractorEngine.TestExtract(
            autoCfg,
            "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820");
        Assert.Null(autoErr);
        Assert.Equal(2, autoPts.Count);
        Assert.Equal("TEMP", autoPts[0].Name);
        Assert.Equal(25.42, autoPts[0].Value, 3);
        Assert.Equal("VOLT", autoPts[1].Name);
        Assert.Equal(3.301, autoPts[1].Value, 3);

        // 2. Regex mode with named capture groups
        var rxCfg = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Regex,
            RegexPattern = @"T:(?<temp>-?\d+\.?\d*)\s+H:(?<hum>-?\d+\.?\d*)",
        };
        var (rxPts, rxErr) = PlotExtractorEngine.TestExtract(rxCfg, "SENSOR T:-4.5 H:62.8 OK");
        Assert.Null(rxErr);
        Assert.Equal(2, rxPts.Count);
        Assert.Equal(("temp", -4.5), rxPts[0]);
        Assert.Equal(("hum", 62.8), rxPts[1]);

        // Invalid regex reports clear error without throwing
        var badRx = new PlotExtractorEngine();
        Assert.NotNull(badRx.UpdateConfig(new PlotExtractorConfig { Mode = PlotExtractMode.Regex, RegexPattern = "[unclosed" }));

        // 3. Delimiter column mode with custom names
        var delimCfg = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Delimiter,
            Delimiter = ",",
            ColumnIndices = "1, 3",
            ChannelNames = "Pitch, Yaw",
        };
        var (delimPts, delimErr) = PlotExtractorEngine.TestExtract(delimCfg, "IMU,12.5deg,ignored,-88.25deg");
        Assert.Null(delimErr);
        Assert.Equal(2, delimPts.Count);
        Assert.Equal("Pitch", delimPts[0].Name);
        Assert.Equal(12.5, delimPts[0].Value, 3);
        Assert.Equal("Yaw", delimPts[1].Name);
        Assert.Equal(-88.25, delimPts[1].Value, 3);

        // 4. Binary HEX offset mode with header match, signed i16le * 0.01, and u16le * 0.001
        // 0x09EE = 2542 -> 25.42; 0x0CE5 = 3301 -> 3.301
        var binCfg = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Binary,
            BinaryHeaderHex = "AA 55",
            BinaryFieldSpec = "Temp@2:i16le*0.01, Volt@4:u16le*0.001",
        };
        var engine = new PlotExtractorEngine();
        Assert.Null(engine.UpdateConfig(binCfg));
        var buf = new PlotDataBuffer();
        var count = engine.Extract([0x00, 0xAA, 0x55, 0xEE, 0x09, 0xE5, 0x0C], buf);
        Assert.Equal(2, count);
        var snaps = new List<PlotSeriesSnapshot>();
        buf.Snapshot(snaps, out _, out _);
        Assert.Equal(2, snaps.Count);
        Assert.Equal("Temp", snaps[0].Name);
        Assert.Equal(25.42, snaps[0].LatestValue, 3);
        Assert.Equal("Volt", snaps[1].Name);
        Assert.Equal(3.301, snaps[1].LatestValue, 3);
    }

    [Fact]
    public void AuditP0P1Fixes_DeferredScript_ReusablePlotSnapshot_AndLazySlabBuffer_Work()
    {
        // 1. AutoResponder deferred script evaluation returns a factory without running Jint on RX thread
        var responder = new AutoResponderService();
        responder.UpdateRules(
        [
            new AutoReplyRuleConfig
            {
                Name = "JS Echo",
                IsEnabled = true,
                MatchMode = "PlainText",
                MatchPattern = "PING",
                UseScript = true,
                ScriptCode = "return 'PONG:' + text.trim();",
                MaxTriggersPerSecond = 20,
            },
        ]);
        var noMatch = responder.EvaluateRxFrame("HELLO"u8, deferScriptExecution: true);
        Assert.Empty(noMatch);

        var deferred = responder.EvaluateRxFrame("PING\r\n"u8, deferScriptExecution: true);
        var act = Assert.Single(deferred);
        Assert.NotNull(act.DeferredPayloadFactory);
        var resolved = act.ResolvePayload();
        Assert.NotNull(resolved);
        Assert.Equal("PONG:PING", System.Text.Encoding.UTF8.GetString(resolved!));

        // 2. PlotDataBuffer FeedBatch + SnapshotInto reuses caller buffers cleanly
        var plot = new PlotDataBuffer();
        plot.FeedBatch([("A", 1.5), ("B", 2.5)]);
        plot.FeedBatch([("A", 3.5), ("B", 4.5)]);
        var pool = new List<ReusablePlotSeries>();
        var chCount = plot.SnapshotInto(pool, out var minV, out var maxV);
        Assert.Equal(2, chCount);
        Assert.Equal(1.5, minV, 3);
        Assert.Equal(4.5, maxV, 3);
        Assert.Equal(2, pool[0].Count);
        Assert.Equal(3.5, pool[0].LatestValue, 3);
        var bufRef = pool[0].Buffer;
        _ = plot.SnapshotInto(pool, out _, out _);
        Assert.Same(bufRef, pool[0].Buffer); // Zero reallocation on repeat snapshot

        // 3. Lazy-allocated SlabRingBuffer still appends & reads accurately on first write
        var ring = new SlabRingBuffer(entryCapacity: 64, slabSizeBytes: 4096, slabCount: 4);
        ring.Append("hello-lazy"u8, FrameDirection.Rx, DateTime.Now.Ticks);
        var outBuf = new byte[32];
        Assert.True(ring.TryCopyFrame(0, outBuf, out _, out var copied));
        Assert.Equal("hello-lazy", System.Text.Encoding.UTF8.GetString(outBuf, 0, copied));
    }

    [Fact]
    public void OpacityRangesAndBundledTerminalFonts_PersistAndResolveCorrectly()
    {
        // 1. Widened opacity & blur ranges survive AppSettings.Sanitize and export/import round-trip
        var raw = AppSettings.CreateDefault() with
        {
            PanelGlassOpacity = 0.08,
            BackgroundImageOpacity = 0.96,
            BackgroundImageBlurRadius = 44.0,
            CustomThemes =
            [
                new CustomThemeDefinition { Name = "UltraGlass", PanelGlassOpacity = 0.10 },
            ],
        };

        var sanitized = AppConfigStore.ImportSettingsJson(AppConfigStore.ExportSettingsJson(raw));
        Assert.Equal(0.08, sanitized.PanelGlassOpacity, 3);
        Assert.Equal(0.96, sanitized.BackgroundImageOpacity, 3);
        Assert.Equal(44.0, sanitized.BackgroundImageBlurRadius, 3);
        Assert.Equal(0.10, sanitized.CustomThemes[0].PanelGlassOpacity, 3);

        // Extreme out-of-range values still clamp safely to new bounds [0.05..1.0], [0.0..1.0], [0..48]
        var extreme = AppConfigStore.ImportSettingsJson(AppConfigStore.ExportSettingsJson(raw with
        {
            PanelGlassOpacity = 0.0,
            BackgroundImageOpacity = 1.5,
            BackgroundImageBlurRadius = 99.0,
        }));
        Assert.Equal(0.05, extreme.PanelGlassOpacity, 3);
        Assert.Equal(1.0, extreme.BackgroundImageOpacity, 3);
        Assert.Equal(48.0, extreme.BackgroundImageBlurRadius, 3);

        // 2. All 4 bundled serial monospace fonts resolve to per-family avares:// embedded font folders
        foreach (var (name, expectedFragment) in new[]
                 {
                     ("JetBrains Mono", "Assets/Fonts/JetBrainsMono#JetBrains Mono"),
                     ("JetBrains Mono (内置)", "Assets/Fonts/JetBrainsMono#JetBrains Mono"),
                     ("IBM Plex Mono", "Assets/Fonts/IBMPlexMono#IBM Plex Mono"),
                     ("Hack", "Assets/Fonts/Hack#Hack"),
                     ("Fira Code", "Assets/Fonts/FiraCode#Fira Code"),
                 })
        {
            var family = HaGemiSerial.App.Services.ThemeService.ResolveTerminalFontFamily(name);
            Assert.Contains(expectedFragment, family.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BackgroundImageLoader_SupportsMultiFormatExtensions_AndWicDecodesTiff()
    {
        var exts = HaGemiSerial.App.Services.BackgroundImageLoader.SupportedExtensions;
        Assert.Contains("*.png", exts);
        Assert.Contains("*.jpg", exts);
        Assert.Contains("*.webp", exts);
        Assert.Contains("*.bmp", exts);
        Assert.Contains("*.gif", exts);
        Assert.Contains("*.ico", exts);
        Assert.Contains("*.tif", exts);
        Assert.Contains("*.tiff", exts);
        Assert.Contains("*.heic", exts);
        Assert.Contains("*.avif", exts);

        // Minimal valid 2x2 uncompressed 24-bit RGB little-endian TIFF (Skia cannot decode TIFF; WIC must succeed!)
        var tmpDir = Directory.CreateTempSubdirectory("hagemi-wic-test-");
        try
        {
            var tifPath = Path.Combine(tmpDir.FullName, "sample.tif");
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                // Header: "II" (LE), magic 42, IFD offset = 8
                bw.Write((byte)'I'); bw.Write((byte)'I');
                bw.Write((ushort)42);
                bw.Write((uint)8);

                // IFD at offset 8: 9 entries (2 + 9*12 + 4 = 114 bytes -> ends at 122)
                const uint bpsOffset = 122;   // 6 bytes (3 x ushort = 8,8,8)
                const uint stripOffset = 128; // 12 bytes (2x2x3 RGB pixels)
                bw.Write((ushort)9);

                void WriteTag(ushort tag, ushort type, uint count, uint val)
                {
                    bw.Write(tag); bw.Write(type); bw.Write(count); bw.Write(val);
                }

                WriteTag(256, 4, 1, 2);           // ImageWidth = 2
                WriteTag(257, 4, 1, 2);           // ImageLength = 2
                WriteTag(258, 3, 3, bpsOffset);   // BitsPerSample = [8,8,8]
                WriteTag(259, 3, 1, 1);           // Compression = None
                WriteTag(262, 3, 1, 2);           // PhotometricInterpretation = RGB
                WriteTag(273, 4, 1, stripOffset); // StripOffsets
                WriteTag(277, 3, 1, 3);           // SamplesPerPixel = 3
                WriteTag(278, 4, 1, 2);           // RowsPerStrip = 2
                WriteTag(279, 4, 1, 12);          // StripByteCounts = 12
                bw.Write((uint)0);                // Next IFD = 0

                // BitsPerSample values (offset 122)
                bw.Write((ushort)8); bw.Write((ushort)8); bw.Write((ushort)8);
                // 2x2 RGB pixels (offset 128): pure red (255,0,0), green, blue, white
                bw.Write(new byte[] { 255, 0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255 });

                File.WriteAllBytes(tifPath, ms.ToArray());
            }

            var ok = HaGemiSerial.App.Services.BackgroundImageLoader.TryDecodePixelsWithWic(
                tifPath, 1920, out var w, out var h, out var bgra);
            Assert.True(ok);
            Assert.Equal(2, w);
            Assert.Equal(2, h);
            Assert.Equal(2 * 2 * 4, bgra.Length);
            // Pixel 0 (RGB 255,0,0) -> BGRA (0,0,255,255)
            Assert.Equal(0, bgra[0]);
            Assert.Equal(0, bgra[1]);
            Assert.Equal(255, bgra[2]);
            Assert.Equal(255, bgra[3]);
        }
        finally
        {
            try { tmpDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AutoOpenOnStartup_PersistsPreferenceAndConnectsSavedPortOnStartup()
    {
        var profile = Directory.CreateTempSubdirectory("hagemi-autoopen-v0230-");
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            var port1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock LB", IsMock = true };
            var port2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "Mock 2M", IsMock = true };

            // 1. User selects MOCK-2M, enables AutoOpenOnStartup, and closes app
            await using (var vm1 = new MainWindowViewModel([port1, port2]))
            {
                vm1.SidebarSelectedPort = port2;
                vm1.SidebarSession.AutoOpenOnStartup = true;
                vm1.ShutdownUiOnMainThread();
            }

            // 2. On next launch, preferred port is restored to MOCK-2M and TryAutoOpenStartupPortAsync opens it
            await using (var vm2 = new MainWindowViewModel([port1, port2]))
            {
                Assert.True(vm2.CurrentSettings.DefaultPortSettings.AutoOpenOnStartup);
                Assert.Equal("MOCK-2M", vm2.CurrentSettings.DefaultPortSettings.PortName);
                Assert.Equal("MOCK-2M", vm2.SidebarSelectedPort?.PortName);

                var opened = await vm2.TryAutoOpenStartupPortAsync();
                Assert.True(opened);
                Assert.NotNull(vm2.ActiveSession);
                Assert.True(vm2.ActiveSession!.IsConnected);
                Assert.Equal("MOCK-2M", vm2.ActiveSession.SelectedPort?.PortName);
            }

            // 3. If saved port is unplugged, TryAutoOpenStartupPortAsync must NOT randomly open another port
            await using (var vm3 = new MainWindowViewModel([port1]))
            {
                var opened = await vm3.TryAutoOpenStartupPortAsync();
                Assert.False(opened);
                Assert.Null(vm3.ActiveSession);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            try { profile.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void CustomConfigDirectoryAndBackgroundCropSettings_PersistAndClampCorrectly()
    {
        var root = Directory.CreateTempSubdirectory("hagemi-cfgdir-v0232-");
        try
        {
            var initialDir = Path.Combine(root.FullName, "initial");
            var customDir = Path.Combine(root.FullName, "custom");
            var pointerFile = Path.Combine(root.FullName, "config-dir.txt");

            var store = new AppConfigStore(initialDir);
            var settings = AppSettings.CreateDefault() with
            {
                BackgroundImageCropX = 0.25,
                BackgroundImageCropY = 0.15,
                BackgroundImageCropW = 0.50,
                BackgroundImageCropH = 0.60,
                BackgroundImageCropAspect = "16:9",
            };

            store.SetDataDirectory(customDir, settings, pointerFile);
            Assert.Equal(Path.Combine(customDir, "settings.json"), store.SettingsFilePath);
            Assert.Equal(customDir, AppConfigStore.ReadCustomDirectoryPointer(pointerFile));
            Assert.True(File.Exists(Path.Combine(customDir, "settings.json")));

            var reloaded = store.Load();
            Assert.Equal(0.25, reloaded.BackgroundImageCropX, 3);
            Assert.Equal(0.15, reloaded.BackgroundImageCropY, 3);
            Assert.Equal(0.50, reloaded.BackgroundImageCropW, 3);
            Assert.Equal(0.60, reloaded.BackgroundImageCropH, 3);
            Assert.Equal("16:9", reloaded.BackgroundImageCropAspect);

            // Reset to default removes pointer file cleanly
            store.SetDataDirectory(null, null, pointerFile);
            Assert.Null(AppConfigStore.ReadCustomDirectoryPointer(pointerFile));
        }
        finally
        {
            try { root.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClosedLoopAuditFixes_ConfigReload_ImportSettings_LiveReconfigure_LogReset_AndAutoReplySync_Work()
    {
        var root = Directory.CreateTempSubdirectory("hagemi-audit-v0233-");
        var savedEnv = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        try
        {
            // 1. SetDataDirectory returns true when target already has settings.json and does NOT overwrite it
            var dirA = Path.Combine(root.FullName, "dirA");
            var dirB = Path.Combine(root.FullName, "dirB");
            var ptr = Path.Combine(root.FullName, "ptr.txt");
            var storeB = new AppConfigStore(dirB);
            storeB.Save(AppSettings.CreateDefault() with { RingBufferSizeMb = 2, ThemePreset = "VS Code Light+" });

            var storeA = new AppConfigStore(dirA);
            var hadExisting = storeA.SetDataDirectory(dirB, AppSettings.CreateDefault() with { RingBufferSizeMb = 128 }, ptr);
            Assert.True(hadExisting);
            var loadedB = storeA.Load();
            Assert.Equal(2, loadedB.RingBufferSizeMb); // 1..256 clamp aligned!
            Assert.Equal("VS Code Light+", loadedB.ThemePreset);

            // 2. ImportAllSettingsFromFileAsync preserves imported layout & RingBufferSizeMb without clobbering
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", dirA);
            var importFile = Path.Combine(root.FullName, "import.json");
            var toImport = AppSettings.CreateDefault() with
            {
                RingBufferSizeMb = 3,
                IsTxPaneHidden = true,
                TxPaneHeight = 210,
                LeftDrawerWidth = 340,
                ShowTimestamp = false,
                PortAliases = new Dictionary<string, string> { ["com16"] = "DebugMCU" },
            };
            await File.WriteAllTextAsync(importFile, AppConfigStore.ExportSettingsJson(toImport));

            var mock1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock LB", IsMock = true };
            await using var vm = new MainWindowViewModel([mock1]);
            await vm.ImportAllSettingsFromFileAsync(importFile);
            Assert.Equal(3, vm.RingBufferSizeMb);
            Assert.True(vm.IsTxPaneHidden);
            Assert.Equal(210, vm.TxPaneHeight);
            Assert.Equal(340, vm.SidebarWidth);
            Assert.True(vm.CurrentSettings.PortAliases.TryGetValue("COM16", out var alias));
            Assert.Equal("DebugMCU", alias);

            // 3. AutoReplyRule edits apply live to AutoResponderService without clicking Apply
            vm.Protocols.AddAutoReplyRule();
            var rule = vm.Protocols.AutoReplyRules.Last();
            rule.UseScript = false;
            Assert.False(rule.IsEnabled);
            rule.IsEnabled = true;
            rule.MatchPattern = "LIVE_PING";
            rule.ReplyPayload = "LIVE_PONG";
            var liveActions = vm.Services.AutoResponder.EvaluateRxFrame("LIVE_PING\r\n"u8);
            Assert.Single(liveActions);

            // 4. Open session -> live port settings update -> history popover closes on Terminal/Focus mode -> Stop logging clears ActiveLogFilePath
            vm.SidebarSelectedPort = mock1;
            await vm.SidebarToggleConnectionAsync();
            var doc = vm.ActiveSession!;
            Assert.True(doc.IsConnected);

            doc.IsHistoryPopoverOpen = true;
            doc.ToggleTerminalModeCommand.Execute(null);
            Assert.True(doc.IsTerminalMode);
            Assert.False(doc.IsHistoryPopoverOpen);
            doc.ToggleTerminalModeCommand.Execute(null);

            doc.IsHistoryPopoverOpen = true;
            vm.ToggleFocusModeCommand.Execute(null);
            Assert.False(doc.IsHistoryPopoverOpen);
            vm.ToggleFocusModeCommand.Execute(null);

            var log1 = Path.Combine(root.FullName, "first.log");
            var log2 = Path.Combine(root.FullName, "second.log");
            doc.LogFilePath = log1;
            await doc.ToggleDiskLoggingAsync();
            Assert.True(doc.IsLoggingToDisk);
            Assert.Equal(log1, doc.ActiveLogFilePath);

            await doc.ToggleDiskLoggingAsync();
            Assert.False(doc.IsLoggingToDisk);
            Assert.Equal(string.Empty, doc.ActiveLogFilePath);

            doc.LogFilePath = log2;
            Assert.Contains("second.log", doc.LogTextPathDisplay, StringComparison.OrdinalIgnoreCase);

            // Live BaudRate & AutoReconnect update propagates to SerialSession settings without error
            doc.BaudRate = 921600;
            doc.AutoReconnect = false;
            await Task.Delay(50);
            Assert.Equal(string.Empty, doc.ConnectionErrorText);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", savedEnv);
            try { root.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public void PlotExtractor_ScanfJsonAndConfigurablePointsWindow_WorkEndToEnd()
    {
        // 1. C scanf mode with suppressed %*s/%*d, named %{Temp:f}, %lf, and %x hex
        var scanfCfg = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Scanf,
            ScanfFormat = "[%*s] SEQ=%*d TEMP=%{Temp:f}C VOLT=%{Volt:lf}V ERR=0x%{Code:x}",
            MaxPoints = 100,
            ShowPointMarkers = true,
            PointMarkerRadius = 3.5,
        };
        var (scanfPts, scanfErr) = PlotExtractorEngine.TestExtract(
            scanfCfg,
            "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V ERR=0x1A");
        Assert.Null(scanfErr);
        Assert.Equal(3, scanfPts.Count);
        Assert.Equal("Temp", scanfPts[0].Name);
        Assert.Equal(25.42, scanfPts[0].Value, 3);
        Assert.Equal("Volt", scanfPts[1].Name);
        Assert.Equal(3.301, scanfPts[1].Value, 3);
        Assert.Equal("Code", scanfPts[2].Name);
        Assert.Equal(26.0, scanfPts[2].Value, 3);

        // 2. JSON nested dot-path & auto numeric leaf extraction
        var jsonCfg = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Json,
            JsonPaths = "temp, imu.pitch, arr[1]",
            ChannelNames = "Temp, Pitch, Second",
        };
        var (jsonPts, jsonErr) = PlotExtractorEngine.TestExtract(
            jsonCfg,
            """[RX] {"temp": 26.5, "imu": {"pitch": -4.25}, "arr": [10, 42.5]}""");
        Assert.Null(jsonErr);
        Assert.Equal(3, jsonPts.Count);
        Assert.Equal(("Temp", 26.5), jsonPts[0]);
        Assert.Equal(("Pitch", -4.25), jsonPts[1]);
        Assert.Equal(("Second", 42.5), jsonPts[2]);

        // 3. PlotDataBuffer configurable maxPoints window slices to latest N samples
        var buf = new PlotDataBuffer();
        for (var i = 1; i <= 50; i++) buf.FeedNamedValue("CH1", i);
        var pool = new List<ReusablePlotSeries>();
        var chCount = buf.SnapshotInto(pool, maxPoints: 10, out var minV, out var maxV);
        Assert.Equal(1, chCount);
        Assert.Equal(10, pool[0].Count);
        Assert.Equal(41.0, pool[0].Buffer[0], 3);
        Assert.Equal(50.0, pool[0].Buffer[9], 3);
        Assert.Equal(41.0, minV, 3);
        Assert.Equal(50.0, maxV, 3);

        // 4. PlotterHeight & PlotExtractor display fields survive export/import round-trip
        var settings = AppSettings.CreateDefault() with
        {
            PlotterHeight = 290.0,
            PlotExtractor = scanfCfg,
        };
        var roundTrip = AppConfigStore.ImportSettingsJson(AppConfigStore.ExportSettingsJson(settings));
        Assert.Equal(290.0, roundTrip.PlotterHeight, 1);
        Assert.Equal(PlotExtractMode.Scanf, roundTrip.PlotExtractor.Mode);
        Assert.Equal(100, roundTrip.PlotExtractor.MaxPoints);
        Assert.True(roundTrip.PlotExtractor.ShowPointMarkers);
        Assert.Equal(3.5, roundTrip.PlotExtractor.PointMarkerRadius, 2);
    }
}
