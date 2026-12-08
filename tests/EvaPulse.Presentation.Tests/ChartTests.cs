using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;
using EvaPulse.Presentation.Chart;

namespace EvaPulse.Presentation.Tests;

/// <summary>Min/max-per-pixel decimation: nothing important may disappear, nothing may be invented.</summary>
public sealed class ChartDecimatorTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(550);

    private static ChartPoint Ok(int ms, double rtt, Guid? context = null) =>
        new(TimeSpan.FromMilliseconds(ms), rtt, ChartPointKind.Success, context ?? A);

    private static ChartPoint Lost(int ms, Guid? context = null) =>
        new(TimeSpan.FromMilliseconds(ms), null, ChartPointKind.Loss, context ?? A);

    /// <summary>60 s at 200 ms = 300 points into 100 columns.</summary>
    private static List<ChartPoint> Steady(double rtt = 5) =>
        [.. Enumerable.Range(1, 300).Select(i => Ok(i * 200, rtt))];

    private static DecimatedSeries Run(IReadOnlyList<ChartPoint> points, int width = 100) =>
        ChartDecimator.Decimate(points, TimeSpan.Zero, TimeSpan.FromSeconds(60), width, Gap);

    [Fact]
    public void One_spike_among_many_samples_survives_decimation()
    {
        var points = Steady();
        points[150] = Ok(151 * 200, 480);

        var result = Run(points);

        Assert.Equal(480, result.MaximumMs);
        Assert.Contains(result.Columns, c => c.Maximum == 480 && c.Minimum <= 480);
        Assert.True(result.Columns.Count <= 100);
    }

    [Fact]
    public void Each_column_keeps_its_minimum_and_maximum()
    {
        List<ChartPoint> points = [Ok(100, 4), Ok(200, 90), Ok(300, 2)];
        var result = ChartDecimator.Decimate(points, TimeSpan.Zero, TimeSpan.FromSeconds(60), 10, Gap);

        var column = Assert.Single(result.Columns);
        Assert.Equal(2, column.Minimum);
        Assert.Equal(90, column.Maximum);
        Assert.Equal(4, column.Entry);
        Assert.Equal(2, column.Exit);
    }

    [Fact]
    public void Loss_is_a_marker_and_breaks_the_line_without_a_zero()
    {
        var points = Steady();
        points[150] = Lost(151 * 200);

        var result = Run(points);

        Assert.Contains(result.Markers, m => m.Kind == ChartMarkerKind.Loss);
        Assert.DoesNotContain(result.Columns, c => c.Minimum == 0);
        Assert.Contains(result.Columns.Skip(1), c => !c.ConnectToPrevious);
    }

    [Fact]
    public void Line_is_never_drawn_across_a_loss_even_inside_one_column()
    {
        List<ChartPoint> points = [Ok(100, 5), Lost(200), Ok(300, 7)];
        var result = ChartDecimator.Decimate(points, TimeSpan.Zero, TimeSpan.FromSeconds(60), 1, Gap);

        Assert.Equal(2, result.Columns.Count);
        Assert.All(result.Columns, c => Assert.False(c.ConnectToPrevious));
        Assert.Contains(result.Markers, m => m.Kind == ChartMarkerKind.Loss);
    }

    [Fact]
    public void Local_errors_are_marked_apart_from_loss()
    {
        List<ChartPoint> points = [Ok(100, 5), new(TimeSpan.FromMilliseconds(5_000), null, ChartPointKind.LocalError, A), Ok(10_000, 6)];
        var result = Run(points);

        Assert.Contains(result.Markers, m => m.Kind == ChartMarkerKind.LocalError);
        Assert.DoesNotContain(result.Markers, m => m.Kind == ChartMarkerKind.Loss);
    }

    [Fact]
    public void Context_change_is_marked_and_not_joined()
    {
        List<ChartPoint> points = [Ok(10_000, 5), Ok(10_200, 5), Ok(10_400, 30, B), Ok(10_600, 31, B)];
        var result = Run(points, width: 600);

        Assert.Contains(result.Markers, m => m.Kind == ChartMarkerKind.ContextStart);
        var firstOfB = result.Columns.First(c => c.Minimum >= 30);
        Assert.False(firstOfB.ConnectToPrevious);
    }

    [Fact]
    public void Missing_samples_longer_than_the_gap_break_the_line()
    {
        List<ChartPoint> points = [Ok(10_000, 5), Ok(10_200, 5), Ok(20_000, 5), Ok(20_200, 5)];
        var result = Run(points, width: 600);

        var afterGap = result.Columns.First(c => c.X >= 200);
        Assert.False(afterGap.ConnectToPrevious);
        Assert.True(result.Columns.Last().ConnectToPrevious);
    }

    [Fact]
    public void Response_errors_are_plotted_and_marked()
    {
        List<ChartPoint> points = [Ok(100, 5), new(TimeSpan.FromMilliseconds(300), 40, ChartPointKind.ResponseError, A)];
        var result = Run(points);

        Assert.Equal(40, result.MaximumMs);
        Assert.Contains(result.Markers, m => m.Kind == ChartMarkerKind.ResponseError);
    }

    [Fact]
    public void Points_outside_the_window_and_degenerate_sizes_are_ignored()
    {
        List<ChartPoint> points = [Ok(-1_000, 900), Ok(100, 5), Ok(70_000, 800)];
        Assert.Equal(5, Run(points).MaximumMs);
        Assert.Empty(ChartDecimator.Decimate(points, TimeSpan.Zero, TimeSpan.FromSeconds(60), 0, Gap).Columns);
        Assert.Empty(ChartDecimator.Decimate(points, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60), 100, Gap).Columns);
    }
}

