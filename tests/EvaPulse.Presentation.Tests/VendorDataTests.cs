using EvaPulse.Core.AccessPoints;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>Phase 6.1 final: first-run manufacturer database banner.</summary>
public sealed class VendorDataTests
{
    private sealed class FakeStore : IMacVendorStore
    {
        public string PrimaryDirectory => "MacVendors";

        public VendorDataResult LoadResult { get; set; } = new(VendorDataState.Missing, MacVendorDatabase.Empty, null, "Manufacturer database not installed.");

        public VendorDataResult DownloadResult { get; set; } = new(VendorDataState.Ready, Ap.Vendors(), "MacVendors", "Installed.");

        public int Loads { get; private set; }

        public int Downloads { get; private set; }

        public VendorDataResult Load()
        {
            Loads++;
            return LoadResult;
        }

        public Task<VendorDataResult> DownloadAsync(IProgress<string>? progress, CancellationToken cancellationToken)
        {
            Downloads++;
            progress?.Report("Downloading oui.csv (1/4)…");
            return Task.FromResult(DownloadResult);
        }
    }

    private static (VendorDataViewModel ViewModel, FakeStore Store, List<MacVendorDatabase> Used) Create()
    {
        var store = new FakeStore();
        var used = new List<MacVendorDatabase>();
        return (new VendorDataViewModel(store, used.Add), store, used);
    }

    [Fact]
    public async Task Missing_data_offers_the_download_with_a_clear_notice_and_downloads_nothing()
    {
        var (vm, store, used) = Create();

        await vm.StartAsync();

        Assert.Equal(VendorDataState.Missing, vm.State);
        Assert.True(vm.IsBannerVisible);
        Assert.True(vm.CanDownload);
        Assert.Contains("IEEE", vm.Message, StringComparison.Ordinal);
        Assert.Contains("no MAC address or BSSID is sent", vm.Message, StringComparison.Ordinal);
        Assert.Equal(0, store.Downloads);
        Assert.True(Assert.Single(used).IsEmpty); // AP names fall back to "Unknown AP"
    }

    [Fact]
    public async Task Present_data_loads_silently()
    {
        var (vm, store, used) = Create();
        store.LoadResult = new VendorDataResult(VendorDataState.Ready, Ap.Vendors(), "MacVendors", "Ready.");

        await vm.StartAsync();

        Assert.Equal(VendorDataState.Ready, vm.State);
        Assert.False(vm.IsBannerVisible);
        Assert.False(Assert.Single(used).IsEmpty);
        Assert.Equal(0, store.Downloads);
    }

    [Fact]
    public async Task Download_hands_the_new_database_over_and_hides_the_banner()
    {
        var (vm, store, used) = Create();
        await vm.StartAsync();

        await vm.DownloadCommand.ExecuteAsync();

        Assert.Equal(1, store.Downloads);
        Assert.Equal(VendorDataState.Ready, vm.State);
        Assert.False(vm.IsBannerVisible);
        Assert.Equal(2, used.Count);
        Assert.False(used[^1].IsEmpty);
    }

    [Fact]
    public async Task Failed_download_offers_retry_and_keeps_the_banner()
    {
        var (vm, store, _) = Create();
        store.DownloadResult = new VendorDataResult(VendorDataState.Failed, MacVendorDatabase.Empty, null, "Download failed (offline). Retry.");
        var statuses = new List<string>();
        vm.StatusChanged += (_, m) => statuses.Add(m);
        await vm.StartAsync();

        await vm.DownloadCommand.ExecuteAsync();

        Assert.Equal(VendorDataState.Failed, vm.State);
        Assert.True(vm.IsBannerVisible);
        Assert.Equal("_Retry", vm.DownloadLabel);
        Assert.True(vm.DownloadCommand.CanExecute(null));
        Assert.Contains(statuses, s => s.Contains("offline", StringComparison.Ordinal));

        store.DownloadResult = new VendorDataResult(VendorDataState.Ready, Ap.Vendors(), "MacVendors", "Installed.");
        await vm.DownloadCommand.ExecuteAsync();
        Assert.Equal(VendorDataState.Ready, vm.State);
    }

    [Fact]
    public async Task Not_now_hides_for_the_session_and_the_module_menu_shows_it_again()
    {
        var (vm, _, _) = Create();
        await vm.StartAsync();

        vm.DismissCommand.Execute(null);
        Assert.False(vm.IsBannerVisible);

        vm.ShowCommand.Execute(null);
        Assert.True(vm.IsBannerVisible);
    }

    [Fact]
    public async Task Without_a_store_nothing_is_offered()
    {
        var used = new List<MacVendorDatabase>();
        var vm = new VendorDataViewModel(null, used.Add);

        await vm.StartAsync();

        Assert.False(vm.IsBannerVisible);
        Assert.False(vm.CanDownload);
        Assert.Empty(used);
    }

    [Fact]
    public async Task Main_view_model_enriches_unknown_access_points_when_the_database_arrives()
    {
        var store = new FakeStore();
        await using var harness = new Support.Harness(vendorStore: store);
        var vm = harness.ViewModel;
        vm.AccessPoint.Update(Ap.Connected(Ap.RuckusA), true);
        Assert.StartsWith("Unknown AP", vm.AccessPoint.DisplayName, StringComparison.Ordinal);

        await vm.VendorData.StartAsync();
        await vm.VendorData.DownloadCommand.ExecuteAsync();

        Assert.Equal("Ruckus AP 01", vm.AccessPoint.DisplayName);
    }

    [Fact]
    public async Task Module_menu_entry_reopens_the_banner()
    {
        await using var harness = new Support.Harness(vendorStore: new FakeStore());
        var vm = harness.ViewModel;
        await vm.VendorData.StartAsync();
        vm.VendorData.DismissCommand.Execute(null);

        vm.AccessPoint.ShowVendorDatabaseCommand.Execute(null);

        Assert.True(vm.VendorData.IsBannerVisible);
    }
}
