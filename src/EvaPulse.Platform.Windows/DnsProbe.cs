using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Dns;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// Real DNS probe: sends one standard query straight to the configured DNS server (never through the
/// Windows DNS client, never to another server).
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>UDP socket bound to the adapter's source address; random transaction ID.</item>
/// <item>Only datagrams from the server, with our ID and our question, are accepted; anything else
/// (late, stray, spoofed) is ignored and the probe keeps waiting until the timeout.</item>
/// <item>Truncated answer (TC bit) → same query over TCP, also bound to the source address.
/// If TCP fails, the outcome is <see cref="ProbeOutcome.DnsTruncatedTcpFailed"/>: the server did respond.</item>
/// <item>RCODE → outcome: NOERROR = resolved; SERVFAIL / NXDOMAIN / REFUSED / other = server answered but
/// resolution failed. No answer = timeout. Cannot send (bad source, no route) = local error, not loss.</item>
/// </list>
/// The response time is measured with the monotonic clock from sending the query to accepting the answer.
/// </remarks>
public sealed class DnsProbe : IProbe
{
    public const int DefaultPort = 53;
    private const int MaxUdpResponse = 4096;

    private readonly int _port;

    public DnsProbe()
        : this(DefaultPort)
    {
    }

    /// <summary>For tests: a fake DNS server on another port.</summary>
    internal DnsProbe(int port) => _port = port;

    public ProbeKind Kind => ProbeKind.Dns;

    public SampleOrigin Origin => SampleOrigin.Network;

