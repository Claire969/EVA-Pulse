using EvaPulse.Core.Models;

namespace EvaPulse.Core.AccessPoints;

/// <summary>What was observed for one connected BSSID during the current session.</summary>
/// <remarks>
/// Signal figures come from the Wi-Fi reads made while connected to this BSSID. Windows may return a cached
/// value, so a read is not necessarily a new radio measurement. Measured and estimated RSSI are kept apart;
/// reads without RSSI are counted as missing and never filled in.
/// </remarks>
public sealed class AccessPointVisit
{
    internal AccessPointVisit(string bssid, DateTimeOffset firstSeenUtc)
    {
        Bssid = bssid;
        FirstSeenUtc = firstSeenUtc;
        LastSeenUtc = firstSeenUtc;
    }

    /// <summary>Canonical BSSID ("aa:bb:cc:dd:ee:ff").</summary>
    public string Bssid { get; }

    public DateTimeOffset FirstSeenUtc { get; }

    public DateTimeOffset LastSeenUtc { get; private set; }

    /// <summary>Number of times this BSSID became the connected access point (first association, AP change or reconnection).</summary>
    public int Associations { get; private set; }

    /// <summary>Wi-Fi reads while connected to this BSSID.</summary>
    public int Reads { get; private set; }

    public int MeasuredRssiReads { get; private set; }

    public int EstimatedRssiReads { get; private set; }

    public int MissingRssiReads => Reads - MeasuredRssiReads - EstimatedRssiReads;

    /// <summary>Strongest RSSI reported by the driver (dBm), or null when none was measured.</summary>
    public int? StrongestMeasuredRssi { get; private set; }

    /// <summary>Arithmetic mean of the measured dBm values (not a power average), or null.</summary>
    public double? MeanMeasuredRssi => MeasuredRssiReads == 0 ? null : (double)_measuredSum / MeasuredRssiReads;

    /// <summary>Strongest estimated RSSI (derived from signal quality), only meaningful when nothing was measured.</summary>
    public int? StrongestEstimatedRssi { get; private set; }

    public double? MeanEstimatedRssi => EstimatedRssiReads == 0 ? null : (double)_estimatedSum / EstimatedRssiReads;

    public int? LastChannel { get; private set; }

    public WifiBand? LastBand { get; private set; }

    public string? LastSsid { get; private set; }

    private long _measuredSum;
    private long _estimatedSum;

    internal void Associated(DateTimeOffset utc)
    {
        Associations++;
        LastSeenUtc = utc;
    }

    internal void Read(WifiInfo wifi, DateTimeOffset utc)
    {
        Reads++;
        LastSeenUtc = utc;
        if (wifi.RssiDbm.HasValue)
        {
            var rssi = wifi.RssiDbm.Value;
            if (wifi.RssiDbm.Source == ReadingSource.Measured)
            {
                MeasuredRssiReads++;
                _measuredSum += rssi;
                StrongestMeasuredRssi = StrongestMeasuredRssi is { } best ? Math.Max(best, rssi) : rssi;
            }
            else
            {
                EstimatedRssiReads++;
                _estimatedSum += rssi;
                StrongestEstimatedRssi = StrongestEstimatedRssi is { } best ? Math.Max(best, rssi) : rssi;
            }
        }

        if (wifi.Channel.HasValue)
        {
            LastChannel = wifi.Channel.Value;
        }

        if (wifi.Band.HasValue)
        {
            LastBand = wifi.Band.Value;
        }

        if (wifi.Ssid.HasValue && !string.IsNullOrEmpty(wifi.Ssid.Value))
        {
            LastSsid = wifi.Ssid.Value;
        }
    }
}

/// <summary>
/// Bounded history of the BSSIDs this computer was connected to during the session (since start-up or the
/// last adapter change). Separate from the persistent alias directory; nothing here is saved.
/// </summary>
public sealed class AccessPointSessionHistory
{
    /// <summary>At most this many BSSIDs are kept; the least recently seen one is dropped first.</summary>
    public const int MaximumEntries = 200;

    private readonly Dictionary<string, AccessPointVisit> _visits = new(StringComparer.Ordinal);

    public IReadOnlyCollection<AccessPointVisit> Visits => _visits.Values;

    /// <summary>Increases whenever something changes (for cheap UI refresh checks).</summary>
    public long Version { get; private set; }

    public void Clear()
    {
        _visits.Clear();
        Version++;
    }

    /// <summary>Records an association reported by <see cref="RoamingTracker"/> (initial, AP change or reconnection).</summary>
    public void Associated(AccessPointChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.NewBssid is null)
        {
            return; // disconnection: nothing to record per BSSID
        }

        Visit(change.NewBssid, change.AtUtc)?.Associated(change.AtUtc);
        Version++;
    }

    /// <summary>Adds one Wi-Fi read made while connected to <paramref name="bssid"/>.</summary>
    public void Read(string bssid, WifiInfo wifi, DateTimeOffset utc)
    {
        ArgumentNullException.ThrowIfNull(wifi);
        Visit(bssid, utc)?.Read(wifi, utc);
        Version++;
    }

    public AccessPointVisit? Find(string? bssid) =>
        MacAddress.TryParse(bssid, out var mac) && _visits.TryGetValue(mac.ToString(), out var visit) ? visit : null;

    private AccessPointVisit? Visit(string bssid, DateTimeOffset utc)
    {
        if (!MacAddress.TryParse(bssid, out var mac))
        {
            return null;
        }

        var key = mac.ToString();
        if (_visits.TryGetValue(key, out var visit))
        {
            return visit;
        }

        if (_visits.Count >= MaximumEntries)
        {
            var oldest = _visits.Values.OrderBy(v => v.LastSeenUtc).First();
            _visits.Remove(oldest.Bssid);
        }

        visit = new AccessPointVisit(key, utc);
        _visits[key] = visit;
        return visit;
    }
}
