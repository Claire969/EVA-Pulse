using System.Net;
using System.Text.Json.Nodes;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>Phase 6.2 rev. 2: refresh timing (fake monotonic clock).</summary>
public sealed class RefreshSchedulerTests
{
    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void First_read_starts_immediately_then_stable_cadence()
    {
        var s = new RefreshScheduler();

        Assert.True(s.TryStart(Ms(0), out var g));
        Assert.False(s.TryStart(Ms(10), out _)); // never two reads at once
        Assert.True(s.Complete(g));
        Assert.False(s.TryStart(Ms(500), out _));
        Assert.True(s.TryStart(RefreshScheduler.StableInterval, out _));
    }

    [Fact]
    public void Notifications_are_coalesced_into_one_read_after_the_short_delay()
    {
        var s = new RefreshScheduler();
        s.TryStart(Ms(150), out var g);
        s.Complete(g);

        s.Notify(Ms(200));
        s.Notify(Ms(220));
        s.Notify(Ms(250));

        Assert.False(s.TryStart(Ms(300), out _)); // one read 150 ms after the first notification, not one per notification
        Assert.True(s.TryStart(Ms(200) + RefreshScheduler.CoalesceDelay, out g));
        s.Complete(g);
        Assert.Equal(Ms(250), s.LastNotification);
    }

    [Fact]
    public void After_a_change_reads_are_fast_then_return_to_the_stable_cadence()
    {
        var s = new RefreshScheduler();
        s.Notify(Ms(0));
        Assert.True(s.TryStart(RefreshScheduler.CoalesceDelay, out var g));
        s.Complete(g);

        var t = RefreshScheduler.CoalesceDelay + RefreshScheduler.FastInterval;
        Assert.True(s.TryStart(t, out g));
        s.Complete(g);

        var late = RefreshScheduler.FastWindow + TimeSpan.FromSeconds(5);
        Assert.True(s.TryStart(late, out g));
        s.Complete(g);
        Assert.False(s.TryStart(late + RefreshScheduler.FastInterval, out _));
        Assert.True(s.TryStart(late + RefreshScheduler.StableInterval, out _));
    }

    [Fact]
    public void Results_started_before_a_rebind_are_discarded()
    {
        var s = new RefreshScheduler();
        s.TryStart(Ms(0), out var old);

        s.Rebind(Ms(50));

        Assert.False(s.Complete(old));
        Assert.True(s.TryStart(Ms(60), out var fresh));
        Assert.True(s.Complete(fresh));
    }
}

/// <summary>Phase 6.2 rev. 2: ping dot, write gate, DNS flush coordination.</summary>
public sealed class IpPartsTests
{
    [Fact]
    public void Ping_dot_follows_the_recent_results()
    {
        var p = new PingTracker();
        Assert.Equal(PingDot.Stopped, p.Dot);

        p.Start();
        Assert.Equal(PingDot.Collecting, p.Dot);

        p.Add(TimeSpan.FromMilliseconds(10));
        Assert.Equal(PingDot.Reachable, p.Dot);

        p.Add(null);
        p.Add(TimeSpan.FromMilliseconds(10));
        Assert.Equal(PingDot.Degraded, p.Dot);

        p.Add(null);
        p.Add(null);
        p.Add(null);
        Assert.Equal(PingDot.Unreachable, p.Dot);

        p.Reset();
        Assert.Equal(PingDot.Collecting, p.Dot);
        Assert.Equal(0, p.Lost);

        p.Stop();
        Assert.Equal(PingDot.Stopped, p.Dot);
    }

    [Fact]
    public void Slow_replies_are_degraded()
    {
        var p = new PingTracker();
        p.Start();
        p.Add(TimeSpan.FromMilliseconds(400));

        Assert.Equal(PingDot.Degraded, p.Dot);
    }

    [Fact]
    public void Only_one_operation_per_interface_at_a_time()
    {
        var gate = new AdapterOperationGate();

        Assert.True(gate.TryEnter("{A}"));
        Assert.False(gate.TryEnter("{a}"));
        Assert.True(gate.TryEnter("{B}"));
        gate.Exit("{A}");
        Assert.True(gate.TryEnter("{A}"));
    }

