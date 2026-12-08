using System.Collections.ObjectModel;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.Workspace;

/// <summary>One entry of the Access Point's Wi-Fi source selector: Auto (null id) or one Wi-Fi adapter.</summary>
/// <param name="AdapterId">Adapter id; null for Auto.</param>
/// <param name="Label">Text shown in the selector.</param>
public sealed record WifiSourceChoice(string? AdapterId, string Label);

/// <summary>
/// r5.2.1 — The Access Point's own Wi-Fi source. It no longer follows the Classic monitored adapter (which may be wired):
/// <b>Auto</b> (default) prefers a Wi-Fi adapter with an active link (associated), else the one already followed, else
/// any present Wi-Fi adapter; an <b>explicit</b> adapter is followed alone and never replaced by another (shown as not
/// present while it is missing). A change of source is not an AP roam: tracking starts again.
/// </summary>
public sealed partial class AccessPointModuleViewModel
{
    private string? _sourceAdapterId;
    private NetworkAdapterInfo? _source;
    private IReadOnlyList<NetworkAdapterInfo> _adapters = [];
    private string _sourceText = "No Wi-Fi adapter";
    private bool _suppressSourceChoice;

    /// <summary>Selector entries: Auto, then every present Wi-Fi adapter (an explicit, missing one is kept and marked).</summary>
    public ObservableCollection<WifiSourceChoice> SourceChoices { get; } = [new(null, "Auto (associated Wi-Fi)")];

    /// <summary>The chosen source: null = Auto. Saved with the workspace; changing it never touches monitoring probes.</summary>
    public string? SourceAdapterId
    {
        get => _sourceAdapterId;
        set
        {
            if (_suppressSourceChoice || string.Equals(_sourceAdapterId, value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _sourceAdapterId = value;
            OnPropertyChanged();
            Rebind();
            OptionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The adapter actually read now (null: none available).</summary>
    public NetworkAdapterInfo? Source => _source;

    /// <summary>Id of the adapter actually read now.</summary>
    public string? SourceId => _source?.Id;

    /// <summary>Selected and actual source in words ("Auto → Wi-Fi", "Wi-Fi 2 — not present", …).</summary>
    public string SourceText { get => _sourceText; private set => SetProperty(ref _sourceText, value); }

    /// <summary>The selector's ↻: a bounded passive re-read of the adapter list (never changes the choice).</summary>
    public RelayCommand RefreshSourcesCommand => _refreshSources ??= new RelayCommand(() => RefreshSourcesRequested?.Invoke(this, EventArgs.Empty));

    private RelayCommand? _refreshSources;

    /// <summary>The user asked for a fresh adapter list.</summary>
    public event EventHandler? RefreshSourcesRequested;

    /// <summary>The actual source changed (another adapter, or none): readers rebind to <see cref="SourceId"/>.</summary>
    public event EventHandler? SourceChanged;

    /// <summary>Applies a passive adapter read (shared interface context): choices and the actual source follow it.</summary>
    public void ApplyAdapters(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        _adapters = adapters;
        var wanted = new List<WifiSourceChoice> { new(null, "Auto (associated Wi-Fi)") };
        foreach (var adapter in adapters.Where(a => a.Kind == AdapterKind.WiFi).OrderByDescending(a => a.IsUp))
        {
            wanted.Add(new(adapter.Id, adapter.IsUp ? adapter.Name : adapter.Name + " — no link"));
        }

        if (_sourceAdapterId is { } chosen && wanted.All(c => !string.Equals(c.AdapterId, chosen, StringComparison.OrdinalIgnoreCase)))
        {
            wanted.Add(new(chosen, (_source?.Name ?? _lastExplicitName ?? "Selected adapter") + " — not present"));
        }

        if (!SourceChoices.SequenceEqual(wanted))
        {
            _suppressSourceChoice = true; // a ComboBox losing its item must not reset the user's choice
            try
            {
                SourceChoices.Clear();
                foreach (var choice in wanted)
                {
                    SourceChoices.Add(choice);
                }
            }
            finally
            {
                _suppressSourceChoice = false;
            }

            OnPropertyChanged(nameof(SourceAdapterId));
        }

        Rebind();
    }

    private string? _lastExplicitName;

    /// <summary>
    /// Pure source rule. Explicit: that adapter when present, else none (never another one). Auto: a Wi-Fi adapter with
    /// link (the current one first, for stability), else the current one if still present, else the first present one.
    /// </summary>
    public static NetworkAdapterInfo? ResolveSource(IReadOnlyList<NetworkAdapterInfo> adapters, string? chosenId, string? currentId)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        if (chosenId is not null)
        {
            return adapters.FirstOrDefault(a => string.Equals(a.Id, chosenId, StringComparison.OrdinalIgnoreCase));
        }

        var wifi = adapters.Where(a => a.Kind == AdapterKind.WiFi).ToList();
        var current = wifi.FirstOrDefault(a => string.Equals(a.Id, currentId, StringComparison.OrdinalIgnoreCase));
        return current is { IsUp: true } ? current
            : wifi.FirstOrDefault(a => a.IsUp) ?? current ?? wifi.FirstOrDefault();
    }

    /// <summary>Status shown while there is no adapter to read.</summary>
    private string NoSourceStatus => _sourceAdapterId is null ? "No Wi-Fi adapter is present." : "The selected Wi-Fi adapter is not present.";

    private void Rebind()
    {
        var next = ResolveSource(_adapters, _sourceAdapterId, _source?.Id);
        if (_sourceAdapterId is not null && next is not null)
        {
            _lastExplicitName = next.Name;
        }

        var changed = !string.Equals(next?.Id, _source?.Id, StringComparison.OrdinalIgnoreCase);
        _source = next;
        SourceText = (_sourceAdapterId, next) switch
        {
            (null, null) => "Auto — no Wi-Fi adapter",
            (null, { } auto) => $"Auto → {auto.Name}{(auto.IsUp ? string.Empty : " (no link)")}",
            (_, null) => $"{_lastExplicitName ?? "Selected adapter"} — not present",
            (_, { } chosen) => chosen.IsUp ? chosen.Name : $"{chosen.Name} (no link)",
        };

        if (!changed)
        {
            return;
        }

        OnPropertyChanged(nameof(Source));
        OnPropertyChanged(nameof(SourceId));
        ResetTracking(); // another source: not a roam; nothing from the previous adapter is shown as current
        if (next is null)
        {
            ShowNothing(NoSourceStatus);
        }

        SourceChanged?.Invoke(this, EventArgs.Empty);
    }
}
