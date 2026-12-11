using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.5-m3.2 — observed interface outages as spans (red rail / band, red lights, explicit state), kept separate
/// from measured failures: no sample, failure, loss attempt or RTT is ever created for an outage. Pause, Stop, sleep
/// and an interface switch end the observation, never a recovery. Synthetic documentation addresses only.
/// </summary>
public sealed class PulsatorOutageTests : IAsyncLifetime
{
    private static readonly string[] All3 = ["Gateway", "Upstream", "Internet"];

    // ----- Pure: OutageLog ------------------------------------------------------------------------------------------

    private static InterfaceObservation Obs(bool listed = true, bool? up = true, AdapterKind kind = AdapterKind.Ethernet, WifiStatus? wifi = null) =>
        new(listed, kind, "Ethernet", up is null ? null : new Ipv4Snapshot { AdapterId = "eth", AdapterName = "Ethernet", IsUp = up.Value },
            wifi is { } w ? WifiInfo.Unavailable(w, "test") : null);

    [Fact]
    public void A_read_is_classified_only_on_evidence()
    {
        Assert.Equal((true, (OutageKind?)null), OutageLog.Classify(Obs(), listedBefore: true));
        Assert.Equal((true, (OutageKind?)OutageKind.LinkDown), OutageLog.Classify(Obs(up: false), true));
        Assert.Equal((false, (OutageKind?)null), OutageLog.Classify(Obs(up: null), true)); // nothing read: neither up nor down
        Assert.Equal((true, (OutageKind?)OutageKind.AdapterUnavailable), OutageLog.Classify(Obs(listed: false, up: null), listedBefore: true));
        Assert.Equal((false, (OutageKind?)null), OutageLog.Classify(Obs(listed: false, up: null), listedBefore: false)); // missing from the start: no evidence
        Assert.Equal((true, (OutageKind?)OutageKind.WifiDisconnected), OutageLog.Classify(Obs(up: false, kind: AdapterKind.WiFi, wifi: WifiStatus.NotConnected), true));
        Assert.Equal((true, (OutageKind?)OutageKind.LinkDown), OutageLog.Classify(Obs(up: false, kind: AdapterKind.WiFi, wifi: WifiStatus.AccessDenied), true));
    }

    [Fact]
    public void A_span_opens_follows_the_kind_and_closes_as_restored()
    {
        var log = new OutageLog();
        static TimeSpan t(double seconds) => TimeSpan.FromSeconds(seconds);
        log.Observe(OutageKind.LinkDown, t(10), "Ethernet", transitionObserved: true, "read");
        log.Observe(OutageKind.LinkDown, t(11), "Ethernet", true, "read");
        log.Observe(OutageKind.AdapterUnavailable, t(12), "Ethernet", true, "list");
        var open = Assert.IsType<OutageSpan>(log.Current);
        Assert.Equal(t(10), open.Start); // one span, its kind follows the latest read
        Assert.Equal(OutageKind.AdapterUnavailable, open.Kind);
        Assert.Equal(t(15), open.Duration(t(25)));
        log.Observe(null, t(30), "Ethernet", true, "read");
        var closed = Assert.Single(log.All());
        Assert.Equal(OutageEnd.Restored, closed.EndKind);
        Assert.Equal(t(20), closed.Duration(t(99)));
        Assert.Null(log.Current);
        Assert.Equal("20 s", OutageSpan.DurationText(closed.Duration(t(99))));
        Assert.Equal("2 min 05 s", OutageSpan.DurationText(t(125)));
    }

    [Fact]
    public void Spans_are_clipped_to_the_range_and_the_log_is_bounded()
    {
        var log = new OutageLog();
        static TimeSpan t(double seconds) => TimeSpan.FromSeconds(seconds);
        log.Observe(OutageKind.LinkDown, t(10), "Ethernet", true, "read");
        log.Observe(null, t(20), "Ethernet", true, "read");
        log.Observe(OutageKind.LinkDown, t(50), "Ethernet", true, "read"); // open: reaches "now"
        Assert.Equal(2, log.Between(t(0), t(100), t(100)).Count);
        Assert.Single(log.Between(t(25), t(100), t(100))); // the closed one is outside
        Assert.Single(log.Between(t(0), t(15), t(100)));
        Assert.Empty(log.Between(t(21), t(49), t(100)));

        for (var i = 0; i < OutageLog.Capacity + 10; i++)
        {
            log.Observe(null, t(100 + (2 * i)), "Ethernet", true, "read");
            log.Observe(OutageKind.LinkDown, t(101 + (2 * i)), "Ethernet", true, "read");
        }

        Assert.Equal(OutageLog.Capacity, log.All().Count);
    }

