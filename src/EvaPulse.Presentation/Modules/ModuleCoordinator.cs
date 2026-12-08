using System.Text.Json.Nodes;
using EvaPulse.Core.Events;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Modules;

/// <summary>A module that wants the application UI tick (about 10 Hz) while it is open. Never used to send anything.</summary>
public interface IModuleTick
{
    void Tick();
}

/// <summary>A catalogue line for menus: the descriptor and the command that opens it (parameter: <see cref="TypeId"/>).</summary>
public sealed record ModuleCatalogueEntry(ModuleDescriptor Descriptor, RelayCommand<string> OpenCommand)
{
    public string TypeId => Descriptor.TypeId;

    public string DisplayName => Descriptor.DisplayName;

    public string Summary => Descriptor.Summary;
}

/// <summary>
/// 6.5-r4 — persistence coordinator of module-owned settings sections (Pulsator entries, Probe Launcher memory,
/// generic module state). It reads and writes sections through the settings service and protects state written by a
/// newer build: a backup copy of the settings file is written once before the first rewrite, and if that copy fails
/// the module sections are not written for the rest of the session (6.5-r2 rule, now in one place).
/// </summary>
public sealed class ModuleStateStore
{
    private readonly Func<string, JsonNode?> _read;
    private readonly Func<string, JsonNode, bool> _save;
    private readonly Func<string, string?> _backup;
    private readonly Action<Severity, EventCategory, string> _log;
    private bool _newer;
    private bool _backedUp;
    private bool _blocked;

    /// <param name="read">Reads a settings section (copy).</param>
    /// <param name="save">Saves a settings section.</param>
    /// <param name="backup">Writes a backup copy of the settings file with a label (may throw an I/O exception).</param>
    /// <param name="log">Event log.</param>
    public ModuleStateStore(Func<string, JsonNode?> read, Func<string, JsonNode, bool> save, Func<string, string?> backup, Action<Severity, EventCategory, string> log)
    {
        _read = read ?? throw new ArgumentNullException(nameof(read));
        _save = save ?? throw new ArgumentNullException(nameof(save));
        _backup = backup ?? throw new ArgumentNullException(nameof(backup));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>Reads a section.</summary>
    /// <param name="section">Section name.</param>
    public JsonNode? Read(string section) => _read(section);

    /// <summary>True when one of the sections holds module state from a newer build (checked at start-up).</summary>
    public bool HasNewerState => _newer;

    /// <summary>
    /// Start-up check of module sections: an object, an array of objects, or an object of objects (per-instance state).
    /// </summary>
    /// <param name="sections">Sections as read.</param>
    public void CheckVersions(params JsonNode?[] sections)
    {
        ArgumentNullException.ThrowIfNull(sections);
        static IEnumerable<JsonObject> Nodes(JsonNode? node) => node switch
        {
            JsonArray list => list.OfType<JsonObject>(),
            JsonObject o when o.ContainsKey(ModuleStateVersion.Key) => [o],
            JsonObject map => map.Select(p => p.Value).OfType<JsonObject>(),
            _ => [],
        };

        _newer = sections.SelectMany(Nodes).Any(ModuleStateVersion.IsNewer);
        if (_newer)
        {
            _log(Severity.Warning, EventCategory.Settings,
                "Module windows: some saved module state comes from a newer EVA Pulse version; a backup copy of the settings is kept before it is rewritten.");
        }
    }

    /// <summary>True when module sections may be written now (backup taken first when needed).</summary>
    public bool CanWrite()
    {
        if (!_newer || _backedUp)
        {
            return true;
        }

        if (_blocked)
        {
            return false;
        }

        try
        {
            _backup("before-6.5-r2-module-state");
            _backedUp = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _blocked = true;
            _log(Severity.Warning, EventCategory.Settings,
                $"Module windows: the backup copy could not be written ({ex.Message}); module state from the newer version is left untouched this session.");
            return false;
        }
    }

    /// <summary>Saves a module section when allowed (see <see cref="CanWrite"/>).</summary>
    /// <param name="section">Section name.</param>
    /// <param name="node">Content.</param>
    public bool Save(string section, JsonNode node) => CanWrite() && _save(section, node);
}

/// <summary>
/// 6.5-r4 — module and window orchestration of the generic path: opens, restores, shows and closes modules whose type
/// has a registry factory, hosts them through the Workspace (placement, dock / detach, windows) and keeps their own
/// settings in the "moduleState" section. Nothing here is specific to a module type. Restoring constructs and places
/// only: it never activates a window or starts anything a module would send.
/// </summary>
public sealed class ModuleCoordinator
{
    /// <summary>Settings section of generic module state: { "&lt;instance id&gt;": { …, "stateVersion": n } }.</summary>
    public const string StateSection = "moduleState";

