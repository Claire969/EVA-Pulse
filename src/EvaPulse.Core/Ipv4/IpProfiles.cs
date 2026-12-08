using System.Globalization;
using System.Text.Json.Nodes;

namespace EvaPulse.Core.Ipv4;

/// <summary>
/// A named IPv4 / DNS configuration kept locally. Not tied to an interface unless <see cref="AdapterId"/> is set
/// explicitly; never applied automatically. No credentials.
/// </summary>
public sealed record IpProfile
{
    public const int MaximumNameLength = 60;

    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public required Ipv4Target Target { get; init; }

    /// <summary>Optional interface binding (GUID); null: any interface, chosen when applying.</summary>
    public string? AdapterId { get; init; }

    /// <summary>Name of the bound interface when the profile was saved (display only).</summary>
    public string? AdapterName { get; init; }

    public DateTimeOffset CreatedUtc { get; init; }

    public DateTimeOffset ModifiedUtc { get; init; }

    /// <summary>Fields written by a later version, kept as they are.</summary>
    internal JsonObject? Unknown { get; init; }
}

/// <summary>"Restore previous configuration": what an interface looked like before EVA Pulse last changed it.</summary>
/// <param name="AdapterId">Interface GUID.</param>
/// <param name="SavedUtc">When the change was made.</param>
/// <param name="Snapshot">Configuration before the change.</param>
public sealed record IpPreviousConfiguration(string AdapterId, DateTimeOffset SavedUtc, Ipv4Snapshot Snapshot);

/// <summary>
/// The "ipProfiles" settings section: profiles and the configuration saved before the last change of each
/// interface. Tolerant reading (a bad entry is skipped with a warning, never the whole list), unknown fields and
/// entries of later versions kept, nothing ever applied automatically.
/// </summary>
public sealed class IpProfileBook
{
    public const int Version = 1;
    public const int MaximumProfiles = 100;

    private static readonly string[] KnownProfileKeys = ["id", "name", "target", "adapterId", "adapterName", "created", "modified"];

    private readonly List<IpProfile> _profiles = [];
    private readonly Dictionary<string, IpPreviousConfiguration> _previous = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DhcpCacheEntry> _dhcp = new(StringComparer.OrdinalIgnoreCase);
    private JsonObject _root = new();

    public IReadOnlyList<IpProfile> Profiles => _profiles;

    /// <summary>False when the section was written by a newer version: it is shown but not saved over.</summary>
    public bool CanSave { get; private set; } = true;

    /// <summary>Validates a name: 1–60 characters after trimming, unique (case-insensitive) among other profiles.</summary>
    /// <param name="name">Proposed name.</param>
    /// <param name="exceptId">Profile being renamed (its own name does not count).</param>
    public string? NameProblem(string? name, Guid? exceptId = null)
    {
        var trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return "Enter a profile name.";
        }

        if (trimmed.Length > IpProfile.MaximumNameLength)
        {
            return string.Create(CultureInfo.InvariantCulture, $"At most {IpProfile.MaximumNameLength} characters.");
        }

        return _profiles.Any(p => p.Id != exceptId && p.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            ? $"A profile named \"{trimmed}\" already exists."
            : null;
    }

    /// <summary>Adds a profile; returns an error message instead when it cannot be added.</summary>
    /// <param name="profile">New profile.</param>
    public string? Add(IpProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (NameProblem(profile.Name) is { } problem)
        {
            return problem;
        }

        if (_profiles.Count >= MaximumProfiles)
        {
            return string.Create(CultureInfo.InvariantCulture, $"At most {MaximumProfiles} profiles.");
        }

        _profiles.Add(profile with { Name = profile.Name.Trim() });
        return null;
    }

    /// <summary>Replaces a profile (edit, rename); returns an error message when refused.</summary>
    /// <param name="profile">Updated profile (same id).</param>
    public string? Update(IpProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var index = _profiles.FindIndex(p => p.Id == profile.Id);
        if (index < 0)
        {
            return "This profile no longer exists.";
        }

        if (NameProblem(profile.Name, profile.Id) is { } problem)
        {
            return problem;
        }

        _profiles[index] = profile with { Name = profile.Name.Trim(), Unknown = _profiles[index].Unknown };
        return null;
    }

