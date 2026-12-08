using System.Net;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.Probes;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.4.1 — Probe Launcher / Probe Manager read model over a manual Pulse Core (fake clock): row mapping, real
/// dispatch emissions (coalesced, never replayed), pause precedence and command scope, stable identity, and no probe
/// created by any view lifecycle.
/// </summary>
public sealed class ProbeMonitorTests : IAsyncLifetime
{
    private readonly FakeClock _clock = new();
    private readonly PulseCore _core;
    private readonly List<string> _questions = [];
    private bool _answer = true;
    private int _calls;
    private bool _hang;

    public ProbeMonitorTests()
    {
        _core = new PulseCore(_clock, new ManualTime(), new PulseCoreOptions { ManualScheduling = true });
        Probe = new FakeProbe(ProbeKind.Internet, async (_, token) =>
        {
            Interlocked.Increment(ref _calls);
            if (_hang)
            {
                await Task.Delay(Timeout.Infinite, token);
            }

            return ProbeResponse.Success(TimeSpan.FromMilliseconds(7));
        });
        Monitor = new ProbeMonitorViewModel(_core, q =>
        {
            _questions.Add(q);
            return _answer;
        });
    }

    private FakeProbe Probe { get; }

    private ProbeMonitorViewModel Monitor { get; }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _core.DisposeAsync();

    private PulseLease Subscribe(string id, string target = "1.1.1.1", string adapter = "{ETH}", PulseRouteRequirement route = PulseRouteRequirement.Automatic) =>
        _core.Subscribe(new PulseSubscription
        {
            ConsumerId = id,
            ConsumerName = "Consumer " + id,
            Purpose = "test",
            Probe = new PulseProbeDefinition
            {
                Protocol = ProbeProtocol.IcmpEcho,
                ContextKind = ProbeKind.Internet,
                AdapterId = adapter,
                AdapterName = adapter == "{ETH}" ? "Ethernet" : "Wi-Fi",
                SourceAddress = IPAddress.Parse("10.0.0.2"),
                Target = target,
                Timeout = TimeSpan.FromSeconds(1),
                Transport = Probe,
            },
            Interval = TimeSpan.FromSeconds(1),
            Route = route,
        });

    /// <summary>Advances one second and sends what is due.</summary>
    private void Second(int count = 1)
    {
        for (var i = 0; i < count; i++)
        {
            _clock.Elapsed += TimeSpan.FromSeconds(1);
            _core.RunDue();
        }
    }

    [Fact]
    public void One_row_per_physical_stream_with_its_consumers()
    {
        Subscribe("classic:internet");
        Subscribe("ip:a");
        Subscribe("ip:b");
        Subscribe("ip:wifi", adapter: "{WIFI}");
        Monitor.Attach();

        Assert.Equal(2, Monitor.Rows.Count);
        var shared = Monitor.Rows.Single(r => r.Interface == "Ethernet");
        Assert.Equal(3, shared.ConsumerCount);
        Assert.Equal(new[] { "classic:internet", "ip:a", "ip:b" }, shared.Consumers.Select(c => c.ConsumerId));
        Assert.Equal("ICMP", shared.Protocol);
        Assert.Equal("3 consumers", shared.ConsumerText);
        Assert.Equal(2, Monitor.StreamCount);
        Assert.Equal(4, Monitor.ConsumerCount);
        Assert.Equal(new[] { "All", "Ethernet", "Wi-Fi" }, Monitor.InterfaceChoices);
    }

