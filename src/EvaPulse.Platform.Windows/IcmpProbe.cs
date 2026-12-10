using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Platform.Windows.Native;

namespace EvaPulse.Platform.Windows;

/// <summary>
/// Real ICMP echo probe using the native Windows ICMP API (no admin rights, no raw sockets).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>IPv4: <c>IcmpSendEcho2Ex</c> with the adapter's source address. IPv6: <c>Icmp6SendEcho2</c>.</item>
/// <item>Bound to the source address in the request context. If that address is not usable,
/// Windows fails the request: there is never a silent fallback to another adapter.</item>
/// <item>Fully asynchronous: the native call signals an event; no thread is blocked while waiting.</item>
/// <item>Cancellation returns immediately; the native buffers are released only when Windows
/// completes the request (at the latest at the timeout), so memory is never freed while in use.</item>
/// <item>Round-trip time comes from Windows with 1 ms resolution: 0 ms means "under 1 ms".</item>
/// </list>
/// </remarks>
public sealed class IcmpProbe : IProbe, IHopProbe, IDisposable
{
    private const int RequestDataSize = 32;
    private const int ReplyBufferSize = 1024; // ≥ reply struct + data + 8 + IO_STATUS_BLOCK, with headroom
    private const int SockaddrIn6Size = 28;
    private const ushort AfInet6 = 23;
    private const int OptionsSize = 16; // IP_OPTION_INFORMATION (x64: 4 bytes + padding + pointer)

    private static readonly byte[] Payload = BuildPayload();

    private readonly Lock _gate = new();
    private IntPtr _handle4;
    private IntPtr _handle6;
    private int _pending;
    private bool _disposed;

    public IcmpProbe(ProbeKind kind)
    {
        if (kind == ProbeKind.Dns)
        {
            throw new ArgumentException("The ICMP probe serves the Gateway and Internet probes.", nameof(kind));
        }

        Kind = kind;
    }

    public ProbeKind Kind { get; }

    public SampleOrigin Origin => SampleOrigin.Network;

    /// <summary>Native requests not yet completed by Windows (for tests and diagnostics).</summary>
    public int PendingNativeRequests => Volatile.Read(ref _pending);

    public async ValueTask<ProbeResponse> ExecuteAsync(ProbeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IPAddress.TryParse(request.Context.Target, out var destination))
        {
            return ProbeResponse.NoResponse(ProbeOutcome.LocalError);
        }

        var source = request.Context.SourceAddress;
        if (source is not null && source.AddressFamily != destination.AddressFamily)
        {
            return ProbeResponse.NoResponse(ProbeOutcome.LocalError);
        }

