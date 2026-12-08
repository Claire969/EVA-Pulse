using System.Text.Json.Nodes;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.2 — Simple / Advanced: an optional capability of the shared shell; per-instance, persisted, migrated (instances
/// saved before r5.2 keep their full view, new ones start Simple); changing it never restarts, resets or sends anything
/// and keeps drafts; Simple data says when it is not current.
/// </summary>
public sealed class PresentationModeTests
{
    [Fact]
    public async Task Only_modules_that_offer_both_views_have_the_toggle()
    {
        await using var harness = new Harness();
        var vm = harness.ViewModel;
        var pulsator = vm.AddPulsator(null);
        var ip = vm.AddIpInstance(Adapters.WifiId, null)!;
        foreach (var module in new HostedModule[] { vm.AccessPoint, ip, vm.ProbeLauncher, pulsator })
        {
            Assert.True(module.SupportsPresentationModes);
            Assert.True(module.TogglePresentationModeCommand.CanExecute(null));
        }

        var sample = (HostedModule)vm.ModuleKit.Open(ModuleKitSampleViewModel.ModuleTypeId);
        Assert.False(sample.SupportsPresentationModes);
        Assert.False(sample.TogglePresentationModeCommand.CanExecute(null));
        sample.PresentationMode = ModulePresentationMode.Advanced;
        Assert.Equal(ModulePresentationMode.Simple, sample.PresentationMode); // ignored
        Assert.Null(sample.WindowState.Mode); // nothing recorded for it
    }

    [Fact]
    public async Task Switching_keeps_the_draft_the_monitoring_and_sends_nothing()
    {
        var world = new IpWorld();
        var ip = world.Create(Adapters.EthernetId);
        world.Reader.Set(Adapters.EthernetId, Snap4.Dhcp(Adapters.EthernetId));
        await world.Pump(ip, () => ip.Snapshot is not null);
        ip.AddressText = "192.168.77.50"; // an edited draft
        ip.PlayStopCommand.Execute(null);
        await world.Pump(ip, () => world.PingCalls > 0);
        var calls = world.PingCalls;
        var consumers = world.Pulse.GetSnapshot().Consumers;

        for (var i = 0; i < 4; i++)
        {
            ip.TogglePresentationModeCommand.Execute(null);
        }

        Assert.Equal("192.168.77.50", ip.AddressText);
        Assert.True(ip.IsDirty);
        Assert.True(ip.IsPinging); // still monitoring
        Assert.Equal(calls, world.PingCalls); // the switch itself sent nothing
        Assert.Equal(consumers, world.Pulse.GetSnapshot().Consumers);
        ip.Dispose();
    }

    [Fact]
    public async Task A_running_pulsator_keeps_running_across_switches()
    {
        var clock = new FakeClock();
        await using var core = new EvaPulse.Core.Pulse.PulseCore(clock, new ManualTime(), new EvaPulse.Core.Pulse.PulseCoreOptions { ManualScheduling = true });
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), Adapters.EthernetId, new PulsatorServices { Pulse = core, Adapters = () => [Adapters.Ethernet] });
        pulsator.Play();
        var dispatches = core.TotalDispatches;

        pulsator.PresentationMode = ModulePresentationMode.Advanced;
        pulsator.PresentationMode = ModulePresentationMode.Simple;

        Assert.Equal(PulsatorRunState.Running, pulsator.RunState);
        Assert.Equal(dispatches, core.TotalDispatches);
        pulsator.Dispose();
    }

    [Fact]
    public async Task Modes_are_per_instance_persisted_and_new_instances_start_simple()
    {
        string file;
        Guid wifi, eth;
        await using (var first = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]))
        {
            var vm = first.ViewModel;
            Assert.Equal(ModulePresentationMode.Simple, vm.AccessPoint.PresentationMode); // fresh: Simple
            var a = vm.AddIpInstance(Adapters.WifiId, null)!;
            var b = vm.AddIpInstance(Adapters.EthernetId, null)!;
            Assert.True(a.IsSimple && b.IsSimple);
            b.PresentationMode = ModulePresentationMode.Advanced;
            vm.AccessPoint.PresentationMode = ModulePresentationMode.Advanced;
            var pulsator = vm.AddPulsator(null);
            Assert.True(pulsator.IsSimple);
            pulsator.IsPinned = true; // any save
            (wifi, eth) = (a.InstanceId, b.InstanceId);
            file = first.Files.Files[Harness.SettingsPath];
        }

        await using var second = new Harness(file, adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm2 = second.ViewModel;
        Assert.Equal(ModulePresentationMode.Advanced, vm2.AccessPoint.PresentationMode);
        Assert.Equal(ModulePresentationMode.Simple, vm2.IpInstances.Single(i => i.InstanceId == wifi).PresentationMode);
        Assert.Equal(ModulePresentationMode.Advanced, vm2.IpInstances.Single(i => i.InstanceId == eth).PresentationMode);
        Assert.Equal(ModulePresentationMode.Simple, Assert.Single(vm2.Pulsators).PresentationMode);
    }

    [Fact]
    public async Task Instances_saved_before_r5_2_keep_their_full_view()
    {
        string file;
        await using (var first = new Harness(adapters: [Adapters.Wifi]))
        {
            first.ViewModel.AddIpInstance(Adapters.WifiId, null);
            first.ViewModel.AddPulsator(null);
            first.ViewModel.ToggleProbeLauncherCommand.Execute(null);
            first.ViewModel.ProbeLauncher.IsPinned = true;
            first.ViewModel.AccessPoint.IsPinned = true;
            file = first.Files.Files[Harness.SettingsPath];
        }

        // A pre-r5.2 file: no "mode" anywhere.
        var root = JsonNode.Parse(file)!.AsObject();
        void Strip(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    o.Remove("mode");
                    foreach (var child in o.Select(p => p.Value).ToList())
                    {
                        Strip(child);
                    }

                    break;
                case JsonArray list:
                    foreach (var child in list)
                    {
                        Strip(child);
                    }

                    break;
            }
        }

        Strip(root);
        Assert.DoesNotContain("\"mode\"", root.ToJsonString(), StringComparison.Ordinal);

        await using var second = new Harness(root.ToJsonString(), adapters: [Adapters.Wifi]);
        var vm = second.ViewModel;
        Assert.Equal(ModulePresentationMode.Advanced, vm.AccessPoint.PresentationMode);
        Assert.Equal(ModulePresentationMode.Advanced, Assert.Single(vm.IpInstances).PresentationMode);
        Assert.Equal(ModulePresentationMode.Advanced, Assert.Single(vm.Pulsators).PresentationMode);
        Assert.Equal(ModulePresentationMode.Advanced, vm.ProbeLauncher.PresentationMode);
    }

    [Fact]
    public void The_window_contract_records_the_mode_and_rejects_unknown_values()
    {
        var state = ModuleWindowState.Window with { Mode = ModulePresentationMode.Simple };
        var node = state.WriteTo(new JsonObject());
        Assert.Equal("simple", (string?)node["mode"]);
        Assert.Equal(state, ModuleWindowState.ReadFrom(node, ModuleWindowState.Window, out var invalid));
        Assert.False(invalid);

        node["mode"] = "fancy";
        var read = ModuleWindowState.ReadFrom(node, ModuleWindowState.Window, out invalid);
        Assert.True(invalid);
        Assert.Null(read.Mode);
        Assert.Equal(ModulePresentationMode.Advanced, read.SavedBeforeModes().Mode);
        Assert.Equal(ModulePresentationMode.Simple, state.SavedBeforeModes().Mode); // a recorded mode is kept
    }

    [Fact]
    public async Task The_simple_ip_view_says_when_values_are_not_current()
    {
        var world = new IpWorld();
        var ip = world.Create(Adapters.EthernetId);
        Assert.Equal("Not available yet", ip.SimpleFreshness);
        Assert.False(ip.IsSimpleCurrent);

        world.Reader.Set(Adapters.EthernetId, Snap4.Dhcp(Adapters.EthernetId));
        await world.Pump(ip, () => ip.IsSimpleCurrent);
        Assert.Equal("Current", ip.SimpleFreshness);
        Assert.Equal("192.168.77.37", ip.SimpleAddress);
        Assert.Equal("192.168.77.1", ip.SimpleGateway);
        Assert.StartsWith("DHCP", ip.SimpleModeLine, StringComparison.Ordinal);

        world.Reader.Set(Adapters.EthernetId, Snap4.Down(Adapters.EthernetId));
        ip.NotifyChanged();
        await world.Pump(ip, () => !ip.IsSimpleCurrent);
        Assert.StartsWith("Last known", ip.SimpleFreshness, StringComparison.Ordinal);
        Assert.Equal("Disconnected", ip.SimpleLinkState);
        ip.Dispose();
    }

    [Fact]
    public void The_signal_dial_maps_dbm_not_the_quality_percentage()
    {
        Assert.Equal(0, AccessPointModuleViewModel.SignalFractionOf(-90));
        Assert.Equal(0.5, AccessPointModuleViewModel.SignalFractionOf(-60), 3);
        Assert.Equal(1, AccessPointModuleViewModel.SignalFractionOf(-30));
        Assert.Equal(1, AccessPointModuleViewModel.SignalFractionOf(-20));
        Assert.Equal(0, AccessPointModuleViewModel.SignalFractionOf(null));
    }

    [Fact]
    public void A_mode_change_resizes_locally_and_never_saves_geometry()
    {
        var layout = WorkspaceLayout.Default;
        var ap = new AccessPointModuleViewModel(new EvaPulse.Core.AccessPoints.AccessPointDirectory(Ap.Vendors()), layout, new ManualTime());
        var workspace = new WorkspaceViewModel(layout, ap);
        var saved = new List<WorkspaceLayout>();
        workspace.LayoutChanged += (_, l) => saved.Add(l);
        workspace.SetAreaSize(1000, 600);

        ap.PresentationMode = ModulePresentationMode.Advanced; // the view reports its new height …
        ap.ReportMeasuredHeights(520, 540);

        var only = Assert.Single(saved); // … the mode is saved, the topology is the base one
        Assert.Equal(ModulePresentationMode.Advanced, only.AccessPointMode);
        Assert.Equal(layout.Topology, only.Topology);
        Assert.Equal(layout.Topology, workspace.Layout.Topology);
    }
}
