using System.Text.Json.Nodes;
using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-r4 — Module Kit contract: a trusted module registered with a factory opens, docks, detaches, keeps its own
/// identity, interface selection and settings, is restored where it was and is forgotten when closed — through the
/// generic coordinator and hosts only, without sending anything.
/// </summary>
public sealed class ModuleKitTests
{
    private static ModuleKitSampleViewModel OpenSample(EvaPulse.Presentation.MainViewModel vm) =>
        (ModuleKitSampleViewModel)vm.ModuleKit.Open(ModuleKitSampleViewModel.ModuleTypeId);

    [Fact]
    public async Task The_catalogue_comes_from_the_registry()
    {
        await using var harness = new Harness();
        var vm = harness.ViewModel;

        // only types with a factory open through the generic path (r5.3: the Theme Gallery joined the sample)
        Assert.Equal(new[] { ModuleKitSampleViewModel.ModuleTypeId, EvaPulse.Presentation.Themes.ThemeGalleryViewModel.ModuleTypeId,
            EvaPulse.Presentation.Themes.ThemeEditorViewModel.ModuleTypeId },
            vm.ModuleKit.Catalogue.Select(e => e.TypeId));
        var entry = vm.ModuleKit.Catalogue[0];
        Assert.True(entry.OpenCommand.CanExecute(entry.TypeId));
        Assert.False(entry.OpenCommand.CanExecute("pulsator")); // typed owner
        Assert.Equal(new[] { "accessPoint", "ipConfiguration" }, vm.Launcher.Registry.Select(d => d.TypeId));
        Assert.Throws<InvalidOperationException>(() => vm.ModuleKit.Open("pulsator"));
    }

    [Fact]
    public async Task A_sample_opens_with_its_own_identity_and_selection_and_sends_nothing()
    {
        await using var harness = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = harness.ViewModel;
        var selections = vm.Interfaces.SelectionCount;
        var before = vm.Pulse.GetSnapshot();

        var first = OpenSample(vm);
        var second = OpenSample(vm);
        first.AdapterId = Adapters.EthernetId;
        second.AdapterId = Adapters.WifiId;

        Assert.NotEqual(first.Id, second.Id);
        Assert.StartsWith("moduleKitSample:", first.Id, StringComparison.Ordinal);
        Assert.Equal(Adapters.EthernetId, first.AdapterId); // independent selections
        Assert.Equal(Adapters.WifiId, second.AdapterId);
        Assert.Equal(selections + 2, vm.Interfaces.SelectionCount);
        Assert.Contains(first, vm.OpenModules);
        Assert.True(first.IsWindowed); // default presentation: its own window

        for (var i = 0; i < 5; i++)
        {
            harness.Clock.Elapsed += TimeSpan.FromSeconds(1);
            vm.ModuleKit.Tick();
        }

        Assert.Equal("5 s", first.OpenFor);
        var after = vm.Pulse.GetSnapshot();
        Assert.Equal(before.TotalDispatches, after.TotalDispatches);
        Assert.Equal(before.Streams.Count, after.Streams.Count);
    }

    [Fact]
    public async Task A_sample_docks_and_detaches_through_the_shared_shell()
    {
        await using var harness = new Harness();
        var vm = harness.ViewModel;
        vm.IsWorkspaceVisible = true;
        var sample = OpenSample(vm);

        sample.MoveTo(DockZone.Bottom);
        Assert.True(sample.IsDockedPresentation);
        Assert.Contains(sample, vm.Workspace.ModulesIn(DockZone.Bottom));
        Assert.Contains(sample.ZoneChoices, c => c.IsCurrent && c.Zone == DockZone.Bottom);

        sample.DetachCommand.Execute(null);
        Assert.True(sample.IsWindowed);
        Assert.DoesNotContain(sample, vm.Workspace.ModulesIn(DockZone.Bottom));
    }

