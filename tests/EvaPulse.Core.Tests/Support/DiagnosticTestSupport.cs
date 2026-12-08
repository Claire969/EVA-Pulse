using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Core.Tests.Support;

/// <summary>
/// Builds realistic snapshots deterministically: outcomes are fed into a real
/// <see cref="StatisticsEngine"/> driven by a fake clock (one request every 200 ms).
/// </summary>
internal static class Snap
{
    public static StatisticsSnapshot Stats(ProbeKind kind, IEnumerable<ProbeOutcome> outcomes)
    {
        var clock = new FakeClock();
        var context = Probe.Context(kind);
        var engine = new StatisticsEngine(context, new StatisticsOptions { SampleCapacity = 10_000, MaxOutstandingRequests = 10 }, clock);

        long seq = 0;
        foreach (var outcome in outcomes)
        {
            seq++;
            var sentAt = Probe.SentAt(seq);
            Assert.True(engine.TryRegisterSent(seq, sentAt));
            engine.RecordResult(Probe.Result(context, seq, outcome, outcome.IsTargetResponse() ? 10 : null, sentAt));
            clock.Elapsed = sentAt + TimeSpan.FromMilliseconds(100);
        }

        return engine.GetSnapshot();
    }

    public static ProbeSnapshot Active(ProbeKind kind, IEnumerable<ProbeOutcome> outcomes, bool sendingSuspended = false) =>
        Build(kind, ProbeRunStatus.Active, Stats(kind, outcomes), sendingSuspended: sendingSuspended);

    public static ProbeSnapshot Responding(ProbeKind kind, int count = 30) =>
        Active(kind, Repeat(ProbeOutcome.Success, count));

    public static ProbeSnapshot NotResponding(ProbeKind kind) =>
        Active(kind, Repeat(ProbeOutcome.Success, 30).Concat(Repeat(ProbeOutcome.Timeout, 3)));

    public static ProbeSnapshot Build(
        ProbeKind kind,
        ProbeRunStatus status,
        StatisticsSnapshot? stats = null,
        ProbeIdleReason idleReason = ProbeIdleReason.None,
        bool sendingSuspended = false,
        bool fromEndedContext = false) => new()
        {
            Kind = kind,
            Status = status,
            IdleReason = idleReason,
            Statistics = stats,
            StatisticsFromEndedContext = fromEndedContext,
            StatisticsEndedAtUtc = fromEndedContext ? new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero) : null,
            ContextsStarted = stats is null ? 0 : 1,
            MissedSlots = 0,
            AbandonedAttempts = 0,
            AbandonedStillRunning = sendingSuspended ? 8 : 0,
            SendingSuspended = sendingSuspended,
            ProbeExceptions = 0,
            SuspendedAttempts = 0,
        };

    public static MonitoringSnapshot Running(params ProbeSnapshot[] probes) => new()
    {
        State = MonitoringState.Running,
        SessionStartedAt = TimeSpan.Zero,
        SessionDuration = TimeSpan.FromMinutes(1),
        Probes = probes.ToDictionary(p => p.Kind),
    };

    public static IEnumerable<ProbeOutcome> Repeat(ProbeOutcome outcome, int count) => Enumerable.Repeat(outcome, count);

    /// <summary>Assessment with a given health, for truth-table tests.</summary>
    public static ProbeAssessment Health(ProbeKind kind, ProbeHealth health, ProbeIdleReason reason = ProbeIdleReason.None) =>
        new(kind, health, health.ToString(), reason, health == ProbeHealth.Degraded ? 7.5 : null);

    public static Dictionary<ProbeKind, ProbeAssessment> Healths(ProbeHealth gateway, ProbeHealth internet, ProbeHealth dns) => new()
    {
        [ProbeKind.Gateway] = Health(ProbeKind.Gateway, gateway),
        [ProbeKind.Internet] = Health(ProbeKind.Internet, internet),
        [ProbeKind.Dns] = Health(ProbeKind.Dns, dns),
    };
}
