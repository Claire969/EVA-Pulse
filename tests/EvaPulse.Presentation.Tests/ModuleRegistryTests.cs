using System.Text.Json.Nodes;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-r3 — the module registry and the common placement form: stable type ids distinct from instance ids, instancing,
/// duplicate and malformed ids refused, saved placements of every type (including types this build does not host) read
/// and written back without loss, topology changes applied to every module type.
/// </summary>
public sealed class ModuleRegistryTests
{
    private static readonly WindowBounds Somewhere = new(100, 60, 420, 360);

    [Fact]
    public void Registration_refuses_duplicate_and_malformed_type_ids()
    {
        var registry = new ModuleRegistry();
        registry.Register(new ModuleDescriptor { TypeId = "sample", DisplayName = "Sample" });

        Assert.Throws<ArgumentException>(() => registry.Register(new ModuleDescriptor { TypeId = "sample", DisplayName = "Again" }));
        Assert.Throws<ArgumentException>(() => registry.Register(new ModuleDescriptor { TypeId = "Bad-Id", DisplayName = "Bad" }));
        Assert.Throws<ArgumentException>(() => registry.Register(new ModuleDescriptor { TypeId = "x", DisplayName = "Short" }));
        Assert.Throws<ArgumentException>(() => registry.Register(new ModuleDescriptor { TypeId = "noname", DisplayName = " " }));
        Assert.Single(registry.Descriptors);
        Assert.Null(registry.Find("spectrum"));
        Assert.Throws<KeyNotFoundException>(() => registry.Get("spectrum"));
    }

    [Fact]
    public void Type_ids_are_distinct_from_instance_ids()
    {
        var single = new ModuleDescriptor { TypeId = "probeLauncher", DisplayName = "Probe Launcher" };
        var multiple = new ModuleDescriptor { TypeId = "pulsator", DisplayName = "Pulsator", Instancing = ModuleInstancing.Multiple };
        var ip = new ModuleDescriptor { TypeId = "ipConfiguration", DisplayName = "IP", Instancing = ModuleInstancing.Multiple, InstancePrefix = "ip" };
        var id = Guid.NewGuid();

        Assert.Equal("probeLauncher", single.InstanceId(id));
        Assert.Equal("pulsator:" + id.ToString("N"), multiple.InstanceId(id));
        Assert.Equal("ip:" + id.ToString("N"), ip.InstanceId(id));
    }

    [Fact]
    public async Task The_built_in_registry_describes_every_module_view_model()
    {
        var registry = MainViewModel.CreateRegistry();
        Assert.Equal(new[] { "accessPoint", "ipConfiguration", "probeLauncher", "pulsator", "moduleKitSample", "themeGallery", "spaceShipyard" }, registry.Descriptors.Select(d => d.TypeId));
        Assert.All(registry.Descriptors, d => Assert.True(d.CanDock));

        await using var harness = new Harness();
        var vm = harness.ViewModel;
        var pulsator = vm.AddPulsator(null);
        var ip = vm.AddIpInstance(Adapters.WifiId, null)!;
        foreach (var module in new HostedModule[] { vm.AccessPoint, vm.ProbeLauncher, pulsator, ip })
        {
            var descriptor = registry.Get(module.TypeId);
            Assert.Equal(module.Id, descriptor.InstanceId(module is PulsatorViewModel p ? p.InstanceId : module is IpInstanceViewModel i ? i.InstanceId : Guid.Empty));
        }
    }

    [Fact]
    public void Hosted_placements_round_trip_and_keep_keys_this_build_does_not_manage()
    {
        var json = """
            { "version": 2, "modules": [
              { "id": "accessPoint", "zone": "left" },
              { "id": "pulsator", "instance": "pulsator:0123456789abcdef0123456789abcdef", "zone": "bottom", "open": true,
                "floating": false, "pinned": true, "futureKey": { "a": 1 } },
              { "id": "spectrum", "instance": "spectrum", "zone": "right", "open": false, "floating": true,
                "bounds": { "left": 100, "top": 60, "width": 420, "height": 360 }, "bands": [ 2, 5 ] }
            ] }
            """;
        var warnings = new List<string>();
        var layout = WorkspaceLayout.FromJson(JsonNode.Parse(json), warnings);

        Assert.Empty(warnings);
        Assert.Equal(2, layout.HostedModules.Count);
        var pulsator = layout.HostedModules[0];
        Assert.Equal("pulsator", pulsator.TypeId);
        Assert.Equal(DockZone.Bottom, pulsator.Zone);
        Assert.True(pulsator.IsDocked);
        Assert.True(pulsator.Window.Pinned);
        var spectrum = layout.HostedModules.Find("spectrum")!; // a type this build does not host: kept as it is
        Assert.False(spectrum.Open);
        Assert.Equal(Somewhere, spectrum.Window.Bounds);

        var written = layout.ToJson().ToJsonString();
        Assert.Contains("\"futureKey\":{\"a\":1}", written, StringComparison.Ordinal);
        Assert.Contains("\"bands\":[2,5]", written, StringComparison.Ordinal);
        Assert.Equal(layout, WorkspaceLayout.FromJson(JsonNode.Parse(written), warnings));
        Assert.Empty(warnings);
    }

