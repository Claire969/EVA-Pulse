namespace EvaPulse.Core.AccessPoints;

/// <summary>What happened to the connected BSSID between two Wi-Fi samples.</summary>
public enum AccessPointChangeKind
{
    /// <summary>First connected BSSID of the session: not an AP change.</summary>
    InitialAssociation,

    /// <summary>Connected to another BSSID with no disconnection observed between two samples.</summary>
    Roamed,

    /// <summary>The adapter is no longer associated.</summary>
    Disconnected,

    /// <summary>Associated again to the same BSSID as before the disconnection: not an AP change.</summary>
    Reconnected,

    /// <summary>Associated again, to a different BSSID than before the disconnection: counted as an AP change.</summary>
    ReconnectedToDifferentAp,
}

/// <summary>An observed change of the connected BSSID.</summary>
/// <param name="Kind">What was observed.</param>
/// <param name="AtUtc">Time of the sample that revealed it (not the exact moment of the change).</param>
/// <param name="PreviousBssid">BSSID before the change (for a reconnection: before the disconnection).</param>
/// <param name="NewBssid">BSSID after the change; null for <see cref="AccessPointChangeKind.Disconnected"/>.</param>
/// <param name="ObservedDisconnection">For a reconnection: time between the samples that showed the disconnection and the reconnection.</param>
public sealed record AccessPointChange(
    AccessPointChangeKind Kind,
    DateTimeOffset AtUtc,
    string? PreviousBssid,
    string? NewBssid,
    TimeSpan? ObservedDisconnection)
{
    /// <summary>True for the changes counted as AP changes (roaming or reconnection elsewhere).</summary>
    public bool IsApChange => Kind is AccessPointChangeKind.Roamed or AccessPointChangeKind.ReconnectedToDifferentAp;
}

/// <summary>
/// Detects connected-BSSID transitions from periodic Wi-Fi samples (about once per second).
/// </summary>
/// <remarks>
/// Only what the samples show is reported: a transition is known to have happened between two samples,
/// not exactly when, and a short interruption between two samples cannot be seen at all.
/// Samples without Wi-Fi information (privacy settings, service unavailable) are ignored, not treated as
/// a disconnection.
/// </remarks>
public sealed class RoamingTracker
{
    private string? _current;
    private string? _lastConnected;
    private DateTimeOffset? _disconnectedAt;

    /// <summary>AP changes observed since the last <see cref="Reset"/> (the initial association is not counted).</summary>
    public int ApChanges { get; private set; }

    public DateTimeOffset? LastApChangeUtc { get; private set; }

    /// <summary>When counting started.</summary>
    public DateTimeOffset? SinceUtc { get; private set; }

    public string? CurrentBssid => _current;

    /// <summary>
    /// Feeds one sample: the connected BSSID, or null when the adapter is not associated.
    /// Returns the change it reveals, or null when nothing changed.
    /// </summary>
    public AccessPointChange? Observe(string? connectedBssid, DateTimeOffset utc)
    {
        SinceUtc ??= utc;
        var bssid = Normalize(connectedBssid);

        if (bssid is null)
        {
            if (_current is null)
            {
                return null;
            }

            var previous = _current;
            _current = null;
            _disconnectedAt = utc;
            return new AccessPointChange(AccessPointChangeKind.Disconnected, utc, previous, null, null);
        }

        if (string.Equals(bssid, _current, StringComparison.Ordinal))
        {
            return null;
        }

        AccessPointChange change;
        if (_current is not null)
        {
            change = new AccessPointChange(AccessPointChangeKind.Roamed, utc, _current, bssid, null);
        }
        else if (_lastConnected is null)
        {
            change = new AccessPointChange(AccessPointChangeKind.InitialAssociation, utc, null, bssid, null);
        }
        else
        {
            var gap = _disconnectedAt is { } at && utc >= at ? utc - at : (TimeSpan?)null;
            change = string.Equals(bssid, _lastConnected, StringComparison.Ordinal)
                ? new AccessPointChange(AccessPointChangeKind.Reconnected, utc, _lastConnected, bssid, gap)
                : new AccessPointChange(AccessPointChangeKind.ReconnectedToDifferentAp, utc, _lastConnected, bssid, gap);
        }

        _current = bssid;
        _lastConnected = bssid;
        _disconnectedAt = null;
        if (change.IsApChange)
        {
            ApChanges++;
            LastApChangeUtc = utc;
        }

        return change;
    }

    /// <summary>Starts a new count (another adapter): the next association is an initial association.</summary>
    public void Reset()
    {
        _current = null;
        _lastConnected = null;
        _disconnectedAt = null;
        ApChanges = 0;
        LastApChangeUtc = null;
        SinceUtc = null;
    }

    private static string? Normalize(string? bssid) =>
        MacAddress.TryParse(bssid, out var mac) ? mac.ToString() : null;
}