        var timeoutMs = (uint)Math.Clamp(request.Timeout.TotalMilliseconds, 1, 60_000);
        var operation = Start(destination, source, timeoutMs);
        var raw = await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        return IcmpStatus.ToResponse(raw.Status, raw.RoundTripMs);
    }

    /// <summary>
    /// 6.5-m2: one TTL-limited IPv4 echo from <see cref="HopRequest.Source"/> (same native API, same source binding, no
    /// fallback). "Time exceeded" names the router that answered. Discovery evidence only — never an RTT sample.
    /// </summary>
    public async Task<HopReply> ProbeAsync(HopRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Source.AddressFamily != AddressFamily.InterNetwork || request.Destination.AddressFamily != AddressFamily.InterNetwork
            || request.Ttl is < 1 or > 255)
        {
            return new HopReply(HopStatus.LocalError, null);
        }

        var timeoutMs = (uint)Math.Clamp(request.Timeout.TotalMilliseconds, 1, 10_000);
        var raw = await Start(request.Destination, request.Source, timeoutMs, (byte)request.Ttl).WaitAsync(cancellationToken).ConfigureAwait(false);
        return IcmpStatus.ToHop(raw.Status, raw.Address);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseHandlesIfIdle();
        }
    }

    private Task<IcmpRawResult> Start(IPAddress destination, IPAddress? source, uint timeoutMs, byte? ttl = null)
    {
        var ipv6 = destination.AddressFamily == AddressFamily.InterNetworkV6;
        IntPtr handle;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            handle = ipv6 ? EnsureHandle(ref _handle6, NativeMethods.Icmp6CreateFile) : EnsureHandle(ref _handle4, NativeMethods.IcmpCreateFile);
            if (handle == IntPtr.Zero)
            {
                return Task.FromResult(new IcmpRawResult(IcmpStatus.LocalFailure, 0));
            }

            _pending++;
        }

        var native = new NativeRequest(this, ipv6, ttl);
        try
        {
            native.Write(destination, source);
            var result = ipv6
                ? NativeMethods.Icmp6SendEcho2(handle, native.EventHandle, IntPtr.Zero, IntPtr.Zero, native.Source, native.Destination,
                    native.Data, RequestDataSize, IntPtr.Zero, native.Reply, ReplyBufferSize, timeoutMs)
                : NativeMethods.IcmpSendEcho2Ex(handle, native.EventHandle, IntPtr.Zero, IntPtr.Zero,
                    source is null ? 0u : ToIPv4(source), ToIPv4(destination),
                    native.Data, RequestDataSize, native.Options, native.Reply, ReplyBufferSize, timeoutMs);
            var error = Marshal.GetLastPInvokeError();

            if (result == 0 && error == NativeMethods.ErrorIoPending)
            {
                native.WaitForCompletion(); // completes the task and frees everything when Windows signals
            }
            else if (result != 0)
            {
                native.CompleteFromReplyBuffer(); // completed synchronously
            }
            else
            {
                native.Complete(new IcmpRawResult((uint)error, 0)); // refused immediately (no I/O pending)
            }
        }
        catch
        {
            native.Complete(new IcmpRawResult(IcmpStatus.LocalFailure, 0));
            throw;
        }

        return native.Task;
    }

    private void OnRequestFinished()
    {
        lock (_gate)
        {
            _pending--;
            CloseHandlesIfIdle();
        }
    }

    /// <summary>Caller holds the lock.</summary>
    private void CloseHandlesIfIdle()
    {
        if (!_disposed || _pending > 0)
        {
            return;
        }

        if (_handle4 != IntPtr.Zero)
        {
            NativeMethods.IcmpCloseHandle(_handle4);
            _handle4 = IntPtr.Zero;
        }

        if (_handle6 != IntPtr.Zero)
        {
            NativeMethods.IcmpCloseHandle(_handle6);
            _handle6 = IntPtr.Zero;
        }
    }

    private static IntPtr EnsureHandle(ref IntPtr handle, Func<IntPtr> create)
    {
        if (handle == IntPtr.Zero)
        {
            var created = create();
            handle = created == new IntPtr(-1) ? IntPtr.Zero : created; // INVALID_HANDLE_VALUE
        }

        return handle;
    }

    /// <summary>IPAddr: the four address bytes in network order, read as a native uint.</summary>
    private static uint ToIPv4(IPAddress address) => BitConverter.ToUInt32(address.GetAddressBytes(), 0);

    private static byte[] BuildPayload()
    {
        var payload = new byte[RequestDataSize];
        var text = "EVA Pulse - every network has a heartbeat"u8;
        text[..Math.Min(text.Length, payload.Length)].CopyTo(payload);
        return payload;
    }

    internal readonly record struct IcmpRawResult(uint Status, uint RoundTripMs, uint Address = 0);

    /// <summary>One native request: unmanaged buffers, completion event and wait registration.</summary>
    private sealed class NativeRequest
    {
        private readonly IcmpProbe _owner;
        private readonly bool _ipv6;
        private readonly TaskCompletionSource<IcmpRawResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEvent _event = new(false);
        private RegisteredWaitHandle? _registration;
        private int _released;

        public NativeRequest(IcmpProbe owner, bool ipv6, byte? ttl = null)
        {
            _owner = owner;
            _ipv6 = ipv6;
            if (ttl is { } t)
            {
                // IP_OPTION_INFORMATION: Ttl, Tos, Flags, OptionsSize, OptionsData (pointer) — zeroed, TTL set
                Options = Marshal.AllocHGlobal(OptionsSize);
                Marshal.Copy(new byte[OptionsSize], 0, Options, OptionsSize);
                Marshal.WriteByte(Options, t);
            }

            Reply = Marshal.AllocHGlobal(ReplyBufferSize);
            Data = Marshal.AllocHGlobal(RequestDataSize);
            Marshal.Copy(Payload, 0, Data, RequestDataSize);
            if (ipv6)
            {
                Source = Marshal.AllocHGlobal(SockaddrIn6Size);
                Destination = Marshal.AllocHGlobal(SockaddrIn6Size);
            }
        }

        public Task<IcmpRawResult> Task => _completion.Task;

        public IntPtr EventHandle => _event.SafeWaitHandle.DangerousGetHandle();

        public IntPtr Reply { get; }

        public IntPtr Data { get; }

        public IntPtr Source { get; }

        public IntPtr Destination { get; }

        /// <summary>m2: IP options with a TTL (hop discovery), or zero for a normal echo.</summary>
        public IntPtr Options { get; }

        public void Write(IPAddress destination, IPAddress? source)
        {
            if (!_ipv6)
            {
                return;
            }

            WriteSockaddrIn6(Source, source ?? IPAddress.IPv6Any);
            WriteSockaddrIn6(Destination, destination);
        }

        public void WaitForCompletion()
        {
            _registration = ThreadPool.RegisterWaitForSingleObject(
                _event,
                static (state, _) => ((NativeRequest)state!).CompleteFromReplyBuffer(),
                this,
                Timeout.Infinite, // Windows always signals, at the latest when the ICMP timeout expires
                executeOnlyOnce: true);
        }

        public void CompleteFromReplyBuffer()
        {
            IcmpRawResult result;
            try
            {
                var count = _ipv6
                    ? NativeMethods.Icmp6ParseReplies(Reply, ReplyBufferSize)
                    : NativeMethods.IcmpParseReplies(Reply, ReplyBufferSize);
                if (count == 0)
                {
                    // No reply: the last error carries the IP_STATUS (e.g. IP_REQ_TIMED_OUT).
                    result = new IcmpRawResult((uint)Marshal.GetLastPInvokeError(), 0);
                }
                else
                {
                    var buffer = new byte[64];
                    Marshal.Copy(Reply, buffer, 0, buffer.Length);
                    result = _ipv6 ? IcmpStatus.ParseIPv6Reply(buffer) : IcmpStatus.ParseIPv4Reply(buffer) with { Address = IcmpStatus.ParseIPv4ReplyAddress(buffer) };
                }
            }
            catch (Exception)
            {
                result = new IcmpRawResult(IcmpStatus.LocalFailure, 0);
            }

            Complete(result);
        }

        public void Complete(IcmpRawResult result)
        {
            _completion.TrySetResult(result);
            Release();
        }

        private void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            _registration?.Unregister(null);
            _event.Dispose();
            Marshal.FreeHGlobal(Reply);
            Marshal.FreeHGlobal(Data);
            if (Options != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(Options);
            }

            if (_ipv6)
            {
                Marshal.FreeHGlobal(Source);
                Marshal.FreeHGlobal(Destination);
            }

            _owner.OnRequestFinished();
        }

        private static void WriteSockaddrIn6(IntPtr target, IPAddress address)
        {
            var buffer = new byte[SockaddrIn6Size];
            BinaryPrimitives.WriteUInt16LittleEndian(buffer, AfInet6); // sin6_family (host order)
            // sin6_port = 0, sin6_flowinfo = 0
            address.GetAddressBytes().CopyTo(buffer, 8);                // sin6_addr
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24), (uint)address.ScopeId); // sin6_scope_id
            Marshal.Copy(buffer, 0, target, SockaddrIn6Size);
        }
    }
}

