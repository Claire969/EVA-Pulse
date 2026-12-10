using System.Runtime.InteropServices;

namespace EvaPulse.Platform.Windows.Native;

/// <summary>
/// Every native Windows function EVA Pulse calls, in one place for review.
/// All of them only read information or send probes; none changes any configuration,
/// and none needs administrator rights. (Phase 6.2 IPv4 changes go through netsh in the separate elevated
/// helper, never through this class.)
/// </summary>
internal static class NativeMethods
{
    // ----- Win32 error codes ----------------------------------------------------------------------
    public const int ErrorSuccess = 0;
    public const int ErrorAccessDenied = 5;
    public const int ErrorInvalidParameter = 87;
    public const int ErrorIoPending = 997;
    public const int ErrorServiceNotActive = 1062;
    public const int ErrorNotFound = 1168;
    public const int ErrorInvalidState = 5023;

    // ----- iphlpapi.dll: routing ----------------------------------------------------------------------

    /// <summary>Index of the interface Windows would use to reach <paramref name="destinationAddress"/> (network byte order).</summary>
    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int GetBestInterface(uint destinationAddress, out uint bestInterfaceIndex);

    /// <summary>IPv4 or IPv6 route table (MIB_IPFORWARD_TABLE2); free with <see cref="FreeMibTable"/>. Read-only.</summary>
    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int GetIpForwardTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern void FreeMibTable(IntPtr memory);

    /// <summary>
    /// Phase 6.4: the route (MIB_IPFORWARD_ROW2) Windows selects for a source / destination pair (SOCKADDR_INET
    /// buffers). Read-only query; used to verify that a probe leaves through the intended interface.
    /// </summary>
    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int GetBestRoute2(IntPtr interfaceLuid, uint interfaceIndex, IntPtr sourceAddress, IntPtr destinationAddress,
        uint addressSortOptions, IntPtr bestRoute, IntPtr bestSourceAddress);

    /// <summary>Phase 6.4: interface GUID → LUID (read-only).</summary>
    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int ConvertInterfaceGuidToLuid(ref Guid interfaceGuid, out ulong interfaceLuid);

    /// <summary>Phase 6.4: interface LUID → index (read-only).</summary>
    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int ConvertInterfaceLuidToIndex(ref ulong interfaceLuid, out uint interfaceIndex);

    public const int ErrorNetworkUnreachable = 1231;
    public const int ErrorHostUnreachable = 1232;

    /// <summary>
    /// Phase 6.2: one ARP request for <paramref name="destinationAddress"/> from <paramref name="sourceAddress"/>
    /// (both network byte order). Used only for the explicit, best-effort "Check address" of the IPv4 editor —
    /// one address at a time, never a scan.
    /// </summary>
    /// <summary>
    /// r5.4.4: the IPv4 neighbour (ARP) cache, MIB_IPNETTABLE — read-only, sends nothing. Used to tell an ARP answer
    /// that may come from the cache or from the gateway (proxy ARP) from a fresh answer of the target.
    /// </summary>
    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int GetIpNetTable(IntPtr table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order);

    public const int ErrorInsufficientBuffer = 122;

    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int SendARP(uint destinationAddress, uint sourceAddress, byte[] macAddress, ref uint physicalAddressLength);

    // ----- Phase 6.2 revision 2: change notifications, DHCP renew / release, DNS cache -------------------------

    /// <summary>Callback of NotifyIpInterfaceChange (runs on a system thread).</summary>
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void InterfaceChangeCallback(IntPtr callerContext, IntPtr row, int notificationType);

    /// <summary>Notifies changes of IP interfaces (connected state, parameters). Read-only notification.</summary>
    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int NotifyIpInterfaceChange(ushort family, InterfaceChangeCallback callback, IntPtr callerContext,
        [MarshalAs(UnmanagedType.U1)] bool initialNotification, out IntPtr notificationHandle);

    [DllImport("iphlpapi.dll", SetLastError = false)]
    public static extern int CancelMibChangeNotify2(IntPtr notificationHandle);

