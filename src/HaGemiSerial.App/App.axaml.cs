using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;

namespace HaGemiSerial.App;

public partial class App : Application
{
    internal static VisualVerificationOptions? VisualVerification { get; set; }
    internal LiquidGlassArtwork GlassArtwork { get; } = new();

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var verification = VisualVerification;
            var mainVm = new MainWindowViewModel(verification?.Ports, deferBackgroundImage: verification is null);
            // Apply language and theme resources BEFORE constructing MainWindow so the visual tree
            // resolves DynamicResources once instead of re-evaluating the whole tree on AttachHostWindow.
            mainVm.PrepareApplicationResources();
            var window = new MainWindow
            {
                DataContext = mainVm,
            };

            verification?.ConfigureWindow(window);
            mainVm.AttachHostWindow(window);
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => GlassArtwork.Dispose();
            desktop.ShutdownRequested += (_, _) =>
            {
                // Run UI-affine teardown (timers, window events, bitmap, settings save) synchronously on UI thread
                try
                {
                    mainVm.ShutdownUiOnMainThread();
                }
                catch
                {
                    // Best-effort UI cleanup
                }

                // Run pure async I/O teardown (hot-plug monitor + Win32 COM handles + disk log flush) off UI thread with timeout
                try
                {
                    Task.Run(() => mainVm.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3));
                }
                catch
                {
                    // Best-effort I/O cleanup on process exit
                }
            };

            if (verification is not null)
            {
                window.Opened += (_, _) => verification.ScheduleCapture(window, mainVm, desktop);
                desktop.Exit += (_, _) => verification.CleanUp();
            }
            else
            {
                window.Opened += async (_, _) =>
                {
                    Dispatcher.UIThread.Post(
                        () => mainVm.Appearance.LoadDeferredBackgroundImageIfNeeded(),
                        DispatcherPriority.Background);
                    try
                    {
                        await mainVm.TryAutoOpenStartupPortAsync();
                    }
                    catch
                    {
                        // Connection errors are surfaced via Toast / ConnectionErrorText
                    }
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
