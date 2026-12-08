using System.Collections;
using System.Globalization;
using System.Text.Json.Nodes;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>How the Access Point module shows the signal.</summary>
public enum SignalStyle
{
    Bar,
    Gauge,
}

/// <summary>Saved placement of one IP Configuration instance.</summary>
/// <param name="InstanceId">Stable instance id.</param>
/// <param name="AdapterId">Interface GUID shown by the instance (null: not chosen).</param>
/// <param name="Zone">Dock zone.</param>
/// <param name="Floating">In its own window.</param>
/// <param name="Bounds">Floating window position (DIPs), or null.</param>
/// <param name="Pinned">Floating window always on top.</param>
/// <param name="PingTarget">Play / Stop target.</param>
public sealed record IpInstanceLayout(Guid InstanceId, string? AdapterId, DockZone Zone, bool Floating, WindowBounds? Bounds, bool Pinned, string PingTarget)
{
    /// <summary>Phase 6.3.2-a1: the window presents a Workspace-assigned instance (recalled from the collapsed shell).</summary>
    public bool Recalled { get; init; }

    /// <summary>Phase 6.3.2-a1: open but presented nowhere (hidden from Pulse Dock; still running).</summary>
    public bool Hidden { get; init; }

    /// <summary>Phase 6.3.2-a1: its window is minimised.</summary>
    public bool Minimized { get; init; }

    /// <summary>r5.2: Simple / Advanced (null: not recorded — a new instance keeps its default view).</summary>
    public ModulePresentationMode? Mode { get; init; }

    /// <summary>The same placement as a fresh opening shows it (not hidden, not minimised).</summary>
    public IpInstanceLayout Reopened() => this with { Hidden = false, Minimized = false };

    /// <summary>6.5-r2: this instance's window state in the common module contract.</summary>
    public ModuleWindowState WindowState => new(Floating, Recalled, Hidden, Minimized, Pinned, Bounds) { Mode = Mode };

    /// <summary>6.5-r2: the same placement with another window state (zone, adapter and ping target unchanged).</summary>
    /// <param name="state">Window state.</param>
    public IpInstanceLayout WithWindowState(ModuleWindowState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return this with
        {
            Floating = state.Floating, Recalled = state.Recalled, Hidden = state.Hidden, Minimized = state.Minimized,
            Pinned = state.Pinned, Bounds = state.Bounds, Mode = state.Mode ?? Mode,
        };
    }
}

/// <summary>Immutable list of IP instance placements with value equality (keeps <see cref="WorkspaceLayout"/> comparable).</summary>
public sealed class IpInstanceList : IReadOnlyList<IpInstanceLayout>, IEquatable<IpInstanceList>
{
    private readonly IpInstanceLayout[] _items;

    public IpInstanceList(IEnumerable<IpInstanceLayout> items) => _items = items?.ToArray() ?? throw new ArgumentNullException(nameof(items));

    public static IpInstanceList Empty { get; } = new([]);

    public int Count => _items.Length;

    public IpInstanceLayout this[int index] => _items[index];

