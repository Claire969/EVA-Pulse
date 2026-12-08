using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Tests.Ipv4;

/// <summary>Sample IPv4 configurations (documentation and private ranges only).</summary>
internal static class Ip
{
    public const string AdapterId = "{11111111-2222-3333-4444-555555555555}";

    public static IPAddress A(string text) => IPAddress.Parse(text);

    /// <summary>DHCP lease 192.168.1.37/24, gateway .1, DNS from DHCP.</summary>
    public static Ipv4Snapshot Dhcp(params string[] dns) => new()
    {
        AdapterId = AdapterId,
        AdapterName = "Ethernet",
        AdapterDescription = "Intel(R) Ethernet Connection",
        InterfaceIndex = 12,
        IsUp = true,
        AddressMode = Ipv4Mode.Automatic,
        DnsMode = Ipv4Mode.Automatic,
        Addresses = [new IpAddressInfo(A("192.168.1.37"), 24)],
        Gateways = [A("192.168.1.1")],
        DnsServers = dns.Length == 0 ? [A("192.168.1.1")] : dns.Select(A).ToArray(),
        DhcpServer = A("192.168.1.1"),
        IPv6Addresses = [new IpAddressInfo(IPAddress.Parse("fe80::1234"), 64)],
    };

    /// <summary>Static 10.0.0.20/24, gateway 10.0.0.1, DNS 10.0.0.53.</summary>
    public static Ipv4Snapshot Static() => new()
    {
        AdapterId = AdapterId,
        AdapterName = "Ethernet",
        InterfaceIndex = 12,
        IsUp = true,
        AddressMode = Ipv4Mode.Static,
        DnsMode = Ipv4Mode.Static,
        Addresses = [new IpAddressInfo(A("10.0.0.20"), 24)],
        Gateways = [A("10.0.0.1")],
        DnsServers = [A("10.0.0.53")],
        StaticDnsServers = [A("10.0.0.53")],
    };

    public static Ipv4Target StaticTarget(string address = "192.168.1.50", int prefix = 24, string? gateway = "192.168.1.1", params string[] dns) => new()
    {
        AddressMode = Ipv4Mode.Static,
        Address = A(address),
        PrefixLength = prefix,
        Gateway = gateway is null ? null : A(gateway),
        DnsMode = Ipv4Mode.Static,
        DnsServers = dns.Select(A).ToArray(),
    };

    /// <summary>What Windows would report after applying <paramref name="target"/> to <paramref name="before"/>.</summary>
    public static Ipv4Snapshot Applied(Ipv4Snapshot before, Ipv4Target target) => target.AddressMode == Ipv4Mode.Automatic
        ? before with
        {
            AddressMode = Ipv4Mode.Automatic,
            DnsMode = target.DnsMode,
            StaticDnsServers = target.DnsMode == Ipv4Mode.Static ? target.DnsServers : [],
        }
        : before with
        {
            AddressMode = Ipv4Mode.Static,
            DnsMode = Ipv4Mode.Static,
            Addresses = [new IpAddressInfo(target.Address!, target.PrefixLength)],
            Gateways = target.Gateway is null ? [] : [target.Gateway],
            GatewayMetric = target.GatewayMetric,
            DnsServers = target.DnsServers,
            StaticDnsServers = target.DnsServers,
        };
}

/// <summary>Reader returning a scripted current configuration.</summary>
internal sealed class FakeReader : IIpv4ConfigurationReader
{
    public FakeReader(Ipv4Snapshot? current) => Current = current;

    public Ipv4Snapshot? Current { get; set; }

    public int Reads { get; private set; }

    public Ipv4Snapshot? Read(string adapterId)
    {
        Reads++;
        return Current is not null && string.Equals(Current.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase) ? Current : null;
    }
}

/// <summary>netsh stand-in: records commands; <see cref="OnRun"/> returns the exit code and may change the reader's state.</summary>
internal sealed class FakeNetsh : INetshRunner
{
    public List<IReadOnlyList<string>> Commands { get; } = [];

    public Func<IReadOnlyList<string>, int> OnRun { get; set; } = _ => 0;

    public (int ExitCode, string Output) Run(IReadOnlyList<string> arguments, TimeSpan timeout)
    {
        Commands.Add(arguments);
        var code = OnRun(arguments);
        return (code, code == 0 ? "Ok." : "The parameter is incorrect.");
    }
}
