using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.4.4 — IP Navigator Configuration Overlay: DHCP freeze / return, optional Check (ARP, ICMP, TCP) with stale-result
/// isolation, Apply / Force Apply on the same validated path (exact adapter, fingerprint revalidation, gate, truthful
/// outcome), placement bounds and per-instance isolation. Synthetic documentation addresses and fake transports only.
/// </summary>
public sealed class ConfigurationOverlayTests
{
    private const string Eth = Adapters.EthernetId;
    private const string Wifi = Adapters.WifiId;

    private static async Task<(IpWorld World, IpInstanceViewModel Vm)> Start(Ipv4Snapshot snapshot, Action<IpWorld>? setup = null)
    {
        var world = new IpWorld();
        world.PingReplies = false;
        setup?.Invoke(world);
        world.Reader.Set(Eth, snapshot);
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.CanWrite);
        return (world, vm);
    }

    private static Ipv4Snapshot Dhcp4Dns() => Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1") with
    {
        DnsServers = [IPAddress.Parse("192.0.2.1"), IPAddress.Parse("198.51.100.53"), IPAddress.Parse("198.51.100.54"), IPAddress.Parse("203.0.113.53")],
    };

    private static ConfigurationOverlayViewModel NewAddress(IpInstanceViewModel vm, string address)
    {
        vm.AddressText = address;
        vm.ApplyCommand.Execute(null);
        return vm.Overlay!;
    }

    // ----- DHCP freeze / return ---------------------------------------------------------------------------------

    [Fact]
    public async Task Freeze_keeps_the_full_lease_including_more_than_two_dns_servers()
    {
        var (world, vm) = await Start(Dhcp4Dns());

        vm.ToggleDhcpCommand.Execute(null);
        var overlay = vm.Overlay!;

        Assert.Equal(ConfigurationOverlayKind.Freeze, overlay.Kind);
        Assert.Equal("DHCP → Static", overlay.Transition);
        Assert.Equal("Keep current settings", overlay.Subtitle);
        Assert.Empty(overlay.Changes); // values kept: no table
        Assert.Equal(IPAddress.Parse("192.0.2.37"), overlay.Target.Address);
        Assert.Equal(24, overlay.Target.PrefixLength);
        Assert.Equal(IPAddress.Parse("192.0.2.1"), overlay.Target.Gateway);
        Assert.Null(overlay.Target.GatewayMetric); // automatic, as under DHCP
        Assert.Equal(Dhcp4Dns().DnsServers, overlay.Target.DnsServers); // all four, in order
        Assert.Contains(overlay.Notices, n => n.IsWarning && n.Text == "DHCP lease · Reservation recommended");
        Assert.True(overlay.RequiresForce);
        Assert.False(overlay.ApplyCommand.CanExecute(null));
        Assert.True(overlay.ForceApplyCommand.CanExecute(null)); // available at once, before any Check
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task Freeze_check_is_not_applicable_and_sends_nothing()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        vm.ToggleDhcpCommand.Execute(null);
        var overlay = vm.Overlay!;

        await overlay.CheckCommand.ExecuteAsync();

        Assert.Equal(AvailabilitySummary.NotApplicable, overlay.Summary);
        Assert.All(overlay.CheckRows, r => Assert.Equal(AvailabilityStatus.NotApplicable, r.Status));
        Assert.DoesNotContain(overlay.CheckRows, r => r.IsEvidence || r.Status == AvailabilityStatus.NoReply); // never shown as a green success
        Assert.Equal(0, world.PingCalls);
        Assert.Equal(0, world.Arp.Calls);
        Assert.Empty(world.Tcp.Requests);
        Assert.True(overlay.RequiresForce);
        Assert.Empty(world.Writer.Requests); // Check never writes
    }

    [Fact]
    public async Task Force_apply_writes_once_on_the_exact_adapter_with_the_shown_acknowledgements()
    {
        var (world, vm) = await Start(Dhcp4Dns());
        vm.ToggleDhcpCommand.Execute(null);
        var overlay = vm.Overlay!;
        var completed = false;
        overlay.Completed += (_, ok) => completed = ok;

        await overlay.ForceApplyCommand.ExecuteAsync();

        var request = Assert.Single(world.Writer.Requests);
        Assert.Equal(Eth, request.AdapterId);
        Assert.Equal(overlay.Target, request.Target);
        Assert.Equal(overlay.Base.Fingerprint(), request.ExpectedFingerprint);
        Assert.Contains(Ipv4Acknowledgement.LeaseAddressAsStatic, request.Acknowledgements);
        Assert.Equal(0, world.PingCalls); // no hidden probe on the bypass path
        Assert.Equal(0, world.Arp.Calls);
        Assert.Empty(world.Tcp.Requests);
        Assert.True(completed);
        Assert.True(overlay.IsDone);
        Assert.Null(vm.Overlay); // collapsed; the module shows a brief success
        Assert.Contains("✔", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Return_to_dhcp_applies_without_a_target_check_and_never_claims_a_lease_it_did_not_read()
    {
        var staticSnap = Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1") with { AddressMode = Ipv4Mode.Static, DnsMode = Ipv4Mode.Static, DhcpServer = null };
        var (world, vm) = await Start(staticSnap);
        world.Writer.Answer = r => new Ipv4ChangeResult
        {
            RequestId = r.RequestId,
            Outcome = Ipv4ChangeOutcome.Applied,
            Message = "Applied and read back.",
            Before = staticSnap,
            After = Snap4.Waiting(Eth),
        };

        vm.ToggleDhcpCommand.Execute(null);
        var overlay = vm.Overlay!;
        Assert.Equal("Static → DHCP", overlay.Transition);
        Assert.False(overlay.ShowsCheck); // no meaningless target-address check
        Assert.True(overlay.ShowsApply);
        Assert.Contains(overlay.Notices, n => n.IsInfo);

        await overlay.ApplyCommand.ExecuteAsync();

        var request = Assert.Single(world.Writer.Requests);
        Assert.Equal(Ipv4Mode.Automatic, request.Target.AddressMode);
        Assert.Equal(Ipv4Mode.Automatic, request.Target.DnsMode);
        Assert.Contains(Ipv4Acknowledgement.ReturnToDhcp, request.Acknowledgements);
        Assert.Equal("DHCP on · no lease yet", overlay.SuccessText);
        Assert.Equal(0, world.PingCalls);
    }

    [Fact]
    public void Read_back_description_distinguishes_lease_from_none()
    {
        Assert.Equal("DHCP · 192.0.2.37", ConfigurationOverlayViewModel.Describe(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1")));
        Assert.Equal("DHCP on · no lease yet", ConfigurationOverlayViewModel.Describe(Snap4.Apipa(Eth)));
        Assert.Equal("Applied (no read-back yet).", ConfigurationOverlayViewModel.Describe(null));
    }

    // ----- Optional Check ------------------------------------------------------------------------------------

    [Fact]
    public async Task A_clear_check_enables_apply_and_binds_every_probe_to_the_adapter_source()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        var overlay = NewAddress(vm, "192.0.2.80");
        Assert.True(overlay.ShowsForce);
        Assert.Empty(overlay.CheckRows); // nothing shown before Check

        await overlay.CheckCommand.ExecuteAsync();

        Assert.Equal(AvailabilitySummary.NoConflictDetected, overlay.Summary);
        Assert.Contains("not a guarantee", overlay.CheckLine, StringComparison.Ordinal);
        Assert.True(overlay.ShowsApply);
        Assert.True(overlay.ApplyCommand.CanExecute(null));
        Assert.Equal(new[] { 22, 80, 443, 445, 3389 }, world.Tcp.Requests.Select(r => r.Port).Order().ToArray());
        Assert.All(world.Tcp.Requests, r =>
        {
            Assert.Equal(Eth, r.AdapterId);
            Assert.Equal(IPAddress.Parse("192.0.2.37"), r.Source);
            Assert.Equal(IPAddress.Parse("192.0.2.80"), r.Target);
            Assert.Equal(12, r.InterfaceIndex);
        });
        Assert.Equal(1, world.PingCalls);
        Assert.Equal(1, world.Arp.Calls);
        Assert.Empty(world.Writer.Requests);
    }

    [Theory]
    [InlineData(445, TcpReachability.Refused)]
    [InlineData(22, TcpReachability.Connected)]
    public async Task A_tcp_answer_or_refusal_is_evidence_of_a_host(int port, TcpReachability result)
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        world.Tcp.Results[port] = result;
        var overlay = NewAddress(vm, "192.0.2.80");

        await overlay.CheckCommand.ExecuteAsync();

        Assert.Equal(AvailabilitySummary.ConflictEvidence, overlay.Summary);
        Assert.True(overlay.CheckRows.Single(r => r.Port == port).IsEvidence);
        Assert.False(overlay.ApplyCommand.CanExecute(null));
        Assert.True(overlay.ForceApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Arp_answer_is_evidence_and_an_ambiguous_arp_is_inconclusive()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        world.Arp.Outcome = AddressCheckOutcome.InUse;
        var overlay = NewAddress(vm, "192.0.2.80");
        await overlay.CheckCommand.ExecuteAsync();
        Assert.Equal(AvailabilitySummary.ConflictEvidence, overlay.Summary);
        overlay.CancelCommand.Execute(null);

        world.Arp.Outcome = AddressCheckOutcome.Ambiguous;
        overlay = NewAddress(vm, "192.0.2.81");
        await overlay.CheckCommand.ExecuteAsync();
        Assert.Equal(AvailabilitySummary.Inconclusive, overlay.Summary);
        Assert.False(overlay.ApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Force_apply_during_a_check_cancels_it_and_its_late_result_is_ignored()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        world.Arp.Hold = new TaskCompletionSource();
        var overlay = NewAddress(vm, "192.0.2.80");

        var check = overlay.CheckCommand.ExecuteAsync();
        Assert.True(overlay.IsChecking);
        Assert.True(overlay.ForceApplyCommand.CanExecute(null));
        await overlay.ForceApplyCommand.ExecuteAsync();
        world.Arp.Hold.SetResult();
        await check;

        Assert.Single(world.Writer.Requests);
        Assert.Equal(0, world.PingCalls); // the check stopped before its ICMP step
        Assert.Empty(world.Tcp.Requests);
        Assert.NotEqual(AvailabilitySummary.NoConflictDetected, overlay.Summary);
        Assert.True(overlay.IsDone);
    }

    [Fact]
    public async Task Cancel_writes_nothing_and_stops_a_running_check()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        world.Arp.Hold = new TaskCompletionSource();
        var overlay = NewAddress(vm, "192.0.2.80");
        var check = overlay.CheckCommand.ExecuteAsync();

        overlay.CancelCommand.Execute(null);
        world.Arp.Hold.SetResult();
        await check;

        Assert.Null(vm.Overlay);
        Assert.Empty(world.Writer.Requests);
        Assert.Equal(0, world.PingCalls);
        Assert.Equal("192.0.2.80", vm.AddressText); // draft kept
    }

    // ----- Apply safety --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_changed_interface_makes_the_overlay_stale_and_nothing_is_written()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        vm.ToggleDhcpCommand.Execute(null);
        var overlay = vm.Overlay!;

        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "192.0.2.99", "192.0.2.1")); // the lease changed meanwhile
        await overlay.ForceApplyCommand.ExecuteAsync();

        Assert.True(overlay.IsStale);
        Assert.Empty(world.Writer.Requests);
        Assert.False(overlay.ForceApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_missing_interface_is_reported_and_nothing_is_written()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        vm.ToggleDhcpCommand.Execute(null);
        var overlay = vm.Overlay!;

        world.Reader.Set(Eth, null);
        await overlay.ForceApplyCommand.ExecuteAsync();

        Assert.True(overlay.HasError);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task A_new_snapshot_or_another_adapter_invalidates_the_check()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        var overlay = NewAddress(vm, "192.0.2.80");
        await overlay.CheckCommand.ExecuteAsync();
        Assert.Equal(AvailabilitySummary.NoConflictDetected, overlay.Summary);

        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "192.0.2.38", "192.0.2.1"));
        await world.Pump(vm, () => overlay.IsStale);

        Assert.True(overlay.IsStale);
        Assert.Empty(overlay.CheckRows);
        Assert.False(overlay.ApplyCommand.CanExecute(null));
        Assert.False(overlay.ForceApplyCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_failed_apply_keeps_the_overlay_open_with_the_truthful_outcome()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        world.Writer.Answer = r => Ipv4ChangeResult.NotWritten(r.RequestId, Ipv4ChangeOutcome.RolledBack, "netsh failed; the previous configuration was restored.") with { Before = Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1") };
        vm.ToggleDhcpCommand.Execute(null);
        var overlay = vm.Overlay!;

        await overlay.ForceApplyCommand.ExecuteAsync();

        Assert.Equal(Ipv4ChangeOutcome.RolledBack, overlay.Outcome);
        Assert.Contains("undone", overlay.ErrorText, StringComparison.Ordinal);
        Assert.False(overlay.IsDone);
        Assert.Same(overlay, vm.Overlay);
    }

    [Fact]
    public async Task A_second_apply_cannot_start_while_one_is_running()
    {
        var (world, vm) = await Start(Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        world.Writer.Hold = new TaskCompletionSource();
        vm.ToggleDhcpCommand.Execute(null);
        var overlay = vm.Overlay!;

        var first = overlay.ForceApplyCommand.ExecuteAsync();
        Assert.True(overlay.IsApplying);
        Assert.False(overlay.ForceApplyCommand.CanExecute(null));
        Assert.False(overlay.CancelCommand.CanExecute(null));
        await overlay.ForceApplyCommand.ExecuteAsync(); // ignored
        world.Writer.Hold.SetResult();
        await first;

        Assert.Single(world.Writer.Requests);
    }

    [Fact]
    public async Task Instances_keep_independent_overlays_and_adapters()
    {
        var world = new IpWorld { PingReplies = false };
        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "192.0.2.37", "192.0.2.1"));
        world.Reader.Set(Wifi, Snap4.Dhcp(Wifi, "198.51.100.20", "198.51.100.1", index: 14));
        var a = world.Create(Eth);
        var b = world.Create(Wifi);
        await world.Pump(a, () => a.CanWrite);
        await world.Pump(b, () => b.CanWrite);

        a.ToggleDhcpCommand.Execute(null);
        b.AddressText = "198.51.100.21";
        b.ApplyCommand.Execute(null);

        Assert.Equal(Eth, a.Overlay!.AdapterId);
        Assert.Equal(Wifi, b.Overlay!.AdapterId);
        a.Overlay.CancelCommand.Execute(null);
        Assert.Null(a.Overlay);
        Assert.NotNull(b.Overlay);
        Assert.Equal("198.51.100.21", b.AddressText);
    }

    // ----- Placement and rules -------------------------------------------------------------------------------

    [Fact]
    public void Placement_prefers_right_then_left_then_below_and_stays_in_the_work_area()
    {
        var work = new WindowBounds(0, 0, 1920, 1040);
        Assert.Equal(OverlaySide.Right, OverlayPlacement.Compute(new WindowBounds(100, 100, 340, 400), 290, 300, work).Side);
        Assert.Equal(OverlaySide.Left, OverlayPlacement.Compute(new WindowBounds(1500, 100, 340, 400), 290, 300, work).Side);
        Assert.Equal(OverlaySide.Below, OverlayPlacement.Compute(new WindowBounds(0, 100, 1920, 400), 290, 300, work).Side);

        var (over, side) = OverlayPlacement.Compute(new WindowBounds(0, 0, 1920, 1000), 290, 1500, work);
        Assert.Equal(OverlaySide.Over, side);
        Assert.True(over.Left >= 0 && over.Top >= 0 && over.Left + over.Width <= 1920 && over.Top + over.Height <= 1040);
        Assert.Equal(1040, over.Height); // taller than the screen: bounded, scrolls inside

        var (right, _) = OverlayPlacement.Compute(new WindowBounds(100, 900, 340, 120), 290, 300, work);
        Assert.Equal(740, right.Top); // pushed up to stay on screen
    }

    [Fact]
    public void The_overlay_window_grows_with_its_content_instead_of_scrolling()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "release.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var host = File.ReadAllText(Path.Combine(dir.FullName, "src", "EvaPulse.App", "ConfigurationOverlayWindow.xaml.cs"));
        Assert.DoesNotContain("MaxHeight = bounds.Height", host, StringComparison.Ordinal); // was capped at the opening height
        Assert.Contains("_window.MaxHeight = work.Height;", host, StringComparison.Ordinal);
        Assert.Contains("_window.Body.SizeChanged += OnOverlaySizeChanged;", host, StringComparison.Ordinal); // content growth, not window growth
        Assert.Contains("_window.Height = Math.Ceiling(bounds.Height);", host, StringComparison.Ordinal); // explicit size from the content
        Assert.Contains("size.Height > work.Height", host, StringComparison.Ordinal); // scroll bar only when taller than the screen
        var xaml = File.ReadAllText(Path.Combine(dir.FullName, "src", "EvaPulse.App", "ConfigurationOverlayWindow.xaml"));
        Assert.Contains("<ScrollViewer x:Name=\"Scroller\" VerticalScrollBarVisibility=\"Disabled\"", xaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Summary_needs_arp_and_icmp_silence_and_evidence_always_wins()
    {
        AvailabilityRow Arp(AvailabilityStatus s) => new(AvailabilityMethod.Arp, null, s, string.Empty);
        AvailabilityRow Icmp(AvailabilityStatus s) => new(AvailabilityMethod.Icmp, null, s, string.Empty);
        AvailabilityRow Tcp(AvailabilityStatus s) => new(AvailabilityMethod.Tcp, 80, s, string.Empty);

        Assert.Equal(AvailabilitySummary.NoConflictDetected, AvailabilityRules.Summarize([Arp(AvailabilityStatus.NoReply), Icmp(AvailabilityStatus.NoReply), Tcp(AvailabilityStatus.Unavailable)]));
        Assert.Equal(AvailabilitySummary.Inconclusive, AvailabilityRules.Summarize([Arp(AvailabilityStatus.Unavailable), Icmp(AvailabilityStatus.NoReply), Tcp(AvailabilityStatus.NoReply)]));
        Assert.Equal(AvailabilitySummary.ConflictEvidence, AvailabilityRules.Summarize([Arp(AvailabilityStatus.NoReply), Icmp(AvailabilityStatus.Cancelled), Tcp(AvailabilityStatus.Refused)]));
        Assert.Equal(AvailabilitySummary.Cancelled, AvailabilityRules.Summarize([Arp(AvailabilityStatus.NoReply), Icmp(AvailabilityStatus.Cancelled)]));
        Assert.Equal(AvailabilitySummary.Running, AvailabilityRules.Summarize([Arp(AvailabilityStatus.NoReply), Icmp(AvailabilityStatus.Running)]));
        Assert.Equal(AvailabilitySummary.NotRun, AvailabilityRules.Summarize([]));

        Assert.Equal(AvailabilityStatus.Refused, AvailabilityRules.FromTcp(445, TcpReachability.Refused).Status);
        Assert.Equal(AvailabilityStatus.NoReply, AvailabilityRules.FromTcp(445, TcpReachability.TimedOut).Status);
        Assert.Equal(AvailabilityStatus.NoReply, AvailabilityRules.FromTcp(445, TcpReachability.Unreachable).Status);
        Assert.Equal(AvailabilityStatus.Unavailable, AvailabilityRules.FromTcp(445, TcpReachability.Unavailable).Status);
        Assert.Equal(AvailabilityStatus.NoReply, AvailabilityRules.FromIcmp(ProbeOutcome.Timeout).Status);
        Assert.Equal(AvailabilityStatus.Answered, AvailabilityRules.FromIcmp(ProbeOutcome.Success).Status);
        Assert.Equal("TCP 3389 · RDP", AvailabilityRules.FromTcp(3389, TcpReachability.TimedOut).Label);
    }
}
