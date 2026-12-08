using System.Net;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Abstractions;

/// <summary>Lists adapters and reads their IP configuration. Read-only. Implemented by the platform layer.</summary>
public interface INetworkAdapterService
{
    /// <summary>Ethernet, Wi-Fi and other physical-looking adapters (loopback and tunnels excluded).</summary>
    IReadOnlyList<NetworkAdapterInfo> GetAdapters();

    /// <summary>IP configuration of an adapter, or null if it no longer exists.</summary>
    IpConfiguration? GetIpConfiguration(string adapterId);
}

/// <summary>Reads Wi-Fi connection details. Read-only. Never throws for "no information".</summary>
public interface IWirelessInformationService
{
    WifiInfo GetWifiInfo(string adapterId);
}

/// <summary>Native suspend / resume notifications from the operating system.</summary>
public interface IPowerEventSource
{
    /// <summary>Raised on any thread.</summary>
    event EventHandler<PowerEvent>? PowerChanged;
}

/// <summary>A real operating-system power transition (not a guess from timing).</summary>
public enum PowerEvent
{
    /// <summary>The computer is about to sleep or hibernate.</summary>
    Suspending,

    /// <summary>The computer resumed from sleep or hibernation.</summary>
    Resumed,
}

/// <summary>Optional public IP lookup over HTTPS. Never polls on its own.</summary>
public interface IPublicIpService
{
    /// <summary>
    /// Looks up the public IP, binding the connection to <paramref name="sourceAddress"/> when given.
    /// Results are cached; the service refuses to call the remote service more often than its minimum interval.
    /// </summary>
    Task<PublicIpResult> LookupAsync(IPAddress? sourceAddress, CancellationToken cancellationToken);
}

/// <summary>Public IP lookup result.</summary>
/// <param name="Address">Measured address, or unavailable with a reason.</param>
/// <param name="RetrievedAtUtc">When the remote service answered; null if it never did.</param>
/// <param name="Note">Binding limitations and source, always shown with the value.</param>
/// <param name="FromCache">True when no new request was made.</param>
public sealed record PublicIpResult(Reading<IPAddress> Address, DateTimeOffset? RetrievedAtUtc, string Note, bool FromCache);
