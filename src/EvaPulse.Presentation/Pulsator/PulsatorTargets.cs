using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Pulse;

namespace EvaPulse.Presentation.Pulsator;

/// <summary>How one probe's target is currently known (for its state text).</summary>
public enum PulsatorTargetStatus
{
    /// <summary>Known: <see cref="PulsatorTarget.Address"/> is the address to probe.</summary>
    Ready,

    /// <summary>Host name being resolved through the interface.</summary>
    Resolving,

    /// <summary>Upstream route discovery running.</summary>
    Discovering,

    /// <summary>Not known (no gateway, nothing discovered, name not resolved…): nothing sent, never a loss.</summary>
    Unavailable,
}

/// <summary>A probe's resolved target and how it was obtained.</summary>
/// <param name="Status">Status.</param>
/// <param name="Address">IPv4 address to probe (Ready only).</param>
/// <param name="Note">Short explanation (UI text): "auto", "route", "observed hop at TTL 3", the reason when unavailable…</param>
public sealed record PulsatorTarget(PulsatorTargetStatus Status, string? Address, string Note)
{
    public static PulsatorTarget Ready(string address, string note) => new(PulsatorTargetStatus.Ready, address, note);

    public static PulsatorTarget Unavailable(string reason) => new(PulsatorTargetStatus.Unavailable, null, reason);
}

/// <summary>The interface context the targets depend on (a change restarts resolution / discovery).</summary>
public sealed record PulsatorContextKey(string AdapterId, string Source, int? InterfaceIndex);

/// <summary>
/// 6.5-m2 — target resolution of one Pulsator: the gateway of Windows' route from this interface (several gateways /
/// metrics: Windows' own choice, never the first entry), host names resolved through the interface's own DNS server,
/// and bounded upstream discovery. Resolution and discovery start only while monitoring is active (Play, or a context
/// change while running, debounced; or an explicit Rediscover) — never from opening, viewing or idle polling. Stale or
/// cancelled results never replace the current ones. Driven by the Pulsator's UI tick; work runs in the background.
/// </summary>
public sealed class PulsatorTargets : IDisposable
{
    /// <summary>A context or target change waits this long before a new discovery (unstable networks send nothing).</summary>
    public static readonly TimeSpan DiscoveryDebounce = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(2);

    private readonly PulsatorServices _services;
    private readonly IMonotonicClock _clock;
    private readonly Dictionary<string, Task<IPAddress?>> _resolving = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IPAddress?> _resolved = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _cts = new();
    private string? _routeKey;
    private RouteCheck? _route;
    private string? _discoveryKey;
    private Task<UpstreamDiscoveryResult>? _discovery;
    private string? _discoveredKey;
    private UpstreamDiscoveryResult? _discovered;
    private TimeSpan? _discoveryDue;
    private string? _lastWantedDiscovery;
    private bool _firstDiscovery = true;

    public PulsatorTargets(PulsatorServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _clock = services.Pulse.Clock;
    }

    /// <summary>Discovery runs started (diagnostics, tests).</summary>
    public int DiscoveryRuns { get; private set; }

    /// <summary>Resolutions started (diagnostics, tests).</summary>
    public int Resolutions { get; private set; }

    /// <summary>The last discovery outcome for the current context (null: none yet).</summary>
    public UpstreamDiscoveryResult? Discovery => _discovered;

    /// <summary>
    /// Stop / dispose: cancels resolution and discovery, forgets their results (the next Play resolves and discovers
    /// again for the then-current context). Late results are ignored.
    /// </summary>
    public void Reset()
    {
        _cts.Cancel();
        _cts.Dispose();
        _cts = new CancellationTokenSource();
        _resolving.Clear();
        _resolved.Clear();
        _routeKey = null;
        _route = null;
        _discoveryKey = null;
        _discovery = null;
        _discoveredKey = null;
        _discovered = null;
        _discoveryDue = null;
        _lastWantedDiscovery = null;
        _firstDiscovery = true;
    }

    /// <summary>Explicit "Rediscover": the next tick runs a new discovery for the current context (no debounce).</summary>
    public void Rediscover()
    {
        _discoveredKey = null;
        _discovered = null;
        _discoveryDue = _clock.Elapsed;
    }

