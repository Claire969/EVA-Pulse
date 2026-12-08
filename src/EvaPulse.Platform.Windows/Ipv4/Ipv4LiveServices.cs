using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using EvaPulse.Core.Ipv4;
using EvaPulse.Platform.Windows.Native;

namespace EvaPulse.Platform.Windows.Ipv4;

/// <summary>
/// Windows network change notifications for the IP Configuration instances: IP interface changes (link connected /
/// disconnected, parameters) through NotifyIpInterfaceChange, and address changes through .NET NetworkChange.
/// One notifier for the whole application; instances decide whether the change concerns them by re-reading.
/// </summary>
public sealed class WindowsNetworkChangeNotifier : INetworkChangeNotifier, IDisposable
{
    private readonly NativeMethods.InterfaceChangeCallback _callback; // kept alive for the native side
    private IntPtr _handle;

    public WindowsNetworkChangeNotifier()
    {
        _callback = (_, _, _) => Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            if (NativeMethods.NotifyIpInterfaceChange(NativeMethods.AfUnspec, _callback, IntPtr.Zero, false, out var handle) == NativeMethods.ErrorSuccess)
            {
                _handle = handle;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _handle = IntPtr.Zero; // address notifications and the fallback polling still work
        }

        NetworkChange.NetworkAddressChanged += OnChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailability;
    }

    public event EventHandler? Changed;

    /// <summary>True when interface (link) notifications are active.</summary>
    public bool InterfaceNotificationsActive => _handle != IntPtr.Zero;

    private void OnChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    private void OnAvailability(object? sender, NetworkAvailabilityEventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailability;
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            NativeMethods.CancelMibChangeNotify2(handle);
        }
    }
}

/// <summary>IpRenewAddress / IpReleaseAddress for one interface (index + "\\DEVICE\\TCPIP_{GUID}").</summary>
public sealed class DhcpLeaseNative : IDhcpLeaseNative
{
    public int Renew(int interfaceIndex, string adapterId)
    {
        var map = Map(interfaceIndex, adapterId);
        return NativeMethods.IpRenewAddress(ref map);
    }

    public int Release(int interfaceIndex, string adapterId)
    {
        var map = Map(interfaceIndex, adapterId);
        return NativeMethods.IpReleaseAddress(ref map);
    }

    /// <summary>Adapter name as the DHCP client API expects it. Pure, unit-tested.</summary>
    internal static string DeviceName(string adapterId) => @"\DEVICE\TCPIP_" + adapterId;

    private static NativeMethods.IpAdapterIndexMap Map(int interfaceIndex, string adapterId) =>
        new() { Index = (uint)interfaceIndex, Name = DeviceName(adapterId) };
}

/// <summary>
/// Renew / Release &amp; Renew from the application: tried without elevation first; if Windows answers "access denied",
/// the same operation goes through the elevated helper (administrator prompt).
/// </summary>
public sealed class DhcpLeaseControl : IDhcpLeaseControl
{
    private readonly IIpv4ConfigurationReader _reader;
    private readonly IDhcpLeaseNative _native;
    private readonly IIpv4ConfigurationWriter? _elevated;

    public DhcpLeaseControl(IIpv4ConfigurationReader reader, IDhcpLeaseNative native, IIpv4ConfigurationWriter? elevated)
    {
        _reader = reader;
        _native = native;
        _elevated = elevated;
    }

    public async Task<DhcpOperationResult> RenewAsync(string adapterId, string adapterName, bool releaseFirst, CancellationToken cancellationToken)
    {
        var current = _reader.Read(adapterId);
        if (current is null || current.InterfaceIndex is not { } index)
        {
            return new DhcpOperationResult(false, "The interface was not found.", false);
        }

        if (current.AddressMode != Ipv4Mode.Automatic)
        {
            return new DhcpOperationResult(false, "The interface uses a static address: there is no DHCP lease to renew.", false);
        }

        var code = await Task.Run(() =>
        {
            if (releaseFirst)
            {
                var released = _native.Release(index, adapterId);
                if (released != NativeMethods.ErrorSuccess)
                {
                    return released;
                }
            }

            return _native.Renew(index, adapterId);
        }, cancellationToken).ConfigureAwait(false);

        if (code == NativeMethods.ErrorSuccess)
        {
            return new DhcpOperationResult(true, "Windows reported the request as done (the lease may be the same).", false);
        }

        if (code != NativeMethods.ErrorAccessDenied || _elevated is null)
        {
            return new DhcpOperationResult(false, $"Windows reported error {code}: {new Win32Exception(code).Message}", false);
        }

        var result = await _elevated.ApplyAsync(new Ipv4ChangeRequest
        {
            RequestId = Guid.NewGuid(),
            Operation = releaseFirst ? Ipv4Operation.ReleaseRenew : Ipv4Operation.Renew,
            AdapterId = adapterId,
            AdapterName = adapterName,
            ExpectedFingerprint = current.Fingerprint(),
            Target = Ipv4Target.Automatic,
        }, cancellationToken).ConfigureAwait(false);
        return new DhcpOperationResult(result.Outcome == Ipv4ChangeOutcome.Applied, result.Message, true);
    }
}

/// <summary>DnsFlushResolverCache (machine-wide; works without administrator rights).</summary>
public sealed class DnsCacheFlusher : IDnsCacheFlusher
{
    public Task<bool> FlushAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        try
        {
            return NativeMethods.DnsFlushResolverCache();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            Debug.WriteLine(ex);
            return false;
        }
    }, cancellationToken);
}
