using System.Net;
using System.Net.Sockets;
using EvaPulse.Core.Ipv4;

namespace EvaPulse.Platform.Windows.Ipv4;

/// <summary>
/// r5.4.4: one TCP connect from the interface's own address (bound, and pinned to the interface with IP_UNICAST_IF), closed
/// at once — no data sent, no credentials, no protocol. Used only by the explicit "Check" of the Configuration Overlay,
/// for one address and a fixed short list of ports, with a bounded timeout.
/// </summary>
public sealed class TcpReachabilityProbe : ITcpReachabilityProbe
{
    public async Task<TcpReachability> ConnectAsync(TcpReachabilityRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Source.AddressFamily != AddressFamily.InterNetwork || request.Target.AddressFamily != AddressFamily.InterNetwork)
        {
            return TcpReachability.Unavailable;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(request.Timeout);
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, LingerState = new LingerOption(true, 0) };
        try
        {
            DnsProbe.PinToInterface(socket, request.InterfaceIndex);
            socket.Bind(new IPEndPoint(request.Source, 0));
        }
        catch (SocketException)
        {
            return TcpReachability.Unavailable; // the source address is gone or cannot be used: never another interface
        }

        try
        {
            await socket.ConnectAsync(new IPEndPoint(request.Target, request.Port), timeout.Token).ConfigureAwait(false);
            return TcpReachability.Connected;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return TcpReachability.TimedOut;
        }
        catch (SocketException ex)
        {
            return Classify(ex.SocketErrorCode);
        }
    }

    /// <summary>Socket error → reachability. Pure, unit-tested.</summary>
    internal static TcpReachability Classify(SocketError error) => error switch
    {
        SocketError.ConnectionRefused or SocketError.ConnectionReset => TcpReachability.Refused,
        SocketError.TimedOut => TcpReachability.TimedOut,
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown => TcpReachability.Unreachable,
        SocketError.AddressNotAvailable or SocketError.AccessDenied or SocketError.NetworkDown => TcpReachability.Unavailable,
        _ => TcpReachability.Error,
    };
}