    /// <summary>Collects finished background work (call once per tick, on the UI thread).</summary>
    public void Collect()
    {
        foreach (var (key, task) in _resolving.Where(p => p.Value.IsCompleted).ToArray())
        {
            _resolving.Remove(key);
            _resolved[key] = task.IsCompletedSuccessfully ? task.Result : null;
        }

        if (_discovery is { IsCompleted: true } done)
        {
            _discovery = null;
            if (done.IsCompletedSuccessfully && done.Result.Outcome != UpstreamDiscoveryOutcome.Cancelled)
            {
                _discoveredKey = _discoveryKey; // only the run of the current key reaches here (others are cancelled and dropped)
                _discovered = done.Result;
            }

            _discoveryKey = null;
        }
    }

    /// <summary>The probe's target for the current context; may start resolution or discovery when <paramref name="active"/>.</summary>
    public PulsatorTarget Resolve(PulsatorSlotConfig config, PulsatorContextKey? context, Ipv4Snapshot? snapshot, bool active, PulsatorTarget? internet, PulsatorTarget? gateway)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.Target is { } manual)
        {
            return config.IsHostNameTarget ? Name(manual, context, snapshot, active) : PulsatorTarget.Ready(manual, "manual");
        }

        return config.Kind switch
        {
            PulsatorSlotKind.Internet => PulsatorTarget.Ready(PulsatorSlotConfig.DefaultInternetTarget, "auto"),
            PulsatorSlotKind.Gateway when config.Protocol == ProbeProtocol.Dns =>
                snapshot?.DnsServers.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) is { } dns
                    ? PulsatorTarget.Ready(dns.ToString(), "auto: interface DNS server")
                    : PulsatorTarget.Unavailable("no DNS server on this interface (set a manual resolver)"),
            PulsatorSlotKind.Gateway => Gateway(context, snapshot, internet),
            _ when config.Protocol == ProbeProtocol.Dns => PulsatorTarget.Unavailable("a DNS check of the upstream hop needs a manual resolver"),
            _ => Upstream(context, active, internet, gateway),
        };
    }

    /// <summary>
    /// The gateway Windows selects for this interface's traffic towards the Internet target (GetBestRoute2 next hop);
    /// without a route check, the interface's only gateway; several gateways and no route check → unavailable.
    /// </summary>
    private PulsatorTarget Gateway(PulsatorContextKey? context, Ipv4Snapshot? snapshot, PulsatorTarget? internet)
    {
        var gateways = snapshot?.Gateways.Where(g => g.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).ToArray() ?? [];
        if (context is not null && _services.Routes is { } routes && internet is { Status: PulsatorTargetStatus.Ready, Address: { } dest }
            && IPAddress.TryParse(context.Source, out var source) && IPAddress.TryParse(dest, out var destination))
        {
            var key = $"{context.AdapterId}|{context.Source}|{dest}|{string.Join(',', gateways.Select(g => g.ToString()))}";
            if (key != _routeKey)
            {
                _routeKey = key;
                _route = routes.Check(context.AdapterId, source, destination); // read-only route lookup, sends nothing
            }

            if (_route is { Verdict: RouteVerdict.Matched, NextHop: { } hop })
            {
                return PulsatorTarget.Ready(hop.ToString(), gateways.Length > 1 ? "auto: gateway of Windows' route" : "auto");
            }
        }

        return gateways.Length switch
        {
            1 => PulsatorTarget.Ready(gateways[0].ToString(), "auto"),
            0 => PulsatorTarget.Unavailable("no gateway on this interface (set a manual target)"),
            _ => PulsatorTarget.Unavailable("several gateways and Windows' route could not be read (set a manual target)"),
        };
    }

    private PulsatorTarget Name(string name, PulsatorContextKey? context, Ipv4Snapshot? snapshot, bool active)
    {
        var server = snapshot?.DnsServers.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
        if (context is null || !IPAddress.TryParse(context.Source, out var source))
        {
            return PulsatorTarget.Unavailable("waiting for an IPv4 address to resolve " + name);
        }

        if (server is null)
        {
            return PulsatorTarget.Unavailable($"no DNS server on this interface to resolve {name}");
        }

        var key = $"{context.AdapterId}|{context.Source}|{server}|{name}";
        if (_resolved.TryGetValue(key, out var address))
        {
            return address is null
                ? PulsatorTarget.Unavailable($"{name} was not resolved through this interface")
                : PulsatorTarget.Ready(address.ToString(), $"{name} → {address}");
        }

        if (!_resolving.ContainsKey(key) && active && _services.Resolver is { } resolver)
        {
            Resolutions++;
            var request = new HostResolveRequest(context.AdapterId, context.InterfaceIndex, source, server, name, ResolveTimeout);
            var token = _cts.Token;
            _resolving[key] = Task.Run(() => resolver.ResolveAsync(request, token), token);
        }

        return _resolving.ContainsKey(key)
            ? new PulsatorTarget(PulsatorTargetStatus.Resolving, null, $"resolving {name} through this interface…")
            : PulsatorTarget.Unavailable(_services.Resolver is null ? "host names cannot be resolved here" : $"{name}: resolved when monitoring runs");
    }

    private PulsatorTarget Upstream(PulsatorContextKey? context, bool active, PulsatorTarget? internet, PulsatorTarget? gateway)
    {
        if (_services.Hops is null)
        {
            return PulsatorTarget.Unavailable("route discovery is not available here (set a manual target)");
        }

        if (context is null || !IPAddress.TryParse(context.Source, out var source))
        {
            return PulsatorTarget.Unavailable("waiting for an IPv4 address");
        }

        if (internet is not { Status: PulsatorTargetStatus.Ready, Address: { } dest } || !IPAddress.TryParse(dest, out var destination))
        {
            return PulsatorTarget.Unavailable("the Internet target is not known yet");
        }

        IPAddress? gatewayAddress = gateway is { Status: PulsatorTargetStatus.Ready, Address: { } g } && IPAddress.TryParse(g, out var parsed) ? parsed : null;
        var key = $"{context.AdapterId}|{context.Source}|{gatewayAddress}|{dest}";
        if (_discoveredKey == key && _discovered is { } result)
        {
            return result.Outcome == UpstreamDiscoveryOutcome.Found && result.Hop is { } hop
                ? PulsatorTarget.Ready(hop.ToString(), $"auto: observed hop (TTL {result.Ttl}) — not proof of the provider")
                : PulsatorTarget.Unavailable(result.Detail);
        }

        if (_discoveryKey == key && _discovery is not null)
        {
            return new PulsatorTarget(PulsatorTargetStatus.Discovering, null, "discovering the upstream hop…");
        }

        if (_discovery is not null)
        {
            CancelDiscovery(); // the context changed: the running discovery is stale
        }

        // A new context: debounce (the first discovery after Play starts at once); nothing starts while not active.
        if (key != _lastWantedDiscovery)
        {
            _lastWantedDiscovery = key;
            _discoveryDue = _firstDiscovery ? _clock.Elapsed : _clock.Elapsed + DiscoveryDebounce;
        }

        if (!active)
        {
            return PulsatorTarget.Unavailable("discovered when monitoring runs");
        }

        if (_discoveryDue is { } due && _clock.Elapsed >= due)
        {
            _discoveryDue = null;
            _firstDiscovery = false;
            DiscoveryRuns++;
            _discoveryKey = key;
            var token = _cts.Token;
            var hops = _services.Hops;
            var routes = _services.Routes;
            var options = _services.Discovery;
            var adapterId = context.AdapterId;
            _discovery = Task.Run(() => UpstreamDiscovery.RunAsync(hops, routes, adapterId, source, gatewayAddress, destination, options, token), token);
            return new PulsatorTarget(PulsatorTargetStatus.Discovering, null, "discovering the upstream hop…");
        }

        return new PulsatorTarget(PulsatorTargetStatus.Discovering, null, "waiting for the network to settle before discovery…");
    }

    private void CancelDiscovery()
    {
        _cts.Cancel();
        _cts.Dispose();
        _cts = new CancellationTokenSource();
        _discovery = null;
        _discoveryKey = null;
        _resolving.Clear(); // their token was cancelled too: they will be started again when needed
    }

    public void Dispose()
    {
        Reset();
        _cts.Dispose();
    }
}
