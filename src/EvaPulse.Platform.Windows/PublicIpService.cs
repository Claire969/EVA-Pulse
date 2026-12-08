using System.Net;
using System.Net.Sockets;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// Optional public IP lookup over HTTPS (api.ipify.org, approved). Disabled by default in settings.
/// Never polls by itself: it runs only when the application asks, results are cached for
/// 5 minutes, and the remote service is never called more than once every 30 seconds.
/// No telemetry: the request carries no identifier and no data about the user.
/// </summary>
public sealed class PublicIpService : IPublicIpService
{
    public static readonly Uri DefaultEndpoint = new("https://api.ipify.org/");
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(3);
    private const int MaxResponseLength = 64;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Uri _endpoint;
    private readonly Func<IPAddress?, HttpMessageHandler> _handlerFactory;
    private readonly TimeProvider _time;
    private PublicIpResult? _cached;
    private IPAddress? _cachedSource;
    private DateTimeOffset? _lastAttempt;

    public PublicIpService()
        : this(DefaultEndpoint, CreateBoundHandler, TimeProvider.System)
    {
    }

    /// <summary>For tests: fake handler and clock.</summary>
    internal PublicIpService(Uri endpoint, Func<IPAddress?, HttpMessageHandler> handlerFactory, TimeProvider time)
    {
        _endpoint = endpoint;
        _handlerFactory = handlerFactory;
        _time = time;
    }

    public async Task<PublicIpResult> LookupAsync(IPAddress? sourceAddress, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            var sameSource = Equals(sourceAddress, _cachedSource);

            if (_cached is { RetrievedAtUtc: { } retrieved } cached && sameSource && now - retrieved < CacheLifetime)
            {
                return cached with { FromCache = true };
            }

            if (_lastAttempt is { } last && now - last < MinimumInterval)
            {
                return sameSource && _cached is not null
                    ? _cached with { FromCache = true }
                    : new PublicIpResult(Reading<IPAddress>.Unavailable("Lookup postponed (at most one request every 30 s)"), null, Note(sourceAddress), true);
            }

            _lastAttempt = now;
            var result = await QueryAsync(sourceAddress, cancellationToken).ConfigureAwait(false);
            _cached = result;
            _cachedSource = sourceAddress;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PublicIpResult> QueryAsync(IPAddress? source, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            using var handler = _handlerFactory(source);
            using var client = new HttpClient(handler, disposeHandler: false);
            using var response = await client.GetAsync(_endpoint, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Failed(source, $"Public IP service answered HTTP {(int)response.StatusCode}");
            }

            var text = await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
            text = text.Trim();
            if (text.Length > MaxResponseLength || !IPAddress.TryParse(text, out var address))
            {
                return Failed(source, "Public IP service returned an unexpected answer");
            }

            return new PublicIpResult(Reading<IPAddress>.Measured(address), _time.GetUtcNow(), Note(source), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or SocketException or IOException)
        {
            return Failed(source, "Public IP lookup failed (no answer within 3 s or no connection)");
        }
    }

    private static PublicIpResult Failed(IPAddress? source, string reason) =>
        new(Reading<IPAddress>.Unavailable(reason), null, Note(source), false);

    /// <summary>The binding limitation is always stated with the value (Requirement 8).</summary>
    internal static string Note(IPAddress? source) => source is null
        ? "Not bound to an adapter: Windows chooses the route, which may use another adapter."
        : $"HTTPS connection bound to {source}. The name api.ipify.org is resolved by Windows, possibly through another adapter.";

    /// <summary>HTTP handler whose TCP connections are bound to the adapter's source address, without proxy.</summary>
    private static HttpMessageHandler CreateBoundHandler(IPAddress? source) => new SocketsHttpHandler
    {
        UseProxy = false, // a proxy would bypass the adapter binding
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectCallback = async (context, token) =>
        {
            var socket = source is null
                ? new Socket(SocketType.Stream, ProtocolType.Tcp)
                : new Socket(source.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.NoDelay = true;
                if (source is not null)
                {
                    socket.Bind(new IPEndPoint(source, 0));
                }

                await socket.ConnectAsync(context.DnsEndPoint, token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };
}
