using System.Text.Json.Nodes;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Events;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.Interfaces;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Modules;

/// <summary>How many instances of a module type can be open.</summary>
public enum ModuleInstancing
{
    /// <summary>One instance (Access Point, Probe Launcher).</summary>
    Single,

    /// <summary>Several independent instances (IP Configuration, Pulsator).</summary>
    Multiple,
}

/// <summary>What a module type offers to the shell (capabilities, not permissions: modules are trusted in-process code).</summary>
[Flags]
public enum ModuleCapabilities
{
    None = 0,

    /// <summary>Can be docked in a Workspace zone (otherwise it is always a detached window).</summary>
    Dock = 1,

    /// <summary>Owns an explicit interface selection on the shared interface context.</summary>
    InterfaceSelection = 2,

    /// <summary>Consumes Pulse Core leases through the shared probe consumer.</summary>
    PulseConsumer = 4,

    /// <summary>Closed at every launch (its placement is kept for the next explicit opening).</summary>
    ClosedAtLaunch = 8,
}

/// <summary>
/// 6.5-r3 — description of a module type: stable type id (distinct from instance ids), name and icon for tiles, instancing
/// policy, capabilities and the version of the state it saves. Descriptors are data; the shell uses them instead of
/// type-specific code.
/// </summary>
public sealed record ModuleDescriptor
{
    /// <summary>Stable type id ("accessPoint", "pulsator"…): lower camel case letters and digits. Never reused.</summary>
    public required string TypeId { get; init; }

    /// <summary>Name shown on tiles and menus.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Icon key (vector icon resource name, without the "Icon." prefix).</summary>
    public string IconKey { get; init; } = "Generic";

    public ModuleInstancing Instancing { get; init; } = ModuleInstancing.Single;

    public ModuleCapabilities Capabilities { get; init; } = ModuleCapabilities.Dock;

    /// <summary>Version of the module's own saved state (see <see cref="ModuleStateVersion"/>).</summary>
    public int StateVersion { get; init; } = ModuleStateVersion.Current;

    /// <summary>Zone used when the module is docked for the first time (or its zone no longer exists).</summary>
    public DockZone DefaultZone { get; init; } = DockZone.Right;

    /// <summary>Presentation of a first opening (r4): its own window by default, or docked in <see cref="DefaultZone"/>.</summary>
    public ModuleWindowState DefaultWindow { get; init; } = ModuleWindowState.Window;

    /// <summary>One line for tooltips and documentation (what the module does).</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>Listed in the Pulse Dock instrument list (Access Point, IP Configuration).</summary>
    public bool InLauncherCatalogue { get; init; }

    /// <summary>
    /// 6.5-r4: creates an instance for the generic module path (opening and restoring through
    /// <see cref="ModuleCoordinator"/>). Null: the module is created by its own typed owner (built-in modules with
    /// domain configuration of their own). The factory constructs only: it must not send, subscribe or activate.
    /// </summary>
    public Func<ModuleCreation, HostedModule>? Factory { get; init; }

    /// <summary>Prefix of multi-instance ids ("type:guid"); IP Configuration keeps its saved "ip:" prefix.</summary>
    public string? InstancePrefix { get; init; }

    public bool CanDock => Capabilities.HasFlag(ModuleCapabilities.Dock);

    public bool IsSingle => Instancing == ModuleInstancing.Single;

    /// <summary>The instance id of a module of this type: the type id for a single module, "type:guid" otherwise.</summary>
    /// <param name="instance">Instance GUID (ignored for a single module).</param>
    public string InstanceId(Guid instance) => IsSingle ? TypeId : (InstancePrefix ?? TypeId) + ":" + instance.ToString("N");
}

/// <summary>
/// 6.5-r4 — the narrow shared services a module created through the registry may use. Deliberately small: add a member
/// only when a real module needs it. Modules are trusted in-process code; this is a convention, not a sandbox.
/// </summary>
public sealed record ModuleServices
{
    /// <summary>Shared passive interface context (each instance takes its own selection; dispose it on close).</summary>
    public required InterfaceContext Interfaces { get; init; }

    /// <summary>Monotonic clock (UI tick time).</summary>
    public required IMonotonicClock Clock { get; init; }

    /// <summary>Event log of the application.</summary>
    public Action<Severity, EventCategory, string> Log { get; init; } = (_, _, _) => { };