/// <summary>Pure mapping of Windows IP_STATUS codes and reply structures. Unit-tested.</summary>
public static class IcmpStatus
{
    public const uint Success = 0;
    public const uint RequestTimedOut = 11010;

    /// <summary>Internal marker for failures before anything was sent.</summary>
    public const uint LocalFailure = uint.MaxValue;

    /// <summary>ICMP errors returned by the network (a router or the host answered with an error).</summary>
    private static readonly HashSet<uint> NetworkErrors =
    [
        11002, // IP_DEST_NET_UNREACHABLE
        11003, // IP_DEST_HOST_UNREACHABLE
        11004, // IP_DEST_PROT_UNREACHABLE
        11005, // IP_DEST_PORT_UNREACHABLE
        11013, // IP_TTL_EXPIRED_TRANSIT
        11014, // IP_TTL_EXPIRED_REASSEM
        11015, // IP_PARAM_PROBLEM
        11016, // IP_SOURCE_QUENCH
        11018, // IP_BAD_DESTINATION
        11040, // IP_DEST_UNREACHABLE (IPv6)
        11041, // IP_TIME_EXCEEDED (IPv6)
        11044, // IP_ICMP_ERROR
        11045, // IP_DEST_SCOPE_MISMATCH
    ];

    /// <summary>
    /// Success → response time; timeout → timeout; ICMP error from the network → unreachable;
    /// anything else (no route, bad source, resources, general failure) → local error, never loss.
    /// </summary>
    public static ProbeResponse ToResponse(uint status, uint roundTripMs)
    {
        if (status == Success)
        {
            return ProbeResponse.Success(TimeSpan.FromMilliseconds(roundTripMs));
        }

        if (status == RequestTimedOut)
        {
            return ProbeResponse.Timeout;
        }

        return NetworkErrors.Contains(status)
            ? ProbeResponse.NoResponse(ProbeOutcome.IcmpUnreachable)
            : ProbeResponse.NoResponse(ProbeOutcome.LocalError);
    }

