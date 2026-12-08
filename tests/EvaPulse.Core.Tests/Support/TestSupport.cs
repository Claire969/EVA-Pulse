using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;

namespace EvaPulse.Core.Tests.Support;

/// <summary>Manually driven monotonic clock.</summary>
internal sealed class FakeClock : IMonotonicClock
{
    public TimeSpan Elapsed { get; set; }

    public DateTimeOffset UtcNow { get; set; } = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);

    public void Advance(TimeSpan delta) => Elapsed += delta;
}

/// <summary>Builders for contexts, results and engines. Every result here is simulated input to pure logic.</summary>
internal static class Probe
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(200);

    public static MonitoringContext Context(ProbeKind kind = ProbeKind.Gateway, string adapterId = "adapter-wifi") =>
        kind == ProbeKind.Dns
            ? MonitoringContext.Create(kind, adapterId, "Wi-Fi", IPAddress.Parse("192.168.1.50"), "192.168.1.1", true, "example.com")
            : MonitoringContext.Create(kind, adapterId, "Wi-Fi", IPAddress.Parse("192.168.1.50"), "192.168.1.1", true);

    public static TimeSpan SentAt(long sequence) => DefaultInterval * sequence;

    public static ProbeResult Result(
        MonitoringContext context,
        long sequence,
        ProbeOutcome outcome,
        double? rttMs = null,
        TimeSpan? sentAt = null,
        SampleOrigin origin = SampleOrigin.Network)
    {
        var sent = sentAt ?? SentAt(sequence);
        TimeSpan? rtt = rttMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null;
        var completed = sent + (rtt ?? TimeSpan.FromSeconds(1));
        return new ProbeResult(
            context.Id,
            sequence,
            sent,
            completed,
            new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero) + sent,
            outcome,
            rtt,
            origin);
    }

    public static ProbeResult Ok(MonitoringContext context, long sequence, double rttMs, TimeSpan? sentAt = null) =>
        Result(context, sequence, ProbeOutcome.Success, rttMs, sentAt);

    public static ProbeResult Timeout(MonitoringContext context, long sequence, TimeSpan? sentAt = null) =>
        Result(context, sequence, ProbeOutcome.Timeout, null, sentAt);

    public static ProbeResult Cancelled(MonitoringContext context, long sequence) =>
        Result(context, sequence, ProbeOutcome.Cancelled);

    public static StatisticsEngine Engine(
        MonitoringContext context,
        FakeClock? clock = null,
        StatisticsOptions? options = null) =>
        new(context, options ?? new StatisticsOptions(), clock ?? new FakeClock());

    /// <summary>Registers then records results in the given order (registration always in sequence order).</summary>
    public static void Feed(StatisticsEngine engine, params ProbeResult[] results)
    {
        foreach (var result in results.OrderBy(r => r.SequenceNumber))
        {
            Assert.True(engine.TryRegisterSent(result.SequenceNumber, result.SentAt));
        }

        foreach (var result in results)
        {
            Assert.Equal(RecordStatus.Accepted, engine.RecordResult(result));
        }
    }
}
