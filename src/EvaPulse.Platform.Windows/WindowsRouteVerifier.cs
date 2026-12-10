using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using EvaPulse.Core.Pulse;
using EvaPulse.Platform.Windows.Native;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// Phase 6.4 — read-only route verification with <c>GetBestRoute2</c>: which interface Windows selects for a request
/// from <i>this source address</i> to <i>this destination</i>, compared with the intended interface.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Windows uses the strong host send model by default: a request sourced from an interface's address is routed
/// through that interface's routes only, or fails. An interface (or a VPN / Hyper-V adapter) can enable weak host
/// send; then a request may leave through another interface. <c>GetBestRoute2</c> with the source address answers
/// for the current configuration either way, which is why it is checked before each send rather than assumed.</item>
/// <item>Matched = the selected route's interface is the intended one (a route check, not egress proof). Mismatch = another interface. Unavailable = no
/// route from that source (or the interface / source is missing, or the check failed: never accepted by a constrained
/// consumer).</item>
/// <item>A matched route is the routing decision at check time; it is not a packet capture. Route changes between the
/// check and the send are possible (rare); ICMP cannot be pinned further, DNS sockets are pinned with
/// IP_UNICAST_IF when the consumer requires the interface.</item>
/// <item>Changes nothing: no route, metric, weak-host flag, firewall rule, privilege or adapter setting.</item>
/// </list>
/// </remarks>
public sealed class WindowsRouteVerifier : IRouteVerifier
{
    private const int SockaddrInetSize = 28;
    private const int ForwardRowSize = 128; // MIB_IPFORWARD_ROW2 is 104 bytes; headroom
    private const int ForwardRowInterfaceIndexOffset = 8; // after NET_LUID
    private const int ForwardRowNextHopOffset = 44; // LUID 8 + index 4 + IP_ADDRESS_PREFIX (SOCKADDR_INET 28 + length, padded to 32)
    private const ushort AfInet = 2;
    private const ushort AfInet6 = 23;

    public RouteCheck Check(string adapterId, IPAddress? source, IPAddress destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!Guid.TryParse(adapterId, out var guid))
        {
            return new RouteCheck(RouteVerdict.Unavailable, null, null, "Unknown interface identifier.");
        }

        if (NativeMethods.ConvertInterfaceGuidToLuid(ref guid, out var luid) != NativeMethods.ErrorSuccess
            || NativeMethods.ConvertInterfaceLuidToIndex(ref luid, out var intendedIndex) != NativeMethods.ErrorSuccess)
        {
            return new RouteCheck(RouteVerdict.Unavailable, null, null, "The interface is not present.");
        }

        var intended = (int)intendedIndex;
        if (source is null)
        {
            return new RouteCheck(RouteVerdict.Unavailable, intended, null, "The interface has no source address for this family.");
        }

        if (source.AddressFamily != destination.AddressFamily)
        {
            return new RouteCheck(RouteVerdict.Unavailable, intended, null, "Source and destination are of different address families.");
        }

        var sourceBuffer = Marshal.AllocHGlobal(SockaddrInetSize);
        var destinationBuffer = Marshal.AllocHGlobal(SockaddrInetSize);
        var row = Marshal.AllocHGlobal(ForwardRowSize);
        var bestSource = Marshal.AllocHGlobal(SockaddrInetSize);
        try
        {
            Write(sourceBuffer, source);
            Write(destinationBuffer, destination);
            Clear(row, ForwardRowSize);
            Clear(bestSource, SockaddrInetSize);
            var result = NativeMethods.GetBestRoute2(IntPtr.Zero, 0, sourceBuffer, destinationBuffer, 0, row, bestSource);
            if (result is NativeMethods.ErrorNetworkUnreachable or NativeMethods.ErrorHostUnreachable or NativeMethods.ErrorNotFound)
            {
                return new RouteCheck(RouteVerdict.Unavailable, intended, null, "No route from this source address to the destination.");
            }

            if (result != NativeMethods.ErrorSuccess)
            {
                return new RouteCheck(RouteVerdict.Unavailable, intended, null, $"Route lookup failed (error {result}): not verified.");
            }

            var actual = Marshal.ReadInt32(row, ForwardRowInterfaceIndexOffset);
            var nextHop = new byte[SockaddrInetSize];
            Marshal.Copy(row + ForwardRowNextHopOffset, nextHop, 0, SockaddrInetSize);
            var hop = NextHopOf(nextHop);
            return actual == intended
                ? new RouteCheck(RouteVerdict.Matched, intended, actual, "Windows' route for these requests names this interface (route check).") { NextHop = hop }
                : new RouteCheck(RouteVerdict.Mismatch, intended, actual, $"Windows would route these requests through interface #{actual}, not #{intended}.") { NextHop = hop };
        }
        finally
        {
            Marshal.FreeHGlobal(sourceBuffer);
            Marshal.FreeHGlobal(destinationBuffer);
            Marshal.FreeHGlobal(row);
            Marshal.FreeHGlobal(bestSource);
        }
    }

    /// <summary>6.5-m2: the route's IPv4 next hop from a SOCKADDR_INET; null when on-link (0.0.0.0) or not IPv4. Pure.</summary>
    internal static IPAddress? NextHopOf(ReadOnlySpan<byte> sockaddr)
    {
        if (sockaddr.Length < 8 || BitConverter.ToUInt16(sockaddr) != AfInet)
        {
            return null;
        }

        var address = new IPAddress(sockaddr.Slice(4, 4));
        return address.Equals(IPAddress.Any) ? null : address;
    }

    /// <summary>SOCKADDR_INET: SOCKADDR_IN (family, port, address) or SOCKADDR_IN6 (family, port, flow, address, scope).</summary>
    internal static byte[] SockaddrInet(IPAddress address)
    {
        var buffer = new byte[SockaddrInetSize];
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            BitConverter.GetBytes(AfInet6).CopyTo(buffer, 0);
            bytes.CopyTo(buffer, 8);
            BitConverter.GetBytes((uint)address.ScopeId).CopyTo(buffer, 24);
        }
        else
        {
            BitConverter.GetBytes(AfInet).CopyTo(buffer, 0);
            bytes.CopyTo(buffer, 4);
        }

        return buffer;
    }

    private static void Write(IntPtr target, IPAddress address) => Marshal.Copy(SockaddrInet(address), 0, target, SockaddrInetSize);

    private static void Clear(IntPtr target, int length) => Marshal.Copy(new byte[length], 0, target, length);
}
