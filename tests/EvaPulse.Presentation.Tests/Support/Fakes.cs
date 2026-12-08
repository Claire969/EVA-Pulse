using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Settings;
using EvaPulse.Core.Statistics;
using EvaPulse.Presentation;

namespace EvaPulse.Presentation.Tests.Support;

/// <summary>View-model tests use real time and run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ViewModelCollection
{
    public const string Name = "View-model tests (real time)";
}

internal sealed class FakeClock : IMonotonicClock
{
    public TimeSpan Elapsed { get; set; }

    public DateTimeOffset UtcNow { get; set; } = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);
}

/// <summary>Simulated probe: a fixed behaviour, flagged Simulated.</summary>
internal sealed class FakeProbe(ProbeKind kind, Func<ProbeRequest, CancellationToken, Task<ProbeResponse>> behaviour) : IProbe
{
    public ProbeKind Kind { get; } = kind;

    public SampleOrigin Origin => SampleOrigin.Simulated;

    public ValueTask<ProbeResponse> ExecuteAsync(ProbeRequest request, CancellationToken cancellationToken) =>
        new(behaviour(request, cancellationToken));

    public static FakeProbe Responding(ProbeKind kind, double ms = 4) => new(kind, async (_, ct) =>
    {
        await Task.Delay(TimeSpan.FromMilliseconds(ms), ct).ConfigureAwait(false);
        return ProbeResponse.Success(TimeSpan.FromMilliseconds(ms));
    });

    public static IReadOnlyList<IProbe> AllResponding() =>
        [Responding(ProbeKind.Gateway), Responding(ProbeKind.Internet), Responding(ProbeKind.Dns)];
}

internal sealed class FakeNetwork : IAdapterNetworkStateSource
{
    public FakeNetwork(NetworkState initial) => Current = initial;

    public NetworkState Current { get; private set; }

    public string AdapterId => Current.AdapterId;

    public List<string> Selected { get; } = [];

    public event EventHandler<NetworkState>? StateChanged;

    public void SelectAdapter(string adapterId)
    {
        Selected.Add(adapterId);
        Set(Connected(adapterId));
    }

    public void Set(NetworkState state)
    {
        Current = state;
        StateChanged?.Invoke(this, state);
    }

    public static NetworkState Connected(string adapterId = Adapters.WifiId) => new()
    {
        IsConnected = true,
        AdapterId = adapterId,
        AdapterName = "Wi-Fi",
        SourceAddress = IPAddress.Parse("192.168.1.50"),
        Gateway = IPAddress.Parse("192.168.1.1"),
        DnsServers = [IPAddress.Parse("192.168.1.1")],
        InterfaceBindingGuaranteed = true,
    };
}

internal sealed class FakeAdapters(params NetworkAdapterInfo[] adapters) : INetworkAdapterService
{
    public List<NetworkAdapterInfo> Items { get; } = [.. adapters];

    public IReadOnlyList<NetworkAdapterInfo> GetAdapters() => [.. Items];

    public IpConfiguration? GetIpConfiguration(string adapterId) => new()
    {
        IPv4Addresses = [new IpAddressInfo(IPAddress.Parse("192.168.1.50"), 24)],
        Gateways = [IPAddress.Parse("192.168.1.1")],
        DnsServers = [IPAddress.Parse("192.168.1.1")],
        DhcpEnabled = true,
    };
}

internal sealed class FakeWifi : IWirelessInformationService
{
    public WifiInfo GetWifiInfo(string adapterId) => WifiInfo.Unavailable(WifiStatus.NotConnected, "Not connected");
}

/// <summary>Wi-Fi service whose answer the test controls; throws when <see cref="Fail"/> is set.</summary>
internal sealed class ScriptedWifi : IWirelessInformationService
{
    public WifiInfo Answer { get; set; } = WifiInfo.Unavailable(WifiStatus.NotConnected, "Not connected");

    public bool Fail { get; set; }

    public int Reads { get; private set; }

