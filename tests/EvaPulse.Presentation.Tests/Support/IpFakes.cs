using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.Presentation.Tests.Support;

/// <summary>Sample snapshots for the IP instance tests (documentation / private ranges).</summary>
internal static class Snap4
{
    public static Ipv4Snapshot Dhcp(string adapterId, string address = "192.168.77.37", string gateway = "192.168.77.1", int index = 12) => new()
    {
        AdapterId = adapterId,
        AdapterName = "Ethernet",
        InterfaceIndex = index,
        IsUp = true,
        AddressMode = Ipv4Mode.Automatic,
        DnsMode = Ipv4Mode.Automatic,
        Addresses = [new IpAddressInfo(IPAddress.Parse(address), 24)],
        Gateways = [IPAddress.Parse(gateway)],
        DnsServers = [IPAddress.Parse(gateway), IPAddress.Parse("1.1.1.1")],
        DhcpServer = IPAddress.Parse(gateway),
    };

    public static Ipv4Snapshot Down(string adapterId) => new()
    {
        AdapterId = adapterId,
        AdapterName = "Ethernet",
        InterfaceIndex = 12,
        IsUp = false,
        AddressMode = Ipv4Mode.Automatic,
        DnsMode = Ipv4Mode.Automatic,
    };

    public static Ipv4Snapshot Waiting(string adapterId) => Down(adapterId) with { IsUp = true };

    public static Ipv4Snapshot Apipa(string adapterId) => Waiting(adapterId) with { Addresses = [new IpAddressInfo(IPAddress.Parse("169.254.33.7"), 16)] };
}

/// <summary>Reader whose answer per adapter the test controls. Can hold reads until released (stale-result tests).</summary>
internal sealed class ScriptedIpv4Reader : IIpv4ConfigurationReader
{
    private readonly Dictionary<string, Ipv4Snapshot?> _answers = new(StringComparer.OrdinalIgnoreCase);

    public TaskCompletionSource? Gate { get; set; }

    public int Reads { get; private set; }

    public void Set(string adapterId, Ipv4Snapshot? snapshot)
    {
        lock (_answers)
        {
            _answers[adapterId] = snapshot;
        }
    }

    public Ipv4Snapshot? Read(string adapterId)
    {
        Gate?.Task.Wait(TimeSpan.FromSeconds(5));
        lock (_answers)
        {
            Reads++;
            return _answers.TryGetValue(adapterId, out var s) ? s : null;
        }
    }
}

/// <summary>Writer recording requests; answer scripted; can be held to test concurrent operations.</summary>
internal sealed class ScriptedIpv4Writer : IIpv4ConfigurationWriter
{
    public List<Ipv4ChangeRequest> Requests { get; } = [];

    public Func<Ipv4ChangeRequest, Ipv4ChangeResult>? Answer { get; set; }

    public TaskCompletionSource? Hold { get; set; }

    public async Task<Ipv4ChangeResult> ApplyAsync(Ipv4ChangeRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (Hold is { } hold)
        {
            await hold.Task.ConfigureAwait(true);
        }

        return Answer?.Invoke(request) ?? new Ipv4ChangeResult
        {
            RequestId = request.RequestId,
            Outcome = Ipv4ChangeOutcome.Applied,
            Message = "Applied and read back.",
            Before = Snap4.Dhcp(request.AdapterId),
        };
    }
}

internal sealed class FakeDhcp : IDhcpLeaseControl
{
    public List<bool> Calls { get; } = [];

    public Task<DhcpOperationResult> RenewAsync(string adapterId, string adapterName, bool releaseFirst, CancellationToken cancellationToken)
    {
        Calls.Add(releaseFirst);
        return Task.FromResult(new DhcpOperationResult(true, "Windows reported the request as done.", false));
    }
}

internal sealed class FakeFlusher(bool result = true) : IDnsCacheFlusher
{
    public int Calls { get; private set; }

    public TaskCompletionSource<bool>? Hold { get; set; }

    public async Task<bool> FlushAsync(CancellationToken cancellationToken)
    {
        Calls++;
        return Hold is { } hold ? await hold.Task.ConfigureAwait(true) : result;
    }
}

internal sealed class FakeArp(AddressCheckOutcome outcome) : IAddressConflictProbe
{
    public int Calls { get; private set; }

    public Task<AddressCheck> CheckAsync(string adapterId, IPAddress candidate, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(new AddressCheck(outcome, outcome == AddressCheckOutcome.InUse ? $"{candidate} answered (MAC AA-BB-CC-00-00-09)." : "No device answered."));
    }
}

/// <summary>r5.4.4: ARP whose answer the test sets; can be held to test cancellation.</summary>
internal sealed class ScriptedArp : IAddressConflictProbe
{
    public AddressCheckOutcome Outcome { get; set; } = AddressCheckOutcome.NoAnswer;

    public TaskCompletionSource? Hold { get; set; }

    public int Calls { get; private set; }

    public async Task<AddressCheck> CheckAsync(string adapterId, IPAddress candidate, CancellationToken cancellationToken)
    {
        Calls++;
        if (Hold is { } hold)
        {
            await hold.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
        }

        return new AddressCheck(Outcome, Outcome == AddressCheckOutcome.InUse ? $"{candidate} answered (MAC AA-BB-CC-00-00-09)." : "No device answered.");
    }
}

/// <summary>r5.4.4: TCP connect check with a scripted result per port (default: timed out).</summary>
internal sealed class ScriptedTcp : ITcpReachabilityProbe
{
    public Dictionary<int, TcpReachability> Results { get; } = [];

