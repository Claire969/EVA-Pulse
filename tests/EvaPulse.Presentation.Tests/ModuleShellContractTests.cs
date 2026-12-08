namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-r2 — source contract of the shared ModuleShell (the WPF views are not instantiated in tests): every module view
/// uses the one shared header, and none of them re-implements its grip, standard actions, More menu opening or the common
/// window section (Dock / Detach, Move to zone). A new module view only supplies its icon, heading and own menu entries.
/// </summary>
public sealed class ModuleShellContractTests
{
    private static readonly string[] ModuleViews =
    [
        "AccessPointModuleView",
        "IpInstanceView",
        "ProbeLauncherView",
        "PulsatorView",
    ];

    private static string ViewsFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var views = Path.Combine(dir.FullName, "src", "EvaPulse.App", "Views");
            if (File.Exists(Path.Combine(dir.FullName, "EvaPulse.sln")) && Directory.Exists(views))
            {
                return views;
            }
        }

        throw new DirectoryNotFoundException("The source tree (EvaPulse.sln) was not found above the test output folder.");
    }

    public static TheoryData<string> Views()
    {
        var data = new TheoryData<string>();
        foreach (var view in ModuleViews)
        {
            data.Add(view);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void A_module_view_uses_the_shared_shell_header_once(string view)
    {
        var xaml = File.ReadAllText(Path.Combine(ViewsFolder(), view + ".xaml"));

        Assert.Equal(1, Occurrences(xaml, "<views:ModuleShellHeader>") + Occurrences(xaml, "<views:ModuleShellHeader "));
        Assert.Contains("<views:ModuleShellHeader.ModuleMenu>", xaml, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Views))]
    public void A_module_view_does_not_repeat_what_the_shell_owns(string view)
    {
        var folder = ViewsFolder();
        var xaml = File.ReadAllText(Path.Combine(folder, view + ".xaml"));
        var code = File.ReadAllText(Path.Combine(folder, view + ".xaml.cs"));

        Assert.DoesNotContain("ModuleHeaderActions", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ToggleDockCommand", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("ZoneChoices", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("Icon.Grip", xaml, StringComparison.Ordinal);
        Assert.DoesNotContain("SettingsRequested", code, StringComparison.Ordinal);
        Assert.DoesNotContain("ModuleDragging", code, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shell_header_owns_the_common_window_section_for_modules_that_can_dock()
    {
        var xaml = File.ReadAllText(Path.Combine(ViewsFolder(), "ModuleShellHeader.xaml"));

        Assert.Contains("ToggleDockCommand", xaml, StringComparison.Ordinal);
        Assert.Contains("ZoneChoices", xaml, StringComparison.Ordinal);
        Assert.Equal(3, Occurrences(xaml, "Visibility=\"{Binding CanDock, Converter={StaticResource VisibleWhen}}\""));
        Assert.Contains("<views:ModuleHeaderActions", xaml, StringComparison.Ordinal);
    }

    private static int Occurrences(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
