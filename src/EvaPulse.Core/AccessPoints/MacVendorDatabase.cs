using System.Text;
using System.Text.RegularExpressions;

namespace EvaPulse.Core.AccessPoints;

/// <summary>A manufacturer found for a MAC prefix.</summary>
/// <param name="Organization">Registered organization name, as published by the IEEE.</param>
/// <param name="ShortName">Short brand used in automatic names ("Ruckus", "Ubiquiti").</param>
/// <param name="PrefixBits">Length of the matching prefix: 24 (MA-L), 28 (MA-M) or 36 (MA-S).</param>
public sealed record MacVendor(string Organization, string ShortName, int PrefixBits);

/// <summary>
/// Local manufacturer lookup from the IEEE Registration Authority public listings
/// (MA-L <c>oui.csv</c>, MA-M <c>mam.csv</c>, MA-S <c>oui36.csv</c>, optionally IAB <c>iab.csv</c>).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Offline: nothing is ever looked up on the Internet. The files are downloaded by the owner with
/// <c>tools/Update-MacVendors.ps1</c> from the IEEE site and shipped next to the application.</item>
/// <item>Longest matching prefix wins (36, then 28, then 24 bits).</item>
/// <item>Locally administered and multicast addresses are never resolved.</item>
/// <item>Best effort: it names the organization that registered the prefix, not the access point model.</item>
/// </list>
/// </remarks>
public sealed class MacVendorDatabase
{
    private static readonly int[] PrefixLengths = [36, 28, 24];

    private readonly Dictionary<int, Dictionary<ulong, string>> _byLength = new()
    {
        [24] = [],
        [28] = [],
        [36] = [],
    };

    private MacVendorDatabase(string source) => Source = source;

    /// <summary>No data: every lookup returns null.</summary>
    public static MacVendorDatabase Empty { get; } = new("No manufacturer database installed");

    /// <summary>Where the data came from (shown in the interface and the log).</summary>
    public string Source { get; }

    /// <summary>Number of registered prefixes loaded.</summary>
    public int Count => _byLength.Values.Sum(d => d.Count);

    public bool IsEmpty => Count == 0;

    /// <summary>The manufacturer registered for <paramref name="address"/>, or null when unknown.</summary>
    public MacVendor? Lookup(MacAddress address)
    {
        if (address.IsLocallyAdministered || address.IsMulticast)
        {
            return null;
        }

        foreach (var bits in PrefixLengths)
        {
            if (_byLength[bits].TryGetValue(address.Prefix(bits), out var organization))
            {
                return new MacVendor(organization, VendorNames.Short(organization), bits);
            }
        }

        return null;
    }

    /// <summary>
    /// Reads IEEE registry CSV files. Lines that cannot be understood are skipped and counted in
    /// <paramref name="skipped"/>; one bad line never discards the file.
    /// </summary>
    public static MacVendorDatabase FromIeeeCsv(IEnumerable<TextReader> files, string source, out int skipped)
    {
        ArgumentNullException.ThrowIfNull(files);
        var database = new MacVendorDatabase(source);
        skipped = 0;
        foreach (var reader in files)
        {
            skipped += database.Read(reader);
        }

        return database;
    }

    /// <summary>IEEE listing files looked for, in this order.</summary>
    public static IReadOnlyList<string> IeeeFileNames { get; } = ["oui.csv", "mam.csv", "oui36.csv", "iab.csv"];

    /// <summary>
    /// Loads the IEEE listings found in <paramref name="directory"/> (normally "MacVendors" next to the
    /// executable). Returns an empty database, never throws, when the files are missing or unreadable.
    /// </summary>
    public static MacVendorDatabase LoadFromDirectory(string directory)
    {
        var present = IeeeFileNames.Select(n => Path.Combine(directory, n)).Where(p => File.Exists(p)).ToList();
        if (present.Count == 0)
        {
            return Empty;
        }

        var readers = new List<StreamReader>();
        try
        {
            readers.AddRange(present.Select(p => new StreamReader(p, Encoding.UTF8, detectEncodingFromByteOrderMarks: true)));
            var newest = present.Max(p => File.GetLastWriteTimeUtc(p));
            var source = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"IEEE Registration Authority listings ({string.Join(", ", present.Select(p => Path.GetFileName(p)))}, {newest:yyyy-MM-dd})");
            return FromIeeeCsv(readers, source, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MacVendorDatabase($"Manufacturer database could not be read ({ex.Message})");
        }
        finally
        {
            foreach (var reader in readers)
            {
                reader.Dispose();
            }
        }
    }

