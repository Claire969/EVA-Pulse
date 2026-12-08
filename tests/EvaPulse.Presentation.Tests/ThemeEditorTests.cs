using System.Text.Json.Nodes;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.Interfaces;
using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Themes;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>r5.4 — Space Shipyard: draft isolation, explicit / derived colours, validation, save / export, the reversible Workspace test.</summary>
public sealed class ThemeEditorTests
{
    private sealed class World
    {
        public JsonNode? Section { get; set; }

        public bool FailSaves { get; set; }

        public int Saves { get; private set; }

        public List<string> Applied { get; } = [];

        public bool Confirm { get; set; } = true;

        public FakeClock Clock { get; } = new();

        public Files Files { get; } = new();

        public ThemeService Service { get; private set; } = null!;

        public ThemeService NewService()
        {
            Service = new ThemeService(() => Section?.DeepClone(), node =>
            {
                if (FailSaves)
                {
                    return false;
                }

                Saves++;
                Section = node.DeepClone();
                return true;
            });
            Service.Attach(new Applier(Applied));
            Applied.Clear();
            return Service;
        }

        public ThemeEditorViewModel Editor()
        {
            NewService();
            return Open();
        }

        public ThemeEditorViewModel Open() => new(new ModuleCreation(ThemeEditorViewModel.Descriptor, Guid.Empty, new ModuleServices
        {
            Interfaces = new InterfaceContext(() => [], null, Clock),
            Clock = Clock,
            Confirm = _ => Confirm,
            Themes = Service,
            ThemeFiles = Files,
        }, null));
    }

    private sealed class Applier(List<string> applied) : IThemeApplier
    {
        public void Apply(ThemeDefinition theme) => applied.Add(theme.Name);
    }

    private sealed class Files : IThemeFiles
    {
        public Dictionary<string, string> Written { get; } = [];

        public string? PickImport() => null;

        public string? PickExport(string suggestedFileName) => @"C:\out\" + suggestedFileName;

        public string ReadText(string path, int maxBytes) => throw new IOException("not used");

        public void WriteText(string path, string text) => Written[path] = text;
    }

    private static ThemeColorFieldViewModel Field(ThemeEditorViewModel editor, string key) => editor.ColorFields.Single(f => f.Key == key);