    [Fact]
    public async Task Concurrent_dns_flushes_share_one_windows_call_and_every_instance_sees_the_result()
    {
        var flusher = new FakeFlusher { Hold = new TaskCompletionSource<bool>() };
        var coordinator = new DnsFlushCoordinator(flusher);
        var seen = new List<DnsFlushReport>();
        coordinator.Completed += (_, r) => seen.Add(r);

        var first = coordinator.FlushAsync();
        var second = coordinator.FlushAsync();
        Assert.True(coordinator.IsRunning);
        flusher.Hold.SetResult(true);
        var report = await first;

        Assert.Same(first, second);
        Assert.Equal(1, flusher.Calls);
        Assert.True(report.Succeeded);
        Assert.Contains("all interfaces", report.Text, StringComparison.Ordinal);
        Assert.Single(seen);
    }
}

/// <summary>Phase 6.2 rev. 2: live state of an instance.</summary>
public sealed class IpInstanceLiveTests
{
    private const string Eth = Adapters.EthernetId;
    private const string Wifi = Adapters.WifiId;

    [Fact]
    public async Task Shows_the_actual_state_after_a_windows_notification_and_measures_the_latency()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);

        vm.NotifyChanged();
        await world.Pump(vm, () => vm.AddressState == AddressState.Dhcp);

        Assert.Equal(LinkState.Up, vm.Link);
        Assert.Contains("192.168.77.37/24", vm.ActualText, StringComparison.Ordinal);
        Assert.Contains("gw 192.168.77.1", vm.ActualText, StringComparison.Ordinal);
        Assert.NotNull(vm.LatencyText);
        Assert.Contains("Notification → display", vm.LatencyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unplug_marks_the_old_address_historical_and_replug_is_tracked_on_the_same_adapter()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressState == AddressState.Dhcp);

        world.Reader.Set(Eth, Snap4.Down(Eth));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.Link == LinkState.Down);

        Assert.Equal(Format.None, vm.ActualText);
        Assert.Contains("192.168.77.37", vm.HistoryText, StringComparison.Ordinal);
        Assert.Contains("not usable", vm.HistoryText, StringComparison.Ordinal);
        Assert.Equal(Eth, vm.AdapterId); // selection kept; never jumps to Wi-Fi

        world.Reader.Set(Eth, Snap4.Waiting(Eth));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.AddressState == AddressState.Waiting);
        Assert.StartsWith("Waiting for IPv4", vm.StateText, StringComparison.Ordinal);

        // Same outlet, new lease with another address (other VLAN / subnet).
        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "10.20.30.44", "10.20.30.1"));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.AddressState == AddressState.Dhcp);

        Assert.Equal("1", vm.ReconnectionsText);
        Assert.Contains("10.20.30.44", vm.LeaseText, StringComparison.Ordinal);
        Assert.Contains("after EVA Pulse saw the link come up", vm.LeaseText, StringComparison.Ordinal);
        Assert.Null(vm.HistoryText);
    }

    [Fact]
    public async Task Same_address_after_a_replug_is_still_reported_as_a_new_observation()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressState == AddressState.Dhcp);
        var first = vm.LeaseText;

        world.Reader.Set(Eth, Snap4.Down(Eth));
        await world.Pump(vm, () => vm.Link == LinkState.Down);
        world.Clock.Elapsed += TimeSpan.FromSeconds(3);
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        await world.Pump(vm, () => vm.LeaseText != first && vm.AddressState == AddressState.Dhcp);

        Assert.Contains("after EVA Pulse saw the link come up", vm.LeaseText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Self_assigned_address_is_not_a_usable_lease()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Apipa(Eth));
        var vm = world.Create(Eth);

        await world.Pump(vm, () => vm.AddressState == AddressState.SelfAssigned);

        Assert.Contains("no usable DHCP lease", vm.StateText, StringComparison.Ordinal);
        Assert.Contains("self-assigned", vm.ActualText, StringComparison.Ordinal);
        Assert.Null(world.Book.CachedLease(Eth)); // APIPA never cached as DHCP data
    }

    [Fact]
    public async Task Stale_result_after_switching_adapter_is_discarded()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        world.Reader.Set(Wifi, Snap4.Dhcp(Wifi, "172.16.0.9", "172.16.0.1") with { AdapterName = "Wi-Fi" });
        var vm = world.Create(Eth);
        world.Reader.Gate = new TaskCompletionSource();

        vm.Tick(); // read of Ethernet starts and is held
        vm.SelectedAdapter = vm.Adapters.First(a => a.Info.Id == Wifi);
        world.Reader.Gate.SetResult();
        world.Reader.Gate = null;
        await world.Pump(vm, () => vm.ActualText.Contains("172.16.0.9", StringComparison.Ordinal));

        Assert.Contains("172.16.0.9", vm.ActualText, StringComparison.Ordinal);
        Assert.DoesNotContain("192.168.77.37", vm.ActualText, StringComparison.Ordinal);
    }
}

