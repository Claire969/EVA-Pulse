using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using EvaPulse.Core.Dns;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Platform.Windows.Tests.Support;

/// <summary>
/// Minimal DNS server on 127.0.0.1 for tests. For each UDP query it sends the datagrams returned by
/// <c>udpReplies</c>; if <c>tcpReply</c> is given it also answers TCP on the same port.
/// </summary>
internal sealed class FakeDnsServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Socket _udp;
    private readonly TcpListener? _tcp;
    private readonly Task _udpLoop;
    private readonly Task _tcpLoop;

    public FakeDnsServer(Func<byte[], IEnumerable<byte[]>> udpReplies, Func<byte[], byte[]?>? tcpReply = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_udp.LocalEndPoint!).Port;
            if (tcpReply is null)
            {
                break;
            }

            try
            {
                _tcp = new TcpListener(IPAddress.Loopback, Port);
                _tcp.Start();
                break;
            }
            catch (SocketException) when (attempt < 20)
            {
                _udp.Dispose(); // TCP port taken: try another port pair
            }
        }

        _udpLoop = Task.Run(() => UdpLoopAsync(udpReplies));
        _tcpLoop = _tcp is null ? Task.CompletedTask : Task.Run(() => TcpLoopAsync(tcpReply!));
    }

    public int Port { get; }

    public int QueriesReceived => Volatile.Read(ref _queries);

    private int _queries;

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _udp.Dispose();
        _tcp?.Stop();
        try
        {
            await Task.WhenAll(_udpLoop, _tcpLoop).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // loops end with cancellation / disposed-socket exceptions
        }

        _stop.Dispose();
    }

    // ----- Reply builders -------------------------------------------------------------------------------

    /// <summary>A response to <paramref name="query"/> with the given RCODE (question echoed).</summary>
    public static byte[] Reply(byte[] query, int rcode = 0, bool truncated = false)
    {
        var response = (byte[])query.Clone();
        response[2] = (byte)(0x80 | 0x01 | (truncated ? 0x02 : 0));
        response[3] = (byte)(0x80 | rcode);
        return response;
    }

    /// <summary>A response with another transaction ID (stray / spoofed).</summary>
    public static byte[] WrongId(byte[] query)
    {
        var response = Reply(query);
        response[0] ^= 0xFF;
        return response;
    }

    /// <summary>A response with our ID but for another name.</summary>
    public static byte[] WrongQuestion(byte[] query) =>
        Reply(DnsMessage.BuildQuery(BinaryPrimitives.ReadUInt16BigEndian(query), "other.example"));

    public static ProbeRequest Request(string source = "127.0.0.1", int timeoutMs = 500) => new(
        MonitoringContext.Create(ProbeKind.Dns, "loopback", "Loopback", IPAddress.Parse(source), "127.0.0.1", true, "example.com"),
        1,
        TimeSpan.FromMilliseconds(timeoutMs));

    // ----- Loops ---------------------------------------------------------------------------------------------

    private async Task UdpLoopAsync(Func<byte[], IEnumerable<byte[]>> replies)
    {
        var buffer = new byte[4096];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!_stop.IsCancellationRequested)
        {
            var received = await _udp.ReceiveFromAsync(buffer, SocketFlags.None, any, _stop.Token).ConfigureAwait(false);
            Interlocked.Increment(ref _queries);
            var query = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
            foreach (var reply in replies(query))
            {
                await _udp.SendToAsync(reply, SocketFlags.None, received.RemoteEndPoint, _stop.Token).ConfigureAwait(false);
            }
        }
    }

    private async Task TcpLoopAsync(Func<byte[], byte[]?> reply)
    {
        while (!_stop.IsCancellationRequested)
        {
            using var client = await _tcp!.AcceptSocketAsync(_stop.Token).ConfigureAwait(false);
            var lengthPrefix = new byte[2];
            await ReadExactlyAsync(client, lengthPrefix).ConfigureAwait(false);
            var query = new byte[BinaryPrimitives.ReadUInt16BigEndian(lengthPrefix)];
            await ReadExactlyAsync(client, query).ConfigureAwait(false);

            var response = reply(query);
            if (response is null)
            {
                continue; // close without answering
            }

            var framed = new byte[response.Length + 2];
            BinaryPrimitives.WriteUInt16BigEndian(framed, (ushort)response.Length);
            response.CopyTo(framed, 2);
            await client.SendAsync(framed, SocketFlags.None, _stop.Token).ConfigureAwait(false);
        }
    }

    private async Task ReadExactlyAsync(Socket socket, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(offset), SocketFlags.None, _stop.Token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("Client closed.");
            }

            offset += read;
        }
    }
}
