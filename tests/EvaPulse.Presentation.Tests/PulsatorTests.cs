using System.Net;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.5-m1 — Pulsator: defaults, explicit Play / Pause / Stop as Pulse Core leases (interface-constrained), no
/// traffic from opening the view, upstream without a target is Unavailable (never a fake loss), edits and validation,
/// sharing with other consumers, persistence. Manual Pulse Core on a fake clock.
/// </summary>
public sealed class PulsatorTests : IAsyncLifetime
{
    private const string Eth = Adapters.EthernetId;
    private readonly FakeClock _clock = new();
    private readonly PulseCore _core;
    private readonly ScriptedIpv4Reader _reader = new();
    private int _icmpCalls;
    private int _dnsCalls;
    private readonly List<ProbeRequest> _dnsRequests = [];

    public PulsatorTests()
    {
        _core = new PulseCore(_clock, new ManualTime(), new PulseCoreOptions { ManualScheduling = true });
        Icmp = new FakeProbe(ProbeKind.Internet, (_, _) =>
        {
            Interlocked.Increment(ref _icmpCalls);
            return Task.FromResult(ProbeResponse.Success(TimeSpan.FromMilliseconds(6)));
        });
        Dns = new FakeProbe(ProbeKind.Dns, (request, _) =>
        {
            Interlocked.Increment(ref _dnsCalls);
            lock (_dnsRequests)
            {
                _dnsRequests.Add(request);
            }

            return Task.FromResult(ProbeResponse.Success(TimeSpan.FromMilliseconds(9)));
        });
        _reader.Set(Eth, Snap4.Dhcp(Eth));
        Services = new PulsatorServices
        {
            Pulse = _core,
            Adapters = () => [Adapters.Ethernet, Adapters.Wifi],
            Reader = _reader,
            Icmp = Icmp,
            Dns = Dns,
            Confirm = _ => true,
            ReadInterval = TimeSpan.FromSeconds(1),
        };
    }

    private FakeProbe Icmp { get; }

    private FakeProbe Dns { get; }

    private PulsatorServices Services { get; }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _core.DisposeAsync();

    /// <summary>Ticks like the UI (background interface read completes) and runs the due Pulse Core slots.</summary>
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

    [Fact]
    public void Defaults_are_gateway_200ms_upstream_1s_internet_cloudflare_500ms_icmp()
    {
        var gateway = PulsatorSlotConfig.Default(PulsatorSlotKind.Gateway);
        var upstream = PulsatorSlotConfig.Default(PulsatorSlotKind.Upstream);
        var internet = PulsatorSlotConfig.Default(PulsatorSlotKind.Internet);

        Assert.Equal(TimeSpan.FromMilliseconds(200), gateway.Interval);
        Assert.Equal(TimeSpan.FromSeconds(1), upstream.Interval);
        Assert.Equal(TimeSpan.FromMilliseconds(500), internet.Interval);
        Assert.All(new[] { gateway, upstream, internet }, c => Assert.Equal(ProbeProtocol.IcmpEcho, c.Protocol));
        Assert.True(gateway.IsAutomaticTarget);
        Assert.True(upstream.IsAutomaticTarget);
        Assert.Equal("1.1.1.1", PulsatorSlotConfig.DefaultInternetTarget);
        Assert.Equal(TimeSpan.FromSeconds(1), PulsatorSlotConfig.DefaultInterval(PulsatorSlotKind.Gateway, ProbeProtocol.Dns));
    }