/// <summary>Phase 6.2 rev. 2: the five-field draft and the DHCP cache.</summary>
public sealed class IpInstanceDraftTests
{
    private const string Eth = Adapters.EthernetId;
    private const string Wifi = Adapters.WifiId;

    [Fact]
    public async Task Clean_draft_follows_new_leases_but_a_dirty_draft_is_never_overwritten()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText == "192.168.77.37");

        Assert.Equal("255.255.255.0", vm.MaskText);
        Assert.Equal("192.168.77.1", vm.GatewayText);
        Assert.Equal("192.168.77.1", vm.Dns1Text);
        Assert.Equal("1.1.1.1", vm.Dns2Text);
        Assert.False(vm.IsDirty);

        vm.AddressText = "192.168.77.200";
        Assert.True(vm.IsDirty);

        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "10.20.30.44", "10.20.30.1"));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.ActualText.Contains("10.20.30.44", StringComparison.Ordinal));

        Assert.Equal("192.168.77.200", vm.AddressText); // draft kept
        Assert.Contains("10.20.30.44", vm.ActualText, StringComparison.Ordinal); // new actual IP shown separately
    }

    [Fact]
    public async Task Reset_clears_only_the_draft_and_is_not_refilled_until_load_dhcp()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText.Length > 0);

        vm.ResetCommand.Execute(null);
        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "192.168.77.38"));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.ActualText.Contains(".38", StringComparison.Ordinal));

        Assert.Equal(string.Empty, vm.AddressText);
        Assert.Empty(world.Writer.Requests);

        var focus = 0;
        vm.FocusLastOctetRequested += (_, _) => focus++;
        vm.LoadDhcpCommand.Execute(null);

        Assert.Equal("192.168.77.38", vm.AddressText);
        Assert.Equal(1, focus);
    }

    [Fact]
    public async Task Dhcp_cache_is_per_adapter_and_never_reused_across_interfaces()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        world.Reader.Set(Wifi, Snap4.Down(Wifi));
        var eth = world.Create(Eth);
        await world.Pump(eth, () => world.Book.CachedLease(Eth) is not null);

        var wifi = world.Create(Wifi);
        await world.Pump(wifi, () => wifi.Link == LinkState.Down);
        wifi.LoadDhcpCommand.Execute(null);

        Assert.Equal(string.Empty, wifi.AddressText);
        Assert.Contains("No DHCP data", wifi.StatusText, StringComparison.Ordinal);
        Assert.Equal("192.168.77.37", world.Book.CachedLease(Eth)!.Lease.Address.ToString());
    }

    [Fact]
    public async Task Draft_target_keeps_extra_dns_and_reports_field_errors()
    {
        var world = new IpWorld();
        var current = Snap4.Dhcp(Eth) with
        {
            AddressMode = Ipv4Mode.Static,
            DnsMode = Ipv4Mode.Static,
            StaticDnsServers = [IPAddress.Parse("10.0.0.53"), IPAddress.Parse("10.0.0.54"), IPAddress.Parse("10.0.0.55")],
        };
        world.Reader.Set(Eth, current);
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.Snapshot is not null);

        vm.AddressText = "192.168.77.60";
        vm.MaskText = "/24";
        vm.GatewayText = "192.168.77.1";
        vm.Dns1Text = "10.0.0.53";
        vm.Dns2Text = string.Empty;
        var target = vm.DraftTarget();

        Assert.NotNull(target);
        Assert.Equal(new[] { "10.0.0.53", "10.0.0.55" }, target.DnsServers.Select(d => d.ToString()));

        vm.MaskText = "255.0.255.0";
        Assert.Null(vm.DraftTarget());
        Assert.NotNull(vm.MaskError); // complete and invalid: shown at once
        Assert.Contains(vm.DraftErrors, e => e.Contains("contiguous", StringComparison.Ordinal));
        Assert.False(vm.ApplyCommand.CanExecute(null));
    }
}

