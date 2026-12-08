using System.Collections.ObjectModel;
using EvaPulse.Presentation.Modules;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Themes;

/// <summary>One theme card of the Gallery: name, swatches, a miniature preview (simulated values) and its actions.</summary>
public sealed class ThemeCardViewModel : ObservableObject
{
    private bool _isActive;

    public ThemeCardViewModel(ThemeDefinition theme, ThemeGalleryViewModel gallery)
    {
        ArgumentNullException.ThrowIfNull(theme);
        ArgumentNullException.ThrowIfNull(gallery);
        Theme = theme;
        var p = theme.Palette;
        Swatches = [p.Background.ToString(), p.Surface.ToString(), p.Accent.ToString(), p.Healthy.ToString(), p.Warning.ToString(), p.Error.ToString()];
        ApplyCommand = new RelayCommand(() => gallery.Apply(this));
        ExportCommand = new RelayCommand(() => gallery.Export(this));
        DuplicateCommand = new RelayCommand(() => gallery.Duplicate(this));
        RemoveCommand = new RelayCommand(() => gallery.Remove(this), () => !theme.IsOfficial);
        EditCommand = new RelayCommand(() => gallery.Edit(this));
    }

    public ThemeDefinition Theme { get; }

    public string Id => Theme.Id;

    public string Name => Theme.Name;

    public string Subtitle => Theme.IsOfficial ? "Official" : string.IsNullOrEmpty(Theme.Author) ? "Imported" : "By " + Theme.Author;

    public bool IsPersonal => !Theme.IsOfficial;

    /// <summary>Background, surface, accent, healthy, warning, error (#RRGGBB).</summary>
    public IReadOnlyList<string> Swatches { get; }

    // Miniature preview: the theme's own colours (the card shows them whatever theme is active).
    public string PreviewBackground => Theme.Palette.Background.ToString();

    public string PreviewSurface => Theme.Palette.Surface.Over(Theme.Palette.Background, Theme.Appearance.SurfaceOpacity).ToString();

    public string PreviewBorder => Theme.Palette.Border.ToString();

    public string PreviewInset => Theme.Palette.Inset.ToString();

    public string PreviewAccent => Theme.Palette.Accent.ToString();

    public string PreviewForeground => Theme.Palette.Foreground.ToString();

    public string PreviewSecondary => Theme.Palette.Secondary.ToString();

    public string PreviewHealthy => Theme.Palette.Healthy.ToString();

    public string PreviewWarning => Theme.Palette.Warning.ToString();

    public string PreviewTrack => Theme.Palette.Border.ToString();

    /// <summary>Simulated reading shown in the preview dial (no probe, no network).</summary>
    public static double PreviewSignal => 0.68;

    public bool IsActive { get => _isActive; set => SetProperty(ref _isActive, value); }

    public string AccessibleName => $"{Name} theme, {Subtitle}{(IsActive ? ", active" : string.Empty)}";

    public RelayCommand ApplyCommand { get; }

    public RelayCommand ExportCommand { get; }

    public RelayCommand DuplicateCommand { get; }

    public RelayCommand RemoveCommand { get; }

    /// <summary>r5.4: open this theme in Space Shipyard (officials are edited as a copy).</summary>
    public RelayCommand EditCommand { get; }

    internal void RaiseActive() => OnPropertyChanged(nameof(AccessibleName));
}

/// <summary>
/// r5.3 — the Theme Gallery: a single module of the generic path (Module Kit factory, shared shell, docking, windows and
/// placement). It lists the official collection and My collection, applies a theme with one click (globally, the Gallery
/// included), imports and exports portable theme files and restores the default. It edits no theme (the future Space
/// Shipyard editor will use the same <see cref="ThemeService"/>), sends nothing and reads no network state.
/// </summary>
public sealed class ThemeGalleryViewModel : HostedModule, IDisposable
{
    public const string ModuleTypeId = "themeGallery";

    private readonly ThemeService _themes;
    private readonly IThemeFiles? _files;
    private DockZone _zone = DockZone.Right;
    private string? _status;
    private bool _statusIsError;
    private bool _disposed;

    public static ModuleDescriptor Descriptor { get; } = new()
    {
        TypeId = ModuleTypeId,
        DisplayName = "Theme Gallery",
        IconKey = "Palette",
        Instancing = ModuleInstancing.Single,
        Capabilities = ModuleCapabilities.Dock,
        Summary = "Themes of EVA Pulse: apply an official or imported theme, import or export .evatheme files.",
        Factory = creation => new ThemeGalleryViewModel(creation),
    };