    public WifiInfo GetWifiInfo(string adapterId)
    {
        Reads++;
        return Fail ? throw new InvalidOperationException("WLAN API failure (simulated)") : Answer;
    }
}

internal sealed class FakePublicIp : IPublicIpService
{
    public int Calls { get; private set; }

    public Task<PublicIpResult> LookupAsync(IPAddress? sourceAddress, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(new PublicIpResult(Reading<IPAddress>.Unavailable("test"), null, "test", false));
    }
}

/// <summary>In-memory settings file system.</summary>
internal sealed class MemoryFileSystem : ISettingsFileSystem
{
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool FileExists(string path) => Files.ContainsKey(path);

    public long GetFileLength(string path) => Files[path].Length;

    public string ReadAllText(string path) => Files[path];

    public void WriteAllTextDurable(string path, string contents) => Files.Add(path, contents);

    public void Replace(string source, string destination, string backup)
    {
        Files[backup] = Files[destination];
        Files[destination] = Files[source];
        Files.Remove(source);
    }

    public void Move(string source, string destination)
    {
        Files[destination] = Files[source];
        Files.Remove(source);
    }

    public void Delete(string path) => Files.Remove(path);

    public void CreateDirectory(string path)
    {
    }

    public bool IsDirectoryWritable(string path) => true;
}

internal static class Adapters
{
    public const string WifiId = "{11111111-1111-1111-1111-111111111111}";
    public const string EthernetId = "{22222222-2222-2222-2222-222222222222}";

    public static NetworkAdapterInfo Wifi { get; } = new(WifiId, "Wi-Fi", "Test wireless", AdapterKind.WiFi, true, "AA-BB-CC-00-00-01", 866_000_000, true);

    public static NetworkAdapterInfo Ethernet { get; } = new(EthernetId, "Ethernet", "Test wired", AdapterKind.Ethernet, true, "AA-BB-CC-00-00-02", 1_000_000_000, false);
}

/// <summary>Builds a view model wired to fakes, as the application's composition root does.</summary>
internal sealed class Harness : IAsyncDisposable
{
    public const string SettingsPath = @"C:\EvaPulse\EvaPulse.settings.json";

    public Harness(string? settingsJson = null, NetworkAdapterInfo[]? adapters = null, IReadOnlyList<IProbe>? probes = null, IWirelessInformationService? wifi = null,
        EvaPulse.Core.AccessPoints.IMacVendorStore? vendorStore = null,
        EvaPulse.Core.Ipv4.IIpv4ConfigurationReader? ipv4Reader = null, EvaPulse.Core.Ipv4.IIpv4ConfigurationWriter? ipv4Writer = null,
        string? shipUpdateScript = null)
    {
        if (settingsJson is not null)
        {
            Files.Files[SettingsPath] = settingsJson;
        }

        AdapterService = new FakeAdapters(adapters ?? [Adapters.Wifi]);
        Settings = new SettingsService(new SettingsLocation(SettingsPath, true, true, "Test location"), Files);
        Loaded = Settings.Load();
        var selection = AdapterSelection.Resolve(Loaded.Settings, AdapterService.GetAdapters());
        Network = new FakeNetwork(selection.Adapter is { } a ? FakeNetwork.Connected(a.Id) : NetworkState.Disconnected("none", "None"));
        ViewModel = new MainViewModel(
            new AppServices
            {
                Adapters = AdapterService,
                AllAdapters = AdapterService.GetAdapters,
                Network = Network,
                Wifi = wifi ?? new FakeWifi(),
                PublicIp = PublicIp,
                Probes = probes ?? FakeProbe.AllResponding(),
                Settings = Settings,
                Clock = Clock,
                VendorStore = vendorStore,
                Ipv4Reader = ipv4Reader,
                Ipv4Writer = ipv4Writer,
                ShipUpdateScript = shipUpdateScript,
                Confirm = message =>
                {
                    ConfirmMessages.Add(message);
                    return ConfirmAnswers.Count > 0 ? ConfirmAnswers.Dequeue() : ConfirmAnswer;
                },
            },
            Loaded,
            selection);
    }

