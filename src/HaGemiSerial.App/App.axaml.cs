using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;

namespace HaGemiSerial.App;

public partial class App : Application
{
    internal static VisualVerificationOptions? VisualVerification { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var verification = VisualVerification;
            var mainVm = new MainWindowViewModel(verification?.Ports);
            var window = new MainWindow
            {
                DataContext = mainVm,
            };

            verification?.ConfigureWindow(window);
            mainVm.AttachHostWindow(window);
            desktop.MainWindow = window;
            desktop.ShutdownRequested += (_, _) =>
            {
                // Run DisposeAsync on ThreadPool with a hard timeout so UI SynchronizationContext can never deadlock on exit
                try
                {
                    Task.Run(() => mainVm.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3));
                }
                catch
                {
                    // Best-effort cleanup on process exit
                }
            };

            if (verification is not null)
            {
                window.Opened += (_, _) => verification.ScheduleCapture(window, mainVm, desktop);
                desktop.Exit += (_, _) => verification.CleanUp();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