    public IEnumerator<IpInstanceLayout> GetEnumerator() => ((IEnumerable<IpInstanceLayout>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();

    public bool Equals(IpInstanceList? other) => other is not null && _items.SequenceEqual(other._items);

    public override bool Equals(object? obj) => Equals(obj as IpInstanceList);

    public override int GetHashCode() => _items.Length;

    public IpInstanceList With(IpInstanceLayout entry) =>
        new(_items.Any(i => i.InstanceId == entry.InstanceId) ? _items.Select(i => i.InstanceId == entry.InstanceId ? entry : i) : _items.Append(entry));

    public IpInstanceList Without(Guid instanceId) => new(_items.Where(i => i.InstanceId != instanceId));
}

/// <summary>
/// Workspace layout: zone topology (Phase 6.3 Dynamic Workspace), module placement and module display options.
/// Persisted in the "workspace" section of the settings file, independently of the monitoring settings: changing the
/// layout never restarts monitoring. Format version 2; version 1 files (fixed Left / Right / Bottom zones with two
/// shares) are migrated to the equivalent two-separator topology with the same zone ids.
/// </summary>
public sealed record WorkspaceLayout
{
    public const string AccessPointModuleId = "accessPoint";

    /// <summary>Phase 6.2 — Module 02: IP Configuration.</summary>
    public const string IpConfigurationModuleId = "ipConfiguration";

    /// <summary>Current layout format.</summary>
    public const int FormatVersion = 2;

    /// <summary>Phase 6.3: zones and separators (single source of truth for the zone geometry and ids).</summary>
    public DockTopology Topology { get; init; } = DockTopology.Default;

    public DockZone AccessPointZone { get; init; } = DockZone.Left;

    public SignalStyle AccessPointStyle { get; init; } = SignalStyle.Bar;

    /// <summary>Sound on AP change. Off by default.</summary>
    public bool AccessPointSound { get; init; }

    /// <summary>Shown in the workspace. Hiding a module never stops monitoring.</summary>
    public bool AccessPointVisible { get; init; } = true;

    /// <summary>Seconds between Wi-Fi reads for the Access Point module (one of <see cref="RefreshOptions"/>).</summary>
    public int AccessPointRefreshSeconds { get; init; } = 2;

    /// <summary>r5.2.1: the Access Point's Wi-Fi source adapter; null = Auto (absent in older files).</summary>
    public string? AccessPointAdapterId { get; init; }

    /// <summary>Phase 6.2.2: Access Point module in its own window (kept while closed, for the next opening).</summary>
    public bool AccessPointFloating { get; init; }

    /// <summary>Phase 6.2.2: Access Point floating window always on top.</summary>
    public bool AccessPointPinned { get; init; }

    /// <summary>Phase 6.2.2: Access Point floating window position (DIPs), or null.</summary>
    public WindowBounds? AccessPointBounds { get; init; }

    /// <summary>Phase 6.3.2-a1: the Access Point window presents its Workspace-assigned module (recalled from Pulse Dock).</summary>
    public bool AccessPointRecalled { get; init; }

    /// <summary>Phase 6.3.2-a1: the open Access Point module is hidden (still running).</summary>
    public bool AccessPointHidden { get; init; }

    /// <summary>Phase 6.3.2-a1: the Access Point window is minimised.</summary>
    public bool AccessPointMinimized { get; init; }

    /// <summary>6.5-r2: the Access Point window state in the common module contract.</summary>
    public ModuleWindowState AccessPointWindowState =>
        new(AccessPointFloating, AccessPointRecalled, AccessPointHidden, AccessPointMinimized, AccessPointPinned, AccessPointBounds)
        {
            Mode = AccessPointMode,
        };

    /// <summary>r5.2: Access Point Simple / Advanced (null: not recorded — the default view).</summary>
    public ModulePresentationMode? AccessPointMode { get; init; }

    /// <summary>6.5-r2: the same layout with another Access Point window state (zone and options unchanged).</summary>
    /// <param name="state">Window state.</param>
    public WorkspaceLayout WithAccessPointWindowState(ModuleWindowState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return this with
        {
            AccessPointFloating = state.Floating, AccessPointRecalled = state.Recalled, AccessPointHidden = state.Hidden,
            AccessPointMinimized = state.Minimized, AccessPointPinned = state.Pinned, AccessPointBounds = state.Bounds,
            AccessPointMode = state.Mode ?? AccessPointMode,
        };
    }

    /// <summary>IP Configuration instances (one per interface), docked or floating.</summary>
    public IpInstanceList IpInstances { get; init; } = IpInstanceList.Empty;

    /// <summary>
    /// Phase 6.2.2: placements of closed IP instances (at most one per interface), reused when that interface is opened
    /// again explicitly. Never opened automatically.
    /// </summary>
    public IpInstanceList ClosedIpInstances { get; init; } = IpInstanceList.Empty;

    /// <summary>
    /// 6.5-r3: placements of every other module type (Probe Launcher, Pulsator, later modules) in the common form, in
    /// stack order. Entries of types this build does not host are kept and written back unchanged.
    /// </summary>
    public HostedModuleList HostedModules { get; init; } = HostedModuleList.Empty;

    /// <summary>
    /// 6.5-r3: every module placement in the common form, in stack order — Access Point (format-2 keys), open IP
    /// instances (format-2 entries), then <see cref="HostedModules"/>. The storage of each stays as it was.
    /// </summary>
    public IEnumerable<HostedModuleLayout> Placements
    {
        get
        {
            yield return new HostedModuleLayout(AccessPointModuleId, AccessPointModuleId, AccessPointZone, AccessPointVisible, AccessPointWindowState);
            foreach (var ip in IpInstances)
            {
                yield return new HostedModuleLayout(IpConfigurationModuleId, IpModuleId(ip.InstanceId), ip.Zone, true, ip.WindowState);
            }

            foreach (var hosted in HostedModules)
            {
                yield return hosted;
            }
        }
    }

    /// <summary>Instance id of an IP Configuration instance ("ip:" + GUID).</summary>
    /// <param name="instanceId">Instance GUID.</param>
    public static string IpModuleId(Guid instanceId) => "ip:" + instanceId.ToString("N");

    /// <summary>6.5-r3: the placement of a module instance in the common form, or null.</summary>
    /// <param name="moduleId">Instance id.</param>
    public HostedModuleLayout? PlacementOf(string moduleId) => Placements.FirstOrDefault(p => p.InstanceId == moduleId);

    /// <summary>
    /// 6.5-r3: the same layout with one placement changed, written to that module's own storage (Access Point keys, its IP
    /// entry — whose open state is its presence in the list — or the hosted list).
    /// </summary>
    /// <param name="placement">New placement.</param>
    public WorkspaceLayout WithPlacement(HostedModuleLayout placement)
    {
        ArgumentNullException.ThrowIfNull(placement);
        if (placement.InstanceId == AccessPointModuleId)
        {
            return WithAccessPointWindowState(placement.Window) with { AccessPointZone = placement.Zone, AccessPointVisible = placement.Open };
        }

        if (IpInstances.FirstOrDefault(i => IpModuleId(i.InstanceId) == placement.InstanceId) is { } ip)
        {
            return this with { IpInstances = IpInstances.With(ip.WithWindowState(placement.Window) with { Zone = placement.Zone }) };
        }

        return this with { HostedModules = HostedModules.With(placement) };
    }

    /// <summary>Most closed IP placements remembered.</summary>
    public const int ClosedIpLimit = 16;

    /// <summary>Allowed Wi-Fi read intervals, in seconds.</summary>
    public static IReadOnlyList<int> RefreshOptions { get; } = [1, 2, 5, 10];

    public static WorkspaceLayout Default { get; } = new();

    /// <summary>
    /// Phase 6.2.2: the layout without the session — every open IP instance becomes a remembered closed placement (one
    /// per interface) and the Access Point module is closed. Preferences and placements are kept for later openings.
    /// </summary>
    public WorkspaceLayout WithoutSession()
    {
        var closed = ClosedIpInstances.ToList();
        foreach (var open in IpInstances.Where(i => i.AdapterId is not null))
        {
            closed.RemoveAll(c => string.Equals(c.AdapterId, open.AdapterId, StringComparison.OrdinalIgnoreCase));
            closed.Add(open.Reopened());
        }

        return this with
        {
            AccessPointVisible = false,
            AccessPointHidden = false,
            AccessPointMinimized = false,
            IpInstances = IpInstanceList.Empty,
            ClosedIpInstances = new IpInstanceList(closed.TakeLast(ClosedIpLimit)),
            HostedModules = new HostedModuleList(HostedModules.Select(h => h with { Open = false, Window = h.Window.Reopened() })),
        };
    }

    /// <summary>
    /// Phase 6.2.2 ("Restore saved layout" off): default zone sizes, zones and windows; module preferences (signal style,
    /// sound, Wi-Fi interval, ping targets) and instance identities are kept.
    /// </summary>
    public WorkspaceLayout WithoutPlacement()
    {
        static IpInstanceLayout Plain(IpInstanceLayout i) => i with { Zone = DockZone.Right, Floating = false, Bounds = null, Pinned = false, Recalled = false, Hidden = false, Minimized = false };
        return this with
        {
            Topology = DockTopology.Default,
            AccessPointZone = Default.AccessPointZone,
            AccessPointFloating = false,
            AccessPointPinned = false,
            AccessPointBounds = null,
            AccessPointRecalled = false,
            AccessPointHidden = false,
            AccessPointMinimized = false,
            IpInstances = new IpInstanceList(IpInstances.Select(Plain)),
            ClosedIpInstances = new IpInstanceList(ClosedIpInstances.Select(Plain)),
            HostedModules = new HostedModuleList(HostedModules.Select(h => h with
            {
                Zone = DockZone.Right,
                Window = h.Window with { Recalled = false, Hidden = false, Minimized = false, Pinned = false, Bounds = null },
            })),
        };
    }

    /// <summary>
    /// Phase 6.3: every module is assigned to a zone that exists in <see cref="Topology"/> (a missing zone — corrupt
    /// file, hand edit — falls back to "right" when it exists, otherwise to the first zone). Nothing else changes.
    /// </summary>
    public WorkspaceLayout Clamped()
    {
        var topology = Topology ?? DockTopology.Default;
        DockZone Fix(DockZone zone) => zone.IsValid && topology.Contains(zone) ? zone
            : topology.Contains(DockZone.Right) ? DockZone.Right : topology.Zones[0].Zone;
        static bool Same(IpInstanceList a, IpInstanceList b) => a.Equals(b);
        var open = new IpInstanceList(IpInstances.Select(i => i with { Zone = Fix(i.Zone) }));
        var closed = new IpInstanceList(ClosedIpInstances.Select(i => i with { Zone = Fix(i.Zone) }));
        var apZone = AccessPointZone.IsValid && topology.Contains(AccessPointZone) ? AccessPointZone
            : topology.Contains(DockZone.Left) ? DockZone.Left : topology.Zones[0].Zone;
        var hosted = new HostedModuleList(HostedModules.Select(h => h with { Zone = Fix(h.Zone) }));
        return Topology == topology && apZone == AccessPointZone && Same(open, IpInstances) && Same(closed, ClosedIpInstances)
               && hosted.Equals(HostedModules)
            ? this
            : this with { Topology = topology, AccessPointZone = apZone, IpInstances = open, ClosedIpInstances = closed, HostedModules = hosted };
    }

    /// <summary>
    /// Phase 6.3: the same modules in another topology. Modules in a zone that still exists stay there; the others go
    /// to the zone that now covers most of their former zone (merge), in their previous order.
    /// </summary>
    /// <param name="next">New topology (already validated).</param>
    public WorkspaceLayout WithTopology(DockTopology next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var previous = Topology;
        DockZone Map(DockZone zone) => next.MapFrom(previous, zone);
        return (this with
        {
            Topology = next,
            AccessPointZone = Map(AccessPointZone),
            IpInstances = new IpInstanceList(IpInstances.Select(i => i with { Zone = Map(i.Zone) })),
            ClosedIpInstances = new IpInstanceList(ClosedIpInstances.Select(i => i with { Zone = Map(i.Zone) })),
            HostedModules = new HostedModuleList(HostedModules.Select(h => h with { Zone = Map(h.Zone) })),
        }).Clamped();
    }

    public JsonObject ToJson() => new JsonObject
    {
        ["version"] = FormatVersion,
        ["topology"] = Topology.ToJson(),
        ["modules"] = new JsonArray
        {
            new JsonObject
            {
                ["id"] = AccessPointModuleId,
                ["zone"] = Name(AccessPointZone),
                ["style"] = AccessPointStyle == SignalStyle.Gauge ? "gauge" : "bar",
                ["sound"] = AccessPointSound,
                ["visible"] = AccessPointVisible,
                ["refreshSeconds"] = AccessPointRefreshSeconds,
                ["wifiAdapterId"] = AccessPointAdapterId,
                ["floating"] = AccessPointFloating,
                ["pinned"] = AccessPointPinned,
                ["bounds"] = IpInstanceJson.BoundsJson(AccessPointBounds),
            }.WithPresentation(AccessPointRecalled, AccessPointHidden, AccessPointMinimized).WithMode(AccessPointMode),
        },
    }.WithIpInstances(IpInstances).WithIpInstances(ClosedIpInstances, closed: true).WithHostedModules(HostedModules);

    /// <summary>Reads the "workspace" section; anything missing or invalid falls back to the default, with a warning.</summary>
    public static WorkspaceLayout FromJson(JsonNode? node, ICollection<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        if (node is null)
        {
            return Default;
        }

        if (node is not JsonObject root)
        {
            warnings.Add("Workspace layout: the saved layout is not valid; the default layout is used.");
            return Default;
        }

        var layout = Default;
        var bad = false;

        // Phase 6.3: topology (version 2), or the fixed layout's two shares (version 1) migrated to the same three zones.
        var left = Number(root, "leftFraction", ref bad);
        var top = Number(root, "topFraction", ref bad);
        var legacy = DockTopology.Classic(left ?? 0.5, top ?? 0.7);
        if (root["topology"] is { } topologyNode)
        {
            if (DockTopology.FromJson(topologyNode) is { } topology)
            {
                layout = layout with { Topology = topology };
            }
            else
            {
                warnings.Add("Workspace layout: the saved zones are not valid; the default zones are used (modules are kept).");
                layout = layout with { Topology = legacy };
            }
        }
        else
        {
            if ((left is { } l && (l < 0.15 || l > 0.85)) || (top is { } t && (t < 0.15 || t > 0.85)))
            {
                bad = true; // former shares out of range: clamped as before
            }

            layout = layout with { Topology = legacy };
        }

        if (root["modules"] is JsonArray modules)
        {
            foreach (var module in modules.OfType<JsonObject>())
            {
                if (module["id"] is not JsonValue id || !id.TryGetValue(out string? moduleId))
                {
                    continue;
                }

                if (moduleId == IpConfigurationModuleId)
                {
                    if (ReadIpInstance(module) is { } entry)
                    {
                        layout = module["closed"] is JsonValue c && c.TryGetValue(out bool closed) && closed
                            ? layout with { ClosedIpInstances = layout.ClosedIpInstances.With(entry) }
                            : layout with { IpInstances = layout.IpInstances.With(entry) };
                    }
                    else
                    {
                        bad = true;
                    }

                    continue;
                }

                if (moduleId != AccessPointModuleId)
                {
                    // 6.5-r3: another module type with an instance identity is a hosted placement (kept even when this
                    // build does not host that type). Entries without one are ignored, as before.
                    if (HostedModuleLayout.FromJson(module, out var badEntry) is { } hosted)
                    {
                        if (layout.HostedModules.Find(hosted.InstanceId) is not null)
                        {
                            bad = true; // duplicate instance id: the first entry is kept
                        }
                        else
                        {
                            layout = layout with { HostedModules = layout.HostedModules.With(hosted) };
                            bad |= badEntry;
                        }
                    }

                    continue;
                }

                if (Text(module, "zone") is { } zone)
                {
                    if (TryZone(zone, out var parsed))
                    {
                        layout = layout with { AccessPointZone = parsed };
                    }
                    else
                    {
                        bad = true;
                    }
                }

                if (Text(module, "style") is { } style)
                {
                    if (style.Equals("gauge", StringComparison.OrdinalIgnoreCase))
                    {
                        layout = layout with { AccessPointStyle = SignalStyle.Gauge };
                    }
                    else if (!style.Equals("bar", StringComparison.OrdinalIgnoreCase))
                    {
                        bad = true;
                    }
                }

                if (module["visible"] is JsonValue visible)
                {
                    if (visible.TryGetValue(out bool shown))
                    {
                        layout = layout with { AccessPointVisible = shown };
                    }
                    else
                    {
                        bad = true;
                    }
                }

                if (module["refreshSeconds"] is JsonValue refresh)
                {
                    if (refresh.TryGetValue(out int seconds) && RefreshOptions.Contains(seconds))
                    {
                        layout = layout with { AccessPointRefreshSeconds = seconds };
                    }
                    else
                    {
                        bad = true;
                    }
                }

                // r5.2.1 (absent before: Auto).
                if (module["wifiAdapterId"] is JsonValue wifiSource)
                {
                    if (wifiSource.TryGetValue(out string? sourceId) && !string.IsNullOrWhiteSpace(sourceId))
                    {
                        layout = layout with { AccessPointAdapterId = sourceId };
                    }
                    else
                    {
                        bad = true;
                    }
                }

                // Phase 6.2.2 (absent in older files: docked, not pinned, no saved window).
                if (module["floating"] is JsonValue apFloating)
                {
                    if (apFloating.TryGetValue(out bool floatingAp))
                    {
                        layout = layout with { AccessPointFloating = floatingAp };
                    }
                    else
                    {
                        bad = true;
                    }
                }

                if (module["pinned"] is JsonValue apPinned)
                {
                    if (apPinned.TryGetValue(out bool pinnedAp))
                    {
                        layout = layout with { AccessPointPinned = pinnedAp };
                    }
                    else
                    {
                        bad = true;
                    }
                }

                if (module["bounds"] is JsonObject apBounds)
                {
                    layout = layout with { AccessPointBounds = ReadBounds(apBounds) };
                }

                // Phase 6.3.2-a1 (absent before: shown, not recalled, not minimised).
                layout = layout with
                {
                    AccessPointRecalled = Flag(module, "recalled"),
                    AccessPointHidden = Flag(module, "hidden"),
                    AccessPointMinimized = Flag(module, "minimized"),
                    AccessPointMode = ModeOf(module),
                };

                if (module["sound"] is JsonValue sound)
                {
                    if (sound.TryGetValue(out bool on))
                    {
                        layout = layout with { AccessPointSound = on };
                    }
                    else
                    {
                        bad = true;
                    }
                }
            }
        }

        var clamped = layout.Clamped();
        if (bad || ZonesChanged(clamped, layout))
        {
            warnings.Add("Workspace layout: some saved values were invalid and were replaced by defaults.");
        }

        return clamped;
    }

    private static bool ZonesChanged(WorkspaceLayout a, WorkspaceLayout b) =>
        a.AccessPointZone != b.AccessPointZone || !a.IpInstances.Equals(b.IpInstances) || !a.ClosedIpInstances.Equals(b.ClosedIpInstances)
        || !a.HostedModules.Equals(b.HostedModules);

    private static IpInstanceLayout? ReadIpInstance(JsonObject module)
    {
        if (!Guid.TryParse(Text(module, "instance"), out var instance))
        {
            return null;
        }

        var zone = TryZone(Text(module, "zone") ?? "right", out var z) ? z : DockZone.Right; // unknown ids are fixed by Clamped
        var bounds = module["bounds"] is JsonObject b ? ReadBounds(b) : null;

        var target = Text(module, "pingTarget");
        return new IpInstanceLayout(
            instance,
            Text(module, "adapterId"),
            zone,
            module["floating"] is JsonValue f && f.TryGetValue(out bool floating) && floating,
            bounds,
            module["pinned"] is JsonValue p && p.TryGetValue(out bool pinned) && pinned,
            string.IsNullOrWhiteSpace(target) ? IpInstanceViewModel.DefaultPingTarget : target.Trim())
        {
            Recalled = Flag(module, "recalled"),
            Hidden = Flag(module, "hidden"),
            Minimized = Flag(module, "minimized"),
            Mode = ModeOf(module),
        };
    }

    /// <summary>r5.2: saved mode, or null when not recorded (see <see cref="ModuleWindowState.SavedBeforeModes"/>).</summary>
    private static ModulePresentationMode? ModeOf(JsonObject module) =>
        module["mode"] is JsonValue v && v.TryGetValue(out string? text)
            ? string.Equals(text, "simple", StringComparison.OrdinalIgnoreCase) ? ModulePresentationMode.Simple
            : string.Equals(text, "advanced", StringComparison.OrdinalIgnoreCase) ? ModulePresentationMode.Advanced
            : null
            : null;

    /// <summary>An optional true flag (absent, false or invalid: false).</summary>
    private static bool Flag(JsonObject module, string name) => module[name] is JsonValue v && v.TryGetValue(out bool b) && b;

    /// <summary>Saved window bounds, or null when incomplete or too small (the window is then centred).</summary>
    internal static WindowBounds? ReadBounds(JsonObject b)
    {
        var bad = false;
        return Number(b, "left", ref bad) is { } left && Number(b, "top", ref bad) is { } top
               && Number(b, "width", ref bad) is { } width && Number(b, "height", ref bad) is { } height && width >= 200 && height >= 100
            ? new WindowBounds(left, top, width, height)
            : null;
    }

    /// <summary>Zone id as saved.</summary>
    public static string Name(DockZone zone) => zone.IsValid ? zone.Id : "right";

    /// <summary>Phase 6.3: any non-empty id ("left", "right", "bottom", "zone-4"…); its existence is checked by <see cref="Clamped"/>.</summary>
    internal static bool TryZone(string? text, out DockZone zone)
    {
        var id = text?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(id) || id.Length > 32 || id.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
        {
            zone = DockZone.Left;
            return false;
        }

        zone = new DockZone(id);
        return true;
    }

    private static double? Number(JsonObject o, string name, ref bool bad)
    {
        if (o[name] is not JsonValue v)
        {
            return null;
        }

        if (v.TryGetValue(out double d) && double.IsFinite(d))
        {
            return d;
        }

        bad = true;
        return null;
    }

    private static string? Text(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    /// <summary>For logs: "3 zones, 2 separators, Access Point in left (Bar, sound off)…".</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Topology}, Access Point in {Name(AccessPointZone)}{(AccessPointVisible ? string.Empty : " (hidden)")} ({AccessPointStyle}, sound {(AccessPointSound ? "on" : "off")}, every {AccessPointRefreshSeconds} s), {IpInstances.Count} IP Configuration instance(s)");
}

/// <summary>JSON of the IP instance placements.</summary>
internal static class IpInstanceJson
{
    public static JsonObject WithIpInstances(this JsonObject root, IpInstanceList instances, bool closed = false)
    {
        var modules = (JsonArray)root["modules"]!;
        foreach (var i in instances)
        {
            var o = new JsonObject
            {
                ["id"] = WorkspaceLayout.IpConfigurationModuleId,
                ["instance"] = i.InstanceId.ToString("D"),
                ["adapterId"] = i.AdapterId,
                ["zone"] = WorkspaceLayout.Name(i.Zone),
                ["floating"] = i.Floating,
                ["pinned"] = i.Pinned,
                ["pingTarget"] = i.PingTarget,
            };
            if (BoundsJson(i.Bounds) is { } b)
            {
                o["bounds"] = b;
            }

            if (closed)
            {
                o["closed"] = true;
            }

            o.WithPresentation(i.Recalled, i.Hidden && !closed, i.Minimized && !closed).WithMode(i.Mode);
            modules.Add(o);
        }

        return root;
    }

    /// <summary>6.5-r3: hosted placements (common form), after the Access Point and IP entries.</summary>
    public static JsonObject WithHostedModules(this JsonObject root, HostedModuleList hosted)
    {
        var modules = (JsonArray)root["modules"]!;
        foreach (var entry in hosted)
        {
            modules.Add(entry.ToJson());
        }

        return root;
    }

    /// <summary>r5.2: the presentation mode, written only when recorded (older readers ignore it).</summary>
    public static JsonObject WithMode(this JsonObject module, ModulePresentationMode? mode)
    {
        if (mode is { } m)
        {
            module["mode"] = m == ModulePresentationMode.Simple ? "simple" : "advanced";
        }

        return module;
    }

    /// <summary>Phase 6.3.2-a1: presentation flags, written only when set (older readers ignore them).</summary>
    public static JsonObject WithPresentation(this JsonObject module, bool recalled, bool hidden, bool minimized)
    {
        if (recalled)
        {
            module["recalled"] = true;
        }

        if (hidden)
        {
            module["hidden"] = true;
        }

        if (minimized)
        {
            module["minimized"] = true;
        }

        return module;
    }

    public static JsonObject? BoundsJson(WindowBounds? bounds) => bounds is not { } b
        ? null
        : new JsonObject
        {
            ["left"] = Math.Round(b.Left, 1),
            ["top"] = Math.Round(b.Top, 1),
            ["width"] = Math.Round(b.Width, 1),
            ["height"] = Math.Round(b.Height, 1),
        };
}
