using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using EvaPulse.Core.Dns;
using EvaPulse.Core.Pulse;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// 6.5-m2: resolves a probe's host name through the selected interface's own DNS server — UDP socket bound to the
/// interface's address and pinned with IP_UNICAST_IF, one A query, bounded wait. Never the system resolver (which could
/// answer through another interface or VPN).
/// </summary>
public sealed class DnsHostResolver : IHostResolver
{
    private const int MaxUdpResponse = 1232;

    public async Task<IPAddress?> ResolveAsync(HostResolveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Source.AddressFamily != AddressFamily.InterNetwork || request.Server.AddressFamily != AddressFamily.InterNetwork
            || !ProbeTargetText.IsHostName(request.Name))
        {
            return null;
        }

        var id = (ushort)RandomNumberGenerator.GetInt32(0, 65536);
        var name = request.Name.Trim().TrimEnd('.');
        var query = DnsMessage.BuildQuery(id, name);
        var endpoint = new IPEndPoint(request.Server, 53);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(request.Timeout);
        try
        {
            using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            DnsProbe.PinToInterface(udp, request.InterfaceIndex);
            udp.Bind(new IPEndPoint(request.Source, 0));
            await udp.SendToAsync(query, SocketFlags.None, endpoint, timeout.Token).ConfigureAwait(false);
            var buffer = new byte[MaxUdpResponse];
            EndPoint any = new IPEndPoint(IPAddress.Any, 0);
            while (true)
            {
                var received = await udp.ReceiveFromAsync(buffer, SocketFlags.None, any, timeout.Token).ConfigureAwait(false);
                if (!endpoint.Equals(received.RemoteEndPoint))
                {
                    continue;
                }

                var parsed = DnsMessage.Parse(buffer.AsSpan(0, received.ReceivedBytes), id, name);
                if (parsed.Status is DnsParseStatus.NotAResponse or DnsParseStatus.IdMismatch or DnsParseStatus.QuestionMismatch)
                {
                    continue;
                }

                return DnsMessage.ReadIPv4Answers(buffer.AsSpan(0, received.ReceivedBytes), id, name).FirstOrDefault();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // no answer in time
        }
        catch (SocketException)
        {
            return null; // could not bind / send through this interface: unresolved, never another interface
        }
    }
}
