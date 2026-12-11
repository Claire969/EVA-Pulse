using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// r5.4.2 — window fit: detached size rules (minimum width from the module's metrics, normalized restored bounds),
/// the Pulsator selector by item identity, the host/view structure that lets a stretch module fill its window, and the
/// compact Workspace bar.
/// </summary>
public sealed class WindowFitTests : IAsyncLifetime
{
    private const string Eth = Adapters.EthernetId;
    private readonly FakeClock _clock = new();
    private readonly PulseCore _core;
    private readonly ScriptedIpv4Reader _reader = new();
    private IReadOnlyList<NetworkAdapterInfo> _adapters = [Adapters.Ethernet, Adapters.Wifi];

    public WindowFitTests() => _core = new PulseCore(_clock, new ManualTime(), new PulseCoreOptions { ManualScheduling = true });

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _core.DisposeAsync();

    private PulsatorServices Services()
    {
        _reader.Set(Eth, Snap4.Dhcp(Eth));
        return new PulsatorServices
        {
            Pulse = _core,
            Adapters = () => _adapters,
            Reader = _reader,
            Icmp = new FakeProbe(ProbeKind.Internet, (_, _) => Task.FromResult(ProbeResponse.Success(TimeSpan.FromMilliseconds(6)))),
            Dns = new FakeProbe(ProbeKind.Dns, (_, _) => Task.FromResult(ProbeResponse.Success(TimeSpan.FromMilliseconds(9)))),
            Confirm = _ => true,
            ReadInterval = TimeSpan.FromSeconds(1),
        };
    }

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
    public void Minimum_width_follows_the_module_metrics_within_the_work_area()
    {
        var pulsator = new WidgetMetrics(360, 300, 520, 520);
        Assert.Equal(362, DetachedWindowFit.MinWidth(320, pulsator, 2, 1920)); // was 320: the header was cut on the right
        Assert.Equal(320, DetachedWindowFit.MinWidth(320, new WidgetMetrics(200, 100, 300, 200), 2, 1920)); // chassis floor
        Assert.Equal(1000, DetachedWindowFit.MinWidth(320, new WidgetMetrics(1400, 100, 1500, 200), 2, 1000)); // never wider than the monitor
    }

    [Fact]
    public void Restored_bounds_are_normalized_for_each_sizing_policy()
    {
        var stretch = new ModuleSizing(StretchHeight: true);
        var fit = new ModuleSizing(MaxContentWidth: 420);

        // Kura's case: a tall, narrow saved Pulsator comes back at its useful width and within the work area height
        Assert.Equal((362d, (double?)1040), DetachedWindowFit.Restore(new WindowBounds(10, 10, 300, 1400), stretch, 362, double.PositiveInfinity, 300, 1040));
        Assert.Equal((520d, (double?)300), DetachedWindowFit.Restore(new WindowBounds(10, 10, 520, 120), stretch, 362, double.PositiveInfinity, 300, 1040));
        Assert.Equal((600d, (double?)700), DetachedWindowFit.Restore(new WindowBounds(10, 10, 600, 700), stretch, 362, double.PositiveInfinity, 300, 1040));

        // content-fit modules (IP Navigator, WiFi Comms, Gallery): width only, height follows the content
        Assert.Equal((422d, (double?)null), DetachedWindowFit.Restore(new WindowBounds(10, 10, 900, 800), fit, 320, 422, 120, 1040));
        Assert.Equal((320d, (double?)null), DetachedWindowFit.Restore(new WindowBounds(10, 10, double.NaN, 800), fit, 320, 422, 120, 1040));
    }

