using EvaPulse.Presentation.Chart;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-m5.1 — the recorded-session time axis shows real local clock times (with the date when a range crosses midnight or
/// spans days) instead of the live chart's relative "now" labels; reduced chart points carry counted marks and explicit breaks.
/// </summary>
public sealed class HistoricalAxisTests
{
    private static readonly TimeZoneInfo Brussels = TimeZoneInfo.CreateCustomTimeZone("Test+1", TimeSpan.FromHours(1), "Test+1", "Test+1");

    [Fact]
    public void Ticks_are_round_local_times_within_the_range()
    {
        var origin = new DateTimeOffset(2026, 12, 19, 9, 7, 23, TimeSpan.Zero); // 10:07:23 local
        var ticks = HistoricalAxis.Ticks(origin, Brussels, TimeSpan.Zero, TimeSpan.FromMinutes(50), 6);
        Assert.InRange(ticks.Count, 3, 7);
        Assert.Equal("10:10", ticks[0].Label);
        Assert.All(ticks, t => Assert.InRange(t.At, TimeSpan.Zero, TimeSpan.FromMinutes(50)));
        Assert.All(ticks, t => Assert.Equal(0, (origin + t.At).ToOffset(TimeSpan.FromHours(1)).Minute % 10));
        Assert.DoesNotContain(ticks, t => t.Label.Contains("now", StringComparison.Ordinal));

        var seconds = HistoricalAxis.Ticks(origin, Brussels, TimeSpan.Zero, TimeSpan.FromSeconds(40), 5);
        Assert.Equal("10:07:30", seconds[0].Label);
    }

    [Fact]
    public void A_range_across_midnight_or_days_shows_the_date()
    {
        var origin = new DateTimeOffset(2026, 12, 19, 21, 0, 0, TimeSpan.Zero); // 22:00 local
        var ticks = HistoricalAxis.Ticks(origin, Brussels, TimeSpan.Zero, TimeSpan.FromHours(4), 8);
        Assert.StartsWith("Sat 19 Dec ", ticks[0].Label, StringComparison.Ordinal);
        Assert.Contains(ticks, t => t.Label.StartsWith("Sun 20 Dec 00:00", StringComparison.Ordinal));
        Assert.Contains(ticks, t => t.Label == "01:00");

        var days = HistoricalAxis.Ticks(origin, Brussels, TimeSpan.Zero, TimeSpan.FromHours(72), 8);
        Assert.InRange(days.Count, 3, 9);
        Assert.Contains(days, t => t.Label.StartsWith("Mon 21 Dec", StringComparison.Ordinal));
        Assert.Empty(HistoricalAxis.Ticks(origin, Brussels, TimeSpan.FromHours(1), TimeSpan.FromHours(1), 5));
    }

    [Fact]
    public void Reduced_points_carry_counted_marks_and_explicit_breaks()
    {
        var context = Guid.NewGuid();
        ChartPoint[] points =
        [
            new(TimeSpan.FromSeconds(1), 5, ChartPointKind.Success, context),
            new(TimeSpan.FromSeconds(2), null, ChartPointKind.Loss, context, Weight: 7),
            new(TimeSpan.FromSeconds(30), 6, ChartPointKind.Success, context, BreakBefore: true),
            new(TimeSpan.FromSeconds(31), 9, ChartPointKind.Success, context),
        ];
        var series = new ChartSeries(8);
        series.Replace(points, preDerived: true);
        Assert.True(series.PreDerived);
        var drawn = ChartDecimator.Decimate(series.Since(TimeSpan.Zero), TimeSpan.Zero, TimeSpan.FromSeconds(40), 40, TimeSpan.FromHours(1));
        Assert.Equal(7, drawn.Markers.Single(m => m.Kind == ChartMarkerKind.Loss).Count); // 7 failed attempts, one mark
        Assert.False(drawn.Columns.Single(c => c.X == 30).ConnectToPrevious); // explicit break: no line across the hole
        Assert.True(drawn.Columns.Single(c => c.X == 31).ConnectToPrevious);
    }
}
