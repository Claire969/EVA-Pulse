using EvaPulse.Core.Models;
using EvaPulse.Presentation.Interfaces;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.1 — interface stability: the expanded Workspace is an ordinary window (BUG-01), adapters plugged while the
/// application runs reach every selector, including the Classic one, and a manual Refresh is bounded, passive and keeps
/// every selection (BUG-04, UX-01).
/// </summary>
public sealed class InterfaceStabilityTests
{
    private sealed class FakeNotifier : EvaPulse.Core.Ipv4.INetworkChangeNotifier
    {
        public event EventHandler? Changed;

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }

    private static readonly NetworkAdapterInfo Usb = new("{55555555-5555-5555-5555-555555555555}", "USB Ethernet", "Test USB 3.0 Gigabit", AdapterKind.Ethernet, true, "AA-BB-CC-00-00-05", 1_000_000_000, false);

    [Fact]
    public async Task Only_a_pinned_pulse_dock_stays_on_top_the_expanded_workspace_is_an_ordinary_window()
    {
        await using var harness = new Harness();
        var vm = harness.ViewModel;
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.IsWorkspaceVisible = false;
        vm.IsLauncherPinned = true;
        Assert.True(vm.IsShellTopmost); // pinned Pulse Dock

        raised.Clear();
        vm.IsWorkspaceVisible = true;
        Assert.False(vm.IsShellTopmost); // expanded: never above unrelated applications
        Assert.Contains(nameof(vm.IsShellTopmost), raised);
        Assert.True(vm.IsLauncherPinned); // the Dock pin itself is kept for the next collapse

        vm.IsWorkspaceVisible = false;
        Assert.True(vm.IsShellTopmost);
        vm.IsLauncherPinned = false;
        Assert.False(vm.IsShellTopmost);
    }

    [Fact]
    public void A_windows_notification_makes_every_selection_read_again_without_waiting()
    {
        var clock = new FakeClock();
        var notifier = new FakeNotifier();
        var adapters = new List<NetworkAdapterInfo> { Adapters.Ethernet };
        var context = new InterfaceContext(() => [.. adapters], null, clock, notifier: notifier);
        using var selection = context.CreateSelection(null);
        selection.Poll(); // first background read
        var reads = context.BackgroundReads;
        Thread.Sleep(30);

        selection.Poll(); // inside the interval: nothing new starts
        Assert.Equal(reads, context.BackgroundReads);
        notifier.Raise();
        selection.Poll();
        Assert.Equal(reads + 1, context.BackgroundReads);
    }

    [Fact]
    public void Manual_refresh_is_bounded_passive_and_keeps_the_selection()
    {
        var clock = new FakeClock();
        var adapters = new List<NetworkAdapterInfo> { Adapters.Ethernet };
        var context = new InterfaceContext(() => [.. adapters], null, clock);
        using var selection = context.CreateSelection(Adapters.EthernetId);
        selection.ReadNow();

        adapters.Add(Usb);
        Assert.DoesNotContain(selection.Refresh(), a => a.Id == Usb.Id); // a click right after a read reuses it
        clock.Elapsed += InterfaceContext.ManualRefreshFloor;
        var list = selection.Refresh();
        Assert.Contains(list, a => a.Id == Usb.Id);
        Assert.Equal(1, context.ManualRefreshes);
        Assert.Equal(Adapters.EthernetId, selection.AdapterId); // never a silent fallback or switch
        Assert.Null(selection.Poll()); // already seen
    }

    [Fact]
    public async Task An_adapter_plugged_while_running_reaches_the_classic_selector_without_a_notification()
    {
        await using var harness = new Harness(adapters: [Adapters.Wifi]);
        var vm = harness.ViewModel;
        harness.AdapterService.Items.Add(Usb); // plugged: no Windows address notification in this test

        for (var i = 0; i < 100 && vm.AdapterChoices.All(c => c.Info.Id != Usb.Id); i++)
        {
            harness.Clock.Elapsed += TimeSpan.FromMilliseconds(200);
            vm.Tick();
            await Task.Delay(5);
        }

        Assert.Contains(vm.AdapterChoices, c => c.Info.Id == Usb.Id);
        Assert.Equal(Adapters.WifiId, vm.SelectedAdapter?.Info.Id); // the monitored adapter is unchanged

        harness.AdapterService.Items.Remove(Usb);
        harness.Clock.Elapsed += InterfaceContext.ManualRefreshFloor;
        vm.RefreshAdaptersCommand.Execute(null); // manual refresh
        Assert.DoesNotContain(vm.AdapterChoices, c => c.Info.Id == Usb.Id);
        Assert.Equal(Adapters.WifiId, vm.SelectedAdapter?.Info.Id);
    }

    [Fact]
    public async Task A_pulsator_offers_an_adapter_without_link_and_refresh_never_sends()
    {
        var clock = new FakeClock();
        var down = Usb with { IsUp = false };
        var adapters = new List<NetworkAdapterInfo> { Adapters.Ethernet };
        await using var core = new EvaPulse.Core.Pulse.PulseCore(clock, new ManualTime(), new EvaPulse.Core.Pulse.PulseCoreOptions { ManualScheduling = true });
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), Adapters.EthernetId, new PulsatorServices
        {
            Pulse = core,
            Interfaces = new InterfaceContext(() => [.. adapters], null, clock),
            Adapters = () => [],
        });

        adapters.Add(down);
        clock.Elapsed += InterfaceContext.ManualRefreshFloor;
        pulsator.RefreshAdaptersCommand.Execute(null);

        Assert.Equal(new[] { Adapters.EthernetId, down.Id }, pulsator.AdapterChoices.Select(a => a.Id)); // up first, down listed
        Assert.Equal(Adapters.EthernetId, pulsator.AdapterId);
        Assert.Equal(0, core.TotalDispatches);
        pulsator.Dispose();
    }
}
