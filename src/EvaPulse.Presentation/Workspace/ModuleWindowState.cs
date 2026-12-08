using System.Text.Json.Nodes;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// 6.5-r2 — the common window and persistence contract of every module instance: how it is presented (docked, in a
/// window, recalled, hidden, minimised), whether its window is pinned on top, and its one desktop placement. Captured
/// with <see cref="HostedModule.WindowState"/> and restored, without activation, with
/// <see cref="HostedModule.ApplyWindowState"/>.
/// </summary>
/// <remarks>
/// <para>
/// The JSON form uses the keys every module already saved: <c>floating</c>, <c>pinned</c> and <c>bounds</c> always;
/// <c>recalled</c>, <c>hidden</c> and <c>minimized</c> only when set (older readers ignore them). Existing settings
/// files are therefore read unchanged and stay readable by the previous version.
/// </para>
/// <para>
/// Closed is not a window state: a closed module has no instance. Its last state is kept by its owner for the next
/// explicit opening, which shows it again (<see cref="Reopened"/>). Hidden is open and running but presented nowhere;
/// minimised is a window that is still on the taskbar.
/// </para>
/// </remarks>
/// <param name="Floating">Presented in its own desktop window (else docked in its Workspace zone).</param>
/// <param name="Recalled">The window presents a Workspace-assigned module (recalled from the collapsed shell).</param>
/// <param name="Hidden">Open and running, presented nowhere.</param>
/// <param name="Minimized">Its window is minimised.</param>
/// <param name="Pinned">Its window stays on top.</param>
/// <param name="Bounds">Last desktop window bounds (DIPs), or null (first placement).</param>
public sealed record ModuleWindowState(bool Floating, bool Recalled, bool Hidden, bool Minimized, bool Pinned, WindowBounds? Bounds)
{
    /// <summary>
    /// r5.2: presentation mode of a module that offers Simple / Advanced (JSON key "mode", written only when set; older
    /// readers ignore it). Null: not recorded. A new instance keeps its default (Simple); state saved before r5.2 is
    /// applied through <see cref="SavedBeforeModes"/>, which gives Advanced: the full view it had.
    /// </summary>
    public ModulePresentationMode? Mode { get; init; }

    /// <summary>Docked, shown, not pinned, no remembered window (the state of a module that was never placed).</summary>
    public static ModuleWindowState Docked { get; } = new(false, false, false, false, false, null);

    /// <summary>A shown, not pinned window without remembered bounds (default of a window-only module).</summary>
    public static ModuleWindowState Window { get; } = new(true, false, false, false, false, null);

    /// <summary>
    /// The canonical form: recalled only for a window; minimised only for a shown window; a module that cannot dock is
    /// always a genuinely detached window.
    /// </summary>
    /// <param name="supportsDocking">The module type can be docked in the Workspace.</param>
    public ModuleWindowState Normalized(bool supportsDocking)
    {
        var floating = Floating || !supportsDocking;
        var recalled = floating && Recalled && supportsDocking;
        var minimized = floating && !Hidden && Minimized;
        return this with { Floating = floating, Recalled = recalled, Minimized = minimized };
    }

    /// <summary>r5.2 migration: state read from settings with no recorded mode was saved before r5.2 → Advanced.</summary>
    public ModuleWindowState SavedBeforeModes() => Mode is null ? this with { Mode = ModulePresentationMode.Advanced } : this;

    /// <summary>The same placement as an explicit opening shows it (not hidden, not minimised).</summary>
    public ModuleWindowState Reopened() => this with { Hidden = false, Minimized = false };

    /// <summary>Writes the state with the shared keys (see the remarks).</summary>
    /// <param name="node">Module node.</param>
    public JsonObject WriteTo(JsonObject node)
    {
        ArgumentNullException.ThrowIfNull(node);
        node["floating"] = Floating;
        node["pinned"] = Pinned;
        if (IpInstanceJson.BoundsJson(Bounds) is { } bounds)
        {
            node["bounds"] = bounds;
        }
        else
        {
            node.Remove("bounds");
        }

        node.Remove("recalled");
        node.Remove("hidden");
        node.Remove("minimized");
        node.Remove("mode");
        if (Mode is { } mode)
        {
            node["mode"] = mode == ModulePresentationMode.Simple ? "simple" : "advanced";
        }

        return node.WithPresentation(Recalled, Hidden, Minimized);
    }

