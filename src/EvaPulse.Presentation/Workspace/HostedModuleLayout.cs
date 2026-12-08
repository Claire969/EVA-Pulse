using System.Collections;
using System.Text.Json.Nodes;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// 6.5-r3 — the saved placement of one module instance in the common form: type, instance identity, Workspace zone,
/// open state and window state. Access Point and IP placements keep their format-2 storage (see
/// <see cref="WorkspaceLayout.Placements"/>); every other module type is stored in this form, in the same "modules"
/// array of the "workspace" section, with its type id as "id".
/// </summary>
/// <param name="TypeId">Module type id.</param>
/// <param name="InstanceId">Instance id (the type id for a single module, "type:guid" otherwise).</param>
/// <param name="Zone">Workspace zone (kept while the module is in a window, hidden or closed).</param>
/// <param name="Open">Open (shown, minimised or hidden) — false: closed, placement kept for the next explicit opening.</param>
/// <param name="Window">Window state (common contract).</param>
public sealed record HostedModuleLayout(string TypeId, string InstanceId, DockZone Zone, bool Open, ModuleWindowState Window)
{
    /// <summary>
    /// Keys of the saved entry that this build does not manage (written by a newer version), as compact JSON; written back
    /// unchanged. Null when there are none.
    /// </summary>
    public string? Extra { get; init; }

    /// <summary>Docked in its zone and visibly part of the Workspace (open, not in a window, not hidden).</summary>
    public bool IsDocked => Open && !Window.Floating && !Window.Hidden;

    private static readonly HashSet<string> Managed =
        ["id", "instance", "zone", "open", "floating", "pinned", "bounds", "recalled", "hidden", "minimized", ModuleStateVersion.Key];

    /// <summary>The saved entry ("id" = type id).</summary>
    public JsonObject ToJson()
    {
        var node = Extra is { } extra && JsonNode.Parse(extra) is JsonObject kept ? kept : new JsonObject();
        node["id"] = TypeId;
        node["instance"] = InstanceId;
        node["zone"] = WorkspaceLayout.Name(Zone);
        node["open"] = Open;
        Window.WriteTo(node);
        return ModuleStateVersion.Stamp(node);
    }

    /// <summary>
    /// Reads an entry of the "modules" array that is not an Access Point or IP entry. Null when it has no type id or no
    /// instance identity (not a module placement of this contract).
    /// </summary>
    /// <param name="node">Entry.</param>
    /// <param name="invalid">A known key had a value of the wrong type (defaults used for it).</param>
    public static HostedModuleLayout? FromJson(JsonObject node, out bool invalid)
    {
        ArgumentNullException.ThrowIfNull(node);
        invalid = false;
        if (node["id"] is not JsonValue idValue || !idValue.TryGetValue(out string? typeId) || string.IsNullOrWhiteSpace(typeId)
            || node["instance"] is not JsonValue instanceValue || !instanceValue.TryGetValue(out string? instanceId) || string.IsNullOrWhiteSpace(instanceId))
        {
            return null;
        }

        var zone = DockZone.Right; // fixed by WorkspaceLayout.Clamped when the zone does not exist
        if (node["zone"] is { } zoneNode)
        {
            if (zoneNode is JsonValue z && z.TryGetValue(out string? zoneId) && WorkspaceLayout.TryZone(zoneId, out var parsed))
            {
                zone = parsed;
            }
            else
            {
                invalid = true;
            }
        }

        var open = true;
        if (node["open"] is { } openNode)
        {
            if (openNode is JsonValue o && o.TryGetValue(out bool isOpen))
            {
                open = isOpen;
            }
            else
            {
                invalid = true;
            }
        }

        var window = ModuleWindowState.ReadFrom(node, ModuleWindowState.Window, out var badWindow);
        invalid |= badWindow;
        var extra = new JsonObject();
        foreach (var (key, value) in node)
        {
            if (!Managed.Contains(key))
            {
                extra[key] = value?.DeepClone();
            }
        }

        return new HostedModuleLayout(typeId.Trim(), instanceId.Trim(), zone, open, window)
        {
            Extra = extra.Count > 0 ? extra.ToJsonString() : null,
        };
    }
}

/// <summary>Immutable list of hosted placements with value equality (one entry per instance id).</summary>
public sealed class HostedModuleList : IReadOnlyList<HostedModuleLayout>, IEquatable<HostedModuleList>
{
    private readonly HostedModuleLayout[] _items;

    public HostedModuleList(IEnumerable<HostedModuleLayout> items) => _items = items?.ToArray() ?? throw new ArgumentNullException(nameof(items));

    public static HostedModuleList Empty { get; } = new([]);

    public int Count => _items.Length;

    public HostedModuleLayout this[int index] => _items[index];

    public IEnumerator<HostedModuleLayout> GetEnumerator() => ((IEnumerable<HostedModuleLayout>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();

    public bool Equals(HostedModuleList? other) => other is not null && _items.SequenceEqual(other._items);

    public override bool Equals(object? obj) => Equals(obj as HostedModuleList);

    public override int GetHashCode() => _items.Length;

    /// <summary>The entry of an instance, or null.</summary>
    /// <param name="instanceId">Instance id.</param>
    public HostedModuleLayout? Find(string instanceId) => _items.FirstOrDefault(i => i.InstanceId == instanceId);

    /// <summary>Adds the entry, or replaces the entry with the same instance id (in place: stack order kept).</summary>
    /// <param name="entry">Entry.</param>
    public HostedModuleList With(HostedModuleLayout entry) =>
        new(_items.Any(i => i.InstanceId == entry.InstanceId) ? _items.Select(i => i.InstanceId == entry.InstanceId ? entry : i) : _items.Append(entry));

    public HostedModuleList Without(string instanceId) => new(_items.Where(i => i.InstanceId != instanceId));
}
