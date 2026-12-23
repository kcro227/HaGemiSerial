using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using HaGemiSerial.App.Controls;
using HaGemiSerial.App.Services;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.App.Views;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class LiquidGlassTests
{
    [Fact]
    public Task Presets_UseSharedArtwork_KeepControlsClickable_AndRestoreOrdinaryTheme() =>
        HeadlessTest.RunAsync(async () =>
        {
            using var profile = new IsolatedAppProfile();
            var port = new SerialPortInfo { PortName = "MOCK-LB", IsMock = true };
            await using var workspace = new MainWindowViewModel([port]);
            workspace.AddNewSession();
            var session = workspace.ActiveSession!;
            session.SelectedPort = port;
            var window = new MainWindow { DataContext = workspace };
            workspace.AttachHostWindow(window);
            try
            {
                window.Show();
                window.UpdateLayout();
                var sidebar = window.FindControl<Border>("SidebarCard")!;
                var radius = sidebar.CornerRadius;
                var surfaces = window.GetVisualDescendants().OfType<LiquidGlassLens>()
                    .Select(lens => lens.FindAncestorOfType<Border>()!)
                    .Select(host => (Host: host, host.CornerRadius)).ToArray();
                var controls = window.GetVisualDescendants().OfType<TemplatedControl>()
                    .Where(c => c.IsEffectivelyVisible && c is Button or ComboBox or TextBox)
                    .Select(c => (Control: c, c.CornerRadius)).ToArray();

                void AssertSharedCorners()
                {
                    window.UpdateLayout();
                    Assert.All(surfaces, s => Assert.Equal(s.CornerRadius, s.Host.CornerRadius));
                    Assert.All(controls, c => Assert.Equal(c.CornerRadius, c.Control.CornerRadius));
                }

                var appearance = workspace.Appearance;
                appearance.SelectThemePresetCommand.Execute("iOS Liquid Glass Dark");
                AssertSharedCorners();
                Assert.True(appearance.IsLiquidGlass);
                Assert.Contains("liquid", window.Classes);
                var lenses = window.GetVisualDescendants().OfType<LiquidGlassLens>()
                    .Where(l => l.IsEffectivelyVisible).ToArray();
                Assert.True(lenses.Length >= 3);
                var dark = Assert.IsType<ImageBrush>(lenses[0].Backdrop).Source;
                Assert.NotNull(dark);
                Assert.All(lenses, lens =>
                {
                    Assert.False(lens.IsHitTestVisible);
                    Assert.Same(dark, Assert.IsType<ImageBrush>(lens.Backdrop).Source);
                    Assert.Equal(lens.FindAncestorOfType<Border>()!.CornerRadius, lens.CornerRadius);
                });
                appearance.PanelGlassOpacity = .82;
                Assert.Same(dark, Assert.IsType<ImageBrush>(lenses[0].Backdrop).Source);
                appearance.ToggleTheme();
                AssertSharedCorners();
                Assert.NotSame(dark, Assert.IsType<ImageBrush>(lenses[0].Backdrop).Source);
                appearance.ToggleTheme();
                AssertSharedCorners();
                Assert.Same(dark, Assert.IsType<ImageBrush>(lenses[0].Backdrop).Source);

                var open = window.GetVisualDescendants().OfType<DraftConnectionView>()
                    .Single(c => c.IsEffectivelyVisible).GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Command == session.ToggleConnectionCommand);
                var point = open.TranslatePoint(new Point(open.Bounds.Width / 2, open.Bounds.Height / 2), window)!.Value;
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                Assert.NotNull(session.ToggleConnectionCommand.ExecutionTask);
                await session.ToggleConnectionCommand.ExecutionTask;
                Assert.True(session.IsConnected, session.ConnectionErrorText);
                session.ToggleTerminalMode();
                window.UpdateLayout();
                Assert.Contains(window.GetVisualDescendants().OfType<LiquidGlassLens>(),
                    lens => lens.IsEffectivelyVisible && lens.EdgeOnly);

                appearance.SelectedBackdropMode = AppBackdropMode.Solid;
                window.UpdateLayout();
                Assert.False(appearance.IsLiquidGlass);
                Assert.Equal(radius, sidebar.CornerRadius);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<LiquidGlassLens>(), l => l.IsEffectivelyVisible);
                Assert.IsType<SolidColorBrush>(sidebar.Background);
                appearance.SelectThemePresetCommand.Execute("iOS Liquid Glass Dark");
                Assert.True(appearance.IsLiquidGlass);
                Assert.Same(dark, Assert.IsType<ImageBrush>(lenses[0].Backdrop).Source);
            }
            finally
            {
                workspace.ShutdownUiOnMainThread();
                window.Close();
            }
        });

    [Fact]
    public void BackdropSettings_RoundTripAndKeepMissingFieldDefault()
    {
        var defaults = AppSettings.CreateDefault();
        Assert.Equal(defaults.BackdropMode, AppConfigStore.ImportSettingsJson("{}").BackdropMode);
        foreach (var mode in Enum.GetValues<AppBackdropMode>())
        {
            var json = AppConfigStore.ExportSettingsJson(defaults with { BackdropMode = mode, PanelGlassOpacity = .63 });
            var restored = AppConfigStore.ImportSettingsJson(json);
            Assert.Equal(mode, restored.BackdropMode);
            Assert.Equal(.63, restored.PanelGlassOpacity);
        }
    }
}
