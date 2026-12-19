using System.Text;
using HaGemiSerial.App.ViewModels.Features;
using HaGemiSerial.Core.Plotting;
using Xunit;

namespace HaGemiSerial.Tests.App;

[Collection("Isolated app profile")]
public sealed class PlotExtractorRegressionTests
{
    [Fact]
    public void Regex_ExtractsEveryMatchAndRoutesNamedCapturesAcrossMatches()
    {
        var config = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Regex,
            RegexPattern = @"V=(?<volt>[+-]?\d+(?:\.\d+)?)\s+I=(?<amp>[+-]?\d+(?:\.\d+)?)",
        };
        var (points, error) = PlotExtractorEngine.TestExtract(config,
            "V=3.30 I=0.10; V=3.31 I=0.11; V=3.32 I=0.12");
        Assert.Null(error);
        Assert.Equal(6, points.Count);
        Assert.Collection(points,
            point => { Assert.Equal("volt", point.Name); Assert.Equal(3.30, point.Value, 3); },
            point => { Assert.Equal("amp", point.Name); Assert.Equal(0.10, point.Value, 3); },
            point => { Assert.Equal("volt", point.Name); Assert.Equal(3.31, point.Value, 3); },
            point => { Assert.Equal("amp", point.Name); Assert.Equal(0.11, point.Value, 3); },
            point => { Assert.Equal("volt", point.Name); Assert.Equal(3.32, point.Value, 3); },
            point => { Assert.Equal("amp", point.Name); Assert.Equal(0.12, point.Value, 3); });
    }

    [Fact]
    public void Regex_ExtractsEveryNumberedCaptureAndPreservesChannelNames()
    {
        var config = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Regex,
            RegexPattern = @"V=(\d+(?:\.\d+)?)\s+I=(\d+(?:\.\d+)?)",
            ChannelNames = "Volt,Current",
        };
        var (points, error) = PlotExtractorEngine.TestExtract(config, "V=3.1 I=0.2; V=3.2 I=0.3");
        Assert.Null(error);
        Assert.Equal(["Volt", "Current", "Volt", "Current"], points.Select(point => point.Name));
        Assert.Equal([3.1, 0.2, 3.2, 0.3], points.Select(point => point.Value));
    }

    [Fact]
    public void RegexWithoutCaptureGroupsExtractsEveryMatchToDistinctChannels()
    {
        var config = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Regex,
            RegexPattern = @"\d+(?:\.\d+)?",
        };
        var (points, error) = PlotExtractorEngine.TestExtract(config, "3.1 0.2 3.2");
        Assert.Null(error);
        Assert.Equal(["CH1", "CH2", "CH3"], points.Select(point => point.Name));
        Assert.Equal([3.1, 0.2, 3.2], points.Select(point => point.Value));
    }

    private static double ScanfValue(string format, string sample)
    {
        var (points, error) = PlotExtractorEngine.TestExtract(
            new PlotExtractorConfig { Mode = PlotExtractMode.Scanf, ScanfFormat = format },
            sample);
        Assert.Null(error);
        var point = Assert.Single(points);
        return point.Value;
    }

    [Fact]
    public void Scanf_WhitespaceIsOptional_AndDefaultFormatMatchesInsideLine()
    {
        var compact = new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Scanf,
            ScanfFormat = "TEMP=%f VOLT=%f",
        };

        var (compactPoints, compactError) = PlotExtractorEngine.TestExtract(compact, "TEMP=25.42VOLT=3.301");
        Assert.Null(compactError);
        Assert.Equal(2, compactPoints.Count);
        Assert.Equal(25.42, compactPoints[0].Value, 3);
        Assert.Equal(3.301, compactPoints[1].Value, 3);

        var (spacedPoints, spacedError) = PlotExtractorEngine.TestExtract(compact, "TEMP=25.42   VOLT=3.301");
        Assert.Null(spacedError);
        Assert.Equal(2, spacedPoints.Count);

        var (defaultPoints, defaultError) = PlotExtractorEngine.TestExtract(
            new PlotExtractorConfig { Mode = PlotExtractMode.Scanf },
            "[INFO] SEQ=674 TEMP=25.42C VOLT=3.301V RPM=4820");
        Assert.Null(defaultError);
        Assert.Equal(2, defaultPoints.Count);
        Assert.Equal(25.42, defaultPoints[0].Value, 3);
        Assert.Equal(3.301, defaultPoints[1].Value, 3);
    }

    [Fact]
    public void Scanf_AutoBase_HandlesDecimalHexAndOctal()
    {
        Assert.Equal(42.0, ScanfValue("V=%i", "V=42"), 6);
        Assert.Equal(26.0, ScanfValue("V=%i", "V=0x1A"), 6);
        Assert.Equal(8.0, ScanfValue("V=%i", "V=010"), 6);
        Assert.Equal(-8.0, ScanfValue("V=%i", "V=-010"), 6);
        Assert.Equal(26.0, ScanfValue("V=%x", "V=0x1A"), 6);
        Assert.Equal(-16.0, ScanfValue("V=%x", "V=-0x10"), 6);
    }

    [Fact]
    public void JsonAuto_RecursesNestedArrays_AndKeepsChannelSlotsStable()
    {
        var engine = new PlotExtractorEngine();
        Assert.Null(engine.UpdateConfig(new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Json,
            ChannelNames = "Alpha, Beta",
        }));

        var buffer = new PlotDataBuffer();
        engine.Extract(Encoding.UTF8.GetBytes("{\"a\":1,\"b\":2}"), buffer);
        engine.Extract(Encoding.UTF8.GetBytes("{\"b\":20,\"a\":10,\"c\":30}"), buffer);
        engine.Extract(Encoding.UTF8.GetBytes("{\"a\":11}"), buffer);

        var pool = new List<ReusablePlotSeries>();
        var count = buffer.SnapshotInto(pool, 10, out _, out _);
        Assert.Equal(3, count);
        Assert.Equal("Alpha", pool[0].Name);
        Assert.Equal(11.0, pool[0].LatestValue, 6);
        Assert.Equal("Beta", pool[1].Name);
        Assert.Equal(20.0, pool[1].LatestValue, 6);
        Assert.Equal("c", pool[2].Name);
        Assert.Equal(30.0, pool[2].LatestValue, 6);

        var (nestedPoints, nestedError) = PlotExtractorEngine.TestExtract(
            new PlotExtractorConfig { Mode = PlotExtractMode.Json },
            "{\"items\":[{\"v\":1},{\"v\":2}]}");
        Assert.Null(nestedError);
        Assert.Equal(2, nestedPoints.Count);
        Assert.Equal(1.0, nestedPoints[0].Value, 6);
        Assert.Equal(2.0, nestedPoints[1].Value, 6);

        var (manyPoints, manyError) = PlotExtractorEngine.TestExtract(
            new PlotExtractorConfig { Mode = PlotExtractMode.Json },
            "{\"a\":1,\"b\":2,\"c\":3,\"d\":4,\"e\":5,\"f\":6,\"g\":7,\"h\":8,\"i\":9}");
        Assert.Null(manyError);
        Assert.Equal(8, manyPoints.Count);
    }

    [Fact]
    public void JsonExplicitPath_ResolvesNestedArrayObject()
    {
        var (points, error) = PlotExtractorEngine.TestExtract(
            new PlotExtractorConfig
            {
                Mode = PlotExtractMode.Json,
                JsonPaths = "items[0].v, items[1].v",
                ChannelNames = "First, Second",
            },
            "{\"items\":[{\"v\":1},{\"v\":2}]}");

        Assert.Null(error);
        Assert.Equal(2, points.Count);
        Assert.Equal(("First", 1.0), points[0]);
        Assert.Equal(("Second", 2.0), points[1]);
    }

    [Fact]
    public void JsonPreview_DoesNotConsumeLiveChannelSlots()
    {
        var engine = new PlotExtractorEngine();
        Assert.Null(engine.UpdateConfig(new PlotExtractorConfig
        {
            Mode = PlotExtractMode.Json,
            ChannelNames = "First",
        }));

        var (previewPoints, previewError) = engine.TestExtractWithCurrentPlan("{\"x\":1}");
        Assert.Null(previewError);
        Assert.Single(previewPoints);

        var buffer = new PlotDataBuffer();
        engine.Extract(Encoding.UTF8.GetBytes("{\"a\":1}"), buffer);

        var pool = new List<ReusablePlotSeries>();
        var count = buffer.SnapshotInto(pool, out _, out _);
        Assert.Equal(1, count);
        Assert.Equal("First", pool[0].Name);
        Assert.Equal(1.0, pool[0].LatestValue, 6);
    }

    [Fact]
    public void PlotViewModel_NonFiniteMarkerRadius_FallsBackToFiniteDefault()
    {
        var viewModel = new PlotExtractorViewModel(new PlotExtractorEngine(), static () => { });
        try
        {
            viewModel.LoadFrom(new PlotExtractorConfig
            {
                Mode = PlotExtractMode.Scanf,
                PointMarkerRadius = double.NaN,
                MaxPoints = 650,
            });

            Assert.True(double.IsFinite(viewModel.PointMarkerRadius));
            Assert.Equal(2.5, viewModel.PointMarkerRadius, 3);
            Assert.Equal(650, viewModel.MaxPoints);

            var built = viewModel.BuildConfig();
            Assert.True(double.IsFinite(built.PointMarkerRadius));
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    [Fact]
    public void PlotViewModel_NonPresetPointCount_IsExposedInDropdownOptions()
    {
        var viewModel = new PlotExtractorViewModel(new PlotExtractorEngine(), static () => { });
        try
        {
            viewModel.LoadFrom(new PlotExtractorConfig { MaxPoints = 650 });
            Assert.Equal(650, viewModel.MaxPoints);
            Assert.Contains(650, viewModel.PointCountOptions);

            viewModel.MaxPoints = 100;
            Assert.Contains(650, viewModel.PointCountOptions);
        }
        finally
        {
            viewModel.Dispose();
        }
    }
}
