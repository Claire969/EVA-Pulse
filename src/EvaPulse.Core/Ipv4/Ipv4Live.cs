using System.Globalization;
using System.Net;

namespace EvaPulse.Core.Ipv4;

/// <summary>Link state of an interface, independent of IP.</summary>
public enum LinkState
{
    /// <summary>Not read yet.</summary>
    Unknown,

    /// <summary>The interface no longer exists (removed, renamed by Windows, disabled).</summary>
    Missing,

    /// <summary>Cable unplugged / not associated.</summary>
    Down,

    Up,
}

/// <summary>IPv4 address state, truthful and coarse: Windows does not expose individual DHCP exchange steps.</summary>
public enum AddressState
{
    /// <summary>Not read yet, or no link.</summary>
    None,

    /// <summary>Link up, DHCP enabled, no usable address yet (waiting for a lease).</summary>
    Waiting,

    /// <summary>Only a 169.254.x.x address: no DHCP answer so far.</summary>
    SelfAssigned,

    /// <summary>Usable address obtained by DHCP.</summary>
    Dhcp,

    /// <summary>Usable static address.</summary>
    Static,

    /// <summary>Link up but IPv4 mode unknown or no IPv4 at all.</summary>
    Unknown,
}

/// <summary>Classification of a snapshot. Pure.</summary>
public static class Ipv4Status
{
    public static LinkState LinkOf(Ipv4Snapshot? snapshot) =>
        snapshot is null ? LinkState.Missing : snapshot.IsUp ? LinkState.Up : LinkState.Down;

    public static AddressState AddressOf(Ipv4Snapshot? snapshot)
    {
        if (snapshot is null || !snapshot.IsUp)
        {
            return AddressState.None;
        }

        if (snapshot.PrimaryAddress is not null)
        {
            return snapshot.AddressMode switch
            {
                Ipv4Mode.Automatic => AddressState.Dhcp,
                Ipv4Mode.Static => AddressState.Static,
                _ => AddressState.Unknown,
            };
        }

        if (snapshot.Addresses.Any(a => a.IsAutomaticPrivate))
        {
            return AddressState.SelfAssigned;
        }

        return snapshot.AddressMode == Ipv4Mode.Automatic ? AddressState.Waiting : AddressState.Unknown;
    }

    /// <summary>
    /// The DHCP configuration worth remembering for this interface: the address actually in use when it came from DHCP,
    /// otherwise nothing (a lease recorded by Windows for a previous connection is not "current").
    /// </summary>
    /// <param name="snapshot">Current snapshot.</param>
    public static DhcpLease? CurrentLease(Ipv4Snapshot? snapshot)
    {
        if (AddressOf(snapshot) != AddressState.Dhcp || snapshot!.PrimaryAddress is not { } primary)
        {
            return null;
        }

        var recorded = snapshot.RecordedLease is { } r && r.Address.Equals(primary.Address) ? r : null;
        return new DhcpLease(
            primary.Address,
            primary.PrefixLength,
            snapshot.Gateway,
            snapshot.DnsServers,
            snapshot.DhcpServer ?? recorded?.Server,
            recorded?.ObtainedUtc,
            recorded?.ExpiresUtc);
    }
}

/// <summary>Last DHCP configuration seen on one interface (stable GUID), remembered for "Load DHCP".</summary>
/// <param name="AdapterId">Interface GUID; never reused for another interface.</param>
/// <param name="Lease">DHCP configuration.</param>
/// <param name="ObservedUtc">When EVA Pulse saw it in use.</param>
public sealed record DhcpCacheEntry(string AdapterId, DhcpLease Lease, DateTimeOffset ObservedUtc)
{
    /// <summary>Older than this, the cached lease is shown as stale.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(12);

    public bool IsStale(DateTimeOffset now) => now - ObservedUtc > StaleAfter;
}

// ----- Conflict check before writing a static address --------------------------------------------------------

/// <summary>Outcome of the pre-write address check.</summary>
public enum ConflictOutcome
{
    /// <summary>The address does not change (this interface already has it): nothing to check.</summary>
    NotNeeded,

    /// <summary>A device answered for the address on this interface's link: the write is blocked.</summary>
    InUse,

    /// <summary>Another local interface of this computer already has the address: the write is blocked.</summary>
    LocalDuplicate,

    /// <summary>Checked from this interface, nobody answered. Not a proof the address is free.</summary>
    NoConflictDetected,

    /// <summary>No check was possible (off-link, no usable source, link down…): the user must confirm to proceed.</summary>
    UnableToVerify,
}

/// <summary>Result of the pre-write check.</summary>
/// <param name="Outcome">Outcome.</param>
/// <param name="Message">Plain-English explanation, always stating the limits.</param>
public sealed record ConflictVerdict(ConflictOutcome Outcome, string Message)
{
    public bool Blocks => Outcome is ConflictOutcome.InUse or ConflictOutcome.LocalDuplicate;

    public bool NeedsConfirmation => Outcome == ConflictOutcome.UnableToVerify;
}

