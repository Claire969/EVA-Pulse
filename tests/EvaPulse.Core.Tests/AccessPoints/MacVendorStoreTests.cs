using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Tests.Settings;

namespace EvaPulse.Core.Tests.AccessPoints;

/// <summary>Phase 6.1 final: first-run MAC vendor database initialization (present / missing / invalid / failed download).</summary>
public sealed class MacVendorStoreTests
{
    private const string Header = "Registry,Assignment,Organization Name,Organization Address\r\n";

    // Small minimums so the samples stay readable; the official minimums are checked separately.
    private static readonly IReadOnlyList<IeeeVendorFile> Listings =
    [
        new("oui.csv", "MA-L", new Uri("https://standards-oui.ieee.org/oui/oui.csv"), 2),
        new("mam.csv", "MA-M", new Uri("https://standards-oui.ieee.org/oui28/mam.csv"), 2),
        new("oui36.csv", "MA-S", new Uri("https://standards-oui.ieee.org/oui36/oui36.csv"), 2),
        new("iab.csv", "IAB", new Uri("https://standards-oui.ieee.org/iab/iab.csv"), 2),
    ];

    private static readonly string App = Path.Combine("root", "EVA Pulse (dev)", "bin");
    private static readonly string Local = Path.Combine("root", "LocalAppData");

    private static string Valid(string file) => file switch
    {
        "oui.csv" => Header + "MA-L,001122,Ruckus Wireless,Somewhere\r\nMA-L,AABBCC,Example Networks,\"Street 1, Town\"\r\n",
        "mam.csv" => Header + "MA-M,DDEEFF0,Example Radio,Somewhere\r\nMA-M,DDEEFF1,Other Radio,Somewhere\r\n",
        "oui36.csv" => Header + "MA-S,DDEEFF123,Tiny Corp,Somewhere\r\nMA-S,DDEEFF124,Small Corp,Somewhere\r\n",
        _ => Header + "IAB,0050C2001,Iab One,Somewhere\r\nIAB,0050C2002,Iab Two,Somewhere\r\n",
    };

    private sealed class FakeDownloader : IVendorFileDownloader
    {
        public Func<Uri, string?> Body { get; set; } = uri => Valid(Path.GetFileName(uri.AbsolutePath));

        public Exception? Fail { get; set; }

        public FakeFileSystem? Files { get; set; }

        public int Calls { get; private set; }

        public List<Uri> Requested { get; } = [];

        public Task DownloadAsync(Uri source, string destinationPath, CancellationToken cancellationToken)
        {
            Calls++;
            Requested.Add(source);
            cancellationToken.ThrowIfCancellationRequested();
            if (Fail is { } e)
            {
                throw e;
            }

            Files!.Files[destinationPath] = Body(source) ?? string.Empty;
            return Task.CompletedTask;
        }
    }

    private static (MacVendorStore Store, FakeFileSystem Files, FakeDownloader Downloader) Create(bool appWritable = true, bool localWritable = true)
    {
        var files = new FakeFileSystem();
        var downloader = new FakeDownloader { Files = files };
        var store = new MacVendorStore(App, Local, files, downloader, TimeProvider.System, Listings);
        if (appWritable)
        {
            files.WritableDirectories.Add(App);
            files.WritableDirectories.Add(store.PrimaryDirectory);
        }

        if (localWritable)
        {
            files.WritableDirectories.Add(store.FallbackDirectory);
        }

        return (store, files, downloader);
    }

    private static void Install(FakeFileSystem files, string directory, params string[] names)
    {
        foreach (var name in names)
        {
            files.Files[Path.Combine(directory, name)] = Valid(name);
        }
    }

    private static readonly string[] All = ["oui.csv", "mam.csv", "oui36.csv", "iab.csv"];

    // ----- Validation ---------------------------------------------------------------------------------------

