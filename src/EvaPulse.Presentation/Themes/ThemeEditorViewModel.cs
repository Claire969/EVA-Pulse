using System.Collections.ObjectModel;
using System.Globalization;
using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Themes;

/// <summary>One colour of the draft: stated (required or explicit override) or derived from the required colours.</summary>
public sealed class ThemeColorFieldViewModel : ObservableObject
{
    private readonly ThemeEditorViewModel _editor;
    private string _text = string.Empty;
    private string? _error;

    internal ThemeColorFieldViewModel(ThemeColorField field, ThemeEditorViewModel editor)
    {
        Field = field;
        _editor = editor;
        ResetToDerivedCommand = new RelayCommand(() => _editor.ResetToDerived(Key), () => !IsRequired && IsExplicit);
        RevertCommand = new RelayCommand(() => _editor.RevertColor(Key), () => _editor.ColorDiffersFromSource(Key));
        SelectCommand = new RelayCommand(() => _editor.SelectedColor = this);
    }

    public ThemeColorField Field { get; }

    public string Key => Field.Key;

    public string Label => Field.Label;

    public string Group => Field.Group;

    public string Uses => Field.Uses;

    public bool IsRequired => ThemeFile.RequiredColors.Contains(Key);

    /// <summary>Stated by the draft (required, or an override of a derived colour).</summary>
    public bool IsExplicit => _editor.IsStated(Key);

    /// <summary>"Required", "Override" or "Derived" (words, not colour only).</summary>
    public string StateText => IsRequired ? "Required" : IsExplicit ? "Override" : "Derived";

    /// <summary>The colour in effect (stated or derived), #RRGGBB.</summary>
    public string Effective => _editor.EffectiveHex(Key);

    /// <summary>The hex box. A valid #RRGGBB states the colour (an override for an optional key); anything else is kept here only.</summary>
    public string Text
    {
        get => _text;
        set
        {
            value = (value ?? string.Empty).Trim();
            if (!SetProperty(ref _text, value))
            {
                return;
            }

            if (value.Length == 7 && ThemeColor.TryParse(value, out var color))
            {
                Error = null;
                _editor.SetColor(Key, color);
            }
            else
            {
                Error = "Write the colour as #RRGGBB (the last valid colour is kept).";
                _editor.FieldInvalid(this);
            }
        }
    }

    public string? Error { get => _error; private set => SetProperty(ref _error, value); }

    public RelayCommand ResetToDerivedCommand { get; }

    public RelayCommand RevertCommand { get; }

    public RelayCommand SelectCommand { get; }

    public string AccessibleName => $"{Label}, {StateText}, {Effective}";

    /// <summary>The editor changed the colour (derivation, reset, picker): the box follows without re-entering the editor.</summary>
    internal void Sync()
    {
        _text = Effective;
        _error = null;
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(Effective));
        OnPropertyChanged(nameof(IsExplicit));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(AccessibleName));
        ResetToDerivedCommand.RaiseCanExecuteChanged();
        RevertCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>One appearance value of the draft, within its schema-1 range.</summary>
public sealed class ThemeAppearanceFieldViewModel : ObservableObject
{
    private readonly ThemeEditorViewModel _editor;

    internal ThemeAppearanceFieldViewModel(ThemeAppearanceField field, ThemeEditorViewModel editor)
    {
        Field = field;
        _editor = editor;
        (Min, Max, Default) = ThemeFile.AppearanceRanges[field.Key];
        ResetCommand = new RelayCommand(() => Value = Default, () => Math.Abs(Value - Default) > 1e-9);
    }

    public ThemeAppearanceField Field { get; }

    public string Key => Field.Key;

    public string Label => Field.Label;

    public string Uses => Field.Uses;

    public double Min { get; }

    public double Max { get; }

    public double Default { get; }

    public double Step => Field.Step;

    /// <summary>Clamped to the range and rounded to the step.</summary>
    public double Value
    {
        get => _editor.AppearanceValue(Key);
        set
        {
            var v = Math.Clamp(Math.Round(value / Step) * Step, Min, Max);
            v = Math.Round(v, 4);
            if (Math.Abs(v - Value) < 1e-9)
            {
                return;
            }

            _editor.SetAppearance(Key, v);
        }
    }

