using System.Buffers.Binary;
using System.Runtime.InteropServices;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Models;
using EvaPulse.Platform.Windows.Native;

namespace EvaPulse.Platform.Windows.Wlan;

/// <summary>
/// Wi-Fi details through the native WLAN API (read-only). Every value is labelled measured,
/// estimated or unavailable; a missing value is never invented.
/// </summary>
public sealed class WindowsWirelessInformationService : IWirelessInformationService, IDisposable
{
    internal const string LocationMessage =
        "Windows hides Wi-Fi details from desktop apps. To show them: Settings > Privacy & security > Location, " +
        "turn on Location services and \"Let desktop apps access your location\". EVA Pulse never changes this setting.";

    private readonly Lock _gate = new();
    private IntPtr _client;
    private bool _disposed;

    public WifiInfo GetWifiInfo(string adapterId)
    {
        if (!Guid.TryParse(adapterId, out var guid))
        {
            return WifiInfo.Unavailable(WifiStatus.NotWireless, "Not a Wi-Fi adapter.");
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_client == IntPtr.Zero)
            {
                var open = NativeMethods.WlanOpenHandle(NativeMethods.WlanClientVersion2, IntPtr.Zero, out _, out var client);
                if (open != NativeMethods.ErrorSuccess)
                {
                    return WifiInfo.Unavailable(WifiStatus.ServiceUnavailable,
                        open == NativeMethods.ErrorServiceNotActive
                            ? "The Windows WLAN service (WLAN AutoConfig) is not running."
                            : $"The Windows WLAN service is unavailable (error {open}).");
                }

                _client = client;
            }

            return Read(_client, guid);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_client != IntPtr.Zero)
            {
                NativeMethods.WlanCloseHandle(_client, IntPtr.Zero);
                _client = IntPtr.Zero;
            }
        }
    }

    private static WifiInfo Read(IntPtr client, Guid guid)
    {
        var (code, data) = Query(client, guid, NativeMethods.WlanIntfOpcodeCurrentConnection);
        switch (code)
        {
            case NativeMethods.ErrorSuccess:
                break;
            case NativeMethods.ErrorAccessDenied:
                return WifiInfo.Unavailable(WifiStatus.AccessDenied, LocationMessage);
            case NativeMethods.ErrorInvalidState:
                return WifiInfo.Unavailable(WifiStatus.NotConnected, "Wi-Fi is not connected.");
            case NativeMethods.ErrorNotFound:
            case NativeMethods.ErrorInvalidParameter:
                return WifiInfo.Unavailable(WifiStatus.NotWireless, "Not a Wi-Fi adapter.");
            default:
                return WifiInfo.Unavailable(WifiStatus.Error, $"Wi-Fi details unavailable (WLAN error {code}).");
        }

        var connection = data is null ? null : WlanParsers.ParseConnectionAttributes(data);
        if (connection is null)
        {
            return WifiInfo.Unavailable(WifiStatus.Error, "Wi-Fi details could not be read.");
        }

        if (!connection.IsConnected)
        {
            return WifiInfo.Unavailable(WifiStatus.NotConnected, "Wi-Fi is not connected.");
        }

        // Some Windows versions return the structure but blank the SSID/BSSID when location is denied.
        var hidden = connection.Ssid.Length == 0 && connection.Bssid.All(b => b == 0);

        var channel = QueryUInt32(client, guid, NativeMethods.WlanIntfOpcodeChannelNumber);
        var rssi = QueryInt32(client, guid, NativeMethods.WlanIntfOpcodeRssi);
        var frequencyKHz = hidden ? null : CenterFrequencyKHz(client, guid, connection.Bssid);

        Reading<WifiBand> band;
        Reading<double> frequency;
        if (frequencyKHz is { } khz && WifiFacts.BandFromFrequency(khz / 1000.0) is { } measuredBand)
        {
            band = Reading<WifiBand>.Measured(measuredBand);
            frequency = Reading<double>.Measured(khz / 1000.0);
        }
        else
        {
            frequency = Reading<double>.Unavailable("Frequency not reported by Windows");
            band = channel is { } ch && WifiFacts.BandFromChannel((int)ch, connection.PhyType) is { } derived
                ? Reading<WifiBand>.Estimated(derived, "Derived from the channel number")
                : Reading<WifiBand>.Unavailable("Band cannot be determined from the channel alone");
        }

        var bandValue = band.HasValue ? band.Value : (WifiBand?)null;
        var standard = WifiFacts.StandardName(connection.PhyType, bandValue);

        return new WifiInfo
        {
            Status = WifiStatus.Connected,
            Message = hidden ? LocationMessage : null,
            Ssid = hidden ? Reading<string>.Unavailable(LocationMessage) : Reading<string>.Measured(connection.Ssid),
            Bssid = hidden ? Reading<string>.Unavailable(LocationMessage) : Reading<string>.Measured(WifiFacts.FormatBssid(connection.Bssid)),
            SignalQualityPercent = Reading<int>.Measured(connection.SignalQuality),
            RssiDbm = rssi is { } dbm
                ? Reading<int>.Measured(dbm)
                : Reading<int>.Estimated(WifiFacts.EstimateRssiFromQuality(connection.SignalQuality), "Estimated from signal quality (the driver does not report RSSI)"),
            Channel = channel is { } c ? Reading<int>.Measured((int)c) : Reading<int>.Unavailable("Channel not reported"),
            FrequencyMHz = frequency,
            Band = band,
            Standard = standard is null ? Reading<string>.Unavailable("Unknown radio type") : Reading<string>.Measured(standard),
            RxRateMbps = connection.RxRateKbps > 0 ? Reading<double>.Measured(connection.RxRateKbps / 1000.0) : Reading<double>.Unavailable("Not reported"),
            TxRateMbps = connection.TxRateKbps > 0 ? Reading<double>.Measured(connection.TxRateKbps / 1000.0) : Reading<double>.Unavailable("Not reported"),
        };
    }

    private static (int Code, byte[]? Data) Query(IntPtr client, Guid guid, uint opcode)
    {
        var code = NativeMethods.WlanQueryInterface(client, ref guid, opcode, IntPtr.Zero, out var size, out var pointer, IntPtr.Zero);
        if (code != NativeMethods.ErrorSuccess || pointer == IntPtr.Zero)
        {
            return (code == NativeMethods.ErrorSuccess ? NativeMethods.ErrorNotFound : code, null);
        }

        try
        {
            var data = new byte[size];
            Marshal.Copy(pointer, data, 0, (int)size);
            return (code, data);
        }
        finally
        {
            NativeMethods.WlanFreeMemory(pointer);
        }
    }

    private static uint? QueryUInt32(IntPtr client, Guid guid, uint opcode)
    {
        var (code, data) = Query(client, guid, opcode);
        return code == NativeMethods.ErrorSuccess && data is { Length: >= 4 } ? BinaryPrimitives.ReadUInt32LittleEndian(data) : null;
    }

    private static int? QueryInt32(IntPtr client, Guid guid, uint opcode)
    {
        var (code, data) = Query(client, guid, opcode);
        return code == NativeMethods.ErrorSuccess && data is { Length: >= 4 } ? BinaryPrimitives.ReadInt32LittleEndian(data) : null;
    }

    private static uint? CenterFrequencyKHz(IntPtr client, Guid guid, byte[] bssid)
    {
        var code = NativeMethods.WlanGetNetworkBssList(client, ref guid, IntPtr.Zero, NativeMethods.Dot11BssTypeAny, false, IntPtr.Zero, out var list);
        if (code != NativeMethods.ErrorSuccess || list == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var total = Marshal.ReadInt32(list);
            if (total < WlanParsers.BssListHeaderSize || total > 4 * 1024 * 1024)
            {
                return null;
            }

            var data = new byte[total];
            Marshal.Copy(list, data, 0, total);
            return WlanParsers.FindCenterFrequencyKHz(data, bssid);
        }
        finally
        {
            NativeMethods.WlanFreeMemory(list);
        }
    }
}
