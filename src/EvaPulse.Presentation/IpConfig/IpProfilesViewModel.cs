using System.Collections.ObjectModel;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.IpConfig;

/// <summary>One profile in the list.</summary>
/// <param name="Profile">Profile.</param>
public sealed record IpProfileItem(IpProfile Profile)
{
    public string Name => Profile.Name;

    public string Summary => Profile.Target.Describe();

    public string Binding => Profile.AdapterId is null ? "Any adapter" : $"Only {Profile.AdapterName ?? Profile.AdapterId}";
}

/// <summary>
/// Local IPv4 / DNS profiles: create from the current configuration, rename, bind to an adapter, delete, preview
/// against the current adapter. "Load into draft" never writes: it fills the instance's editable fields; only the
/// instance's Apply (review, conflict check, confirmation, administrator prompt) changes Windows. Nothing is applied automatically.
/// </summary>
public sealed class IpProfilesViewModel : ObservableObject
{
    private readonly IpProfileBook _book;
    private readonly Func<bool> _save;
    private readonly Func<(NetworkAdapterInfo? Adapter, Ipv4Snapshot? Snapshot)> _current;
    private readonly Func<string, bool> _confirm;
    private readonly TimeProvider _time;
    private IpProfileItem? _selected;
    private string _nameDraft = string.Empty;
    private string? _message;
    private IReadOnlyList<Ipv4DiffRow> _preview = [];
    private string? _previewNote;
    private readonly Func<Ipv4Target?>? _draft;

    /// <param name="book">Profiles.</param>
    /// <param name="save">Saves the book (false: not saved, e.g. read-only file).</param>
    /// <param name="current">Monitored adapter and its configuration now.</param>
    /// <param name="confirm">Yes / no question (deletion).</param>
    /// <param name="time">Clock.</param>
    /// <param name="draft">The instance's current draft (for "Save current draft"), or null.</param>
    public IpProfilesViewModel(IpProfileBook book, Func<bool> save, Func<(NetworkAdapterInfo? Adapter, Ipv4Snapshot? Snapshot)> current,
        Func<string, bool> confirm, TimeProvider? time = null, Func<Ipv4Target?>? draft = null)
    {
        _draft = draft;
        _book = book ?? throw new ArgumentNullException(nameof(book));
        _save = save ?? throw new ArgumentNullException(nameof(save));
        _current = current ?? throw new ArgumentNullException(nameof(current));
        _confirm = confirm ?? throw new ArgumentNullException(nameof(confirm));
        _time = time ?? TimeProvider.System;
        CreateFromCurrentCommand = new RelayCommand(CreateFromCurrent, () => _current().Snapshot is not null);
        RenameCommand = new RelayCommand(Rename, () => _selected is not null);
        DeleteCommand = new RelayCommand(Delete, () => _selected is not null);
        ToggleBindingCommand = new RelayCommand(ToggleBinding, () => _selected is not null && _current().Adapter is not null);
        ApplyCommand = new RelayCommand(RequestApply, () => _selected is not null);
        SaveDraftCommand = new RelayCommand(SaveCurrentDraft, () => _draft?.Invoke() is not null);
        Reload();
    }

    public ObservableCollection<IpProfileItem> Items { get; } = [];

    public IpProfileItem? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                NameDraft = value?.Name ?? string.Empty;
                UpdatePreview();
                RenameCommand.RaiseCanExecuteChanged();
                DeleteCommand.RaiseCanExecuteChanged();
                ToggleBindingCommand.RaiseCanExecuteChanged();
                ApplyCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Name for a new profile, or the new name of the selected one.</summary>
    public string NameDraft { get => _nameDraft; set => SetProperty(ref _nameDraft, value ?? string.Empty); }

    public string? Message { get => _message; private set => SetProperty(ref _message, value); }

    /// <summary>Selected profile compared with the current adapter's configuration.</summary>
    public IReadOnlyList<Ipv4DiffRow> Preview { get => _preview; private set => SetProperty(ref _preview, value); }

    /// <summary>"Would be applied to Wi-Fi ({GUID})", or why it cannot.</summary>
    public string? PreviewNote { get => _previewNote; private set => SetProperty(ref _previewNote, value); }

    public bool IsReadOnly => !_book.CanSave;

    public RelayCommand CreateFromCurrentCommand { get; }

    public RelayCommand RenameCommand { get; }

    public RelayCommand DeleteCommand { get; }

    public RelayCommand ToggleBindingCommand { get; }

    /// <summary>"Load into draft".</summary>
    public RelayCommand ApplyCommand { get; }

    /// <summary>"Save current draft" (from the instance's editable fields).</summary>
    public RelayCommand SaveDraftCommand { get; }

    public bool CanSaveDraft => _draft is not null;

    /// <summary>The user wants a profile in the instance's draft (nothing is written to Windows).</summary>
    public event EventHandler<IpProfile>? ApplyRequested;