    /// <summary>Asks the user (true: confirmed).</summary>
    public Func<string, bool> Confirm { get; init; } = _ => false;

    /// <summary>r5.3: the application's theme service (the Theme Gallery uses it; any module may read the active theme).</summary>
    public EvaPulse.Presentation.Themes.ThemeService? Themes { get; init; }

    /// <summary>r5.3: user-chosen theme files (import / export dialogs).</summary>
    public EvaPulse.Presentation.Themes.IThemeFiles? ThemeFiles { get; init; }
}

/// <summary>What a factory receives: the instance identity, shared services and the module's own saved state (or null).</summary>
/// <param name="Descriptor">Module type.</param>
/// <param name="Instance">Instance GUID (ignored by single modules, whose id is the type id).</param>
/// <param name="Services">Shared services.</param>
/// <param name="State">The instance's own saved state (see <see cref="IModuleState"/>), or null for a new instance.</param>
public sealed record ModuleCreation(ModuleDescriptor Descriptor, Guid Instance, ModuleServices Services, JsonObject? State)
{
    /// <summary>The instance id the module must report as <see cref="HostedModule.Id"/>.</summary>
    public string InstanceId => Descriptor.InstanceId(Instance);
}

/// <summary>
/// 6.5-r4 — optional: a module with settings of its own (not its placement) saves them as a small JSON object. The
/// coordinator stores it per instance, stamped with the descriptor's state version, and gives it back to the factory.
/// </summary>
public interface IModuleState
{
    /// <summary>The instance's own settings (never its window state: the Workspace keeps that).</summary>
    JsonObject SaveState();

    /// <summary>The settings changed: the coordinator saves them.</summary>
    event EventHandler? StateChanged;
}

/// <summary>
/// 6.5-r3 — the registry of module types known to this build. Registration happens once, at composition (no plug-in
/// loading, no reflection scanning, no DLL discovery). A saved placement whose type is not registered is kept untouched
/// and written back as it was; it is never hosted.
/// </summary>
public sealed class ModuleRegistry
{
    private readonly List<ModuleDescriptor> _descriptors = [];

    /// <summary>Registered types in registration order (tile and stack order).</summary>
    public IReadOnlyList<ModuleDescriptor> Descriptors => _descriptors;

    /// <summary>Registers a type. A duplicate or malformed type id is a programming error.</summary>
    /// <param name="descriptor">Descriptor.</param>
    /// <exception cref="ArgumentException">Invalid or duplicate type id, or an empty name.</exception>
    public ModuleDescriptor Register(ModuleDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!IsValidTypeId(descriptor.TypeId))
        {
            throw new ArgumentException($"Invalid module type id '{descriptor.TypeId}' (lower camel case letters and digits, 2–40 characters).", nameof(descriptor));
        }

        if (string.IsNullOrWhiteSpace(descriptor.DisplayName))
        {
            throw new ArgumentException($"Module type '{descriptor.TypeId}' needs a display name.", nameof(descriptor));
        }

        if (IsRegistered(descriptor.TypeId))
        {
            throw new ArgumentException($"Module type '{descriptor.TypeId}' is already registered.", nameof(descriptor));
        }

        _descriptors.Add(descriptor);
        return descriptor;
    }

    /// <summary>True when the type is known to this build.</summary>
    /// <param name="typeId">Type id.</param>
    public bool IsRegistered(string? typeId) => typeId is not null && _descriptors.Any(d => d.TypeId == typeId);

    /// <summary>The descriptor of a type, or null when unknown.</summary>
    /// <param name="typeId">Type id.</param>
    public ModuleDescriptor? Find(string? typeId) => _descriptors.FirstOrDefault(d => d.TypeId == typeId);

    /// <summary>The descriptor of a type.</summary>
    /// <param name="typeId">Type id.</param>
    /// <exception cref="KeyNotFoundException">Unknown type.</exception>
    public ModuleDescriptor Get(string typeId) => Find(typeId) ?? throw new KeyNotFoundException($"Module type '{typeId}' is not registered.");

    /// <summary>Lower camel case letters and digits, starting with a letter, 2–40 characters.</summary>
    /// <param name="typeId">Candidate.</param>
    public static bool IsValidTypeId(string? typeId) =>
        typeId is { Length: >= 2 and <= 40 } && char.IsAsciiLetterLower(typeId[0]) && typeId.All(char.IsAsciiLetterOrDigit);
}