    /// <summary>IP_ADAPTER_INDEX_MAP: interface index and "\DEVICE\TCPIP_{GUID}".</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct IpAdapterIndexMap
    {
        public uint Index;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Name;
    }

    /// <summary>Renews the DHCP lease of one adapter (DHCP client). Used only on explicit user request.</summary>
    [DllImport("iphlpapi.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    public static extern int IpRenewAddress(ref IpAdapterIndexMap adapterInfo);

    /// <summary>Releases the DHCP lease of one adapter. Used only on explicit "Release &amp; Renew".</summary>
    [DllImport("iphlpapi.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    public static extern int IpReleaseAddress(ref IpAdapterIndexMap adapterInfo);

    /// <summary>Flushes the DNS client cache (machine-wide). What "ipconfig /flushdns" calls. Explicit user request only.</summary>
    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DnsFlushResolverCache();

    public const ushort AfUnspec = 0;
    public const ushort AfInet = 2;
    public const int ErrorBadNetName = 67;
    public const int ErrorGenFailure = 31;

    // ----- iphlpapi.dll: ICMP ---------------------------------------------------------------------------

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern IntPtr IcmpCreateFile();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern IntPtr Icmp6CreateFile();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IcmpCloseHandle(IntPtr icmpHandle);

    /// <summary>IPv4 echo bound to a source address. With an event handle it completes asynchronously (ERROR_IO_PENDING).</summary>
    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern uint IcmpSendEcho2Ex(
        IntPtr icmpHandle,
        IntPtr eventHandle,
        IntPtr apcRoutine,
        IntPtr apcContext,
        uint sourceAddress,
        uint destinationAddress,
        IntPtr requestData,
        ushort requestSize,
        IntPtr requestOptions,
        IntPtr replyBuffer,
        uint replySize,
        uint timeout);

    /// <summary>IPv6 echo; source and destination are SOCKADDR_IN6 structures.</summary>
    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern uint Icmp6SendEcho2(
        IntPtr icmpHandle,
        IntPtr eventHandle,
        IntPtr apcRoutine,
        IntPtr apcContext,
        IntPtr sourceAddress,
        IntPtr destinationAddress,
        IntPtr requestData,
        ushort requestSize,
        IntPtr requestOptions,
        IntPtr replyBuffer,
        uint replySize,
        uint timeout);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern uint IcmpParseReplies(IntPtr replyBuffer, uint replySize);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    public static extern uint Icmp6ParseReplies(IntPtr replyBuffer, uint replySize);

    // ----- wlanapi.dll -------------------------------------------------------------------------------------

    public const uint WlanClientVersion2 = 2;
    public const uint WlanIntfOpcodeCurrentConnection = 7;
    public const uint WlanIntfOpcodeChannelNumber = 8;
    public const uint WlanIntfOpcodeRssi = 0x10000102;
    public const int Dot11BssTypeAny = 3;

    [DllImport("wlanapi.dll")]
    public static extern int WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);

    [DllImport("wlanapi.dll")]
    public static extern int WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    public static extern int WlanQueryInterface(
        IntPtr clientHandle,
        ref Guid interfaceGuid,
        uint opCode,
        IntPtr reserved,
        out uint dataSize,
        out IntPtr data,
        IntPtr opcodeValueType);

    [DllImport("wlanapi.dll")]
    public static extern int WlanGetNetworkBssList(
        IntPtr clientHandle,
        ref Guid interfaceGuid,
        IntPtr dot11Ssid,
        int dot11BssType,
        [MarshalAs(UnmanagedType.Bool)] bool securityEnabled,
        IntPtr reserved,
        out IntPtr bssList);

    [DllImport("wlanapi.dll")]
    public static extern void WlanFreeMemory(IntPtr memory);

    // ----- powrprof.dll: suspend / resume notifications ---------------------------------------------------

    public const uint DeviceNotifyCallback = 2;
    public const uint PbtApmSuspend = 0x4;
    public const uint PbtApmResumeSuspend = 0x7;
    public const uint PbtApmResumeAutomatic = 0x12;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    public static extern uint PowerRegisterSuspendResumeNotification(uint flags, IntPtr recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    public static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);
}
