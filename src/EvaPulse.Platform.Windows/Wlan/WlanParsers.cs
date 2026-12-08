using System.Buffers.Binary;
using System.Text;

namespace EvaPulse.Platform.Windows.Wlan;

/// <summary>What WLAN_CONNECTION_ATTRIBUTES tells us.</summary>
/// <param name="InterfaceState">WLAN_INTERFACE_STATE (1 = connected).</param>
/// <param name="Ssid">Network name.</param>
/// <param name="Bssid">Access point radio MAC (6 bytes).</param>
/// <param name="PhyType">DOT11_PHY_TYPE.</param>
/// <param name="SignalQuality">WLAN_SIGNAL_QUALITY, 0–100.</param>
/// <param name="RxRateKbps">Negotiated receive rate, kbit/s.</param>
/// <param name="TxRateKbps">Negotiated transmit rate, kbit/s.</param>
public sealed record WlanConnection(int InterfaceState, string Ssid, byte[] Bssid, int PhyType, int SignalQuality, uint RxRateKbps, uint TxRateKbps)
{
    public bool IsConnected => InterfaceState == 1;
}

/// <summary>
/// Reads the WLAN API structures from raw bytes at documented x64 offsets (explicit and testable,
/// instead of relying on marshalling attributes).
/// </summary>
public static class WlanParsers
{
    // WLAN_CONNECTION_ATTRIBUTES:
    //   0  isState (4)   4 wlanConnectionMode (4)   8 strProfileName WCHAR[256] (512)
    // 520  WLAN_ASSOCIATION_ATTRIBUTES:
    //        520 DOT11_SSID { uSSIDLength (4), ucSSID[32] }   556 dot11BssType (4)
    //        560 dot11Bssid (6) + 2 padding                   568 dot11PhyType (4)
    //        572 uDot11PhyIndex (4)  576 wlanSignalQuality (4)  580 ulRxRate (4)  584 ulTxRate (4)
    // 588  WLAN_SECURITY_ATTRIBUTES ...
    public const int ConnectionAttributesMinimumSize = 588;

    // WLAN_BSS_LIST: dwTotalSize (4), dwNumberOfItems (4), WLAN_BSS_ENTRY[] (8-byte aligned, 360 bytes each).
    // WLAN_BSS_ENTRY: 0 DOT11_SSID (36)  36 uPhyId  40 dot11Bssid (6)  48 dot11BssType  52 dot11BssPhyType
    //   56 lRssi  60 uLinkQuality  64 bInRegDomain  66 usBeaconPeriod  72 ullTimestamp  80 ullHostTimestamp
    //   88 usCapabilityInformation  92 ulChCenterFrequency (kHz)  96 wlanRateSet (256)  352 ulIeOffset  356 ulIeSize
    public const int BssListHeaderSize = 8;
    public const int BssEntrySize = 360;

    public static WlanConnection? ParseConnectionAttributes(ReadOnlySpan<byte> data)
    {
        if (data.Length < ConnectionAttributesMinimumSize)
        {
            return null;
        }

        var state = BinaryPrimitives.ReadInt32LittleEndian(data);
        var ssidLength = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data[520..]), 32u);
        var ssid = Encoding.UTF8.GetString(data.Slice(524, ssidLength));
        var bssid = data.Slice(560, 6).ToArray();
        var phy = BinaryPrimitives.ReadInt32LittleEndian(data[568..]);
        var quality = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[576..]);
        var rx = BinaryPrimitives.ReadUInt32LittleEndian(data[580..]);
        var tx = BinaryPrimitives.ReadUInt32LittleEndian(data[584..]);
        return new WlanConnection(state, ssid, bssid, phy, quality, rx, tx);
    }

    /// <summary>Centre frequency (kHz) of the BSS entry with the given BSSID, if present in the list.</summary>
    public static uint? FindCenterFrequencyKHz(ReadOnlySpan<byte> bssList, ReadOnlySpan<byte> bssid)
    {
        if (bssList.Length < BssListHeaderSize || bssid.Length != 6)
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(bssList[4..]);
        for (var i = 0; i < count; i++)
        {
            var offset = BssListHeaderSize + (i * BssEntrySize);
            if (offset + BssEntrySize > bssList.Length)
            {
                break;
            }

            var entry = bssList.Slice(offset, BssEntrySize);
            if (entry.Slice(40, 6).SequenceEqual(bssid))
            {
                return BinaryPrimitives.ReadUInt32LittleEndian(entry[92..]);
            }
        }

        return null;
    }
}