    [Fact]
    public async Task Opening_and_ticking_send_nothing_until_play()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);

        await Pump(pulsator, 20);

        Assert.Equal(0, _core.GetSnapshot().Consumers);
        Assert.Equal(0, _core.TotalDispatches);
        Assert.Equal(0, _icmpCalls);
        Assert.All(pulsator.Slots, s => Assert.Equal(PulsatorSlotState.Stopped, s.State));
    }

    [Fact]
    public async Task Play_subscribes_constrained_leases_and_upstream_without_target_is_unavailable_not_loss()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        await Pump(pulsator, 3);

        pulsator.Play();
        await Pump(pulsator, 20);

        var snapshot = _core.GetSnapshot();
        Assert.Equal(2, snapshot.Consumers); // gateway + internet; upstream has no target yet
        Assert.All(snapshot.Streams.SelectMany(s => s.Consumers), c => Assert.Equal(PulseRouteRequirement.InterfaceConstrained, c.Route));
        Assert.Contains(snapshot.Streams, s => s.Target == "192.168.77.1");
        Assert.Contains(snapshot.Streams, s => s.Target == "1.1.1.1");
        Assert.All(snapshot.Streams, s => Assert.Equal(Eth, s.AdapterId));
        Assert.Equal(PulsatorSlotState.Unavailable, pulsator.Upstream.State);
        Assert.Contains("manual target", pulsator.Upstream.StateText, StringComparison.Ordinal);
        Assert.StartsWith("no attempt yet", pulsator.Upstream.RollingLoss, StringComparison.Ordinal); // never a fake loss
        Assert.Equal(PulsatorSlotState.Running, pulsator.Gateway.State);
        Assert.Equal("192.168.77.1 (auto)", pulsator.Gateway.TargetText);
        Assert.Contains("/ ", pulsator.Internet.RollingLoss, StringComparison.Ordinal); // with its denominator
        Assert.True(pulsator.Internet.Series.Count > 0);
    }

    [Fact]
    public async Task A_manual_upstream_target_is_monitored()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        pulsator.Play();
        pulsator.Upstream.EditCommand.Execute(null);
        pulsator.Upstream.EditTarget = "10.20.30.1";
        Assert.True(pulsator.Upstream.ApplyEdit());

        await Pump(pulsator, 20);

        Assert.Equal(3, _core.GetSnapshot().Consumers);
        Assert.Contains(_core.GetSnapshot().Streams, s => s.Target == "10.20.30.1");
        Assert.Equal(PulsatorSlotState.Running, pulsator.Upstream.State);
    }

    [Fact]
    public async Task Pause_keeps_the_leases_paused_and_stop_releases_them()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        pulsator.Play();
        await Pump(pulsator, 10);
        var completed = pulsator.Internet.Series.Count;

        pulsator.Pause();
        await Pump(pulsator, 20);
        Assert.Equal(PulsatorRunState.Paused, pulsator.RunState);
        Assert.All(_core.GetSnapshot().Streams.SelectMany(s => s.Consumers), c => Assert.True(c.IsPaused));
        Assert.Equal(completed, pulsator.Internet.Series.Count); // nothing attributed while paused
        Assert.Equal(PulsatorSlotState.Paused, pulsator.Internet.State);

        pulsator.Play();
        await Pump(pulsator, 10);
        Assert.True(pulsator.Internet.Series.Count > completed);

        pulsator.Stop();
        await Pump(pulsator, 2);
        Assert.Equal(0, _core.GetSnapshot().Consumers);
        Assert.All(pulsator.Slots, s => Assert.Equal(PulsatorSlotState.Stopped, s.State));
    }

    [Fact]
    public async Task Equivalent_requests_from_another_consumer_share_the_stream()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        pulsator.Play();
        await Pump(pulsator, 5);
        var other = _core.Subscribe(new PulseSubscription
        {
            ConsumerId = "ip:test",
            ConsumerName = "IP",
            Purpose = "test",
            Probe = new PulseProbeDefinition
            {
                Protocol = ProbeProtocol.IcmpEcho,
                ContextKind = ProbeKind.Internet,
                AdapterId = Eth,
                SourceAddress = IPAddress.Parse("192.168.77.37"),
                Target = "1.1.1.1",
                Timeout = TimeSpan.FromSeconds(1),
                Transport = Icmp,
            },
            Interval = TimeSpan.FromSeconds(1),
            Route = PulseRouteRequirement.InterfaceConstrained,
        });

        await Pump(pulsator, 5);

        var internet = Assert.Single(_core.GetSnapshot().Streams, s => s.Target == "1.1.1.1");
        Assert.Equal(2, internet.Consumers.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(500), internet.EffectiveInterval); // the faster cadence, one send per slot
        await other.ReleaseAsync();
    }

    [Fact]
    public async Task A_dns_check_is_a_real_query_to_the_resolver_with_its_name()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        pulsator.Internet.EditCommand.Execute(null);
        pulsator.Internet.EditDns = true;
        Assert.Equal("1000", pulsator.Internet.EditInterval); // DNS default cadence
        pulsator.Internet.EditQuery = "eva.example";
        Assert.True(pulsator.Internet.ApplyEdit());
        Assert.StartsWith("DNS check", pulsator.Internet.Method, StringComparison.Ordinal);

        pulsator.Play();
        await Pump(pulsator, 25);

        Assert.True(_dnsCalls > 0);
        lock (_dnsRequests)
        {
            Assert.All(_dnsRequests, r => Assert.Equal("eva.example", r.Context.DnsQueryName));
            Assert.All(_dnsRequests, r => Assert.Equal("1.1.1.1", r.Context.Target));
        }
    }

    [Theory]
    [InlineData("abc def", "1000", "1000", false)]   // m2 (authorized): host names are valid now; this is neither address nor name
    [InlineData("2001:db8::1", "1000", "1000", false)] // no IPv6 in m2
    [InlineData("gw.example", "1000", "1000", true)]  // m2: a host name
    [InlineData("1.1.1", "1000", "1000", false)]     // incomplete address
    [InlineData("", "20", "1000", false)]            // timeout too short
    [InlineData("", "1000", "50", false)]            // cadence below the Pulse Core minimum
    [InlineData("", "1000", "300", true)]            // automatic target, valid
    [InlineData("10.0.0.1", "1000", "200", true)]
    public void Edits_are_validated_and_a_refused_edit_changes_nothing(string target, string timeout, string interval, bool valid)
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        var before = pulsator.Gateway.Config;
        pulsator.Gateway.EditCommand.Execute(null);
        pulsator.Gateway.EditTarget = target;
        pulsator.Gateway.EditTimeout = timeout;
        pulsator.Gateway.EditInterval = interval;

        Assert.Equal(valid, pulsator.Gateway.ApplyEdit());
        if (valid)
        {
            Assert.Null(pulsator.Gateway.EditError);
        }
        else
        {
            Assert.Equal(before, pulsator.Gateway.Config);
            Assert.NotNull(pulsator.Gateway.EditError);
        }
    }

    [Fact]
    public void A_dns_check_faster_than_500ms_is_refused()
    {
        var config = PulsatorSlotConfig.Default(PulsatorSlotKind.Internet) with { Protocol = ProbeProtocol.Dns, Interval = TimeSpan.FromMilliseconds(200) };
        Assert.NotNull(config.Validate());
    }

    [Fact]
    public void Configuration_round_trips_and_a_restored_pulsator_is_stopped()
    {
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        pulsator.Internet.SetConfig(pulsator.Internet.Config with { Label = "Cloud", Target = "9.9.9.9", Interval = TimeSpan.FromSeconds(2) });
        pulsator.Play();

        var restored = PulsatorViewModel.FromJson(pulsator.ToJson(), Services)!;

        Assert.Equal(pulsator.InstanceId, restored.InstanceId);
        Assert.Equal(Eth, restored.AdapterId);
        Assert.Equal(pulsator.Internet.Config, restored.Internet.Config);
        Assert.Equal(PulsatorSlotConfig.Default(PulsatorSlotKind.Gateway), restored.Gateway.Config);
        Assert.Equal(PulsatorRunState.Stopped, restored.RunState); // monitoring never resumes by itself
        Assert.True(restored.IsWindowed || restored.IsHidden);
        pulsator.Dispose();
        restored.Dispose();
    }

    [Fact]
    public void Invalid_saved_slots_fall_back_to_defaults()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse("""
            { "kind": "Gateway", "label": "", "target": "not-an-ip", "intervalMs": 1 }
            """);

        Assert.Equal(PulsatorSlotConfig.Default(PulsatorSlotKind.Gateway), PulsatorSlotConfig.FromJson(PulsatorSlotKind.Gateway, node));
        Assert.Null(PulsatorViewModel.FromJson(System.Text.Json.Nodes.JsonNode.Parse("""{ "id": "nope" }"""), Services));
    }

    [Fact]
    public async Task Main_dock_tile_opens_toggles_and_closes_pulsators_without_monitoring()
    {
        await using var harness = new Harness();
        var vm = harness.ViewModel;
        Assert.Empty(vm.Pulsators);

        vm.PulsatorTileCommand.Execute(null); // none → a new one, shown, stopped
        var pulsator = Assert.Single(vm.Pulsators);
        Assert.Contains(pulsator, vm.OpenModules);
        Assert.True(pulsator.IsVisiblyPresented);
        Assert.Equal(PulsatorRunState.Stopped, pulsator.RunState);
        Assert.Equal(0, vm.Pulse.GetSnapshot().Consumers);

        vm.PulsatorTileCommand.Execute(null); // shown → hidden (family toggle)
        Assert.True(pulsator.IsHidden);
        vm.AddPulsatorCommand.Execute(null);
        Assert.Equal(2, vm.Pulsators.Count);

        pulsator.CloseCommand.Execute(null);
        Assert.Single(vm.Pulsators);
        Assert.DoesNotContain(pulsator, vm.OpenModules);
    }
}
