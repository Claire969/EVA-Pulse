using System.Collections.ObjectModel;
using System.Text.Json.Nodes;

namespace EvaPulse.Presentation.Themes;

/// <summary>Applies a validated theme to the running application (the WPF resource swap lives in the App layer).</summary>
public interface IThemeApplier
{
    /// <summary>Applies the whole theme at once, or throws without changing anything visible.</summary>
    void Apply(ThemeDefinition theme);
}

/// <summary>Result of an import: the theme added to My collection, or why the file was refused (nothing changed).</summary>
public sealed record ThemeImportResult(ThemeDefinition? Theme, IReadOnlyList<string> Errors)
{
    public bool IsValid => Theme is not null;
}

/// <summary>
/// r5.3 — the one theme service of the application (independent of the Theme Gallery, ready for a future editor):
/// official and personal collections, the active theme, validated import / export, persistence of the selection and of
/// personal themes in the settings file ("themes" section, written with the settings' atomic save). Applying never
/// touches view models, monitoring, drafts, leases, histories or adapter selections: it is a resource swap.
/// </summary>
public sealed class ThemeService
{
    public const string Section = "themes";

    /// <summary>Most personal themes kept.</summary>
    public const int MaxPersonal = 50;

    private readonly Func<JsonNode?> _read;
    private readonly Func<JsonNode, bool> _save;
    private readonly List<JsonObject> _unreadable = [];
    private IThemeApplier? _applier;
    private ThemeDefinition _active = OfficialThemes.UpperDeck;
    private ThemeDefinition? _preview;
    private string? _message;