    private int Read(TextReader reader)
    {
        var skipped = 0;
        var header = true;
        foreach (var fields in CsvRecords(reader))
        {
            if (header)
            {
                header = false;
                if (fields.Count > 0 && fields[0].Equals("Registry", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            // Registry, Assignment, Organization Name, Organization Address
            if (fields.Count < 3 || !TryPrefix(fields[1], out var prefix, out var bits))
            {
                skipped++;
                continue;
            }

            var organization = fields[2].Trim();
            if (organization.Length == 0 || organization.Equals("Private", StringComparison.OrdinalIgnoreCase))
            {
                continue; // registered without a public name: nothing useful to show
            }

            _byLength[bits][prefix] = organization;
        }

        return skipped;
    }

    private static bool TryPrefix(string assignment, out ulong prefix, out int bits)
    {
        prefix = 0;
        var text = assignment.Trim();
        bits = text.Length switch
        {
            6 => 24,
            7 => 28,
            9 => 36,
            _ => 0,
        };
        return bits != 0 && ulong.TryParse(text, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out prefix);
    }

    /// <summary>Minimal RFC 4180 reader: quoted fields, doubled quotes, quoted line breaks.</summary>
    internal static IEnumerable<List<string>> CsvRecords(TextReader reader)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var any = false;
        int read;
        while ((read = reader.Read()) >= 0)
        {
            var c = (char)read;
            any = true;
            if (quoted)
            {
                if (c == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        field.Append('"');
                        reader.Read();
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    quoted = true;
                    break;
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    break;
                case '\r':
                    break;
                case '\n':
                    fields.Add(field.ToString());
                    field.Clear();
                    yield return fields;
                    fields = [];
                    any = false;
                    break;
                default:
                    field.Append(c);
                    break;
            }
        }

        if (any)
        {
            fields.Add(field.ToString());
            yield return fields;
        }
    }
}

/// <summary>Short brand names for automatic access point names.</summary>
public static class VendorNames
{
    /// <summary>Used when the manufacturer cannot be determined.</summary>
    public const string Unknown = "Unknown";

    // Order matters: the first match wins (Meraki before Cisco, Aruba before Hewlett Packard).
    private static readonly (Regex Pattern, string Name)[] Brands =
    [
        (Word("ruckus"), "Ruckus"),
        (Word("ubiquiti"), "Ubiquiti"),
        (Word("meraki"), "Meraki"),
        (Word("aruba"), "Aruba"),
        (Word("cisco"), "Cisco"),
        (Word("extreme networks"), "Extreme"),
        (Word("aerohive"), "Aerohive"),
        (Word("mist systems"), "Mist"),
        (Word("juniper"), "Juniper"),
        (Word("fortinet"), "Fortinet"),
        (Word("tp-link"), "TP-Link"),
        (Word("netgear"), "Netgear"),
        (Word("cambium"), "Cambium"),
        (Word("zyxel"), "Zyxel"),
        (Word("huawei"), "Huawei"),
        (Word("d-link"), "D-Link"),
        (Word("routerboard"), "MikroTik"),
        (Word("mikrotik"), "MikroTik"),
        (Word("engenius"), "EnGenius"),
        (Word("ruijie"), "Ruijie"),
        (Word("lancom"), "LANCOM"),
        (Word("sophos"), "Sophos"),
        (Word("sonicwall"), "SonicWall"),
        (Word("watchguard"), "WatchGuard"),
        (Word("draytek"), "DrayTek"),
        (Word("grandstream"), "Grandstream"),
        (Word("commscope"), "CommScope"),
        (Word("hewlett packard"), "HPE"),
    ];

    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "inc", "inc.", "ltd", "ltd.", "co", "co.", "corp", "corp.", "corporation", "limited", "llc", "gmbh", "ag",
        "sa", "s.a.", "bv", "b.v.", "plc", "company", "technologies", "technology", "tech", "systems", "networks",
        "network", "communications", "communication", "electronics", "wireless", "international", "group",
        "holdings", "the", "&", "and",
    };

    /// <summary>"Ruckus Wireless" → "Ruckus"; unknown organizations keep their first significant words.</summary>
    public static string Short(string? organization)
    {
        if (string.IsNullOrWhiteSpace(organization))
        {
            return Unknown;
        }

        foreach (var (pattern, name) in Brands)
        {
            if (pattern.IsMatch(organization))
            {
                return name;
            }
        }

        var words = organization
            .Split([' ', ',', '(', ')', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !Noise.Contains(w))
            .Take(2)
            .ToList();
        var result = words.Count == 0 ? organization.Trim() : string.Join(' ', words);
        return result.Length <= 18 ? result : result[..18].TrimEnd();
    }

    private static Regex Word(string text) =>
        new($@"\b{Regex.Escape(text)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}
