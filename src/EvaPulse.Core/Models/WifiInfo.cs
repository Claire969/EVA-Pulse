using System.Globalization;

namespace EvaPulse.Core.Models;

/// <summary>Overall state of the Wi-Fi information.</summary>
public enum WifiStatus
{
    /// <summary>Connected; individual fields may still be unavailable.</summary>
    Connected,

    /// <summary>Wireless adapter, not associated to a network.</summary>
    NotConnected,

    /// <summary>The selected adapter is not a Wi-Fi adapter.</summary>
    NotWireless,

    /// <summary>Windows refused the details (typically location privacy settings).</summary>
    AccessDenied,

    /// <summary>The WLAN service is not available.</summary>
    ServiceUnavailable,

    /// <summary>Another error; see <see cref="WifiInfo.Message"/>.</summary>
    Error,
}

/// <summary>Radio band.</summary>
public enum WifiBand
{
    Band2_4GHz,
    Band5GHz,
    Band6GHz,
}

/// <summary>
/// Wi-Fi connection details. Every value carries its provenance: measured by Windows,
/// estimated (and labelled as such) or unavailable. Nothing is invented.
/// </summary>
public sealed record WifiInfo
{
    public required WifiStatus Status { get; init; }

    /// <summary>Explanation for the user when something is unavailable.</summary>
    public string? Message { get; init; }

    public Reading<string> Ssid { get; init; }

    /// <summary>Access point radio MAC, "aa:bb:cc:dd:ee:ff".</summary>
    public Reading<string> Bssid { get; init; }

    /// <summary>Windows signal quality, 0–100 %.</summary>
    public Reading<int> SignalQualityPercent { get; init; }

    /// <summary>RSSI in dBm: measured by the driver, or estimated from signal quality (labelled).</summary>
    public Reading<int> RssiDbm { get; init; }

    public Reading<int> Channel { get; init; }

    public Reading<double> FrequencyMHz { get; init; }

    public Reading<WifiBand> Band { get; init; }

    /// <summary>e.g. "Wi-Fi 6 (802.11ax)".</summary>
    public Reading<string> Standard { get; init; }

    public Reading<double> TxRateMbps { get; init; }

    public Reading<double> RxRateMbps { get; init; }

    public static WifiInfo Unavailable(WifiStatus status, string message) => new() { Status = status, Message = message };
}

/// <summary>Pure Wi-Fi helper rules (no Windows dependency), unit-tested.</summary>
public static class WifiFacts
{
    /// <summary>Band from the centre frequency in MHz. Null outside Wi-Fi bands.</summary>
    public static WifiBand? BandFromFrequency(double mhz) => mhz switch
    {
        >= 2400 and < 2500 => WifiBand.Band2_4GHz,
        >= 5150 and < 5925 => WifiBand.Band5GHz,
        >= 5925 and <= 7125 => WifiBand.Band6GHz,
        _ => null,
    };

    /// <summary>
    /// Band from the channel number alone. Only possible when the radio standard cannot use
    /// 6 GHz (Wi-Fi 5 or older), because 6 GHz channel numbers overlap 2.4 GHz ones.
    /// </summary>
    public static WifiBand? BandFromChannel(int channel, int dot11PhyType)
    {
        if (dot11PhyType >= PhyHe)
        {
            return null; // Wi-Fi 6E/7 may be on 6 GHz: the channel alone is ambiguous.
        }

        return channel switch
        {
            >= 1 and <= 14 => WifiBand.Band2_4GHz,
            >= 32 and <= 177 => WifiBand.Band5GHz,
            _ => null,
        };
    }

    /// <summary>Windows DOT11_PHY_TYPE value of 802.11ax (HE).</summary>
    public const int PhyHe = 10;

    /// <summary>Readable standard name from DOT11_PHY_TYPE; Wi-Fi 6 on 6 GHz is Wi-Fi 6E.</summary>
    public static string? StandardName(int dot11PhyType, WifiBand? band) => dot11PhyType switch
    {
        4 => "802.11a",
        5 => "802.11b",
        6 => "802.11g",
        7 => "Wi-Fi 4 (802.11n)",
        8 => "Wi-Fi 5 (802.11ac)",
        9 => "802.11ad",
        10 => band == WifiBand.Band6GHz ? "Wi-Fi 6E (802.11ax)" : "Wi-Fi 6 (802.11ax)",
        11 => "Wi-Fi 7 (802.11be)",
        _ => null,
    };

    /// <summary>
    /// Estimated RSSI from Windows signal quality, using Microsoft's documented linear mapping
    /// (0 % = −100 dBm, 100 % = −50 dBm). Always shown as an estimate.
    /// </summary>
    public static int EstimateRssiFromQuality(int qualityPercent) =>
        (Math.Clamp(qualityPercent, 0, 100) / 2) - 100;

    public static string FormatBssid(ReadOnlySpan<byte> mac) =>
        string.Join(':', mac.ToArray().Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));

    public static string BandName(WifiBand band) => band switch
    {
        WifiBand.Band2_4GHz => "2.4 GHz",
        WifiBand.Band5GHz => "5 GHz",
        _ => "6 GHz",
    };
}