    public ThemeGalleryViewModel(ModuleCreation creation)
    {
        ArgumentNullException.ThrowIfNull(creation);
        _themes = creation.Services.Themes ?? throw new InvalidOperationException("The Theme Gallery needs the theme service.");
        _files = creation.Services.ThemeFiles;
        Id = creation.InstanceId;
        ImportCommand = new RelayCommand(Import, () => _files is not null);
        RestoreDefaultCommand = new RelayCommand(() => Show(_themes.RestoreDefault(), _themes.Message));
        _themes.Changed += OnThemesChanged;
        _themes.Personal.CollectionChanged += OnPersonalChanged;
        SyncCards();
    }

    public override string Id { get; }

    public override string TypeId => ModuleTypeId;

    public override string Title => "Theme Gallery";

    public override DockZone Zone
    {
        get => _zone;
        set => _zone = value;
    }

    /// <summary>Compact cards: useful from 260 DIPs; the list scrolls inside the module when needed.</summary>
    protected override WidgetMetrics DeclaredMetrics => new(260, 220, 320, 420);

    public ObservableCollection<ThemeCardViewModel> Official { get; } = [];

    public ObservableCollection<ThemeCardViewModel> Personal { get; } = [];

    public bool HasPersonal => Personal.Count > 0;

    public string ActiveText => "Active: " + _themes.Active.Name;

    /// <summary>The last real outcome (never a success that did not happen).</summary>
    public string? Status { get => _status; private set => SetProperty(ref _status, value); }

    public bool StatusIsError { get => _statusIsError; private set => SetProperty(ref _statusIsError, value); }

    public RelayCommand ImportCommand { get; }

    public RelayCommand RestoreDefaultCommand { get; }

    internal void Apply(ThemeCardViewModel card) => Show(_themes.Apply(card.Id), _themes.Message);

    internal void Duplicate(ThemeCardViewModel card) => Show(_themes.Duplicate(card.Id) is not null, _themes.Message);

    internal void Remove(ThemeCardViewModel card) => Show(_themes.Remove(card.Id), _themes.Message);

    internal void Edit(ThemeCardViewModel card) => _themes.RequestEdit(card.Id);

    /// <summary>r5.4: a Space Shipyard draft is being tested on the Workspace.</summary>
    public bool IsTesting => _themes.IsPreviewing;

    public string TestText => _themes.Preview is { } p ? $"Testing \"{p.Name}\" — not saved." : string.Empty;

    /// <summary>r5.4: stops the Workspace test (the active theme is shown again).</summary>
    public RelayCommand StopTestCommand => _stopTest ??= new RelayCommand(() => Show(_themes.EndPreview(), _themes.Message));

    private RelayCommand? _stopTest;

    /// <summary>r5.4: opens Space Shipyard on the active theme.</summary>
    public RelayCommand OpenEditorCommand => _openEditor ??= new RelayCommand(() => _themes.RequestEdit(_themes.Active.Id));

    private RelayCommand? _openEditor;

    internal void Export(ThemeCardViewModel card)
    {
        if (_files is null || _themes.Export(card.Id) is not { } json)
        {
            Show(false, "Export is not available.");
            return;
        }

        if (_files.PickExport(ThemeService.FileNameOf(card.Theme)) is not { } path)
        {
            return; // cancelled: nothing to say
        }

        try
        {
            _files.WriteText(path, json);
            Show(true, $"{card.Name} exported to {Path.GetFileName(path)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Show(false, $"Export failed: {ex.Message}");
        }
    }

    private void Import()
    {
        if (_files?.PickImport() is not { } path)
        {
            return;
        }

        string text;
        try
        {
            text = _files.ReadText(path, ThemeFile.MaxBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Show(false, $"Import refused: {ex.Message}");
            return;
        }

        var result = _themes.Import(text);
        Show(result.IsValid, _themes.Message);
    }

    private void Show(bool ok, string? message)
    {
        StatusIsError = !ok;
        Status = message;
    }

    private void OnThemesChanged(object? sender, EventArgs e)
    {
        foreach (var card in Official.Concat(Personal))
        {
            card.IsActive = ReferenceEquals(card.Theme, _themes.Active);
            card.RaiseActive();
        }

        OnPropertyChanged(nameof(ActiveText));
        OnPropertyChanged(nameof(IsTesting));
        OnPropertyChanged(nameof(TestText));
    }

    private void OnPersonalChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => SyncCards();

    private void SyncCards()
    {
        if (Official.Count == 0)
        {
            foreach (var theme in _themes.Official)
            {
                Official.Add(new ThemeCardViewModel(theme, this));
            }
        }

        var wanted = _themes.Personal.ToList();
        for (var i = Personal.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(Personal[i].Theme))
            {
                Personal.RemoveAt(i);
            }
        }

        foreach (var theme in wanted.Where(t => Personal.All(c => !ReferenceEquals(c.Theme, t))))
        {
            Personal.Add(new ThemeCardViewModel(theme, this));
        }

        OnPropertyChanged(nameof(HasPersonal));
        OnThemesChanged(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _themes.Changed -= OnThemesChanged;
            _themes.Personal.CollectionChanged -= OnPersonalChanged;
        }
    }
}