    public bool Remove(Guid id) => _profiles.RemoveAll(p => p.Id == id) > 0;

    public IpPreviousConfiguration? PreviousOf(string? adapterId) =>
        adapterId is not null && _previous.TryGetValue(adapterId, out var previous) ? previous : null;

    public void SetPrevious(IpPreviousConfiguration previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        _previous[previous.AdapterId] = previous;
    }

    public void ClearPrevious(string adapterId) => _previous.Remove(adapterId);

    /// <summary>Last DHCP configuration seen on this interface (never another interface's).</summary>
    public DhcpCacheEntry? CachedLease(string? adapterId) =>
        adapterId is not null && _dhcp.TryGetValue(adapterId, out var entry) ? entry : null;

    /// <summary>Remembers a DHCP configuration; returns true when it differs from the cached one (worth saving).</summary>
    public bool SetCachedLease(DhcpCacheEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var changed = !_dhcp.TryGetValue(entry.AdapterId, out var old) || !SameLease(old.Lease, entry.Lease);
        _dhcp[entry.AdapterId] = entry;
        return changed;
    }

    private static bool SameLease(DhcpLease a, DhcpLease b) =>
        a.Address.Equals(b.Address) && a.PrefixLength == b.PrefixLength && Equals(a.Gateway, b.Gateway)
        && a.DnsServers.SequenceEqual(b.DnsServers) && Equals(a.Server, b.Server) && a.ObtainedUtc == b.ObtainedUtc;

    public JsonObject ToJson()
    {
        // Start from what was read, so unknown top-level fields survive.
        var root = _root.DeepClone().AsObject();
        root["version"] = Version;
        root["profiles"] = new JsonArray(_profiles.Select(p => (JsonNode?)ProfileJson(p)).ToArray());
        root["previous"] = new JsonArray(_previous.Values.OrderBy(p => p.AdapterId, StringComparer.Ordinal).Select(p => (JsonNode?)new JsonObject
        {
            ["adapterId"] = p.AdapterId,
            ["saved"] = p.SavedUtc.ToString("O", CultureInfo.InvariantCulture),
            ["snapshot"] = p.Snapshot.ToJson(),
        }).ToArray());
        root["dhcpCache"] = new JsonArray(_dhcp.Values.OrderBy(e => e.AdapterId, StringComparer.Ordinal).Select(e => (JsonNode?)new JsonObject
        {
            ["adapterId"] = e.AdapterId,
            ["observed"] = e.ObservedUtc.ToString("O", CultureInfo.InvariantCulture),
            ["address"] = e.Lease.Address.ToString(),
            ["prefixLength"] = e.Lease.PrefixLength,
            ["gateway"] = e.Lease.Gateway?.ToString(),
            ["dnsServers"] = new JsonArray(e.Lease.DnsServers.Select(d => (JsonNode?)JsonValue.Create(d.ToString())).ToArray()),
            ["server"] = e.Lease.Server?.ToString(),
            ["obtained"] = e.Lease.ObtainedUtc?.ToString("O", CultureInfo.InvariantCulture),
            ["expires"] = e.Lease.ExpiresUtc?.ToString("O", CultureInfo.InvariantCulture),
        }).ToArray());
        return root;
    }

