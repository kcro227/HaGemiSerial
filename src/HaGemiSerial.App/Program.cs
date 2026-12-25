using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using HaGemiSerial.App.Services;
using HaGemiSerial.Transports.Win32;

namespace HaGemiSerial.App;

internal static class Program
{
    internal static bool IsSoftwareRendering { get; private set; }

    private static string _activeRenderSummary = "default";

    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                WriteCrashLog("AppDomain.UnhandledException", ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            WriteCrashLog("TaskScheduler.UnobservedTaskException", e.Exception);
            e.SetObserved();
        };

        var filteredArgs = new List<string>(args.Length);
        var forceSoftware = IsTruthyEnv("HAGEMI_SOFTWARE_RENDER");
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--software", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--disable-gpu", StringComparison.OrdinalIgnoreCase))
            {
                forceSoftware = true;
                continue;
            }

            filteredArgs.Add(arg);
        }

        IsSoftwareRendering = forceSoftware;
        var launchArgs = filteredArgs.ToArray();

        var verification = VisualVerificationOptions.Parse(launchArgs);
        if (verification is not null)
        {
            verification.PrepareIsolatedSettings();
            App.VisualVerification = verification;
            launchArgs = [];
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(launchArgs);
        }
        catch (Exception ex)
        {
            var logPath = WriteCrashLog("Main.StartupFailure", ex);
            ShowStartupErrorBox(ex, logPath, forceSoftware);
            Environment.ExitCode = 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var forceSoftware = IsSoftwareRendering;
        var renderingModes = forceSoftware
            ? new[] { Win32RenderingMode.Software }
            : [Win32RenderingMode.AngleEgl, Win32RenderingMode.Wgl, Win32RenderingMode.Software];

        var compositionModes = forceSoftware
            ? new[] { Win32CompositionMode.RedirectionSurface }
            : Win32TransportModule.SupportsWinUIComposition
                ? [Win32CompositionMode.WinUIComposition, Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface]
                : [Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface];

        _activeRenderSummary = $"Render=[{string.Join(",", renderingModes)}], Comp=[{string.Join(",", compositionModes)}]";

        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new Win32PlatformOptions
            {
                RenderingMode = renderingModes,
                CompositionMode = compositionModes,
            });
#if DEBUG
        builder = builder.LogToTrace();
#endif
        return builder;
    }

    private static bool IsTruthyEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string WriteCrashLog(string source, Exception ex)
    {
        var content = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"[{DateTimeOffset.Now:O}] {source}")
            .AppendLine(CultureInfo.InvariantCulture, $"OS: {Environment.OSVersion.VersionString} ({RuntimeInformation.OSArchitecture})")
            .AppendLine(CultureInfo.InvariantCulture, $"Runtime: {RuntimeInformation.FrameworkDescription}")
            .AppendLine(CultureInfo.InvariantCulture, $"Graphics: {_activeRenderSummary}")
            .AppendLine(CultureInfo.InvariantCulture, $"Exception: {ex}")
            .AppendLine(new string('-', 60))
            .ToString();

        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HaGemiSerial", "crash.log"),
            Path.Combine(Path.GetTempPath(), "HaGemiSerial-crash.log"),
        };

        foreach (var path in candidates)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(path, content, Encoding.UTF8);
                return path;
            }
            catch
            {
                // Try fallback path
            }
        }

        return candidates[^1];
    }

    private static void ShowStartupErrorBox(Exception ex, string logPath, bool alreadySoftware)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var hint = alreadySoftware
            ? "当前已处于软件渲染模式 (--software)。"
            : "如果这是显卡或核显驱动兼容性问题，请尝试运行 HaGemiSerial-Software.cmd 或添加参数 --software 启动。";
        var message = $"HaGemiSerial 启动失败：\n{ex.GetType().Name}: {ex.Message}\n\n{hint}\n\n错误日志已保存至：\n{logPath}";
        try
        {
            _ = MessageBoxW(IntPtr.Zero, message, "HaGemiSerial 启动错误", 0x00000010u /* MB_ICONERROR */);
        }
        catch
        {
            // Ignore secondary UI error during crash teardown
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
