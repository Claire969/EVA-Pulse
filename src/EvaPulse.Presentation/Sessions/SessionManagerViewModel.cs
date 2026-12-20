using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using EvaPulse.Core.Recording;

namespace EvaPulse.Presentation.Sessions;

/// <summary>File and dialog operations of the Session Manager (the WPF dialogs in the app; fakes in tests).</summary>
public sealed class SessionManagerServices
{
    public required IRecordingArchive Archive { get; init; }

    public required IRecordingMaintenance Maintenance { get; init; }

    /// <summary>Save dialog: (title, suggested file name, filter) → chosen path or null. It asks before overwriting.</summary>
    public Func<string, string, string, string?> SaveFile { get; init; } = (_, _, _) => null;

    /// <summary>Open dialog: (title, filter) → chosen path or null.</summary>
    public Func<string, string, string?> OpenFile { get; init; } = (_, _) => null;

    public Func<string, bool> Confirm { get; init; } = _ => false;

    /// <summary>Application name written into exported files.</summary>
    public string AppName { get; init; } = "EVA Pulse";

    public TimeProvider Time { get; init; } = TimeProvider.System;

    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Local;

    /// <summary>m5.1: review sizes (windows are read from the archive; nothing is loaded whole).</summary>
    public SessionReviewOptions Review { get; init; } = new();

    public PortableSessionFile.Limits ImportLimits { get; init; } = new();
}

/// <summary>One row of the session list.</summary>
public sealed class SessionListItem(RecordingSessionInfo info, TimeZoneInfo zone)
{
    public RecordingSessionInfo Info { get; } = info;

    public Guid Id => Info.Id;

    public string Name => Info.Name;

    public string When => TimeZoneInfo.ConvertTime(Info.StartUtc, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public string DurationText => Info.Duration is { } d ? SessionReviewViewModel.Span(d) : "—";

    public string StateText => Info.State switch
    {
        RecordingSessionState.Recording => "● Recording",
        RecordingSessionState.Interrupted => "Interrupted",
        _ => "Finalized",
    } + (Info.Lost > 0 ? " · gaps" : string.Empty) + (Info.Protected ? " · 🔒" : string.Empty) + (Info.IsImported ? " · imported" : string.Empty);

    public string Detail => string.Create(CultureInfo.InvariantCulture, $"{Info.InterfaceName ?? "—"} · {Info.Measurements} measurements · {Info.Events} events");

    public bool IsActive => Info.State == RecordingSessionState.Recording;
}

/// <summary>
/// 6.5-m5 — Session Manager: browse, review, rename, protect, delete, export and import recorded sessions. Offline by
/// construction: it reads the archive and calls explicit maintenance actions only — no probe, no monitoring, no recording,
/// and opening it never creates the database. Every action is an explicit user command; destructive ones ask first and
/// are refused for a session still recording or protected.
/// </summary>
public sealed class SessionManagerViewModel : ObservableObject
{
    public const int PageSize = 100;
    private readonly SessionManagerServices _services;
    private CancellationTokenSource? _listing;
    private CancellationTokenSource? _loading;
    private SessionListItem? _selected;
    private SessionReviewViewModel? _review;
    private string _search = string.Empty;
    private string _stateFilter = "All";
    private string _originFilter = "All";
    private RecordingSort _sort = RecordingSort.NewestFirst;
    private bool _isLoading;
    private string? _status;
    private string _renameText = string.Empty;
    private int _total;
    private bool _csvWindowOnly = true;
    private CancellationTokenSource? _export;
    private double _exportProgress;

