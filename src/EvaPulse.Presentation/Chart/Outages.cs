using System.Globalization;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.Chart;

// 6.5-m3.2 — observed interface outages as spans (start → recovery), separate from measured failures. A span exists only
// while monitoring is requested (Play) and Windows shows the selected interface down; it never creates a sample, a
// failure, a loss attempt or an RTT. Pause, Stop, sleep and an interface switch end the observation ("end not observed"),
// never a recovery.

public enum OutageKind
{
    /// <summary>Windows reports the interface's operational status down.</summary>
    LinkDown,

    /// <summary>The Wi-Fi adapter reports no association.</summary>
    WifiDisconnected,

    /// <summary>The adapter was listed during this observation and is no longer listed (removed, disabled or driver reset — not distinguished).</summary>
    AdapterUnavailable,
}

public enum OutageEnd
{
    Open,

    /// <summary>Windows shows the interface up again (link restored — not yet a statement about probe reachability).</summary>
    Restored,

    /// <summary>Monitoring paused / stopped, computer slept or interface switched while it was down: the end was not observed.</summary>
    ObservationEnded,
}

/// <param name="Start">First read that showed it down (detection time).</param>
/// <param name="StartObserved">True when the previous read during this observation showed it up (a transition was seen);
/// false when it was already down when the observation began.</param>
public sealed record OutageSpan(TimeSpan Start, OutageKind Kind, string Interface, bool StartObserved, string Evidence)
{
    public TimeSpan? End { get; init; }

    public OutageEnd EndKind { get; init; } = OutageEnd.Open;

    public string? EndReason { get; init; }

    public bool IsOpen => EndKind == OutageEnd.Open;

    public string Title => Kind switch
    {
        OutageKind.WifiDisconnected => "Wi-Fi disconnected",
        OutageKind.AdapterUnavailable => "Adapter unavailable",
        _ => "Link down",
    };

    /// <summary>Duration up to <paramref name="now"/> while open.</summary>
    public TimeSpan Duration(TimeSpan now) => (End ?? now) - Start;

    public static string DurationText(TimeSpan duration)
    {
        var d = duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
        return d.TotalSeconds < 60
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Floor(d.TotalSeconds):0} s")
            : d.TotalHours < 1
                ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalMinutes} min {d.Seconds:00} s")
                : string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours} h {d.Minutes:00} min");
    }

    /// <summary>Hover / list text: facts only (what was read, when, how it ended).</summary>
    public string Describe(Func<TimeSpan, string> time, TimeSpan now)
    {
        var start = StartObserved ? $"from {time(Start)}" : $"already down at {time(Start)} (earlier start not observed)";
        var end = EndKind switch
        {
            OutageEnd.Restored => $"until {time(End!.Value)} — interface up again (probe reachability is shown by the probes)",
            OutageEnd.ObservationEnded => $"until {time(End!.Value)} — observation ended ({EndReason}); end of the outage not observed",
            _ => "ongoing",
        };
        var what = Kind switch
        {
            OutageKind.AdapterUnavailable => "adapter no longer listed by Windows (removed, disabled or driver reset — not distinguished)",
            OutageKind.WifiDisconnected => "Wi-Fi adapter not associated (reason not reported)",
            _ => "operational status down (cause not reported — not necessarily an unplugged cable)",
        };
        return $"{Title.ToUpperInvariant()} · {DurationText(Duration(now))} · {Interface}\n{start}, {end}\n{what}\n"
            + $"All three probes unavailable — no measurement (not counted as loss)\nEvidence: {Evidence}";
    }
}

/// <summary>Bounded log of outage spans of one Pulsator, fed from its own interface reads (UI thread).</summary>
public sealed class OutageLog
{
    public const int Capacity = 64;
    private readonly List<OutageSpan> _spans = [];
    private readonly int _capacity;

    public OutageLog(int capacity = Capacity) => _capacity = Math.Max(1, capacity);

    /// <summary>m5 review: adds a recorded span as stored (no classification, no merging).</summary>
    public void Restore(OutageSpan span)
    {
        ArgumentNullException.ThrowIfNull(span);
        _spans.Add(span);
        if (_spans.Count > _capacity)
        {
            _spans.RemoveAt(0);
        }

        Version++;
    }

    /// <summary>Changes on every open / close / change (chart redraw key).</summary>
    public long Version { get; private set; }

    public OutageSpan? Current => _spans.Count > 0 && _spans[^1].IsOpen ? _spans[^1] : null;

    public IReadOnlyList<OutageSpan> All() => _spans.ToArray();

    /// <summary>Spans intersecting [start, end] (an open span reaches <paramref name="now"/>).</summary>
    public IReadOnlyList<OutageSpan> Between(TimeSpan start, TimeSpan end, TimeSpan now) =>
        _spans.Where(s => s.Start <= end && (s.End ?? now) >= start).ToArray();

    /// <summary>
    /// One read while monitoring: <paramref name="down"/> null = up. Opens a span, keeps it (the kind follows the latest
    /// read, e.g. link down → adapter unavailable), or closes it as restored.
    /// </summary>
    public void Observe(OutageKind? down, TimeSpan at, string interfaceName, bool transitionObserved, string evidence)
    {
        var current = Current;
        if (down is null)
        {
            if (current is not null)
            {
                Replace(current with { End = at, EndKind = OutageEnd.Restored });
            }

            return;
        }

        if (current is null)
        {
            _spans.Add(new OutageSpan(at, down.Value, interfaceName, transitionObserved, evidence));
            if (_spans.Count > _capacity)
            {
                _spans.RemoveAt(0);
            }

            Version++;
        }
        else if (current.Kind != down.Value)
        {
            Replace(current with { Kind = down.Value });
        }
    }

    /// <summary>The observation stops while a span is open: it ends as "not observed", never as a recovery.</summary>
    public void EndObservation(TimeSpan at, string reason)
    {
        if (Current is { } current)
        {
            Replace(current with { End = at, EndKind = OutageEnd.ObservationEnded, EndReason = reason });
        }
    }

    private void Replace(OutageSpan span)
    {
        _spans[^1] = span;
        Version++;
    }

    /// <summary>
    /// Classifies one interface read: Known false when the read says nothing (no IPv4 state read) — the span is then
    /// neither opened nor closed. Not listed counts only when the adapter was listed earlier in this observation (a saved
    /// adapter missing from the start is not evidence of an outage).
    /// </summary>
    public static (bool Known, OutageKind? Down) Classify(InterfaceObservation observation, bool listedBefore)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (!observation.Listed)
        {
            return listedBefore ? (true, OutageKind.AdapterUnavailable) : (false, null);
        }

        if (observation.Kind == AdapterKind.WiFi && observation.Wifi?.Status == WifiStatus.NotConnected)
        {
            return (true, OutageKind.WifiDisconnected);
        }

        return observation.Snapshot?.IsUp switch
        {
            false => (true, OutageKind.LinkDown),
            true => (true, null),
            _ => (false, null),
        };
    }
}
