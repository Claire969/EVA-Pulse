using System;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// Smooth movement of the signal needle / bar toward the latest quality sample.
/// Pure and clock-driven (no WPF animation), so it can be tested:
/// <list type="bullet">
/// <item>a new target starts from the value currently shown (no jump back to 0);</item>
/// <item>the same target again does nothing — the movement is never restarted by identical samples;</item>
/// <item>once the duration has elapsed the shown value equals the target exactly (it cannot stall in between).</item>
/// </list>
/// The numeric percentage is never taken from here: it is the sample itself.
/// </summary>
public sealed class SignalTween
{
    /// <summary>Default movement duration.</summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMilliseconds(350);

    private readonly TimeSpan _duration;
    private double _from;
    private DateTimeOffset _start;

    /// <summary>Creates a tween resting at 0.</summary>
    /// <param name="duration">Movement duration; <see cref="TimeSpan.Zero"/> or less means "jump".</param>
    public SignalTween(TimeSpan? duration = null)
    {
        _duration = duration ?? DefaultDuration;
    }

    /// <summary>Latest target (0–100).</summary>
    public double Target { get; private set; }

    /// <summary>Number of times a movement was started (diagnostics and tests).</summary>
    public int Starts { get; private set; }

    /// <summary>
    /// Sets the target. Returns false (and changes nothing) when it equals the current target.
    /// </summary>
    /// <param name="target">New target, clamped to 0–100; NaN is treated as 0.</param>
    /// <param name="now">Current time.</param>
    public bool Retarget(double target, DateTimeOffset now)
    {
        target = double.IsNaN(target) ? 0 : Math.Clamp(target, 0, 100);
        if (target.Equals(Target))
        {
            return false;
        }

        _from = ValueAt(now);
        _start = now;
        Target = target;
        Starts++;
        return true;
    }

    /// <summary>Places the tween on <paramref name="target"/> immediately (first sample, style switch).</summary>
    /// <param name="target">Value to show, clamped to 0–100.</param>
    public void Jump(double target)
    {
        target = double.IsNaN(target) ? 0 : Math.Clamp(target, 0, 100);
        Target = target;
        _from = target;
        _start = DateTimeOffset.MinValue;
    }

    /// <summary>Value to draw at <paramref name="now"/>: eased (cubic out) from the previous position to the target.</summary>
    /// <param name="now">Current time.</param>
    public double ValueAt(DateTimeOffset now)
    {
        if (_duration <= TimeSpan.Zero || _start == DateTimeOffset.MinValue)
        {
            return Target;
        }

        var t = (now - _start).TotalMilliseconds / _duration.TotalMilliseconds;
        if (t >= 1 || t < 0)
        {
            return t < 0 ? _from : Target;
        }

        var eased = 1 - Math.Pow(1 - t, 3);
        return _from + ((Target - _from) * eased);
    }

    /// <summary>True when the drawn value has reached the target (no more frames needed).</summary>
    /// <param name="now">Current time.</param>
    public bool IsSettled(DateTimeOffset now) => ValueAt(now).Equals(Target);
}
