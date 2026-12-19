using Avalonia;
using Avalonia.Headless;

namespace HaGemiSerial.Tests.App;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HaGemiSerial.App.App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

/// <summary>
/// Runs a control-level test on the Avalonia headless UI thread, whose dispatcher owns the
/// platform services (cursor factory, render interface) the controls need.
/// </summary>
internal static class HeadlessTest
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(
        () => HeadlessUnitTestSession.StartNew(typeof(TestAppBuilder)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    internal static void Run(Action test) => Session.Value.Dispatch(test, CancellationToken.None);

    internal static Task RunAsync(Func<Task> test) => Session.Value.Dispatch<bool>(async () =>
    {
        await test();
        return true;
    }, CancellationToken.None);
}
