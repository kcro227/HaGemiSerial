using Avalonia;
using HaGemiSerial.App.Services;

namespace HaGemiSerial.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        var verification = VisualVerificationOptions.Parse(args);
        if (verification is not null)
        {
            verification.PrepareIsolatedSettings();
            App.VisualVerification = verification;
            args = [];
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect();
#if DEBUG
        builder = builder.LogToTrace();
#endif
        return builder;
    }
}
