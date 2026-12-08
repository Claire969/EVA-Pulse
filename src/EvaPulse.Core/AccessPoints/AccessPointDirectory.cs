using System.Globalization;
using System.Text.Json.Nodes;

namespace EvaPulse.Core.AccessPoints;

/// <summary>One access point radio (BSSID) that this computer has been connected to.</summary>
/// <param name="Bssid">Canonical BSSID ("aa:bb:cc:dd:ee:ff"); the original address is always kept.</param>
/// <param name="Vendor">Short manufacturer name, or "Unknown".</param>
/// <param name="Organization">Registered organization name, when known.</param>
/// <param name="Number">Number within the manufacturer, assigned once and never reused.</param>
/// <param name="Alias">Name given by the user, or null.</param>
/// <param name="FirstSeenUtc">First association observed.</param>
/// <param name="LastSeenUtc">Most recent association observed.</param>
/// <param name="LastSsid">Network name at the most recent association.</param>
/// <param name="VendorPending">True when the manufacturer database was not installed when the BSSID was first seen.</param>
public sealed record AccessPointRecord(
    string Bssid,
    string Vendor,
    string? Organization,
    int Number,
    string? Alias,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    string? LastSsid,
    bool VendorPending)
{
    /// <summary>"Ruckus AP 01", "Unknown AP 03".</summary>
    public string AutomaticName => string.Create(CultureInfo.InvariantCulture, $"{Vendor} AP {Number:00}");

    /// <summary>The alias when one was given, otherwise the automatic name.</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Alias) ? AutomaticName : Alias;

    /// <summary>"AA:BB:CC:DD:EE:FF".</summary>
    public string BssidDisplay => MacAddress.TryParse(Bssid, out var mac) ? mac.ToDisplayString() : Bssid;
}

/// <summary>
/// Access points encountered on this computer, with stable automatic names and user aliases keyed by BSSID.
/// </summary>
/// <remarks>
/// Records are created only from connected BSSIDs (no scanning). Different BSSIDs are never assumed to
/// belong to the same physical access point: each radio / SSID gets its own record and name.
/// Persisted in the "accessPoints" section of the settings file.
/// </remarks>
public sealed class AccessPointDirectory
{
    /// <summary>Upper bound on stored records; the oldest records without an alias are forgotten first.</summary>
    public const int MaximumRecords = 1000;

    /// <summary>Longest alias accepted.</summary>
    public const int MaximumAliasLength = 40;

    private readonly Dictionary<string, AccessPointRecord> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _counters = new(StringComparer.OrdinalIgnoreCase);
    private MacVendorDatabase _vendors;

    public AccessPointDirectory(MacVendorDatabase vendors) => _vendors = vendors ?? throw new ArgumentNullException(nameof(vendors));

    /// <summary>True when something worth saving changed (new record, alias, manufacturer).</summary>
    public bool IsDirty { get; private set; }

    public IReadOnlyCollection<AccessPointRecord> Records => _records.Values;

    public MacVendorDatabase Vendors => _vendors;

    public void MarkSaved() => IsDirty = false;

