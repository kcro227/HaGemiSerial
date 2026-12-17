using System.Globalization;
using HaGemiSerial.App.ViewModels;
using HaGemiSerial.Core.Models;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class StatusSummaryTests
{
    [Fact]
    public async Task StatusSummary_ShowsFocusedAndTotalRxBytesAndLineCounts()
    {
        const string profileVariable = "HAGEMISERIAL_DATA_DIR";
        var savedProfile = Environment.GetEnvironmentVariable(profileVariable);
        var profile = Directory.CreateTempSubdirectory("hagemi-status-summary-");
        Environment.SetEnvironmentVariable(profileVariable, profile.FullName);
        try
        {
            await using var ws = new MainWindowViewModel(
            [
                new SerialPortInfo { PortName = "MOCK-LB", FriendlyName = "Mock Loopback", IsMock = true },
            ]);

            Assert.Equal("0 B", ws.StatusRxBytesTotalText);
            Assert.Equal("0", ws.FocusedLineCountText);
            Assert.Equal("0", ws.TotalLineCountText);

            ws.AddNewSession();
            var left = ws.ActiveSession!;
            left.SelectedPort = ws.AvailablePorts.First(p => p.PortName == "MOCK-LB");
            await left.ToggleConnectionAsync();
            left.SendText = "LEFT-101";
            await left.SendCurrentPayloadAsync();
            await Task.Delay(350);
            left.RefreshUiTick();

            ws.AddNewSession();
            var right = ws.ActiveSession!;
            right.SelectedPort = ws.AvailablePorts.First(p => p.PortName == "MOCK-LB");
            await right.ToggleConnectionAsync();
            right.SendText = "RIGHT-202";
            await right.SendCurrentPayloadAsync();
            await Task.Delay(350);
            right.RefreshUiTick();
            left.RefreshUiTick();

            Assert.Equal("10 B", left.StatusRxBytesText);
            Assert.Equal("11 B", right.StatusRxBytesText);
            Assert.Equal("11 B", ws.StatusRxBytesText);
            Assert.Equal("21 B", ws.StatusRxBytesTotalText);

            Assert.True(left.LineCount > 0);
            Assert.True(right.LineCount > 0);
            Assert.Equal(right.LineCount.ToString("N0", CultureInfo.CurrentCulture), ws.FocusedLineCountText);
            Assert.Equal((left.LineCount + right.LineCount).ToString("N0", CultureInfo.CurrentCulture), ws.TotalLineCountText);

            Assert.True(ws.SelectTabByIndex(0));
            Assert.Same(left, ws.ActiveSession);
            Assert.Equal("10 B", ws.StatusRxBytesText);
            Assert.Equal("21 B", ws.StatusRxBytesTotalText);
            Assert.Equal(left.LineCount.ToString("N0", CultureInfo.CurrentCulture), ws.FocusedLineCountText);
            Assert.Equal((left.LineCount + right.LineCount).ToString("N0", CultureInfo.CurrentCulture), ws.TotalLineCountText);
        }
        finally
        {
            Environment.SetEnvironmentVariable(profileVariable, savedProfile);
            profile.Delete(recursive: true);
        }
    }
}