    public async ValueTask<ProbeResponse> ExecuteAsync(ProbeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var context = request.Context;
        if (!IPAddress.TryParse(context.Target, out var server) || string.IsNullOrWhiteSpace(context.DnsQueryName))
        {
            return ProbeResponse.NoResponse(ProbeOutcome.LocalError);
        }

        var source = context.SourceAddress;
        if (source is not null && source.AddressFamily != server.AddressFamily)
        {
            return ProbeResponse.NoResponse(ProbeOutcome.LocalError);
        }

        var name = context.DnsQueryName;
        var id = (ushort)RandomNumberGenerator.GetInt32(0, 65536);
        byte[] query;
        try
        {
            query = DnsMessage.BuildQuery(id, name);
        }
        catch (ArgumentException)
        {
            return ProbeResponse.NoResponse(ProbeOutcome.LocalError);
        }

        var endpoint = new IPEndPoint(server, _port);
        var local = new IPEndPoint(source ?? AnyOf(server.AddressFamily), 0);

        using var timeout = new CancellationTokenSource(request.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        var started = Stopwatch.GetTimestamp();

        try
        {
            using var udp = new Socket(server.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            PinToInterface(udp, request.InterfaceIndex);
            udp.Bind(local);
            await udp.SendToAsync(query, SocketFlags.None, endpoint, token).ConfigureAwait(false);

            var buffer = new byte[MaxUdpResponse];
            EndPoint any = new IPEndPoint(AnyOf(server.AddressFamily), 0);
            while (true)
            {
                var received = await udp.ReceiveFromAsync(buffer, SocketFlags.None, any, token).ConfigureAwait(false);
                if (!endpoint.Equals(received.RemoteEndPoint))
                {
                    continue; // not from the server we asked
                }

                var parsed = DnsMessage.Parse(buffer.AsSpan(0, received.ReceivedBytes), id, name);
                if (parsed.Status is DnsParseStatus.NotAResponse or DnsParseStatus.IdMismatch or DnsParseStatus.QuestionMismatch)
                {
                    continue; // not an answer to our query: keep waiting
                }

                var udpTime = Stopwatch.GetElapsedTime(started);
                if (parsed.Status == DnsParseStatus.Malformed)
                {
                    return ProbeResponse.Responded(ProbeOutcome.DnsOtherResponseError, udpTime, parsed.ResponseCode);
                }

                if (parsed.Truncated)
                {
                    return await QueryOverTcpAsync(query, id, name, local, endpoint, started, udpTime, request.InterfaceIndex, cancellationToken, token)
                        .ConfigureAwait(false);
                }

                return FromRcode(parsed.ResponseCode ?? DnsMessage.RcodeServerFailure, udpTime, usedTcp: false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // the engine cancelled (stop, context change)
        }
        catch (OperationCanceledException)
        {
            return ProbeResponse.Timeout;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
        {
            // Windows reports an ICMP "port unreachable" this way: the host answered, but no DNS service.
            return ProbeResponse.NoResponse(ProbeOutcome.IcmpUnreachable);
        }
        catch (SocketException)
        {
            // Could not bind or send from this computer (address gone, no route...): local, not loss.
            return ProbeResponse.NoResponse(ProbeOutcome.LocalError);
        }
    }

    internal static ProbeResponse FromRcode(int rcode, TimeSpan responseTime, bool usedTcp) => rcode switch
    {
        DnsMessage.RcodeNoError => ProbeResponse.Success(responseTime, rcode, usedTcp),
        DnsMessage.RcodeServerFailure => ProbeResponse.Responded(ProbeOutcome.DnsServerFailure, responseTime, rcode, usedTcp),
        DnsMessage.RcodeNameError => ProbeResponse.Responded(ProbeOutcome.DnsNameError, responseTime, rcode, usedTcp),
        DnsMessage.RcodeRefused => ProbeResponse.Responded(ProbeOutcome.DnsRefused, responseTime, rcode, usedTcp),
        _ => ProbeResponse.Responded(ProbeOutcome.DnsOtherResponseError, responseTime, rcode, usedTcp),
    };

    private static async Task<ProbeResponse> QueryOverTcpAsync(
        byte[] query,
        ushort id,
        string name,
        IPEndPoint local,
        IPEndPoint server,
        long started,
        TimeSpan udpTime,
        int? interfaceIndex,
        CancellationToken engineToken,
        CancellationToken token)
    {
        try
        {
            using var tcp = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            PinToInterface(tcp, interfaceIndex);
            tcp.Bind(local);
            await tcp.ConnectAsync(server, token).ConfigureAwait(false);

            var framed = new byte[query.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)query.Length);
            query.CopyTo(framed, 2);
            await tcp.SendAsync(framed, SocketFlags.None, token).ConfigureAwait(false);

            var lengthPrefix = new byte[2];
            await ReceiveExactlyAsync(tcp, lengthPrefix, token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt16BigEndian(lengthPrefix);
            if (length < DnsMessage.HeaderLength)
            {
                return ProbeResponse.Responded(ProbeOutcome.DnsTruncatedTcpFailed, udpTime);
            }

            var message = new byte[length];
            await ReceiveExactlyAsync(tcp, message, token).ConfigureAwait(false);

            var parsed = DnsMessage.Parse(message, id, name);
            if (parsed.Status != DnsParseStatus.Valid)
            {
                return ProbeResponse.Responded(ProbeOutcome.DnsTruncatedTcpFailed, udpTime);
            }

            return FromRcode(parsed.ResponseCode ?? DnsMessage.RcodeServerFailure, Stopwatch.GetElapsedTime(started), usedTcp: true);
        }
        catch (OperationCanceledException) when (engineToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or IOException)
        {
            // The server answered over UDP but the TCP retry failed (refused, timeout, reset).
            return ProbeResponse.Responded(ProbeOutcome.DnsTruncatedTcpFailed, udpTime);
        }
    }

    private static async Task ReceiveExactlyAsync(Socket socket, byte[] buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(offset), SocketFlags.None, token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("The DNS server closed the TCP connection early.");
            }

            offset += read;
        }
    }

    /// <summary>
    /// Phase 6.4: when the caller requires an interface, the socket is pinned to it (IP_UNICAST_IF / IPV6_UNICAST_IF):
    /// Windows then sends through that interface or fails (local error) — never through another one. Read-only option
    /// of this socket only; no route, flag or adapter is changed.
    /// </summary>
    internal static void PinToInterface(Socket socket, int? interfaceIndex)
    {
        if (interfaceIndex is not { } index || index <= 0)
        {
            return;
        }

        const int UnicastInterface = 31; // IP_UNICAST_IF and IPV6_UNICAST_IF share the value 31
        if (socket.AddressFamily == AddressFamily.InterNetworkV6)
        {
            socket.SetSocketOption(SocketOptionLevel.IPv6, (SocketOptionName)UnicastInterface, index); // host order
        }
        else
        {
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)UnicastInterface, IPAddress.HostToNetworkOrder(index)); // network order
        }
    }

    private static IPAddress AnyOf(AddressFamily family) =>
        family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
}