    private readonly ModuleRegistry _registry;
    private readonly WorkspaceViewModel _workspace;
    private readonly ModuleServices _services;
    private readonly ModuleStateStore _store;
    private readonly Func<bool> _isCompact;
    private readonly Action<HostedModule> _activate;
    private readonly Action<HostedModule> _wire;
    private readonly Action _changed;
    private readonly List<HostedModule> _open = [];
    private JsonObject _state;

    /// <param name="registry">Module types.</param>
    /// <param name="workspace">Hosting (placements, zones, windows).</param>
    /// <param name="services">Shared services handed to factories.</param>
    /// <param name="store">Module settings sections.</param>
    /// <param name="isCompact">Current shell mode.</param>
    /// <param name="activate">Shows a module where its placement says (application rule).</param>
    /// <param name="wire">Application wiring of a new module (Dock shows the Workspace, Launcher refresh).</param>
    /// <param name="changed">Open modules changed (window host, Launcher, tray).</param>
    public ModuleCoordinator(ModuleRegistry registry, WorkspaceViewModel workspace, ModuleServices services, ModuleStateStore store,
        Func<bool> isCompact, Action<HostedModule> activate, Action<HostedModule> wire, Action changed)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _isCompact = isCompact ?? throw new ArgumentNullException(nameof(isCompact));
        _activate = activate ?? throw new ArgumentNullException(nameof(activate));
        _wire = wire ?? throw new ArgumentNullException(nameof(wire));
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
        _state = store.Read(StateSection) as JsonObject ?? new JsonObject();
        OpenCommand = new RelayCommand<string>(typeId => Open(typeId!), typeId => _registry.Find(typeId)?.Factory is not null);
    }

    /// <summary>Module types that open through this path (descriptor with a factory), in registry order, for menus.</summary>
    public IReadOnlyList<ModuleCatalogueEntry> Catalogue =>
        _registry.Descriptors.Where(d => d.Factory is not null).Select(d => new ModuleCatalogueEntry(d, OpenCommand)).ToList();

    /// <summary>Opens (or shows) a module of a type: parameter = type id.</summary>
    public RelayCommand<string> OpenCommand { get; }

    /// <summary>Modules open through this path.</summary>
    public IReadOnlyList<HostedModule> OpenModules => _open;

    /// <summary>
    /// Start-up: re-creates the open modules of the generic path where they were (stopped: factories construct only).
    /// A placement whose type is unknown, has no factory, is closed at launch or cannot be created is left untouched.
    /// </summary>
    public void RestoreAtLaunch()
    {
        foreach (var placement in _workspace.Layout.HostedModules.Where(p => p.Open).ToList())
        {
            if (_registry.Find(placement.TypeId) is not { Factory: not null } descriptor || _open.Any(m => m.Id == placement.InstanceId))
            {
                continue;
            }

            if (descriptor.Capabilities.HasFlag(ModuleCapabilities.ClosedAtLaunch))
            {
                _workspace.CloseHosted(placement.InstanceId, forget: false);
                continue;
            }

            if (InstanceOf(descriptor, placement.InstanceId) is not { } instance)
            {
                _services.Log(Severity.Warning, EventCategory.Settings, $"Modules: the saved placement '{placement.InstanceId}' has no valid instance id; it is kept unchanged.");
                continue;
            }

            Create(descriptor, instance, placement, save: false);
        }
    }