    public SessionManagerViewModel(SessionManagerServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        RefreshCommand = new AsyncRelayCommand(() => LoadPageAsync(reset: true));
        LoadMoreCommand = new AsyncRelayCommand(() => LoadPageAsync(reset: false), () => Sessions.Count < _total);
        RenameCommand = new AsyncRelayCommand(RenameAsync, () => _selected is { IsActive: false } && !string.IsNullOrWhiteSpace(_renameText));
        ProtectCommand = new AsyncRelayCommand(() => ProtectAsync(true), () => _selected is { IsActive: false, Info.Protected: false });
        UnprotectCommand = new AsyncRelayCommand(() => ProtectAsync(false), () => _selected is { IsActive: false, Info.Protected: true });
        DeleteCommand = new AsyncRelayCommand(DeleteAsync, () => _selected is { IsActive: false, Info.Protected: false });
        ExportSessionCommand = new AsyncRelayCommand(ExportSessionAsync, () => _selected is { IsActive: false } && _review is not null && !IsExporting);
        ExportCsvCommand = new AsyncRelayCommand(() => ExportCsvAsync(archive: false), () => _review is not null && !IsExporting);
        ExportCsvArchiveCommand = new AsyncRelayCommand(() => ExportCsvAsync(archive: true), () => _review is not null && !IsExporting);
        CancelExportCommand = new RelayCommand(() => _export?.Cancel(), () => IsExporting);
        ExportPngCommand = new RelayCommand(ExportPng, () => _review is not null);
        ImportCommand = new AsyncRelayCommand(ImportAsync);
    }

    public ObservableCollection<SessionListItem> Sessions { get; } = [];

    public IReadOnlyList<string> StateChoices { get; } = ["All", "Finalized", "Interrupted", "Recording"];

    public IReadOnlyList<string> OriginChoices { get; } = ["All", "Recorded here", "Imported"];

    public IReadOnlyList<RecordingSort> SortChoices { get; } = [RecordingSort.NewestFirst, RecordingSort.OldestFirst, RecordingSort.Name, RecordingSort.LongestFirst];

    public AsyncRelayCommand RefreshCommand { get; }

    public AsyncRelayCommand LoadMoreCommand { get; }

    public AsyncRelayCommand RenameCommand { get; }

    public AsyncRelayCommand ProtectCommand { get; }

    public AsyncRelayCommand UnprotectCommand { get; }

    public AsyncRelayCommand DeleteCommand { get; }

    public AsyncRelayCommand ExportSessionCommand { get; }

    public AsyncRelayCommand ExportCsvCommand { get; }

    /// <summary>m5.1: one ZIP with the four related CSV files (measurements, events, outages, gaps).</summary>
    public AsyncRelayCommand ExportCsvArchiveCommand { get; }

    public RelayCommand CancelExportCommand { get; }

    public bool IsExporting => _export is not null;

    /// <summary>0–1 while an export runs (by time position in the session).</summary>
    public double ExportProgress { get => _exportProgress; private set => SetProperty(ref _exportProgress, value); }

    /// <summary>Why the selected session's actions are limited (shown next to the actions and in their tooltips).</summary>
    public string? ActionsHint => _selected switch
    {
        { IsActive: true } => "Still recording: rename, protect, delete and session-file export are available once the recording is stopped. CSV and PNG export the current snapshot.",
        { Info.Protected: true } => "Protected: retention never removes it. Unprotect it to delete it.",
        _ => null,
    };

    public RelayCommand ExportPngCommand { get; }

    public AsyncRelayCommand ImportCommand { get; }

    /// <summary>Raised with the chosen path: the view renders the visible review timeline to a PNG (real data only).</summary>
    public event EventHandler<string>? PngExportRequested;

    public string Search { get => _search; set { if (SetProperty(ref _search, value ?? string.Empty)) { _ = LoadPageAsync(reset: true); } } }

    public string StateFilter { get => _stateFilter; set { if (SetProperty(ref _stateFilter, value ?? "All")) { _ = LoadPageAsync(reset: true); } } }

    public string OriginFilter { get => _originFilter; set { if (SetProperty(ref _originFilter, value ?? "All")) { _ = LoadPageAsync(reset: true); } } }

    public RecordingSort Sort { get => _sort; set { if (SetProperty(ref _sort, value)) { OnPropertyChanged(nameof(SortLabel)); _ = LoadPageAsync(reset: true); } } }

    /// <summary>m5.1: readable sort names for the list header (same order as <see cref="SortChoices"/>).</summary>
    public IReadOnlyList<string> SortLabels { get; } = ["Newest first", "Oldest first", "Name", "Longest first"];

    public string SortLabel
    {
        get => SortLabels[SortChoices.ToList().IndexOf(_sort)];
        set
        {
            var index = SortLabels.ToList().IndexOf(value);
            if (index >= 0)
            {
                Sort = SortChoices[index];
            }
        }
    }

    public bool IsLoading { get => _isLoading; private set => SetProperty(ref _isLoading, value); }