    [Fact]
    public void Pulsator_selector_item_is_the_listed_instance_of_the_selected_adapter()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services());

        var selected = pulsator.SelectedAdapterChoice;
        Assert.NotNull(selected);
        Assert.Same(pulsator.AdapterChoices.Single(a => a.Id == Eth), selected);
    }

    [Fact]
    public void Pulsator_selector_survives_a_rebuilt_list_and_ignores_a_null_from_the_control()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, Services());
        var raised = new List<string?>();
        pulsator.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        _adapters = [Adapters.Wifi with { Name = "Wi-Fi 2" }, Adapters.Ethernet with { Name = "Ethernet 2" }]; // new instances, new order
        _clock.Elapsed += TimeSpan.FromSeconds(1); // past the manual-refresh floor (500 ms)
        pulsator.RefreshAdaptersCommand.Execute(null);

        Assert.Contains(nameof(PulsatorViewModel.SelectedAdapterChoice), raised);
        Assert.Same(pulsator.AdapterChoices.Single(a => a.Id == Eth), pulsator.SelectedAdapterChoice);
        Assert.Equal("Ethernet 2", pulsator.SelectedAdapterChoice!.Name);

        pulsator.SelectedAdapterChoice = null; // a ComboBox pushes null while its list is cleared
        Assert.Equal(Eth, pulsator.AdapterId);
        Assert.NotNull(pulsator.SelectedAdapterChoice);
    }

    [Fact]
    public void Choosing_a_listed_adapter_selects_it_and_persists()
    {
        var services = Services();
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth, services);

        pulsator.SelectedAdapterChoice = pulsator.AdapterChoices.Single(a => a.Id == Adapters.WifiId);

        Assert.Equal(Adapters.WifiId, pulsator.AdapterId);
        Assert.Same(pulsator.AdapterChoices.Single(a => a.Id == Adapters.WifiId), pulsator.SelectedAdapterChoice);
        using var restored = PulsatorViewModel.FromJson(pulsator.ToJson(), services)!;
        Assert.Equal(Adapters.WifiId, restored.AdapterId);
        Assert.Same(restored.AdapterChoices.Single(a => a.Id == Adapters.WifiId), restored.SelectedAdapterChoice);
    }

    [Fact]
    public void A_respelled_saved_id_still_shows_its_adapter()
    {
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), Eth.ToLowerInvariant(), Services());

        Assert.Same(pulsator.AdapterChoices.Single(a => a.Id == Eth), pulsator.SelectedAdapterChoice);
    }

    [Fact]
    public void Stretch_modules_fill_their_window_and_the_pulsator_chart_takes_the_remaining_height()
    {
        var host = App("FloatingModuleWindow.xaml");
        var code = App("FloatingModuleWindow.xaml.cs");
        Assert.Contains("x:Name=\"Body\"", host, StringComparison.Ordinal);
        Assert.Contains("Body.SetBinding(MinHeightProperty", code, StringComparison.Ordinal);
        Assert.Contains("nameof(System.Windows.Controls.ScrollViewer.ViewportHeight)", code, StringComparison.Ordinal);
        Assert.Contains("DetachedWindowFit.MinWidth(", code, StringComparison.Ordinal);
        Assert.Contains("DetachedWindowFit.Restore(", code, StringComparison.Ordinal);

        var view = App(Path.Combine("Views", "PulsatorView.xaml"));
        // m3 (authorized redesign): only the Simple lifeline has a fixed (thin) height; the Advanced timeline fills.
        // m3.1 (authorized: "the graph shrinks first"): the timeline's minimum went from 150 to 60 DIP; the lifeline sits
        // under a fine baseline (margin 2 instead of 4).
        // m3.2 (authorized: lifeline 40–55 DIP): 26 → 46 DIP, with the outage / failure lane on top.
        Assert.Contains("<controls:LatencyChart Height=\"46\" Margin=\"0,2,0,0\" Lifeline=\"True\"", view, StringComparison.Ordinal);
        // m3.3 (Kura: no graph in the workspace): never below 120 DIP; docked it gets a fixed 270 DIP via the IsDetached trigger.
        Assert.Contains("<controls:LatencyChart MinHeight=\"120\" Metric=", view, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"Height\" Value=\"270\" />", view, StringComparison.Ordinal);
        Assert.Contains("LastChildFill=\"True\"", view, StringComparison.Ordinal);
        Assert.Contains("<WrapPanel DockPanel.Dock=\"Top\"", view, StringComparison.Ordinal); // controls wrap when narrow
        Assert.Contains("SelectedItem=\"{Binding SelectedAdapterChoice}\"", view, StringComparison.Ordinal);
        Assert.DoesNotContain("SelectedValuePath=\"Id\"", view, StringComparison.Ordinal);
        var chart = view.LastIndexOf("<controls:LatencyChart", StringComparison.Ordinal);
        Assert.True(chart > view.LastIndexOf("DockPanel.Dock=\"Top\"", StringComparison.Ordinal), "the chart is the last, filling child");
    }

    [Fact]
    public void Workspace_bar_is_compact_with_help_warning_and_a_themed_edit_toggle()
    {
        var view = App(Path.Combine("Views", "WorkspaceView.xaml"));
        Assert.DoesNotContain("Workspace — move modules by their grip (drop outside the window to detach); Edit layout", view, StringComparison.Ordinal);
        Assert.DoesNotContain("<TextBlock DockPanel.Dock=\"Top\" Margin=\"10,0,10,2\" FontSize=\"11\" Foreground=\"{DynamicResource WarningBrush}\"", view, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Workspace help\"", view, StringComparison.Ordinal);
        Assert.Contains("Visibility=\"{Binding HasConstrainedZones", view, StringComparison.Ordinal);
        Assert.Contains("<Setter Property=\"ToolTipService.InitialShowDelay\" Value=\"1500\" />", view, StringComparison.Ordinal);
        Assert.DoesNotContain("x:Key=\"ToolToggle\" TargetType=\"ToggleButton\" BasedOn", view, StringComparison.Ordinal); // own themed template
        Assert.Contains("Text=\"{Binding LayoutMessage}\"", view, StringComparison.Ordinal); // edit-mode guidance stays visible
    }
}

/// <summary>r5.4.2-C — developer-only transparency prototype: opt-in only, IP Navigator only, opaque by default.</summary>
public sealed class DevTransparencyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0.2")]
    [InlineData("1")]
    [InlineData("1.5")]
    [InlineData("NaN")]
    [InlineData("0,8")]
    public void Anything_but_a_valid_opt_in_keeps_windows_opaque(string? value) => Assert.Null(DevTransparency.Parse(value));

    [Theory]
    [InlineData("0.5", 0.5)]
    [InlineData(" 0.85 ", 0.85)]
    [InlineData("0.99", 0.99)]
    public void A_valid_opt_in_gives_the_prototype_opacity(string value, double expected) => Assert.Equal(expected, DevTransparency.Parse(value));

    [Fact]
    public void The_prototype_is_scoped_to_ip_navigator_and_never_uses_window_opacity()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "release.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var code = File.ReadAllText(Path.Combine(dir.FullName, "src", "EvaPulse.App", "FloatingModuleWindow.xaml.cs"));
        var xaml = File.ReadAllText(Path.Combine(dir.FullName, "src", "EvaPulse.App", "FloatingModuleWindow.xaml"));
        Assert.Contains("_viewModel is not IpInstanceViewModel", code, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowsTransparency", xaml, StringComparison.Ordinal); // opaque by default
        Assert.DoesNotContain(" Opacity =", code, StringComparison.Ordinal); // no Window.Opacity
        Assert.True(code.IndexOf("ApplyDevTransparency();", StringComparison.Ordinal) < code.IndexOf("SourceInitialized +=", StringComparison.Ordinal),
            "decided in the constructor, before the window is shown");
    }
}