    private void SaveCurrentDraft()
    {
        if (_draft?.Invoke() is not { } target)
        {
            Message = "The draft is not complete (fix the fields first).";
            return;
        }

        var name = string.IsNullOrWhiteSpace(_nameDraft) ? $"Draft {Format.LocalTime(_time.GetUtcNow())}" : _nameDraft;
        Message = SaveDraft(name, target) ?? $"Draft saved as \"{name.Trim()}\" (nothing applied).";
    }

    /// <summary>Saves an editor draft as a new profile (from the editor's "Save as profile"). Returns an error or null.</summary>
    /// <param name="name">Profile name.</param>
    /// <param name="target">Draft.</param>
    public string? SaveDraft(string name, Ipv4Target target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var now = _time.GetUtcNow();
        var error = _book.Add(new IpProfile { Id = Guid.NewGuid(), Name = name ?? string.Empty, Target = target, CreatedUtc = now, ModifiedUtc = now });
        if (error is null && !Persist())
        {
            error = "The profile could not be saved to the settings file.";
        }

        Reload();
        return error;
    }

    private void CreateFromCurrent()
    {
        var (adapter, snapshot) = _current();
        if (snapshot is null)
        {
            return;
        }

        var target = Ipv4Target.FromSnapshot(snapshot) ?? Ipv4Target.StaticDraftFrom(snapshot, out _);
        var name = string.IsNullOrWhiteSpace(_nameDraft) ? $"{adapter?.Name ?? "Adapter"} {Format.LocalTime(_time.GetUtcNow())}" : _nameDraft;
        var error = SaveDraft(name, target);
        Message = error ?? $"Profile \"{name.Trim()}\" created from the current configuration of {adapter?.Name}.";
    }

    private void Rename()
    {
        if (_selected is null)
        {
            return;
        }

        var error = _book.Update(_selected.Profile with { Name = _nameDraft, ModifiedUtc = _time.GetUtcNow() });
        Message = error ?? (Persist() ? "Renamed." : "Renamed for this session (the settings file could not be saved).");
        Reload(_selected.Profile.Id);
    }

    private void Delete()
    {
        if (_selected is null || !_confirm($"Delete the profile \"{_selected.Name}\"? This does not change any adapter."))
        {
            return;
        }

        _book.Remove(_selected.Profile.Id);
        Message = Persist() ? "Profile deleted." : "Deleted for this session (the settings file could not be saved).";
        Reload();
    }

    private void ToggleBinding()
    {
        var adapter = _current().Adapter;
        if (_selected is null || adapter is null)
        {
            return;
        }

        var profile = _selected.Profile;
        var updated = profile.AdapterId is null
            ? profile with { AdapterId = adapter.Id, AdapterName = adapter.Name, ModifiedUtc = _time.GetUtcNow() }
            : profile with { AdapterId = null, AdapterName = null, ModifiedUtc = _time.GetUtcNow() };
        Message = _book.Update(updated) ?? (updated.AdapterId is null ? "The profile can now be applied to any adapter." : $"The profile is now limited to {adapter.Name}.");
        Persist();
        Reload(profile.Id);
    }

    private void RequestApply()
    {
        if (_selected is not null)
        {
            ApplyRequested?.Invoke(this, _selected.Profile);
        }
    }

    private void UpdatePreview()
    {
        var (adapter, snapshot) = _current();
        if (_selected is null || adapter is null || snapshot is null)
        {
            Preview = [];
            PreviewNote = _selected is null ? null : "Select a connected adapter first.";
            return;
        }

        Preview = Ipv4Diff.Compute(snapshot, _selected.Profile.Target);
        PreviewNote = _selected.Profile.AdapterId is { } bound && !string.Equals(bound, adapter.Id, StringComparison.OrdinalIgnoreCase)
            ? $"This profile is limited to {_selected.Profile.AdapterName ?? bound}; the monitored adapter is {adapter.Name}. It cannot be applied here."
            : $"Would be applied to: {adapter.Name} — {adapter.Description} ({adapter.Id}). You will review it before anything is written.";
    }

    /// <summary>True when the selected profile may be applied to the monitored adapter (binding respected).</summary>
    public static bool CanApplyTo(IpProfile profile, NetworkAdapterInfo adapter)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(adapter);
        return profile.AdapterId is null || string.Equals(profile.AdapterId, adapter.Id, StringComparison.OrdinalIgnoreCase);
    }

    private bool Persist() => _book.CanSave && _save();

    private void Reload(Guid? select = null)
    {
        var keep = select ?? _selected?.Profile.Id;
        Items.Clear();
        foreach (var profile in _book.Profiles.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            Items.Add(new IpProfileItem(profile));
        }

        Selected = Items.FirstOrDefault(i => i.Profile.Id == keep);
        OnPropertyChanged(nameof(IsReadOnly));
        CreateFromCurrentCommand?.RaiseCanExecuteChanged();
    }
}