    public List<TcpReachabilityRequest> Requests { get; } = [];

    public Task<TcpReachability> ConnectAsync(TcpReachabilityRequest request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }

        return Task.FromResult(Results.TryGetValue(request.Port, out var result) ? result : TcpReachability.TimedOut);
    }
}

/// <summary>Builds IP instances on fakes and pumps the UI tick.</summary>
internal sealed class IpWorld
{
    public IpWorld(params NetworkAdapterInfo[] adapters)
    {
        Adapters = adapters.Length == 0 ? [Support.Adapters.Ethernet, Support.Adapters.Wifi] : [.. adapters];
        Services = new IpInstanceServices
        {
            Adapters = () => Adapters,
            AllInterfaces = () => Adapters,
            Gate = Gate,
            Book = Book,
            SaveBook = () => { Saves++; return true; },
            Clock = Clock,
            Time = new ManualTime(),
            Reader = Reader,
            Writer = Writer,
            DnsFlush = new DnsFlushCoordinator(Flusher),
            Dhcp = Dhcp,
            Icmp = Icmp,
            Pulse = Pulse,
            Conflicts = new AddressConflictChecker(Icmp, null, _ => OtherLocal),
            Availability = new AddressAvailabilityChecker(Icmp, Arp, Tcp, _ => OtherLocal),
            Confirm = message =>
            {
                Questions.Add(message);
                return ConfirmAnswer;
            },
            Log = (_, _, message) => Log.Add(message),
            CanUseAdapter = (adapterId, instanceId) => !Instances.Any(i => i.Id != instanceId && string.Equals(i.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase)),
        };
    }

    public List<NetworkAdapterInfo> Adapters { get; }

    public FakeClock Clock { get; } = new();

    /// <summary>Phase 6.4: Pulse Core on the fake clock, scheduled by <see cref="Pump"/> (deterministic).</summary>
    public EvaPulse.Core.Pulse.PulseCore Pulse => _pulse ??= new EvaPulse.Core.Pulse.PulseCore(
        Clock, new ManualTime(), new EvaPulse.Core.Pulse.PulseCoreOptions { ManualScheduling = true }, new DelegatingRoutes(this));

    /// <summary>Phase 6.4: route verdicts seen by Pulse Core (null: not checked, as without a verifier).</summary>
    public EvaPulse.Core.Pulse.RouteVerdict? Route { get; set; }

    private sealed class DelegatingRoutes(IpWorld world) : EvaPulse.Core.Pulse.IRouteVerifier
    {
        public EvaPulse.Core.Pulse.RouteCheck Check(string adapterId, IPAddress? source, IPAddress destination) =>
            world.Route is { } verdict
                ? new EvaPulse.Core.Pulse.RouteCheck(verdict, 3, verdict == EvaPulse.Core.Pulse.RouteVerdict.Mismatch ? 9 : 3, verdict.ToString())
                : EvaPulse.Core.Pulse.RouteCheck.NotChecked;
    }

    private EvaPulse.Core.Pulse.PulseCore? _pulse;

    public ScriptedIpv4Reader Reader { get; } = new();

    public ScriptedArp Arp { get; } = new();

    public ScriptedTcp Tcp { get; } = new();

    public ScriptedIpv4Writer Writer { get; } = new();

    public FakeFlusher Flusher { get; } = new();

    public FakeDhcp Dhcp { get; } = new();

    public AdapterOperationGate Gate { get; } = new();

    public EvaPulse.Core.Ipv4.IpProfileBook Book { get; } = new();

    public int Saves { get; private set; }

    public List<string> Questions { get; } = [];

    public bool ConfirmAnswer { get; set; } = true;

    public List<string> Log { get; } = [];

    public List<IPAddress> OtherLocal { get; } = [];

    public int PingCalls { get; private set; }

    public bool PingReplies { get; set; } = true;

    /// <summary>Phase 6.2.2-a5: the ICMP service fails (monitoring error, not a lost packet).</summary>
    public bool PingThrows { get; set; }

    public List<IpInstanceViewModel> Instances { get; } = [];

    public IpInstanceServices Services { get; }

    public FakeProbe Icmp => _icmp ??= new FakeProbe(ProbeKind.Internet, (request, _) =>
    {
        PingCalls++;
        if (PingThrows)
        {
            throw new InvalidOperationException("ICMP handle unavailable");
        }

        return Task.FromResult(PingReplies ? EvaPulse.Core.Monitoring.ProbeResponse.Success(TimeSpan.FromMilliseconds(9)) : EvaPulse.Core.Monitoring.ProbeResponse.Timeout);
    });

    private FakeProbe? _icmp;

    public IpInstanceViewModel Create(string? adapterId)
    {
        var vm = new IpInstanceViewModel(Guid.NewGuid(), adapterId, Services);
        Instances.Add(vm);
        return vm;
    }

    /// <summary>Advances the monotonic clock and ticks until <paramref name="until"/> holds (background reads complete).</summary>
    public async Task Pump(IpInstanceViewModel vm, Func<bool>? until = null, int maxTicks = 60, TimeSpan? step = null)
    {
        for (var i = 0; i < maxTicks; i++)
        {
            Clock.Elapsed += step ?? TimeSpan.FromMilliseconds(100);
            vm.Tick();
            Pulse.RunDue(); // Phase 6.4: due Pulse Core slots are sent on the fake clock
            await Task.Delay(5).ConfigureAwait(true);
            vm.Tick();
            if (until?.Invoke() == true)
            {
                return;
            }
        }
    }
}
