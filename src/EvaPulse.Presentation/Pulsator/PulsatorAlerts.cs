using System.Globalization;
using System.Text.Json.Nodes;
using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Presentation.Pulsator;

// 6.5-m2 — Pulsator alert basics: opt-in per probe, a latency threshold and a consecutive-failure policy, per-target
// alarm state, explicit acknowledgement and a recovery indication. Fed only with measured samples of a running probe:
// never by stopped / paused / unavailable / discovery / route-refused states, local errors or cancelled attempts.

/// <summary>Alert settings of one probe (off by default).</summary>
public sealed record PulsatorAlertSettings
{
    public const int DefaultConsecutiveFailures = 3;
    public const int DefaultConsecutiveSlow = 3;

    public bool Enabled { get; init; }

    /// <summary>Latency degradation threshold in milliseconds; null = latency is not alerted.</summary>
    public int? LatencyThresholdMs { get; init; }

    /// <summary>Measured failures in a row that raise a failure alarm (default 3).</summary>
    public int ConsecutiveFailures { get; init; } = DefaultConsecutiveFailures;

    /// <summary>Answers at or above the threshold in a row that raise a degradation alarm (default 3).</summary>
    public int ConsecutiveSlow { get; init; } = DefaultConsecutiveSlow;

    /// <summary>6.5-m3: notify an alarm with a system sound (opt-in).</summary>
    public bool Sound { get; init; }

    /// <summary>6.5-m3: flash the window's taskbar button (opt-in; never steals focus).</summary>
    public bool Flash { get; init; }

    /// <summary>6.5-m3: a brief, restrained shake of the lights (opt-in; none under reduced motion).</summary>
    public bool Shake { get; init; }

    /// <summary>6.5-m3: also notify the recovery (same channels, gentler sound).</summary>
    public bool NotifyRecovery { get; init; }

    public bool HasNotifications => Enabled && (Sound || Flash || Shake);

    public static PulsatorAlertSettings Off { get; } = new();

    public string? Validate()
    {
        if (LatencyThresholdMs is { } ms && ms is < 1 or > 60_000)
        {
            return "The latency threshold must be between 1 and 60000 ms (or empty for none).";
        }

        if (ConsecutiveFailures is < 1 or > 100 || ConsecutiveSlow is < 1 or > 100)
        {
            return "The consecutive counts must be between 1 and 100.";
        }

        return null;
    }

    public JsonObject ToJson() => new()
    {
        ["enabled"] = Enabled,
        ["latencyMs"] = LatencyThresholdMs,
        ["failures"] = ConsecutiveFailures,
        ["slow"] = ConsecutiveSlow,
        ["sound"] = Sound,
        ["flash"] = Flash,
        ["shake"] = Shake,
        ["recovery"] = NotifyRecovery,
    };

    /// <summary>Reads saved settings; missing or invalid → off (never throws).</summary>
    public static PulsatorAlertSettings FromJson(JsonNode? node)
    {
        if (node is not JsonObject o)
        {
            return Off;
        }

        static int? Int(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out int i) ? i : null;
        static bool Bool(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out bool b) && b;
        var candidate = new PulsatorAlertSettings
        {
            Enabled = o["enabled"] is JsonValue e && e.TryGetValue(out bool enabled) && enabled,
            LatencyThresholdMs = Int(o, "latencyMs"),
            ConsecutiveFailures = Int(o, "failures") ?? DefaultConsecutiveFailures,
            ConsecutiveSlow = Int(o, "slow") ?? DefaultConsecutiveSlow,
            Sound = Bool(o, "sound"),
            Flash = Bool(o, "flash"),
            Shake = Bool(o, "shake"),
            NotifyRecovery = Bool(o, "recovery"),
        };
        return candidate.Validate() is null ? candidate : Off;
    }
}

public enum PulsatorAlertLevel
{
    None,

    /// <summary>Answers, but at or above the latency threshold for the configured count.</summary>
    Degraded,

    /// <summary>Measured failures (no answer / error answer) for the configured count.</summary>
    Failing,
}