    /// <summary>
    /// Reads the shared keys. An absent key keeps the <paramref name="fallback"/> value; a key of the wrong type keeps it
    /// too and sets <paramref name="invalid"/> (the caller may warn; nothing else is lost).
    /// </summary>
    /// <param name="node">Module node, or null.</param>
    /// <param name="fallback">Values for absent keys.</param>
    /// <param name="invalid">A key had a value of the wrong type.</param>
    public static ModuleWindowState ReadFrom(JsonObject? node, ModuleWindowState fallback, out bool invalid)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        invalid = false;
        if (node is null)
        {
            return fallback;
        }

        var bad = false;
        bool Bool(string key, bool current)
        {
            if (node[key] is not { } value)
            {
                return current;
            }

            if (value is JsonValue v && v.TryGetValue(out bool b))
            {
                return b;
            }

            bad = true;
            return current;
        }

        var state = new ModuleWindowState(
            Bool("floating", fallback.Floating),
            Bool("recalled", false),
            Bool("hidden", false),
            Bool("minimized", false),
            Bool("pinned", fallback.Pinned),
            node["bounds"] is JsonObject bounds ? WorkspaceLayout.ReadBounds(bounds) : node.ContainsKey("bounds") ? null : fallback.Bounds);
        if (node["mode"] is { } modeNode)
        {
            var text = modeNode is JsonValue mv && mv.TryGetValue(out string? m) ? m : null;
            if (string.Equals(text, "simple", StringComparison.OrdinalIgnoreCase))
            {
                state = state with { Mode = ModulePresentationMode.Simple };
            }
            else if (string.Equals(text, "advanced", StringComparison.OrdinalIgnoreCase))
            {
                state = state with { Mode = ModulePresentationMode.Advanced };
            }
            else
            {
                bad = true; // unknown value: not recorded (the module's legacy default applies)
            }
        }
        else
        {
            state = state with { Mode = fallback.Mode };
        }

        invalid = bad;
        return state;
    }
}

/// <summary>r5.2 — how a module presents itself: Simple = observe and understand; Advanced = analyze and configure.</summary>
public enum ModulePresentationMode
{
    Simple,
    Advanced,
}

/// <summary>
/// 6.5-r2 — explicit version of a module's own saved state (Pulsator entries, the Probe Launcher section). Absent means
/// version 0 (6.5-m1 / 6.5-r1 files, read as they are). A newer version than this build knows is read for the keys it
/// knows, and the application keeps a backup copy of the settings file before it writes anything over it.
/// </summary>
public static class ModuleStateVersion
{
    /// <summary>JSON key of the version.</summary>
    public const string Key = "stateVersion";

    /// <summary>Version written by this build.</summary>
    public const int Current = 1;

    /// <summary>Saved version (0 when absent; -1 when present but not a whole number).</summary>
    /// <param name="node">Module node.</param>
    public static int Of(JsonObject? node) =>
        node?[Key] is not { } value ? 0
        : value is JsonValue v && v.TryGetValue(out int version) && version >= 0 ? version
        : -1;

    /// <summary>True when the node was written by a newer build (its unknown parts would be lost by a rewrite).</summary>
    /// <param name="node">Module node.</param>
    public static bool IsNewer(JsonObject? node) => Of(node) > Current;

    /// <summary>Stamps the current version.</summary>
    /// <param name="node">Module node.</param>
    public static JsonObject Stamp(JsonObject node)
    {
        ArgumentNullException.ThrowIfNull(node);
        node[Key] = Current;
        return node;
    }
}

/// <summary>r5.3 — the Simple / Advanced state of all open modules that offer both views.</summary>
public enum GlobalModeState
{
    /// <summary>No open module offers both views.</summary>
    None,

    Simple,

    Advanced,

    /// <summary>Some Simple, some Advanced.</summary>
    Mixed,
}
