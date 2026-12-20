using EvaPulse.Core.Recording;

namespace EvaPulse.Storage;

/// <summary>
/// 6.5-m5.1 — a deterministic synthetic Pulsator session of any length, written through the real SQLite sink (batches,
/// as the recorder writes them). Default cadences: Gateway 200 ms, Upstream 1 s, Internet 500 ms (8 attempts/s). It holds
/// what a long event shows: genuine loss (1 gateway attempt in 997, a 20-attempt Internet burst near the end), local
/// errors, a 10 min pause (no samples), a context change at 60 %, a writer gap at 75 %, a late 45 s link outage and a late
/// 1500 ms spike. Expected figures are computed while generating. Documentation addresses only; no customer data.
/// Used by the tests, the benchmark and the Windows validation (<c>EvaPulse.exe --recordings &lt;test folder&gt;
/// --synthetic-session &lt;hours&gt;</c>, which refuses the normal recordings folder): never by a normal recording.
/// </summary>
public sealed class SyntheticRecording
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 1, 7, 0, 0, TimeSpan.Zero);

    private static readonly (string Probe, int IntervalMs, string Target)[] Probes =
        [("Gateway", 200, "192.0.2.1"), ("Upstream", 1000, "198.51.100.1"), ("Internet", 500, "203.0.113.10")];

    public required RecordingSessionInfo Session { get; init; }

    public required DateTimeOffset First { get; init; }

    public required DateTimeOffset Last { get; init; }

    public required long Measurements { get; init; }

    public required Dictionary<string, (long Sent, long Answered, long Failed, long Local, double Max)> Expected { get; init; }

    public required DateTimeOffset SpikeUtc { get; init; }

    public required (DateTimeOffset From, DateTimeOffset To) Outage { get; init; }

    public required (DateTimeOffset From, DateTimeOffset To) Pause { get; init; }

    public required int Events { get; init; }

    /// <summary>Items per second written by the sink while generating (batches of 5 000, one transaction each).</summary>
    public double ItemsPerSecond { get; init; }

    public static SyntheticRecording Write(SqliteRecordingSink sink, TimeSpan duration, bool finalize = true, string name = "Synthetic event")
    {
        ArgumentNullException.ThrowIfNull(sink);
        var session = new RecordingSessionInfo
        {
            Id = Guid.NewGuid(), Name = name, ModuleKind = "pulsator", ModuleInstanceId = Guid.NewGuid(), StartUtc = T0, InterfaceName = "Ethernet",
            InterfaceId = "{00000000-0000-0000-0000-0000000000E1}",
            Context = "Gateway ICMP 192.0.2.1 every 200 ms; Upstream ICMP 198.51.100.1 every 1 s; Internet ICMP 203.0.113.10 every 500 ms",
        };
        var end = T0 + duration;
        var pause = (From: T0 + (duration * 0.4), To: T0 + (duration * 0.4) + TimeSpan.FromMinutes(10));
        var gap = (From: T0 + (duration * 0.75), To: T0 + (duration * 0.75) + TimeSpan.FromSeconds(5));
        var outage = (From: end - TimeSpan.FromMinutes(10), To: end - TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(45));
        var spike = end - TimeSpan.FromSeconds(120);
        var burst = (From: end - TimeSpan.FromMinutes(5), To: end - TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(10));
        var switchAt = T0 + (duration * 0.6);
        var contexts = Probes.ToDictionary(p => p.Probe, _ => (Before: Guid.NewGuid(), After: Guid.NewGuid()));
        var expected = Probes.ToDictionary(p => p.Probe, _ => (Sent: 0L, Answered: 0L, Failed: 0L, Local: 0L, Max: 0.0));

        var batch = new List<RecordingItem>(5_100) { new RecordingBegin(session) };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long items = 1, total = 0;
        DateTimeOffset first = DateTimeOffset.MaxValue, last = DateTimeOffset.MinValue;
        void Flush(bool force)
        {
            if (batch.Count >= 5_000 || (force && batch.Count > 0))
            {
                sink.Write(batch);
                items += batch.Count;
                batch.Clear();
            }
        }

        // all probes interleaved in send order (as the recorder writes them)
        var next = Probes.Select(_ => 0L).ToArray();
        var totalTicks = duration.Ticks;
        while (true)
        {
            var index = -1;
            long at = long.MaxValue;
            for (var i = 0; i < Probes.Length; i++)
            {
                var t = next[i] * Probes[i].IntervalMs * TimeSpan.TicksPerMillisecond;
                if (t < at)
                {
                    at = t;
                    index = i;
                }
            }

            if (at >= totalTicks)
            {
                break;
            }

            var (probe, _, target) = Probes[index];
            var sequence = ++next[index];
            var sent = T0 + TimeSpan.FromTicks(at);
            if ((sent >= pause.From && sent < pause.To) || (sent >= gap.From && sent < gap.To) || (sent >= outage.From && sent < outage.To))
            {
                continue; // paused, not recorded (writer gap) or interface down: no attempt stored
            }

            var context = sent < switchAt ? contexts[probe].Before : contexts[probe].After;
            string outcome;
            double? rtt = null;
            if (probe == "Gateway" && sequence % 997 == 0)
            {
                outcome = "Timeout";
            }
            else if (probe == "Internet" && sent >= burst.From && sent < burst.To)
            {
                outcome = "Timeout";
            }
            else if (probe == "Upstream" && sequence % 5003 == 0)
            {
                outcome = "LocalError";
            }
            else
            {
                outcome = "Success";
                rtt = sent == spike && probe == "Gateway" ? 1500 : probe switch { "Gateway" => 1 + (sequence % 9) * 0.25, "Upstream" => 6 + (sequence % 11) * 0.5, _ => 12 + (sequence % 13) };
            }

            var e = expected[probe];
            e.Sent++;
            e.Answered += rtt is null ? 0 : 1;
            e.Failed += outcome == "Timeout" ? 1 : 0;
            e.Local += outcome == "LocalError" ? 1 : 0;
            e.Max = Math.Max(e.Max, rtt ?? 0);
            expected[probe] = e;
            first = sent < first ? sent : first;
            last = sent > last ? sent : last;
            total++;
            batch.Add(new RecordedMeasurement(session.Id, $"pulsator:{session.ModuleInstanceId:N}:{probe.ToLowerInvariant()}", probe, context, sequence, sent, target, "ICMP", outcome, rtt));
            Flush(force: false);
        }

        batch.Add(new RecordedEvent(session.Id, pause.From, "UserAction", "Monitoring paused"));
        batch.Add(new RecordedEvent(session.Id, pause.To, "UserAction", "Monitoring resumed"));
        batch.Add(new RecordedEvent(session.Id, switchAt, "ContextChange", "Interface configuration changed", Detail: "gateway 192.0.2.1 → 192.0.2.254"));
        batch.Add(new RecordedEvent(session.Id, outage.From, "LinkDown", "Ethernet: link down", Evidence: "Windows interface data", Interface: "Ethernet"));
        batch.Add(new RecordedEvent(session.Id, outage.To, "LinkUp", "Ethernet: link up", Evidence: "Windows interface data", Interface: "Ethernet"));
        batch.Add(new RecordedEvent(session.Id, burst.From, "Failure", "Internet: no answer", "Internet", "203.0.113.10 · Timeout", "measured ICMP echo", "Ethernet", "ICMP", 1));
        batch.Add(new RecordedEvent(session.Id, burst.To, "Recovery", "Internet: answering again", "Internet", "after 20 failed attempts", "measured ICMP echo", "Ethernet", "ICMP", 20));
        batch.Add(new RecordedOutage(session.Id, outage.From, outage.To, "LinkDown", "Restored", null, true, "Ethernet", "Windows interface data"));
        batch.Add(new RecordingGap(session.Id, gap.From, gap.To, 40, "writer queue full (synthetic)"));
        if (finalize)
        {
            batch.Add(new RecordingEnd(session.Id, end, "stopped by the user"));
        }

        Flush(force: true);
        watch.Stop();
        return new SyntheticRecording
        {
            Session = session, First = first, Last = finalize ? end : last, Measurements = total, Expected = expected, SpikeUtc = spike, Outage = outage, Pause = pause,
            Events = 7, ItemsPerSecond = items / Math.Max(0.001, watch.Elapsed.TotalSeconds),
        };
    }
}