    [Fact]
    public void Emissions_follow_real_dispatches_coalesced_and_are_never_replayed()
    {
        Subscribe("a");
        Subscribe("b"); // shared: one dispatch per slot, one emission
        Monitor.Attach();
        var row = Assert.Single(Monitor.Rows);
        Assert.Equal(0, row.Emissions);

        _core.RunDue();
        Monitor.Refresh();
        Assert.Equal(1, row.Emissions);

        Second(3);              // three dispatches between two refreshes …
        Monitor.Refresh();
        Assert.Equal(2, row.Emissions); // … one coalesced pulse, no backlog
        Assert.Equal(4, row.Snapshot.Dispatches);

        Monitor.Detach();
        Second(5);
        Monitor.Attach();       // reopening: current state only
        Assert.Equal(2, row.Emissions);
        Monitor.Refresh();
        Assert.Equal(2, row.Emissions);
    }

    [Fact]
    public void Refused_paused_or_suspended_streams_never_glow()
    {
        Subscribe("a");
        Monitor.Attach();
        var row = Assert.Single(Monitor.Rows);
        _core.PauseAll();
        Second(3);
        Monitor.Refresh();
        Assert.Equal(0, row.Emissions);
        Assert.Equal(ProbeResultKind.Suspended, row.ResultKind);
        Assert.False(row.IsRecentlyActive);

        _core.ResumeAll();
        _core.SuspendStream(row.StreamId);
        Second(3);
        Monitor.Refresh();
        Assert.Equal(0, row.Emissions);
        Assert.Equal(0, _calls);
    }

    [Fact]
    public void A_dispatch_without_an_answer_is_never_shown_as_a_success()
    {
        _hang = true;
        Subscribe("a");
        Monitor.Attach();
        _core.RunDue();
        Monitor.Refresh();

        var row = Assert.Single(Monitor.Rows);
        Assert.Equal(1, row.Emissions);              // dispatched: it glows …
        Assert.Equal(ProbeResultKind.Idle, row.ResultKind); // … but no result yet
        Assert.Equal("waiting for the first result", row.LastResult);
    }

    [Fact]
    public void Monitor_and_views_never_create_probes_or_subscriptions()
    {
        Monitor.Attach();
        Monitor.Refresh();
        Monitor.SearchText = "x";
        Monitor.ProtocolFilter = "DNS";
        Monitor.Detach();
        Monitor.Refresh(rowsToo: false);
        var launcher = new ProbeLauncherViewModel(Monitor);
        launcher.LoadPresentation(floating: true, recalled: false, hidden: true, minimized: false);
        launcher.Show(activate: false);
        launcher.Hide();
        launcher.Show(activate: false);
        launcher.IsMinimized = true;

        var snapshot = _core.GetSnapshot();
        Assert.Empty(snapshot.Streams);
        Assert.Equal(0, snapshot.Consumers);
        Assert.Equal(0, _core.TotalDispatches);
        Assert.Equal(ProbeEngineKind.Idle, Monitor.EngineKind); // idle is normal, not a fault
    }

    [Fact]
    public void Global_pause_asks_with_its_scope_resume_never_asks_and_keeps_other_pause_levels()
    {
        Subscribe("a");
        Subscribe("other", target: "8.8.8.8");
        Monitor.Attach();
        Second();
        Monitor.Refresh();
        var suspended = Monitor.Rows.Single(r => r.Target == "8.8.8.8");
        Monitor.ToggleSuspend(suspended); // one consumer: no question

        _answer = false;
        Monitor.TogglePauseAll();
        Assert.False(_core.IsPaused);     // declined: nothing changed
        Assert.Contains("1 probe stream(s)", Assert.Single(_questions), StringComparison.Ordinal);

        _answer = true;
        Monitor.TogglePauseAll();
        Assert.True(_core.IsPaused);
        Assert.Equal(ProbeEngineKind.Paused, Monitor.EngineKind);
        Assert.Equal("Resume all monitoring", Monitor.PauseAllLabel);

        Monitor.TogglePauseAll();           // resume: no question
        Assert.Equal(2, _questions.Count);
        Assert.False(_core.IsPaused);
        Assert.True(Monitor.Rows.Single(r => r.Target == "8.8.8.8").IsSuspended); // global resume never resumes it
    }