    /// <summary>Uses a newly loaded manufacturer database; records seen without one are resolved now.</summary>
    public void UseVendors(MacVendorDatabase vendors)
    {
        _vendors = vendors ?? throw new ArgumentNullException(nameof(vendors));
        if (vendors.IsEmpty)
        {
            return;
        }

        // Records seen without a database, and records still "Unknown" (e.g. resolved earlier with an incomplete
        // database), are looked up again. Manual aliases are never touched; only the automatic name can change.
        var candidates = _records.Values
            .Where(r => r.VendorPending || r.Vendor.Equals(VendorNames.Unknown, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var record in candidates)
        {
            if (MacAddress.TryParse(record.Bssid, out var mac))
            {
                var vendor = vendors.Lookup(mac);
                if (vendor is null && !record.VendorPending)
                {
                    continue; // still unknown: nothing changes (prefix legitimately absent, or locally administered)
                }

                var shortName = vendor?.ShortName ?? VendorNames.Unknown;
                _records[record.Bssid] = record with
                {
                    Vendor = shortName,
                    Organization = vendor?.Organization,
                    Number = shortName.Equals(record.Vendor, StringComparison.OrdinalIgnoreCase) ? record.Number : NextNumber(shortName),
                    VendorPending = false,
                };
                IsDirty = true;
            }
        }
    }

    public AccessPointRecord? Find(string? bssid) =>
        MacAddress.TryParse(bssid, out var mac) && _records.TryGetValue(mac.ToString(), out var record) ? record : null;

    /// <summary>
    /// Records an association with <paramref name="bssid"/>: creates the record (with its automatic name)
    /// the first time, otherwise updates the last-seen time and SSID. Returns null for an invalid BSSID.
    /// </summary>
    public AccessPointRecord? Observe(string? bssid, string? ssid, DateTimeOffset utc)
    {
        if (!MacAddress.TryParse(bssid, out var mac))
        {
            return null;
        }

        var key = mac.ToString();
        if (_records.TryGetValue(key, out var existing))
        {
            var updated = existing with { LastSeenUtc = utc, LastSsid = ssid ?? existing.LastSsid };
            _records[key] = updated;
            return updated;
        }

        var vendor = _vendors.Lookup(mac);
        var shortName = vendor?.ShortName ?? VendorNames.Unknown;
        var record = new AccessPointRecord(key, shortName, vendor?.Organization, NextNumber(shortName), null, utc, utc, ssid,
            VendorPending: _vendors.IsEmpty && !mac.IsLocallyAdministered);
        _records[key] = record;
        IsDirty = true;
        Trim();
        return record;
    }

    /// <summary>Sets or clears (null / blank) the alias. Returns false when the BSSID is unknown or nothing changed.</summary>
    public bool SetAlias(string? bssid, string? alias)
    {
        if (!MacAddress.TryParse(bssid, out var mac) || !_records.TryGetValue(mac.ToString(), out var record))
        {
            return false;
        }

        var clean = string.IsNullOrWhiteSpace(alias) ? null : alias.Trim();
        if (clean is { Length: > MaximumAliasLength })
        {
            clean = clean[..MaximumAliasLength].TrimEnd();
        }

        if (string.Equals(clean, record.Alias, StringComparison.Ordinal))
        {
            return false;
        }

        _records[record.Bssid] = record with { Alias = clean };
        IsDirty = true;
        return true;
    }

    // ----- Persistence ------------------------------------------------------------------------------

    public JsonObject ToJson()
    {
        var counters = new JsonObject();
        foreach (var (vendor, last) in _counters.OrderBy(c => c.Key, StringComparer.OrdinalIgnoreCase))
        {
            counters[vendor] = last;
        }

        var known = new JsonArray();
        foreach (var r in _records.Values.OrderBy(r => r.FirstSeenUtc))
        {
            known.Add(new JsonObject
            {
                ["bssid"] = r.Bssid,
                ["vendor"] = r.Vendor,
                ["organization"] = r.Organization,
                ["number"] = r.Number,
                ["alias"] = r.Alias,
                ["firstSeen"] = r.FirstSeenUtc.ToString("O", CultureInfo.InvariantCulture),
                ["lastSeen"] = r.LastSeenUtc.ToString("O", CultureInfo.InvariantCulture),
                ["ssid"] = r.LastSsid,
                ["vendorPending"] = r.VendorPending,
            });
        }

        return new JsonObject { ["version"] = 1, ["counters"] = counters, ["known"] = known };
    }

    /// <summary>Reads the "accessPoints" section. Invalid entries are skipped with a warning; never throws on bad data.</summary>
    public static AccessPointDirectory FromJson(JsonNode? node, MacVendorDatabase vendors, ICollection<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        var directory = new AccessPointDirectory(vendors);
        if (node is null)
        {
            return directory;
        }

        if (node is not JsonObject root)
        {
            warnings.Add("Access point names: the saved section is not valid and was ignored.");
            return directory;
        }

        if (root["counters"] is JsonObject counters)
        {
            foreach (var (vendor, value) in counters)
            {
                if (value is JsonValue v && v.TryGetValue(out int last) && last > 0)
                {
                    directory._counters[vendor] = last;
                }
            }
        }

        var skipped = 0;
        if (root["known"] is JsonArray known)
        {
            foreach (var item in known)
            {
                if (TryRecord(item, out var record))
                {
                    directory._records[record.Bssid] = record;
                    var current = directory._counters.GetValueOrDefault(record.Vendor);
                    directory._counters[record.Vendor] = Math.Max(current, record.Number);
                }
                else
                {
                    skipped++;
                }
            }
        }

        if (skipped > 0)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture, $"Access point names: {skipped} damaged entr{(skipped == 1 ? "y was" : "ies were")} ignored."));
        }

        return directory;
    }

    private static bool TryRecord(JsonNode? item, out AccessPointRecord record)
    {
        record = null!;
        if (item is not JsonObject o
            || !MacAddress.TryParse(Text(o, "bssid"), out var mac)
            || Text(o, "vendor") is not { Length: > 0 } vendor
            || o["number"] is not JsonValue n || !n.TryGetValue(out int number) || number <= 0
            || !Time(o, "firstSeen", out var first) || !Time(o, "lastSeen", out var last))
        {
            return false;
        }

        var alias = Text(o, "alias");
        record = new AccessPointRecord(
            mac.ToString(),
            vendor,
            Text(o, "organization"),
            number,
            string.IsNullOrWhiteSpace(alias) ? null : alias.Trim(),
            first,
            last,
            Text(o, "ssid"),
            o["vendorPending"] is JsonValue p && p.TryGetValue(out bool pending) && pending);
        return true;
    }

    private static string? Text(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static bool Time(JsonObject o, string name, out DateTimeOffset value)
    {
        value = default;
        return Text(o, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value);
    }

    private int NextNumber(string vendor)
    {
        var next = _counters.GetValueOrDefault(vendor) + 1;
        _counters[vendor] = next;
        return next;
    }

    private void Trim()
    {
        var excess = _records.Count - MaximumRecords;
        if (excess <= 0)
        {
            return;
        }

        foreach (var old in _records.Values.Where(r => r.Alias is null).OrderBy(r => r.LastSeenUtc).Take(excess).ToList())
        {
            _records.Remove(old.Bssid);
        }
    }
}
