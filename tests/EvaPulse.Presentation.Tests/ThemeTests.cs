using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Tests.Support;
using EvaPulse.Presentation.Themes;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>r5.3 — theme format, validation, official themes, the theme service, the Gallery module and resource completeness.</summary>
public sealed class ThemeTests
{
    private static string Valid(string? name = "Test", string extraColors = "", string appearance = "") => $$"""
        { "schemaVersion": 1, "name": "{{name}}",
          "colors": { "background": "#101820", "surface": "#1B2733", "border": "#344454", "accent": "#55CBD8",
                      "foreground": "#F3F7FA", "secondary": "#A8BACB", "healthy": "#71D9A0", "warning": "#E8B45E"{{extraColors}} }{{appearance}} }
        """;

    // ----- Format and validation -------------------------------------------------------------------------------

    [Fact]
    public void The_three_official_themes_are_valid_readable_and_upper_deck_keeps_the_r5_2_palette()
    {
        Assert.Equal(new[] { "upper-deck", "clear-lab", "crystal-blue" }, OfficialThemes.All.Select(t => t.Id));
        Assert.All(OfficialThemes.All, t =>
        {
            Assert.True(t.IsOfficial);
            Assert.Empty(ThemeFile.CheckContrast(t));
        });
        var deck = OfficialThemes.UpperDeck.Palette;
        Assert.Equal("#101820", deck.Background.ToString());
        Assert.Equal("#1B2733", deck.Surface.ToString());
        Assert.Equal("#55CBD8", deck.Accent.ToString());
        Assert.Equal("#273645", deck.Hover.ToString());
        Assert.Equal("#6B7C8C", deck.Muted.ToString());
        Assert.Equal("#EDF1F5", OfficialThemes.All[1].Palette.Background.ToString());
        Assert.Equal("#BBD9EB", OfficialThemes.All[2].Palette.Background.ToString());
        Assert.Equal(0.9, OfficialThemes.All[2].Appearance.SurfaceOpacity);
    }

    [Fact]
    public void Every_theme_round_trips_through_its_file()
    {
        foreach (var theme in OfficialThemes.All)
        {
            var json = ThemeFile.Serialize(theme);
            var back = ThemeFile.Parse(json, theme.Id, official: true).Theme;
            Assert.NotNull(back);
            Assert.Equal(theme.Palette, back.Palette);
            Assert.Equal(theme.Appearance, back.Appearance);
            Assert.Equal(theme.Name, back.Name);
            Assert.Equal(theme.Author, back.Author);
        }
    }

