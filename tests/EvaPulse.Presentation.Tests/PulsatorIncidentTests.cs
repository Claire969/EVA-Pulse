using System.Net;
using System.Text.Json.Nodes;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.5-m3.1 — Pulsator readability and incident timeline: passive interface events with their evidence, incidents
/// with qualified interpretation, robust readable scale, aggregated failure marks, series filter, available range.
/// Synthetic documentation addresses only (192.0.2.0/24, 198.51.100.0/24, 203.0.113.0/24).
/// </summary>
public sealed class PulsatorIncidentTests : IAsyncLifetime
{
    private static readonly TimeSpan Read = TimeSpan.FromSeconds(2);
    private static readonly string[] Three = ["Gateway", "Upstream", "Internet"];

    // ----- Interface observations → events ----------------------------------------------------------------------------

    private static Ipv4Snapshot Snap(string address = "192.0.2.20", string gateway = "192.0.2.1", bool up = true, Ipv4Mode mode = Ipv4Mode.Automatic,
        string dns = "192.0.2.1", DateTimeOffset? obtained = null) => new()
    {
        AdapterId = "eth",
        AdapterName = "Ethernet",
        InterfaceIndex = 7,
        IsUp = up,
        AddressMode = mode,
        DnsMode = mode,
        Addresses = up ? [new IpAddressInfo(IPAddress.Parse(address), 24)] : [],
        Gateways = up ? [IPAddress.Parse(gateway)] : [],
        DnsServers = up ? [IPAddress.Parse(dns)] : [],
        RecordedLease = obtained is { } o
            ? new DhcpLease(IPAddress.Parse(address), 24, IPAddress.Parse(gateway), [IPAddress.Parse(dns)], IPAddress.Parse(gateway), o, o.AddHours(8))
            : null,
    };

    private static WifiInfo Wifi(string ssid = "EVENT-NET", string bssid = "02:00:00:00:00:01", int channel = 36, int rssi = -61) => new()
    {
        Status = WifiStatus.Connected,
        Ssid = Reading<string>.Measured(ssid),
        Bssid = Reading<string>.Measured(bssid),
        Channel = Reading<int>.Measured(channel),
        RssiDbm = Reading<int>.Measured(rssi),
    };

    private static InterfaceObservation Eth(Ipv4Snapshot? snapshot, bool listed = true) => new(listed, AdapterKind.Ethernet, "Ethernet", snapshot, null);

    private static InterfaceObservation Air(WifiInfo? wifi) => new(true, AdapterKind.WiFi, "Wi-Fi", Snap(), wifi);

    private static IReadOnlyList<ChartEvent> Diff(InterfaceObservation before, InterfaceObservation after) =>
        InterfaceObserver.Diff(before, after, TimeSpan.FromSeconds(30), Read);

    [Fact]
    public void The_first_observation_is_a_baseline_not_a_change()
    {
        Assert.Empty(InterfaceObserver.Diff(null, Eth(Snap()), TimeSpan.Zero, Read));
        Assert.Empty(Diff(Eth(Snap()), Eth(Snap()))); // nothing changed: nothing invented
    }

    [Fact]
    public void Ethernet_link_down_and_up_are_events_with_their_evidence()
    {
        var down = Assert.Single(Diff(Eth(Snap()), Eth(Snap(up: false))));
        Assert.Equal(ChartEventKind.LinkDown, down.Kind);
        Assert.Equal("Ethernet link down", down.Text);
        Assert.Contains("cause not reported", down.Detail, StringComparison.Ordinal);
        Assert.Contains("detected by a 2 s read", down.Evidence, StringComparison.Ordinal); // detection, not occurrence
        Assert.Equal("Ethernet", down.Interface);
        Assert.True(down.IsProblem);

        Assert.Equal(ChartEventKind.LinkUp, Assert.Single(Diff(Eth(Snap(up: false)), Eth(Snap()))).Kind);
    }

    [Fact]
    public void A_missing_adapter_is_reported_without_guessing_removed_or_disabled()
    {
        var gone = Assert.Single(Diff(Eth(Snap()), Eth(null, listed: false)));
        Assert.Equal(ChartEventKind.AdapterGone, gone.Kind);
        Assert.Contains("not distinguished", gone.Detail, StringComparison.Ordinal);
        Assert.Contains(Diff(Eth(null, listed: false), Eth(Snap())), e => e.Kind == ChartEventKind.AdapterBack);
    }