/// <summary>Decides what can be checked, and what the answers mean. Pure; the platform sends the probes.</summary>
public static class ConflictRules
{
    /// <summary>
    /// Before probing: returns a final verdict when no probe is needed or possible, or null when the candidate can be
    /// checked from <paramref name="current"/>'s own address on its link (never through another interface).
    /// </summary>
    /// <param name="candidate">Address to write.</param>
    /// <param name="current">Interface now.</param>
    /// <param name="otherLocalAddresses">IPv4 addresses of the computer's other interfaces.</param>
    public static ConflictVerdict? BeforeProbe(IPAddress candidate, Ipv4Snapshot? current, IEnumerable<IPAddress> otherLocalAddresses)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(otherLocalAddresses);
        if (current?.Addresses.Any(a => a.Address.Equals(candidate)) == true)
        {
            return new ConflictVerdict(ConflictOutcome.NotNeeded, $"{candidate} is already this interface's own address: not checked.");
        }

        if (otherLocalAddresses.Any(a => a.Equals(candidate)))
        {
            return new ConflictVerdict(ConflictOutcome.LocalDuplicate, $"{candidate} is already used by another interface of this computer. Choose another address.");
        }

        if (current is null || !current.IsUp)
        {
            return new ConflictVerdict(ConflictOutcome.UnableToVerify, "Unable to verify: the interface is disconnected. Nothing can be checked on its link.");
        }

        if (current.PrimaryAddress is not { } source)
        {
            return new ConflictVerdict(ConflictOutcome.UnableToVerify, "Unable to verify: the interface has no usable IPv4 address to check from.");
        }

        return Ipv4Math.SameSubnet(source.Address, candidate, source.PrefixLength)
            ? null
            : new ConflictVerdict(ConflictOutcome.UnableToVerify, string.Create(CultureInfo.InvariantCulture,
                $"Unable to verify: {candidate} is not on the interface's current subnet ({source}); checking it would go through a router or another interface."));
    }

    /// <summary>Combines the on-link answers (ICMP echo bound to the interface's address, and ARP).</summary>
    /// <param name="candidate">Address checked.</param>
    /// <param name="icmpReplied">True: an echo reply came back; null: ICMP not sent or failed locally.</param>
    /// <param name="arp">ARP check, or null.</param>
    public static ConflictVerdict AfterProbe(IPAddress candidate, bool? icmpReplied, AddressCheck? arp)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (arp?.Outcome == AddressCheckOutcome.InUse)
        {
            return new ConflictVerdict(ConflictOutcome.InUse, arp.Message + " The change is blocked.");
        }

        if (arp?.Outcome == AddressCheckOutcome.Ambiguous)
        {
            return new ConflictVerdict(ConflictOutcome.UnableToVerify, "Unable to verify: " + arp.Message);
        }

        if (icmpReplied == true)
        {
            return new ConflictVerdict(ConflictOutcome.InUse, $"{candidate} answered a ping on this link: the address is in use. The change is blocked.");
        }

        if (icmpReplied is null && arp?.Outcome is not AddressCheckOutcome.NoAnswer)
        {
            return new ConflictVerdict(ConflictOutcome.UnableToVerify, $"Unable to verify {candidate}: neither the ping nor the ARP check could be made.");
        }

        return new ConflictVerdict(ConflictOutcome.NoConflictDetected,
            $"No conflict detected for {candidate} (no ping or ARP answer on this link). This does not prove the address is free: a device that is off or filtering would not answer.");
    }
}

// ----- DHCP renew / release ----------------------------------------------------------------------------------

/// <summary>Native DHCP client calls (IpRenewAddress / IpReleaseAddress), addressed by interface index and GUID.</summary>
public interface IDhcpLeaseNative
{
    /// <summary>Win32 result code (0 = success).</summary>
    /// <param name="interfaceIndex">Current index.</param>
    /// <param name="adapterId">Interface GUID.</param>
    int Renew(int interfaceIndex, string adapterId);

    /// <summary>Win32 result code (0 = success).</summary>
    /// <param name="interfaceIndex">Current index.</param>
    /// <param name="adapterId">Interface GUID.</param>
    int Release(int interfaceIndex, string adapterId);
}

/// <summary>Renew / release requested from the application (tries without elevation first, then through the helper).</summary>
public interface IDhcpLeaseControl
{
    /// <summary>Renews (or releases then renews) the DHCP lease of one interface.</summary>
    /// <param name="adapterId">Interface GUID.</param>
    /// <param name="adapterName">Display name.</param>
    /// <param name="releaseFirst">Release &amp; Renew (interrupts connectivity).</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    Task<DhcpOperationResult> RenewAsync(string adapterId, string adapterName, bool releaseFirst, CancellationToken cancellationToken);
}

/// <summary>Result of a renew / release.</summary>
/// <param name="Succeeded">Windows reported success (not a guarantee of a new address).</param>
/// <param name="Message">Plain English.</param>
/// <param name="Elevated">True when it went through the administrator prompt.</param>
public sealed record DhcpOperationResult(bool Succeeded, string Message, bool Elevated);

/// <summary>Flushes the Windows DNS client cache (machine-wide, all interfaces).</summary>
public interface IDnsCacheFlusher
{
    /// <summary>True when Windows reported success.</summary>
    Task<bool> FlushAsync(CancellationToken cancellationToken);
}

/// <summary>Watches Windows network change notifications (interfaces, addresses, routes). Raised on any thread.</summary>
public interface INetworkChangeNotifier
{
    event EventHandler? Changed;
}
