using System.Globalization;

namespace EvaPulse.Presentation.Chart;

/// <summary>One labelled tick of a time axis (offset on the chart's time base).</summary>
public readonly record struct AxisTick(TimeSpan At, string Label);

/// <summary>
/// 6.5-m5.1 — time axis of a recorded session: real local clock times (not "now" / "−5 min"), on round local steps
/// (1 s … 1 day) chosen so labels do not overlap; the date is shown on the first tick and whenever the day changes
/// (midnight, multi-day events). The data stays in UTC; only the labels are local. The live Pulsator axis is unchanged.
/// </summary>
public static class HistoricalAxis
{
    private static readonly TimeSpan[] Steps =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(3),
        TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromDays(1), TimeSpan.FromDays(2), TimeSpan.FromDays(7),
    ];

    /// <summary>Ticks for [start, end] of a time base starting at <paramref name="originUtc"/>, at most <paramref name="maxTicks"/>.</summary>
    public static IReadOnlyList<AxisTick> Ticks(DateTimeOffset originUtc, TimeZoneInfo zone, TimeSpan start, TimeSpan end, int maxTicks)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (end <= start || maxTicks < 1)
        {
            return [];
        }

        var span = end - start;
        var step = Steps.FirstOrDefault(s => span.Ticks / s.Ticks <= maxTicks);
        if (step == default)
        {
            step = TimeSpan.FromDays(Math.Ceiling(span.TotalDays / maxTicks));
        }

        var localStart = TimeZoneInfo.ConvertTime(originUtc + start, zone);
        var localEnd = TimeZoneInfo.ConvertTime(originUtc + end, zone);

        // first round local time at or after the start (days align on local midnight)
        var first = step >= TimeSpan.FromDays(1)
            ? localStart.Date.AddDays(localStart.TimeOfDay > TimeSpan.Zero ? 1 : 0)
            : localStart.Date + TimeSpan.FromTicks((localStart.TimeOfDay.Ticks + step.Ticks - 1) / step.Ticks * step.Ticks);
        var withSeconds = step < TimeSpan.FromMinutes(1);
        var multiDay = localStart.Date != localEnd.Date;
        var ticks = new List<AxisTick>();
        DateTime? previousDay = null;
        for (var local = first; local <= localEnd.DateTime && ticks.Count <= maxTicks; local += step)
        {
            var utc = new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
            var at = utc - originUtc;
            if (at < start || at > end)
            {
                continue;
            }

            var time = local.ToString(withSeconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture);
            var showDate = multiDay && (previousDay is null || previousDay != local.Date);
            ticks.Add(new AxisTick(at, showDate ? local.ToString("ddd dd MMM ", CultureInfo.InvariantCulture) + time : time));
            previousDay = local.Date;
        }

        return ticks;
    }
}