    [Fact]
    public void Wifi_disconnection_keeps_the_last_signal_and_says_the_reason_is_unknown()
    {
        var item = Assert.Single(Diff(Air(Wifi()), Air(WifiInfo.Unavailable(WifiStatus.NotConnected, "Not connected"))));
        Assert.Equal(ChartEventKind.WifiDisconnected, item.Kind);
        Assert.Contains("-61 dBm", item.Detail, StringComparison.Ordinal);
        Assert.Contains("reason not reported", item.Detail, StringComparison.Ordinal);
        Assert.Equal(ChartEventKind.WifiConnected, Assert.Single(Diff(Air(WifiInfo.Unavailable(WifiStatus.NotConnected, "x")), Air(Wifi()))).Kind);
    }

    [Fact]
    public void Wifi_roam_network_and_channel_changes_are_told_apart()
    {
        var roam = Assert.Single(Diff(Air(Wifi()), Air(Wifi(bssid: "02:00:00:00:00:02", channel: 44))));
        Assert.Equal(ChartEventKind.WifiChange, roam.Kind);
        Assert.StartsWith("Access point changed (roam)", roam.Text, StringComparison.Ordinal);
        Assert.Contains("channel 36 → 44", roam.Detail, StringComparison.Ordinal);

        Assert.Equal("Wi-Fi network changed", Assert.Single(Diff(Air(Wifi()), Air(Wifi(ssid: "OTHER")))).Text);
        Assert.Equal("Wi-Fi channel changed", Assert.Single(Diff(Air(Wifi()), Air(Wifi(channel: 40)))).Text);
    }