    [Fact]
    public void Valid_listing_passes_even_with_a_byte_order_mark()
    {
        var check = MacVendorStore.Validate(Listings[0], "﻿" + Valid("oui.csv"));

        Assert.True(check.IsValid, check.Problem);
        Assert.Equal(2, check.Rows);
    }

    [Theory]
    [InlineData("<!DOCTYPE html><html><body>Access denied</body></html>")]
    [InlineData("Assignment,Registry,Organization Name,Organization Address\r\nMA-L,001122,X,Y\r\n")]
    [InlineData("")]
    public void Html_pages_wrong_headers_and_empty_files_are_rejected(string contents)
    {
        var check = MacVendorStore.Validate(Listings[0], contents);

        Assert.False(check.IsValid);
        Assert.NotNull(check.Problem);
    }

    [Fact]
    public void Rows_of_another_registry_are_rejected()
    {
        // mam.csv content saved as oui.csv
        var check = MacVendorStore.Validate(Listings[0], Valid("mam.csv"));

        Assert.False(check.IsValid);
    }

    [Fact]
    public void Truncated_listing_is_rejected()
    {
        var check = MacVendorStore.Validate(Listings[0], Header + "MA-L,001122,Ruckus Wireless,Somewhere\r\n");

        Assert.False(check.IsValid);
        Assert.Contains("incomplete", check.Problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Official_listings_use_https_ieee_addresses_and_realistic_minimums()
    {
        Assert.Equal(4, MacVendorStore.OfficialFiles.Count);
        Assert.All(MacVendorStore.OfficialFiles, f =>
        {
            Assert.Equal(Uri.UriSchemeHttps, f.Url.Scheme);
            Assert.Equal("standards-oui.ieee.org", f.Url.Host);
            Assert.True(f.MinimumRows >= 1000);
        });
        Assert.Equal(MacVendorDatabase.IeeeFileNames, MacVendorStore.OfficialFiles.Select(f => f.FileName));
    }

    // ----- Load ---------------------------------------------------------------------------------------------

    [Fact]
    public void Present_listings_load_as_ready_without_any_download()
    {
        var (store, files, downloader) = Create();
        Install(files, store.PrimaryDirectory, All);

        var result = store.Load();

        Assert.Equal(VendorDataState.Ready, result.State);
        Assert.Equal(store.PrimaryDirectory, result.Directory);
        Assert.Equal("Ruckus", Lookup(result.Database, "00:11:22:44:55:66")!.ShortName);
        Assert.Equal(0, downloader.Calls);
    }

    [Fact]
    public void Missing_listings_report_missing_and_never_download_by_themselves()
    {
        var (store, _, downloader) = Create();

        var result = store.Load();

        Assert.Equal(VendorDataState.Missing, result.State);
        Assert.True(result.Database.IsEmpty);
        Assert.Equal(0, downloader.Calls);
    }

    [Fact]
    public void Invalid_files_are_not_loaded()
    {
        var (store, files, _) = Create();
        foreach (var name in All)
        {
            files.Files[Path.Combine(store.PrimaryDirectory, name)] = "<html>proxy error</html>";
        }

        var result = store.Load();

        Assert.Equal(VendorDataState.Missing, result.State);
        Assert.True(result.Database.IsEmpty);
    }

    [Fact]
    public void Partial_set_loads_what_is_valid_and_reports_incomplete()
    {
        var (store, files, _) = Create();
        Install(files, store.PrimaryDirectory, "oui.csv", "iab.csv");

        var result = store.Load();

        Assert.Equal(VendorDataState.Incomplete, result.State);
        Assert.False(result.Database.IsEmpty);
        Assert.Contains("mam.csv", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Fallback_folder_is_read_when_the_application_folder_has_no_data()
    {
        var (store, files, _) = Create(appWritable: false);
        Install(files, store.FallbackDirectory, All);

        var result = store.Load();

        Assert.Equal(VendorDataState.Ready, result.State);
        Assert.Equal(store.FallbackDirectory, result.Directory);
    }

    [Fact]
    public void Unreadable_files_do_not_throw()
    {
        var (store, files, _) = Create();
        Install(files, store.PrimaryDirectory, All);
        files.FailOnRead = new UnauthorizedAccessException("denied");

        var result = store.Load();

        Assert.Equal(VendorDataState.Missing, result.State);
    }

    // ----- Download -----------------------------------------------------------------------------------------

    [Fact]
    public async Task Download_installs_validated_listings_next_to_the_executable()
    {
        var (store, files, downloader) = Create();
        var steps = new List<string>();

        var result = await store.DownloadAsync(new SyncProgress(steps), CancellationToken.None);

        Assert.Equal(VendorDataState.Ready, result.State);
        Assert.Equal(store.PrimaryDirectory, result.Directory);
        Assert.Equal(4, downloader.Calls);
        Assert.All(All, name => Assert.True(files.FileExists(Path.Combine(store.PrimaryDirectory, name))));
        Assert.True(files.FileExists(Path.Combine(store.PrimaryDirectory, "SOURCE.txt")));
        Assert.DoesNotContain(files.Files.Keys, k => k.EndsWith(MacVendorStore.TemporarySuffix, StringComparison.Ordinal));
        Assert.False(result.Database.IsEmpty);
        Assert.Contains(steps, s => s.Contains("oui.csv", StringComparison.Ordinal));
        Assert.Equal(VendorDataState.Ready, store.Load().State); // next launch: no download needed
    }

    [Fact]
    public async Task Only_the_public_listing_addresses_are_requested()
    {
        var (store, _, downloader) = Create();

        await store.DownloadAsync(null, CancellationToken.None);

        Assert.Equal(MacVendorStore.OfficialFiles.Select(f => f.Url), downloader.Requested);
        Assert.All(downloader.Requested, u => Assert.True(string.IsNullOrEmpty(u.Query)));
    }

    [Fact]
    public async Task Read_only_application_folder_uses_the_documented_fallback()
    {
        var (store, files, _) = Create(appWritable: false);

        var result = await store.DownloadAsync(null, CancellationToken.None);

        Assert.Equal(VendorDataState.Ready, result.State);
        Assert.Equal(store.FallbackDirectory, result.Directory);
        Assert.True(files.FileExists(Path.Combine(store.FallbackDirectory, "oui.csv")));
        Assert.Contains("Clearcomputing", store.FallbackDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_writable_folder_fails_clearly()
    {
        var (store, _, downloader) = Create(appWritable: false, localWritable: false);

        var result = await store.DownloadAsync(null, CancellationToken.None);

        Assert.Equal(VendorDataState.Failed, result.State);
        Assert.Contains("writable", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, downloader.Calls);
    }

    [Fact]
    public async Task Failed_download_keeps_existing_valid_data_and_leaves_no_temporary_files()
    {
        var (store, files, downloader) = Create();
        Install(files, store.PrimaryDirectory, All);
        var before = files.Files[Path.Combine(store.PrimaryDirectory, "oui.csv")];
        downloader.Fail = new HttpRequestException("offline");

        var result = await store.DownloadAsync(null, CancellationToken.None);

        Assert.Equal(VendorDataState.Failed, result.State);
        Assert.Contains("Retry", result.Message, StringComparison.Ordinal);
        Assert.False(result.Database.IsEmpty); // the installed data is still used
        Assert.Equal(before, files.Files[Path.Combine(store.PrimaryDirectory, "oui.csv")]);
        Assert.DoesNotContain(files.Files.Keys, k => k.EndsWith(MacVendorStore.TemporarySuffix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invalid_download_never_replaces_existing_files()
    {
        var (store, files, downloader) = Create();
        Install(files, store.PrimaryDirectory, All);
        var snapshot = All.ToDictionary(n => n, n => files.Files[Path.Combine(store.PrimaryDirectory, n)]);

        // The third file comes back as an HTML error page: nothing at all is replaced, not even the first two.
        downloader.Body = uri => uri.AbsolutePath.EndsWith("oui36.csv", StringComparison.Ordinal)
            ? "<html>503</html>"
            : Valid(Path.GetFileName(uri.AbsolutePath)).Replace("Ruckus Wireless", "Changed Name", StringComparison.Ordinal);

        var result = await store.DownloadAsync(null, CancellationToken.None);

        Assert.Equal(VendorDataState.Failed, result.State);
        Assert.Contains("oui36.csv", result.Message, StringComparison.Ordinal);
        Assert.All(All, n => Assert.Equal(snapshot[n], files.Files[Path.Combine(store.PrimaryDirectory, n)]));
        Assert.Equal("Ruckus", Lookup(result.Database, "00:11:22:44:55:66")!.ShortName);
    }

    [Fact]
    public async Task Failed_first_run_stays_unknown_without_crashing()
    {
        var (store, _, downloader) = Create();
        downloader.Fail = new HttpRequestException("No such host is known.");

        var result = await store.DownloadAsync(null, CancellationToken.None);

        Assert.Equal(VendorDataState.Failed, result.State);
        Assert.True(result.Database.IsEmpty);
    }

    [Fact]
    public async Task Cancellation_and_timeout_are_reported_differently()
    {
        var (store, _, downloader) = Create();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var byUser = await store.DownloadAsync(null, cancelled.Token);
        downloader.Fail = new TaskCanceledException("HttpClient.Timeout");
        var timedOut = await store.DownloadAsync(null, CancellationToken.None);

        Assert.Contains("cancelled", byUser.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timed out", timedOut.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ----- Directory enrichment -----------------------------------------------------------------------------

    [Fact]
    public void Loaded_database_resolves_unknown_records_and_keeps_aliases()
    {
        var directory = new AccessPointDirectory(MacVendorDatabase.Empty);
        var now = DateTimeOffset.UtcNow;
        directory.Observe("00:11:22:00:00:01", "EventNet", now);
        directory.Observe("00:11:22:00:00:02", "EventNet", now);
        directory.SetAlias("00:11:22:00:00:02", "Cantine");

        var (store, files, _) = Create();
        Install(files, store.PrimaryDirectory, All);
        directory.UseVendors(store.Load().Database);

        Assert.Equal("Ruckus", directory.Find("00:11:22:00:00:01")!.Vendor);
        Assert.Equal("Cantine", directory.Find("00:11:22:00:00:02")!.DisplayName);
        Assert.Equal("Ruckus", directory.Find("00:11:22:00:00:02")!.Vendor);
    }

    [Fact]
    public void Records_left_unknown_by_an_incomplete_database_are_resolved_later()
    {
        var (store, files, _) = Create();
        Install(files, store.PrimaryDirectory, "iab.csv", "mam.csv", "oui36.csv"); // no oui.csv yet
        var directory = new AccessPointDirectory(store.Load().Database);
        directory.Observe("00:11:22:00:00:01", "EventNet", DateTimeOffset.UtcNow);
        Assert.Equal(VendorNames.Unknown, directory.Find("00:11:22:00:00:01")!.Vendor);

        Install(files, store.PrimaryDirectory, "oui.csv");
        directory.UseVendors(store.Load().Database);

        Assert.Equal("Ruckus", directory.Find("00:11:22:00:00:01")!.Vendor);
    }

    private static MacVendor? Lookup(MacVendorDatabase database, string mac) =>
        MacAddress.TryParse(mac, out var address) ? database.Lookup(address) : null;

    /// <summary>Synchronous IProgress (Progress&lt;T&gt; posts asynchronously).</summary>
    private sealed class SyncProgress(List<string> steps) : IProgress<string>
    {
        public void Report(string value) => steps.Add(value);
    }
}