public sealed class ChartScaleTests
{
    [Theory]
    [InlineData(0, 5)]
    [InlineData(3, 5)]
    [InlineData(9.5, 20)]
    [InlineData(42, 50)]
    [InlineData(95, 200)]
    [InlineData(450, 500)]
    [InlineData(1200, 2000)]
    public void Maximum_is_a_nice_value_with_headroom(double data, double expected)
    {
        var scale = ChartScale.For(data);
        Assert.Equal(expected, scale.MaximumMs);
        Assert.Equal(5, scale.Ticks.Count);
        Assert.Equal(0, scale.Ticks[0]);
        Assert.Equal(expected, scale.Ticks[^1]);
    }

    [Fact]
    public void Labels_switch_to_seconds()
    {
        Assert.Equal("12.5 ms", ChartScale.Label(12.5));
        Assert.Equal("1.5 s", ChartScale.Label(1500));
    }
}

public sealed class ChartSeriesTests
{
    private static FinalizedSample Sample(long seq, ProbeOutcome outcome = ProbeOutcome.Success, double? ms = 5) =>
        new(seq, TimeSpan.FromMilliseconds(200 * seq), outcome, ms is { } v ? TimeSpan.FromMilliseconds(v) : null);

    [Fact]
    public void Samples_are_added_once_and_cancelled_ones_skipped()
    {
        var series = new ChartSeries();
        var context = Guid.NewGuid();
        series.Append(context, [Sample(1), Sample(2), Sample(3, ProbeOutcome.Cancelled, null)]);
        series.Append(context, [Sample(2), Sample(3, ProbeOutcome.Cancelled, null), Sample(4, ProbeOutcome.Timeout, null)]);

        Assert.Equal(3, series.Count);
        Assert.Equal(4, series.LastSequence);
        var points = series.Since(TimeSpan.Zero);
        Assert.Equal(ChartPointKind.Loss, points[^1].Kind);
        Assert.Null(points[^1].RttMs);
    }

    [Fact]
    public void New_context_restarts_sequence_numbering_and_keeps_history()
    {
        var series = new ChartSeries();
        series.Append(Guid.NewGuid(), [Sample(1), Sample(2)]);
        var next = Guid.NewGuid();
        series.Append(next, [Sample(1)]);

        Assert.Equal(next, series.ContextId);
        Assert.Equal(1, series.LastSequence);
        Assert.Equal(3, series.Count);
    }

    [Fact]
    public void History_is_bounded()
    {
        var series = new ChartSeries(capacity: 50);
        series.Append(Guid.NewGuid(), [.. Enumerable.Range(1, 500).Select(i => Sample(i))]);
        Assert.Equal(50, series.Count);
    }

    [Fact]
    public void Batch_without_context_is_ignored()
    {
        var series = new ChartSeries();
        series.Append(null, [Sample(1)]);
        Assert.Equal(0, series.Count);
    }
}