    /// <summary>Reads the section; never throws. Problems are reported in <paramref name="warnings"/>.</summary>
    /// <param name="node">Section content (null: empty book).</param>
    /// <param name="warnings">Receives plain-English warnings.</param>
    public static IpProfileBook FromJson(JsonNode? node, ICollection<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        var book = new IpProfileBook();
        if (node is null)
        {
            return book;
        }

        if (node is not JsonObject root)
        {
            warnings.Add("IP profiles: the saved section is not valid and was ignored (it will not be overwritten).");
            book.CanSave = false;
            return book;
        }

        book._root = root.DeepClone().AsObject();
        if (JsonRead.Int(root, "version") is { } version && version > Version)
        {
            warnings.Add("IP profiles were saved by a newer version of EVA Pulse: they are shown read-only and will not be overwritten.");
            book.CanSave = false;
        }

        var skipped = 0;
        foreach (var item in root["profiles"] as JsonArray ?? new JsonArray())
        {
            if (ReadProfile(item) is { } profile && book.NameProblem(profile.Name) is null && book._profiles.Count < MaximumProfiles)
            {
                book._profiles.Add(profile);
            }
            else
            {
                skipped++;
            }
        }

        foreach (var item in (root["previous"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            if (JsonRead.Text(item, "adapterId") is { Length: > 0 } adapterId
                && DateTimeOffset.TryParse(JsonRead.Text(item, "saved"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var saved)
                && Ipv4Snapshot.FromJson(item["snapshot"]) is { } snapshot)
            {
                book._previous[adapterId] = new IpPreviousConfiguration(adapterId, saved, snapshot);
            }
        }

        foreach (var item in (root["dhcpCache"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            if (ReadCache(item) is { } entry)
            {
                book._dhcp[entry.AdapterId] = entry;
            }
        }

        if (skipped > 0)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture, $"IP profiles: {skipped} saved profile(s) could not be read and were skipped."));
        }

        return book;
    }

    private static DhcpCacheEntry? ReadCache(JsonObject o)
    {
        if (JsonRead.Text(o, "adapterId") is not { Length: > 0 } adapterId
            || !Ipv4Math.TryParseAddress(JsonRead.Text(o, "address"), out var address)
            || JsonRead.Int(o, "prefixLength") is not { } prefix || prefix is < 0 or > 32)
        {
            return null;
        }

        var dns = new List<System.Net.IPAddress>();
        if (o["dnsServers"] is JsonArray list)
        {
            foreach (var node in list)
            {
                if (node is JsonValue v && v.TryGetValue(out string? text) && Ipv4Math.TryParseAddress(text, out var d))
                {
                    dns.Add(d);
                }
            }
        }

        var gateway = Ipv4Math.TryParseAddress(JsonRead.Text(o, "gateway"), out var g) ? g : null;
        var server = Ipv4Math.TryParseAddress(JsonRead.Text(o, "server"), out var sv) ? sv : null;
        DateTimeOffset? Optional(string name) =>
            DateTimeOffset.TryParse(JsonRead.Text(o, name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;
        return new DhcpCacheEntry(adapterId, new DhcpLease(address, prefix, gateway, dns, server, Optional("obtained"), Optional("expires")), Time(o, "observed"));
    }

    private static IpProfile? ReadProfile(JsonNode? node)
    {
        if (node is not JsonObject o || !Guid.TryParse(JsonRead.Text(o, "id"), out var id)
            || JsonRead.Text(o, "name") is not { } name || Ipv4Target.FromJson(o["target"]) is not { } target)
        {
            return null;
        }

        var unknown = new JsonObject();
        foreach (var (key, value) in o)
        {
            if (!KnownProfileKeys.Contains(key, StringComparer.Ordinal))
            {
                unknown[key] = value?.DeepClone();
            }
        }

        return new IpProfile
        {
            Id = id,
            Name = name.Trim(),
            Target = target,
            AdapterId = JsonRead.Text(o, "adapterId"),
            AdapterName = JsonRead.Text(o, "adapterName"),
            CreatedUtc = Time(o, "created"),
            ModifiedUtc = Time(o, "modified"),
            Unknown = unknown.Count > 0 ? unknown : null,
        };
    }

    private static JsonObject ProfileJson(IpProfile p)
    {
        var o = p.Unknown?.DeepClone().AsObject() ?? new JsonObject();
        o["id"] = p.Id.ToString("D");
        o["name"] = p.Name;
        o["target"] = p.Target.ToJson();
        o["adapterId"] = p.AdapterId;
        o["adapterName"] = p.AdapterName;
        o["created"] = p.CreatedUtc.ToString("O", CultureInfo.InvariantCulture);
        o["modified"] = p.ModifiedUtc.ToString("O", CultureInfo.InvariantCulture);
        return o;
    }

    private static DateTimeOffset Time(JsonObject o, string name) =>
        DateTimeOffset.TryParse(JsonRead.Text(o, name), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : default;
}