    [Fact]
    public void Configuration_changes_name_what_changed()
    {
        var texts = Diff(Eth(Snap()), Eth(Snap(address: "192.0.2.21", gateway: "192.0.2.254", dns: "198.51.100.53", mode: Ipv4Mode.Static))).Select(e => e.Text).ToArray();
        Assert.Contains("Addressing mode changed", texts);
        Assert.Contains("IPv4 address changed", texts);
        Assert.Contains("Default gateway changed", texts);
        Assert.Contains("DNS servers changed", texts);
        Assert.DoesNotContain(texts, t => t.Contains("renew", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void A_dhcp_renewal_is_claimed_only_from_changed_lease_metadata()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        Assert.Empty(Diff(Eth(Snap(obtained: t0)), Eth(Snap(obtained: t0)))); // unchanged settings prove nothing
        var renewed = Assert.Single(Diff(Eth(Snap(obtained: t0)), Eth(Snap(obtained: t0.AddHours(4)))));
        Assert.Equal("DHCP lease renewed", renewed.Text);
        Assert.Contains("same address", renewed.Detail, StringComparison.Ordinal);
    }

    // ----- Incidents --------------------------------------------------------------------------------------------------

    private static ChartEvent Fail(double s, string probe, string protocol = "ICMP") =>
        new(TimeSpan.FromSeconds(s), ChartEventKind.Failure, $"{probe}: no answer", probe, null, "measured", "Ethernet", protocol);

    private static ChartEvent Ok(double s, string probe, int count) =>
        new(TimeSpan.FromSeconds(s), ChartEventKind.Recovery, $"{probe}: answering again", probe, null, "measured", "Ethernet", "ICMP", count);

    private static ChartEvent Ev(double s, ChartEventKind kind, string text) => new(TimeSpan.FromSeconds(s), kind, text, Evidence: "test");

    [Fact]
    public void A_failure_and_its_recovery_make_one_closed_incident()
    {
        var incident = Assert.Single(IncidentBuilder.Build([Fail(10, "Internet"), Ok(11, "Internet", 1)], Three));
        Assert.Equal(TimeSpan.FromSeconds(10), incident.Start);
        Assert.Equal(TimeSpan.FromSeconds(1), incident.Duration);
        Assert.False(incident.IsOpen);
        Assert.Equal(["Internet"], incident.Affected);
        Assert.Contains("Only the Internet target failed", incident.Interpretation, StringComparison.Ordinal);
        Assert.Contains("Transient: one failed attempt", incident.Interpretation, StringComparison.Ordinal);
    }

    [Fact]
    public void All_three_failing_with_the_link_up_is_only_a_possible_local_issue()
    {
        var incident = Assert.Single(IncidentBuilder.Build(
            [Fail(1, "Gateway"), Fail(1.1, "Upstream"), Fail(1.2, "Internet"), Ok(5, "Gateway", 4), Ok(5.1, "Upstream", 4), Ok(5.2, "Internet", 4)], Three));
        Assert.Contains("local path or gateway issue is possible (not proven)", incident.Interpretation, StringComparison.Ordinal);
        Assert.DoesNotContain("Transient", incident.Interpretation, StringComparison.Ordinal);
    }

    [Fact]
    public void Gateway_answering_while_upstream_and_internet_fail_points_upstream_without_blaming_the_provider()
    {
        var incident = Assert.Single(IncidentBuilder.Build([Fail(1, "Upstream"), Fail(1.1, "Internet"), Ok(9, "Upstream", 8), Ok(9.1, "Internet", 8)], Three));
        Assert.Contains("upstream path or target failure is possible (not proof of a provider outage)", incident.Interpretation, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_upstream_hop_failing_may_be_ping_filtering()
    {
        var incident = Assert.Single(IncidentBuilder.Build([Fail(1, "Upstream"), Ok(20, "Upstream", 19)], Three));
        Assert.Contains("filter pings", incident.Interpretation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_dns_transaction_alone_suggests_a_dns_issue()
    {
        var incident = Assert.Single(IncidentBuilder.Build([Fail(1, "Internet", "DNS"), Ok(4, "Internet", 3)], Three));
        Assert.Contains("DNS issue is possible", incident.Interpretation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_wifi_disconnection_stays_open_until_reconnection_and_recovery()
    {
        var events = new[]
        {
            Ev(1, ChartEventKind.WifiDisconnected, "Wi-Fi disconnected"), Fail(1.5, "Gateway"),
            Ok(2, "Gateway", 1), // answering again while Wi-Fi is still down? not closed yet
            Ev(6, ChartEventKind.WifiConnected, "Wi-Fi connected to EVENT-NET"),
        };
        var incident = Assert.Single(IncidentBuilder.Build(events, Three));
        Assert.Equal(TimeSpan.FromSeconds(6), incident.End);
        Assert.Contains("the underlying reason is unknown", incident.Interpretation, StringComparison.Ordinal);
    }

    [Fact]
    public void A_nearby_configuration_change_is_correlated_not_causal()
    {
        var events = new[] { Ev(5, ChartEventKind.ConfigChange, "Default gateway changed"), Fail(10, "Gateway"), Ok(12, "Gateway", 2) };
        var incident = Assert.Single(IncidentBuilder.Build(events, Three));
        Assert.Contains(incident.Events, e => e.Kind == ChartEventKind.ConfigChange);
        Assert.Contains("correlated, not necessarily the cause", incident.Interpretation, StringComparison.Ordinal);
        Assert.Contains("Default gateway changed", incident.Observed, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_evidence_the_cause_is_unknown_and_an_unobserved_end_stays_open()
    {
        var open = Assert.Single(IncidentBuilder.Build([Fail(1, "Custom"), Fail(2, "Custom")], Three));
        Assert.True(open.IsOpen);
        Assert.Equal("Cause unknown from the available evidence.", open.Interpretation);

        var stopped = Assert.Single(IncidentBuilder.Build([Fail(1, "Gateway"), Ev(3, ChartEventKind.UserAction, "Stopped by the user")], Three));
        Assert.Null(stopped.End); // monitoring stopped: the end was not observed
    }

    [Fact]
    public void Neutral_events_open_no_incident()
    {
        Assert.Empty(IncidentBuilder.Build([Ev(1, ChartEventKind.Sleep, "System sleep"), Ev(2, ChartEventKind.UserAction, "Paused by the user"),
            Ev(3, ChartEventKind.ProbeUnavailable, "Upstream: cannot run"), Ev(4, ChartEventKind.ConfigChange, "DNS servers changed")], Three));
    }

    // ----- Readable scale, aggregated marks ---------------------------------------------------------------------------

    [Fact]
    public void One_rare_spike_does_not_flatten_the_normal_variation()
    {
        var columns = Enumerable.Repeat(10.0, 99).Append(900).ToArray();
        var ceiling = ChartScalePolicy.RobustCeiling(columns);
        Assert.InRange(ceiling, 10, 20);
        Assert.True(columns.Max() > ceiling); // the spike is clipped (and flagged by the chart), never altered
    }

    [Fact]
    public void A_sustained_elevation_makes_the_scale_follow()
    {
        var columns = Enumerable.Repeat(10.0, 80).Concat(Enumerable.Repeat(200.0, 20)).ToArray();
        Assert.True(ChartScalePolicy.RobustCeiling(columns) >= 200);
        Assert.Equal(5, ChartScalePolicy.RobustCeiling([])); // minimum, no division by nothing
    }

    [Fact]
    public void The_scale_grows_at_once_and_shrinks_only_after_a_hold()
    {
        var smoother = new ScaleSmoother();
        Assert.Equal(20, smoother.Next(20, TimeSpan.Zero));
        Assert.Equal(100, smoother.Next(100, TimeSpan.FromSeconds(1)));
        Assert.Equal(100, smoother.Next(20, TimeSpan.FromSeconds(2)));
        Assert.Equal(100, smoother.Next(20, TimeSpan.FromSeconds(4)));
        Assert.Equal(20, smoother.Next(20, TimeSpan.FromSeconds(5.1)));
    }

    [Fact]
    public void Several_failures_in_one_column_are_one_mark_with_their_count()
    {
        var points = Enumerable.Range(0, 5).Select(i => new ChartPoint(TimeSpan.FromMilliseconds(100 + i), null, ChartPointKind.Loss, Guid.Empty)).ToArray();
        var marker = Assert.Single(ChartDecimator.Decimate(points, TimeSpan.Zero, TimeSpan.FromSeconds(10), 100, TimeSpan.FromSeconds(1)).Markers);
        Assert.Equal(ChartMarkerKind.Loss, marker.Kind);
        Assert.Equal(5, marker.Count);
    }

    [Fact]
    public void The_available_range_tells_a_late_start_from_eviction()
    {
        var viewport = new ChartViewport();
        viewport.SetPeriod(TimeSpan.FromMinutes(10));
        var now = TimeSpan.FromMinutes(30);
        Assert.Equal("Data from 2 min only: monitoring started later.", viewport.AvailableRange(now, now - TimeSpan.FromMinutes(2)));
        Assert.Null(viewport.AvailableRange(now, TimeSpan.FromMinutes(1))); // 10 min within the 15 kept: complete

        viewport.SetPeriod(TimeSpan.FromHours(1));
        Assert.Contains("15 min", viewport.AvailableRange(now, TimeSpan.FromMinutes(1)), StringComparison.Ordinal); // evicted
    }

    // ----- View model: filters, events from the reads already made ---------------------------------------------------

    private readonly FakeClock _clock = new();
    private readonly PulseCore _core;
    private readonly ScriptedIpv4Reader _reader = new();
    private readonly ScriptedWifi _wifi = new();
    private Func<ProbeRequest, ProbeResponse> _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));

    public PulsatorIncidentTests()
    {
        _core = new PulseCore(_clock, new ManualTime(), new PulseCoreOptions { ManualScheduling = true });
        _reader.Set(Adapters.EthernetId, Snap4.Dhcp(Adapters.EthernetId, "192.0.2.37", "192.0.2.1"));
        _reader.Set(Adapters.WifiId, Snap4.Dhcp(Adapters.WifiId, "198.51.100.37", "198.51.100.1"));
        _wifi.Answer = Wifi();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _core.DisposeAsync();

    private PulsatorServices Services => new()
    {
        Pulse = _core,
        Adapters = () => [Adapters.Ethernet, Adapters.Wifi],
        Reader = _reader,
        Wireless = _wifi,
        Icmp = new FakeProbe(ProbeKind.Internet, (r, _) => Task.FromResult(_icmp(r))),
        Dns = FakeProbe.Responding(ProbeKind.Dns, 1),
        Confirm = _ => true,
        ReadInterval = TimeSpan.FromSeconds(1),
    };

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

    private async Task<PulsatorViewModel> Running(string adapter)
    {
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), adapter, Services);
        await Pump(pulsator, 3);
        pulsator.Play();
        await Pump(pulsator, 25);
        return pulsator;
    }

    [Fact]
    public async Task Hiding_a_series_changes_only_the_chart_and_is_saved()
    {
        using var pulsator = await Running(Adapters.EthernetId);
        var dispatches = _core.TotalDispatches;
        var points = pulsator.Gateway.Series.Count;
        pulsator.PlotGateway = false;
        Assert.False(pulsator.Gateway.IsPlotted);
        await Pump(pulsator, 20);
        Assert.True(pulsator.Gateway.Series.Count > points); // still monitored and recorded
        Assert.True(_core.TotalDispatches > dispatches);
        Assert.False(pulsator.NothingPlotted);
        pulsator.PlotUpstream = false;
        pulsator.PlotInternet = false;
        Assert.True(pulsator.NothingPlotted); // the chart shows its empty state; events stay

        var restored = PulsatorViewModel.FromJson(JsonNode.Parse(pulsator.ToJson().ToJsonString()), Services);
        Assert.NotNull(restored);
        Assert.False(restored!.Upstream.IsPlotted);
        Assert.False(restored.Gateway.IsPlotted);
        restored.Dispose();

        var legacy = pulsator.ToJson();
        legacy.Remove("plotted"); // m3 state: all three shown
        using var old = PulsatorViewModel.FromJson(legacy, Services)!;
        Assert.True(old.Gateway.IsPlotted && old.Upstream.IsPlotted && old.Internet.IsPlotted);
    }

    [Fact]
    public async Task Link_loss_from_the_existing_read_becomes_an_incident()
    {
        using var pulsator = await Running(Adapters.EthernetId);
        var reads = _reader.Reads;
        _reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        await Pump(pulsator, 25);
        _reader.Set(Adapters.EthernetId, Snap4.Dhcp(Adapters.EthernetId, "192.0.2.37", "192.0.2.1"));
        await Pump(pulsator, 40);

        var all = pulsator.Events.All();
        Assert.Contains(all, e => e.Kind == ChartEventKind.LinkDown && e.Interface == "Ethernet");
        Assert.Contains(all, e => e.Kind == ChartEventKind.LinkUp);
        Assert.Contains(pulsator.Incidents, i => i.Events.Any(e => e.Kind == ChartEventKind.LinkDown));
        Assert.True(pulsator.HasIncidents);
        Assert.Contains(pulsator.IncidentLines, l => l.Contains("Ethernet link loss", StringComparison.Ordinal));
        Assert.InRange(_reader.Reads - reads, 4, 12); // the same ~1 s read cadence: no extra polling
    }

    [Fact]
    public async Task Wifi_events_come_from_the_wlan_read_of_a_wifi_pulsator_only()
    {
        using var pulsator = await Running(Adapters.WifiId);
        _wifi.Answer = Wifi(bssid: "02:00:00:00:00:09");
        await Pump(pulsator, 20);
        Assert.Contains(pulsator.Events.All(), e => e.Kind == ChartEventKind.WifiChange && e.Text.StartsWith("Access point changed", StringComparison.Ordinal));

        Assert.True(_wifi.Reads > 0);
        var wifiReads = _wifi.Reads;
        using var wired = await Running(Adapters.EthernetId);
        await Pump(wired, 20);
        Assert.Equal(wifiReads, _wifi.Reads); // a wired Pulsator never reads WLAN attributes
        Assert.DoesNotContain(wired.Events.All(), e => e.Kind is ChartEventKind.WifiChange or ChartEventKind.WifiConnected or ChartEventKind.WifiDisconnected);
        pulsator.Stop();
        await Pump(pulsator, 5); // a read in flight may finish
        var afterStop = _wifi.Reads;
        await Pump(pulsator, 20);
        Assert.Equal(afterStop, _wifi.Reads); // stopped: no WLAN reads
    }

    [Fact]
    public async Task A_measured_failure_event_carries_probe_protocol_and_the_failed_count()
    {
        using var pulsator = await Running(Adapters.EthernetId);
        _icmp = r => r.Context.Target == "1.1.1.1" ? ProbeResponse.Timeout : ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(pulsator, 30);
        _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(pulsator, 20);

        var all = pulsator.Events.All();
        var failure = Assert.Single(all, e => e.Kind == ChartEventKind.Failure && e.Probe == "Internet");
        Assert.Equal("Internet", failure.Probe);
        Assert.Equal("ICMP", failure.Protocol);
        Assert.Equal("measured ICMP echo", failure.Evidence);
        var recovery = Assert.Single(all, e => e.Kind == ChartEventKind.Recovery && e.Probe == "Internet");
        Assert.True(recovery.Count >= 1);
        Assert.Contains($"after {recovery.Count} failed attempt", recovery.Detail, StringComparison.Ordinal);
        Assert.Contains(pulsator.Incidents, i => i.Affected.SequenceEqual(["Internet"]) && !i.IsOpen);
    }
}
