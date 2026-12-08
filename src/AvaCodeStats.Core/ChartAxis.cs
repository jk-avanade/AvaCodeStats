namespace AvaCodeStats.Core;

/// <summary>A chart's Y axis: gridlines every <see cref="Step"/> from <see cref="Min"/> to <see cref="Max"/>.</summary>
public readonly record struct ChartAxis(double Min, double Max, double Step)
{
    private static readonly double[] Multiples = [1, 2, 2.5, 5, 10];

    /// <summary>
    /// The axis for values from <paramref name="bottom"/> (0 when null) up to <paramref name="top"/>. The step is 1, 2,
    /// 2.5 or 5 times a power of ten, so that about <paramref name="steps"/> of them reach the top. The top rounds up
    /// and the bottom rounds down to a whole step, so a top that already is one (such as 100%) stays the top.
    /// Nothing to show (a top of 0 or less, too small to step through, or not a number) gives an axis from 0 to 1.
    /// </summary>
    public static ChartAxis Fit(double top, double? bottom = null, int steps = 5)
    {
        if (!double.IsFinite(top) || top <= 1e-9) top = 1;
        top = Math.Min(top, 1e300);
        var raw = top / Math.Max(1, steps);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var step = Multiples.Select(m => m * magnitude).First(s => s >= raw);
        var min = bottom is { } b && double.IsFinite(b) && b < top ? Math.Floor(b / step + 1e-9) * step : 0;
        return new(min, Math.Ceiling(top / step - 1e-9) * step, step);
    }

    /// <summary>The gridline values, from the bottom up.</summary>
    public IReadOnlyList<double> Ticks
    {
        get
        {
            var ticks = new List<double>();
            var count = Step > 0 ? Math.Min(1000, Math.Round((Max - Min) / Step)) : 0;
            for (var i = 0; i <= count; i++) ticks.Add(Min + i * Step);
            return ticks;
        }
    }

    /// <summary>Where a value sits, from 0 (the bottom) to 1 (the top). A value beyond the axis sits on its edge; not a number sits at the bottom.</summary>
    public double Position(double value)
    {
        var at = Max > Min ? (value - Min) / (Max - Min) : 0;
        return double.IsNaN(at) ? 0 : Math.Clamp(at, 0, 1);
    }
}
