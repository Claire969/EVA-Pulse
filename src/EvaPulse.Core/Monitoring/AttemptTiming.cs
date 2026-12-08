using EvaPulse.Core.Models;

namespace EvaPulse.Core.Monitoring;

/// <summary>
/// Pure timing rules applied to every probe attempt. Kept separate so they can be tested
/// deterministically, without real time.
/// </summary>
public static class AttemptTiming
{
    /// <summary>
    /// Safety margin on top of the probe timeout before the engine gives up on a probe
    /// implementation that does not return. The outcome is still a timeout.
    /// </summary>
    public static readonly TimeSpan HardDeadlineGrace = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How much longer than "timeout + grace" an attempt must have lasted before we conclude the
    /// computer itself was suspended or frozen during the attempt.
    /// </summary>
    public static readonly TimeSpan SuspendTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Minimum pause in the schedule reported as a <see cref="MonitoringEventKind.ScheduleGap"/>.</summary>
    public static readonly TimeSpan MinimumReportedGap = TimeSpan.FromSeconds(2);

    /// <summary>Hard deadline for one attempt.</summary>
    public static TimeSpan HardDeadline(TimeSpan timeout) => timeout + HardDeadlineGrace;

    /// <summary>
    /// Outcome recorded for a probe response. A reply whose response time exceeds the
    /// timeout is a timeout (it arrived too late to count).
    /// </summary>
    public static ProbeOutcome OutcomeOf(ProbeResponse response, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.Outcome.IsTargetResponse() && response.RoundTripTime > timeout
            ? ProbeOutcome.Timeout
            : response.Outcome;
    }

    /// <summary>
    /// True when a failed attempt lasted so much longer than the hard deadline that the computer
    /// must have been suspended (sleep, hibernation) or frozen while it was in flight.
    /// Such a failure says nothing about the network: it is recorded as cancelled, not as loss.
    /// Successes and DNS error answers are never reclassified — they are real answers.
    /// </summary>
    public static bool WasInterruptedBySuspend(ProbeOutcome outcome, TimeSpan elapsed, TimeSpan timeout) =>
        outcome.IsFailure()
        && !outcome.IsTargetResponse()
        && elapsed > HardDeadline(timeout) + SuspendTolerance;

    /// <summary>
    /// Lateness from which a schedule pause is reported: the larger of 2 s and five intervals,
    /// so ordinary timer jitter is never reported.
    /// </summary>
    public static TimeSpan ReportableGap(TimeSpan interval)
    {
        var fiveIntervals = interval * 5;
        return fiveIntervals > MinimumReportedGap ? fiveIntervals : MinimumReportedGap;
    }
}
