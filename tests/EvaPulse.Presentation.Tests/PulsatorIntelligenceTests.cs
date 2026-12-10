using System.Net;
using System.Text.Json.Nodes;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Statistics;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.5-m2 — Pulsator Intelligence: gateway from Windows' route, bounded upstream discovery (hidden hops, no
/// destination as hop, interface constraint, stale / cancelled runs, no idle traffic), host names through the interface,
/// statistics semantics, opt-in alerts, power through Pulse Core. Fake transports and documentation addresses only.
/// </summary>
public sealed class PulsatorIntelligenceTests : IAsyncLifetime
{
    private const string Eth = Adapters.EthernetId;
    private readonly FakeClock _clock = new();
    private readonly PulseCore _core;
    private readonly ScriptedIpv4Reader _reader = new();
    private readonly ScriptedRoutes _routes = new();
    private readonly ScriptedHops _hops = new();
    private readonly ScriptedResolver _resolver = new();
    private Func<ProbeRequest, ProbeResponse> _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
    private int _icmpCalls;

    public PulsatorIntelligenceTests()
    {
        _core = new PulseCore(_clock, new ManualTime(), new PulseCoreOptions { ManualScheduling = true });
        _reader.Set(Eth, Snap4.Dhcp(Eth));
        Icmp = new FakeProbe(ProbeKind.Internet, (request, _) =>
        {
            Interlocked.Increment(ref _icmpCalls);
            return Task.FromResult(_icmp(request));
        });
    }

    private FakeProbe Icmp { get; }

    private PulsatorServices Services(bool hops = true, bool routes = true, bool resolver = true) => new()
    {
        Pulse = _core,
        Adapters = () => [Adapters.Ethernet, Adapters.Wifi],
        Reader = _reader,
        Icmp = Icmp,
        Dns = FakeProbe.Responding(ProbeKind.Dns, 1),
        Confirm = _ => true,
        ReadInterval = TimeSpan.FromSeconds(1),
        Routes = routes ? _routes : null,
        Hops = hops ? _hops : null,
        Resolver = resolver ? _resolver : null,
    };

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _core.DisposeAsync();

    private async Task Pump(PulsatorViewModel pulsator, int ticks = 10)
    {
        for (var i = 0; i < ticks; i++)
        {
            _clock.Elapsed += TimeSpan.FromMilliseconds(100);
            pulsator.Tick();
            _core.RunDue();
            await Task.Delay(5);
            pulsator.Tick();
        }
    }

    private async Task PumpUntil(PulsatorViewModel pulsator, Func<bool> done, int max = 200)
    {
        for (var i = 0; i < max && !done(); i++)
        {
            await Pump(pulsator, 1);
        }

        Assert.True(done(), "condition not reached");
    }

    // ----- Gateway from Windows' route -------------------------------------------------------------------------------

    [Fact]
    public async Task Gateway_is_the_next_hop_of_windows_route_among_several_gateways()
    {
        _reader.Set(Eth, Snap4.Dhcp(Eth) with { Gateways = [IPAddress.Parse("192.168.77.1"), IPAddress.Parse("192.168.77.254")] });
        _routes.NextHop = IPAddress.Parse("192.168.77.254"); // Windows prefers the second (metric)
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services(hops: false));
        await Pump(pulsator, 3);
        pulsator.Play();
        await Pump(pulsator, 10);