    [Fact]
    public void Suspending_a_shared_stream_states_its_consumers_and_consumer_pause_stays_subscribed()
    {
        Subscribe("classic:internet");
        var ip = Subscribe("ip:a");
        Monitor.Attach();
        var row = Assert.Single(Monitor.Rows);

        _answer = false;
        Monitor.ToggleSuspend(row);
        Assert.False(row.IsSuspended);
        Assert.Contains("2 consumers", Assert.Single(_questions), StringComparison.Ordinal);

        var consumer = row.Consumers.Single(c => c.ConsumerId == "ip:a");
        Monitor.ToggleConsumer(consumer);
        Assert.True(ip.IsPaused);
        Assert.Single(_questions);                        // consumer pause: no question
        Assert.Equal(2, row.ConsumerCount);               // still subscribed
        Assert.Equal(PulseStreamState.Active, row.State); // the stream continues for the other consumer
        Assert.Equal("Resume consumer", row.Consumers.Single(c => c.ConsumerId == "ip:a").PauseLabel);

        Monitor.ToggleConsumer(row.Consumers.Single(c => c.ConsumerId == "ip:a"));
        Assert.False(ip.IsPaused);
    }

    [Fact]
    public async Task Rows_keep_their_identity_and_selection_while_consumers_change_and_disappear_when_released()
    {
        var a = Subscribe("a");
        Monitor.Attach();
        var row = Assert.Single(Monitor.Rows);
        Monitor.Selected = row;

        var b = Subscribe("b");
        Monitor.Refresh();
        Assert.Same(row, Assert.Single(Monitor.Rows));
        Assert.Same(row, Monitor.Selected);
        Assert.Equal(2, row.ConsumerCount);

        await b.ReleaseAsync();
        Monitor.Refresh();
        Assert.Same(row, Assert.Single(Monitor.Rows));
        Assert.Equal("a", Assert.Single(row.Consumers).ConsumerId); // released consumer: gone, not "stopped"

        await a.ReleaseAsync();
        Monitor.Refresh();
        Assert.Empty(Monitor.Rows); // released stream: no fictional stopped row
        Assert.Null(Monitor.Selected);
    }

    [Fact]
    public void Filters_keep_first_seen_order_and_the_compact_list_is_bounded()
    {
        for (var i = 0; i < 9; i++)
        {
            Subscribe("c" + i, target: "10.1.1." + i, adapter: i % 2 == 0 ? "{ETH}" : "{WIFI}");
        }

        Monitor.Attach();
        Assert.Equal(9, Monitor.Rows.Count);
        Assert.Equal(ProbeMonitorViewModel.CompactRowLimit, Monitor.CompactRows.Count);
        Assert.Equal(3, Monitor.MoreCount);
        Assert.Equal("+3 more — open Probe Manager", Monitor.MoreText);

        Monitor.InterfaceFilter = "Wi-Fi";
        Assert.Equal(4, Monitor.FilteredRows.Count);
        Assert.Equal(Monitor.FilteredRows.OrderBy(r => r.Order), Monitor.FilteredRows);
        Monitor.InterfaceFilter = ProbeMonitorViewModel.AllFilter;
        Monitor.SearchText = "c3";      // consumer id
        Assert.Equal("10.1.1.3", Assert.Single(Monitor.FilteredRows).Target);
        Monitor.SearchText = string.Empty;
        Monitor.StateFilter = "suspended";
        Assert.Empty(Monitor.FilteredRows);
    }

