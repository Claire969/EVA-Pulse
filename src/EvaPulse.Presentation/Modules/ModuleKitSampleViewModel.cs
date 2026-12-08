using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.Interfaces;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Modules;

/// <summary>
/// 6.5-r4 — the built-in Module Kit example: a small "interface note" module. It shows what a new trusted module needs
/// and nothing more — a descriptor with a factory (<see cref="Descriptor"/>), an identity, its own interface selection
/// on the shared context, its own settings (<see cref="IModuleState"/>), the UI tick (<see cref="IModuleTick"/>) and
/// one view template; docking, windows, the header and persistence of its placement come from the shared shell.
/// It reads interface names only and never sends anything.
/// </summary>
public sealed class ModuleKitSampleViewModel : HostedModule, IModuleState, IModuleTick, IDisposable
{
    public const string ModuleTypeId = "moduleKitSample";

    private readonly InterfaceSelection _interfaces;
    private readonly ModuleServices _services;
    private readonly TimeSpan _openedAt;
    private DockZone _zone = DockZone.Right;
    private string _note = string.Empty;
    private string _openFor = "0 s";
    private bool _disposed;

    /// <summary>The descriptor that registers this type (used by the application's registry).</summary>
    public static ModuleDescriptor Descriptor { get; } = new()
    {
        TypeId = ModuleTypeId,
        DisplayName = "Module Kit sample",
        IconKey = "Generic",
        Instancing = ModuleInstancing.Multiple,
        Capabilities = ModuleCapabilities.Dock | ModuleCapabilities.InterfaceSelection,
        Summary = "Example module: a note about an interface of your choice (reads interface names only, sends nothing).",
        Factory = creation => new ModuleKitSampleViewModel(creation),
    };

    public ModuleKitSampleViewModel(ModuleCreation creation)
    {
        ArgumentNullException.ThrowIfNull(creation);
        _services = creation.Services;
        Id = creation.InstanceId;
        InstanceId = creation.Instance;
        _openedAt = _services.Clock.Elapsed;
        var adapterId = creation.State?["adapterId"] is JsonValue a && a.TryGetValue(out string? saved) ? saved : null;
        _note = creation.State?["note"] is JsonValue n && n.TryGetValue(out string? text) ? text : string.Empty;
        _interfaces = _services.Interfaces.CreateSelection(adapterId);
        Apply(_interfaces.ReadNow()); // passive OS read (opening)
        RefreshAdaptersCommand = new RelayCommand(() => Apply(_interfaces.Refresh()));
    }

    /// <summary>Manual refresh of the interface list (bounded, passive; the selection is kept).</summary>
    public RelayCommand RefreshAdaptersCommand { get; }

    public Guid InstanceId { get; }

    public override string Id { get; }

    public override string TypeId => ModuleTypeId;

    public override string Title => _interfaces.Adapter is { } a ? $"Sample — {a.Name}" : "Module Kit sample";

    public override DockZone Zone
    {
        get => _zone;
        set => _zone = value;
    }

    protected override WidgetMetrics DeclaredMetrics => new(240, 140, 300, 180);

    /// <summary>Interfaces offered (this instance's own selection; never the Classic or another module's choice).</summary>
    public ObservableCollection<NetworkAdapterInfo> AdapterChoices { get; } = [];

    public string? AdapterId
    {
        get => _interfaces.AdapterId;
        set
        {
            if (value is null || string.Equals(value, _interfaces.AdapterId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _interfaces.Select(value);
            OnPropertyChanged();
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(AdapterText));
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string AdapterText => _interfaces.Adapter is { } a
        ? $"{a.Name} · {(a.IsUp ? "up" : "down")}{(_interfaces.IsPresent ? string.Empty : " (not present now)")}"
        : "Choose an interface";

    /// <summary>The note (this instance's own setting).</summary>
    public string Note
    {
        get => _note;
        set
        {
            if (SetProperty(ref _note, value ?? string.Empty))
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>How long this instance has been open ("2 min 5 s").</summary>
    public string OpenFor { get => _openFor; private set => SetProperty(ref _openFor, value); }

    public event EventHandler? StateChanged;

    public JsonObject SaveState() => new() { ["adapterId"] = _interfaces.AdapterId, ["note"] = _note };

    public void Tick()
    {
        if (_disposed)
        {
            return;
        }

        if (_interfaces.Poll() is { } adapters)
        {
            Apply(adapters);
        }

        var open = _services.Clock.Elapsed - _openedAt;
        OpenFor = open.TotalMinutes >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)open.TotalMinutes} min {open.Seconds} s")
            : string.Create(CultureInfo.InvariantCulture, $"{open.Seconds} s");
    }

    private void Apply(IReadOnlyList<NetworkAdapterInfo> adapters)
    {
        if (!AdapterChoices.SequenceEqual(adapters))
        {
            AdapterChoices.Clear();
            foreach (var adapter in adapters)
            {
                AdapterChoices.Add(adapter);
            }

            OnPropertyChanged(nameof(AdapterId)); // the selector shows the selection again after its list changed
        }

        OnPropertyChanged(nameof(AdapterText));
        OnPropertyChanged(nameof(Title));
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _interfaces.Dispose();
        }
    }
}