/// <summary>Phase 6.2 rev. 2: writes, conflicts, concurrency, independent pings.</summary>
public sealed class IpInstanceWriteTests
{
    private const string Eth = Adapters.EthernetId;
    private const string Wifi = Adapters.WifiId;

    // r5.4.4 (authorized behaviour change): Apply opens the Configuration Overlay; the address check is optional
    // (Check), a positive or unverifiable result keeps only an explicit Force Apply, a local duplicate still blocks.

    [Fact]
    public async Task Apply_opens_the_overlay_and_nothing_is_written_without_confirmation()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);

        vm.AddressText = "192.168.77.80";
        vm.ApplyCommand.Execute(null);

        var overlay = vm.Overlay;
        Assert.NotNull(overlay);
        Assert.Equal(ConfigurationOverlayKind.Change, overlay.Kind);
        Assert.Equal(Eth, overlay.AdapterId);
        Assert.False(overlay.ApplyCommand.CanExecute(null)); // a new address: no green Apply before a clear check
        overlay.CancelCommand.Execute(null);
        Assert.Empty(world.Writer.Requests);
        Assert.Equal(0, world.PingCalls); // the check is optional: nothing was sent
    }

    [Fact]
    public async Task Positive_conflict_keeps_only_force_and_unverifiable_is_inconclusive()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);

        world.PingReplies = true; // the candidate answers on the link
        vm.AddressText = "192.168.77.80";
        vm.ApplyCommand.Execute(null);
        var overlay = vm.Overlay!;
        await overlay.CheckCommand.ExecuteAsync();
        Assert.Equal(AvailabilitySummary.ConflictEvidence, overlay.Summary);
        Assert.False(overlay.ApplyCommand.CanExecute(null));
        Assert.True(overlay.ShowsForce);
        Assert.True(overlay.ForceApplyCommand.CanExecute(null));
        overlay.CancelCommand.Execute(null);

        vm.AddressText = "172.31.0.5"; // off-link: cannot be verified from this interface
        vm.GatewayText = string.Empty;
        vm.ApplyCommand.Execute(null);
        overlay = vm.Overlay!;
        var pings = world.PingCalls;
        await overlay.CheckCommand.ExecuteAsync();
        Assert.Equal(AvailabilitySummary.Inconclusive, overlay.Summary);
        Assert.Equal(pings, world.PingCalls); // nothing sent through a router or another interface
        Assert.False(overlay.ApplyCommand.CanExecute(null));
        Assert.True(overlay.ForceApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Local_duplicate_on_another_interface_blocks()
    {
        var world = new IpWorld();
        world.OtherLocal.Add(IPAddress.Parse("192.168.77.80"));
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);

        vm.AddressText = "192.168.77.80";
        vm.ApplyCommand.Execute(null);
        var overlay = vm.Overlay!;

        Assert.True(overlay.IsBlocked);
        Assert.False(overlay.ForceApplyCommand.CanExecute(null)); // cannot be forced
        Assert.False(overlay.ApplyCommand.CanExecute(null));
        Assert.False(overlay.CheckCommand.CanExecute(null));
        Assert.Contains(overlay.Notices, n => n.IsError);
        Assert.Equal(0, world.PingCalls); // decided locally, nothing sent
    }

    [Fact]
    public async Task Two_writes_on_the_same_interface_never_run_together()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var a = world.Create(Eth);
        await world.Pump(a, () => a.CanWrite);
        world.Writer.Hold = new TaskCompletionSource();
        var request = Request(Eth);

        var first = a.ApplyChangeAsync(request);
        var second = await a.ApplyChangeAsync(Request(Eth));
        world.Writer.Hold.SetResult();
        var result = await first;

        Assert.Equal(Ipv4ChangeOutcome.Rejected, second.Outcome);
        Assert.Equal(Ipv4ChangeOutcome.Applied, result.Outcome);
        Assert.Single(world.Writer.Requests);
        Assert.NotNull(world.Book.PreviousOf(Eth)); // previous configuration kept for Restore
    }

    [Fact]
    public async Task A_request_for_another_interface_is_refused()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);

        var result = await vm.ApplyChangeAsync(Request(Wifi));

        Assert.Equal(Ipv4ChangeOutcome.Rejected, result.Outcome);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task Pings_are_independent_per_instance_and_reconfiguration_is_not_loss()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        world.Reader.Set(Wifi, Snap4.Dhcp(Wifi, "172.16.0.9", "172.16.0.1"));
        var eth = world.Create(Eth);
        var wifi = world.Create(Wifi);
        await world.Pump(eth, () => eth.Link == LinkState.Up);
        await world.Pump(wifi, () => wifi.Link == LinkState.Up);

        eth.PlayStopCommand.Execute(null);
        await world.Pump(eth, () => eth.Dot == PingDot.Reachable);

        Assert.Equal(PingDot.Stopped, wifi.Dot);
        Assert.True(world.PingCalls > 0);
        Assert.Contains("1.1.1.1", eth.PingText, StringComparison.Ordinal);

        world.PingReplies = false;
        await world.Pump(eth, () => eth.Dot == PingDot.Unreachable, maxTicks: 120);
        Assert.Equal(PingDot.Unreachable, eth.Dot);

        world.PingReplies = true;
        await eth.ApplyChangeAsync(Request(Eth));
        Assert.Equal(0, ParseLost(eth.PingText)); // samples reset: the intentional change is not counted
    }

    [Fact]
    public async Task Flush_dns_is_confirmed_as_machine_wide_and_shown_on_every_instance()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        world.Reader.Set(Wifi, Snap4.Dhcp(Wifi));
        var eth = world.Create(Eth);
        var wifi = world.Create(Wifi);

        await eth.FlushDnsCommand.ExecuteAsync();

        Assert.Contains(world.Questions, q => q.Contains("every interface", StringComparison.Ordinal));
        Assert.Equal(1, world.Flusher.Calls);
        Assert.NotNull(eth.FlushText);
        Assert.Equal(eth.FlushText, wifi.FlushText);
    }

    [Fact]
    public async Task Release_and_renew_needs_confirmation()
    {
        var world = new IpWorld { ConfirmAnswer = false };
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.Snapshot is not null);

        await vm.ReleaseRenewCommand.ExecuteAsync();

        Assert.Contains(world.Questions, q => q.Contains("Release & Renew", StringComparison.Ordinal));
        Assert.Empty(world.Dhcp.Calls); // declined: nothing sent

        world.ConfirmAnswer = true;
        await vm.RenewCommand.ExecuteAsync();
        Assert.Equal(new[] { false }, world.Dhcp.Calls);
        Assert.Contains("not the DHCP server's own response time", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Choosing_an_adapter_already_shown_elsewhere_focuses_that_instance()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        world.Reader.Set(Wifi, Snap4.Dhcp(Wifi));
        var eth = world.Create(Eth);
        var wifi = world.Create(Wifi);
        string? focused = null;
        wifi.FocusOtherRequested += (_, id) => focused = id;

        wifi.SelectedAdapter = wifi.Adapters.First(a => a.Info.Id == Eth);
        await world.Pump(wifi);

        Assert.Equal(Eth, focused);
        Assert.Equal(Wifi, wifi.AdapterId);
        Assert.Equal(Eth, eth.AdapterId);
    }

    private static int ParseLost(string text) =>
        int.Parse(text.Split('·').Last().Trim().Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);

    private static Ipv4ChangeRequest Request(string adapterId) => new()
    {
        RequestId = Guid.NewGuid(),
        Operation = Ipv4Operation.Apply,
        AdapterId = adapterId,
        AdapterName = "Ethernet",
        ExpectedFingerprint = "x",
        Target = new Ipv4Target
        {
            AddressMode = Ipv4Mode.Static, Address = IPAddress.Parse("192.168.77.80"), PrefixLength = 24,
            Gateway = IPAddress.Parse("192.168.77.1"), DnsMode = Ipv4Mode.Static,
        },
    };

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(5);
        }
    }
}

