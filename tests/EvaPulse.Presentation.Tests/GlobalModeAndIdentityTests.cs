using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>r5.3 — global Simple / Advanced from the Dock, new display names with unchanged ids, Dock visibility vs activity.</summary>
public sealed class GlobalModeAndIdentityTests
{
    [Fact]
    public async Task The_global_mode_reports_mixed_and_sets_every_open_compatible_module()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var ip = vm.AddIpInstance(Adapters.EthernetId, null)!;
        var pulsator = vm.AddPulsator(null);
        pulsator.Hide(); // hidden instances are included
        var sample = (HostedModule)vm.ModuleKit.Open(ModuleKitSampleViewModel.ModuleTypeId);
        ip.AddressText = "10.9.9.9"; // a draft
        var dispatches = vm.Pulse.TotalDispatches;

        vm.SyncGlobalMode();
        Assert.Equal(GlobalModeState.Simple, vm.GlobalMode); // new instances start Simple
        Assert.DoesNotContain(sample, vm.ModeModules); // no modes: not counted, never changed

        ip.PresentationMode = ModulePresentationMode.Advanced; // a header toggle
        vm.SyncGlobalMode();
        Assert.Equal(GlobalModeState.Mixed, vm.GlobalMode);
        Assert.StartsWith("Mixed:", vm.GlobalModeText, StringComparison.Ordinal);

        vm.ToggleGlobalModeCommand.Execute(null); // documented rule: Mixed → all Simple
        Assert.All(vm.ModeModules, m => Assert.True(m.IsSimple));
        Assert.Equal(GlobalModeState.Simple, vm.GlobalMode);

        vm.SetAllAdvancedCommand.Execute(null);
        Assert.All(vm.ModeModules, m => Assert.True(m.IsAdvanced));
        Assert.Equal(GlobalModeState.Advanced, vm.GlobalMode);
        Assert.True(pulsator.IsAdvanced);

        Assert.False(vm.IsProbeLauncherVisible); // closed modules are not opened
        Assert.DoesNotContain(vm.ProbeLauncher, vm.ModeModules);
        Assert.Equal("10.9.9.9", ip.AddressText);
        Assert.Equal(dispatches, vm.Pulse.TotalDispatches);
        Assert.Contains("\"mode\": \"advanced\"", h.Files.Files[Harness.SettingsPath], StringComparison.Ordinal); // per-instance persistence
    }

    [Fact]
    public async Task With_no_compatible_module_open_the_global_command_does_nothing()
    {
        await using var h = new Harness();
        var vm = h.ViewModel;
        vm.AccessPoint.CloseCommand.Execute(null); // the only one open by default
        vm.SyncGlobalMode();
        Assert.Equal(GlobalModeState.None, vm.GlobalMode);
        Assert.False(vm.ToggleGlobalModeCommand.CanExecute(null));
    }

    [Fact]
    public void Display_names_change_while_ids_stay()
    {
        var registry = MainViewModel.CreateRegistry();
        Assert.Equal("WiFi Comms", registry.Get(WorkspaceLayout.AccessPointModuleId).DisplayName);
        Assert.Equal("IP Navigator", registry.Get(WorkspaceLayout.IpConfigurationModuleId).DisplayName);
        Assert.Equal("Probe Launcher", registry.Get("probeLauncher").DisplayName);
        Assert.Equal("Pulsator", registry.Get("pulsator").DisplayName);
        Assert.Equal("accessPoint", WorkspaceLayout.AccessPointModuleId);
        Assert.Equal("ipConfiguration", WorkspaceLayout.IpConfigurationModuleId);
    }

    [Fact]
    public async Task Titles_keep_the_adapter_suffix_and_old_layouts_still_load()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = h.ViewModel.AddIpInstance(Adapters.EthernetId, null)!;
        Assert.Equal("IP Navigator — Ethernet", ip.Title);
        Assert.Equal("WiFi Comms", h.ViewModel.AccessPoint.Title);
        h.ViewModel.Launcher.Sync();
        Assert.Contains(h.ViewModel.Launcher.IpItems, i => i.ShortLabel == "Ethernet");
        Assert.Equal("WiFi Comms", h.ViewModel.Launcher.AccessPointItem!.ShortLabel);

        await using var again = new Harness(h.Files.Files[Harness.SettingsPath], adapters: [Adapters.Wifi, Adapters.Ethernet]);
        Assert.Single(again.ViewModel.IpInstances); // same saved ids and keys
    }

    [Fact]
    public async Task Dock_icon_colour_follows_visibility_not_monitoring()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi]);
        var vm = h.ViewModel;
        var pulsator = vm.AddPulsator(null);
        Assert.False(vm.IsAnyPulsatorRunning);
        vm.ActivateModule(pulsator);
        Assert.Equal(pulsator.IsVisiblyPresented, vm.IsAnyPulsatorVisible);

        pulsator.Hide();
        Assert.False(vm.IsAnyPulsatorVisible);
        Assert.False(vm.IsThemeGalleryVisible);
        vm.ToggleThemeGalleryCommand.Execute(null);
        Assert.Equal(vm.ModuleKit.OpenModules.Single().IsVisiblyPresented, vm.IsThemeGalleryVisible);
    }
}
