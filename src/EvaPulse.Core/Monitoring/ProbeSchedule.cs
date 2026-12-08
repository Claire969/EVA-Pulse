namespace EvaPulse.Core.Monitoring;

/// <summary>
/// Drift-free schedule: slot <c>n</c> is due at <c>Anchor + n × Interval</c> on the monotonic clock.
/// </summary>
/// <remarks>
/// Due times are computed from the anchor, never from the previous send, so delays (timer
/// resolution, thread-pool latency, slow probes) never accumulate. When the caller is late by one
/// interval or more (system sleep, heavy load), the missed slots are skipped and counted rather than
/// fired in a burst. Not thread-safe: owned by one probe loop.
/// </remarks>
public sealed class ProbeSchedule
{
    public ProbeSchedule(TimeSpan anchor, TimeSpan interval)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        Anchor = anchor;
        Interval = interval;
    }

    public TimeSpan Anchor { get; }

    public TimeSpan Interval { get; }

    /// <summary>Index of the next slot to execute (0-based).</summary>
    public long NextSlot { get; private set; }

    /// <summary>Slots skipped because the caller was at least one interval late.</summary>
    public long MissedSlots { get; private set; }

    /// <summary>How late the most recent <see cref="Advance"/> call was relative to its slot's due time (≥ 0).</summary>
    public TimeSpan LastLateness { get; private set; }

    /// <summary>Due time of the next slot.</summary>
    public TimeSpan NextDue => DueTime(NextSlot);

    public TimeSpan DueTime(long slot) => Anchor + TimeSpan.FromTicks(checked(Interval.Ticks * slot));

    /// <summary>
    /// Marks the next slot as executed at <paramref name="now"/> and returns its index.
    /// If <paramref name="now"/> is past the following slot(s), those are skipped and counted.
    /// </summary>
    public long Advance(TimeSpan now)
    {
        var slot = NextSlot;
        var late = now - DueTime(slot);
        LastLateness = late > TimeSpan.Zero ? late : TimeSpan.Zero;
        if (late >= Interval)
        {
            var skipped = late.Ticks / Interval.Ticks;
            MissedSlots += skipped;
            slot += skipped;
        }

        NextSlot = slot + 1;
        return slot;
    }
}