    [Fact]
    public void The_editor_offers_exactly_the_schema_keys()
    {
        Assert.Equal(ThemeFile.RequiredColors.Concat(ThemeFile.OptionalColors).Order(StringComparer.Ordinal),
            ThemeFields.Colors.Select(f => f.Key).Order(StringComparer.Ordinal));
        Assert.Equal(ThemeFile.AppearanceRanges.Keys.Order(StringComparer.Ordinal), ThemeFields.Appearance.Select(f => f.Key).Order(StringComparer.Ordinal));
        Assert.Equal("spaceShipyard", ThemeEditorViewModel.Descriptor.TypeId);
        Assert.True(ThemeEditorViewModel.Descriptor.IsSingle);
        Assert.Equal("Wrench", ThemeEditorViewModel.Descriptor.IconKey);
        Assert.Contains("Theme Editor", ThemeEditorViewModel.Descriptor.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Editing_changes_only_the_draft_and_the_scoped_preview()
    {
        var world = new World();
        var editor = world.Editor();
        Assert.False(editor.SupportsPresentationModes);
        var changes = 0;
        editor.PreviewThemeChanged += (_, _) => changes++;

        Field(editor, "accent").Text = "#9B6BFF";

        Assert.Equal(1, changes);
        Assert.Equal("#9B6BFF", editor.PreviewTheme.Palette.Accent.ToString());
        Assert.True(editor.IsDirty);
        Assert.Empty(world.Applied); // nothing applied to the application
        Assert.Equal(OfficialThemes.UpperDeckId, world.Service.Active.Id);
        Assert.False(world.Service.IsPreviewing);
        Assert.Equal(0, world.Saves);
        Assert.Equal("#55CBD8", OfficialThemes.UpperDeck.Palette.Accent.ToString()); // the official original is untouched
    }

    [Fact]
    public void Derived_colours_follow_required_ones_until_overridden()
    {
        var editor = new World().Editor();
        Assert.Equal("Required", Field(editor, "background").StateText);
        Assert.Equal("Derived", Field(editor, "selection").StateText);
        var selection = Field(editor, "selection").Effective;

        Field(editor, "accent").Text = "#C070F0";
        Assert.NotEqual(selection, Field(editor, "selection").Effective); // derived from the accent: follows it

        Field(editor, "selection").Text = "#334455";
        Assert.Equal("Override", Field(editor, "selection").StateText);
        Field(editor, "accent").Text = "#55CBD8";
        Assert.Equal("#334455", Field(editor, "selection").Effective); // an override stays

        Field(editor, "selection").ResetToDerivedCommand.Execute(null);
        Assert.Equal("Derived", Field(editor, "selection").StateText);
        Assert.Equal(selection, Field(editor, "selection").Effective);
        Assert.False(Field(editor, "background").ResetToDerivedCommand.CanExecute(null)); // required: no derivation
    }

    [Fact]
    public void Invalid_values_keep_the_last_valid_preview_and_block_saving()
    {
        var world = new World();
        var editor = world.Editor();
        var before = editor.PreviewTheme;

        Field(editor, "accent").Text = "#12";
        Assert.NotNull(Field(editor, "accent").Error);
        Assert.False(editor.IsValid);
        Assert.False(editor.SaveCommand.CanExecute(null));
        Assert.Same(before, editor.PreviewTheme);

        Field(editor, "accent").Text = "#55CBD8";
        Field(editor, "foreground").Text = "#1B2733"; // unreadable on the panels
        Assert.Contains(editor.Problems, p => p.Contains("Foreground", StringComparison.Ordinal) && p.Contains("not readable", StringComparison.Ordinal));
        Assert.False(editor.TestOnWorkspaceCommand.CanExecute(null));
        Assert.Equal("#F3F7FA", editor.PreviewTheme.Palette.Foreground.ToString());

        editor.Name = string.Empty;
        Assert.Contains(editor.Problems, p => p.Contains("name", StringComparison.Ordinal));
    }

    [Fact]
    public void Appearance_values_stay_within_the_schema_and_reset_to_defaults()
    {
        var editor = new World().Editor();
        var radius = editor.AppearanceFields.Single(f => f.Key == "cornerRadius");
        radius.Value = 40;
        Assert.Equal(12, radius.Value);
        Assert.Equal(12, editor.PreviewTheme.Appearance.CornerRadius);
        radius.ResetCommand.Execute(null);
        Assert.Equal(6, radius.Value);

        var opacity = editor.AppearanceFields.Single(f => f.Key == "surfaceOpacity");
        opacity.Value = 0.1;
        Assert.Equal(0.6, opacity.Value);
        Assert.Equal("60 %", opacity.ValueText);
    }

    [Fact]
    public void Official_sources_are_saved_as_new_themes_and_personal_ones_are_updated_in_place()
    {
        var world = new World();
        var editor = world.Editor();
        editor.SourceId = OfficialThemes.CrystalBlueId;
        Assert.Equal("Save as new theme", editor.SaveLabel);
        Assert.Equal("Crystal Blue custom", editor.Name);
        Field(editor, "accent").Text = "#7A4FD0";
        editor.SaveCommand.Execute(null);

        var saved = Assert.Single(world.Service.Personal);
        Assert.Equal("Crystal Blue custom", saved.Name);
        Assert.Equal("#327FA8", OfficialThemes.All[2].Palette.Accent.ToString());
        Assert.Equal(saved.Id, editor.SourceId); // now editing the saved personal theme
        Assert.Equal("Save", editor.SaveLabel);
        Assert.Empty(world.Applied); // saving is not applying

        editor.AppearanceFields.Single(f => f.Key == "glowIntensity").Value = 0.9;
        editor.SaveCommand.Execute(null);
        var updated = Assert.Single(world.Service.Personal);
        Assert.Equal(saved.Id, updated.Id);
        Assert.Equal(0.9, updated.Appearance.GlowIntensity);

        var restarted = world.NewService(); // persisted; overrides kept exactly
        var back = Assert.Single(restarted.Personal);
        Assert.Equal(updated.Palette, back.Palette);
        Assert.Equal(updated.ExplicitColors.Order(StringComparer.Ordinal), back.ExplicitColors.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Save_and_apply_commits_the_theme_and_a_failed_save_changes_nothing()
    {
        var world = new World();
        var editor = world.Editor();
        Field(editor, "accent").Text = "#E06C9F";
        world.FailSaves = true;
        editor.SaveAndApplyCommand.Execute(null);
        Assert.Empty(world.Service.Personal);
        Assert.True(editor.StatusIsError);
        Assert.Equal(OfficialThemes.UpperDeckId, world.Service.Active.Id);
        Assert.True(editor.IsDirty); // the draft is kept

        world.FailSaves = false;
        editor.SaveAndApplyCommand.Execute(null);
        var saved = Assert.Single(world.Service.Personal);
        Assert.Same(saved, world.Service.Active);
        Assert.Equal(saved.Name, world.Applied.Last());
    }

    [Fact]
    public void Reset_and_discard_ask_first_when_changed()
    {
        var world = new World();
        var editor = world.Editor();
        Field(editor, "warning").Text = "#F0A030";
        world.Confirm = false;
        editor.ResetDraftCommand.Execute(null);
        Assert.True(editor.IsDirty);
        editor.DiscardCommand.Execute(null);
        Assert.True(editor.IsDirty);

        world.Confirm = true;
        editor.DiscardCommand.Execute(null);
        Assert.False(editor.IsDirty);
        Assert.Equal("#E8B45E", Field(editor, "warning").Effective);
    }

    [Fact]
    public void Export_writes_only_the_stated_colours_and_reads_back_identically()
    {
        var world = new World();
        var editor = world.Editor();
        Field(editor, "series3").Text = "#B48CFF";
        editor.ExportCommand.Execute(null);

        var (path, text) = Assert.Single(world.Files.Written);
        Assert.EndsWith(".evatheme", path, StringComparison.Ordinal);
        var colors = JsonNode.Parse(text)!["colors"]!.AsObject();
        Assert.True(colors.ContainsKey("series3"));
        Assert.False(colors.ContainsKey("selection")); // derived: left to the reader
        var back = ThemeFile.Parse(text, "custom-x").Theme!;
        Assert.Equal(editor.PreviewTheme.Palette, back.Palette);
        Assert.Empty(world.Service.Personal); // exporting is not saving
    }

    [Fact]
    public void The_workspace_test_is_temporary_coalesced_and_reversible()
    {
        var world = new World();
        var editor = world.Editor();
        Field(editor, "accent").Text = "#9B6BFF";
        editor.TestOnWorkspaceCommand.Execute(null);
        Assert.True(world.Service.IsPreviewing);
        Assert.True(editor.IsTesting);
        Assert.Equal(new[] { editor.Name }, world.Applied);
        Assert.Equal(OfficialThemes.UpperDeckId, world.Service.Active.Id); // the active theme is unchanged
        Assert.Equal(0, world.Saves); // never persisted

        // A slider drag: many changes, one Workspace update once it pauses.
        var glow = editor.AppearanceFields.Single(f => f.Key == "glowIntensity");
        for (var i = 1; i <= 10; i++)
        {
            glow.Value = i / 10.0;
            world.Clock.Elapsed += TimeSpan.FromMilliseconds(30);
            editor.Tick();
        }

        Assert.Single(world.Applied);
        world.Clock.Elapsed += ThemeEditorViewModel.TestSettle;
        editor.Tick();
        Assert.Equal(2, world.Applied.Count);
        Assert.Equal(1.0, world.Service.Preview!.Appearance.GlowIntensity);

        editor.StopTestCommand.Execute(null);
        Assert.False(world.Service.IsPreviewing);
        Assert.Equal("Upper Deck", world.Applied.Last()); // the saved theme is shown again
        Assert.Equal(0, world.Saves);

        var restarted = world.NewService(); // a test never survives a restart
        Assert.Equal(OfficialThemes.UpperDeckId, restarted.Active.Id);
    }

    [Fact]
    public void A_gallery_choice_ends_the_test_and_wins()
    {
        var world = new World();
        var editor = world.Editor();
        Field(editor, "accent").Text = "#9B6BFF";
        editor.TestOnWorkspaceCommand.Execute(null);
        glowDrag(editor);

        Assert.True(world.Service.Apply(OfficialThemes.ClearLabId)); // the user picks a theme in the Gallery
        Assert.False(world.Service.IsPreviewing);
        Assert.False(editor.IsTesting);
        Assert.Equal("Clear Lab", world.Applied.Last());

        world.Clock.Elapsed += TimeSpan.FromSeconds(2);
        editor.Tick(); // a pending draft update must not bring the test back
        Assert.Equal("Clear Lab", world.Applied.Last());
        Assert.Equal(OfficialThemes.ClearLabId, world.Service.Shown.Id);

        static void glowDrag(ThemeEditorViewModel e) => e.AppearanceFields.Single(f => f.Key == "glowIntensity").Value = 0.8;
    }

    [Fact]
    public void Closing_asks_for_a_changed_draft_and_always_ends_the_test()
    {
        var world = new World();
        var editor = world.Editor();
        Field(editor, "accent").Text = "#9B6BFF";
        editor.TestOnWorkspaceCommand.Execute(null);
        var closed = 0;
        editor.HideRequested += (_, _) => closed++;

        world.Confirm = false;
        editor.CloseCommand.Execute(null);
        Assert.Equal(0, closed);
        Assert.True(world.Service.IsPreviewing);

        world.Confirm = true;
        editor.CloseCommand.Execute(null);
        Assert.Equal(1, closed);
        Assert.False(world.Service.IsPreviewing);
        Assert.Equal("Upper Deck", world.Applied.Last());
    }

    [Fact]
    public async Task The_gallery_opens_the_editor_and_a_test_touches_no_module_state()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var ip = vm.AddIpInstance(Adapters.EthernetId, null)!;
        ip.AddressText = "10.4.4.4";
        ip.PresentationMode = ModulePresentationMode.Advanced;
        var dispatches = vm.Pulse.TotalDispatches;

        vm.ToggleThemeGalleryCommand.Execute(null);
        var gallery = vm.ModuleKit.OpenModules.OfType<ThemeGalleryViewModel>().Single();
        gallery.Official[2].EditCommand.Execute(null);
        var editor = vm.ModuleKit.OpenModules.OfType<ThemeEditorViewModel>().Single();
        Assert.Equal(OfficialThemes.CrystalBlueId, editor.SourceId);

        editor.TestOnWorkspaceCommand.Execute(null);
        Assert.True(vm.IsThemeTestRunning);
        Assert.True(gallery.IsTesting);
        vm.StopThemeTestCommand.Execute(null); // the Dock's Stop
        Assert.False(vm.IsThemeTestRunning);
        Assert.False(editor.IsTesting);

        Assert.Equal("10.4.4.4", ip.AddressText);
        Assert.Equal(ModulePresentationMode.Advanced, ip.PresentationMode);
        Assert.Equal(Adapters.EthernetId, ip.AdapterId);
        Assert.Equal(dispatches, vm.Pulse.TotalDispatches);
        Assert.Equal(OfficialThemes.UpperDeckId, vm.Themes.Active.Id);
    }

    [Fact]
    public async Task The_pulsator_selector_uses_the_adapter_s_own_id_spelling()
    {
        var wifi = new NetworkAdapterInfo("{ABCDEF01-AAAA-BBBB-CCCC-DDDDEEEEFFFF}", "Wi-Fi", "Test wireless", AdapterKind.WiFi, true, null, null, true);
        var clock = new FakeClock();
        await using var core = new EvaPulse.Core.Pulse.PulseCore(clock, new ManualTime(), new EvaPulse.Core.Pulse.PulseCoreOptions { ManualScheduling = true });
        using var pulsator = new PulsatorViewModel(Guid.NewGuid(), wifi.Id.ToLowerInvariant(), new PulsatorServices { Pulse = core, Adapters = () => [wifi] });
        pulsator.RefreshAdapters();
        Assert.Equal(wifi.Id, pulsator.AdapterId); // exactly an item of the selector
        Assert.Contains(pulsator.AdapterChoices, a => a.Id == pulsator.AdapterId);
    }
}