    /// <summary>Value with its unit ("90 %", "8 DIP", "1.05 ×").</summary>
    public string ValueText => Field.Unit switch
    {
        "%" => string.Create(CultureInfo.InvariantCulture, $"{Value * 100:0} %"),
        "×" => string.Create(CultureInfo.InvariantCulture, $"{Value:0.00} ×"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{Value:0.#} {Field.Unit}"),
    };

    public string RangeText => Field.Unit == "%"
        ? string.Create(CultureInfo.InvariantCulture, $"{Min * 100:0} – {Max * 100:0} %, default {Default * 100:0} %")
        : string.Create(CultureInfo.InvariantCulture, $"{Min:0.##} – {Max:0.##} {Field.Unit}, default {Default:0.##}");

    public RelayCommand ResetCommand { get; }

    internal void Sync()
    {
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(ValueText));
        ResetCommand.RaiseCanExecuteChanged();
    }
}

/// <summary>A group of colour fields ("Surfaces", "Status"…).</summary>
public sealed record ThemeColorGroup(string Name, IReadOnlyList<ThemeColorFieldViewModel> Fields);

/// <summary>
/// r5.4 — Space Shipyard, the theme editor: a single module of the generic path. It edits a working draft of a theme
/// (official or personal source; officials are never written), validated by the schema-1 builder after every change.
/// The editor's own previews use the last valid draft only inside the module; nothing is applied globally unless the
/// user starts the explicit, reversible "Test on Workspace" (one session, through the theme service; never saved).
/// Save writes a personal theme (new, or an explicit update of a personal source); Save &amp; apply also makes it active.
/// It sends nothing, reads no network state and touches no other module.
/// </summary>
public sealed class ThemeEditorViewModel : HostedModule, IModuleTick, IDisposable
{
    public const string ModuleTypeId = "spaceShipyard";

    /// <summary>A Workspace test follows the draft after this quiet time (slider drags are coalesced).</summary>
    public static readonly TimeSpan TestSettle = TimeSpan.FromMilliseconds(300);

    private readonly ThemeService _themes;
    private readonly IThemeFiles? _files;
    private readonly ModuleServices _services;
    private readonly Dictionary<string, ThemeColor> _stated = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _appearance = new(StringComparer.Ordinal);
    private DockZone _zone = DockZone.Right;
    private ThemeDefinition _source = OfficialThemes.UpperDeck;
    private ThemeDefinition _preview = OfficialThemes.UpperDeck;
    private ThemePalette _palette = OfficialThemes.UpperDeck.Palette;
    private string _name = string.Empty;
    private string? _author;
    private string _loadedName = string.Empty;
    private string? _loadedAuthor;
    private IReadOnlyList<string> _problems = [];
    private ThemeColorFieldViewModel? _selected;
    private bool _testing;
    private TimeSpan? _testDueAt;
    private string? _status;
    private bool _statusIsError;
    private bool _loading;
    private bool _disposed;
    private bool _syncingPicker;

    public static ModuleDescriptor Descriptor { get; } = new()
    {
        TypeId = ModuleTypeId,
        DisplayName = "Space Shipyard",
        IconKey = "Wrench",
        Instancing = ModuleInstancing.Single,
        Capabilities = ModuleCapabilities.Dock,
        DefaultWindow = ModuleWindowState.Window,
        Summary = "Theme Editor — Create and customize EVA Pulse themes.",
        Factory = creation => new ThemeEditorViewModel(creation),
    };

    public ThemeEditorViewModel(ModuleCreation creation)
    {
        ArgumentNullException.ThrowIfNull(creation);
        _services = creation.Services;
        _themes = _services.Themes ?? throw new InvalidOperationException("Space Shipyard needs the theme service.");
        _files = _services.ThemeFiles;
        Id = creation.InstanceId;

        foreach (var group in ThemeFields.Colors.GroupBy(f => f.Group))
        {
            ColorGroups.Add(new ThemeColorGroup(group.Key, group.Select(f => new ThemeColorFieldViewModel(f, this)).ToList()));
        }

        AppearanceFields = ThemeFields.Appearance.Select(f => new ThemeAppearanceFieldViewModel(f, this)).ToList();

        SaveCommand = new RelayCommand(() => SaveDraft(apply: false, asNew: SourceIsOfficial), () => IsValid);
        SaveAsCommand = new RelayCommand(() => SaveDraft(apply: false, asNew: true), () => IsValid);
        SaveAndApplyCommand = new RelayCommand(() => SaveDraft(apply: true, asNew: SourceIsOfficial), () => IsValid);
        ExportCommand = new RelayCommand(Export, () => IsValid && _files is not null);
        ResetDraftCommand = new RelayCommand(() => ResetDraft(confirm: true), () => IsDirty);
        DiscardCommand = new RelayCommand(Discard);
        TestOnWorkspaceCommand = new RelayCommand(StartTest, () => IsValid);
        StopTestCommand = new RelayCommand(StopTest, () => _testing);

        _themes.Changed += OnThemesChanged;
        _themes.PreviewChanged += OnPreviewChanged;
        Load(_themes.Active);
    }