    [Fact]
    public void Ending_the_observation_is_never_a_recovery()
    {
        var log = new OutageLog();
        log.Observe(OutageKind.WifiDisconnected, TimeSpan.FromSeconds(1), "Wi-Fi", false, "read");
        log.EndObservation(TimeSpan.FromSeconds(9), "monitoring paused");
        var span = Assert.Single(log.All());
        Assert.Equal(OutageEnd.ObservationEnded, span.EndKind);
        var text = span.Describe(t => t.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromSeconds(9));
        Assert.Contains("already down at 1 (earlier start not observed)", text, StringComparison.Ordinal);
        Assert.Contains("observation ended (monitoring paused); end of the outage not observed", text, StringComparison.Ordinal);
        Assert.Contains("no measurement (not counted as loss)", text, StringComparison.Ordinal);
        Assert.Contains("reason not reported", text, StringComparison.Ordinal);
    }

    // ----- View model -----------------------------------------------------------------------------------------------

    private readonly FakeClock _clock = new();
    private readonly PulseCore _core;
    private readonly ScriptedIpv4Reader _reader = new();
    private readonly ScriptedWifi _wifi = new();
    private IReadOnlyList<NetworkAdapterInfo> _adapters = [Adapters.Ethernet, Adapters.Wifi];
    private Func<ProbeRequest, ProbeResponse> _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));

    public PulsatorOutageTests()
    {
        _core = new PulseCore(_clock, new ManualTime(), new PulseCoreOptions { ManualScheduling = true });
        _reader.Set(Adapters.EthernetId, Up(Adapters.EthernetId));
        _reader.Set(Adapters.WifiId, Snap4.Dhcp(Adapters.WifiId, "198.51.100.37", "198.51.100.1"));
        _wifi.Answer = new WifiInfo { Status = WifiStatus.Connected, Ssid = Reading<string>.Measured("EVENT-NET"), Bssid = Reading<string>.Measured("02:00:00:00:00:01") };
    }

    private static Ipv4Snapshot Up(string id) => Snap4.Dhcp(id, "192.0.2.37", "192.0.2.1");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _core.DisposeAsync();

    private PulsatorServices Services => new()
    {
        Pulse = _core,
        Adapters = () => _adapters,
        Reader = _reader,
        Wireless = _wifi,
        Icmp = new FakeProbe(ProbeKind.Internet, (r, _) => Task.FromResult(_icmp(r))),
        Dns = FakeProbe.Responding(ProbeKind.Dns, 1),
        Confirm = _ => true,
        ReadInterval = TimeSpan.FromSeconds(1),
    };

    private async Task Pump(PulsatorViewModel pulsator, int ticks = 10, params PulsatorViewModel[] others)
    {
        for (var i = 0; i < ticks; i++)
        {
            _clock.Elapsed += TimeSpan.FromMilliseconds(100);
            pulsator.Tick();
            foreach (var other in others)
            {
                other.Tick();
            }

            _core.RunDue();
            await Task.Delay(5);
            pulsator.Tick();
            foreach (var other in others)
            {
                other.Tick();
            }
        }
    }

    private async Task<PulsatorViewModel> Running(string adapter)
    {
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), adapter, Services);
        await Pump(pulsator, 3);
        pulsator.Play();
        await Pump(pulsator, 25);
        return pulsator;
    }

    private static int Losses(PulsatorViewModel p, TimeSpan since) =>
        p.Slots.Sum(s => s.Series.Since(since).Count(x => x.Kind == ChartPointKind.Loss));

    [Fact]
    public async Task An_adapter_that_disappears_for_20_s_is_one_red_span_without_fabricated_failures()
    {
        using var pulsator = await Running(Adapters.EthernetId);
        Assert.False(pulsator.HasOutage);
        Assert.Equal(PulsatorHealth.Healthy, pulsator.Gateway.LightHealth); // (Upstream has no hop service in this fake: inactive)
        Assert.All(pulsator.Slots, s => Assert.NotEqual(PulsatorHealth.Failed, s.LightHealth));
        var before = _clock.Elapsed;
        var failuresBefore = pulsator.Events.All().Count(e => e.Kind == ChartEventKind.Failure);

        _adapters = [Adapters.Wifi]; // disabled / removed: Windows no longer lists it and the IPv4 read finds nothing
        _reader.Set(Adapters.EthernetId, null);
        await Pump(pulsator, 30);

        var open = Assert.IsType<OutageSpan>(pulsator.CurrentOutage);
        Assert.Equal(OutageKind.AdapterUnavailable, open.Kind);
        Assert.True(open.StartObserved);
        Assert.InRange(open.Start - before, TimeSpan.Zero, TimeSpan.FromSeconds(2.1)); // detected by the next read (list re-read at once)
        Assert.StartsWith("ADAPTER UNAVAILABLE · ", pulsator.OutageText, StringComparison.Ordinal);
        Assert.Equal(pulsator.OutageText, pulsator.LatencyCaption);
        Assert.Equal("—", pulsator.InternetLatencyText); // the RTT stays a dash, never 0
        Assert.All(pulsator.Slots, s =>
        {
            Assert.Equal(PulsatorHealth.Failed, s.LightHealth); // red light …
            Assert.NotEqual(PulsatorHealth.Failed, s.Health);   // … but the probe's own state is "unavailable", not a measured failure
            Assert.EndsWith("Adapter unavailable — probe unavailable, no measurement", s.LightText, StringComparison.Ordinal);
        });

        await Pump(pulsator, 170); // ~20 s down in total
        Assert.True(pulsator.HasOutage);
        _adapters = [Adapters.Ethernet, Adapters.Wifi];
        _reader.Set(Adapters.EthernetId, Up(Adapters.EthernetId));
        pulsator.RefreshAdapters();
        await Pump(pulsator, 40);

        var span = Assert.Single(pulsator.Outages.All());
        Assert.Equal(OutageEnd.Restored, span.EndKind);
        Assert.InRange(span.Duration(_clock.Elapsed), TimeSpan.FromSeconds(18), TimeSpan.FromSeconds(22));
        Assert.False(pulsator.HasOutage);
        Assert.Equal(0, Losses(pulsator, before)); // no loss point, no failure event, no fake RTT for the outage
        Assert.Equal(failuresBefore, pulsator.Events.All().Count(e => e.Kind == ChartEventKind.Failure));
        Assert.All(pulsator.Slots, s => Assert.DoesNotContain(s.Series.Since(span.Start + TimeSpan.FromSeconds(2)), p => p.Time < span.End!.Value - TimeSpan.FromSeconds(2)));
        Assert.Contains(pulsator.Incidents, i => i.Events.Any(e => e.Kind == ChartEventKind.AdapterGone)); // the incident list keeps it
    }

    [Fact]
    public async Task A_link_down_for_20_s_is_a_link_span_and_a_lone_failed_ping_is_not()
    {
        using var pulsator = await Running(Adapters.EthernetId);
        _icmp = r => r.Context.Target == "1.1.1.1" ? ProbeResponse.Timeout : ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(pulsator, 8);
        _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(pulsator, 20);
        Assert.False(pulsator.HasOutage); // a measured failure with the link up is not an interface outage
        Assert.Empty(pulsator.Outages.All());
        Assert.True(Losses(pulsator, TimeSpan.Zero) > 0);

        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(pulsator, 200);
        Assert.StartsWith("LINK DOWN · ", pulsator.OutageText, StringComparison.Ordinal);
        _reader.Set(Adapters.EthernetId, Up(Adapters.EthernetId));
        await Pump(pulsator, 30);
        var span = Assert.Single(pulsator.Outages.All());
        Assert.Equal(OutageKind.LinkDown, span.Kind);
        Assert.Equal(OutageEnd.Restored, span.EndKind);
        Assert.InRange(span.Duration(_clock.Elapsed).TotalSeconds, 18, 22);
    }

    [Fact]
    public async Task Pause_stop_and_sleep_end_the_observation_and_never_open_a_span()
    {
        using var pulsator = await Running(Adapters.EthernetId);
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(pulsator, 20);
        Assert.True(pulsator.HasOutage);

        pulsator.Pause();
        Assert.False(pulsator.HasOutage);
        Assert.Equal(OutageEnd.ObservationEnded, pulsator.Outages.All()[^1].EndKind);
        Assert.Equal("monitoring paused", pulsator.Outages.All()[^1].EndReason);
        Assert.All(pulsator.Slots, s => Assert.NotEqual(PulsatorHealth.Failed, s.LightHealth)); // paused: neutral, not red
        await Pump(pulsator, 40);
        Assert.Single(pulsator.Outages.All()); // nothing observed while paused

        pulsator.Play(); // still down: a new span whose earlier start was not observed
        await Pump(pulsator, 20);
        Assert.False(Assert.IsType<OutageSpan>(pulsator.CurrentOutage).StartObserved);

        _core.NotifySystemSuspending();
        await Pump(pulsator, 3);
        Assert.Equal("computer went to sleep", pulsator.Outages.All()[^1].EndReason);
        _core.NotifySystemResumed();
        _reader.Set(Adapters.EthernetId, Up(Adapters.EthernetId));
        await Pump(pulsator, 20);
        Assert.False(pulsator.HasOutage);

        pulsator.Stop();
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(pulsator, 30);
        Assert.False(pulsator.HasOutage); // stopped: nothing is observed
        Assert.All(pulsator.Outages.All(), s => Assert.NotEqual(OutageEnd.Open, s.EndKind));
    }

    [Fact]
    public async Task A_saved_adapter_missing_from_the_start_is_not_an_outage()
    {
        _adapters = [Adapters.Wifi];
        _reader.Set(Adapters.EthernetId, null);
        using var pulsator = await Running(Adapters.EthernetId);
        await Pump(pulsator, 30);
        Assert.False(pulsator.HasOutage);
        Assert.Empty(pulsator.Outages.All());
        Assert.All(pulsator.Slots, s => Assert.NotEqual(PulsatorHealth.Failed, s.LightHealth));
    }

    [Fact]
    public async Task A_link_already_down_at_play_is_shown_with_an_unknown_start()
    {
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        using var pulsator = await Running(Adapters.EthernetId);
        var span = Assert.IsType<OutageSpan>(pulsator.CurrentOutage);
        Assert.False(span.StartObserved);
        Assert.Contains("earlier start not observed", pulsator.OutageToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wifi_association_lost_and_restored_is_a_wifi_span()
    {
        using var pulsator = await Running(Adapters.WifiId);
        var connected = _wifi.Answer;
        _wifi.Answer = WifiInfo.Unavailable(WifiStatus.NotConnected, "Not connected");
        _reader.Set(Adapters.WifiId, Snap4.Down(Adapters.WifiId));
        await Pump(pulsator, 40);
        Assert.Equal(OutageKind.WifiDisconnected, Assert.IsType<OutageSpan>(pulsator.CurrentOutage).Kind);
        Assert.StartsWith("WI-FI DISCONNECTED · ", pulsator.OutageText, StringComparison.Ordinal);

        _wifi.Answer = connected;
        _reader.Set(Adapters.WifiId, Snap4.Dhcp(Adapters.WifiId, "198.51.100.37", "198.51.100.1"));
        await Pump(pulsator, 30);
        Assert.Equal(OutageEnd.Restored, Assert.Single(pulsator.Outages.All()).EndKind);
    }

    [Fact]
    public async Task Switching_interface_ends_the_observation_and_instances_are_independent()
    {
        using var wired = await Running(Adapters.EthernetId);
        using var wireless = await Running(Adapters.WifiId);
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(wired, 30, wireless);
        Assert.True(wired.HasOutage);
        Assert.False(wireless.HasOutage); // another Pulsator, another interface: untouched
        Assert.All(wireless.Slots, s => Assert.NotEqual(PulsatorHealth.Failed, s.LightHealth));

        wired.AdapterId = Adapters.WifiId;
        Assert.False(wired.HasOutage);
        Assert.Equal("interface switched", Assert.Single(wired.Outages.All()).EndReason);
        await Pump(wired, 30, wireless);
        Assert.False(wired.HasOutage); // the new interface is up: no automatic fallback, no inherited span
    }

    [Fact]
    public void Only_the_advanced_pulsator_opens_at_its_preferred_size()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Adapters.EthernetId, Services);
        Assert.False(pulsator.Sizing.OpenAtPreferredSize); // Simple: content-fit height
        Assert.Equal(360, pulsator.Sizing.MaxContentWidth);
        pulsator.PresentationMode = ModulePresentationMode.Advanced;
        Assert.True(pulsator.Sizing.OpenAtPreferredSize);
        Assert.True(pulsator.Sizing.StretchHeight);
        Assert.False(ModuleSizing.Default.OpenAtPreferredSize); // other modules keep their behaviour
    }

    [Fact]
    public async Task Outages_survive_freeze_period_mode_and_filters()
    {
        using var pulsator = await Running(Adapters.EthernetId);
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(pulsator, 30);
        _reader.Set(Adapters.EthernetId, Up(Adapters.EthernetId));
        await Pump(pulsator, 20);
        var span = Assert.Single(pulsator.Outages.All());

        pulsator.FreezeCommand.Execute(null);
        pulsator.PeriodChoice = "5m";
        pulsator.PresentationMode = ModulePresentationMode.Advanced;
        pulsator.PlotGateway = false;
        pulsator.Metric = ChartMetric.Loss;
        await Pump(pulsator, 10);
        Assert.Same(span, Assert.Single(pulsator.Outages.All()));
        Assert.Single(pulsator.Outages.Between(pulsator.RangeStart, pulsator.RangeEnd, _clock.Elapsed));
        Assert.Equal(All3, pulsator.Slots.Select(s => s.Label).ToArray());
    }
}