    /// <summary>6.5-m2: TTL-limited echo status → discovery evidence (never an RTT sample, never loss).</summary>
    public static HopReply ToHop(uint status, uint address)
    {
        var from = address == 0 ? null : new IPAddress(address);
        return status switch
        {
            Success => new HopReply(HopStatus.EchoReply, from),
            11013 => new HopReply(HopStatus.TimeExceeded, from), // IP_TTL_EXPIRED_TRANSIT
            RequestTimedOut => new HopReply(HopStatus.NoReply, null),
            11002 or 11003 or 11004 or 11005 or 11018 => new HopReply(HopStatus.Unreachable, from),
            _ => new HopReply(HopStatus.LocalError, null),
        };
    }

    /// <summary>ICMP_ECHO_REPLY.Address: the answering address (network order, read as a native uint).</summary>
    internal static uint ParseIPv4ReplyAddress(ReadOnlySpan<byte> reply) => BinaryPrimitives.ReadUInt32LittleEndian(reply);

    /// <summary>ICMP_ECHO_REPLY: Address (4), Status (4), RoundTripTime (4), ...</summary>
    internal static IcmpProbe.IcmpRawResult ParseIPv4Reply(ReadOnlySpan<byte> reply) =>
        new(BinaryPrimitives.ReadUInt32LittleEndian(reply[4..]), BinaryPrimitives.ReadUInt32LittleEndian(reply[8..]));

    /// <summary>ICMPV6_ECHO_REPLY: IPV6_ADDRESS_EX (26, packed) + padding to 28, Status (4), RoundTripTime (4).</summary>
    internal static IcmpProbe.IcmpRawResult ParseIPv6Reply(ReadOnlySpan<byte> reply) =>
        new(BinaryPrimitives.ReadUInt32LittleEndian(reply[28..]), BinaryPrimitives.ReadUInt32LittleEndian(reply[32..]));
}