/// <summary>A change worth notifying: a new alarm, or a recovery after one.</summary>
public sealed record PulsatorAlertTransition(PulsatorAlertLevel From, PulsatorAlertLevel To, TimeSpan At)
{
    public bool IsRaise => To > From;

    public bool IsRecovery => To == PulsatorAlertLevel.None && From != PulsatorAlertLevel.None;
}

/// <summary>Per-probe alarm state machine. Pure; driven by the probe's measured samples in send order.</summary>
public sealed class PulsatorAlertTracker
{
    private int _failRun;
    private int _slowRun;

    public PulsatorAlertLevel Level { get; private set; }

    /// <summary>The user acknowledged the current alarm (it stays shown, acknowledged, until it ends).</summary>
    public bool Acknowledged { get; private set; }

    /// <summary>An alarm ended with a healthy answer; shown until acknowledged or the next alarm.</summary>
    public bool Recovered { get; private set; }

    public TimeSpan? Since { get; private set; }

    /// <summary>
    /// Applies one sample. Only measured network outcomes count: local errors and cancelled attempts are ignored (not
    /// failures). Returns a transition when the level changes, otherwise null. Disabled settings never raise anything.
    /// </summary>
    public PulsatorAlertTransition? Observe(FinalizedSample sample, PulsatorAlertSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.Enabled)
        {
            Reset();
            return null;
        }

        if (sample.Outcome is ProbeOutcome.Cancelled or ProbeOutcome.LocalError)
        {
            return null;
        }

        var before = Level;
        if (sample.Outcome.IsSuccess() && sample.RoundTripTime is { } rtt)
        {
            _failRun = 0;
            var slow = settings.LatencyThresholdMs is { } limit && rtt.TotalMilliseconds >= limit;
            _slowRun = slow ? _slowRun + 1 : 0;
            if (!slow)
            {
                Level = PulsatorAlertLevel.None; // a healthy answer ends any alarm (recovery)
            }
            else if (Level == PulsatorAlertLevel.Failing || _slowRun >= settings.ConsecutiveSlow)
            {
                Level = PulsatorAlertLevel.Degraded; // answering again but slow, or slow long enough
            }
        }
        else if (sample.Outcome.IsFailure())
        {
            _slowRun = 0;
            _failRun++;
            if (_failRun >= settings.ConsecutiveFailures)
            {
                Level = PulsatorAlertLevel.Failing;
            }
        }

        if (Level == before)
        {
            return null;
        }

        var transition = new PulsatorAlertTransition(before, Level, sample.SentAt);
        if (transition.IsRaise)
        {
            Acknowledged = false;
            Recovered = false;
            Since = sample.SentAt;
        }
        else if (transition.IsRecovery)
        {
            Recovered = true;
            Acknowledged = false;
            Since = null;
        }

        return transition;
    }

    /// <summary>Acknowledges the current alarm, or dismisses the recovery indication.</summary>
    public void Acknowledge()
    {
        if (Level != PulsatorAlertLevel.None)
        {
            Acknowledged = true;
        }

        Recovered = false;
    }

    /// <summary>
    /// Stop, pause, unavailable, discovery, context change or sleep: counting restarts and any alarm ends without a
    /// recovery claim (nothing was measured).
    /// </summary>
    public void Reset()
    {
        _failRun = 0;
        _slowRun = 0;
        Level = PulsatorAlertLevel.None;
        Acknowledged = false;
        Recovered = false;
        Since = null;
    }

    public string Text(PulsatorAlertSettings settings) => Level switch
    {
        PulsatorAlertLevel.Failing => string.Create(CultureInfo.InvariantCulture,
            $"ALARM — {settings.ConsecutiveFailures}+ measured failures in a row{(Acknowledged ? " (acknowledged)" : string.Empty)}"),
        PulsatorAlertLevel.Degraded => string.Create(CultureInfo.InvariantCulture,
            $"Degraded — {settings.ConsecutiveSlow}+ answers ≥ {settings.LatencyThresholdMs} ms{(Acknowledged ? " (acknowledged)" : string.Empty)}"),
        _ when Recovered => "Recovered",
        _ => settings.Enabled ? "Alerts on" : "Alerts off",
    };
}