/// <summary>Phase 6.2 rev. 2: several instances in the workspace, floating, layout.</summary>
public sealed class IpWorkspaceTests
{
    private static (WorkspaceViewModel Workspace, IpWorld World) Create(WorkspaceLayout? layout = null)
    {
        var module = new AccessPointModuleViewModel(new EvaPulse.Core.AccessPoints.AccessPointDirectory(Ap.Vendors()), layout ?? WorkspaceLayout.Default, new ManualTime());
        return (new WorkspaceViewModel(layout ?? WorkspaceLayout.Default, module, ipModules: true), new IpWorld());
    }

    // Phase 6.3: DockZone is now a struct (zone id), so the default zone is resolved in the body.
    private static IpInstanceLayout Entry(IpInstanceViewModel vm, DockZone? zone = null, bool floating = false) =>
        new(vm.InstanceId, vm.AdapterId, zone ?? DockZone.Right, floating, null, false, IpInstanceViewModel.DefaultPingTarget);

    [Fact]
    public void Two_instances_coexist_with_the_access_point_module()
    {
        var (workspace, world) = Create();
        var eth = world.Create(Adapters.EthernetId);
        var wifi = world.Create(Adapters.WifiId);

        workspace.AddIp(eth, Entry(eth), save: true);
        workspace.AddIp(wifi, Entry(wifi, DockZone.Left), save: true);

        Assert.Equal(2, workspace.Palette.Count);
        Assert.Same(eth, Assert.Single(workspace.RightModules));
        Assert.Equal(2, workspace.LeftModules.Count);
        Assert.Same(workspace.AccessPoint, workspace.LeftModules[0]); // AP first
        Assert.Equal(2, workspace.Layout.IpInstances.Count);
    }

