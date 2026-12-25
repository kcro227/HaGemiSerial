using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Framing;
using HaGemiSerial.Core.Highlighting;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Routing;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class ChannelSplitRoutingTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
    private static void Render(Control control, int width = 640, int height = 360)
    {
        control.Measure(new Size(width, height));
        control.Arrange(new Rect(0, 0, width, height));
        using var target = new RenderTargetBitmap(new PixelSize(width, height));
        target.Render(control);
    }

    [Fact]
    public void ChannelRuleRouter_RoutesCatchAllAndMultiplePanesIndependently()
    {
        var router = new ChannelRuleRouter();
        router.UpdatePanes(
        [
            new ChannelPaneConfig
            {
                Rules =
                [
                    new ChannelRouteRule { Pattern = "ERROR", MatchMode = ChannelRuleMatchMode.PlainText },
                    new ChannelRouteRule { Pattern = @"^CRIT_\d+$", MatchMode = ChannelRuleMatchMode.Regex, CaseSensitive = true },
                    new ChannelRouteRule { Pattern = "IGNORED", IsEnabled = false },
                ],
            },
            new ChannelPaneConfig
            {
                Rules =
                [
                    new ChannelRouteRule { Pattern = "TIMEOUT", MatchMode = ChannelRuleMatchMode.PlainText },
                ],
            },
        ]);

        // Normal data -> #1 only
        Assert.True(router.MatchesCatchAll("INFO heartbeat ok"));
        Assert.False(router.MatchesPane(0, "INFO heartbeat ok"));
        Assert.False(router.MatchesPane(1, "INFO heartbeat ok"));

        // Disabled rule stays in #1
        Assert.True(router.MatchesCatchAll("IGNORED line"));
        Assert.False(router.MatchesPane(0, "IGNORED line"));

        // #2 match
        Assert.False(router.MatchesCatchAll("error disk full"));
        Assert.True(router.MatchesPane(0, "error disk full"));
        Assert.False(router.MatchesPane(1, "error disk full"));

        // Case-sensitive regex on #2
        Assert.True(router.MatchesPane(0, "CRIT_42"));
        Assert.True(router.MatchesCatchAll("crit_42"));

        // Overlap: matches BOTH #2 and #3, excluded from #1
        Assert.False(router.MatchesCatchAll("ERROR TIMEOUT"));
        Assert.True(router.MatchesPane(0, "ERROR TIMEOUT"));
        Assert.True(router.MatchesPane(1, "ERROR TIMEOUT"));

        // Out-of-range pane index safely returns false
        Assert.False(router.MatchesPane(99, "ERROR"));
    }

    [Fact]
    public void ChannelRuleRouter_EmptyPaneMatchesNothing_AndInvalidRegexValidatesCleanly()
    {
        Assert.True(ChannelRuleRouter.ValidatePattern(@"^ERR_\d+$", ChannelRuleMatchMode.Regex, false, out var okErr));
        Assert.Null(okErr);
        Assert.False(ChannelRuleRouter.ValidatePattern("[unclosed", ChannelRuleMatchMode.Regex, false, out var badErr));
        Assert.False(string.IsNullOrWhiteSpace(badErr));

        var router = new ChannelRuleRouter();
        router.UpdatePanes([new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "[unclosed", MatchMode = ChannelRuleMatchMode.Regex }] }]);
        Assert.True(router.MatchesCatchAll("anything"));
        Assert.False(router.MatchesPane(0, "anything"));
    }

    [Fact]
    public void PortProfile_SplitChannels_JsonRoundTripAndLegacyMissingFieldCompatibility()
    {
        var legacyJson = """{"port":{"portName":"COM5","baudRate":115200},"framing":{"mode":"Newline"}}""";
        var legacy = JsonSerializer.Deserialize<PortProfile>(legacyJson, JsonOptions);
        Assert.NotNull(legacy);
        Assert.Null(legacy!.SplitChannels);

        var profile = new PortProfile
        {
            SplitChannels = new SessionSplitChannelsConfig
            {
                IsEnabled = true,
                IsVertical = true,
                Panes =
                [
                    new ChannelPaneConfig
                    {
                        Title = "Errors",
                        Rules = [new ChannelRouteRule { Pattern = "ERR", MatchMode = ChannelRuleMatchMode.PlainText, CaseSensitive = true }],
                    },
                ],
            },
        };

        var json = JsonSerializer.Serialize(profile, JsonOptions);
        var restored = JsonSerializer.Deserialize<PortProfile>(json, JsonOptions);

        Assert.NotNull(restored?.SplitChannels);
        Assert.True(restored!.SplitChannels!.IsEnabled);
        Assert.True(restored.SplitChannels.IsVertical);
        var pane = Assert.Single(restored.SplitChannels.Panes);
        Assert.Equal("Errors", pane.Title);
        var rule = Assert.Single(pane.Rules);
        Assert.Equal("ERR", rule.Pattern);
        Assert.True(rule.CaseSensitive);
    }

    [Fact]
    public Task VirtualTerminalControl_SplitChannels_RouteCorrectly_FillViewport_AndIgnoreHighlightFilters() => HeadlessTest.RunAsync(() =>
    {
        var ring = new SlabRingBuffer(1024, 65536, 2);
        ring.Append("──── bookmark ────\n"u8, FrameDirection.System, 1);
        for (var i = 0; i < 300; i++)
        {
            var text = (i % 10) switch
            {
                0 => $"ERR fault {i}\n",
                3 => $"WARN check {i}\n",
                _ => $"INFO ok {i}\n",
            };
            ring.Append(Encoding.UTF8.GetBytes(text), FrameDirection.Rx, i + 2);
        }

        // Deliberately configure an aggressive HighlightEngine FILTER rule that matches NOTHING.
        // Split-channel mode MUST ignore HighlightEngine filters completely!
        var highlight = new HighlightEngine();
        highlight.UpdateRules([new HighlightRule { Pattern = "NEVER_MATCHES_ANYTHING", Kind = HighlightRuleKind.Filter, IsEnabled = true }]);

        var router = new ChannelRuleRouter();
        router.UpdatePanes(
        [
            new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "ERR" }] },
            new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "WARN" }] },
        ]);

        TerminalViewportMetrics? m1 = null, m2 = null, m3 = null;
        var pane1 = new VirtualTerminalControl { ShowTimestamp = false };
        var pane2 = new VirtualTerminalControl { ShowTimestamp = false };
        var pane3 = new VirtualTerminalControl { ShowTimestamp = false };
        pane1.ViewportChanged += (_, m) => m1 = m;
        pane2.ViewportChanged += (_, m) => m2 = m;
        pane3.ViewportChanged += (_, m) => m3 = m;

        pane1.SetChannelRouteFilter(router, 0);
        pane2.SetChannelRouteFilter(router, 1);
        pane3.SetChannelRouteFilter(router, 2);
        pane1.Attach(ring, highlight);
        pane2.Attach(ring, highlight);
        pane3.Attach(ring, highlight);

        Render(pane1, 400, 320);
        Render(pane2, 400, 320);
        Render(pane3, 400, 320);

        // 1 system + 240 INFO = 241 in #1; 30 ERR in #2; 30 WARN in #3
        Assert.Equal(241, m1?.TotalLines);
        Assert.Equal(30, m2?.TotalLines);
        Assert.Equal(30, m3?.TotalLines);

        // Each pane fills its viewport
        Assert.True(pane1.RenderedRowCount >= m1!.Value.VisibleLines);
        Assert.True(pane2.RenderedRowCount >= m2!.Value.VisibleLines);
        Assert.True(pane3.RenderedRowCount >= m3!.Value.VisibleLines);

        // System line is at row 0 of #1 only
        pane1.SetScrollOffset(0);
        Render(pane1, 400, 320);
        Assert.Equal(0, pane1.HitTestCell(new Point(20, 6)).Item1);

        pane2.SetScrollOffset(0);
        Render(pane2, 400, 320);
        Assert.Equal(1, pane2.HitTestCell(new Point(20, 6)).Item1); // first ERR is raw row 1 (after system row 0)

        pane3.SetScrollOffset(0);
        Render(pane3, 400, 320);
        Assert.Equal(4, pane3.HitTestCell(new Point(20, 6)).Item1); // first WARN is raw row 4

        // Live rule update immediately reroutes data between #1 and #2
        router.UpdatePanes(
        [
            new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "ERR" }, new ChannelRouteRule { Pattern = "INFO" }] },
            new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "WARN" }] },
        ]);
        Render(pane1, 400, 320);
        Render(pane2, 400, 320);
        Assert.Equal(1, pane1.RenderedRowCount); // only system row remains in #1
        Assert.True(pane2.RenderedRowCount >= m2.Value.VisibleLines);

        pane1.SetChannelRouteFilter(null, -1);
        pane2.SetChannelRouteFilter(null, -1);
        pane3.SetChannelRouteFilter(null, -1);
        pane1.Attach(null, null);
        pane2.Attach(null, null);
        pane3.Attach(null, null);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task SessionDocumentViewModel_ChannelCommands_And_ProfileRoundTrip_Work()
    {
        var registry = new SerialTransportRegistry();
        registry.Register(new MockSerialTransportProvider());
        var deps = new SessionDependencies(
            registry,
            new HighlightEngine(),
            null,
            new AvaloniaDialogService(),
            new System.Collections.ObjectModel.ObservableCollection<SerialPortInfo>(),
            [],
            _ => { },
            _ => { });
        await using var vm = new SessionDocumentViewModel(
            new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock", IsMock = true },
            new SerialPortSettings { PortName = "MOCK-LB", BaudRate = 115200 },
            new FramingOptions(),
            1,
            deps);

        // Toggle requires non-draft session
        vm.IsDraft = false;
        vm.ToggleSplitChannels();
        Assert.True(vm.IsSplitChannelsEnabled);
        Assert.True(vm.ShowSplitChannels);
        var p2 = Assert.Single(vm.ChannelPanes);
        Assert.Equal("#2", p2.BadgeText);
        p2.PrimaryPattern = "TEMP";

        vm.AddChannelPane();
        Assert.Equal(2, vm.ChannelPanes.Count);
        Assert.Equal("#3", vm.ChannelPanes[1].BadgeText);
        vm.ChannelPanes[1].PrimaryPattern = "ERR";
        vm.ToggleSplitChannelsOrientation();
        Assert.True(vm.IsSplitChannelsVertical);

        // Router reflects independent rules
        Assert.True(vm.ChannelRouter.MatchesPane(0, "TEMP=25"));
        Assert.True(vm.ChannelRouter.MatchesPane(1, "ERR 1"));
        Assert.True(vm.ChannelRouter.MatchesCatchAll("OK"));
        Assert.False(vm.ChannelRouter.MatchesCatchAll("TEMP=25"));

        // Save and restore config
        var cfg = vm.BuildSplitChannelsConfig();
        vm.RemoveChannelPane(vm.ChannelPanes[0]);
        Assert.Single(vm.ChannelPanes);
        Assert.Equal("#2", vm.ChannelPanes[0].BadgeText); // renumbered cleanly!

        vm.ApplySplitChannelsConfig(cfg);
        Assert.True(vm.IsSplitChannelsEnabled);
        Assert.True(vm.IsSplitChannelsVertical);
        Assert.Equal(2, vm.ChannelPanes.Count);
        Assert.Equal("TEMP", vm.ChannelPanes[0].PrimaryPattern);
        Assert.Equal("ERR", vm.ChannelPanes[1].PrimaryPattern);

        // Interactive terminal mode hides split channels cleanly
        vm.IsTerminalMode = true;
        Assert.False(vm.ShowSplitChannels);
        vm.IsTerminalMode = false;
        Assert.True(vm.ShowSplitChannels);

        // Removing the last pane disables split mode
        vm.RemoveChannelPane(vm.ChannelPanes[1]);
        vm.RemoveChannelPane(vm.ChannelPanes[0]);
        Assert.False(vm.IsSplitChannelsEnabled);
        Assert.Empty(vm.ChannelPanes);
    }

    [Fact]
    public async Task SplitChannels_PerPaneFontSize_IsIndependentAndPersistedWithoutRerouting()
    {
        var registry = new SerialTransportRegistry();
        registry.Register(new MockSerialTransportProvider());
        var deps = new SessionDependencies(
            registry,
            new HighlightEngine(),
            null,
            new AvaloniaDialogService(),
            new System.Collections.ObjectModel.ObservableCollection<SerialPortInfo>(),
            [],
            _ => { },
            _ => { });
        await using var vm = new SessionDocumentViewModel(
            new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock", IsMock = true },
            new SerialPortSettings { PortName = "MOCK-LB", BaudRate = 115200 },
            new FramingOptions(),
            1,
            deps);

        vm.IsDraft = false;
        vm.ToggleSplitChannels();
        vm.AddChannelPane();
        var p2 = vm.ChannelPanes[0];
        var p3 = vm.ChannelPanes[1];
        var routerVersionBefore = vm.ChannelRouter.Version;

        // Change #1, #2, #3 independently
        vm.TerminalFontSizeOverride = 12;
        p2.AdjustFontSize(+3, 13);
        p3.AdjustFontSize(-2, 13);

        Assert.Equal(12, vm.ResolveTerminalFontSize(13));
        Assert.Equal(16, p2.ResolveFontSize(13));
        Assert.Equal(11, p3.ResolveFontSize(13));
        Assert.Equal(routerVersionBefore, vm.ChannelRouter.Version); // pure font change must NOT re-run router!

        // Round-trip through JSON
        var json = JsonSerializer.Serialize(new PortProfile { SplitChannels = vm.BuildSplitChannelsConfig() }, JsonOptions);
        var restored = JsonSerializer.Deserialize<PortProfile>(json, JsonOptions);
        Assert.Equal(16, restored!.SplitChannels!.Panes[0].FontSize);
        Assert.Equal(11, restored.SplitChannels.Panes[1].FontSize);

        // Reset #2 only — #1 and #3 stay untouched
        p2.ResetFontSize(13);
        Assert.Equal(12, vm.ResolveTerminalFontSize(13));
        Assert.Equal(13, p2.ResolveFontSize(13));
        Assert.Equal(11, p3.ResolveFontSize(13));
    }

    [Fact]
    public Task VirtualTerminalControl_SplitChannels_RenderIndependentFontSizes() => HeadlessTest.RunAsync(() =>
    {
        var ring = new SlabRingBuffer(128, 16384, 2);
        for (var i = 0; i < 40; i++)
            ring.Append(Encoding.UTF8.GetBytes(i % 2 == 0 ? $"ERR {i}\n" : $"INFO {i}\n"), FrameDirection.Rx, i + 1);

        var router = new ChannelRuleRouter();
        router.UpdatePanes([new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "ERR" }] }]);

        TerminalViewportMetrics? mSmall = null, mLarge = null;
        var pane1 = new VirtualTerminalControl { ShowTimestamp = false };
        var pane2 = new VirtualTerminalControl { ShowTimestamp = false };
        pane1.ViewportChanged += (_, m) => mSmall = m;
        pane2.ViewportChanged += (_, m) => mLarge = m;
        pane1.SetChannelRouteFilter(router, 0);
        pane2.SetChannelRouteFilter(router, 1);
        pane1.Attach(ring, null);
        pane2.Attach(ring, null);

        pane1.ApplyStyle("Consolas", 10, "#1E1E1E", "#E7E7E7", "#569CD6", "#8F8F8F", true);
        pane2.ApplyStyle("Consolas", 24, "#1E1E1E", "#E7E7E7", "#569CD6", "#8F8F8F", true);
        Render(pane1, 400, 300);
        Render(pane2, 400, 300);

        Assert.True(mSmall!.Value.VisibleLines > mLarge!.Value.VisibleLines,
            $"Expected 10px pane ({mSmall.Value.VisibleLines} lines) to fit more lines than 24px pane ({mLarge.Value.VisibleLines} lines)");

        pane1.SetChannelRouteFilter(null, -1);
        pane2.SetChannelRouteFilter(null, -1);
        pane1.Attach(null, null);
        pane2.Attach(null, null);
        return Task.CompletedTask;
    });

    [Fact]
    public Task VirtualTerminalControl_IdleAndPausedRuleChange_RefreshesImmediately_AndCopySkipsHiddenRows() => HeadlessTest.RunAsync(() =>
    {
        var ring = new SlabRingBuffer(128, 16384, 2);
        ring.Append("INFO line 0\n"u8, FrameDirection.Rx, 1);
        ring.Append("ERR line 1\n"u8, FrameDirection.Rx, 2);
        ring.Append("INFO line 2\n"u8, FrameDirection.Rx, 3);
        ring.Append("ERR line 3\n"u8, FrameDirection.Rx, 4);

        var router = new ChannelRuleRouter();
        router.UpdatePanes([new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "ERR" }] }]);

        TerminalViewportMetrics? metrics = null;
        var pane2 = new VirtualTerminalControl { ShowTimestamp = false };
        pane2.ViewportChanged += (_, m) => metrics = m;
        pane2.SetChannelRouteFilter(router, 1);
        pane2.Attach(ring, null);
        Render(pane2, 400, 200);
        Assert.Equal(2, metrics?.TotalLines);

        // SelectAll + GetSelectedText on #2 MUST copy ONLY ERR lines (no hidden INFO lines, no blank lines!)
        pane2.SelectAll();
        var copied = pane2.GetSelectedText();
        Assert.Contains("ERR line 1", copied);
        Assert.Contains("ERR line 3", copied);
        Assert.DoesNotContain("INFO", copied);
        var copiedLines = copied.Split(["\r\n", "\n"], StringSplitOptions.None);
        Assert.Equal(2, copiedLines.Length);

        // Even while PAUSED with no new ring buffer writes, changing rules MUST refresh viewport immediately!
        pane2.IsPaused = true;
        router.UpdatePanes([new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "INFO" }] }]);
        pane2.RefreshFromBuffer();
        Assert.Equal(2, metrics?.TotalLines);

        router.UpdatePanes([new ChannelPaneConfig { Rules = [new ChannelRouteRule { Pattern = "line 3" }] }]);
        pane2.RefreshFromBuffer();
        Assert.Equal(1, metrics?.TotalLines);

        pane2.SetChannelRouteFilter(null, -1);
        pane2.Attach(null, null);
        return Task.CompletedTask;
    });

    [Fact]
    public Task ChannelRulePaneView_RootBackgroundIsTransparent_NoDoubleAlphaOverEditorCard() => HeadlessTest.RunAsync(() =>
    {
        var view = new HaGemiSerial.App.Views.ChannelRulePaneView();
        var rootGrid = Assert.IsType<Grid>(view.Content);
        Assert.Equal(Avalonia.Media.Brushes.Transparent, rootGrid.Background);
        return Task.CompletedTask;
    });
}
