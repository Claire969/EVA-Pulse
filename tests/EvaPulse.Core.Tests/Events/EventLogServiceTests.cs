using System.Net;
using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Events;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Tests.Support;
using static EvaPulse.Core.Diagnostics.ProbeHealth;

namespace EvaPulse.Core.Tests.Events;

/// <summary>Event log behaviour, driven by a fake clock (fully deterministic).</summary>
public class EventLogServiceTests
{
    private readonly FakeClock _clock = new();
    private readonly EventLogService _log;

    public EventLogServiceTests() => _log = new EventLogService(_clock);

    private static MonitoringEvent Event(MonitoringEventKind kind, ProbeKind? probe = null, MonitoringContext? context = null,
        ProbeIdleReason reason = ProbeIdleReason.None, TimeSpan? duration = null) =>
        new(kind, DateTimeOffset.UtcNow, probe, context, reason, Duration: duration);

    private static DiagnosticReport Report(ProbeHealth g, ProbeHealth i, ProbeHealth d) =>
        DiagnosticEngine.Decide(running: true, Snap.Healths(g, i, d));

    private IReadOnlyList<string> Messages() => _log.GetEntries().Select(e => e.Message).ToList();

    // ----- Basics --------------------------------------------------------------------------------------

    [Fact]
    public void Entries_AreTimestamped_WithSeverityAndCategory()
    {
        _clock.UtcNow = new DateTimeOffset(2026, 11, 26, 8, 30, 0, TimeSpan.Zero);

        _log.RecordApplicationStarted();
        _log.Add(Severity.Warning, EventCategory.Settings, "Something to check");

        var entries = _log.GetEntries();
        Assert.Equal(2, entries.Count);
        Assert.Equal("Application started", entries[0].Message);
        Assert.Equal(Severity.Information, entries[0].Severity);
        Assert.Equal(EventCategory.Application, entries[0].Category);
        Assert.Equal(_clock.UtcNow, entries[0].FirstOccurrenceUtc);
        Assert.Equal(_clock.UtcNow.ToLocalTime(), entries[0].LocalTime);
        Assert.True(entries[1].Id > entries[0].Id);
        Assert.Equal(1, entries[1].Count);
    }

    [Fact]
    public void SameEventImmediatelyRepeated_IsOneOccurrence()
    {
        _log.Add(Severity.Error, EventCategory.Network, "Network disconnected");
        _clock.Advance(TimeSpan.FromMilliseconds(5));
        _log.Add(Severity.Error, EventCategory.Network, "Network disconnected");
        _clock.Advance(TimeSpan.FromMilliseconds(5));
        _log.Add(Severity.Error, EventCategory.Network, "Network disconnected");

        var entry = Assert.Single(_log.GetEntries());
        Assert.Equal(1, entry.Count);
    }

    [Fact]
    public void SameEventWithinAMinute_IncrementsItsCount_InsteadOfAddingLines()
    {
        _clock.UtcNow = new DateTimeOffset(2026, 11, 26, 8, 0, 0, TimeSpan.Zero);
        _log.Add(Severity.Error, EventCategory.Gateway, "Gateway probe failure detected");
        _clock.Advance(TimeSpan.FromSeconds(5));
        _log.Add(Severity.Success, EventCategory.Gateway, "Gateway connectivity restored");
        _clock.Advance(TimeSpan.FromSeconds(5));
        _clock.UtcNow = _clock.UtcNow.AddSeconds(10);
        _log.Add(Severity.Error, EventCategory.Gateway, "Gateway probe failure detected");

        var entries = _log.GetEntries();
        Assert.Equal(2, entries.Count);
        Assert.Equal(2, entries[0].Count);
        Assert.Equal(entries[0].FirstOccurrenceUtc.AddSeconds(10), entries[0].LastOccurrenceUtc);
    }

    [Fact]
    public void SameEventAfterTheRepeatWindow_IsANewLine()
    {
        _log.Add(Severity.Error, EventCategory.Gateway, "Gateway probe failure detected");
        _log.Add(Severity.Success, EventCategory.Gateway, "Gateway connectivity restored");
        _clock.Advance(TimeSpan.FromSeconds(61));
        _log.Add(Severity.Error, EventCategory.Gateway, "Gateway probe failure detected");

        Assert.Equal(3, _log.GetEntries().Count);
    }