        Assert.StartsWith("192.168.77.254", pulsator.Gateway.TargetText, StringComparison.Ordinal);
        Assert.Contains(_core.GetSnapshot().Streams, s => s.Target == "192.168.77.254");
        Assert.DoesNotContain(_core.GetSnapshot().Streams, s => s.Target == "192.168.77.1");
    }

    [Fact]
    public async Task Several_gateways_without_a_route_answer_are_unavailable_never_the_first_entry()
    {
        _reader.Set(Eth, Snap4.Dhcp(Eth) with { Gateways = [IPAddress.Parse("192.168.77.1"), IPAddress.Parse("192.168.77.254")] });
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services(hops: false, routes: false));
        await Pump(pulsator, 3);
        pulsator.Play();
        await Pump(pulsator, 10);

        Assert.Equal(PulsatorSlotState.Unavailable, pulsator.Gateway.State);
        Assert.DoesNotContain(_core.GetSnapshot().Streams, s => s.Target.StartsWith("192.168.77.", StringComparison.Ordinal));
    }

    // ----- Upstream discovery ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Discovery_starts_only_on_play_and_monitors_the_observed_hop()
    {
        _hops.Script = r => r.Ttl == 2 ? new HopReply(HopStatus.TimeExceeded, IPAddress.Parse("198.51.100.1")) : new HopReply(HopStatus.NoReply, null);
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services());
        await Pump(pulsator, 30); // opening and viewing: nothing
        Assert.Equal(0, _hops.Calls);
        Assert.Equal(0, pulsator.Targets.DiscoveryRuns);

        pulsator.Play();
        await PumpUntil(pulsator, () => pulsator.Upstream.State == PulsatorSlotState.Running);

        Assert.Equal(1, pulsator.Targets.DiscoveryRuns);
        Assert.StartsWith("198.51.100.1", pulsator.Upstream.TargetText, StringComparison.Ordinal);
        Assert.Contains("not proof of the provider", pulsator.Upstream.TargetText, StringComparison.Ordinal);
        Assert.Contains(_core.GetSnapshot().Streams, s => s.Target == "198.51.100.1" && s.AdapterId == Eth);
        Assert.All(_hops.Requests, r =>
        {
            Assert.Equal(IPAddress.Parse("192.168.77.37"), r.Source); // the interface's own address
            Assert.Equal(IPAddress.Parse("1.1.1.1"), r.Destination); // towards the Internet target only
        });
        Assert.Contains(_routes.Checks, c => c.Destination.Equals(IPAddress.Parse("1.1.1.1")) && c.AdapterId == Eth);

        await Pump(pulsator, 50); // running: no periodic rediscovery
        Assert.Equal(1, pulsator.Targets.DiscoveryRuns);
    }

    [Fact]
    public async Task The_destination_answering_first_is_never_taken_as_the_upstream_hop()
    {
        _hops.Script = r => r.Ttl == 2 ? new HopReply(HopStatus.EchoReply, IPAddress.Parse("1.1.1.1")) : new HopReply(HopStatus.NoReply, null);
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services());
        await Pump(pulsator, 3);
        pulsator.Play();
        await PumpUntil(pulsator, () => pulsator.Upstream.State == PulsatorSlotState.Unavailable);

        Assert.Contains("before any intermediate hop", pulsator.Upstream.StateText, StringComparison.Ordinal);
        Assert.StartsWith("no attempt yet", pulsator.Upstream.RollingLoss, StringComparison.Ordinal); // no fabricated loss
        Assert.Equal(2, _core.GetSnapshot().Consumers); // gateway + internet only
    }

    [Fact]
    public async Task A_route_through_another_interface_sends_no_discovery_and_keeps_manual_possible()
    {
        _routes.Verdict = RouteVerdict.Mismatch;
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services());
        await Pump(pulsator, 3);
        pulsator.Play();
        await PumpUntil(pulsator, () => pulsator.Upstream.State == PulsatorSlotState.Unavailable && pulsator.Targets.Discovery is not null);

        Assert.Equal(0, _hops.Calls);
        Assert.Contains("another interface", pulsator.Upstream.StateText, StringComparison.Ordinal);

        pulsator.Upstream.EditCommand.Execute(null);
        pulsator.Upstream.EditTarget = "203.0.113.1";
        Assert.True(pulsator.Upstream.ApplyEdit());
        await Pump(pulsator, 5);
        Assert.Equal("203.0.113.1", pulsator.Upstream.TargetText);
    }

    [Fact]
    public async Task Stop_cancels_discovery_and_its_late_result_is_ignored()
    {
        var hold = new TaskCompletionSource();
        _hops.Hold = hold;
        _hops.Script = _ => new HopReply(HopStatus.TimeExceeded, IPAddress.Parse("198.51.100.1"));
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services());
        await Pump(pulsator, 3);
        pulsator.Play();
        await PumpUntil(pulsator, () => _hops.Calls > 0);
        Assert.Equal(PulsatorSlotState.Discovering, pulsator.Upstream.State);

        pulsator.Stop();
        hold.SetResult();
        await Pump(pulsator, 10);

        Assert.Null(pulsator.Targets.Discovery);
        Assert.Equal(PulsatorSlotState.Stopped, pulsator.Upstream.State);
        Assert.DoesNotContain(_core.GetSnapshot().Streams, s => s.Target == "198.51.100.1");
        Assert.Equal(0, _core.GetSnapshot().Consumers);
    }

    [Fact]
    public async Task A_context_change_while_running_rediscovers_after_the_debounce_and_pause_starts_nothing()
    {
        _hops.Script = r => r.Ttl == 2 ? new HopReply(HopStatus.TimeExceeded, IPAddress.Parse("198.51.100.1")) : new HopReply(HopStatus.NoReply, null);
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services());
        await Pump(pulsator, 3);
        pulsator.Play();
        await PumpUntil(pulsator, () => pulsator.Upstream.State == PulsatorSlotState.Running);
        Assert.Equal(1, pulsator.Targets.DiscoveryRuns);

        _reader.Set(Eth, Snap4.Dhcp(Eth, "192.168.77.38")); // new address while running
        await PumpUntil(pulsator, () => pulsator.Upstream.State == PulsatorSlotState.Discovering); // old hop dropped at once
        Assert.Equal(1, pulsator.Targets.DiscoveryRuns); // debounce (2 s) before any new traffic
        await PumpUntil(pulsator, () => pulsator.Targets.DiscoveryRuns == 2 && pulsator.Upstream.State == PulsatorSlotState.Running);
        Assert.Contains(_hops.Requests, r => r.Source.Equals(IPAddress.Parse("192.168.77.38")));

        pulsator.Pause();
        _reader.Set(Eth, Snap4.Dhcp(Eth, "192.168.77.39")); // and again, while paused
        await Pump(pulsator, 50);
        Assert.Equal(2, pulsator.Targets.DiscoveryRuns); // paused: nothing started
    }

    [Fact]
    public async Task Rediscover_runs_one_new_bounded_discovery()
    {
        _hops.Script = _ => new HopReply(HopStatus.NoReply, null); // hidden hops everywhere
        var services = Services();
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, services);
        await Pump(pulsator, 3);
        pulsator.Play();
        await PumpUntil(pulsator, () => pulsator.Targets.Discovery is not null);

        Assert.Equal(UpstreamDiscoveryOutcome.NotFound, pulsator.Targets.Discovery!.Outcome);
        Assert.Equal(services.Discovery.MaximumRequests, _hops.Calls); // bounded
        Assert.Equal(PulsatorSlotState.Unavailable, pulsator.Upstream.State);

        pulsator.RediscoverCommand.Execute(null);
        await PumpUntil(pulsator, () => pulsator.Targets.DiscoveryRuns == 2 && pulsator.Targets.Discovery is not null);
        Assert.Equal(2 * services.Discovery.MaximumRequests, _hops.Calls);
    }

    [Fact]
    public async Task Hidden_hops_and_the_gateway_are_skipped_by_the_algorithm()
    {
        var replies = new Dictionary<int, HopReply>
        {
            [2] = new(HopStatus.NoReply, null),
            [3] = new(HopStatus.TimeExceeded, IPAddress.Parse("192.168.77.1")), // the gateway again (double NAT echo)
            [4] = new(HopStatus.TimeExceeded, IPAddress.Parse("203.0.113.9")),
        };
        _hops.Script = r => replies.TryGetValue(r.Ttl, out var reply) ? reply : new HopReply(HopStatus.NoReply, null);

        var result = await UpstreamDiscovery.RunAsync(_hops, _routes, Eth, IPAddress.Parse("192.168.77.37"), IPAddress.Parse("192.168.77.1"),
            IPAddress.Parse("1.1.1.1"), new UpstreamDiscoveryOptions(), CancellationToken.None);

        Assert.Equal(UpstreamDiscoveryOutcome.Found, result.Outcome);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), result.Hop);
        Assert.Equal(4, result.Ttl);
        Assert.Equal(4, result.Requests); // TTL 2 twice (no reply), TTL 3 once (gateway), TTL 4 once
        Assert.False(UpstreamDiscovery.IsUsableHop(IPAddress.Parse("169.254.1.1"), IPAddress.Parse("192.168.77.37"), null, IPAddress.Parse("1.1.1.1")));
        Assert.False(UpstreamDiscovery.IsUsableHop(IPAddress.Parse("224.0.0.1"), IPAddress.Parse("192.168.77.37"), null, IPAddress.Parse("1.1.1.1")));
        Assert.False(UpstreamDiscovery.IsUsableHop(IPAddress.Parse("192.168.77.37"), IPAddress.Parse("192.168.77.37"), null, IPAddress.Parse("1.1.1.1")));
    }

    [Fact]
    public async Task Discovery_is_not_a_measurement()
    {
        _hops.Script = r => r.Ttl == 2 ? new HopReply(HopStatus.TimeExceeded, IPAddress.Parse("198.51.100.1")) : new HopReply(HopStatus.NoReply, null);
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services());
        await Pump(pulsator, 3);
        pulsator.Play();
        await PumpUntil(pulsator, () => pulsator.Upstream.State == PulsatorSlotState.Running);

        // the hop probe is a separate transport: its answers never reach the ICMP measurement stream or a series
        Assert.True(_hops.Calls > 0);
        Assert.DoesNotContain(_core.GetSnapshot().Streams.SelectMany(s => s.Consumers.Select(c => (s.Target, c.ConsumerId))),
            p => p.Target == "1.1.1.1" && p.ConsumerId.EndsWith(":upstream", StringComparison.Ordinal));
    }

    // ----- Host names ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_host_name_is_resolved_through_the_interface_only_while_running()
    {
        _resolver.Answer = _ => IPAddress.Parse("203.0.113.53");
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services(hops: false));
        pulsator.Internet.EditCommand.Execute(null);
        pulsator.Internet.EditTarget = "probe.example";
        Assert.True(pulsator.Internet.ApplyEdit());
        await Pump(pulsator, 20);
        Assert.Empty(_resolver.Requests); // stopped: no resolution

        pulsator.Play();
        await PumpUntil(pulsator, () => pulsator.Internet.State == PulsatorSlotState.Running);

        var request = Assert.Single(_resolver.Requests);
        Assert.Equal("probe.example", request.Name);
        Assert.Equal(Eth, request.AdapterId);
        Assert.Equal(IPAddress.Parse("192.168.77.37"), request.Source);
        Assert.Equal(IPAddress.Parse("192.168.77.1"), request.Server); // the interface's own DNS server
        Assert.Contains(_core.GetSnapshot().Streams, s => s.Target == "203.0.113.53");
        Assert.Contains("probe.example → 203.0.113.53", pulsator.Internet.TargetText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unresolved_name_is_unavailable_not_loss()
    {
        _resolver.Answer = _ => null;
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services(hops: false));
        pulsator.Internet.EditCommand.Execute(null);
        pulsator.Internet.EditTarget = "missing.example";
        Assert.True(pulsator.Internet.ApplyEdit());
        await Pump(pulsator, 3);
        pulsator.Play();
        await PumpUntil(pulsator, () => pulsator.Internet.State == PulsatorSlotState.Unavailable);

        Assert.Contains("not resolved", pulsator.Internet.StateText, StringComparison.Ordinal);
        Assert.StartsWith("no attempt yet", pulsator.Internet.RollingLoss, StringComparison.Ordinal);
    }

    // ----- Statistics semantics -------------------------------------------------------------------------------------

    [Fact]
    public async Task Current_counts_and_jitter_are_honest()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services(hops: false));
        Assert.Equal("—", pulsator.Internet.CurrentText); // stopped
        Assert.Equal(PulsatorHealth.Inactive, pulsator.Internet.Health);
        await Pump(pulsator, 3);
        pulsator.Play();
        await Pump(pulsator, 2);
        Assert.Equal("—", pulsator.Internet.Jitter); // fewer than 3 answers: no fabricated 0

        await Pump(pulsator, 30);
        Assert.Equal("6 ms", pulsator.Internet.CurrentText);
        Assert.Equal("0.0 ms", pulsator.Internet.Jitter); // constant 6 ms: genuinely 0 once enough pairs exist
        Assert.Matches(@"received / sent: (\d+) / \1 \(60 s\)", pulsator.Internet.CountsText);
        Assert.Equal(PulsatorHealth.Healthy, pulsator.Internet.Health);
        Assert.Equal("6 ms", pulsator.InternetLatencyText);

        pulsator.Stop();
        await Pump(pulsator, 1);
        Assert.Equal("—", pulsator.Internet.CurrentText); // a stale value is never shown as current
    }

    // ----- Alerts -------------------------------------------------------------------------------------------------

    private static FinalizedSample Ok(int seq, double ms) => new(seq, TimeSpan.FromSeconds(seq), ProbeOutcome.Success, TimeSpan.FromMilliseconds(ms));

    private static FinalizedSample Fail(int seq, ProbeOutcome outcome = ProbeOutcome.Timeout) => new(seq, TimeSpan.FromSeconds(seq), outcome, null);

    [Fact]
    public void Alerts_need_three_measured_failures_ignore_local_errors_and_recover()
    {
        var settings = new PulsatorAlertSettings { Enabled = true };
        var tracker = new PulsatorAlertTracker();
        Assert.Null(tracker.Observe(Fail(1), settings));
        Assert.Null(tracker.Observe(Fail(2), settings));
        Assert.Null(tracker.Observe(Fail(3, ProbeOutcome.LocalError), settings)); // not a measured failure
        Assert.Null(tracker.Observe(Fail(4, ProbeOutcome.Cancelled), settings));
        var raised = tracker.Observe(Fail(5), settings);
        Assert.NotNull(raised);
        Assert.True(raised.IsRaise);
        Assert.Equal(PulsatorAlertLevel.Failing, tracker.Level);

        tracker.Acknowledge();
        Assert.True(tracker.Acknowledged);
        Assert.Contains("acknowledged", tracker.Text(settings), StringComparison.Ordinal);

        var recovered = tracker.Observe(Ok(6, 10), settings);
        Assert.True(recovered!.IsRecovery);
        Assert.True(tracker.Recovered);
        tracker.Acknowledge();
        Assert.False(tracker.Recovered);
    }

    [Fact]
    public void Latency_degradation_is_distinct_and_disabled_alerts_never_raise()
    {
        var settings = new PulsatorAlertSettings { Enabled = true, LatencyThresholdMs = 100 };
        var tracker = new PulsatorAlertTracker();
        tracker.Observe(Ok(1, 150), settings);
        tracker.Observe(Ok(2, 150), settings);
        Assert.Equal(PulsatorAlertLevel.None, tracker.Level);
        Assert.Equal(PulsatorAlertLevel.Degraded, tracker.Observe(Ok(3, 150), settings)!.To);
        Assert.Equal(PulsatorAlertLevel.None, tracker.Observe(Ok(4, 20), settings)!.To);

        var off = new PulsatorAlertTracker();
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(off.Observe(Fail(i), PulsatorAlertSettings.Off));
        }

        Assert.Equal(PulsatorAlertLevel.None, off.Level);
    }

    [Fact]
    public async Task A_failing_probe_raises_its_opt_in_alarm_and_pause_or_stop_never_alert()
    {
        _icmp = r => r.Context.Target == "1.1.1.1" ? ProbeResponse.Timeout : ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services(hops: false));
        var raised = new List<PulsatorAlertEventArgs>();
        pulsator.AlertChanged += (_, e) => raised.Add(e);
        await Pump(pulsator, 3);
        pulsator.Play();
        await Pump(pulsator, 20);
        Assert.Empty(raised); // alerts are opt-in

        pulsator.Internet.EditCommand.Execute(null);
        pulsator.Internet.EditAlerts = true;
        Assert.True(pulsator.Internet.ApplyEdit());
        await PumpUntil(pulsator, () => raised.Count > 0);

        Assert.Same(pulsator.Internet, raised[0].Slot);
        Assert.Equal(PulsatorAlertLevel.Failing, raised[0].Transition.To);
        Assert.Equal(PulsatorHealth.Failed, pulsator.Internet.Health);
        Assert.DoesNotContain(raised, e => e.Slot != pulsator.Internet); // the gateway answers: no alarm there
        pulsator.Internet.AcknowledgeCommand.Execute(null);
        Assert.True(pulsator.Internet.AlertAcknowledged);

        pulsator.Pause();
        await Pump(pulsator, 2);
        Assert.Equal(PulsatorAlertLevel.None, pulsator.Internet.AlertLevel); // paused: no alarm, no recovery claim
        Assert.False(pulsator.Internet.AlertRecovered);
        var count = raised.Count;
        await Pump(pulsator, 30);
        Assert.Equal(count, raised.Count);
    }

    [Fact]
    public void Alerts_and_host_names_persist_and_older_saves_migrate_to_off()
    {
        var config = PulsatorSlotConfig.Default(PulsatorSlotKind.Internet) with
        {
            Target = "probe.example",
            Alerts = new PulsatorAlertSettings { Enabled = true, LatencyThresholdMs = 120, ConsecutiveFailures = 4 },
        };
        var restored = PulsatorSlotConfig.FromJson(PulsatorSlotKind.Internet, config.ToJson());
        Assert.Equal(config, restored);

        var older = JsonNode.Parse("""{"kind":"Internet","label":"Internet","target":"203.0.113.7","protocol":"icmp","timeoutMs":1000,"intervalMs":500}""");
        var migrated = PulsatorSlotConfig.FromJson(PulsatorSlotKind.Internet, older);
        Assert.Equal("203.0.113.7", migrated.Target); // manual targets are kept
        Assert.False(migrated.Alerts.Enabled);
        Assert.Equal(TimeSpan.FromMilliseconds(500), migrated.Interval);
    }

    // ----- Power through Pulse Core ---------------------------------------------------------------------------------

    [Fact]
    public async Task Sleep_sends_nothing_and_resume_starts_a_new_context_without_catch_up()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services(hops: false));
        await Pump(pulsator, 3);
        pulsator.Play();
        await Pump(pulsator, 10);
        var before = _icmpCalls;
        var context = pulsator.Internet.Series.ContextId;

        _core.NotifySystemSuspending();
        Assert.True(_core.IsSystemSuspended);
        _clock.Elapsed += TimeSpan.FromMinutes(30); // asleep
        _core.RunDue();
        await Task.Delay(10);
        Assert.Equal(before, _icmpCalls);

        _core.NotifySystemResumed();
        _core.RunDue();
        await Task.Delay(10);
        Assert.InRange(_icmpCalls - before, 1, 3); // one slot per stream, not 30 minutes of missed slots
        await Pump(pulsator, 5);
        Assert.NotEqual(context, pulsator.Internet.Series.ContextId); // a gap, not a loss
        Assert.Equal(PulsatorAlertLevel.None, pulsator.Internet.AlertLevel);
    }

    // ----- Fakes -------------------------------------------------------------------------------------------------

    private sealed class ScriptedRoutes : IRouteVerifier
    {
        public RouteVerdict Verdict { get; set; } = RouteVerdict.Matched;

        public IPAddress? NextHop { get; set; }

        public List<(string AdapterId, IPAddress Destination)> Checks { get; } = [];

        public RouteCheck Check(string adapterId, IPAddress? source, IPAddress destination)
        {
            lock (Checks)
            {
                Checks.Add((adapterId, destination));
            }

            return new RouteCheck(Verdict, 12, Verdict == RouteVerdict.Matched ? 12 : 99, "test") { NextHop = NextHop };
        }
    }

    private sealed class ScriptedHops : IHopProbe
    {
        private int _calls;

        public Func<HopRequest, HopReply> Script { get; set; } = _ => new HopReply(HopStatus.NoReply, null);

        public TaskCompletionSource? Hold { get; set; }

        public List<HopRequest> Requests { get; } = [];

        public int Calls => Volatile.Read(ref _calls);

        public async Task<HopReply> ProbeAsync(HopRequest request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            Interlocked.Increment(ref _calls);
            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return Script(request);
        }
    }

    private sealed class ScriptedResolver : IHostResolver
    {
        public Func<HostResolveRequest, IPAddress?> Answer { get; set; } = _ => null;

        public List<HostResolveRequest> Requests { get; } = [];

        public Task<IPAddress?> ResolveAsync(HostResolveRequest request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return Task.FromResult(Answer(request));
        }
    }
}
