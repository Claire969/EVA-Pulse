using EvaPulse.Core.Models;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// Pulse Dock content (6.2.2-a2 look, 6.2.2-a3 structure): one tile per module type, the IP flyout list, last-used
/// recall, interface icons and the constant tray routing. Window geometry, rendering, flyout placement and DPI are
/// checked on Windows (WINDOWS_VALIDATION.md §20–§21).
/// </summary>
public sealed class PulseDockLayoutTests
{
    private static NetworkAdapterInfo Wired(int n) =>
        new($"{{33333333-3333-3333-3333-00000000000{n}}}", $"Ethernet {n}", "Test wired", AdapterKind.Ethernet, true, $"AA-BB-CC-00-01-0{n}", 1_000_000_000, false);

    // ----- One tile per module type ------------------------------------------------------------------------------

    [Fact]
    public async Task One_ip_tile_whatever_the_number_of_interfaces_and_every_instance_stays_reachable()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet, Wired(1), Wired(2), Wired(3)]);
        var dock = h.ViewModel.Launcher;
        Assert.Equal("IP Configuration, none open", dock.IpTileAutomationName);
        Assert.Equal(ModulePlacement.Closed, dock.IpTilePlacement);
        Assert.Equal(string.Empty, dock.IpCountText);

        for (var i = 0; i < 5; i++)
        {
            h.ViewModel.AddIpInstance(null, null);
        }

        Assert.Equal(5, dock.IpOpenCount);
        Assert.Equal("5", dock.IpCountText);
        Assert.Equal(5, dock.IpItems.Count); // the flyout lists them all; the tile stays one tile
        Assert.All(dock.IpItems, i => Assert.NotNull(i.Module));
        Assert.Equal(5, dock.IpItems.Select(i => i.Key).Distinct().Count());
        Assert.Equal(ModulePlacement.Visible, dock.IpTilePlacement); // compact: shown as (recalled) windows
        // Phase 6.3.2-a1 wording: open count, visible count, then the presentations (supersedes "5 open: 5 shown").
        Assert.Equal("IP Configuration, 5 open, 5 shown: 5 window", dock.IpTileAutomationName);
        Assert.Equal("5 shown", dock.IpVisibleText);
        Assert.Same(dock.AccessPointItem, dock.Find(WorkspaceLayout.AccessPointModuleId));
    }

    [Fact]
    public async Task Flyout_lists_open_instances_only_and_a_closed_one_leaves_at_once()
    {
        // Phase 6.2.2-a4 (supersedes the a3 "remembered closed interfaces in the list" test).
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var dock = h.ViewModel.Launcher;
        var wifi = h.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
        var eth = h.ViewModel.AddIpInstance(Adapters.EthernetId, null)!;

        wifi.MinimizeCommand.Execute(null); // minimized is not closed
        Assert.Equal(2, dock.IpItems.Count);

        h.ViewModel.CloseIpInstance(wifi.InstanceId);
        Assert.Same(eth, Assert.Single(dock.IpItems).Module);
        Assert.Equal("1", dock.IpCountText);
        Assert.NotNull(dock.Find("closed:" + Adapters.WifiId.ToUpperInvariant())); // remembered internally…
        Assert.DoesNotContain(dock.IpItems, i => i.IsClosed);                     // …but never listed

        var reopened = h.ViewModel.AddIpInstance(null, null)!; // "Add new IP…": the next free interface, with its memory
        Assert.Equal(wifi.InstanceId, reopened.InstanceId);
        Assert.Equal(2, dock.IpItems.Count);

        dock.AddIpCommand.Execute(null); // every interface open: shown, never duplicated
        Assert.Equal(2, h.ViewModel.IpInstances.Count);
    }

    [Fact]
    public async Task A_refused_close_keeps_its_row_and_closing_the_last_one_empties_the_list()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var dock = h.ViewModel.Launcher;
        var ip = h.ViewModel.AddIpInstance(Adapters.EthernetId, null)!;
        ip.AddressText = "10.0.0.20";

        h.ConfirmAnswer = false;
        dock.Find(ip.Id)!.CloseCommand.Execute(null);
        Assert.Single(dock.IpItems); // close refused (edited draft kept): the row stays

        h.ConfirmAnswer = true;
        dock.Find(ip.Id)!.CloseCommand.Execute(null);
        Assert.Empty(dock.IpItems);
        Assert.Equal(string.Empty, dock.IpCountText);
        Assert.Equal(ModulePlacement.Closed, dock.IpTilePlacement);
        Assert.Null(h.ViewModel.LastUsedIp()); // no stale last-used pointer
    }

    // ----- Phase 6.3.2-a1: family-wide show / hide (supersedes the last-used recall of the IP tile) ----------------

    [Fact]
    public async Task Ip_tile_shows_or_hides_the_whole_ip_family_in_both_modes_and_never_creates_or_closes()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var dock = h.ViewModel.Launcher;
        var flyouts = 0;
        dock.IpFlyoutRequested += (_, _) => flyouts++;

        dock.IpTileCommand.Execute(null); // nothing open: the list, never an arbitrary new instance
        Assert.Equal(1, flyouts);
        Assert.Empty(h.ViewModel.IpInstances);

        // Compact: both open as recalled windows (visible) → the tile hides them all; again → shows them all.
        var wifi = h.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
        var eth = h.ViewModel.AddIpInstance(Adapters.EthernetId, null)!;
        dock.IpTileCommand.Execute(null);
        Assert.True(wifi.IsHidden && eth.IsHidden);
        Assert.False(dock.IsIpFamilyVisible);
        Assert.Equal("hidden", dock.IpVisibleText);
        Assert.Equal(2, dock.IpOpenCount); // the active count includes hidden instances
        dock.IpTileCommand.Execute(null);
        Assert.True(wifi.IsWindowed && eth.IsWindowed);
        Assert.Equal(2, dock.IpVisibleCount);

        // Mixed: one minimised, one hidden from its own row → none visible → the tile shows both (minimised restored).
        wifi.MinimizeCommand.Execute(null);
        dock.Find(eth.Id)!.ActivateCommand.Execute(null); // a flyout row toggles one instance only
        Assert.True(eth.IsHidden);
        Assert.True(wifi.IsMinimized);
        dock.IpTileCommand.Execute(null);
        Assert.False(wifi.IsMinimized);
        Assert.True(wifi.IsWindowed && !eth.IsHidden);

        // Expanded with one docked: any visible → hide all (docked included); again → docked back in its zone, window shown.
        eth.DockCommand.Execute(null);
        Assert.True(h.ViewModel.IsWorkspaceVisible);
        dock.IpTileCommand.Execute(null);
        Assert.True(wifi.IsHidden && eth.IsHidden);
        Assert.DoesNotContain(eth, h.ViewModel.Workspace.RightModules); // no placeholder…
        Assert.Equal(DockZone.Right, Assert.Single(h.ViewModel.Workspace.Layout.IpInstances, e => e.InstanceId == eth.InstanceId).Zone); // …zone kept
        dock.IpTileCommand.Execute(null);
        Assert.Contains(eth, h.ViewModel.Workspace.RightModules);
        // wifi was a recalled (Workspace-assigned) window, hidden: shown while expanded, it returns to its zone.
        Assert.Contains(wifi, h.ViewModel.Workspace.RightModules);
        Assert.False(wifi.IsWindowed);
        Assert.False(h.ViewModel.Workspace.IsAccessPointOpen); // the IP family only
        Assert.Equal(2, h.ViewModel.IpInstances.Count);
        Assert.False(h.ViewModel.IsRunning);

        h.ViewModel.CloseIpInstance(wifi.InstanceId);
        h.ViewModel.CloseIpInstance(eth.InstanceId);
        Assert.Null(h.ViewModel.LastUsedIp());
        dock.IpTileCommand.Execute(null);
        Assert.Equal(2, flyouts);
        Assert.Empty(h.ViewModel.IpInstances); // closed instances are not reopened by the tile
    }

    [Fact]
    public async Task Closing_from_the_flyout_keeps_the_draft_safeguard()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var ip = h.ViewModel.AddIpInstance(Adapters.EthernetId, null)!;
        ip.AddressText = "10.0.0.20";

        h.ConfirmAnswer = false;
        h.ViewModel.Launcher.Find(ip.Id)!.CloseCommand.Execute(null);

        Assert.Same(ip, Assert.Single(h.ViewModel.IpInstances));
        Assert.Single(h.ConfirmMessages);
    }

    // ----- Tray: always Pulse Dock -------------------------------------------------------------------------------

    [Fact]
    public async Task Tray_double_click_always_targets_pulse_dock_and_changes_nothing()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        Assert.Equal(TrayTarget.Launcher, h.ViewModel.TrayRoute()); // nothing open

        var ip = h.ViewModel.AddIpInstance(Adapters.WifiId, null)!;
        ip.PinCommand.Execute(null);
        ip.MinimizeCommand.Execute(null);
        Assert.Equal(TrayTarget.Launcher, h.ViewModel.TrayRoute()); // one detached (minimised)

        h.ViewModel.OpenAccessPoint();
        h.ViewModel.AddIpInstance(Adapters.EthernetId, null);
        Assert.Equal(TrayTarget.Launcher, h.ViewModel.TrayRoute()); // several

        h.ViewModel.IsWorkspaceVisible = true;
        h.ViewModel.AccessPoint.DockCommand.Execute(null);
        Assert.Equal(TrayTarget.Launcher, h.ViewModel.TrayRoute()); // docked + Workspace shown

        // Phase 6.3.2-a1: one presentation — the window minimised in compact mode is still minimised once expanded.
        Assert.True(ip.IsMinimized); // routing restores nothing,
        Assert.True(ip.IsPinned);    // changes no pin,
        Assert.False(h.ViewModel.IsRunning); // starts nothing
        Assert.Equal(3, h.ViewModel.OpenModules.Count);
    }

    // ----- Interface icons ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(AdapterKind.Ethernet, "Ethernet", "Realtek PCIe GbE Family Controller", AdapterIconKind.Ethernet, "Icon.Ethernet")]
    [InlineData(AdapterKind.WiFi, "Wi-Fi", "Intel(R) Wi-Fi 6E AX211", AdapterIconKind.WiFi, "Icon.Wifi")]
    [InlineData(AdapterKind.Tunnel, "Corporate", "Microsoft IP-HTTPS Platform Adapter", AdapterIconKind.Tunnel, "Icon.Tunnel")]
    [InlineData(AdapterKind.Ethernet, "vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", AdapterIconKind.Virtual, "Icon.VirtualAdapter")]
    [InlineData(AdapterKind.Other, "Mobile", "Some modem", AdapterIconKind.Generic, "Icon.Network")]
    [InlineData(AdapterKind.Ethernet, "My VPN", "Realtek USB GbE", AdapterIconKind.Ethernet, "Icon.Ethernet")] // a name alone never means VPN
    public void Interface_icons_follow_windows_metadata_with_a_generic_fallback(AdapterKind kind, string name, string description, AdapterIconKind expected, string key)
    {
        var adapter = new NetworkAdapterInfo("{44444444-4444-4444-4444-444444444444}", name, description, kind, true, null, null, false);

        var actual = AdapterIcons.Classify(adapter);

        Assert.Equal(expected, actual);
        Assert.Equal(key, AdapterIcons.IconKey(actual));
        Assert.False(string.IsNullOrWhiteSpace(AdapterIcons.TypeLabel(actual)));
        Assert.Equal(AdapterIconKind.Generic, AdapterIcons.Classify(null));
    }

    [Fact]
    public async Task Ip_instances_and_selector_items_carry_their_interface_icon()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var eth = h.ViewModel.AddIpInstance(Adapters.EthernetId, null)!;

        Assert.Equal("Icon.Ethernet", eth.AdapterIconKey);
        Assert.Equal("Ethernet", eth.AdapterTypeLabel);
        Assert.Equal("Icon.Ethernet", h.ViewModel.Launcher.Find(eth.Id)!.IconKey);
        Assert.Contains("Ethernet", h.ViewModel.Launcher.Find(eth.Id)!.AutomationName, StringComparison.Ordinal);
        Assert.Equal("Icon.Wifi", AdapterItem.From(Adapters.Wifi).IconKey);
    }
}
