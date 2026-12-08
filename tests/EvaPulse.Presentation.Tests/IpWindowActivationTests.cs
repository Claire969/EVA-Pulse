using EvaPulse.Presentation.Workspace;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Phase 6.2.1 package 1: when the floating IP window is asked to come to the foreground (the tray double-click recall
/// tests were superseded in 6.2.2-a3: the tray always shows Pulse Dock). Preserved state only; real foreground activation is a
/// WPF / Windows behaviour checked manually (WINDOWS_VALIDATION.md §17).
/// </summary>
public sealed class IpWindowActivationTests
{
    private const string Eth = Adapters.EthernetId;

    [Fact]
    public async Task Detach_asks_once_for_the_window_in_the_foreground_and_keeps_the_instance_state()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        await world.Pump(vm, () => vm.AddressText.Length > 0);
        vm.AddressText = "192.168.77.150";
        vm.IsPinned = false;
        var bounds = new WindowBounds(200, 150, 340, 480);
        vm.Bounds = bounds;
        var asked = 0;
        vm.WindowActivationRequested += (_, _) => asked++;

        vm.DetachCommand.Execute(null);

        Assert.True(vm.IsFloating);
        Assert.Equal(1, asked);
        Assert.Equal(Eth, vm.AdapterId);
        Assert.Equal("192.168.77.150", vm.AddressText);
        Assert.True(vm.IsDirty);
        Assert.False(vm.IsPinned); // never forced on top
        Assert.Equal(bounds, vm.Bounds);
        Assert.Empty(world.Writer.Requests);
    }

    [Fact]
    public async Task Reads_notifications_pin_and_expand_never_ask_for_the_foreground()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        vm.IsFloating = true; // restored from the layout: no activation either
        var asked = 0;
        vm.WindowActivationRequested += (_, _) => asked++;

        await world.Pump(vm, () => vm.AddressText.Length > 0);
        world.Reader.Set(Eth, Snap4.Dhcp(Eth, "192.168.77.38"));
        vm.NotifyChanged();
        await world.Pump(vm, () => vm.ActualText.Contains(".38", StringComparison.Ordinal));
        vm.PinCommand.Execute(null);
        vm.PinCommand.Execute(null);
        vm.ExpandCommand.Execute(null);

        Assert.Equal(0, asked);
    }

    [Fact]
    public void A_docked_instance_never_asks_for_a_window()
    {
        var world = new IpWorld();
        world.Reader.Set(Eth, Snap4.Dhcp(Eth));
        var vm = world.Create(Eth);
        var asked = 0;
        vm.WindowActivationRequested += (_, _) => asked++;

        vm.RequestWindowActivation();
        vm.DetachCommand.Execute(null);
        vm.DockCommand.Execute(null);
        vm.RequestWindowActivation();

        Assert.Equal(1, asked); // only the Detach
        Assert.False(vm.IsFloating);
    }
}
