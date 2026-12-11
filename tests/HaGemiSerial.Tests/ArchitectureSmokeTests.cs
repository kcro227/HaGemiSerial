using System.Text.Json;
using HaGemiSerial.Core.Configuration;
using HaGemiSerial.Core.Models;
using HaGemiSerial.Protocols;
using HaGemiSerial.Transports.Win32;
using Xunit;

namespace HaGemiSerial.Tests;

public sealed class ArchitectureSmokeTests
{
    [Fact]
    public void Runtime_IsDotNet11OrNewer()
    {
        Assert.True(Environment.Version.Major >= 11, $"Expected .NET 11+, got {Environment.Version}");
    }

    [Fact]
    public void SerialPortSettings_SummaryFormatsProperly()
    {
        var settings = new SerialPortSettings
        {
            PortName = "COM16",
            BaudRate = 2_000_000,
            DataBits = 8,
            Parity = SerialParity.None,
            StopBits = SerialStopBits.One,
        };

        Assert.Equal("2000000 · 8N1", settings.ToShortSummary());
    }

    [Fact]
    public void AppSettings_JsonSourceGenerator_RoundTripsCleanly()
    {
        var original = new AppSettings
        {
            Language = "en-US",
            IsDarkTheme = true,
            AccentPreset = "AuroraViolet",
            RingBufferCapacity = 300_000,
        };

        var json = JsonSerializer.Serialize(original, AppJsonSerializerContext.Default.AppSettings);
        var restored = JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.AppSettings);

        Assert.NotNull(restored);
        Assert.Equal(original.Language, restored.Language);
        Assert.Equal(original.AccentPreset, restored.AccentPreset);
        Assert.Equal(original.RingBufferCapacity, restored.RingBufferCapacity);
    }

    [Fact]
    public void LayerAnchors_AreAccessible()
    {
        Assert.True(Win32TransportModule.IsSupportedOnCurrentOs);
        Assert.NotNull(typeof(IChecksumAlgorithm));
    }
}