    [Fact]
    public void Memory_IsBounded()
    {
        var log = new EventLogService(_clock, new EventLogOptions { Capacity = 10 });

        for (var n = 1; n <= 25; n++)
        {
            log.Add(Severity.Information, EventCategory.Application, $"Event {n}");
        }

        var entries = log.GetEntries();
        Assert.Equal(10, entries.Count);
        Assert.Equal("Event 16", entries[0].Message);
        Assert.Equal("Event 25", entries[^1].Message);
        Assert.Equal(15, log.DroppedCount);
    }

    [Fact]
    public void ConcurrentWriters_AreSafe()
    {
        var log = new EventLogService(_clock, new EventLogOptions { Capacity = 500 });

        Parallel.For(0, 10_000, n => log.Add(Severity.Information, EventCategory.Application, $"Event {n}"));

        var entries = log.GetEntries();
        Assert.Equal(500, entries.Count);
        Assert.Equal(9_500, log.DroppedCount);
        Assert.Equal(10_000, log.Version);
        Assert.Equal(entries.Count, entries.Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void Changed_IsRaised_AndAFaultySubscriberCannotBreakLogging()
    {
        var raised = 0;
        _log.Changed += (_, _) => raised++;
        _log.Changed += (_, _) => throw new InvalidOperationException("Faulty subscriber");

        _log.Add(Severity.Information, EventCategory.Application, "One");
        _log.Add(Severity.Information, EventCategory.Application, "Two");

        Assert.Equal(2, raised);
        Assert.Equal(2, _log.GetEntries().Count);
    }

    // ----- Engine events -------------------------------------------------------------------------------

    [Fact]
    public void Disconnection_ReportedByAllProbes_IsOneLine_AndReconnectionIsLoggedOnce()
    {
        _log.Record(Event(MonitoringEventKind.SessionStarted));
        foreach (var kind in new[] { ProbeKind.Gateway, ProbeKind.Internet, ProbeKind.Dns })
        {
            _log.Record(Event(MonitoringEventKind.ContextEnded, kind, Probe.Context(kind), ProbeIdleReason.NetworkDisconnected));
        }

        _clock.Advance(TimeSpan.FromSeconds(20));
        foreach (var kind in new[] { ProbeKind.Gateway, ProbeKind.Internet, ProbeKind.Dns })
        {
            _log.Record(Event(MonitoringEventKind.ContextStarted, kind, Probe.Context(kind)));
        }

        var entries = _log.GetEntries();
        Assert.Single(entries, e => e.Message.StartsWith("Network disconnected", StringComparison.Ordinal) && e.Severity == Severity.Error);
        Assert.Single(entries, e => e.Message == "Network reconnected" && e.Severity == Severity.Success);
        Assert.Equal("Gateway probe: 192.168.1.1 via Wi-Fi (192.168.1.50)", entries.Single(e => e.Category == EventCategory.Gateway).Message);
        Assert.Contains("(query example.com)", entries.Single(e => e.Category == EventCategory.Dns).Message);
    }

    [Fact]
    public void UnguaranteedRouting_IsARoutineInformation()
    {
        var context = MonitoringContext.Create(ProbeKind.Internet, "wifi-1", "Wi-Fi", IPAddress.Parse("10.0.0.5"), "1.1.1.1", interfaceBindingGuaranteed: false);

        _log.Record(Event(MonitoringEventKind.ContextStarted, ProbeKind.Internet, context));

        var entry = Assert.Single(_log.GetEntries());
        Assert.Equal(Severity.Information, entry.Severity); // Phase 6.4.1 (design decision): routine caveat, not a recurring Warning
        Assert.Contains("routing through this adapter is not guaranteed", entry.Message);
    }

    [Fact]
    public void RouteProblems_WarnOnceUntilRecoveryOrNewContext()
    {
        var context = MonitoringContext.Create(ProbeKind.Internet, "wifi-1", "Wi-Fi", IPAddress.Parse("10.0.0.5"), "1.1.1.1", interfaceBindingGuaranteed: false);
        MonitoringEvent Route(string verdict) => new(MonitoringEventKind.RouteChanged, DateTimeOffset.UnixEpoch, ProbeKind.Internet, context, Detail: verdict);

        _log.Record(Route("Matched"));     // routine: nothing
        _log.Record(Route("Mismatch"));    // warning
        _log.Record(Route("Unavailable")); // still a problem: deduplicated
        _log.Record(Route("Matched"));     // recovery
        _log.Record(Route("Mismatch"));    // a new problem: warned again

        // Occurrences, not lines: the log groups a recent recurrence of the same message into one line (Count).
        static int Warnings(IEnumerable<EventLogEntry> entries) =>
            entries.Where(e => e.Severity == Severity.Warning && e.Message.Contains("another adapter", StringComparison.Ordinal)).Sum(e => e.Count);

        var entries = _log.GetEntries();
        Assert.Equal(2, Warnings(entries)); // the problem, then the new problem after recovery — not the Unavailable step
        Assert.Equal(1, entries.Where(e => e.Severity == Severity.Information && e.Message.Contains("matches Wi-Fi again", StringComparison.Ordinal)).Sum(e => e.Count));
        Assert.DoesNotContain(entries, e => e.Message.Contains("could not be verified", StringComparison.Ordinal));

        _log.Record(Event(MonitoringEventKind.ContextStarted, ProbeKind.Internet, context)); // new context resets
        _log.Record(Route("Mismatch"));
        Assert.Equal(3, Warnings(_log.GetEntries()));
    }

    [Fact]
    public void MissingGateway_IsLoggedAsAPausedProbe()
    {
        _log.Record(Event(MonitoringEventKind.ProbeIdle, ProbeKind.Gateway, reason: ProbeIdleReason.NoDefaultGateway));

        var entry = Assert.Single(_log.GetEntries());
        Assert.Equal(Severity.Warning, entry.Severity);
        Assert.Equal("Gateway probe paused: No IPv4 default gateway on this adapter", entry.Message);
    }

    [Fact]
    public void LongScheduleGap_FromThreeProbes_IsOneNeutralWarning()
    {
        // Phase 4 (design review): a timing gap alone does not prove an OS resume, so the wording stays neutral.
        foreach (var kind in new[] { ProbeKind.Gateway, ProbeKind.Internet, ProbeKind.Dns })
        {
            _log.Record(Event(MonitoringEventKind.ScheduleGap, kind, duration: TimeSpan.FromMinutes(12) + TimeSpan.FromSeconds(3)));
            _clock.Advance(TimeSpan.FromMilliseconds(300));
        }

        var entry = Assert.Single(_log.GetEntries());
        Assert.Equal(Severity.Warning, entry.Severity);
        Assert.Equal(EventCategory.System, entry.Category);
        Assert.StartsWith("Monitoring was paused for 12 min 3 s (scheduling gap).", entry.Message);
        Assert.Contains("not counted as packet loss", entry.Message);
        Assert.DoesNotContain("resume", entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NativePowerEvents_AreLoggedAsRealSuspendAndResume()
    {
        _log.Record(Event(MonitoringEventKind.SystemSuspending));
        _log.Record(Event(MonitoringEventKind.SystemResumed));

        Assert.Equal(
            new[]
            {
                "Windows is going to sleep — monitoring pauses",
                "Windows resumed from sleep — probes restarted with fresh statistics",
            },
            Messages());
    }

    [Fact]
    public void ShortPause_IsReportedAsAPause_NotAsAResume()
    {
        _log.Record(Event(MonitoringEventKind.ScheduleGap, ProbeKind.Gateway, duration: TimeSpan.FromSeconds(4.5)));

        Assert.StartsWith("Monitoring was paused for 4.5 s", Assert.Single(_log.GetEntries()).Message);
    }

    // ----- Diagnostic transitions ------------------------------------------------------------------------

    [Fact]
    public void UnchangedSituation_IsLoggedOnlyOnce()
    {
        for (var n = 0; n < 1_000; n++)
        {
            _log.ObserveDiagnosis(Report(Responding, Responding, Responding));
            _clock.Advance(TimeSpan.FromMilliseconds(100));
        }

        var entry = Assert.Single(_log.GetEntries());
        Assert.Equal("Network operational", entry.Message);
        Assert.Equal(Severity.Information, entry.Severity);
    }

    [Fact]
    public void GatewayFailureAndRecovery_AreLoggedAsTransitions()
    {
        _log.ObserveDiagnosis(Report(Responding, Responding, Responding));
        _clock.Advance(TimeSpan.FromSeconds(5));
        _log.ObserveDiagnosis(Report(NotResponding, NotResponding, NotResponding));
        _clock.Advance(TimeSpan.FromSeconds(5));
        _log.ObserveDiagnosis(Report(Responding, Responding, Responding));

        Assert.Equal(
            new[]
            {
                "Network operational",
                "Gateway probe failure detected: NotResponding",
                "Internet probe failure detected: NotResponding",
                "DNS failure detected: the server does not respond (NotResponding)",
                "Possible local network issue",
                "Gateway connectivity restored",
                "Internet connectivity restored",
                "DNS resolution restored",
            },
            Messages());

        var last = _log.GetEntries()[^1];
        Assert.Equal(Severity.Success, last.Severity); // back to operational after a problem
        Assert.Equal(2, _log.GetEntries()[0].Count);   // "Network operational" grouped (×2) within a minute
    }

    [Fact]
    public void DnsResolutionFailure_IsDistinguishedFromASilentServer()
    {
        _log.ObserveDiagnosis(Report(Responding, Responding, Responding));
        _log.ObserveDiagnosis(Report(Responding, Responding, DnsResolutionFailing));

        Assert.Contains(_log.GetEntries(), e => e.Message.StartsWith("DNS failure detected: DnsResolutionFailing", StringComparison.Ordinal)
            && e.Severity == Severity.Warning);
    }

    [Fact]
    public void LocalProbeError_IsNeverLoggedAsAProbeFailure()
    {
        _log.ObserveDiagnosis(Report(Responding, Responding, Responding));
        _log.ObserveDiagnosis(Report(Responding, LocalProbeError, Responding));
        _log.ObserveDiagnosis(Report(Responding, Responding, Responding));

        var messages = Messages();
        Assert.Contains("Internet probe error on this computer: LocalProbeError", messages);
        Assert.Contains("Internet probe can send requests again", messages);
        Assert.DoesNotContain(messages, m => m.Contains("failure detected", StringComparison.Ordinal));
    }

    [Fact]
    public void Degradation_IsAWarning_AndItsEndIsLogged()
    {
        _log.ObserveDiagnosis(Report(Responding, Responding, Responding));
        _log.ObserveDiagnosis(Report(Degraded, Responding, Responding));
        _log.ObserveDiagnosis(Report(Responding, Responding, Responding));

        Assert.Contains(_log.GetEntries(), e => e.Message == "Gateway degraded: Degraded" && e.Severity == Severity.Warning);
        Assert.Contains(_log.GetEntries(), e => e.Message == "Gateway back to normal" && e.Severity == Severity.Success);
    }

    [Fact]
    public void FlappingConnection_DoesNotFloodTheLog()
    {
        for (var n = 0; n < 50; n++)
        {
            _log.ObserveDiagnosis(Report(NotResponding, Responding, Responding));
            _clock.Advance(TimeSpan.FromSeconds(1));
            _log.ObserveDiagnosis(Report(Responding, Responding, Responding));
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        // 100 transitions in 100 s → a handful of lines with counts, not 200 lines.
        var entries = _log.GetEntries();
        Assert.InRange(entries.Count, 3, 10);
        Assert.True(entries.Max(e => e.Count) >= 20);
    }

    [Fact]
    public void NewSession_StartsFromACleanState()
    {
        _log.ObserveDiagnosis(Report(NotResponding, Responding, Responding));
        _log.Record(Event(MonitoringEventKind.SessionStopped));
        _clock.Advance(TimeSpan.FromMinutes(5));
        _log.Record(Event(MonitoringEventKind.SessionStarted));
        _log.ObserveDiagnosis(Report(Responding, Responding, Responding));

        // No "Gateway connectivity restored" across sessions.
        Assert.DoesNotContain(Messages(), m => m.Contains("restored", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(45, "45.0 s")]
    [InlineData(125, "2 min 5 s")]
    [InlineData(3_900, "1 h 5 min")]
    public void Durations_AreReadable(int seconds, string expected)
    {
        Assert.Equal(expected, EventLogService.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }
}
