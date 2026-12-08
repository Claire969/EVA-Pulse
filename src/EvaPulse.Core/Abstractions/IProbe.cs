using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Core.Abstractions;

/// <summary>
/// One probe implementation (ICMP, DNS, or a simulator). Stateless with respect to the
/// target: everything needed is in the <see cref="ProbeRequest"/>.
/// </summary>
/// <remarks>
/// Contract:
/// <list type="bullet">
/// <item>Return a <see cref="ProbeResponse"/> describing what actually happened.
/// Never invent a response time.</item>
/// <item>Honour <see cref="ProbeRequest.Timeout"/> and return <see cref="ProbeResponse.Timeout"/>
/// when it elapses. The engine also enforces a hard deadline as a safety net.</item>
/// <item>Honour the cancellation token and release every network resource on cancellation.</item>
/// <item>Be safe to call concurrently (requests overlap when the timeout exceeds the interval).</item>
/// <item>Read-only: never change any network configuration.</item>
/// </list>
/// </remarks>
public interface IProbe
{
    /// <summary>The probe kind this implementation serves.</summary>
    ProbeKind Kind { get; }

    /// <summary><see cref="SampleOrigin.Simulated"/> for simulators; results are flagged accordingly.</summary>
    SampleOrigin Origin { get; }

    ValueTask<ProbeResponse> ExecuteAsync(ProbeRequest request, CancellationToken cancellationToken);
}

/// <summary>Provides the state of the selected network adapter. Implemented by the platform layer.</summary>
public interface INetworkStateSource
{
    /// <summary>Current state of the selected adapter.</summary>
    NetworkState Current { get; }

    /// <summary>Raised whenever the selected adapter's connectivity or IP configuration changes. May be raised on any thread.</summary>
    event EventHandler<NetworkState>? StateChanged;
}

/// <summary>Network state source whose adapter can be changed (the selected adapter).</summary>
public interface IAdapterNetworkStateSource : INetworkStateSource
{
    /// <summary>Identifier of the adapter currently followed.</summary>
    string AdapterId { get; }

    /// <summary>Follows another adapter and notifies immediately.</summary>
    void SelectAdapter(string adapterId);
}
