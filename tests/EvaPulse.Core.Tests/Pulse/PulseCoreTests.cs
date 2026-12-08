using System.Collections.Concurrent;
using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Tests.Monitoring;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Pulse;

/// <summary>
/// Phase 6.4 — Pulse Core with a fake clock and manual scheduling: every send is decided by <see cref="PulseCore.RunDue"/>
/// at a known time, and the simulated transports answer synchronously, so counts are exact.
/// </summary>
public class PulseCoreTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static (PulseCore Core, FakeClock Clock) Create(PulseCoreOptions? options = null, IRouteVerifier? routes = null)
    {
        var clock = new FakeClock();
        var core = new PulseCore(clock, TimeProvider.System, (options ?? new PulseCoreOptions()) with { ManualScheduling = true }, routes);
        return (core, clock);
    }

    private static SimulatedProbe Ok(ProbeKind kind = ProbeKind.Internet) =>
        SimulatedProbe.Returning(kind, ProbeResponse.Success(TimeSpan.FromMilliseconds(5)));

    private static PulseProbeDefinition Icmp(IProbe transport, string adapter = "{ETH}", string source = "10.0.0.2", string target = "1.1.1.1", double timeoutMs = 1000, ProbeKind kind = ProbeKind.Internet) => new()
    {
        Protocol = ProbeProtocol.IcmpEcho,
        ContextKind = kind,
        AdapterId = adapter,
        AdapterName = adapter,
        SourceAddress = IPAddress.Parse(source),
        Target = target,
        Timeout = TimeSpan.FromMilliseconds(timeoutMs),
        Transport = transport,
    };

    private static PulseProbeDefinition Dns(IProbe transport, string name) => new()
    {
        Protocol = ProbeProtocol.Dns,
        ContextKind = ProbeKind.Dns,
        AdapterId = "{ETH}",
        SourceAddress = IPAddress.Parse("10.0.0.2"),
        Target = "1.1.1.1",
        Timeout = Second,
        DnsQueryName = name,
        Transport = transport,
    };

    private static PulseSubscription Sub(string id, PulseProbeDefinition probe, double intervalMs = 1000,
        PulseCadencePolicy policy = PulseCadencePolicy.AllSamples, PulseRouteRequirement route = PulseRouteRequirement.Automatic) => new()
    {
        ConsumerId = id,
        ConsumerName = id,
        Purpose = "test",
        Probe = probe,
        Interval = TimeSpan.FromMilliseconds(intervalMs),
        CadencePolicy = policy,
        Route = route,
    };

    /// <summary>Advances the fake clock in <paramref name="steps"/> steps of <paramref name="stepMs"/>, sending what is due after each.</summary>
    private static int Run(PulseCore core, FakeClock clock, int steps, double stepMs)
    {
        var sent = 0;
        for (var i = 0; i < steps; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(stepMs));
            sent += core.RunDue();
        }

        return sent;
    }

    // ----- Sharing ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Four_equivalent_subscribers_cause_one_send_per_cadence()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var leases = Enumerable.Range(1, 4).Select(i => core.Subscribe(Sub("c" + i, Icmp(probe)))).ToList();

        core.RunDue();
        Run(core, clock, 4, 1000);

        Assert.Equal(5, probe.Calls);
        var snapshot = core.GetSnapshot();
        var stream = Assert.Single(snapshot.Streams);
        Assert.Equal(4, stream.Consumers.Count);
        Assert.Equal(1, snapshot.SharedStreams);
        Assert.Equal(15, snapshot.SendsSavedBySharing); // 3 sends saved per slot
        Assert.All(leases, l => Assert.Equal(5, l.View.GetStatistics()!.Session.Completed));
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Different_interfaces_sources_targets_timeouts_names_protocols_or_transports_never_share()
    {
        var (core, _) = Create();
        var icmp = Ok();
        var other = Ok();
        var dns = Ok(ProbeKind.Dns);
        core.Subscribe(Sub("a", Icmp(icmp)));
        core.Subscribe(Sub("a-gateway-label", Icmp(icmp, kind: ProbeKind.Gateway))); // only the label differs: shared
        core.Subscribe(Sub("b", Icmp(icmp, adapter: "{WIFI}")));
        core.Subscribe(Sub("c", Icmp(icmp, source: "10.0.0.3")));
        core.Subscribe(Sub("d", Icmp(icmp, timeoutMs: 2000)));
        core.Subscribe(Sub("e", Icmp(icmp, target: "8.8.8.8")));
        core.Subscribe(Sub("f", Dns(dns, "example.com")));
        core.Subscribe(Sub("f2", Dns(dns, "Example.COM."))); // same name, normalised: shared
        core.Subscribe(Sub("g", Dns(dns, "example.org")));
        core.Subscribe(Sub("h", Icmp(other)));

        core.RunDue();

        Assert.Equal(8, core.GetSnapshot().Streams.Count);
        Assert.Equal(5, icmp.Calls);
        Assert.Equal(1, other.Calls);
        Assert.Equal(2, dns.Calls);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Subscribing_again_with_the_same_consumer_id_updates_the_lease()
    {
        var (core, _) = Create();
        var probe = Ok();
        var first = core.Subscribe(Sub("ip:1", Icmp(probe), 1000));
        var again = core.Subscribe(Sub("ip:1", Icmp(probe), 500));

        Assert.Same(first, again);
        Assert.Equal(1, core.GetSnapshot().Consumers);
        Assert.Equal(TimeSpan.FromMilliseconds(500), first.Subscription.Interval);
        await core.DisposeAsync();
    }

    // ----- Cadence ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cadence_follows_the_fastest_active_consumer_without_bursts()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var slow = core.Subscribe(Sub("slow", Icmp(probe), 1000));
        core.RunDue();                    // t = 0: first send
        Run(core, clock, 3, 100);         // t = 0.3: nothing due at 1 s cadence
        Assert.Equal(1, probe.Calls);

        var fast = core.Subscribe(Sub("fast", Icmp(probe), 100));
        core.RunDue();                    // t = 0.3: re-anchored no earlier than last send + 100 ms → sends now
        Run(core, clock, 10, 100);        // t = 0.4 … 1.3
        Assert.Equal(12, probe.Calls);
        Assert.Equal(TimeSpan.FromMilliseconds(100), core.GetSnapshot().Streams[0].EffectiveInterval);

        await fast.ReleaseAsync();        // back to 1 s, anchored one second after the last send (t = 1.3)
        Run(core, clock, 9, 100);         // t = 1.4 … 2.2
        Assert.Equal(12, probe.Calls);
        Run(core, clock, 1, 100);         // t = 2.3
        Assert.Equal(13, probe.Calls);
        Assert.Equal(13, slow.View.GetStatistics()!.Session.Completed);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task A_slower_consumer_can_take_one_sample_per_interval_without_distorted_loss()
    {
        var (core, clock) = Create();
        var replies = 0;
        var probe = new SimulatedProbe(ProbeKind.Internet, (_, _) =>
            Task.FromResult(Interlocked.Increment(ref replies) % 2 == 0 ? ProbeResponse.Timeout : ProbeResponse.Success(TimeSpan.FromMilliseconds(3))));
        var fast = core.Subscribe(Sub("fast", Icmp(probe), 100));
        var slow = core.Subscribe(Sub("slow", Icmp(probe), 1000, PulseCadencePolicy.FirstPerInterval));

        core.RunDue();
        Run(core, clock, 20, 100); // sends at 0, 0.1 … 2.0

        Assert.Equal(21, probe.Calls);
        Assert.Equal(21, fast.View.GetStatistics()!.Session.Completed);
        var slowStats = slow.View.GetStatistics()!;
        Assert.Equal(3, slowStats.Sent);              // buckets [0,1), [1,2), [2,3): first send of each
        Assert.Equal(3, slowStats.Session.Completed);
        Assert.Equal(slowStats.Session.Completed, slowStats.Session.Succeeded + slowStats.Session.Failed);
        Assert.Equal(3, slow.View.GetSamplesAfter(null, 0).Samples.Count); // same selection for charts
        await core.DisposeAsync();
    }

    [Fact]
    public async Task A_late_scheduler_skips_missed_slots_instead_of_bursting_and_reports_the_gap()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var lease = core.Subscribe(Sub("c", Icmp(probe), 1000));
        var gaps = new ConcurrentQueue<PulseStreamEvent>();
        lease.View.StreamEvent += (_, e) => gaps.Enqueue(e);
        core.RunDue(); // t = 0

        Run(core, clock, 1, 10_500); // asleep for 10.5 s
        Assert.Equal(2, probe.Calls); // one send, never a catch-up burst
        Run(core, clock, 1, 500);    // t = 11.0: the next regular slot
        Assert.Equal(3, probe.Calls);

        Assert.Equal(9, lease.View.Counters.MissedSlots);
        var gap = Assert.Single(gaps);
        Assert.Equal(PulseStreamEventKind.ScheduleGap, gap.Kind);
        Assert.Equal(9, gap.Count);
        Assert.Equal(0, lease.View.GetStatistics()!.Session.Failed); // missed slots are not loss
        await core.DisposeAsync();
    }

    // ----- Leases, history, statistics ----------------------------------------------------------------------------

    [Fact]
    public async Task Shared_history_independent_statistics_and_individual_stop()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var a = core.Subscribe(Sub("a", Icmp(probe)));
        core.RunDue();
        Run(core, clock, 2, 1000);              // 3 sends seen by a
        var b = core.Subscribe(Sub("b", Icmp(probe)));
        Run(core, clock, 2, 1000);              // 2 more, seen by both

        Assert.Equal(5, a.View.GetStatistics()!.Session.Completed);
        Assert.Equal(2, b.View.GetStatistics()!.Session.Completed); // b's session starts when it joins
        Assert.Equal(5, core.GetSnapshot().Streams[0].Sent);      // one raw history

        await a.ReleaseAsync();                 // a stops; b continues
        Run(core, clock, 1, 1000);
        Assert.Equal(6, probe.Calls);
        Assert.Equal(3, b.View.GetStatistics()!.Session.Completed);
        Assert.Equal(5, a.View.GetStatistics()!.Session.Completed); // a's view is frozen
        Assert.Equal(PulseConsumerState.Released, a.State);

        await b.ReleaseAsync();                 // the last consumer: the stream is released
        Assert.Empty(core.GetSnapshot().Streams);
        Assert.Equal(PulseSchedulerHealth.Idle, core.GetSnapshot().Health); // zero probes = idle, not an error
        Assert.Equal(0, Run(core, clock, 3, 1000));
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Renewing_the_context_restarts_every_consumers_statistics()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var a = core.Subscribe(Sub("a", Icmp(probe)));
        var b = core.Subscribe(Sub("b", Icmp(probe)));
        core.RunDue();
        Run(core, clock, 2, 1000);
        var before = a.View.Context!.Id;
        var renewed = 0;
        b.View.StreamEvent += (_, e) => renewed += e.Kind == PulseStreamEventKind.ContextRenewed ? 1 : 0;

        a.RenewContext();

        Assert.NotEqual(before, a.View.Context!.Id);
        Assert.Equal(a.View.Context.Id, b.View.Context!.Id); // shared stream, shared context
        Assert.Equal(0, b.View.GetStatistics()!.Session.Completed);
        Assert.Equal(1, renewed);
        Run(core, clock, 1, 1000);
        Assert.Equal(1, a.View.GetStatistics()!.Session.Completed);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Transport_errors_are_local_errors_never_network_loss()
    {
        var (core, _) = Create();
        var probe = SimulatedProbe.Throwing(ProbeKind.Internet);
        var lease = core.Subscribe(Sub("c", Icmp(probe)));

        core.RunDue();

        var stats = lease.View.GetStatistics()!;
        Assert.Equal(1, stats.Session.LocalErrors);
        Assert.Equal(0, stats.Session.NetworkAttempts);
        Assert.Null(stats.Session.NetworkFailurePercent);
        Assert.Equal(1, lease.View.Counters.TransportExceptions);
        Assert.Equal(ProbeOutcome.LocalError, core.GetSnapshot().Streams[0].LastOutcome);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Snapshots_and_statistics_never_send_anything()
    {
        var (core, _) = Create();
        var probe = Ok();
        var lease = core.Subscribe(Sub("c", Icmp(probe)));
        core.RunDue();

        for (var i = 0; i < 50; i++)
        {
            _ = core.GetSnapshot();
            _ = lease.View.GetStatistics();
            _ = lease.View.GetSamplesAfter(null, 0);
            _ = lease.State;
        }

        Assert.Equal(1, probe.Calls);
        await core.DisposeAsync();
    }

    // ----- Concurrency, backpressure ------------------------------------------------------------------------------

    [Fact]
    public async Task Global_in_flight_limit_skips_slots_instead_of_queueing()
    {
        var (core, _) = Create(new PulseCoreOptions { MaxInFlight = 2 });
        var probe = SimulatedProbe.NeverCompleting(ProbeKind.Internet);
        core.Subscribe(Sub("a", Icmp(probe, target: "1.1.1.1")));
        core.Subscribe(Sub("b", Icmp(probe, target: "1.0.0.1")));
        core.Subscribe(Sub("c", Icmp(probe, target: "9.9.9.9")));

        core.RunDue();

        var snapshot = core.GetSnapshot();
        Assert.Equal(2, probe.Calls);
        Assert.Equal(2, snapshot.InFlight);
        Assert.Equal(1, snapshot.Streams.Sum(s => s.BackpressureSkips));
        Assert.Equal(1, snapshot.Streams.Sum(s => s.Skipped));
        await core.DisposeAsync(); // cancels the stuck requests; nothing keeps running
        Assert.Equal(PulseSchedulerHealth.Stopped, core.GetSnapshot().Health);
    }

    [Fact]
    public async Task One_stream_never_overlaps_beyond_its_in_flight_limit()
    {
        var (core, clock) = Create();
        var probe = SimulatedProbe.NeverCompleting(ProbeKind.Internet);
        var lease = core.Subscribe(Sub("c", Icmp(probe, timeoutMs: 300), 100));

        core.RunDue();
        Run(core, clock, 40, 100);

        var limit = EvaPulse.Core.Statistics.StatisticsOptions.For(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15)).MaxOutstandingRequests;
        Assert.InRange(probe.Calls, limit, 2 * limit); // in flight + (on a slow machine) abandoned calls: both capped
        Assert.True(lease.View.GetStatistics()!.Skipped > 0);
        await core.DisposeAsync();
    }

    // ----- Pause, suspend, resume ---------------------------------------------------------------------------------

    [Fact]
    public async Task Global_pause_sends_nothing_keeps_subscriptions_and_does_not_wake_for_new_ones()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var a = core.Subscribe(Sub("a", Icmp(probe)));
        core.RunDue();

        core.PauseAll();
        Run(core, clock, 3, 1000);
        var b = core.Subscribe(Sub("b", Icmp(probe, target: "8.8.8.8"))); // joins while paused
        Run(core, clock, 3, 1000);

        Assert.Equal(1, probe.Calls);
        Assert.Equal(PulseConsumerState.Waiting, a.State);
        Assert.Equal(PulseConsumerState.Waiting, b.State);
        Assert.All(core.GetSnapshot().Streams, s => Assert.Equal(PulseStreamState.Paused, s.State));
        Assert.Equal(0, a.View.GetStatistics()!.Session.Failed); // no artificial loss

        core.ResumeAll();
        core.RunDue();
        Assert.Equal(3, probe.Calls); // both streams send again
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Global_resume_never_undoes_a_stream_suspension_or_a_consumer_pause()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var suspended = core.Subscribe(Sub("s", Icmp(probe, target: "1.1.1.1")));
        var paused = core.Subscribe(Sub("p", Icmp(probe, target: "8.8.8.8")));
        var streamId = core.GetSnapshot().Streams.Single(s => s.Target == "1.1.1.1").StreamId;
        Assert.True(core.SuspendStream(streamId));
        paused.Pause();

        core.PauseAll();
        core.ResumeAll();
        Run(core, clock, 3, 1000);

        Assert.Equal(0, probe.Calls);
        Assert.Equal(PulseConsumerState.Waiting, suspended.State);
        Assert.Equal(PulseConsumerState.Paused, paused.State);

        // A suspended measurement stays suspended for a returning consumer (no restart by a widget tick).
        await suspended.ReleaseAsync();
        suspended = core.Subscribe(Sub("s", Icmp(probe, target: "1.1.1.1")));
        Run(core, clock, 1, 1000);
        Assert.Equal(0, probe.Calls);

        Assert.True(core.ResumeStream(core.GetSnapshot().Streams.Single(s => s.Target == "1.1.1.1").StreamId));
        paused.Resume();
        Run(core, clock, 1, 1000);
        Assert.Equal(2, probe.Calls);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Pausing_one_consumer_leaves_the_other_running()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var a = core.Subscribe(Sub("a", Icmp(probe)));
        var b = core.Subscribe(Sub("b", Icmp(probe)));
        core.RunDue();

        var aBefore = a.View.GetStatistics()!.Session.Completed;
        a.Pause();
        Run(core, clock, 2, 1000);
        Assert.Equal(3, probe.Calls);
        Assert.Equal(PulseConsumerState.Paused, a.State);
        Assert.Equal(PulseConsumerState.Active, b.State);
        Assert.Equal(aBefore, a.View.GetStatistics()!.Session.Completed); // paused: nothing attributed (fix3)
        Assert.Equal(3, b.View.GetStatistics()!.Session.Completed);
        Assert.Equal(aBefore, a.View.GetSamplesAfter(null, 0).Samples.Count); // no isolated points on its chart

        a.Resume();
        Run(core, clock, 1, 1000);
        Assert.Equal(aBefore + 1, a.View.GetStatistics()!.Session.Completed);
        a.Pause();

        b.Pause(); // nobody active: the stream waits
        Run(core, clock, 2, 1000);
        Assert.Equal(4, probe.Calls);
        Assert.Equal(PulseStreamState.Waiting, core.GetSnapshot().Streams[0].State);
        await core.DisposeAsync();
    }

    // ----- Routes ---------------------------------------------------------------------------------------------------

    private sealed class FixedRoutes(RouteVerdict verdict) : IRouteVerifier
    {
        public RouteVerdict Verdict { get; set; } = verdict;

        public int Checks { get; private set; }

        public RouteCheck Check(string adapterId, IPAddress? source, IPAddress destination)
        {
            Checks++;
            return new RouteCheck(Verdict, 7, Verdict == RouteVerdict.Mismatch ? 12 : 7, Verdict.ToString());
        }
    }

    [Theory]
    [InlineData(RouteVerdict.Mismatch, PulseConsumerState.RouteMismatch)]
    [InlineData(RouteVerdict.Unavailable, PulseConsumerState.RouteUnavailable)]
    public async Task An_interface_constrained_consumer_never_sends_through_an_unverified_route(RouteVerdict verdict, PulseConsumerState expected)
    {
        var routes = new FixedRoutes(verdict);
        var (core, clock) = Create(routes: routes);
        var probe = Ok();
        var constrained = core.Subscribe(Sub("ip", Icmp(probe), route: PulseRouteRequirement.InterfaceConstrained));

        core.RunDue();
        Assert.Equal(0, probe.Calls); // refused, not sent through another interface
        Assert.Equal(expected, constrained.State);
        Assert.Equal(PulseStreamState.RouteRefused, core.GetSnapshot().Streams[0].State);
        Assert.Equal(0, constrained.View.GetStatistics()!.Session.Failed); // never loss

        // An automatic consumer of the same measurement makes it send (labelled); the constrained one takes nothing.
        var automatic = core.Subscribe(Sub("classic", Icmp(probe)));
        Run(core, clock, 1, 1000);
        Assert.Equal(1, probe.Calls);
        Assert.Equal(1, automatic.View.GetStatistics()!.Session.Completed);
        Assert.Equal(0, constrained.View.GetStatistics()!.Sent);

        routes.Verdict = RouteVerdict.Matched; // the route comes back through the interface
        Run(core, clock, 1, 1000);
        Assert.Equal(1, constrained.View.GetStatistics()!.Session.Completed);
        Assert.Equal(PulseConsumerState.Active, constrained.State);
        Assert.Equal(RouteVerdict.Matched, constrained.View.Route.Verdict);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Without_a_verifier_routes_are_not_checked_and_never_claimed_verified()
    {
        var (core, _) = Create();
        var lease = core.Subscribe(Sub("ip", Icmp(Ok()), route: PulseRouteRequirement.InterfaceConstrained));

        core.RunDue();

        Assert.Equal(RouteVerdict.NotChecked, lease.View.Route.Verdict);
        Assert.Equal(1, lease.View.GetStatistics()!.Session.Completed);
        await core.DisposeAsync();
    }

    // ----- Validation and shutdown -----------------------------------------------------------------------------------

    // ----- Phase 6.4 review corrections ----------------------------------------------------------------------------

    [Fact]
    public async Task An_automatic_send_on_a_failed_route_is_never_a_constrained_sample()
    {
        var routes = new FixedRoutes(RouteVerdict.Mismatch);
        var (core, clock) = Create(routes: routes);
        var probe = Ok();
        var classic = core.Subscribe(Sub("classic", Icmp(probe)));
        var ip = core.Subscribe(Sub("ip", Icmp(probe), route: PulseRouteRequirement.InterfaceConstrained));
        Assert.Single(core.GetSnapshot().Streams); // ICMP: same wire request, shared

        core.RunDue();
        Run(core, clock, 4, 1000);

        Assert.Equal(5, probe.Calls); // sent for the automatic consumer
        Assert.Equal(5, classic.View.GetStatistics()!.Session.Completed);
        var ipStats = ip.View.GetStatistics();
        Assert.True(ipStats is null || ipStats.Sent == 0);           // nothing attributed to the constrained consumer
        Assert.True(ipStats is null || ipStats.Session.Failed == 0); // and never a loss
        Assert.Empty(ip.View.GetSamplesAfter(null, 0).Samples);
        Assert.Equal(PulseConsumerState.RouteMismatch, ip.State);

        routes.Verdict = RouteVerdict.Matched;
        Run(core, clock, 2, 1000);
        Assert.Equal(2, ip.View.GetStatistics()!.Session.Completed);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task A_failing_route_verifier_is_unavailable_never_accepted()
    {
        var (core, clock) = Create(routes: new ThrowingRoutes());
        var probe = Ok();
        var ip = core.Subscribe(Sub("ip", Icmp(probe), route: PulseRouteRequirement.InterfaceConstrained));

        core.RunDue();
        Run(core, clock, 3, 1000);

        Assert.Equal(0, probe.Calls);
        Assert.Equal(RouteVerdict.Unavailable, ip.View.Route.Verdict);
        Assert.Equal(PulseConsumerState.RouteUnavailable, ip.State);
        await core.DisposeAsync();
    }

    private sealed class ThrowingRoutes : IRouteVerifier
    {
        public RouteCheck Check(string adapterId, IPAddress? source, IPAddress destination) =>
            throw new InvalidOperationException("routing table unavailable");
    }

    [Fact]
    public async Task Pinned_and_unpinned_dns_never_share_and_pinning_never_depends_on_who_joined()
    {
        var (core, clock) = Create(routes: new FixedRoutes(RouteVerdict.Matched));
        var dns = Ok(ProbeKind.Dns);
        core.Subscribe(Sub("classic:dns", Dns(dns, "example.com")));
        core.RunDue();
        var pinned = core.Subscribe(Sub("ip:dns", Dns(dns, "example.com"), route: PulseRouteRequirement.InterfaceConstrained));
        core.RunDue();
        Run(core, clock, 2, 1000);

        Assert.Equal(2, core.GetSnapshot().Streams.Count); // different wire behaviour: separate streams and histories
        var requests = dns.Requests.ToList();
        Assert.Contains(requests, r => r.InterfaceIndex == 7);
        Assert.Contains(requests, r => r.InterfaceIndex is null);
        Assert.Equal(requests.Count(r => r.InterfaceIndex == 7), pinned.View.GetStatistics()!.Session.Completed);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task By_default_a_slower_consumer_is_not_resampled_by_a_faster_one_and_equal_cadence_loses_nothing()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var fast = core.Subscribe(new PulseSubscription { ConsumerId = "fast", ConsumerName = "fast", Purpose = "t", Probe = Icmp(probe), Interval = Second });
        var same = core.Subscribe(new PulseSubscription { ConsumerId = "same", ConsumerName = "same", Purpose = "t", Probe = Icmp(probe), Interval = Second });
        var slow = core.Subscribe(new PulseSubscription { ConsumerId = "slow", ConsumerName = "slow", Purpose = "t", Probe = Icmp(probe), Interval = TimeSpan.FromSeconds(3) });
        Assert.Equal(PulseCadencePolicy.FirstPerInterval, slow.Subscription.CadencePolicy);

        core.RunDue();
        clock.Advance(TimeSpan.FromMilliseconds(1900)); // a late scheduler (0.9 s): send times off the slot grid
        core.RunDue();
        Run(core, clock, 4, 1000);

        var sends = probe.Calls;
        Assert.Equal(sends, fast.View.GetStatistics()!.Session.Completed);
        Assert.Equal(sends, same.View.GetStatistics()!.Session.Completed); // equal cadence: never decimated
        Assert.InRange(slow.View.GetStatistics()!.Session.Completed, 2, 3); // ~ one per 3 s, not one per second
        await core.DisposeAsync();
    }

    // ----- Phase 6.4.1: dispatch contract (the constellation glow) ---------------------------------------------------

    [Fact]
    public async Task One_dispatch_event_per_shared_send_whatever_the_number_of_consumers()
    {
        var (core, clock) = Create();
        var probe = Ok();
        var events = new List<PulseDispatchEventArgs>();
        core.Dispatched += (_, e) => events.Add(e);
        for (var i = 0; i < 5; i++)
        {
            core.Subscribe(Sub("c" + i, Icmp(probe)));
        }

        core.RunDue();
        Run(core, clock, 2, 1000);

        Assert.Equal(3, probe.Calls);
        Assert.Equal(3, events.Count);                    // one glow per dispatch, not five
        Assert.Equal(new long[] { 1, 2, 3 }, events.Select(e => e.StreamDispatch));
        var stream = Assert.Single(core.GetSnapshot().Streams);
        Assert.Equal(3, stream.Dispatches);
        Assert.Equal(events[^1].At, stream.LastDispatchAt);
        Assert.Equal(3, core.GetSnapshot().TotalDispatches);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Refused_paused_suspended_and_skipped_slots_never_dispatch()
    {
        var routes = new FixedRoutes(RouteVerdict.Mismatch);
        var (core, clock) = Create(new PulseCoreOptions { MaxInFlight = 1 }, routes);
        var events = 0;
        core.Dispatched += (_, _) => events++;
        var hanging = new SimulatedProbe(ProbeKind.Internet, async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return ProbeResponse.Timeout;
        });
        core.Subscribe(Sub("ip", Icmp(Ok()), route: PulseRouteRequirement.InterfaceConstrained));
        core.RunDue();
        Run(core, clock, 2, 1000);
        Assert.Equal(0, events); // route refused

        routes.Verdict = RouteVerdict.Matched;
        core.PauseAll();
        Run(core, clock, 2, 1000);
        Assert.Equal(0, events); // globally paused

        core.ResumeAll();
        var stream = Assert.Single(core.GetSnapshot().Streams);
        core.SuspendStream(stream.StreamId);
        Run(core, clock, 2, 1000);
        Assert.Equal(0, events); // suspended

        core.ResumeStream(stream.StreamId);
        core.Subscribe(Sub("hang", Icmp(hanging, target: "9.9.9.9")));
        Run(core, clock, 1, 1000);
        var afterFirst = events;  // at most one in flight overall: the other stream's slot is skipped, not dispatched
        Run(core, clock, 3, 1000);
        Assert.Equal(afterFirst, events);
        Assert.InRange(afterFirst, 1, 2);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task A_route_change_is_reported_once_per_transition_not_per_send()
    {
        var routes = new FixedRoutes(RouteVerdict.Matched);
        var (core, clock) = Create(routes: routes);
        var lease = core.Subscribe(Sub("classic", Icmp(Ok())));
        var changes = new List<RouteVerdict>();
        lease.View.StreamEvent += (_, e) =>
        {
            if (e.Kind == PulseStreamEventKind.RouteChanged)
            {
                changes.Add(e.Route!.Verdict);
            }
        };

        core.RunDue();
        Run(core, clock, 3, 1000);
        routes.Verdict = RouteVerdict.Mismatch;
        Run(core, clock, 3, 1000);
        routes.Verdict = RouteVerdict.Matched;
        Run(core, clock, 3, 1000);

        Assert.Equal(new[] { RouteVerdict.Matched, RouteVerdict.Mismatch, RouteVerdict.Matched }, changes);
        await core.DisposeAsync();
    }

    [Fact]
    public async Task Invalid_requests_are_refused_and_quit_stops_everything()
    {
        var (core, clock) = Create();
        var probe = Ok();
        Assert.Throws<ArgumentException>(() => core.Subscribe(Sub("x", Icmp(probe), intervalMs: 50)));
        Assert.Throws<ArgumentException>(() => core.Subscribe(Sub("x", Dns(probe, "example.com") with { ContextKind = ProbeKind.Internet })));
        Assert.Throws<InvalidOperationException>(() => core.Subscribe(Sub("x", Icmp(probe) with { Transport = null })));

        var lease = core.Subscribe(Sub("c", Icmp(probe)));
        core.RunDue();
        await core.DisposeAsync();

        Assert.Equal(0, Run(core, clock, 3, 1000));
        Assert.Equal(1, probe.Calls);
        Assert.True(lease.IsReleased);
        Assert.Equal(PulseSchedulerHealth.Stopped, core.GetSnapshot().Health);
        Assert.Throws<ObjectDisposedException>(() => core.Subscribe(Sub("d", Icmp(probe))));
        await core.DisposeAsync(); // idempotent
    }
}
