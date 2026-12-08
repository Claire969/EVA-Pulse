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

    /// <summary>Prefix of multi-instance ids ("type:guid"); IP Configuration keeps its saved "ip:" prefix.</summary>
    public string? InstancePrefix { get; init; }

    public bool CanDock => Capabilities.HasFlag(ModuleCapabilities.Dock);

    public bool IsSingle => Instancing == ModuleInstancing.Single;

    /// <summary>The instance id of a module of this type: the type id for a single module, "type:guid" otherwise.</summary>
    /// <param name="instance">Instance GUID (ignored for a single module).</param>
    public string InstanceId(Guid instance) => IsSingle ? TypeId : (InstancePrefix ?? TypeId) + ":" + instance.ToString("N");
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
