using System.Text;
using Avalonia.Media;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.Core.Abstractions;
using HaGemiSerial.Core.Buffers;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Mock;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Core.Sessions;
using HaGemiSerial.Core.Terminal;
using HaGemiSerial.Protocols;
using HaGemiSerial.Protocols.Checksums;
using HaGemiSerial.Protocols.Escaping;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class ArchitectureRefactoringTests
{
    private sealed class CustomSchemeTransportProvider(string prefix) : ISerialTransportProvider
    {
        public int CreatedCount { get; private set; }

        public bool CanCreate(SerialTransportCreationContext context) =>
            context.Port?.PortName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true;

        public ISerialTransport Create(SerialTransportCreationContext context)
        {
            CreatedCount++;
            return new MockSerialTransport(new MockSerialOptions
            {
                PortName = context.Port?.PortName ?? "CUSTOM",
                Preset = MockThroughputPreset.LoopbackOnly,
                EnableLoopback = true,
            });
        }
    }

    private sealed class CountingRxFrameProcessor : ISessionFrameProcessor
    {
        private int _framesSeen;
        public int FramesSeen => Volatile.Read(ref _framesSeen);

        public void ProcessRxFrame(ReadOnlySpan<byte> frame, in SessionFrameContext context)
        {
            if (!frame.IsEmpty)
            {
                Interlocked.Increment(ref _framesSeen);
            }
        }
    }

    [Fact]
    public void SerialTransportRegistry_ResolvesPluggableProviderByPriority()
    {
        var customProvider = new CustomSchemeTransportProvider("TCP://");
        var registry = new SerialTransportRegistry()
            .Register(customProvider)
            .Register(new MockSerialTransportProvider());

        var tcpPort = new SerialPortInfo { PortName = "TCP://127.0.0.1:9000", FriendlyName = "TCP Bridge" };
        var transport = registry.CreateTransport(new SerialTransportCreationContext(tcpPort));

        Assert.NotNull(transport);
        Assert.Equal(1, customProvider.CreatedCount);
        Assert.Equal("TCP://127.0.0.1:9000", transport.PortName);
    }

    [Fact]
    public async Task CustomSessionFrameProcessor_ReceivesRxFramesThroughPipeline()
    {
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        var profile = Directory.CreateTempSubdirectory("hagemi-arch-proc-");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            var mockPort = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback", IsMock = true };
            var services = AppServices.CreateDefault([mockPort]);
            var counter = new CountingRxFrameProcessor();
            services.CustomFrameProcessors.Add(counter);

            await using var ws = new MainWindowViewModel(services);
            ws.AddNewSession();
            var doc = ws.ActiveSession!;
            doc.SelectedPort = mockPort;
            await doc.ToggleConnectionAsync();

            await doc.SendCustomPayloadAsync("PING", isHex: false, enableEscape: false, lineEnding: "CRLF", checksumMode: "None");
            await Task.Delay(300);

            Assert.True(counter.FramesSeen >= 1, $"Expected custom RX processor to observe >=1 frame, got {counter.FramesSeen}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public void CommandPaletteViewModel_RegistersFiltersNavigatesAndExecutes()
    {
        var executed = string.Empty;
        var palette = new CommandPaletteViewModel();
        palette.Register("Connect Port", "Alt+O", () => executed = "connect");
        palette.Register("Clear Terminal", "", () => executed = "clear");
        palette.Register("Toggle Theme", "", () => executed = "theme");

        palette.Open();
        Assert.True(palette.IsOpen);
        Assert.Equal(3, palette.FilteredCommands.Count);
        Assert.True(palette.FilteredCommands[0].IsSelected);

        palette.MoveSelection(+1);
        Assert.True(palette.FilteredCommands[1].IsSelected);

        palette.Query = "theme";
        Assert.Single(palette.FilteredCommands);
        palette.ExecuteSelected();
        Assert.False(palette.IsOpen);
        Assert.Equal("theme", executed);
    }

    [Fact]
    public void ToastService_BoundsQueueToFive_AndDisposesCleanly()
    {
        using var toasts = new ToastService();
        for (var i = 1; i <= 7; i++)
        {
            toasts.Show($"Msg {i}");
        }

        Assert.Equal(5, toasts.Toasts.Count);
        Assert.Equal("Msg 3", toasts.Toasts[0].Message);
        Assert.Equal("Msg 7", toasts.Toasts[^1].Message);

        toasts.Dismiss(toasts.Toasts[0]);
        Assert.Equal(4, toasts.Toasts.Count);
    }

    [Fact]
    public void SidebarActivityParser_SupportsNumericAndEnumNames()
    {
        Assert.True(SidebarActivityParser.TryParse("5", out var byNum));
        Assert.Equal(SidebarActivity.Settings, byNum);

        Assert.True(SidebarActivityParser.TryParse("Protocols", out var byName));
        Assert.Equal(SidebarActivity.Protocols, byName);

        Assert.False(SidebarActivityParser.TryParse("999", out _));
    }

    [Fact]
    public async Task ImportAllSettings_MapsTimestampAndRefreshCapLabelsAccurately()
    {
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        var profile = Directory.CreateTempSubdirectory("hagemi-arch-import-");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            var exportFile = Path.Combine(profile.FullName, "export.json");
            var exported = AppConfigStore.ExportSettingsJson(AppSettings.CreateDefault() with
            {
                EncodingName = "gbk",
                TimestampFormat = "full",
                RefreshFpsCap = 60,
            });
            await File.WriteAllTextAsync(exportFile, exported);

            await using var ws = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback", IsMock = true },
            ]);

            await ws.ImportAllSettingsFromFileAsync(exportFile);

            Assert.Equal("GBK / GB18030", ws.Display.DisplayEncoding);
            Assert.Equal("2026-02-14 10:04:05.123", ws.Display.TimestampFormat);
            Assert.Equal("60 / 秒", ws.Display.RefreshCap);
            Assert.Equal(60, ws.CurrentSettings.RefreshFpsCap);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            profile.Delete(recursive: true);
        }
    }

    private sealed class CustomMagicChecksumAlgorithm : IChecksumAlgorithm
    {
        public string Name => "Test-Magic8";
        public int OutputLength => 1;

        public void Compute(ReadOnlySpan<byte> input, Span<byte> destination)
        {
            byte acc = 0x5A;
            for (var i = 0; i < input.Length; i++) acc ^= input[i];
            destination[0] = acc;
        }
    }

    [Fact]
    public void ChecksumCalculator_SupportsPluggableIChecksumAlgorithmRegistration()
    {
        ChecksumCalculator.Register(new CustomMagicChecksumAlgorithm());

        Assert.Contains("Test-Magic8", ChecksumCalculator.SupportedModes);
        Assert.Equal(1, ChecksumCalculator.GetChecksumByteLength("Test-Magic8"));

        byte[] payload = [0x01, 0x02, 0x03];
        var withCrc = ChecksumCalculator.AppendChecksum(payload, "Test-Magic8");
        Assert.Equal(4, withCrc.Length);
        Assert.Equal((byte)(0x5A ^ 0x01 ^ 0x02 ^ 0x03), withCrc[^1]);
        Assert.True(ChecksumCalculator.VerifyChecksum(withCrc, "Test-Magic8"));

        withCrc[^1] ^= 0xFF;
        Assert.False(ChecksumCalculator.VerifyChecksum(withCrc, "Test-Magic8"));
    }

    [Fact]
    public void TerminalSearchEngine_StripsAnsiAndHonorsPausedFrozenSequence()
    {
        var rb = new SlabRingBuffer(16, 4096, 2);
        rb.Append(Encoding.UTF8.GetBytes("\x1b[32mO\x1b[0mK_BOOT"), FrameDirection.Rx, 100);
        rb.Append(Encoding.UTF8.GetBytes("SENSOR_READY"), FrameDirection.Rx, 200);

        // Snapshot pause window right after 2 lines
        var pausedStats = rb.GetStats();
        Assert.Equal(2, pausedStats.Count);

        // Append more frames while paused (must NOT leak into paused search)
        rb.Append(Encoding.UTF8.GetBytes("LATE_OK_BOOT"), FrameDirection.Rx, 300);

        var ansiHits = TerminalSearchEngine.SearchRingBuffer(
            rb, "OK_BOOT", isHexMode: false, stripAnsi: true, Encoding.UTF8,
            isPaused: true, frozenFirstSeq: pausedStats.FirstSequenceId, totalLines: pausedStats.Count,
            maxScanRows: 1000, span => PayloadCodec.ToSpacedHex(span));

        Assert.Single(ansiHits);
        Assert.Equal(0, ansiHits[0]);

        var latePausedHits = TerminalSearchEngine.SearchRingBuffer(
            rb, "LATE_OK_BOOT", isHexMode: false, stripAnsi: true, Encoding.UTF8,
            isPaused: true, frozenFirstSeq: pausedStats.FirstSequenceId, totalLines: pausedStats.Count,
            maxScanRows: 1000, span => PayloadCodec.ToSpacedHex(span));

        Assert.Empty(latePausedHits);
    }

    [Fact]
    public void TerminalSearchEngine_ExportsVt100ScreenBufferTextCleanly()
    {
        var vt = new Vt100ScreenBuffer(cols: 40, rows: 10);
        vt.FeedText("Line 1\r\n\x1b[31mError 42\x1b[0m\r\n");

        var exported = TerminalSearchEngine.ExportVt100ScreenText(vt);
        Assert.Contains("Line 1", exported);
        Assert.Contains("Error 42", exported);
    }

    [Fact]
    public async Task DisplayMarksAndTimestampColor_UpdateCurrentSettingsAndNotifyImmediately()
    {
        var saved = Environment.GetEnvironmentVariable("HAGEMISERIAL_DATA_DIR");
        var profile = Directory.CreateTempSubdirectory("hagemi-display-live-");
        Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", profile.FullName);
        try
        {
            await using var ws = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback", IsMock = true },
            ]);

            var observedTxMarks = new List<string>();
            var observedRxMarks = new List<string>();
            var observedTsColors = new List<string>();
            void Handler(object? _, EventArgs __)
            {
                observedTxMarks.Add(ws.CurrentSettings.TxMark);
                observedRxMarks.Add(ws.CurrentSettings.RxMark);
                observedTsColors.Add(ws.CurrentSettings.TimestampColorHex);
            }

            ThemeService.ThemeUpdated += Handler;
            try
            {
                ws.Display.TxMark = "[T]";
                ws.Display.RxMark = "[R]";
                ws.Appearance.TimestampColorHex = "#FF8C42";
            }
            finally
            {
                ThemeService.ThemeUpdated -= Handler;
            }

            Assert.Equal("[T]", ws.CurrentSettings.TxMark);
            Assert.Equal("[R]", ws.CurrentSettings.RxMark);
            Assert.Equal("#FF8C42", ws.CurrentSettings.TimestampColorHex);
            Assert.Contains("[T]", observedTxMarks);
            Assert.Contains("[R]", observedRxMarks);
            Assert.Contains("#FF8C42", observedTsColors);

            // Clearing to empty should persist cleanly without turning into null
            ws.Display.TxMark = string.Empty;
            ws.Appearance.TimestampColorHex = string.Empty;
            ws.SaveAllSettings();

            var reloaded = new AppConfigStore(profile.FullName).Load();
            Assert.Equal(string.Empty, reloaded.TxMark);
            Assert.Equal("[R]", reloaded.RxMark);
            Assert.Equal(string.Empty, reloaded.TimestampColorHex);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HAGEMISERIAL_DATA_DIR", saved);
            profile.Delete(recursive: true);
        }
    }

    [Fact]
    public void VirtualTerminalControl_ResolveAdaptiveColor_HonorsCustomTimestampColorsInDarkAndLightThemes()
    {
        // Custom colors must be honored in both dark and light themes (including bright custom hues)
        Assert.Equal(Color.Parse("#FF8C42"), VirtualTerminalControl.ResolveAdaptiveColor("#FF8C42", "#6A9955", isDark: true, darkDefaultHex: "#6A9955"));
        Assert.Equal(Color.Parse("#FFD700"), VirtualTerminalControl.ResolveAdaptiveColor("#FFD700", "#2D7A31", isDark: false, darkDefaultHex: "#6A9955"));

        // Untouched dark default adapts automatically to light theme fallback
        Assert.Equal(Color.Parse("#2D7A31"), VirtualTerminalControl.ResolveAdaptiveColor("#6A9955", "#2D7A31", isDark: false, darkDefaultHex: "#6A9955"));

        // Empty or incomplete hex input falls back cleanly to theme default
        Assert.Equal(Color.Parse("#6A9955"), VirtualTerminalControl.ResolveAdaptiveColor("", "#6A9955", isDark: true, darkDefaultHex: "#6A9955"));
        Assert.Equal(Color.Parse("#2D7A31"), VirtualTerminalControl.ResolveAdaptiveColor("#FF", "#2D7A31", isDark: false, darkDefaultHex: "#6A9955"));
    }
}
