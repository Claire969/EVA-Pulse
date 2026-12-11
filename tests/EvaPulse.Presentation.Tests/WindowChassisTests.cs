using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Themes;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.4.1 — window chassis and Space Shipyard studio: per-module resize policies, one edge per module (window edge when
/// detached, module frame when docked), no phantom frame width, the studio's compact colour structure.
/// </summary>
public sealed class WindowChassisTests
{
    private static string Repo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "release.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir.FullName;
    }

    private static string App(string relative) => File.ReadAllText(Path.Combine(Repo(), "src", "EvaPulse.App", relative));

    [Fact]
    public async Task Resize_axes_follow_each_module_s_policy()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var ip = vm.AddIpInstance(Adapters.EthernetId, null)!;
        Assert.Equal(new ModuleSizing(MaxContentWidth: 420), ip.Sizing); // IP Navigator: content-fit height, width only
        Assert.False(vm.AccessPoint.Sizing.StretchHeight); // WiFi Comms: content-fit height
        Assert.True(vm.ProbeLauncher.Sizing.StretchHeight); // Probe Launcher: both axes
        var pulsator = vm.AddPulsator(null);
        Assert.False(pulsator.Sizing.StretchHeight); // m3 (authorized): Simple Pulsator is content-fit and compact
        Assert.Equal(360, pulsator.Sizing.MaxContentWidth); // m3.2 (authorized): larger signature instrument (was 280)
        pulsator.PresentationMode = ModulePresentationMode.Advanced;
        Assert.True(pulsator.Sizing.StretchHeight); // Advanced Pulsator: both axes
        vm.ToggleThemeGalleryCommand.Execute(null);
        Assert.False(vm.ModuleKit.OpenModules.OfType<ThemeGalleryViewModel>().Single().Sizing.StretchHeight); // Gallery unchanged
        var shipyard = (HostedModule)vm.ModuleKit.Open(ThemeEditorViewModel.ModuleTypeId);
        Assert.True(shipyard.Sizing.StretchHeight); // Space Shipyard: both axes
        Assert.True(shipyard.Metrics.PreferredWidth >= 1000); // opens wide enough for its three columns
    }

    [Fact]
    public void Detached_windows_have_one_edge_and_no_phantom_frame()
    {
        var window = App("FloatingModuleWindow.xaml");
        Assert.Contains("WindowStyle=\"None\"", window, StringComparison.Ordinal); // like the Pulse Dock: no hidden frame in SizeToContent
        Assert.DoesNotContain("MaxWidth=\"900\"", window, StringComparison.Ordinal);
        Assert.Contains("<Thickness x:Key=\"Module.FrameThickness\">0</Thickness>", window, StringComparison.Ordinal);
        var code = App("FloatingModuleWindow.xaml.cs");
        Assert.Contains("private const double ContentFrameWidth = 2;", code, StringComparison.Ordinal);
        Assert.Contains("WmNcHitTest", code, StringComparison.Ordinal); // vertical resize refused for content-fit modules
        Assert.Contains("WmSizing", code, StringComparison.Ordinal);

        foreach (var view in new[] { "AccessPointModuleView", "IpInstanceView", "ModuleKitSampleView", "ProbeLauncherView", "PulsatorView", "ThemeGalleryView", "ThemeEditorView" })
        {
            var xaml = App(Path.Combine("Views", view + ".xaml"));
            Assert.Contains("BorderThickness=\"{DynamicResource Module.FrameThickness}\" CornerRadius=\"{DynamicResource Module.FrameRadius}\"", xaml, StringComparison.Ordinal);
        }

        Assert.Contains("<Thickness x:Key=\"Module.FrameThickness\">1</Thickness>", App(Path.Combine("Themes", "Tokens.xaml")), StringComparison.Ordinal); // docked frame kept
        Assert.Contains("ResizeBorderThickness=\"0\"", App("MainWindow.xaml"), StringComparison.Ordinal); // the Dock is unchanged
    }

    [Fact]
    public void The_studio_shows_the_main_colours_and_groups_the_others()
    {
        var store = (JsonNode: (System.Text.Json.Nodes.JsonNode?)null, Saves: 0);
        var themes = new ThemeService(() => store.JsonNode, n => { store.JsonNode = n; return true; });
        var clock = new FakeClock();
        var editor = new ThemeEditorViewModel(new EvaPulse.Presentation.Modules.ModuleCreation(ThemeEditorViewModel.Descriptor, Guid.Empty,
            new EvaPulse.Presentation.Modules.ModuleServices { Interfaces = new EvaPulse.Presentation.Interfaces.InterfaceContext(() => [], null, clock), Clock = clock, Themes = themes }, null));

        Assert.Equal(ThemeFile.RequiredColors, editor.MainColors.Select(f => f.Key));
        var more = editor.MoreColorGroups.SelectMany(g => g.Fields).Select(f => f.Key).ToList();
        Assert.Equal(ThemeFile.OptionalColors.Order(StringComparer.Ordinal), more.Order(StringComparer.Ordinal));
        Assert.Null(editor.ProblemSummary);

        editor.MainColors[3].Text = "#12";
        Assert.Equal("1 problem", editor.ProblemSummary);
        editor.MainColors[3].Text = "#55CBD8";
        Assert.Null(editor.ProblemSummary);
        Assert.True(editor.IsSourceActive);
        Assert.False(editor.ShowsChangedChip);
    }
}