    [Fact]
    public void Floating_instances_leave_the_zones_and_return_on_dock_without_duplicates()
    {
        var (workspace, world) = Create();
        var eth = world.Create(Adapters.EthernetId);
        workspace.AddIp(eth, Entry(eth), save: true);

        workspace.UpdateIp(eth.InstanceId, e => e with { Floating = true });
        Assert.Empty(workspace.RightModules);

        workspace.UpdateIp(eth.InstanceId, e => e with { Floating = false });
        workspace.UpdateIp(eth.InstanceId, e => e with { Floating = false });
        Assert.Same(eth, Assert.Single(workspace.RightModules));
    }

    [Fact]
    public void Close_releases_the_instance_and_its_layout_entry()
    {
        var (workspace, world) = Create();
        var eth = world.Create(Adapters.EthernetId);
        workspace.AddIp(eth, Entry(eth), save: true);
        Guid? closed = null;
        workspace.IpCloseRequested += (_, id) => closed = id;

        eth.CloseCommand.Execute(null);
        Assert.Equal(eth.InstanceId, closed);

        workspace.RemoveIp(eth.InstanceId);
        Assert.Empty(workspace.RightModules);
        Assert.Empty(workspace.Layout.IpInstances);
    }

    [Fact]
    public void Dropping_the_ip_tile_in_a_zone_asks_for_a_new_instance_there()
    {
        var (workspace, _) = Create();
        DockZone? asked = null;
        workspace.AddIpRequested += (_, zone) => asked = zone;

        workspace.Move(WorkspaceLayout.IpConfigurationModuleId, DockZone.Bottom);

        Assert.Equal(DockZone.Bottom, asked);
    }

