namespace AvaCodeStats.Core.Tests;

public class ChartAxisTests
{
    [Fact]
    public void The_whole_quota_is_the_top_of_the_burn_axis_in_quarters()
    {
        var axis = ChartAxis.Fit(top: 100, steps: 4);

        Assert.Equal(new ChartAxis(0, 100, 25), axis);
        Assert.Equal([0d, 25, 50, 75, 100], axis.Ticks);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void A_top_of_100_percent_never_grows(int steps) =>
        Assert.Equal(100, ChartAxis.Fit(100, steps: steps).Max);

    [Fact]
    public void A_top_past_a_whole_step_rounds_up_to_the_next_one()
    {
        // Why the burn chart showed 125%: its top was 105.
        Assert.Equal(125, ChartAxis.Fit(105).Max);
        Assert.Equal(8, ChartAxis.Fit(7.3).Max);
    }

    [Fact]
    public void Readings_past_the_axis_sit_on_its_edge()
    {
        var axis = ChartAxis.Fit(100, steps: 4);

        Assert.Equal(1, axis.Position(100));
        Assert.Equal(1, axis.Position(130)); // e.g. Copilot premium requests with overage
        Assert.Equal(0.5, axis.Position(50), 9);
        Assert.Equal(0, axis.Position(-5));
    }

    [Fact]
    public void The_pace_axis_runs_from_minus_to_plus_100_percent_in_quarters()
    {
        var axis = ChartAxis.Fit(100, bottom: -100, steps: 4);

        Assert.Equal(new ChartAxis(-100, 100, 25), axis);
        Assert.Equal(9, axis.Ticks.Count);
        Assert.Equal(0.5, axis.Position(0), 9);
        Assert.Equal(0.75, axis.Position(50), 9);
    }

    [Fact]
    public void A_bottom_between_steps_rounds_down()
    {
        Assert.Equal(-50, ChartAxis.Fit(100, bottom: -30, steps: 4).Min);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(1e-320)] // too small to step through
    public void Nothing_to_show_gets_an_axis_from_0_to_1(double top)
    {
        var axis = ChartAxis.Fit(top);

        Assert.Equal(0, axis.Min);
        Assert.Equal(1, axis.Max, 9);
        Assert.Equal(6, axis.Ticks.Count);
    }

    [Theory]
    [InlineData(1e-6)]
    [InlineData(0.3)]
    [InlineData(7.3)]
    [InlineData(99)]
    [InlineData(101)]
    [InlineData(12_345)]
    [InlineData(4.06e9)]
    [InlineData(1e300)]
    public void The_axis_covers_the_top_in_a_handful_of_whole_steps(double top)
    {
        var axis = ChartAxis.Fit(top);

        Assert.True(axis.Step > 0);
        Assert.True(axis.Max >= top);
        Assert.InRange(axis.Ticks.Count, 3, 12);
        Assert.Equal(axis.Max, axis.Ticks[^1], axis.Max * 1e-9);
        Assert.Equal(1, axis.Position(top * 2));
    }

    [Fact]
    public void Not_a_number_sits_at_the_bottom()
    {
        Assert.Equal(0, ChartAxis.Fit(100, steps: 4).Position(double.NaN));
    }

    [Fact]
    public void A_bottom_that_is_not_below_the_top_is_ignored()
    {
        Assert.Equal(0, ChartAxis.Fit(100, bottom: 150).Min);
        Assert.Equal(0, ChartAxis.Fit(100, bottom: double.NegativeInfinity).Min);
    }
}