    /// <summary>Last action result or error (shown in the status line).</summary>
    public string? Status { get => _status; private set => SetProperty(ref _status, value); }

    public string EmptyText => !_services.Archive.Exists
        ? "No recordings yet. Press ● Rec on a Pulsator to record; nothing is created before."
        : Sessions.Count == 0 && !IsLoading ? "No session matches." : string.Empty;

    public string CountText => string.Create(CultureInfo.InvariantCulture, $"{Sessions.Count} of {_total} sessions");

    public string Location => _services.Archive.Location ?? string.Empty;

    public string RenameText { get => _renameText; set { if (SetProperty(ref _renameText, value ?? string.Empty)) { RenameCommand.RaiseCanExecuteChanged(); } } }

    /// <summary>CSV (single file and archive) of the visible window (true) or of the whole session (false).</summary>
    public bool CsvWindowOnly { get => _csvWindowOnly; set => SetProperty(ref _csvWindowOnly, value); }

    public SessionListItem? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                OnPropertyChanged(nameof(ActionsHint));
                RenameText = value?.Name ?? string.Empty;
                RaiseCommands();
                _ = LoadReviewAsync(value);
            }
        }
    }

    public SessionReviewViewModel? Review { get => _review; private set { if (SetProperty(ref _review, value)) { RaiseCommands(); OnPropertyChanged(nameof(HasReview)); } } }

    public bool HasReview => _review is not null;

    public Task LoadAsync() => LoadPageAsync(reset: true);

    private async Task LoadPageAsync(bool reset)
    {
        _listing?.Cancel();
        var cts = _listing = new CancellationTokenSource();
        IsLoading = true;
        try
        {
            var query = new RecordingQuery
            {
                Text = string.IsNullOrWhiteSpace(_search) ? null : _search,
                State = _stateFilter == "All" ? null : Enum.Parse<RecordingSessionState>(_stateFilter),
                Origin = _originFilter switch { "Recorded here" => RecordingOrigin.Local, "Imported" => RecordingOrigin.Imported, _ => null },
                Sort = _sort,
                Offset = reset ? 0 : Sessions.Count,
                Limit = PageSize,
            };
            var page = await _services.Archive.ListAsync(query, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            var keep = _selected?.Id;
            if (reset)
            {
                Sessions.Clear();
            }

            foreach (var info in page.Sessions)
            {
                Sessions.Add(new SessionListItem(info, _services.Zone));
            }

            _total = page.Total;
            if (reset && keep is { } id)
            {
                _selected = Sessions.FirstOrDefault(s => s.Id == id);
                OnPropertyChanged(nameof(Selected));
                RaiseCommands();
            }
        }
        catch (OperationCanceledException)
        {
            // a newer query replaced this one
        }
        catch (RecordingStorageException ex)
        {
            Status = $"The recordings could not be read: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_listing, cts))
            {
                IsLoading = false;
            }

            OnPropertyChanged(nameof(EmptyText));
            OnPropertyChanged(nameof(CountText));
            LoadMoreCommand.RaiseCanExecuteChanged();
        }
    }

    private async Task LoadReviewAsync(SessionListItem? item)
    {
        _loading?.Cancel();
        Review = null;
        if (item is null)
        {
            return;
        }

        var cts = _loading = new CancellationTokenSource();
        Status = $"Loading “{item.Name}”…";
        try
        {
            var overview = await _services.Archive.OverviewAsync(item.Id, cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            if (overview is null)
            {
                Status = "This session no longer exists.";
                return;
            }

            var archive = _services.Archive;
            var review = new SessionReviewViewModel(overview, (request, token) => archive.WindowAsync(item.Id, request, token), _services.Review, _services.Zone);
            Review = review;
            await review.InitializeAsync().ConfigureAwait(true);
            if (!cts.IsCancellationRequested)
            {
                Status = review.LoadError;
            }
        }
        catch (OperationCanceledException)
        {
            // another session was selected
        }
        catch (RecordingStorageException ex)
        {
            Status = $"The session could not be read: {ex.Message}";
        }
    }

    private async Task RenameAsync()
    {
        if (_selected is not { } item)
        {
            return;
        }

        await Apply(_services.Maintenance.RenameAsync(item.Id, _renameText)).ConfigureAwait(true);
    }

    private async Task ProtectAsync(bool isProtected)
    {
        if (_selected is { } item)
        {
            await Apply(_services.Maintenance.SetProtectedAsync(item.Id, isProtected)).ConfigureAwait(true);
        }
    }

    private async Task DeleteAsync()
    {
        if (_selected is not { } item
            || !_services.Confirm($"Delete the recording “{item.Name}” ({item.When}, {item.DurationText})?\n\nIts measurements, events and outages are removed from this computer. "
                + "Measurements shared with another session stay for that session. This cannot be undone."))
        {
            return;
        }

        if (await Apply(_services.Maintenance.DeleteAsync(item.Id)).ConfigureAwait(true))
        {
            Selected = null;
        }
    }

    private async Task<bool> Apply(Task<RecordingActionResult> action)
    {
        var result = await action.ConfigureAwait(true);
        Status = result.Message;
        if (result.Succeeded)
        {
            await LoadPageAsync(reset: true).ConfigureAwait(true);
        }

        return result.Succeeded;
    }

    private async Task ExportSessionAsync()
    {
        if (_selected is not { } item || _review is not { } review)
        {
            return;
        }

        // m5.1: the whole session is streamed from one snapshot (independent of the visible window); a session above the
        // file limits is refused before anything is written, with the reason and the complete alternative.
        var limits = _services.ImportLimits;
        var estimate = PortableSessionFile.StreamingWriter.Estimate(review.Overview.Counts);
        if (review.Overview.Counts.Measurements > limits.MaxMeasurements || estimate > limits.MaxBytes * 1.15)
        {
            Status = string.Create(CultureInfo.InvariantCulture,
                $"Export refused: this session ({review.Overview.Counts.Measurements:N0} measurements, about {estimate / (1024 * 1024)} MB) is larger than a session file can hold ({limits.MaxBytes / (1024 * 1024)} MB, {limits.MaxMeasurements:N0} measurements). Nothing was written. Use “Complete CSV archive…” to export all of it.");
            return;
        }

        var path = _services.SaveFile("Export session", FileName(item.Name) + PortableSessionFile.Extension, $"EVA Pulse session (*{PortableSessionFile.Extension})|*{PortableSessionFile.Extension}");
        if (path is null)
        {
            return;
        }

        await RunExport(path, "session file", async (stream, progress, token) =>
        {
            var scratchPath = path + ".data-" + Guid.NewGuid().ToString("N")[..8];
            await using var scratch = new FileStream(scratchPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
            using var writer = new PortableSessionFile.StreamingWriter(scratch, _services.AppName, _services.Time.GetUtcNow(), limits);
            _ = await _services.Archive.ReadAsync(item.Id, null, writer, progress, token).ConfigureAwait(false)
                ?? throw new PortableSessionException("This session no longer exists.");
            writer.Finish(stream);
        }).ConfigureAwait(true);
    }

    private async Task ImportAsync()
    {
        var path = _services.OpenFile("Import session", $"EVA Pulse session (*{PortableSessionFile.Extension})|*{PortableSessionFile.Extension}");
        if (path is null)
        {
            return;
        }

        try
        {
            var limits = _services.ImportLimits;
            var session = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return PortableSessionFile.Read(stream, limits);
            }).ConfigureAwait(true);
            var result = await _services.Maintenance.ImportAsync(session, _services.AppName).ConfigureAwait(true);
            Status = result.Message;
            if (result.Succeeded)
            {
                await LoadPageAsync(reset: true).ConfigureAwait(true);
                Selected = Sessions.FirstOrDefault(s => s.Id == result.SessionId);
            }
        }
        catch (Exception ex) when (ex is PortableSessionException or IOException or UnauthorizedAccessException)
        {
            Status = $"Import refused, nothing was added: {ex.Message}";
        }
    }

    private async Task ExportCsvAsync(bool archive)
    {
        if (_review is not { } review || _selected is not { } item)
        {
            return;
        }

        var window = _csvWindowOnly && review.Window < review.Duration;
        var name = FileName(review.Title) + (window ? " (window)" : string.Empty);
        var path = archive
            ? _services.SaveFile("Export complete CSV archive", name + ".zip", "ZIP archive of CSV files (*.zip)|*.zip")
            : _services.SaveFile("Export measurements CSV", name + ".csv", "CSV (*.csv)|*.csv");
        if (path is null)
        {
            return;
        }

        var range = window ? review.VisibleRange : null;
        await RunExport(path, archive ? "CSV archive" : "CSV", async (stream, progress, token) =>
        {
            if (archive)
            {
                using var zip = new RecordingCsvArchiveWriter(stream);
                _ = await _services.Archive.ReadAsync(item.Id, range, zip, progress, token).ConfigureAwait(false)
                    ?? throw new PortableSessionException("This session no longer exists.");
            }
            else
            {
                await using var text = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 65536, leaveOpen: true);
                _ = await _services.Archive.ReadAsync(item.Id, range, new RecordingCsvWriter(text), progress, token).ConfigureAwait(false)
                    ?? throw new PortableSessionException("This session no longer exists.");
            }
        }, window ? "visible window" : "whole session").ConfigureAwait(true);
    }

    /// <summary>Runs one export to a temporary file next to the destination, with progress and cancel; replaces the destination only when complete.</summary>
    private async Task RunExport(string path, string what, Func<Stream, IProgress<double>, CancellationToken, Task> write, string? scope = null)
    {
        var cts = _export = new CancellationTokenSource();
        ExportProgress = 0;
        RaiseExportState();
        Status = $"Exporting the {what}…";
        try
        {
            var progress = new Progress<double>(value => ExportProgress = value);
            await WriteAtomicallyAsync(path, stream => write(stream, progress, cts.Token), cts.Token).ConfigureAwait(true);
            ExportProgress = 1;
            Status = $"{char.ToUpperInvariant(what[0])}{what[1..]}{(scope is null ? string.Empty : $" ({scope})")} written: {path}. "
                + "It contains interface names, addresses and targets — share it with care.";
        }
        catch (OperationCanceledException)
        {
            Status = $"Export cancelled: nothing was written ({Path.GetFileName(path)} unchanged).";
        }
        catch (Exception ex) when (ex is PortableSessionException or IOException or UnauthorizedAccessException or RecordingStorageException or InvalidDataException)
        {
            Status = $"Export failed, nothing was written: {ex.Message}";
        }
        finally
        {
            _export = null;
            cts.Dispose();
            RaiseExportState();
        }
    }

    private void RaiseExportState()
    {
        OnPropertyChanged(nameof(IsExporting));
        CancelExportCommand.RaiseCanExecuteChanged();
        ExportSessionCommand.RaiseCanExecuteChanged();
        ExportCsvCommand.RaiseCanExecuteChanged();
        ExportCsvArchiveCommand.RaiseCanExecuteChanged();
    }

    private void ExportPng()
    {
        if (_review is not { } review)
        {
            return;
        }

        var path = _services.SaveFile("Export timeline image", FileName(review.Title) + ".png", "PNG image (*.png)|*.png");
        if (path is not null)
        {
            PngExportRequested?.Invoke(this, path);
        }
    }

    /// <summary>The view reports the PNG result.</summary>
    public void ReportStatus(string message) => Status = message;

    /// <summary>m5.1: as <see cref="WriteAtomically"/>, asynchronous and cancellable; a cancelled or failed export leaves the destination untouched.</summary>
    public static async Task WriteAtomicallyAsync(string path, Func<Stream, Task> write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await write(stream).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>Writes to a temporary file next to the destination, then replaces it: never a half-written file.</summary>
    public static void WriteAtomically(string path, Action<Stream> write)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    /// <summary>A safe file name from a session name (no path, no reserved characters).</summary>
    internal static string FileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var safe = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrEmpty(safe) ? "session" : safe.Length > 80 ? safe[..80] : safe;
    }

    private void RaiseCommands()
    {
        RenameCommand.RaiseCanExecuteChanged();
        ProtectCommand.RaiseCanExecuteChanged();
        UnprotectCommand.RaiseCanExecuteChanged();
        DeleteCommand.RaiseCanExecuteChanged();
        ExportSessionCommand.RaiseCanExecuteChanged();
        ExportCsvCommand.RaiseCanExecuteChanged();
        ExportCsvArchiveCommand.RaiseCanExecuteChanged();
        ExportPngCommand.RaiseCanExecuteChanged();
    }
}
