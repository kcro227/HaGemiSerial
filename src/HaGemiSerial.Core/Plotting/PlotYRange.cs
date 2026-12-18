using System.Text.Json.Serialization;

namespace HaGemiSerial.Core.Plotting;

public sealed record PlotYRange(double Minimum, double Maximum)
{
    [JsonIgnore]
    public bool IsValid => Maximum - Minimum is >= 1e-9 and <= 1e12;
}