    [Fact]
    public async Task A_sample_is_restored_where_it_was_with_its_settings_and_forgotten_when_closed()
    {
        string file;
        string id;
        await using (var first = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]))
        {
            var sample = OpenSample(first.ViewModel);
            id = sample.Id;
            sample.AdapterId = Adapters.EthernetId;
            sample.Note = "Stage left switch";
            sample.MoveTo(DockZone.Left);
            file = first.Files.Files[Harness.SettingsPath];
        }

        var state = JsonNode.Parse(file)![ModuleCoordinator.StateSection]![id]!.AsObject();
        Assert.Equal("Stage left switch", (string?)state["note"]);
        Assert.Equal(ModuleStateVersion.Current, ModuleStateVersion.Of(state));

        await using var second = new Harness(file, adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var restored = Assert.IsType<ModuleKitSampleViewModel>(Assert.Single(second.ViewModel.ModuleKit.OpenModules));
        Assert.Equal(id, restored.Id);
        Assert.Equal("Stage left switch", restored.Note);
        Assert.Equal(Adapters.EthernetId, restored.AdapterId);
        Assert.Contains(restored, second.ViewModel.Workspace.ModulesIn(DockZone.Left));
        var selections = second.ViewModel.Interfaces.SelectionCount;

        restored.CloseCommand.Execute(null);
        Assert.Empty(second.ViewModel.ModuleKit.OpenModules);
        Assert.DoesNotContain(restored, second.ViewModel.OpenModules);
        Assert.Null(second.ViewModel.Workspace.HostedPlacement(id)); // a closed instance is forgotten …
        Assert.Equal(selections - 1, second.ViewModel.Interfaces.SelectionCount); // … its selection released …
        var saved = JsonNode.Parse(second.Files.Files[Harness.SettingsPath])![ModuleCoordinator.StateSection]!.AsObject();
        Assert.False(saved.ContainsKey(id)); // … and its settings removed
    }

    [Fact]
    public async Task A_malformed_saved_instance_is_left_untouched_and_not_hosted()
    {
        string file;
        await using (var first = new Harness())
        {
            OpenSample(first.ViewModel);
            file = first.Files.Files[Harness.SettingsPath];
        }

        var root = JsonNode.Parse(file)!.AsObject();
        var entry = root[EvaPulse.Presentation.MainViewModel.WorkspaceSection]!["modules"]!.AsArray()
            .OfType<JsonObject>().Single(m => (string?)m["id"] == ModuleKitSampleViewModel.ModuleTypeId);
        entry["instance"] = "moduleKitSample:not-a-guid";

        await using var second = new Harness(root.ToJsonString());
        Assert.Empty(second.ViewModel.ModuleKit.OpenModules);
        Assert.NotNull(second.ViewModel.Workspace.HostedPlacement("moduleKitSample:not-a-guid")); // kept as it was
    }

    [Fact]
    public void A_factory_that_returns_another_identity_is_refused()
    {
        var registry = new ModuleRegistry();
        registry.Register(ModuleKitSampleViewModel.Descriptor with
        {
            TypeId = "brokenSample",
            Factory = c => new ModuleKitSampleViewModel(c with { Descriptor = ModuleKitSampleViewModel.Descriptor }),
        });

        var services = new ModuleServices { Interfaces = new EvaPulse.Presentation.Interfaces.InterfaceContext(() => [], null, new FakeClock()), Clock = new FakeClock() };
        var layout = WorkspaceLayout.Default;
        var workspace = new WorkspaceViewModel(layout, new AccessPointModuleViewModel(new EvaPulse.Core.AccessPoints.AccessPointDirectory(Ap.Vendors()), layout, new ManualTime()));
        var store = new ModuleStateStore(_ => null, (_, _) => true, _ => null, (_, _, _) => { });
        var coordinator = new ModuleCoordinator(registry, workspace, services, store, () => false, _ => { }, _ => { }, () => { });

        Assert.Throws<InvalidOperationException>(() => coordinator.Open("brokenSample"));
        Assert.Empty(coordinator.OpenModules);
        Assert.Empty(workspace.HostedModules);
        Assert.Equal(0, services.Interfaces.SelectionCount); // the refused instance was disposed
    }
}
