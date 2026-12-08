using System.Text.Json.Nodes;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Settings;

namespace EvaPulse.Core.Tests.AccessPoints;

/// <summary>Sample of the IEEE listing format (fictional organizations except for the brand-name checks).</summary>
internal static class Vendors
{
    public const string Csv =
        "Registry,Assignment,Organization Name,Organization Address\r\n" +
        "MA-L,001122,Ruckus Wireless,350 West Java Drive Sunnyvale CA US 94089\r\n" +
        "MA-L,245A4C,\"Ubiquiti Inc\",\"685 Third Avenue, New York NY US 10017\"\r\n" +
        "MA-L,A4BB00,Example Radio Works Co.,\"Somewhere, \"\"Quoted\"\" Street\"\r\n" +
        "MA-L,0C0B0C,Private,\r\n" +
        "MA-M,A4BB001,Narrow Prefix Networks Ltd,Somewhere\r\n" +
        "MA-S,A4BB00123,Tiny Prefix Systems GmbH,Somewhere\r\n" +
        "garbage line without fields\r\n";

    public static MacVendorDatabase Database() =>
        MacVendorDatabase.FromIeeeCsv([new StringReader(Csv)], "test listing", out _);
}

public sealed class MacAddressTests
{
    [Theory]
    [InlineData("00:11:22:33:44:55")]
    [InlineData("00-11-22-33-44-55")]
    [InlineData("0011.2233.4455")]
    [InlineData("001122334455")]
    [InlineData(" 00:11:22:33:44:55 ")]
    public void Accepted_formats_give_the_same_canonical_key(string text)
    {
        Assert.True(MacAddress.TryParse(text, out var mac));
        Assert.Equal("00:11:22:33:44:55", mac.ToString());
        Assert.Equal("00:11:22:33:44:55", mac.ToDisplayString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00:11:22:33:44")]
    [InlineData("00:11:22:33:44:55:66")]
    [InlineData("00:11:22:33:44:GG")]
    public void Invalid_addresses_are_rejected(string? text) => Assert.False(MacAddress.TryParse(text, out _));

    [Fact]
    public void Display_is_upper_case_and_key_lower_case()
    {
        Assert.True(MacAddress.TryParse("AA:BB:CC:dd:ee:ff", out var mac));
        Assert.Equal("aa:bb:cc:dd:ee:ff", mac.ToString());
        Assert.Equal("AA:BB:CC:DD:EE:FF", mac.ToDisplayString());
    }

    [Theory]
    [InlineData("00:11:22:33:44:55", false, false)]
    [InlineData("02:11:22:33:44:55", true, false)]
    [InlineData("06:11:22:33:44:55", true, false)]
    [InlineData("01:00:5e:00:00:01", false, true)]
    public void Address_flags(string text, bool local, bool multicast)
    {
        Assert.True(MacAddress.TryParse(text, out var mac));
        Assert.Equal(local, mac.IsLocallyAdministered);
        Assert.Equal(multicast, mac.IsMulticast);
    }

    [Fact]
    public void Prefixes_are_the_leading_bits()
    {
        Assert.True(MacAddress.TryParse("aa:bb:00:12:34:56", out var mac));
        Assert.Equal(0xAABB00UL, mac.Prefix(24));
        Assert.Equal(0xAABB001UL, mac.Prefix(28));
        Assert.Equal(0xAABB00123UL, mac.Prefix(36));
    }
}

public sealed class MacVendorDatabaseTests
{
    private static MacAddress Mac(string text) => MacAddress.TryParse(text, out var mac) ? mac : throw new ArgumentException(text);

    [Fact]
    public void Ieee_listing_is_read_including_quoted_fields()
    {
        var db = MacVendorDatabase.FromIeeeCsv([new StringReader(Vendors.Csv)], "test", out var skipped);

        Assert.Equal(5, db.Count); // "Private" is not a name
        Assert.Equal(1, skipped); // the garbage line
        Assert.Equal("Ubiquiti Inc", db.Lookup(Mac("24:5a:4c:00:00:01"))!.Organization);
        Assert.Equal("Example Radio Works Co.", db.Lookup(Mac("a4:bb:00:ff:00:01"))!.Organization);
    }

    [Fact]
    public void Longest_prefix_wins()
    {
        var db = Vendors.Database();

        Assert.Equal(36, db.Lookup(Mac("a4:bb:00:12:34:56"))!.PrefixBits);
        Assert.Equal("Tiny Prefix Systems GmbH", db.Lookup(Mac("a4:bb:00:12:34:56"))!.Organization);
        Assert.Equal(28, db.Lookup(Mac("a4:bb:00:1f:ff:ff"))!.PrefixBits);
        Assert.Equal(24, db.Lookup(Mac("a4:bb:00:20:00:00"))!.PrefixBits);
    }

    [Fact]
    public void Locally_administered_and_unknown_addresses_are_not_resolved()
    {
        var db = Vendors.Database();

        Assert.Null(db.Lookup(Mac("02:11:22:33:44:55"))); // locally administered: never resolved
        Assert.Null(db.Lookup(Mac("0c:0b:0c:00:00:01"))); // "Private"
        Assert.Null(db.Lookup(Mac("10:20:30:40:50:60")));
        Assert.Null(MacVendorDatabase.Empty.Lookup(Mac("00:11:22:33:44:55")));
    }

    [Fact]
    public void Missing_directory_gives_an_empty_database()
    {
        var db = MacVendorDatabase.LoadFromDirectory(Path.Combine(Path.GetTempPath(), "evapulse-none-" + Guid.NewGuid().ToString("N")));
        Assert.True(db.IsEmpty);
    }

    [Fact]
    public void Directory_files_are_loaded_and_named_in_the_source()
    {
        var dir = Path.Combine(Path.GetTempPath(), "evapulse-oui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "oui.csv"), Vendors.Csv);
            var db = MacVendorDatabase.LoadFromDirectory(dir);

            Assert.Equal(5, db.Count);
            Assert.Contains("oui.csv", db.Source, StringComparison.Ordinal);
            Assert.Contains("IEEE", db.Source, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("Ruckus Wireless", "Ruckus")]
    [InlineData("Ubiquiti Inc", "Ubiquiti")]
    [InlineData("Cisco Meraki", "Meraki")]
    [InlineData("Cisco Systems, Inc", "Cisco")]
    [InlineData("Aruba, a Hewlett Packard Enterprise Company", "Aruba")]
    [InlineData("Hewlett Packard Enterprise", "HPE")]
    [InlineData("TP-LINK TECHNOLOGIES CO.,LTD.", "TP-Link")]
    [InlineData("Routerboard.com", "MikroTik")]
    [InlineData("Some Random Electronics Co., Ltd.", "Some Random")]
    [InlineData(null, "Unknown")]
    [InlineData("  ", "Unknown")]
    public void Short_brand_names(string? organization, string expected) => Assert.Equal(expected, VendorNames.Short(organization));
}

public sealed class AccessPointDirectoryTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Automatic_names_are_numbered_per_manufacturer()
    {
        var directory = new AccessPointDirectory(Vendors.Database());

        Assert.Equal("Ruckus AP 01", directory.Observe("00:11:22:00:00:01", "Event", T0)!.AutomaticName);
        Assert.Equal("Ruckus AP 02", directory.Observe("00:11:22:00:00:02", "Event", T0)!.AutomaticName);
        Assert.Equal("Ubiquiti AP 01", directory.Observe("24:5a:4c:00:00:01", "Event", T0)!.AutomaticName);
        Assert.Equal("Unknown AP 01", directory.Observe("10:20:30:40:50:60", "Event", T0)!.AutomaticName);
        Assert.Equal("Unknown AP 02", directory.Observe("02:11:22:00:00:09", "Event", T0)!.AutomaticName); // locally administered
    }

    [Fact]
    public void Same_bssid_in_another_format_is_the_same_record_and_keeps_its_name()
    {
        var directory = new AccessPointDirectory(Vendors.Database());
        var first = directory.Observe("00:11:22:00:00:01", "A", T0)!;
        directory.MarkSaved();
        var again = directory.Observe("00-11-22-00-00-01", "B", T0.AddMinutes(5))!;

        Assert.Equal(first.AutomaticName, again.AutomaticName);
        Assert.Equal(T0.AddMinutes(5), again.LastSeenUtc);
        Assert.Equal("B", again.LastSsid);
        Assert.Single(directory.Records);
        Assert.False(directory.IsDirty); // timestamps alone do not force a save
    }

    [Fact]
    public void Different_bssids_are_never_grouped()
    {
        var directory = new AccessPointDirectory(Vendors.Database());
        directory.Observe("00:11:22:00:00:01", "Event", T0);
        directory.Observe("00:11:22:00:00:02", "Event-5G", T0);

        Assert.Equal(2, directory.Records.Count);
    }

    [Fact]
    public void Aliases_are_trimmed_limited_and_cleared()
    {
        var directory = new AccessPointDirectory(Vendors.Database());
        directory.Observe("00:11:22:00:00:01", "Event", T0);
        directory.MarkSaved();

        Assert.True(directory.SetAlias("00:11:22:00:00:01", "  Stage left  "));
        Assert.True(directory.IsDirty);
        var record = directory.Find("00:11:22:00:00:01")!;
        Assert.Equal("Stage left", record.DisplayName);
        Assert.Equal("Ruckus AP 01", record.AutomaticName);
        Assert.Equal("00:11:22:00:00:01", record.Bssid); // original address kept

        Assert.False(directory.SetAlias("00:11:22:00:00:01", "Stage left"));
        Assert.True(directory.SetAlias("00:11:22:00:00:01", new string('x', 80)));
        Assert.Equal(AccessPointDirectory.MaximumAliasLength, directory.Find("00:11:22:00:00:01")!.Alias!.Length);

        Assert.True(directory.SetAlias("00:11:22:00:00:01", "   "));
        Assert.Null(directory.Find("00:11:22:00:00:01")!.Alias);
        Assert.False(directory.SetAlias("99:99:99:99:99:99", "nope"));
    }

    [Fact]
    public void Json_round_trip_keeps_names_aliases_and_numbering()
    {
        var directory = new AccessPointDirectory(Vendors.Database());
        directory.Observe("00:11:22:00:00:01", "Event", T0);
        directory.Observe("00:11:22:00:00:02", "Event", T0.AddMinutes(1));
        directory.SetAlias("00:11:22:00:00:02", "Main hall");

        var json = JsonNode.Parse(directory.ToJson().ToJsonString());
        var warnings = new List<string>();
        var restored = AccessPointDirectory.FromJson(json, Vendors.Database(), warnings);

        Assert.Empty(warnings);
        Assert.Equal("Ruckus AP 01", restored.Find("00:11:22:00:00:01")!.DisplayName);
        Assert.Equal("Main hall", restored.Find("00:11:22:00:00:02")!.DisplayName);
        Assert.Equal("Ruckus AP 03", restored.Observe("00:11:22:00:00:03", "Event", T0)!.AutomaticName);
    }

    [Fact]
    public void Numbers_are_never_reused_even_after_a_record_is_gone()
    {
        var json = JsonNode.Parse("""{ "version": 1, "counters": { "Ruckus": 7 }, "known": [] }""");
        var directory = AccessPointDirectory.FromJson(json, Vendors.Database(), new List<string>());

        Assert.Equal("Ruckus AP 08", directory.Observe("00:11:22:00:00:01", "Event", T0)!.AutomaticName);
    }

    [Fact]
    public void Damaged_entries_are_skipped_with_a_warning()
    {
        var json = JsonNode.Parse("""
            { "known": [
                { "bssid": "00:11:22:00:00:01", "vendor": "Ruckus", "number": 1, "firstSeen": "2026-11-26T14:00:00+00:00", "lastSeen": "2026-11-26T14:00:00+00:00" },
                { "bssid": "not a mac", "vendor": "Ruckus", "number": 2, "firstSeen": "2026-11-26T14:00:00+00:00", "lastSeen": "2026-11-26T14:00:00+00:00" },
                { "bssid": "00:11:22:00:00:03", "vendor": "Ruckus", "number": -1 },
                42
            ] }
            """);
        var warnings = new List<string>();
        var directory = AccessPointDirectory.FromJson(json, Vendors.Database(), warnings);

        Assert.Single(directory.Records);
        Assert.Contains("3 damaged entries", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void Section_that_is_not_an_object_is_ignored_with_a_warning()
    {
        var warnings = new List<string>();
        var directory = AccessPointDirectory.FromJson(JsonValue.Create(5), Vendors.Database(), warnings);
        Assert.Empty(directory.Records);
        Assert.Single(warnings);
    }

    [Fact]
    public void Names_seen_without_a_database_are_resolved_once_it_is_installed()
    {
        var directory = new AccessPointDirectory(MacVendorDatabase.Empty);
        var before = directory.Observe("00:11:22:00:00:01", "Event", T0)!;
        var local = directory.Observe("02:11:22:00:00:01", "Event", T0)!;
        Assert.Equal("Unknown AP 01", before.AutomaticName);
        Assert.True(before.VendorPending);
        Assert.False(local.VendorPending); // a local address will never resolve

        directory.MarkSaved();
        directory.UseVendors(Vendors.Database());

        Assert.Equal("Ruckus AP 01", directory.Find("00:11:22:00:00:01")!.AutomaticName);
        Assert.Equal("Unknown AP 02", directory.Find("02:11:22:00:00:01")!.AutomaticName);
        Assert.True(directory.IsDirty);
    }

    [Fact]
    public void Storage_is_bounded_and_aliases_are_kept()
    {
        var directory = new AccessPointDirectory(MacVendorDatabase.Empty);
        directory.Observe("10:00:00:00:00:00", "Event", T0);
        directory.SetAlias("10:00:00:00:00:00", "Keep me");
        for (var i = 1; i <= AccessPointDirectory.MaximumRecords + 5; i++)
        {
            directory.Observe($"10:00:00:00:{i / 256:x2}:{i % 256:x2}", "Event", T0.AddSeconds(i));
        }

        Assert.Equal(AccessPointDirectory.MaximumRecords, directory.Records.Count);
        Assert.NotNull(directory.Find("10:00:00:00:00:00"));
    }
}

public sealed class RoamingTrackerTests
{
    private const string A = "00:11:22:00:00:01";
    private const string B = "00:11:22:00:00:02";
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Initial_association_is_not_an_ap_change()
    {
        var tracker = new RoamingTracker();
        var change = tracker.Observe(A, T0);

        Assert.Equal(AccessPointChangeKind.InitialAssociation, change!.Kind);
        Assert.False(change.IsApChange);
        Assert.Equal(0, tracker.ApChanges);
        Assert.Null(tracker.Observe("00-11-22-00-00-01", T0.AddSeconds(1))); // same BSSID, other format
    }

    [Fact]
    public void Direct_transition_is_counted_as_roaming()
    {
        var tracker = new RoamingTracker();
        tracker.Observe(A, T0);
        var change = tracker.Observe(B, T0.AddSeconds(1))!;

        Assert.Equal(AccessPointChangeKind.Roamed, change.Kind);
        Assert.Equal(A, change.PreviousBssid);
        Assert.Equal(B, change.NewBssid);
        Assert.Equal(1, tracker.ApChanges);
        Assert.Equal(T0.AddSeconds(1), tracker.LastApChangeUtc);
    }

    [Fact]
    public void Reconnection_to_the_same_ap_is_not_counted()
    {
        var tracker = new RoamingTracker();
        tracker.Observe(A, T0);
        Assert.Equal(AccessPointChangeKind.Disconnected, tracker.Observe(null, T0.AddSeconds(1))!.Kind);
        Assert.Null(tracker.Observe(null, T0.AddSeconds(2)));
        var back = tracker.Observe(A, T0.AddSeconds(4))!;

        Assert.Equal(AccessPointChangeKind.Reconnected, back.Kind);
        Assert.Equal(TimeSpan.FromSeconds(3), back.ObservedDisconnection);
        Assert.Equal(0, tracker.ApChanges);
    }

    [Fact]
    public void Reconnection_to_another_ap_is_counted_and_says_so()
    {
        var tracker = new RoamingTracker();
        tracker.Observe(A, T0);
        tracker.Observe(null, T0.AddSeconds(1));
        var change = tracker.Observe(B, T0.AddSeconds(3))!;

        Assert.Equal(AccessPointChangeKind.ReconnectedToDifferentAp, change.Kind);
        Assert.True(change.IsApChange);
        Assert.Equal(A, change.PreviousBssid);
        Assert.Equal(1, tracker.ApChanges);
    }

    [Fact]
    public void Reset_starts_a_new_count()
    {
        var tracker = new RoamingTracker();
        tracker.Observe(A, T0);
        tracker.Observe(B, T0.AddSeconds(1));
        tracker.Reset();

        Assert.Equal(0, tracker.ApChanges);
        Assert.Equal(AccessPointChangeKind.InitialAssociation, tracker.Observe(A, T0.AddSeconds(2))!.Kind);
    }
}

public sealed class SettingsSectionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "evapulse-sections-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;

    public SettingsSectionTests()
    {
        Directory.CreateDirectory(_directory);
        _file = Path.Combine(_directory, SettingsLocator.PortableFileName);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private SettingsService Service() => new(new SettingsLocation(_file, true, true, "test"), new PhysicalSettingsFileSystem());

    [Fact]
    public void Section_is_saved_with_unchanged_monitoring_settings_and_reloaded()
    {
        var settings = new MonitoringSettings { IcmpInterval = TimeSpan.FromMilliseconds(500) };
        var service = Service();
        service.Load();

        Assert.True(service.SaveSection(settings, "workspace", new JsonObject { ["leftFraction"] = 0.3 }).Success);

        var reloaded = Service();
        var loaded = reloaded.Load();
        Assert.Equal(TimeSpan.FromMilliseconds(500), loaded.Settings.IcmpInterval);
        Assert.Equal(0.3, reloaded.ReadSection("workspace")!["leftFraction"]!.GetValue<double>());
    }

    [Fact]
    public void Saving_monitoring_settings_keeps_the_sections()
    {
        var service = Service();
        service.Load();
        service.SaveSection(new MonitoringSettings(), "accessPoints", new JsonObject { ["version"] = 1 });
        service.Save(new MonitoringSettings { IcmpInterval = TimeSpan.FromSeconds(1) });

        var reloaded = Service();
        reloaded.Load();
        Assert.NotNull(reloaded.ReadSection("accessPoints"));
        Assert.Contains("\"icmpMs\": 1000", File.ReadAllText(_file), StringComparison.Ordinal);
    }

    [Fact]
    public void Read_section_returns_a_copy()
    {
        var service = Service();
        service.Load();
        service.SaveSection(new MonitoringSettings(), "workspace", new JsonObject { ["a"] = 1 });

        var copy = (JsonObject)service.ReadSection("workspace")!;
        copy["a"] = 2;
        Assert.Equal(1, service.ReadSection("workspace")!["a"]!.GetValue<int>());
    }

    [Fact]
    public void Monitoring_section_names_are_refused()
    {
        var service = Service();
        Assert.Throws<ArgumentException>(() => service.SaveSection(new MonitoringSettings(), "intervals", new JsonObject()));
        Assert.Throws<ArgumentException>(() => service.ReadSection("adapter"));
    }

    [Fact]
    public void Protected_file_is_not_overwritten_by_a_section_without_confirmation()
    {
        File.WriteAllText(_file, """{ "schemaVersion": 99 }""");
        var service = Service();
        Assert.True(service.Load().IsReadOnly);

        var refused = service.SaveSection(new MonitoringSettings(), "workspace", new JsonObject());
        Assert.False(refused.Success);
        Assert.Contains("Confirm to overwrite", refused.Message, StringComparison.Ordinal);
        Assert.Equal("""{ "schemaVersion": 99 }""", File.ReadAllText(_file));

        Assert.True(service.SaveSection(new MonitoringSettings(), "workspace", new JsonObject(), overwriteProtectedFile: true).Success);
    }

    [Fact]
    public void Damaged_file_has_no_sections()
    {
        File.WriteAllText(_file, "{ not json");
        var service = Service();
        service.Load();
        Assert.Null(service.ReadSection("workspace"));
    }
}

public sealed class AccessPointSessionHistoryTests
{
    private const string A = "00:11:22:00:00:01";
    private const string B = "00:11:22:00:00:02";
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 15, 0, 0, TimeSpan.Zero);

    private static EvaPulse.Core.Models.WifiInfo Wifi(EvaPulse.Core.Models.Reading<int> rssi) => new()
    {
        Status = EvaPulse.Core.Models.WifiStatus.Connected,
        RssiDbm = rssi,
        Channel = EvaPulse.Core.Models.Reading<int>.Measured(104),
        Band = EvaPulse.Core.Models.Reading<EvaPulse.Core.Models.WifiBand>.Measured(EvaPulse.Core.Models.WifiBand.Band5GHz),
        Ssid = EvaPulse.Core.Models.Reading<string>.Measured("EventNet"),
    };

    [Fact]
    public void Associations_and_reads_are_counted_per_bssid()
    {
        var tracker = new RoamingTracker();
        var history = new AccessPointSessionHistory();
        history.Associated(tracker.Observe(A, T0)!);
        history.Read(A, Wifi(EvaPulse.Core.Models.Reading<int>.Measured(-60)), T0);
        history.Associated(tracker.Observe(B, T0.AddSeconds(2))!);
        history.Associated(tracker.Observe(A, T0.AddSeconds(4))!);
        history.Read(A, Wifi(EvaPulse.Core.Models.Reading<int>.Measured(-70)), T0.AddSeconds(4));

        var a = history.Find(A)!;
        Assert.Equal(2, a.Associations);
        Assert.Equal(2, a.Reads);
        Assert.Equal(-60, a.StrongestMeasuredRssi);
        Assert.Equal(-65, a.MeanMeasuredRssi);
        Assert.Equal(T0, a.FirstSeenUtc);
        Assert.Equal(T0.AddSeconds(4), a.LastSeenUtc);
        Assert.Equal(104, a.LastChannel);
        Assert.Equal(1, history.Find(B)!.Associations);
    }

    [Fact]
    public void Estimated_and_missing_rssi_are_never_mixed_with_measured_values()
    {
        var history = new AccessPointSessionHistory();
        history.Read(A, Wifi(EvaPulse.Core.Models.Reading<int>.Estimated(-50, "quality")), T0);
        history.Read(A, Wifi(EvaPulse.Core.Models.Reading<int>.Unavailable("none")), T0.AddSeconds(1));

        var a = history.Find(A)!;
        Assert.Null(a.StrongestMeasuredRssi);
        Assert.Null(a.MeanMeasuredRssi);
        Assert.Equal(-50, a.StrongestEstimatedRssi);
        Assert.Equal(1, a.EstimatedRssiReads);
        Assert.Equal(1, a.MissingRssiReads);
    }

    [Fact]
    public void Disconnections_and_invalid_addresses_add_nothing()
    {
        var history = new AccessPointSessionHistory();
        history.Associated(new AccessPointChange(AccessPointChangeKind.Disconnected, T0, A, null, null));
        history.Read("not a mac", Wifi(EvaPulse.Core.Models.Reading<int>.Measured(-60)), T0);

        Assert.Empty(history.Visits);
    }

    [Fact]
    public void History_is_bounded_and_can_be_cleared()
    {
        var history = new AccessPointSessionHistory();
        for (var i = 0; i < AccessPointSessionHistory.MaximumEntries + 10; i++)
        {
            history.Read($"10:00:00:00:{i / 256:x2}:{i % 256:x2}", Wifi(EvaPulse.Core.Models.Reading<int>.Measured(-60)), T0.AddSeconds(i));
        }

        Assert.Equal(AccessPointSessionHistory.MaximumEntries, history.Visits.Count);
        Assert.Null(history.Find("10:00:00:00:00:00")); // oldest dropped first
        history.Clear();
        Assert.Empty(history.Visits);
    }
}