    public MemoryFileSystem Files { get; } = new();

    public FakeAdapters AdapterService { get; }

    public SettingsService Settings { get; }

    public SettingsLoadResult Loaded { get; }

    public FakeNetwork Network { get; }

    public FakeClock Clock { get; } = new();

    public FakePublicIp PublicIp { get; } = new();

    public MainViewModel ViewModel { get; }

    public List<string> ConfirmMessages { get; } = [];

    public bool ConfirmAnswer { get; set; }

    /// <summary>Phase 6.2.2: answers used in order before <see cref="ConfirmAnswer"/> (multi-step confirmations).</summary>
    public Queue<bool> ConfirmAnswers { get; } = new();

    /// <summary>Ticks (as the 10 Hz UI timer would) until the condition holds.</summary>
    public async Task<bool> TickUntil(Func<MainViewModel, bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Clock.Elapsed += TimeSpan.FromMilliseconds(100);
            ViewModel.Tick();
            if (condition(ViewModel))
            {
                return true;
            }

            await Task.Delay(20);
        }

        return false;
    }

    public ValueTask DisposeAsync() => ViewModel.DisposeAsync();
}

/// <summary>Deterministic statistics snapshots (one request every 200 ms, fake clock).</summary>
internal static class Snap
{
    public static readonly DateTimeOffset Utc = new(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);

    public static MonitoringContext Context(ProbeKind kind) => kind == ProbeKind.Dns
        ? MonitoringContext.Create(kind, Adapters.WifiId, "Wi-Fi", IPAddress.Parse("192.168.1.50"), "192.168.1.1", true, "example.com")
        : MonitoringContext.Create(kind, Adapters.WifiId, "Wi-Fi", IPAddress.Parse("192.168.1.50"), kind == ProbeKind.Gateway ? "192.168.1.1" : "1.1.1.1", true);

    public static StatisticsSnapshot Stats(ProbeKind kind, params (ProbeOutcome Outcome, double? Ms, int? Rcode)[] results)
    {
        var clock = new FakeClock();
        var context = Context(kind);
        var engine = new StatisticsEngine(context, new StatisticsOptions(), clock);
        long seq = 0;
        foreach (var (outcome, ms, rcode) in results)
        {
            seq++;
            var sent = TimeSpan.FromMilliseconds(200 * seq);
            Assert.True(engine.TryRegisterSent(seq, sent));
            TimeSpan? rtt = ms is { } v ? TimeSpan.FromMilliseconds(v) : null;
            engine.RecordResult(new ProbeResult(context.Id, seq, sent, sent + (rtt ?? TimeSpan.FromSeconds(1)), Utc + sent, outcome, rtt,
                SampleOrigin.Simulated, rcode));
            clock.Elapsed = sent + TimeSpan.FromMilliseconds(150);
        }

        return engine.GetSnapshot();
    }

    public static (ProbeOutcome, double?, int?) Ok(double ms) => (ProbeOutcome.Success, ms, null);

    public static (ProbeOutcome, double?, int?) Timeout() => (ProbeOutcome.Timeout, null, null);

    public static (ProbeOutcome, double?, int?) Local() => (ProbeOutcome.LocalError, null, null);

    public static ProbeSnapshot Probe(ProbeKind kind, StatisticsSnapshot? stats, ProbeRunStatus status = ProbeRunStatus.Active, bool endedContext = false) => new()
    {
        Kind = kind,
        Status = status,
        IdleReason = ProbeIdleReason.None,
        Statistics = stats,
        StatisticsFromEndedContext = endedContext,
        StatisticsEndedAtUtc = endedContext || status == ProbeRunStatus.Stopped ? Utc : null,
        ContextsStarted = stats is null ? 0 : 1,
        MissedSlots = 0,
        AbandonedAttempts = 0,
        ProbeExceptions = 0,
        AbandonedStillRunning = 0,
        SendingSuspended = false,
        SuspendedAttempts = 0,
    };
}