    [Fact]
    public void Instances_round_trip_through_the_layout_json()
    {
        var id = Guid.NewGuid();
        var layout = WorkspaceLayout.Default with
        {
            IpInstances = new IpInstanceList([new IpInstanceLayout(id, Adapters.EthernetId, DockZone.Bottom, true, new WindowBounds(100, 120, 360, 520), true, "9.9.9.9")]),
        };

        var warnings = new List<string>();
        var restored = WorkspaceLayout.FromJson(JsonNode.Parse(layout.ToJson().ToJsonString()), warnings);

        Assert.Empty(warnings);
        Assert.Equal(layout, restored);
        var entry = Assert.Single(restored.IpInstances);
        Assert.True(entry.Floating);
        Assert.Equal("9.9.9.9", entry.PingTarget);
    }
}

/// <summary>Phase 6.2 rev. 2: instance management in the main view model (one per adapter, global selection untouched).</summary>
public sealed class IpInstanceHostTests
{
    [Fact]
    public async Task First_start_opens_no_instance_and_add_picks_the_connected_physical_adapter()
    {
        // Phase 6.2.2 (approved change): a fresh start shows Pulse Dock only; the first IP instance is opened on demand
        // and still goes to the connected physical adapter (default route first), as the former automatic instance did.
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        Assert.Empty(h.ViewModel.IpInstances);

        var instance = h.ViewModel.AddIpInstance(null, null);
        Assert.Equal(Adapters.WifiId, instance!.AdapterId); // default-route adapter first
    }

    [Fact]
    public async Task Palette_adds_the_next_adapter_then_focuses_instead_of_duplicating()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        h.OpenWorkspaceWithFirstInstance(); // Phase 6.2.2: no instance at a fresh start
        IpInstanceViewModel? focused = null;
        h.ViewModel.IpFocusRequested += (_, vm) => focused = vm;

        var second = h.ViewModel.AddIpInstance(null, DockZone.Bottom);
        Assert.Equal(Adapters.EthernetId, second!.AdapterId);
        Assert.Equal(2, h.ViewModel.IpInstances.Count);

        var third = h.ViewModel.AddIpInstance(null, null);
        Assert.Equal(2, h.ViewModel.IpInstances.Count);
        Assert.NotNull(focused);
        Assert.Same(focused, third);

        h.ViewModel.AddIpInstance(Adapters.EthernetId, null);
        Assert.Same(second, focused);
    }

    [Fact]
    public async Task Instance_adapter_change_does_not_change_the_global_selection()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var instance = h.OpenWorkspaceWithFirstInstance(); // Phase 6.2.2: no instance at a fresh start
        var global = h.ViewModel.SelectedAdapter?.Info.Id;

        instance.SelectedAdapter = instance.Adapters.First(a => a.Info.Id == Adapters.EthernetId);

        Assert.Equal(Adapters.EthernetId, instance.AdapterId);
        Assert.Equal(global, h.ViewModel.SelectedAdapter?.Info.Id);
    }

    [Fact]
    public async Task Close_frees_the_adapter_and_detach_keeps_the_same_instance()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var instance = h.OpenWorkspaceWithFirstInstance(); // Phase 6.2.2: no instance at a fresh start

        instance.DetachCommand.Execute(null);
        Assert.Same(instance, Assert.Single(h.ViewModel.IpInstances));
        Assert.DoesNotContain(instance, h.ViewModel.Workspace.RightModules);
        instance.DockCommand.Execute(null);
        Assert.Contains(instance, h.ViewModel.Workspace.RightModules);

        h.ViewModel.CloseIpInstance(instance.InstanceId);
        Assert.Empty(h.ViewModel.IpInstances);
        var again = h.ViewModel.AddIpInstance(null, null);
        Assert.Equal(Adapters.WifiId, again!.AdapterId);
    }
}