    /// <summary>
    /// Opens a module of a type: a single module that is already open is shown; otherwise a new instance (a single module
    /// reuses its kept placement and settings) is created and shown where its placement says.
    /// </summary>
    /// <param name="typeId">Type id.</param>
    /// <returns>The module shown.</returns>
    public HostedModule Open(string typeId)
    {
        var descriptor = _registry.Get(typeId);
        if (descriptor.Factory is null)
        {
            throw new InvalidOperationException($"Module type '{typeId}' is created by its own owner, not through the registry.");
        }

        if (descriptor.IsSingle && _open.FirstOrDefault(m => m.TypeId == typeId) is { } existing)
        {
            _activate(existing);
            return existing;
        }

        var instance = descriptor.IsSingle ? Guid.Empty : Guid.NewGuid();
        var id = descriptor.InstanceId(instance);
        var placement = _workspace.HostedPlacement(id) is { } kept
            ? kept with { Window = kept.Window.Reopened() }
            : new HostedModuleLayout(typeId, id, descriptor.DefaultZone, true, descriptor.DefaultWindow);
        var module = Create(descriptor, instance, placement, save: true);
        _activate(module);
        return module;
    }

    /// <summary>Shell mode for every module of this path.</summary>
    /// <param name="compact">Collapsed shell.</param>
    public void SetMode(bool compact)
    {
        foreach (var module in _open)
        {
            module.SetMode(compact);
        }
    }

    /// <summary>UI tick for modules that asked for it.</summary>
    public void Tick()
    {
        foreach (var module in _open.OfType<IModuleTick>().ToList())
        {
            module.Tick();
        }
    }

    private HostedModule Create(ModuleDescriptor descriptor, Guid instance, HostedModuleLayout placement, bool save)
    {
        var id = descriptor.InstanceId(instance);
        var state = _state[id] as JsonObject;
        var module = descriptor.Factory!(new ModuleCreation(descriptor, instance, _services, state?.DeepClone() as JsonObject));
        if (module.Id != id || module.TypeId != descriptor.TypeId)
        {
            (module as IDisposable)?.Dispose();
            throw new InvalidOperationException($"The factory of '{descriptor.TypeId}' returned '{module.TypeId}' / '{module.Id}' instead of '{id}'.");
        }

        module.ApplyWindowState(placement.Window);
        module.Zone = placement.Zone;
        module.SetMode(_isCompact());
        module.HideRequested += (_, _) => Close(module);
        if (module is IModuleState stateful)
        {
            stateful.StateChanged += (_, _) => SaveState(module);
        }

        _wire(module);
        _open.Add(module);
        _workspace.OpenHosted(module, placement with { Open = true }, save);
        _changed();
        return module;
    }

    private void Close(HostedModule module)
    {
        if (!_open.Remove(module))
        {
            return;
        }

        var descriptor = _registry.Get(module.TypeId);
        SaveState(module);
        if (!descriptor.IsSingle && _state.Remove(module.Id))
        {
            _store.Save(StateSection, _state.DeepClone()); // a closed multiple instance is forgotten with its settings
        }

        _workspace.CloseHosted(module.Id, forget: !descriptor.IsSingle);
        (module as IDisposable)?.Dispose();
        _changed();
    }

    private void SaveState(HostedModule module)
    {
        if (module is not IModuleState stateful || !_open.Contains(module))
        {
            return;
        }

        var node = ModuleStateVersion.Stamp(stateful.SaveState());
        node[ModuleStateVersion.Key] = _registry.Get(module.TypeId).StateVersion;
        _state[module.Id] = node;
        _store.Save(StateSection, _state.DeepClone());
    }

    /// <summary>Instance GUID of a saved instance id (Guid.Empty for a single module), or null when malformed.</summary>
    private static Guid? InstanceOf(ModuleDescriptor descriptor, string instanceId)
    {
        if (descriptor.IsSingle)
        {
            return instanceId == descriptor.TypeId ? Guid.Empty : null;
        }

        var prefix = (descriptor.InstancePrefix ?? descriptor.TypeId) + ":";
        return instanceId.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(instanceId[prefix.Length..], "N", out var guid) ? guid : null;
    }
}