    [Fact]
    public void Entries_without_identity_are_ignored_and_duplicate_instances_keep_the_first()
    {
        var json = """
            { "modules": [
              { "id": "pulsator", "zone": "right" },
              { "id": "pulsator", "instance": "pulsator:aa", "zone": "left" },
              { "id": "pulsator", "instance": "pulsator:aa", "zone": "bottom" }
            ] }
            """;
        var warnings = new List<string>();
        var layout = WorkspaceLayout.FromJson(JsonNode.Parse(json), warnings);

        var entry = Assert.Single(layout.HostedModules);
        Assert.Equal(DockZone.Left, entry.Zone);
        Assert.Single(warnings); // the duplicate is reported, nothing else is lost
    }

    [Fact]
    public void A_6_5_r2_workspace_is_read_and_written_unchanged()
    {
        var ip = new IpInstanceLayout(Guid.NewGuid(), Adapters.EthernetId, DockZone.Bottom, false, null, false, "1.1.1.1");
        var r2 = WorkspaceLayout.Default with { IpInstances = new IpInstanceList([ip]), AccessPointFloating = true, AccessPointBounds = Somewhere };
        var json = r2.ToJson().ToJsonString();

        var read = WorkspaceLayout.FromJson(JsonNode.Parse(json), new List<string>());

        Assert.Empty(read.HostedModules);
        Assert.Equal(json, read.ToJson().ToJsonString());
        Assert.DoesNotContain(ModuleStateVersion.Key, json, StringComparison.Ordinal); // no hosted entry, nothing new written
    }

    [Fact]
    public void Placements_give_every_module_type_the_same_form_and_write_back_to_its_own_storage()
    {
        var ip = new IpInstanceLayout(Guid.NewGuid(), Adapters.EthernetId, DockZone.Right, false, null, false, "1.1.1.1");
        var hosted = new HostedModuleLayout("probeLauncher", "probeLauncher", DockZone.Right, true, ModuleWindowState.Window);
        var layout = WorkspaceLayout.Default with { IpInstances = new IpInstanceList([ip]), HostedModules = new HostedModuleList([hosted]) };

        Assert.Equal(new[] { "accessPoint", WorkspaceLayout.IpModuleId(ip.InstanceId), "probeLauncher" }, layout.Placements.Select(p => p.InstanceId));

        var ap = layout.PlacementOf("accessPoint")!;
        var next = layout.WithPlacement(ap with { Zone = DockZone.Bottom, Window = ap.Window with { Floating = true, Pinned = true } });
        Assert.Equal(DockZone.Bottom, next.AccessPointZone);
        Assert.True(next.AccessPointFloating && next.AccessPointPinned);

        var ipPlacement = next.PlacementOf(WorkspaceLayout.IpModuleId(ip.InstanceId))!;
        next = next.WithPlacement(ipPlacement with { Zone = DockZone.Left, Window = ipPlacement.Window with { Minimized = true, Floating = true } });
        Assert.Equal(DockZone.Left, next.IpInstances[0].Zone);
        Assert.True(next.IpInstances[0].Minimized);
        Assert.Equal("1.1.1.1", next.IpInstances[0].PingTarget); // the rest of its entry is untouched

        next = next.WithPlacement(hosted with { Zone = DockZone.Bottom });
        Assert.Equal(DockZone.Bottom, next.HostedModules.Find("probeLauncher")!.Zone);
    }

    [Fact]
    public void Topology_changes_and_session_rules_apply_to_hosted_modules()
    {
        var hosted = new HostedModuleLayout("pulsator", "pulsator:aa", new DockZone("zone-9"), true, ModuleWindowState.Docked);
        var layout = (WorkspaceLayout.Default with { HostedModules = new HostedModuleList([hosted]) }).Clamped();
        Assert.Equal(DockZone.Right, layout.HostedModules[0].Zone); // a zone that does not exist is fixed

        var bottomOnly = layout.WithPlacement(layout.HostedModules[0] with { Zone = DockZone.Bottom });
        var merged = bottomOnly.WithTopology(DockTopology.Classic(0.5, 0.7));
        Assert.True(merged.Topology.Contains(merged.HostedModules[0].Zone));

        var withoutSession = bottomOnly.WithoutSession();
        Assert.False(withoutSession.HostedModules[0].Open); // closed, placement kept
        Assert.Equal(DockZone.Bottom, withoutSession.HostedModules[0].Zone);

        var plain = (bottomOnly with { HostedModules = new HostedModuleList([bottomOnly.HostedModules[0] with { Window = ModuleWindowState.Window with { Pinned = true, Bounds = Somewhere } }]) })
            .WithoutPlacement();
        Assert.Equal(DockZone.Right, plain.HostedModules[0].Zone);
        Assert.False(plain.HostedModules[0].Window.Pinned);
        Assert.Null(plain.HostedModules[0].Window.Bounds);
    }
}