    [Fact]
    public void Missing_colours_are_derived_and_text_on_accent_is_readable()
    {
        var theme = ThemeFile.Parse(Valid(), "custom-x").Theme;
        Assert.NotNull(theme);
        Assert.Equal(theme.Palette.Accent, theme.Palette.Series1);
        Assert.True(ThemeColor.Contrast(theme.Palette.OnAccent, theme.Palette.AccentFill) >= ThemeFile.TextContrast);
        Assert.Equal(ThemeAppearance.Default, theme.Appearance);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("[1,2]", "one JSON object")]
    [InlineData("{ not json", "Not valid JSON")]
    [InlineData("""{ "schemaVersion": 2, "name": "X", "colors": {} }""", "newer")]
    [InlineData("""{ "schemaVersion": 1, "name": "X", "colors": { "background": "#101820" } }""", "is required")]
    public void Malformed_files_are_refused_with_a_reason(string json, string reason)
    {
        var result = ThemeFile.Parse(json, "custom-x");
        Assert.Null(result.Theme);
        Assert.Contains(result.Errors, e => e.Contains(reason, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(", \"glow\": \"#FFFFFF\"", "", "Unknown colour")]
    [InlineData(", \"error\": \"#FFF\"", "", "#RRGGBB")]
    [InlineData(", \"error\": \"#80FF0000\"", "", "#RRGGBB")]
    [InlineData(", \"error\": \"red\"", "", "#RRGGBB")]
    [InlineData("", ", \"appearance\": { \"cornerRadius\": 40 }", "between 0 and 12")]
    [InlineData("", ", \"appearance\": { \"surfaceOpacity\": \"0.8\" }", "must be a number")]
    [InlineData("", ", \"appearance\": { \"fontFamily\": 1 }", "Unknown appearance setting")]
    [InlineData("", ", \"xaml\": \"<Button/>\"", "Unknown key")]
    [InlineData("", ", \"script\": \"http://example.com/x.js\"", "Unknown key")]
    public void Unsupported_or_out_of_range_values_are_refused(string extraColors, string extra, string reason)
    {
        var result = ThemeFile.Parse(Valid(extraColors: extraColors, appearance: extra), "custom-x");
        Assert.Null(result.Theme);
        Assert.Contains(result.Errors, e => e.Contains(reason, StringComparison.Ordinal));
    }

    [Fact]
    public void Unreadable_contrast_names_and_sizes_are_refused()
    {
        var lowContrast = Valid().Replace("\"foreground\": \"#F3F7FA\"", "\"foreground\": \"#202830\"", StringComparison.Ordinal);
        Assert.Contains(ThemeFile.Parse(lowContrast, "custom-x").Errors, e => e.Contains("not readable", StringComparison.Ordinal));
        Assert.Contains(ThemeFile.Parse(Valid(new string('n', 60)), "custom-x").Errors, e => e.Contains("printable", StringComparison.Ordinal));
        Assert.Contains(ThemeFile.Parse(Valid("tab\\there"), "custom-x").Errors, e => e.Contains("printable", StringComparison.Ordinal));
        Assert.Contains(ThemeFile.Parse(Valid() + new string(' ', ThemeFile.MaxBytes), "custom-x").Errors, e => e.Contains("larger", StringComparison.Ordinal));
        var deep = """{ "schemaVersion": 1, "name": "X", "colors": { "background": { "a": { "b": { "c": 1 } } } } }""";
        Assert.Null(ThemeFile.Parse(deep, "custom-x").Theme);
        Assert.Null(ThemeFile.Parse("""{ "schemaVersion": 1, "name": "X", "name": "Y", "colors": {} }""", "custom-x").Theme);
    }

    // ----- Theme service ---------------------------------------------------------------------------------------

    private sealed class Store
    {
        public JsonNode? Section { get; set; }

        public int Saves { get; private set; }

        public bool Fail { get; set; }

        public ThemeService Service() => new(() => Section?.DeepClone(), node =>
        {
            if (Fail)
            {
                return false;
            }

            Saves++;
            Section = node.DeepClone();
            return true;
        });
    }

    private sealed class Applier : IThemeApplier
    {
        public List<string> Applied { get; } = [];

        public bool Fail { get; set; }

        public void Apply(ThemeDefinition theme)
        {
            if (Fail)
            {
                throw new InvalidOperationException("simulated resource failure");
            }

            Applied.Add(theme.Id);
        }
    }

    [Fact]
    public void Old_or_missing_settings_use_upper_deck_and_a_choice_survives_a_restart()
    {
        var store = new Store();
        var first = store.Service();
        var applier = new Applier();
        first.Attach(applier);
        Assert.Equal(OfficialThemes.UpperDeckId, first.Active.Id);
        Assert.Equal(new[] { OfficialThemes.UpperDeckId }, applier.Applied);

        Assert.True(first.Apply(OfficialThemes.CrystalBlueId));
        Assert.Equal("Crystal Blue applied.", first.Message);

        var second = store.Service();
        var again = new Applier();
        second.Attach(again);
        Assert.Equal(OfficialThemes.CrystalBlueId, second.Active.Id);
        Assert.Equal(new[] { OfficialThemes.CrystalBlueId }, again.Applied);
    }

    [Fact]
    public void A_failed_application_keeps_the_previous_theme_and_says_so()
    {
        var store = new Store();
        var service = store.Service();
        var applier = new Applier();
        service.Attach(applier);
        var saves = store.Saves;

        applier.Fail = true;
        Assert.False(service.Apply(OfficialThemes.ClearLabId));

        Assert.Equal(OfficialThemes.UpperDeckId, service.Active.Id);
        Assert.Contains("could not be applied", service.Message, StringComparison.Ordinal);
        Assert.Equal(saves, store.Saves); // nothing persisted
    }

    [Fact]
    public void An_unknown_saved_theme_falls_back_to_upper_deck_with_a_notice()
    {
        var store = new Store { Section = JsonNode.Parse("""{ "version": 1, "active": "custom-gone", "personal": [] }""") };
        var service = store.Service();
        Assert.Equal(OfficialThemes.UpperDeckId, service.Active.Id);
        Assert.Single(service.Warnings);
    }

    [Fact]
    public void Import_validates_first_adds_without_applying_and_never_overwrites()
    {
        var store = new Store();
        var service = store.Service();
        service.Attach(new Applier());

        var bad = service.Import("{ \"schemaVersion\": 1 }");
        Assert.False(bad.IsValid);
        Assert.Empty(service.Personal);
        Assert.StartsWith("Import refused", service.Message, StringComparison.Ordinal);
        var saves = store.Saves;

        var first = service.Import(Valid("Upper Deck")); // same name as an official theme
        Assert.True(first.IsValid);
        Assert.Equal("Upper Deck (2)", first.Theme!.Name);
        Assert.StartsWith("custom-", first.Theme.Id, StringComparison.Ordinal);
        Assert.Equal(OfficialThemes.UpperDeckId, service.Active.Id); // not applied
        Assert.Equal(saves + 1, store.Saves);
        Assert.Equal("Upper Deck (3)", service.Import(Valid("Upper Deck")).Theme!.Name);
        Assert.Equal(3, service.Official.Count); // officials untouched

        var restarted = store.Service();
        Assert.Equal(2, restarted.Personal.Count);
        Assert.Equal(service.Personal.Select(t => t.Palette), restarted.Personal.Select(t => t.Palette));
    }

    [Fact]
    public void An_import_that_cannot_be_saved_adds_nothing()
    {
        var store = new Store { Fail = true };
        var service = store.Service();
        Assert.False(service.Import(Valid()).IsValid);
        Assert.Empty(service.Personal);
    }

    [Fact]
    public void Export_duplicate_and_remove_follow_the_collections()
    {
        var store = new Store();
        var service = store.Service();
        service.Attach(new Applier());

        var exported = service.Export(OfficialThemes.ClearLabId);
        Assert.Equal(OfficialThemes.All[1].Palette, ThemeFile.Parse(exported, "custom-x").Theme!.Palette);
        Assert.Equal("Clear Lab.evatheme", ThemeService.FileNameOf(OfficialThemes.All[1]));
        Assert.Equal("a_b_c.evatheme", ThemeService.FileNameOf(OfficialThemes.UpperDeck with { Name = "a/b\\c" }));

        var copy = service.Duplicate(OfficialThemes.ClearLabId)!;
        Assert.Equal("Clear Lab copy", copy.Name);
        Assert.False(copy.IsOfficial);
        Assert.True(service.Apply(copy.Id));

        Assert.False(service.Remove(OfficialThemes.ClearLabId)); // officials are read-only
        Assert.True(service.Remove(copy.Id)); // the active one: Upper Deck first
        Assert.Equal(OfficialThemes.UpperDeckId, service.Active.Id);
        Assert.Empty(service.Personal);
    }

    [Fact]
    public void An_unreadable_saved_personal_theme_is_kept_unchanged()
    {
        var store = new Store { Section = JsonNode.Parse("""{ "version": 1, "active": "upper-deck", "personal": [ { "id": "custom-1", "theme": { "schemaVersion": 99 } } ] }""") };
        var service = store.Service();
        Assert.Empty(service.Personal);
        Assert.Single(service.Warnings);

        service.Import(Valid());
        var saved = store.Section!["personal"]!.AsArray();
        Assert.Equal(2, saved.Count);
        Assert.Contains(saved, e => (string?)e!["id"] == "custom-1" && (int?)e["theme"]!["schemaVersion"] == 99);
    }

    // ----- Gallery module, registration and application wiring --------------------------------------------------

    [Fact]
    public async Task The_gallery_is_a_single_registered_module_and_applies_globally()
    {
        await using var h = new Harness();
        var vm = h.ViewModel;
        var descriptor = vm.Modules.Get(ThemeGalleryViewModel.ModuleTypeId);
        Assert.True(descriptor.IsSingle);
        Assert.NotNull(descriptor.Factory);
        Assert.Equal("Palette", descriptor.IconKey);
        Assert.False(new ThemeGalleryViewModel(new ModuleCreation(descriptor, Guid.Empty, new ModuleServices
        {
            Interfaces = vm.Interfaces,
            Clock = h.Clock,
            Themes = vm.Themes,
        }, null)).SupportsPresentationModes); // no meaningless toggle

        vm.ToggleThemeGalleryCommand.Execute(null);
        var gallery = Assert.IsType<ThemeGalleryViewModel>(Assert.Single(vm.ModuleKit.OpenModules));
        Assert.Equal(3, gallery.Official.Count);
        Assert.True(gallery.Official[0].IsActive);

        gallery.Official[1].ApplyCommand.Execute(null);
        Assert.Equal(OfficialThemes.ClearLabId, vm.Themes.Active.Id);
        Assert.True(gallery.Official[1].IsActive);
        Assert.False(gallery.Official[0].IsActive);
        Assert.Equal("Active: Clear Lab", gallery.ActiveText);
        Assert.Contains("\"active\": \"clear-lab\"", h.Files.Files[Harness.SettingsPath], StringComparison.Ordinal);

        var file = h.Files.Files[Harness.SettingsPath];
        await using var restarted = new Harness(file);
        Assert.Equal(OfficialThemes.ClearLabId, restarted.ViewModel.Themes.Active.Id);
    }

    [Fact]
    public async Task Applying_a_theme_touches_no_module_state_or_network()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        var vm = h.ViewModel;
        var ip = vm.AddIpInstance(Adapters.EthernetId, null)!;
        ip.AddressText = "10.1.2.3";
        ip.PresentationMode = ModulePresentationMode.Advanced;
        var pulsator = vm.AddPulsator(null);
        var dispatches = vm.Pulse.TotalDispatches;
        var publicIp = h.PublicIp.Calls;

        foreach (var theme in OfficialThemes.All.Reverse())
        {
            Assert.True(vm.Themes.Apply(theme.Id) || theme.Id == vm.Themes.Active.Id);
        }

        Assert.Equal("10.1.2.3", ip.AddressText);
        Assert.Equal(ModulePresentationMode.Advanced, ip.PresentationMode);
        Assert.Equal(Adapters.EthernetId, ip.AdapterId);
        Assert.Contains(pulsator, vm.Pulsators);
        Assert.Equal(dispatches, vm.Pulse.TotalDispatches);
        Assert.Equal(publicIp, h.PublicIp.Calls);
    }

    // ----- Resources --------------------------------------------------------------------------------------------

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

    [Fact]
    public void The_documented_example_files_are_the_official_themes()
    {
        var folder = Path.Combine(Repo(), "docs", "themes");
        foreach (var official in OfficialThemes.All)
        {
            var file = Path.Combine(folder, official.Name + ThemeFile.Extension);
            var parsed = ThemeFile.Parse(File.ReadAllText(file), official.Id, official: true).Theme;
            Assert.NotNull(parsed);
            Assert.Equal(official.Palette, parsed.Palette);
            Assert.Equal(official.Appearance, parsed.Appearance);
        }
    }

    [Fact]
    public void Theme_keys_are_unique_and_every_theme_resource_a_view_uses_exists()
    {
        var keys = ThemeResourceMap.AllKeys.ToList();
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count());

        var app = Path.Combine(Repo(), "src", "EvaPulse.App");
        var xaml = Directory.GetFiles(app, "*.xaml", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);
        var defined = xaml.Values.SelectMany(t => Regex.Matches(t, "x:Key=\"([^\"]+)\"").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        defined.UnionWith(keys);
        var used = xaml.Values.SelectMany(t => Regex.Matches(t, @"\{DynamicResource ([A-Za-z0-9.]+)\}").Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        var missing = used.Where(k => !defined.Contains(k)).ToList();
        Assert.True(missing.Count == 0, "Resources used but defined nowhere: " + string.Join(", ", missing));
    }

    [Fact]
    public void Views_hold_no_hard_coded_colours_and_theme_colours_are_dynamic()
    {
        var app = Path.Combine(Repo(), "src", "EvaPulse.App");
        var keys = ThemeResourceMap.AllKeys.ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.GetFiles(app, "*.xaml", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotMatch(new Regex("#[0-9A-Fa-f]{6}"), text);
            var statics = Regex.Matches(text, @"\{StaticResource ([A-Za-z0-9.]+)\}").Select(m => m.Groups[1].Value).Where(keys.Contains).ToList();
            Assert.True(statics.Count == 0, $"{Path.GetFileName(file)} uses theme keys statically: {string.Join(", ", statics)}");
        }
    }
}
