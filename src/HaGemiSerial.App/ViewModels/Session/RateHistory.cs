using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;

namespace HaGemiSerial.App.ViewModels;

/// <summary>Recent per-session rates, normalized to the peak in the visible window.</summary>
public sealed class RateHistory : ObservableObject
{
    private const int Capacity = 64;
    private readonly double[] _samples = new double[Capacity];
    private int _remaining;
    private Point[] _points = FlatLine;
    private static Point[] FlatLine { get; } = [new(0, 26), new(126, 26)];

    public IList<Point> Points => _points;
    public bool IsActive => _remaining > 0;

    public void Clear()
    {
        if (_remaining == 0) return;
        Array.Clear(_samples);
        _remaining = 0;
        SetProperty(ref _points, FlatLine, nameof(Points));
    }

    public void Push(double rate)
    {
        if (rate > 0 && double.IsFinite(rate)) _remaining = Capacity;
        else if (_remaining <= 1)
        {
            Clear();
            return;
        }
        else _remaining--;

        Array.Copy(_samples, 1, _samples, 0, Capacity - 1);
        _samples[^1] = double.IsFinite(rate) ? Math.Max(0, rate) : 0;
        var peak = 0.0;
        for (var i = 0; i < Capacity; i++)
        {
            if (_samples[i] > peak) peak = _samples[i];
        }
        if (peak <= 0)
        {
            Clear();
            return;
        }
        var invPeak = 24.0 / peak;
        var points = new Point[Capacity];
        for (var i = 0; i < Capacity; i++)
            points[i] = new Point(i * 2, 26 - _samples[i] * invPeak);
        SetProperty(ref _points, points, nameof(Points));
    }
}