    public override string Id { get; }

    public override string TypeId => ModuleTypeId;

    public override string Title => "Space Shipyard";

    public override DockZone Zone
    {
        get => _zone;
        set => _zone = value;
    }

    /// <summary>r5.4.1 studio: Colours | Appearance | Preview side by side from about 1000 DIPs (opens at 1120 × 660 when the monitor allows); fewer columns, with local scrolling, below.</summary>
    protected override WidgetMetrics DeclaredMetrics => new(340, 320, 1120, 660);

    /// <summary>The window height is the user's (the editor scrolls inside); the content is not capped in width.</summary>
    public override ModuleSizing Sizing { get; } = new(StretchHeight: true);

    // ----- Source, draft identity ---------------------------------------------------------------------------------

    /// <summary>Themes that can be a source (official and personal).</summary>
    public IReadOnlyList<ThemeDefinition> Sources => _themes.All.ToList();

    public string SourceId
    {
        get => _source.Id;
        set
        {
            if (value is null || value == _source.Id || _themes.Find(value) is not { } theme)
            {
                return;
            }

            if (IsDirty && !_services.Confirm($"Discard the changes of this draft and start from \"{theme.Name}\"?"))
            {
                OnPropertyChanged(); // the selector shows the current source again
                return;
            }

            Load(theme);
        }
    }

    public ThemeDefinition Source => _source;

    public bool SourceIsOfficial => _source.IsOfficial;

