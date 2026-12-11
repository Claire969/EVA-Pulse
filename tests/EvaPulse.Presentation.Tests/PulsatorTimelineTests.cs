using System.Net;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Statistics;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.5-m3 — Pulsator visual refit and timeline (view-model and pure parts): one live instance for Simple /
/// Advanced, measured jitter / loss series, viewport (Live / Freeze / pan / zoom / retention), real events, measured
/// health separate from alerts, notification settings, per-mode sizing, no extra dispatch. Fake clock and transports.
/// </summary>
public sealed class PulsatorTimelineTests : IAsyncLifetime
{
    private const string Eth = Adapters.EthernetId;
    private readonly FakeClock _clock = new();
    private readonly PulseCore _core;
    private readonly ScriptedIpv4Reader _reader = new();
    private Func<ProbeRequest, ProbeResponse> _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));

    public PulsatorTimelineTests()
    {
        _core = new PulseCore(_clock, new ManualTime(), new PulseCoreOptions { ManualScheduling = true });
        _reader.Set(Eth, Snap4.Dhcp(Eth));
    }

    private PulsatorServices Services => new()
    {
        Pulse = _core,
        Adapters = () => [Adapters.Ethernet, Adapters.Wifi],
        Reader = _reader,
        Icmp = new FakeProbe(ProbeKind.Internet, (r, _) => Task.FromResult(_icmp(r))),
        Dns = FakeProbe.Responding(ProbeKind.Dns, 1),
        Confirm = _ => true,
        ReadInterval = TimeSpan.FromSeconds(1),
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

    private async Task<PulsatorViewModel> Running()
    {
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        await Pump(pulsator, 3);
        pulsator.Play();
        await Pump(pulsator, 20);
        return pulsator;
    }

    // ----- One live instance --------------------------------------------------------------------------------------

    [Fact]
    public async Task Switching_modes_changes_only_the_presentation()
    {
        using var pulsator = await Running();
        pulsator.Internet.EditCommand.Execute(null);
        pulsator.Internet.EditLabel = "Draft label"; // an open edit survives the switch
        var consumers = _core.GetSnapshot().Streams.SelectMany(s => s.Consumers).Select(c => c.ConsumerId).OrderBy(x => x).ToArray();
        var context = pulsator.Internet.Series.ContextId;
        var points = pulsator.Internet.Series.Count;
        var dispatches = _core.TotalDispatches;
        pulsator.FreezeCommand.Execute(null);

        foreach (var mode in new[] { ModulePresentationMode.Advanced, ModulePresentationMode.Simple, ModulePresentationMode.Advanced })
        {
            pulsator.PresentationMode = mode;
            pulsator.Tick();
        }

        Assert.Equal(consumers, _core.GetSnapshot().Streams.SelectMany(s => s.Consumers).Select(c => c.ConsumerId).OrderBy(x => x).ToArray());
        Assert.Equal(context, pulsator.Internet.Series.ContextId);
        Assert.Equal(points, pulsator.Internet.Series.Count);
        Assert.Equal(dispatches, _core.TotalDispatches); // no probe sent by a view change
        Assert.Equal(PulsatorRunState.Running, pulsator.RunState);
        Assert.True(pulsator.Internet.IsEditing);
        Assert.Equal("Draft label", pulsator.Internet.EditLabel);
        Assert.True(pulsator.IsFrozen);
    }

    [Fact]
    public async Task Sizing_and_metrics_follow_the_mode()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        var changes = 0;
        pulsator.MetricsChanged += (_, _) => changes++;

        Assert.False(pulsator.Sizing.StretchHeight);
        // m3.2 (authorized: Kura reversed the m3 ultra-mini size; Eva's targets ≈ 300–330 × 190–220 DIP)
        Assert.InRange(pulsator.Metrics.PreferredWidth, 300, 330);
        Assert.InRange(pulsator.Metrics.PreferredHeight, 190, 220);
        pulsator.PresentationMode = ModulePresentationMode.Advanced;

        Assert.True(pulsator.Sizing.StretchHeight);
        Assert.True(pulsator.Metrics.MinWidth >= 400);
        Assert.InRange(pulsator.Metrics.PreferredWidth, 620, 680); // m3.2: the graph deserves space
        Assert.InRange(pulsator.Metrics.PreferredHeight, 420, 480);
        Assert.Equal(1, changes);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_global_mode_switch_reaches_pulsators_without_touching_monitoring()
    {
        await using var h = new Harness(adapters: [Adapters.Ethernet]);
        var pulsator = h.ViewModel.AddPulsator(Eth);
        pulsator.Play();
        var run = pulsator.RunState;

        h.ViewModel.SetAllModes(ModulePresentationMode.Advanced); // the Dock's global switch (its command is enabled by the UI tick)
        Assert.True(pulsator.IsAdvanced);
        h.ViewModel.SetAllModes(ModulePresentationMode.Simple);
        Assert.True(pulsator.IsSimple);
        Assert.Equal(run, pulsator.RunState);
    }

    // ----- Measured metrics ------------------------------------------------------------------------------------------

    private static ChartPoint Ok(double s, double ms, Guid c) => new(TimeSpan.FromSeconds(s), ms, ChartPointKind.Success, c);

    private static ChartPoint Lost(double s, Guid c) => new(TimeSpan.FromSeconds(s), null, ChartPointKind.Loss, c);

    private static ChartPoint Local(double s, Guid c) => new(TimeSpan.FromSeconds(s), null, ChartPointKind.LocalError, c);

    [Fact]
    public void Jitter_uses_consecutive_answers_only()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var points = new[] { Ok(1, 10, a), Ok(2, 14, a), Lost(3, a), Ok(4, 30, a), Ok(5, 31, a), Ok(9, 50, a), Ok(10, 52, b), Ok(11, 51, b) };

        var jitter = ChartMetrics.Derive(points, ChartMetric.Jitter, TimeSpan.FromSeconds(1.5));

        Assert.Equal(new[] { 4.0, 1.0, 1.0 }, jitter.Select(p => p.RttMs!.Value).ToArray());
        Assert.Equal(new[] { 2.0, 5.0, 11.0 }, jitter.Select(p => p.Time.TotalSeconds).ToArray()); // none across loss, gap or context
    }

    [Fact]
    public void Loss_counts_measured_attempts_of_a_10s_window_per_context()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var points = new[] { Ok(1, 5, a), Lost(2, a), Local(3, a), Ok(4, 5, a), Ok(20, 5, a), Lost(21, b) };

        var loss = ChartMetrics.Derive(points, ChartMetric.Loss, TimeSpan.FromSeconds(2));

        Assert.Equal(new[] { 0.0, 50.0, 100.0 / 3, 0.0, 100.0 }, loss.Select(p => p.RttMs!.Value).ToArray(), new ToleranceComparer());
        Assert.DoesNotContain(loss, p => p.Time == TimeSpan.FromSeconds(3)); // local error: not a measured attempt
        Assert.Equal(b, loss[^1].ContextId); // a new context starts a new window (100 %, not 2 / 6)
    }

    [Fact]
    public void A_single_jitter_spike_survives_downsampling()
    {
        var c = Guid.NewGuid();
        var points = Enumerable.Range(0, 3600).Select(i => Ok(i * 0.1, i == 1800 ? 400 : 10, c)).ToArray();
        var jitter = ChartMetrics.Derive(points, ChartMetric.Jitter, TimeSpan.FromSeconds(0.3));

        var decimated = ChartDecimator.Decimate(jitter, TimeSpan.Zero, TimeSpan.FromSeconds(360), 200, TimeSpan.FromSeconds(0.3));

        Assert.Equal(390, decimated.MaximumMs);
        Assert.True(decimated.Columns.Count <= 200 * 2); // bounded by the pixel width, not by the 3 600 samples
    }

    // ----- Viewport ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Freeze_holds_the_range_while_time_goes_on_and_live_returns()
    {
        var viewport = new ChartViewport();
        var now = TimeSpan.FromMinutes(20);
        viewport.SetPeriod(TimeSpan.FromMinutes(5));
        Assert.Equal((TimeSpan.FromMinutes(15), now), viewport.Range(now));

        viewport.Freeze(now);
        Assert.Equal((TimeSpan.FromMinutes(15), now), viewport.Range(now + TimeSpan.FromMinutes(3)));

        viewport.Previous(now + TimeSpan.FromMinutes(3));
        Assert.Equal(TimeSpan.FromMinutes(17.5), viewport.Range(now + TimeSpan.FromMinutes(3)).End);
        viewport.Next(now + TimeSpan.FromMinutes(3)); // 20
        viewport.Next(now + TimeSpan.FromMinutes(3)); // 22.5
        Assert.False(viewport.IsLive);
        viewport.Next(now + TimeSpan.FromMinutes(3)); // would pass now
        Assert.True(viewport.IsLive); // reaching now returns to Live

        viewport.ZoomOut();
        Assert.Equal(TimeSpan.FromMinutes(10), viewport.Period);
        viewport.ZoomIn();
        viewport.ZoomIn();
        Assert.Equal(TimeSpan.FromMinutes(1), viewport.Period);
    }

    [Fact]
    public void One_hour_is_a_view_honest_about_the_15_minutes_kept()
    {
        var viewport = new ChartViewport();
        viewport.SetPeriod(TimeSpan.FromHours(1));
        var now = TimeSpan.FromHours(2);

        Assert.Equal(now - TimeSpan.FromMinutes(15), viewport.Retained(now).Start);
        Assert.Contains("15 min", viewport.RetentionNote(now), StringComparison.Ordinal);
        Assert.Null(new ChartViewport().RetentionNote(now)); // 1 min: nothing to say

        viewport.Freeze(now);
        Assert.Contains("older than the 15 min", viewport.RetentionNote(now + TimeSpan.FromHours(2)), StringComparison.Ordinal); // aged out
    }

    [Fact]
    public async Task Freeze_is_not_pause_and_timeline_actions_send_nothing()
    {
        using var pulsator = await Running();
        var dispatches = _core.TotalDispatches;

        pulsator.FreezeCommand.Execute(null);
        pulsator.Metric = ChartMetric.Loss;
        pulsator.PeriodChoice = "1h";
        pulsator.PreviousCommand.Execute(null);
        Assert.Equal(dispatches, _core.TotalDispatches);
        Assert.Equal(PulsatorRunState.Running, pulsator.RunState); // monitoring continues

        var frozenEnd = pulsator.RangeEnd;
        await Pump(pulsator, 20);
        Assert.True(_core.TotalDispatches > dispatches); // history keeps growing
        Assert.Equal(frozenEnd, pulsator.RangeEnd); // the view does not move
        Assert.StartsWith("Frozen", pulsator.RangeText, StringComparison.Ordinal);

        pulsator.Pause();
        Assert.True(pulsator.IsFrozen); // Pause does not touch the view, nor Live the monitoring
        pulsator.LiveCommand.Execute(null);
        Assert.Equal(PulsatorRunState.Paused, pulsator.RunState);
        Assert.Equal(pulsator.ChartNow, pulsator.RangeEnd);
    }

    // ----- Events -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Events_come_only_from_real_observations()
    {
        using var pulsator = await Running();
        Assert.Equal(1, pulsator.Events.Count); // "Started by the user" only: starting is not a context change

        pulsator.Pause();
        pulsator.Play();
        _reader.Set(Eth, Snap4.Dhcp(Eth, "192.168.77.38"));
        await Pump(pulsator, 30);
        _core.NotifySystemSuspending();
        _core.NotifySystemResumed();
        await Pump(pulsator, 2);

        var all = pulsator.Events.Between(TimeSpan.Zero, TimeSpan.MaxValue);
        Assert.Equal(3, all.Count(e => e.Kind == ChartEventKind.UserAction)); // start, pause, resume
        // m3.1: the address change is now a typed configuration event from the interface observation (m3: generic context change)
        Assert.Single(all, e => e.Kind == ChartEventKind.ConfigChange && e.Text == "IPv4 address changed");
        Assert.Equal(2, all.Count(e => e.Kind == ChartEventKind.Sleep));
        Assert.DoesNotContain(all, e => e.Kind is ChartEventKind.Failure or ChartEventKind.Recovery); // nothing failed
    }

    [Fact]
    public async Task Measured_failure_and_recovery_are_marked_once_each()
    {
        using var pulsator = await Running();
        _icmp = r => r.Context.Target == "1.1.1.1" ? ProbeResponse.Timeout : ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(pulsator, 20);
        _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(pulsator, 20);

        var all = pulsator.Events.Between(TimeSpan.Zero, TimeSpan.MaxValue);
        Assert.Single(all, e => e.Kind == ChartEventKind.Failure && e.Text.StartsWith("Internet", StringComparison.Ordinal));
        Assert.Single(all, e => e.Kind == ChartEventKind.Recovery && e.Text.StartsWith("Internet", StringComparison.Ordinal));
    }

    [Fact]
    public void The_event_log_is_bounded()
    {
        var log = new ChartEventLog();
        for (var i = 0; i < ChartEventLog.Capacity + 50; i++)
        {
            log.Add(new ChartEvent(TimeSpan.FromSeconds(i), ChartEventKind.UserAction, "x"));
        }

        Assert.Equal(ChartEventLog.Capacity, log.Count);
        Assert.Empty(log.Between(TimeSpan.Zero, TimeSpan.FromSeconds(49)));
    }

    // ----- Health and notifications ------------------------------------------------------------------------------

    [Fact]
    public async Task Measured_health_does_not_depend_on_alerts()
    {
        using var pulsator = await Running();
        Assert.False(pulsator.Internet.Config.Alerts.Enabled);
        Assert.Equal(PulsatorHealth.Healthy, pulsator.Internet.Health);

        _icmp = r => r.Context.Target == "1.1.1.1" ? ProbeResponse.Timeout : ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(pulsator, 10);
        Assert.Equal(PulsatorHealth.Failed, pulsator.Internet.Health); // alerts off: still failed
        Assert.Equal(PulsatorAlertLevel.None, pulsator.Internet.AlertLevel);

        _icmp = _ => ProbeResponse.Success(TimeSpan.FromMilliseconds(6));
        await Pump(pulsator, 10);
        Assert.Equal(PulsatorHealth.Degraded, pulsator.Internet.Health); // answering, failures in the last 60 s
        Assert.Contains("recent failures", pulsator.Internet.HealthText, StringComparison.Ordinal);
        Assert.Equal(PulsatorHealth.Healthy, pulsator.Gateway.Health);

        pulsator.Stop();
        Assert.Equal(PulsatorHealth.Inactive, pulsator.Internet.Health);
        Assert.Equal("—", pulsator.InternetLatencyText);
    }

    [Fact]
    public void Notifications_are_opt_in_and_persist()
    {
        Assert.False(PulsatorAlertSettings.Off.HasNotifications);
        var settings = new PulsatorAlertSettings { Enabled = true, Sound = true, Flash = true, Shake = true, NotifyRecovery = true };
        Assert.True(settings.HasNotifications);
        Assert.Equal(settings, PulsatorAlertSettings.FromJson(settings.ToJson()));
        Assert.False((settings with { Enabled = false }).HasNotifications); // never without alerts on

        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services);
        pulsator.Internet.EditCommand.Execute(null);
        pulsator.Internet.EditAlerts = true;
        pulsator.Internet.EditSound = true;
        pulsator.Internet.EditRecovery = true;
        Assert.True(pulsator.Internet.ApplyEdit());
        Assert.True(pulsator.Internet.Config.Alerts.Sound);
        Assert.False(pulsator.Internet.Config.Alerts.Flash);
        Assert.True(pulsator.Internet.Config.Alerts.NotifyRecovery);
    }

    [Fact]
    public async Task Simple_data_is_the_internet_probe_only_and_lifeline_is_60s()
    {
        _icmp = r => r.Context.Target == "1.1.1.1" ? ProbeResponse.Success(TimeSpan.FromMilliseconds(30)) : ProbeResponse.Success(TimeSpan.FromMilliseconds(2));
        using var pulsator = await Running();

        Assert.Equal("30 ms", pulsator.InternetLatencyText); // never an average of the three paths
        Assert.Equal(TimeSpan.FromSeconds(60), pulsator.LifelineSpan);
        using (var stopped = new PulsatorViewModel(Guid.NewGuid(), Eth, Services))
        {
            Assert.Equal("▶", stopped.TogglePlayGlyph);
        }

        Assert.Equal("❚❚", pulsator.TogglePlayGlyph);
        pulsator.TogglePlayCommand.Execute(null);
        Assert.Equal(PulsatorRunState.Paused, pulsator.RunState);
    }

    private sealed class ToleranceComparer : IEqualityComparer<double>
    {
        public bool Equals(double x, double y) => Math.Abs(x - y) < 0.001;

        public int GetHashCode(double obj) => 0;
    }
}
