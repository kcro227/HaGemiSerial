using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using Avalonia.Controls.ApplicationLifetimes;

namespace HaGemiSerial.App.Services;

internal enum VisualVerificationScene
{
    Traffic,
    Protocols,
    Plugins,
    Extension,
    DarkEmpty,
    DarkDraft,
    LightDraft,
    SplitDefault,
    SplitResized,
    SplitClosed,
    SplitVertical,
    MultiSplit3Pane,
    FilesEmpty,
    SettingsTheme,
    SettingsCustomColors,
    OceanGlassSettings,
    LiquidGlassSettings,
    VsCodeDarkGlass,
    RoseQuartzGlass,
    PlotterShowcase,
    PlotterAbsoluteTimestamp,
    SplitDropPreview,
    QuickCommands,
    QuickCommandsEditor,
    SplitVerticalTxVisible,
    SplitVerticalTxHidden,
    MeterLoopback,
    LiquidDarkDraft,
    LiquidLightDraft,
    LiquidTerminal,
}

internal sealed class VisualVerificationOptions
{
    private const string DataDirectoryEnvironmentVariable = "HAGEMISERIAL_DATA_DIR";

    private readonly string _dataDirectory;

    private VisualVerificationOptions(
        VisualVerificationScene scene,
        string outputPath,
        string portsPath,
        IReadOnlyList<SerialPortInfo> ports,
        int width,
        int height)
    {
        Scene = scene;
        OutputPath = outputPath;
        PortsPath = portsPath;
        Ports = ports;
        Width = width;
        Height = height;
        _dataDirectory = Path.Combine(Path.GetTempPath(), "HaGemiSerial.VisualVerification", Guid.NewGuid().ToString("N"));
    }

    public VisualVerificationScene Scene { get; }
    public string OutputPath { get; }
    public string PortsPath { get; }
    public IReadOnlyList<SerialPortInfo> Ports { get; }
    public int Width { get; }
    public int Height { get; }

