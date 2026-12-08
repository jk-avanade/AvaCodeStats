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

    [Fact]
    public void An_empty_chart_gets_an_axis_from_0_to_1()
    {
        var axis = ChartAxis.Fit(0);

        Assert.Equal(0, axis.Min);
        Assert.Equal(1, axis.Max, 9);
        Assert.Equal(6, axis.Ticks.Count);
    }
}
