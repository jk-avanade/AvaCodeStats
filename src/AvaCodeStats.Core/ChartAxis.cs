namespace AvaCodeStats.Core;

/// <summary>A chart's Y axis: gridlines every <see cref="Step"/> from <see cref="Min"/> to <see cref="Max"/>.</summary>
public readonly record struct ChartAxis(double Min, double Max, double Step)
{
    private static readonly double[] Multiples = [1, 2, 2.5, 5, 10];

    /// <summary>
    /// The axis for values from <paramref name="bottom"/> (0 when null) up to <paramref name="top"/>. The step is 1, 2,
    /// 2.5 or 5 times a power of ten, so that about <paramref name="steps"/> of them reach the top. The top rounds up
    /// and the bottom rounds down to a whole step, so a top that already is one (such as 100%) stays the top.
    /// </summary>
    public static ChartAxis Fit(double top, double? bottom = null, int steps = 5)
    {
        if (top <= 0 || double.IsNaN(top)) top = 1;
        var raw = top / steps;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var step = Multiples.Select(m => m * magnitude).First(s => s >= raw);
        var min = bottom is { } b ? Math.Floor(b / step + 1e-9) * step : 0;
        return new(min, Math.Ceiling(top / step - 1e-9) * step, step);
    }

    /// <summary>The gridline values, from the bottom up.</summary>
    public IReadOnlyList<double> Ticks
    {
        get
        {
            var ticks = new List<double>();
            for (var i = 0; i <= (int)Math.Round((Max - Min) / Step); i++) ticks.Add(Min + i * Step);
            return ticks;
        }
    }

    /// <summary>Where a value sits, from 0 (the bottom) to 1 (the top). A value beyond the axis sits on its edge.</summary>
    public double Position(double value) => Math.Clamp((value - Min) / Math.Max(1e-9, Max - Min), 0, 1);
}