    public static VisualVerificationOptions? Parse(string[] args)
    {
        string? sceneText = null;
        string? outputPath = null;
        string? portsPath = null;
        var hasVerificationArgument = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--capture-scene":
                    hasVerificationArgument = true;
                    sceneText = RequireValue(args, ref i, "--capture-scene");
                    break;
                case "--capture-output":
                    hasVerificationArgument = true;
                    outputPath = RequireValue(args, ref i, "--capture-output");
                    break;
                case "--capture-ports":
                    hasVerificationArgument = true;
                    portsPath = RequireValue(args, ref i, "--capture-ports");
                    break;
            }
        }

        if (!hasVerificationArgument)
        {
            return null;
        }

        var normalizedScene = sceneText?.Replace("-", string.Empty, StringComparison.Ordinal);
        if (!Enum.TryParse<VisualVerificationScene>(normalizedScene, ignoreCase: true, out var scene))
        {
            throw new ArgumentException("Capture scene must be DarkEmpty, DarkDraft, or LightDraft.");
        }

        if (string.IsNullOrWhiteSpace(outputPath) || string.IsNullOrWhiteSpace(portsPath))
        {
            throw new ArgumentException("Capture mode requires --capture-output and --capture-ports.");
        }

        var absolutePortsPath = Path.GetFullPath(portsPath);
        if (!File.Exists(absolutePortsPath))
        {
            throw new FileNotFoundException("The fixed port enumeration file does not exist.", absolutePortsPath);
        }

        var ports = LoadReferencePorts(absolutePortsPath);
        var absoluteOutputPath = Path.GetFullPath(outputPath);
        var outputDirectory = Path.GetDirectoryName(absoluteOutputPath);
        if (string.IsNullOrEmpty(outputDirectory))
        {
            throw new ArgumentException("Capture output must have a parent directory.");
        }

        Directory.CreateDirectory(outputDirectory);
        return new VisualVerificationOptions(scene, absoluteOutputPath, absolutePortsPath, ports, 1280, 800);
    }

    public void PrepareIsolatedSettings()
    {
        Directory.CreateDirectory(_dataDirectory);
        Environment.SetEnvironmentVariable(DataDirectoryEnvironmentVariable, _dataDirectory);

        var settings = AppSettings.CreateDefault() with
        {
            Language = "zh-CN",
            ThemePreset = Scene == VisualVerificationScene.LightDraft ? "Signal Light" : "Signal Dark",
            IsDarkTheme = Scene is not (VisualVerificationScene.LightDraft or VisualVerificationScene.LiquidLightDraft),
            BackdropMode = AppBackdropMode.Solid,
            SidebarWidthUser = false,
            BackgroundImagePath = Scene == VisualVerificationScene.SettingsCustomColors
                ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Assets", "AppIcon.png"))
                : string.Empty,
            BackgroundImageCropAspect = Scene == VisualVerificationScene.SettingsCustomColors ? "16:9" : "Free",
        };
        new AppConfigStore(_dataDirectory).Save(settings);
    }

    public void ConfigureWindow(Window window)
    {
        window.Width = Width;
        window.Height = Height;
        window.CanResize = false;
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    public void ScheduleCapture(
        Window window,
        MainWindowViewModel viewModel,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (Scene is not (VisualVerificationScene.DarkEmpty or VisualVerificationScene.FilesEmpty or VisualVerificationScene.SettingsTheme or VisualVerificationScene.SettingsCustomColors or VisualVerificationScene.OceanGlassSettings or VisualVerificationScene.LiquidGlassSettings or VisualVerificationScene.VsCodeDarkGlass or VisualVerificationScene.RoseQuartzGlass))
        {
            viewModel.AddNewSession();
        }

        if (Scene is VisualVerificationScene.LiquidDarkDraft or VisualVerificationScene.LiquidLightDraft
            or VisualVerificationScene.LiquidTerminal)
        {
            viewModel.SelectThemePreset(Scene == VisualVerificationScene.LiquidLightDraft
                ? "iOS Liquid Glass Light" : "iOS Liquid Glass Dark");
        }
        else if (Scene == VisualVerificationScene.Protocols) viewModel.SelectActivity("Protocols");
        else if (Scene == VisualVerificationScene.Plugins) viewModel.OpenPlugins();
        else if (Scene == VisualVerificationScene.Extension)
        {
            viewModel.OpenExtension();
            viewModel.Protocols.LoadExampleCommand.Execute(null);
        }
        else if (Scene == VisualVerificationScene.FilesEmpty)
        {
            viewModel.SelectActivityCommand.Execute("3");
        }
        else if (Scene is VisualVerificationScene.QuickCommands or VisualVerificationScene.QuickCommandsEditor)
        {
            viewModel.SelectActivityCommand.Execute("1");
            if (Scene == VisualVerificationScene.QuickCommandsEditor)
            {
                viewModel.QuickCommandsPanel.OpenNewEditor();
            }
        }
        else if (Scene == VisualVerificationScene.SettingsTheme)
        {
            viewModel.SelectActivityCommand.Execute("5");
        }
        else if (Scene == VisualVerificationScene.SettingsCustomColors)
        {
            viewModel.SelectActivityCommand.Execute("5");
            viewModel.Appearance.CustomDeepHex = "#171A21";
            viewModel.Appearance.CustomSidebarHex = "#273142";
            viewModel.Appearance.CustomEditorHex = "#202B39";
            viewModel.Appearance.CustomTitlebarHex = "#33445B";
            viewModel.Appearance.SelectAccentPreset("Custom");
            viewModel.Appearance.CustomAccentHex = "#FFB347";
        }
        else if (Scene == VisualVerificationScene.OceanGlassSettings)
        {
            viewModel.SelectActivityCommand.Execute("5");
            viewModel.SelectThemePreset("VS Code Dark+ Glass");
        }
        else if (Scene == VisualVerificationScene.LiquidGlassSettings)
        {
            viewModel.SelectActivityCommand.Execute("5");
            viewModel.Appearance.SelectedBackdropMode = AppBackdropMode.LiquidGlass;
        }
        else if (Scene == VisualVerificationScene.VsCodeDarkGlass)
        {
            viewModel.SelectActivityCommand.Execute("5");
            viewModel.SelectThemePreset("VS Code Dark+ Glass");
        }
        else if (Scene == VisualVerificationScene.RoseQuartzGlass)
        {
            viewModel.SelectActivityCommand.Execute("5");
            viewModel.SelectThemePreset("VS Code Light+ Glass");
        }
        else if (Scene is VisualVerificationScene.PlotterShowcase or VisualVerificationScene.PlotterAbsoluteTimestamp or VisualVerificationScene.MeterLoopback)
        {
            viewModel.SelectThemePreset("VS Code Dark+ Glass");
            var mock = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Loopback", IsMock = true };
            viewModel.AvailablePorts.Add(mock);
            if (viewModel.ActiveSession is not null)
            {
                viewModel.ActiveSession.SelectedPort = mock;
                viewModel.SidebarSelectedPort = mock;
                _ = viewModel.ActiveSession.ToggleConnectionCommand.ExecuteAsync(null);
            }

            viewModel.SplitWaveformRight();
            viewModel.ActiveActivity = SidebarActivity.Waveform;
            viewModel.IsLeftDrawerOpen = true;
        }

        if (Scene == VisualVerificationScene.MultiSplit3Pane)
        {
            // Real 3-pane VS Code L-layout: Left | Top-Right / Bottom-Right
            viewModel.SplitFocusedPaneRight();
            var rightGroup = viewModel.SecondaryGroup;
            viewModel.SplitPaneByDirection(rightGroup, sourceTab: null, SplitDropDirection.Bottom);
        }
        else if (Scene is VisualVerificationScene.SplitVerticalTxVisible or VisualVerificationScene.SplitVerticalTxHidden)
        {
            var mock1 = new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "COM16 Loopback", IsMock = true };
            var mock2 = new SerialPortInfo { PortName = "MOCK-2M", FriendlyName = "COM17 Loopback", IsMock = true };
            viewModel.AvailablePorts.Add(mock1);
            viewModel.AvailablePorts.Add(mock2);
            if (viewModel.ActiveSession is { } s1)
            {
                s1.SelectedPort = mock1;
                _ = s1.ToggleConnectionCommand.ExecuteAsync(null);
            }

            viewModel.SplitFocusedPaneDown();
            if (viewModel.ActiveSession is { } s2)
            {
                s2.SelectedPort = mock2;
                _ = s2.ToggleConnectionCommand.ExecuteAsync(null);
            }

            if (Scene == VisualVerificationScene.SplitVerticalTxHidden)
            {
                viewModel.UpdateTxLayout(124.0, isCollapsed: false, isHidden: true);
            }
        }
        else if (Scene is VisualVerificationScene.SplitDefault or VisualVerificationScene.SplitResized or VisualVerificationScene.SplitClosed or VisualVerificationScene.SplitVertical)
        {
            viewModel.AddNewSession();
            if (viewModel.ActiveSession is not null)
            {
                if (Scene == VisualVerificationScene.SplitVertical)
                {
                    viewModel.SplitOrMoveTabByDirection(viewModel.ActiveSession, SplitDropDirection.Bottom);
                }
                else
                {
                    viewModel.MoveOrSplitTabToPane(viewModel.ActiveSession, toSecondaryPane: true);
                }
            }

            if (window is MainWindow mw && Scene is VisualVerificationScene.SplitResized or VisualVerificationScene.SplitClosed)
            {
                mw.SetSplitRatio(0.68);
            }
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                if (Scene == VisualVerificationScene.SplitClosed && viewModel.SecondaryGroup.ActiveTab is { } secTab)
                {
                    viewModel.SecondaryGroup.CloseTab(secTab);
                    window.UpdateLayout();
                }

                if (Scene == VisualVerificationScene.Traffic)
                {
                    var source = viewModel.ActiveSession ?? throw new InvalidOperationException("Missing draft");
                    var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
                    viewModel.AvailablePorts.Add(port);
                    source.SelectedPort = port;
                    await source.ToggleConnectionCommand.ExecuteAsync(null);
                    if (!source.IsConnected) throw new InvalidOperationException(source.ConnectionErrorText);
                    for (var i = 0; i < 28; i++)
                    {
                        await source.SendCustomPayloadAsync(FormattableString.Invariant($"VOLT={3.3 + Math.Sin(i * .4) * .12:F3} V   TEMP={23.5 + Math.Cos(i * .2):F2} C"),
                            false, false, "CRLF", "None");
                        await Task.Delay(40 + (i % 4) * 25);
                    }
                    source.RefreshUiTick();
                    window.UpdateLayout();
                }
                if (Scene == VisualVerificationScene.LiquidTerminal)
                {
                    var session = viewModel.ActiveSession ?? throw new InvalidOperationException("Missing draft");
                    var loopback = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
                    viewModel.AvailablePorts.Add(loopback);
                    session.SelectedPort = loopback;
                    session.MockPreset = Core.Mock.MockThroughputPreset.LoopbackOnly;
                    await session.ToggleConnectionCommand.ExecuteAsync(null);
                    if (!session.IsConnected) throw new InvalidOperationException(session.ConnectionErrorText);
                    session.ToggleTerminalMode();
                    await session.SendRawTerminalBytesAsync("HaGemiSerial / MOCK-LB\r\n\u001b[32mOK\u001b[0m  115200 8N1\r\n> "u8.ToArray());
                    await Task.Delay(300);
                    session.RefreshTerminalFrame();
                    window.UpdateLayout();
                }

                if (Scene == VisualVerificationScene.MeterLoopback)
                {
                    var meter = viewModel.ActiveWaveform ?? viewModel.Waveforms.Single();
                    var source = viewModel.ActiveSession ?? throw new InvalidOperationException("Missing mock session");
                    if (source.SelectedPort is not { IsMock: true }) throw new InvalidOperationException("Mock required");
                    meter.SourceSessionId = source.Id;
                    meter.Extractor.ApplyPresetMeter();
                    meter.Extractor.LockYAxis = true;
                    for (var sample = 0; sample < 24; sample++)
                    {
                        var line = FormattableString.Invariant($"VOLT={3.3 + Math.Sin(sample * 0.4) * 0.25:F3} CURR={0.25 + Math.Cos(sample * 0.6) * 0.125:F3}\r\n");
                        await source.Session.SendAsync(System.Text.Encoding.ASCII.GetBytes(line));
                        await Task.Delay(35);
                    }
                    await Task.Delay(250);
                    if (meter.PlotData.ChannelCount != 2 || meter.PlotData.MaxSampleCount != 24)
                        throw new InvalidOperationException($"Unexpected meter data: {meter.PlotData.ChannelCount} channels, {meter.PlotData.MaxSampleCount} samples");
                }

                if (Scene is VisualVerificationScene.PlotterShowcase or VisualVerificationScene.PlotterAbsoluteTimestamp
                    && viewModel.ActiveSession is { } active)
                {
                    var wf = viewModel.ActiveWaveform ?? viewModel.Waveforms.FirstOrDefault() ?? viewModel.AddWaveformSplitRight();
                    wf.Extractor.XAxisMode = Scene == VisualVerificationScene.PlotterAbsoluteTimestamp ? "Timestamp" : "RelativeTime";
                    wf.Extractor.MaxPoints = 50;
                    var waveformStart = DateTimeOffset.UtcNow;
                    for (var i = 0; i < 120; i++)
                    {
                        var temp = 25.0 + Math.Sin(i * 0.18) * 4.5;
                        var hum = 58.0 + Math.Cos(i * 0.12) * 8.0;
                        wf.PlotData.FeedBatch([("temp", temp), ("hum", hum)], waveformStart.AddMilliseconds(i * 20));
                    }

                    active.Session.InsertBookmark("PID 调参基准 #1");
                    active.SelectionInspectorText = "已选 4 B | HEX: 00 00 80 3F | LE U32:1065353216 I32:1065353216 F32:1";
                    active.RefreshTerminalFrame();
                    wf.RefreshStatsTick();
                    wf.RefreshPlotFrame();
                    window.UpdateLayout();
                }

                if (Scene == VisualVerificationScene.SplitDropPreview && window is MainWindow dropMw)
                {
                    dropMw.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost")
                        ?.ShowDropPreviewForVerification(SplitDropDirection.Right, "COM31");
                    window.UpdateLayout();
                }

                if (window is MainWindow mw)
                {
                    var host = mw.FindControl<WorkspaceSplitHost>("WorkspaceSplitHost");
                    var wsW = host?.Bounds.Width ?? 0;
                    var (pW, sW) = host?.GetVerificationPaneWidths() ?? (0, 0);
                    Console.WriteLine(FormattableString.Invariant(
                        $"SplitMetrics({Scene}): workspace={wsW:0.##}, primary={pW:0.##}, secondary={sW:0.##}, isSplit={viewModel.IsSplitActive}, panes={viewModel.PaneCount}"));
                }

                if (Scene == VisualVerificationScene.SettingsCustomColors && window is MainWindow settingsWindow)
                {
                    window.UpdateLayout();
                    settingsWindow.FindControl<HaGemiSerial.App.Views.Sidebar.SettingsView>("SettingsSidebarView")?.ScrollToCustomColorControls();
                }

                Capture(window);
                Console.WriteLine(FormattableString.Invariant(
                    $"Captured {Scene} at {Width}x{Height}; render scaling={window.RenderScaling:0.##}; output={OutputPath}"));
                desktop.Shutdown(0);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Visual verification capture failed: {exception}");
                desktop.Shutdown(2);
            }
        };
        timer.Start();
    }

    public void CleanUp()
    {
        try
        {
            if (Directory.Exists(_dataDirectory))
            {
                Directory.Delete(_dataDirectory, recursive: true);
            }
        }
        catch (IOException exception)
        {
            Console.Error.WriteLine($"Could not remove temporary verification settings: {exception.Message}");
        }
        catch (UnauthorizedAccessException exception)
        {
            Console.Error.WriteLine($"Could not remove temporary verification settings: {exception.Message}");
        }
    }

    private void Capture(Window window)
    {
        var bounds = window.Bounds;
        if (Math.Abs(bounds.Width - Width) > 0.1 || Math.Abs(bounds.Height - Height) > 0.1)
        {
            throw new InvalidOperationException(
                FormattableString.Invariant($"Window client bounds were {bounds.Width:0.##}x{bounds.Height:0.##}, expected {Width}x{Height}."));
        }

        using var bitmap = new RenderTargetBitmap(new PixelSize(Width, Height), new Vector(96, 96));
        bitmap.Render(window);
        bitmap.Save(OutputPath, PngBitmapEncoderOptions.Default);

        using var check = new Avalonia.Media.Imaging.Bitmap(OutputPath);
        if (check.PixelSize.Width != Width || check.PixelSize.Height != Height)
        {
            throw new InvalidDataException($"Saved image size was {check.PixelSize.Width}x{check.PixelSize.Height}.");
        }
    }

    private static string RequireValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException($"{option} requires a value.");
        }

        return args[++index];
    }

    private static List<SerialPortInfo> LoadReferencePorts(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The fixed port enumeration must be a JSON array.");
        }

        var ports = new List<SerialPortInfo>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var portName = ReadString(item, "portName");
            if (string.IsNullOrWhiteSpace(portName))
            {
                throw new InvalidDataException("Each fixed port must have a portName.");
            }

            ports.Add(new SerialPortInfo
            {
                PortName = portName,
                FriendlyName = ReadString(item, "label") ?? portName,
                Vid = ReadHex(item, "vid"),
                Pid = ReadHex(item, "pid"),
                Manufacturer = ReadString(item, "manufacturer"),
                ProductName = ReadString(item, "product"),
                SerialNumber = ReadString(item, "serialNumber"),
            });
        }

        if (ports.Count == 0)
        {
            throw new InvalidDataException("The fixed port enumeration is empty.");
        }

        return ports;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return TryGetProperty(element, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? ReadHex(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            return null;
        }

        return number.ToString("X4", CultureInfo.InvariantCulture);
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}