    public ThemeService(Func<JsonNode?> read, Func<JsonNode, bool> save)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(save);
        _read = read;
        _save = save;
        Load();
    }

    /// <summary>The official collection (read-only).</summary>
    public IReadOnlyList<ThemeDefinition> Official => OfficialThemes.All;

    /// <summary>My collection: imported and duplicated themes.</summary>
    public ObservableCollection<ThemeDefinition> Personal { get; } = [];

    /// <summary>The theme in use (what the application shows).</summary>
    public ThemeDefinition Active => _active;

    /// <summary>The last outcome in words (applied, refused, imported…), for the Gallery.</summary>
    public string? Message => _message;

    /// <summary>Notes about the saved themes at start-up (a saved theme that could not be read, a fallback).</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>The active theme or a collection changed.</summary>
    public event EventHandler? Changed;

    public IEnumerable<ThemeDefinition> All => Official.Concat(Personal);

    public ThemeDefinition? Find(string? id) => All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));

    /// <summary>Connects the application's applier and applies the saved theme (Upper Deck when none or unreadable).</summary>
    public void Attach(IThemeApplier applier)
    {
        ArgumentNullException.ThrowIfNull(applier);
        _applier = applier;
        var wanted = _active;
        if (!TryApply(wanted, out var error))
        {
            Warnings.Add($"The theme \"{wanted.Name}\" could not be applied ({error}); Upper Deck is used.");
            _message = Warnings[^1];
            _active = OfficialThemes.UpperDeck;
            if (!ReferenceEquals(wanted, OfficialThemes.UpperDeck))
            {
                TryApply(OfficialThemes.UpperDeck, out _);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies a theme of either collection to the whole application. False (and nothing changed) on failure.</summary>
    public bool Apply(string id)
    {
        if (Find(id) is not { } theme)
        {
            return Report(false, "This theme is not in the gallery any more.");
        }

        if (_preview is not null)
        {
            // r5.4: an explicit choice ends a Workspace test; the chosen theme wins (no stale revert over it).
            _preview = null;
            PreviewChanged?.Invoke(this, EventArgs.Empty);
            if (ReferenceEquals(theme, _active))
            {
                return TryApply(theme, out var back)
                    ? Report(true, $"Test ended; {theme.Name} is the active theme.")
                    : Report(false, $"{theme.Name} could not be applied ({back}).");
            }
        }

        if (ReferenceEquals(theme, _active))
        {
            return Report(true, $"{theme.Name} is already the active theme.");
        }

        if (!TryApply(theme, out var error))
        {
            return Report(false, $"{theme.Name} could not be applied ({error}). {_active.Name} is still active.");
        }

        _active = theme;
        Persist();
        return Report(true, $"{theme.Name} applied.");
    }

    // ----- r5.4: Space Shipyard support (save from the editor, reversible Workspace test, edit requests) -------------

    /// <summary>A theme is being tested on the Workspace (temporary; never saved; ends with <see cref="EndPreview"/>).</summary>
    public bool IsPreviewing => _preview is not null;

    /// <summary>The theme under test, or null.</summary>
    public ThemeDefinition? Preview => _preview;

    /// <summary>What is shown now: the test theme while previewing, else the active theme.</summary>
    public ThemeDefinition Shown => _preview ?? _active;

    /// <summary>A Workspace test started, changed or ended.</summary>
    public event EventHandler? PreviewChanged;

    /// <summary>Someone asked to edit a theme in Space Shipyard (the Gallery's "Edit" action): the id to open.</summary>
    public event EventHandler<string>? EditRequested;

    public void RequestEdit(string id) => EditRequested?.Invoke(this, id);

    /// <summary>
    /// Starts (or updates) the one Workspace test: the validated draft is applied to every window, the active theme and
    /// the settings are left as they are. False and nothing changed when it cannot be applied.
    /// </summary>
    public bool BeginPreview(ThemeDefinition draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!TryApply(draft, out var error))
        {
            return Report(false, $"The test could not start ({error}); {Shown.Name} is still shown.");
        }

        var started = _preview is null;
        _preview = draft;
        PreviewChanged?.Invoke(this, EventArgs.Empty);
        return Report(true, started ? $"Testing \"{draft.Name}\" on the Workspace (not saved). Stop the test to go back to {_active.Name}." : $"Test updated: \"{draft.Name}\".");
    }

    /// <summary>Ends the Workspace test: the active (saved) theme is shown again. Nothing to do when no test runs.</summary>
    public bool EndPreview()
    {
        if (_preview is null)
        {
            return true;
        }

        _preview = null;
        PreviewChanged?.Invoke(this, EventArgs.Empty);
        if (!TryApply(_active, out var error))
        {
            // Last resort: the default theme (the active selection itself is unchanged and is applied at the next start).
            TryApply(OfficialThemes.UpperDeck, out _);
            return Report(false, $"Back to {_active.Name} failed ({error}); Upper Deck is shown.");
        }

        return Report(true, $"Test ended: {_active.Name} is shown again.");
    }

    /// <summary>
    /// Saves an editor draft: <paramref name="replaceId"/> = a personal theme to update (same id, explicit), or null = a
    /// new personal theme. Official themes are never written. Unique names; a failed write keeps the previous data.
    /// Returns the saved theme, or null.
    /// </summary>
    public ThemeDefinition? Save(ThemeDefinition draft, string? replaceId)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var index = replaceId is null ? -1 : Personal.ToList().FindIndex(t => t.Id == replaceId);
        if (replaceId is not null && index < 0)
        {
            Report(false, "Only themes of My collection can be updated: use Save as new.");
            return null;
        }

        if (index < 0 && Personal.Count >= MaxPersonal)
        {
            Report(false, $"My collection already holds {MaxPersonal} themes: remove one first.");
            return null;
        }

        var old = index >= 0 ? Personal[index] : null;
        var saved = draft with { Id = old?.Id ?? NewId(), IsOfficial = false, Name = UniqueName(draft.Name, except: old) };
        if (old is null)
        {
            Personal.Add(saved);
        }
        else
        {
            Personal[index] = saved;
        }

        var wasActive = old is not null && ReferenceEquals(old, _active);
        if (wasActive)
        {
            _active = saved;
        }

        if (!Persist())
        {
            if (old is null)
            {
                Personal.Remove(saved);
            }
            else
            {
                Personal[index] = old;
            }

            if (wasActive)
            {
                _active = old!;
            }

            Report(false, "The theme could not be saved: nothing was changed.");
            return null;
        }

        if (wasActive && _preview is null)
        {
            TryApply(saved, out _); // the updated active theme is shown at once
        }

        Report(true, old is null ? $"{saved.Name} saved to My collection." : $"{saved.Name} updated.");
        return saved;
    }

    /// <summary>Back to the default official theme.</summary>
    public bool RestoreDefault() => Apply(OfficialThemes.UpperDeckId);

    /// <summary>Validates a file's text and, when valid, adds it to My collection (it is not applied).</summary>
    public ThemeImportResult Import(string? json)
    {
        if (Personal.Count >= MaxPersonal)
        {
            return Refuse($"My collection already holds {MaxPersonal} themes: remove one first.");
        }

        var parsed = ThemeFile.Parse(json, NewId());
        if (parsed.Theme is not { } theme)
        {
            return Refuse([.. parsed.Errors]);
        }

        theme = theme with { Name = UniqueName(theme.Name) };
        Personal.Add(theme);
        if (!Persist())
        {
            Personal.Remove(theme);
            return Refuse("The theme could not be saved: nothing was added.");
        }

        Report(true, $"{theme.Name} added to My collection. Click it to apply it.");
        return new ThemeImportResult(theme, []);

        ThemeImportResult Refuse(params string[] errors)
        {
            Report(false, "Import refused: " + string.Join(" ", errors));
            return new ThemeImportResult(null, errors);
        }
    }

    /// <summary>The theme as a portable file (any theme, official included).</summary>
    public string? Export(string id) => Find(id) is { } theme ? ThemeFile.Serialize(theme) : null;

    /// <summary>A personal copy of any theme ("Name copy"), not applied.</summary>
    public ThemeDefinition? Duplicate(string id)
    {
        if (Find(id) is not { } theme || Personal.Count >= MaxPersonal)
        {
            Report(false, Personal.Count >= MaxPersonal ? $"My collection already holds {MaxPersonal} themes." : "Theme not found.");
            return null;
        }

        var copy = theme with { Id = NewId(), IsOfficial = false, Name = UniqueName(Trim(theme.Name + " copy")) };
        Personal.Add(copy);
        if (!Persist())
        {
            Personal.Remove(copy);
            Report(false, "The copy could not be saved.");
            return null;
        }

        Report(true, $"{copy.Name} added to My collection.");
        return copy;
    }

    /// <summary>Removes a personal theme (official themes cannot be removed). The active one is replaced by Upper Deck first.</summary>
    public bool Remove(string id)
    {
        if (Personal.FirstOrDefault(t => t.Id == id) is not { } theme)
        {
            return Report(false, "Only themes of My collection can be removed.");
        }

        if (ReferenceEquals(theme, _active) && !Apply(OfficialThemes.UpperDeckId))
        {
            return false;
        }

        Personal.Remove(theme);
        Persist();
        return Report(true, $"{theme.Name} removed from My collection.");
    }

    /// <summary>A safe file name for an export ("Upper Deck.evatheme"): letters, digits, spaces, '-' and '_' only.</summary>
    public static string FileNameOf(ThemeDefinition theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        var safe = new string(theme.Name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '_').ToArray()).Trim();
        return (safe.Length == 0 ? "theme" : safe) + ThemeFile.Extension;
    }

    private static string NewId() => "custom-" + Guid.NewGuid().ToString("N");

    private static string Trim(string name) => name.Length <= ThemeFile.MaxNameLength ? name : name[..ThemeFile.MaxNameLength];

    private string UniqueName(string name, ThemeDefinition? except = null)
    {
        bool Taken(string n) => All.Any(t => !ReferenceEquals(t, except) && string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase));
        if (!Taken(name))
        {
            return name;
        }

        for (var i = 2; ; i++)
        {
            var suffix = $" ({i})";
            var candidate = Trim(name.Length + suffix.Length > ThemeFile.MaxNameLength ? name[..(ThemeFile.MaxNameLength - suffix.Length)] : name) + suffix;
            if (!Taken(candidate))
            {
                return candidate;
            }
        }
    }

    private bool TryApply(ThemeDefinition theme, out string? error)
    {
        error = null;
        if (_applier is null)
        {
            return true; // not attached yet (tests, start-up): the selection is what matters
        }

        try
        {
            _applier.Apply(theme);
            return true;
        }
#pragma warning disable CA1031 // any failure of the resource swap keeps the previous theme and is reported
        catch (Exception ex)
#pragma warning restore CA1031
        {
            error = ex.Message;
            return false;
        }
    }

    private bool Report(bool ok, string message)
    {
        _message = message;
        Changed?.Invoke(this, EventArgs.Empty);
        return ok;
    }

    private void Load()
    {
        if (_read() is not JsonObject root)
        {
            return; // old or missing settings: Upper Deck
        }

        if (root["personal"] is JsonArray personal)
        {
            foreach (var entry in personal.OfType<JsonObject>())
            {
                var id = entry["id"] is JsonValue v && v.TryGetValue(out string? s) && s.StartsWith("custom-", StringComparison.Ordinal) && s.Length <= 64 ? s : null;
                var parsed = id is null ? null : ThemeFile.Parse(entry["theme"]?.ToJsonString(), id);
                if (parsed?.Theme is { } theme && Personal.Count < MaxPersonal && Find(theme.Id) is null)
                {
                    Personal.Add(theme);
                }
                else
                {
                    _unreadable.Add((JsonObject)entry.DeepClone()); // kept as it was, never destroyed
                    Warnings.Add("A saved personal theme could not be read; it is kept unchanged in the settings file.");
                }
            }
        }

        var activeId = root["active"] is JsonValue a && a.TryGetValue(out string? active) ? active : null;
        if (activeId is not null)
        {
            if (Find(activeId) is { } saved)
            {
                _active = saved;
            }
            else
            {
                Warnings.Add("The saved theme is not available; Upper Deck is used.");
            }
        }
    }

    private bool Persist()
    {
        var personal = new JsonArray();
        foreach (var theme in Personal)
        {
            personal.Add(new JsonObject { ["id"] = theme.Id, ["theme"] = JsonNode.Parse(ThemeFile.Serialize(theme)) });
        }

        foreach (var raw in _unreadable)
        {
            personal.Add(raw.DeepClone());
        }

        return _save(new JsonObject { ["version"] = 1, ["active"] = _active.Id, ["personal"] = personal });
    }
}
