using System.Collections.Concurrent;
using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Core.Tests.Support;

/// <summary>Timing-sensitive engine tests run one at a time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingCollection
{
    public const string Name = "Timing-sensitive monitoring tests";
}

/// <summary>
/// Simulated probe. Every response it produces is flagged <see cref="SampleOrigin.Simulated"/>.
/// Tracks calls and concurrency so tests can verify bounds and resource release.
/// </summary>
internal sealed class SimulatedProbe : IProbe
{
    private readonly Func<ProbeRequest, CancellationToken, Task<ProbeResponse>> _behavior;
    private int _calls;
    private int _active;
    private int _maxActive;

    public SimulatedProbe(ProbeKind kind, Func<ProbeRequest, CancellationToken, Task<ProbeResponse>> behavior)
    {
        Kind = kind;
        _behavior = behavior;
    }

    public ProbeKind Kind { get; }

    public SampleOrigin Origin => SampleOrigin.Simulated;

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>Probe calls currently executing.</summary>
    public int Active => Volatile.Read(ref _active);

    public int MaxActive => Volatile.Read(ref _maxActive);

    public ConcurrentQueue<ProbeRequest> Requests { get; } = new();

    public async ValueTask<ProbeResponse> ExecuteAsync(ProbeRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Requests.Enqueue(request);
        var active = Interlocked.Increment(ref _active);
        int observed;
        while (active > (observed = Volatile.Read(ref _maxActive)))
        {
            Interlocked.CompareExchange(ref _maxActive, active, observed);
        }

        try
        {
            return await _behavior(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    /// <summary>Healthy target answering after <paramref name="latencyMs"/>.</summary>
    public static SimulatedProbe Responding(ProbeKind kind, double latencyMs = 5) =>
        new(kind, async (_, ct) =>
        {
            var latency = TimeSpan.FromMilliseconds(latencyMs);
            await Task.Delay(latency, ct).ConfigureAwait(false);
            return ProbeResponse.Success(latency);
        });

    /// <summary>Target that never answers; the probe reports a timeout at the request timeout (well-behaved).</summary>
    public static SimulatedProbe Silent(ProbeKind kind) =>
        new(kind, async (request, ct) =>
        {
            await Task.Delay(request.Timeout, ct).ConfigureAwait(false);
            return ProbeResponse.Timeout;
        });

    /// <summary>Probe that ignores the request timeout but honours cancellation.</summary>
    public static SimulatedProbe Hanging(ProbeKind kind) =>
        new(kind, async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            throw new InvalidOperationException("Unreachable.");
        });

    /// <summary>Misbehaving probe: never completes and ignores cancellation.</summary>
    public static SimulatedProbe NeverCompleting(ProbeKind kind) =>
        new(kind, (_, _) => new TaskCompletionSource<ProbeResponse>().Task);

    /// <summary>Returns the given response immediately.</summary>
    public static SimulatedProbe Returning(ProbeKind kind, ProbeResponse response) =>
        new(kind, (_, _) => Task.FromResult(response));

    /// <summary>Throws instead of returning.</summary>
    public static SimulatedProbe Throwing(ProbeKind kind) =>
        new(kind, (_, _) => Task.FromException<ProbeResponse>(new InvalidOperationException("Simulated probe failure.")));
}

/// <summary>Controllable network state source.</summary>
internal sealed class FakeNetwork : INetworkStateSource
{
    public FakeNetwork(NetworkState initial) => Current = initial;

    public NetworkState Current { get; private set; }

    public int SubscriberCount => StateChanged?.GetInvocationList().Length ?? 0;

    public event EventHandler<NetworkState>? StateChanged;

    public void Set(NetworkState state)
    {
        Current = state;
        StateChanged?.Invoke(this, state);
    }

    public static NetworkState Connected(
        string adapterId = "wifi-1",
        string? gateway = "192.168.1.1",
        string? dns = "192.168.1.1",
        string source = "192.168.1.50") => new()
        {
            IsConnected = true,
            AdapterId = adapterId,
            AdapterName = "Wi-Fi",
            SourceAddress = IPAddress.Parse(source),
            Gateway = gateway is null ? null : IPAddress.Parse(gateway),
            DnsServers = dns is null ? [] : [IPAddress.Parse(dns)],
            InterfaceBindingGuaranteed = true,
        };

    public static NetworkState Disconnected(string adapterId = "wifi-1") => NetworkState.Disconnected(adapterId, "Wi-Fi");
}

/// <summary>A full set of three probes.</summary>
internal sealed class ProbeSet
{
    public ProbeSet(SimulatedProbe? gateway = null, SimulatedProbe? internet = null, SimulatedProbe? dns = null)
    {
        Gateway = gateway ?? SimulatedProbe.Responding(ProbeKind.Gateway);
        Internet = internet ?? SimulatedProbe.Responding(ProbeKind.Internet);
        Dns = dns ?? SimulatedProbe.Responding(ProbeKind.Dns);
    }

    public SimulatedProbe Gateway { get; }

    public SimulatedProbe Internet { get; }

    public SimulatedProbe Dns { get; }

    public IEnumerable<IProbe> All => [Gateway, Internet, Dns];

    public SimulatedProbe this[ProbeKind kind] => kind switch
    {
        ProbeKind.Gateway => Gateway,
        ProbeKind.Internet => Internet,
        _ => Dns,
    };
}

/// <remarks>Not named "Monitor" to avoid a clash with System.Threading.Monitor.</remarks>
internal static class EngineTest
{
    /// <summary>Fastest settings the specification allows: 100 ms ICMP, 500 ms DNS, 300 ms timeout.</summary>
    public static MonitoringSettings FastSettings => new()
    {
        IcmpInterval = TimeSpan.FromMilliseconds(100),
        DnsInterval = TimeSpan.FromMilliseconds(500),
        ProbeTimeout = TimeSpan.FromMilliseconds(300),
    };

    /// <summary>Polls a condition (real time) until it holds or the timeout elapses.</summary>
    public static async Task<bool> Eventually(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(10);
        }

        return condition();
    }
}