    [Fact]
    public void Probe_launcher_opens_in_its_window_and_docks_through_the_common_path()
    {
        // 6.5-r3 (authorized behaviour change): the Probe Launcher was window-only (6.4.1); it is now dockable like every
        // module. Its default presentation is unchanged: a detached window.
        var launcher = new ProbeLauncherViewModel(Monitor);
        launcher.LoadPresentation(floating: true, recalled: false, hidden: true, minimized: false);
        Assert.True(launcher.IsHidden); // hidden by default

        launcher.SetMode(compact: false); // even with the Workspace expanded …
        launcher.Show(activate: false);
        Assert.True(launcher.IsWindowed); // … a detached launcher shows in its window
        Assert.True(launcher.CanDock);
        Assert.True(launcher.DockCommand.CanExecute(null));

        var docked = false;
        launcher.DockRequested += (_, _) => docked = true;
        launcher.ToggleDockCommand.Execute(null);
        Assert.True(docked);
        Assert.True(launcher.IsDockedPresentation);

        DockZone? moved = null;
        launcher.MoveRequested += (_, zone) => moved = zone;
        launcher.MoveTo(DockZone.Left);
        Assert.Equal(DockZone.Left, moved);

        launcher.ToggleDockCommand.Execute(null); // Detach: back to its window
        Assert.True(launcher.IsWindowed);
    }

    [Fact]
    public async Task Main_dock_icon_toggles_the_probe_launcher_without_touching_pulse_core()
    {
        await using var harness = new Harness();
        var vm = harness.ViewModel;
        Assert.False(vm.IsProbeLauncherOpen);
        Assert.DoesNotContain(vm.ProbeLauncher, vm.OpenModules);
        var before = vm.Pulse.GetSnapshot();

        vm.ToggleProbeLauncherCommand.Execute(null);
        Assert.Contains(vm.ProbeLauncher, vm.OpenModules);
        Assert.True(vm.ProbeLauncher.IsVisiblyPresented);
        Assert.False(vm.IsWorkspaceVisible && vm.ProbeLauncher.IsDockedPresentation);

        vm.ToggleProbeLauncherCommand.Execute(null);
        Assert.True(vm.ProbeLauncher.IsHidden);
        vm.ProbeLauncher.CloseCommand.Execute(null);
        Assert.DoesNotContain(vm.ProbeLauncher, vm.OpenModules);

        var after = vm.Pulse.GetSnapshot();
        Assert.Equal(before.Consumers, after.Consumers);
        Assert.Equal(before.Streams.Count, after.Streams.Count);
        Assert.Equal(before.TotalDispatches, after.TotalDispatches);
    }

    [Fact]
    public void The_simple_orbit_draws_at_most_twelve_satellites_and_counts_the_rest()
    {
        // r5.2: one satellite per physical shared stream, bounded; the remaining streams are counted, never hidden.
        for (var i = 1; i <= 14; i++)
        {
            Subscribe("c" + i, "10.9.0." + i);
        }

        Monitor.Attach();
        Monitor.Refresh();

        Assert.Equal(ProbeMonitorViewModel.OrbitLimit, Monitor.OrbitRows.Count);
        Assert.Equal(2, Monitor.OrbitMoreCount);
        Assert.Contains("+2", Monitor.OrbitMoreText, StringComparison.Ordinal);
        Assert.Equal(14, Monitor.Rows.Count);
        Assert.Equal(0, _core.TotalDispatches); // drawing the orbit sends nothing
    }

    [Fact]
    public void Satellites_keep_their_stream_identity_and_target_label_across_refreshes()
    {
        // r5.2.1: each satellite carries its own target label; a refresh never swaps or invents satellites.
        Subscribe("a", "10.9.1.1");
        Subscribe("b", "10.9.1.2");
        Subscribe("c", "10.9.1.3");
        Monitor.Attach();
        Monitor.Refresh();
        var first = Monitor.OrbitRows.ToList();

        Monitor.Refresh();
        Monitor.Refresh();

        Assert.Equal(first, Monitor.OrbitRows); // same row objects, same order
        Assert.Equal(new[] { "10.9.1.1", "10.9.1.2", "10.9.1.3" }, Monitor.OrbitRows.Select(r => r.Target).Order(StringComparer.Ordinal));
        Assert.Equal(0, Monitor.OrbitMoreCount);
        Assert.Equal(0, _core.TotalDispatches);
    }
}