    /// <summary>"Save" updates a personal source; an official source is never written ("Save as new").</summary>
    public string SaveLabel => SourceIsOfficial ? "Save as new theme" : "Save";

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value ?? string.Empty))
            {
                Changed();
            }
        }
    }

    public string? Author
    {
        get => _author;
        set
        {
            if (SetProperty(ref _author, string.IsNullOrWhiteSpace(value) ? null : value))
            {
                Changed();
            }
        }
    }

    // ----- Fields ---------------------------------------------------------------------------------------------------

    public ObservableCollection<ThemeColorGroup> ColorGroups { get; } = [];

    public IEnumerable<ThemeColorFieldViewModel> ColorFields => ColorGroups.SelectMany(g => g.Fields);

    /// <summary>r5.4.1: the eight colours every theme states, always visible at the top of the Colours column.</summary>
    public IReadOnlyList<ThemeColorFieldViewModel> MainColors => _main ??= ThemeFile.RequiredColors.Select(k => ColorFields.Single(f => f.Key == k)).ToList();

    /// <summary>r5.4.1: the optional (derived or overridden) colours by group, in collapsible sections.</summary>
    public IReadOnlyList<ThemeColorGroup> MoreColorGroups => _more ??= ColorGroups
        .Select(g => new ThemeColorGroup(g.Name, g.Fields.Where(f => !f.IsRequired).ToList()))
        .Where(g => g.Fields.Count > 0).ToList();

    private IReadOnlyList<ThemeColorFieldViewModel>? _main;
    private IReadOnlyList<ThemeColorGroup>? _more;

    /// <summary>r5.4.1: "2 problems" (details on demand), or null when the draft is valid.</summary>
    public string? ProblemSummary
    {
        get
        {
            var count = Problems.Count + ColorFields.Count(f => f.Error is not null);
            return count == 0 ? null : count == 1 ? "1 problem" : $"{count} problems";
        }
    }

    /// <summary>r5.4.1 state chips: the draft differs from its source.</summary>
    public bool ShowsChangedChip => IsDirty;

    /// <summary>The source is the active theme (and the draft is unchanged): what you see is applied.</summary>
    public bool IsSourceActive => ReferenceEquals(_source, _themes.Active);

    public IReadOnlyList<ThemeAppearanceFieldViewModel> AppearanceFields { get; }

    /// <summary>The colour the picker edits.</summary>
    public ThemeColorFieldViewModel? SelectedColor
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                SyncPicker();
            }
        }
    }

    private double _hue;
    private double _saturation;
    private double _lightness;

    /// <summary>Picker: hue 0 … 360 of the selected colour.</summary>
    public double Hue { get => _hue; set => SetPicker(ref _hue, value); }

    /// <summary>Picker: saturation 0 … 100.</summary>
    public double Saturation { get => _saturation; set => SetPicker(ref _saturation, value); }

    /// <summary>Picker: lightness 0 … 100.</summary>
    public double Lightness { get => _lightness; set => SetPicker(ref _lightness, value); }

    // ----- Validation and preview ------------------------------------------------------------------------------------

    /// <summary>Why the draft cannot be saved or tested now (contrast pairs, ranges, name); empty when valid.</summary>
    public IReadOnlyList<string> Problems { get => _problems; private set => SetProperty(ref _problems, value); }

    public bool IsValid => Problems.Count == 0 && ColorFields.All(f => f.Error is null);

    /// <summary>The last valid draft: what the editor's previews show (scoped to the module).</summary>
    public ThemeDefinition PreviewTheme => _preview;

    /// <summary>The previews must be rebuilt (the view coalesces this).</summary>
    public event EventHandler? PreviewThemeChanged;

    /// <summary>The draft differs from its source (colours, overrides, appearance, name or author as first proposed).</summary>
    public bool IsDirty =>
        _name.Trim() != _loadedName || (_author ?? string.Empty) != (_loadedAuthor ?? string.Empty)
        || !SameColors(_stated, ThemeFile.StatedColors(_source))
        || ThemeFile.AppearanceValues(_source.Appearance).Any(a => Math.Abs(a.Value - _appearance[a.Key]) > 1e-9);

    /// <summary>This editor's Workspace test is running.</summary>
    public bool IsTesting => _testing;

    /// <summary>Source, draft, saved, applied and test in one line (words).</summary>
    public string StateLine => string.Join(" · ", new[]
    {
        $"Source: {_source.Name}{(_source.IsOfficial ? " (official, read-only)" : " (My collection)")}",
        IsDirty ? "Draft: changed, not saved" : "Draft: same as source",
        $"Applied: {_themes.Active.Name}",
        _testing ? "Testing on Workspace" : _themes.IsPreviewing ? "Another test is running" : "Not testing",
    });

    public string? Status { get => _status; private set => SetProperty(ref _status, value); }

    public bool StatusIsError { get => _statusIsError; private set => SetProperty(ref _statusIsError, value); }

    // ----- Commands -------------------------------------------------------------------------------------------------

    public RelayCommand SaveCommand { get; }

    public RelayCommand SaveAsCommand { get; }

    public RelayCommand SaveAndApplyCommand { get; }

    public RelayCommand ExportCommand { get; }

    public RelayCommand ResetDraftCommand { get; }

    public RelayCommand DiscardCommand { get; }

    public RelayCommand TestOnWorkspaceCommand { get; }

    public RelayCommand StopTestCommand { get; }

    /// <summary>Opens a theme as the source of a new draft (the Gallery's "Edit in Space Shipyard").</summary>
    public void Edit(string themeId)
    {
        if (_themes.Find(themeId) is { } theme && theme.Id != _source.Id)
        {
            SourceId = theme.Id;
        }
    }

    // ----- Editor operations (fields call these) --------------------------------------------------------------------

    internal bool IsStated(string key) => _stated.ContainsKey(key);

    internal string EffectiveHex(string key) => ThemeFile.Colors(_palette).First(c => c.Key == key).Color.ToString();

    internal double AppearanceValue(string key) => _appearance[key];

    internal bool ColorDiffersFromSource(string key)
    {
        var source = ThemeFile.StatedColors(_source);
        var mine = _stated.TryGetValue(key, out var a) ? a : (ThemeColor?)null;
        var theirs = source.TryGetValue(key, out var b) ? b : (ThemeColor?)null;
        return mine != theirs;
    }

    internal void SetColor(string key, ThemeColor color)
    {
        if (_stated.TryGetValue(key, out var old) && old == color)
        {
            return;
        }

        _stated[key] = color;
        Changed();
    }

    internal void ResetToDerived(string key)
    {
        if (!ThemeFile.RequiredColors.Contains(key) && _stated.Remove(key))
        {
            Changed();
        }
    }

    internal void RevertColor(string key)
    {
        if (ThemeFile.StatedColors(_source).TryGetValue(key, out var value))
        {
            _stated[key] = value;
        }
        else
        {
            _stated.Remove(key);
        }

        Changed();
    }

    internal void SetAppearance(string key, double value)
    {
        _appearance[key] = value;
        Changed();
    }

    internal void FieldInvalid(ThemeColorFieldViewModel field)
    {
        OnPropertyChanged(nameof(IsValid));
        OnPropertyChanged(nameof(ProblemSummary));
        RaiseCommands();
        Show(false, $"{field.Label}: the colour is not valid; the last valid draft stays in the preview.");
    }

    // ----- Tick: coalesced Workspace test --------------------------------------------------------------------------

    public void Tick()
    {
        if (_testing && _testDueAt is { } due && _services.Clock.Elapsed >= due)
        {
            _testDueAt = null;
            if (IsValid)
            {
                _themes.BeginPreview(_preview);
            }
        }
    }

    // ----- Close -----------------------------------------------------------------------------------------------------

    /// <summary>Closing asks before losing a changed draft, and always ends this editor's Workspace test.</summary>
    protected override bool TryPrepareClose()
    {
        if (IsDirty && !_services.Confirm("Close Space Shipyard and discard the changes of this draft?"))
        {
            return false;
        }

        StopTest();
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_testing)
        {
            _themes.EndPreview();
        }

        _themes.Changed -= OnThemesChanged;
        _themes.PreviewChanged -= OnPreviewChanged;
    }

    // ----- Internals ------------------------------------------------------------------------------------------------

    private void Load(ThemeDefinition source)
    {
        _loading = true;
        try
        {
            _source = source;
            _stated.Clear();
            foreach (var (key, color) in ThemeFile.StatedColors(source))
            {
                _stated[key] = color;
            }

            _appearance.Clear();
            foreach (var (key, value) in ThemeFile.AppearanceValues(source.Appearance))
            {
                _appearance[key] = value;
            }

            _name = _loadedName = source.IsOfficial ? source.Name + " custom" : source.Name;
            _author = _loadedAuthor = source.IsOfficial ? null : source.Author;
            OnPropertyChanged(nameof(Name));
            OnPropertyChanged(nameof(Author));
            OnPropertyChanged(nameof(SourceId));
            OnPropertyChanged(nameof(Source));
            OnPropertyChanged(nameof(SourceIsOfficial));
            OnPropertyChanged(nameof(SaveLabel));
        }
        finally
        {
            _loading = false;
        }

        Changed();
        SelectedColor ??= ColorFields.First(f => f.Key == "accent");
        Show(true, source.IsOfficial
            ? $"Editing a copy of {source.Name}: official themes are never changed; saving creates a new theme."
            : $"Editing {source.Name} (My collection).");
    }

    private void Changed()
    {
        if (_loading)
        {
            return;
        }

        var result = ThemeFile.Build(_source.Id, _name, _author, _stated, _appearance);
        Problems = result.Errors;
        if (result.Theme is { } theme)
        {
            _palette = theme.Palette;
            _preview = theme;
            PreviewThemeChanged?.Invoke(this, EventArgs.Empty);
            if (_testing)
            {
                _testDueAt = _services.Clock.Elapsed + TestSettle; // coalesced: the Workspace follows when the drag pauses
            }
        }
        else
        {
            // Not valid: derived colours still follow for the boxes, the previews keep the last valid draft.
            if (ThemeFile.RequiredColors.All(_stated.ContainsKey))
            {
                _palette = ThemeFile.Derive(_stated);
            }
        }

        foreach (var field in ColorFields)
        {
            field.Sync();
        }

        foreach (var field in AppearanceFields)
        {
            field.Sync();
        }

        SyncPicker();
        OnPropertyChanged(nameof(IsValid));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(StateLine));
        OnPropertyChanged(nameof(ProblemSummary));
        OnPropertyChanged(nameof(ShowsChangedChip));
        OnPropertyChanged(nameof(IsSourceActive));
        RaiseCommands();
    }

    private void SyncPicker()
    {
        if (_selected is null || !ThemeColor.TryParse(_selected.Effective, out var c))
        {
            return;
        }

        var (h, s, l) = c.ToHsl();
        _syncingPicker = true;
        try
        {
            _hue = Math.Round(h);
            _saturation = Math.Round(s);
            _lightness = Math.Round(l);
            OnPropertyChanged(nameof(Hue));
            OnPropertyChanged(nameof(Saturation));
            OnPropertyChanged(nameof(Lightness));
        }
        finally
        {
            _syncingPicker = false;
        }
    }

    private void SetPicker(ref double field, double value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (!SetProperty(ref field, value, name) || _syncingPicker || _selected is null)
        {
            return;
        }

        SetColor(_selected.Key, ThemeColor.FromHsl(_hue, _saturation, _lightness));
    }

    private void SaveDraft(bool apply, bool asNew)
    {
        if (!IsValid)
        {
            Show(false, "The draft is not valid: " + string.Join(" ", Problems));
            return;
        }

        var saved = _themes.Save(_preview, asNew ? null : _source.Id);
        if (saved is null)
        {
            Show(false, _themes.Message);
            return;
        }

        if (apply)
        {
            if (_testing)
            {
                _testing = false; // the explicit choice ends the test (no revert over it)
            }

            if (!_themes.Apply(saved.Id))
            {
                Show(false, $"{saved.Name} was saved, but could not be applied: {_themes.Message}");
                Load(saved);
                return;
            }
        }

        Load(saved);
        Show(true, apply ? $"{saved.Name} saved and applied." : $"{saved.Name} saved to My collection (not applied).");
    }

    private void Export()
    {
        if (_files is null || !IsValid)
        {
            return;
        }

        if (_files.PickExport(ThemeService.FileNameOf(_preview)) is not { } path)
        {
            return;
        }

        try
        {
            _files.WriteText(path, ThemeFile.Serialize(_preview));
            Show(true, $"Draft exported to {Path.GetFileName(path)} (it is not saved in My collection).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(false, $"Export failed: {ex.Message}");
        }
    }

    private void ResetDraft(bool confirm)
    {
        if (confirm && IsDirty && !_services.Confirm($"Reset the draft to \"{_source.Name}\"? Your changes are lost."))
        {
            return;
        }

        Load(_source);
    }

    private void Discard()
    {
        if (IsDirty && !_services.Confirm("Discard the changes of this draft?"))
        {
            return;
        }

        StopTest();
        Load(_source);
        Show(true, "Draft discarded; nothing was saved or applied.");
    }

    private void StartTest()
    {
        if (!IsValid)
        {
            return;
        }

        if (_themes.IsPreviewing && !_testing && !_services.Confirm("Another theme test is running. Replace it with this draft?"))
        {
            return;
        }

        if (_themes.BeginPreview(_preview))
        {
            _testing = true;
            _testDueAt = null;
        }

        Show(_testing, _themes.Message);
        RaiseCommands();
        OnPropertyChanged(nameof(IsTesting));
        OnPropertyChanged(nameof(StateLine));
    }

    private void StopTest()
    {
        if (!_testing)
        {
            return;
        }

        _testing = false;
        _testDueAt = null;
        _themes.EndPreview();
        RaiseCommands();
        OnPropertyChanged(nameof(IsTesting));
        OnPropertyChanged(nameof(StateLine));
    }

    private void OnPreviewChanged(object? sender, EventArgs e)
    {
        // Another action ended or replaced the test (a Gallery choice, the Dock's Stop): this editor stops following it.
        if (_testing && !_themes.IsPreviewing)
        {
            _testing = false;
            _testDueAt = null;
            RaiseCommands();
            OnPropertyChanged(nameof(IsTesting));
        }

        OnPropertyChanged(nameof(StateLine));
    }

    private void OnThemesChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(Sources));
        OnPropertyChanged(nameof(StateLine));
        OnPropertyChanged(nameof(IsSourceActive));
    }

    private void Show(bool ok, string? message)
    {
        StatusIsError = !ok;
        Status = message;
    }

    private void RaiseCommands()
    {
        SaveCommand.RaiseCanExecuteChanged();
        SaveAsCommand.RaiseCanExecuteChanged();
        SaveAndApplyCommand.RaiseCanExecuteChanged();
        ExportCommand.RaiseCanExecuteChanged();
        ResetDraftCommand.RaiseCanExecuteChanged();
        TestOnWorkspaceCommand.RaiseCanExecuteChanged();
        StopTestCommand.RaiseCanExecuteChanged();
    }

    private static bool SameColors(IReadOnlyDictionary<string, ThemeColor> a, IReadOnlyDictionary<string, ThemeColor> b) =>
        a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);
}
