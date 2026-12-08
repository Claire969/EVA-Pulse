using System.Net;
using System.Text.Json.Nodes;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Tests.Ipv4;

/// <summary>Phase 6.2: strict IPv4 parsing and subnet arithmetic.</summary>
public sealed class Ipv4MathTests
{
    [Theory]
    [InlineData("192.168.1.50", true)]
    [InlineData(" 10.0.0.1 ", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("192.168.1", false)]
    [InlineData("10.1", false)]
    [InlineData("192.168.01.5", false)]
    [InlineData("256.1.1.1", false)]
    [InlineData("0x7f.0.0.1", false)]
    [InlineData("1.2.3.4 & calc", false)]
    [InlineData("1.2.3.-4", false)]
    [InlineData("", false)]
    public void Addresses_are_parsed_strictly(string text, bool ok)
    {
        Assert.Equal(ok, Ipv4Math.TryParseAddress(text, out _));
    }

    [Theory]
    [InlineData("24", 24)]
    [InlineData("/24", 24)]
    [InlineData("255.255.255.0", 24)]
    [InlineData("255.255.255.252", 30)]
    [InlineData("255.255.255.254", 31)]
    [InlineData("255.255.255.255", 32)]
    [InlineData("255.255.0.0", 16)]
    [InlineData("0", 0)]
    public void Prefixes_and_contiguous_masks_are_accepted(string text, int expected)
    {
        Assert.True(Ipv4Math.TryParsePrefix(text, out var prefix));
        Assert.Equal(expected, prefix);
    }

    [Theory]
    [InlineData("33")]
    [InlineData("255.0.255.0")]
    [InlineData("255.255.255.1")]
    [InlineData("/")]
    [InlineData("abc")]
    public void Invalid_or_non_contiguous_masks_are_refused(string text)
    {
        Assert.False(Ipv4Math.TryParsePrefix(text, out _));
    }

    [Fact]
    public void Network_broadcast_and_same_subnet()
    {
        var a = Ip.A("192.168.77.77");

        Assert.Equal(Ip.A("192.168.77.0"), Ipv4Math.Network(a, 24));
        Assert.Equal(Ip.A("192.168.77.255"), Ipv4Math.Broadcast(a, 24));
        Assert.Equal(Ip.A("192.168.77.64"), Ipv4Math.Network(a, 26));
        Assert.Equal(Ip.A("192.168.77.127"), Ipv4Math.Broadcast(a, 26));
        Assert.True(Ipv4Math.SameSubnet(a, Ip.A("192.168.77.1"), 24));
        Assert.False(Ipv4Math.SameSubnet(a, Ip.A("192.168.77.1"), 26));
        Assert.Equal(Ip.A("255.255.255.192"), Ipv4Math.Mask(26));
    }

    [Theory]
    [InlineData("192.168.1.37", 10)]
    [InlineData("10.0.0.5", 7)]
    [InlineData("", 0)]
    public void Last_octet_start_is_found_for_selection(string text, int start)
    {
        Assert.Equal(start, Ipv4Math.LastOctetStart(text));
    }
}

/// <summary>Phase 6.2: validation, draft from DHCP, restore targets, diff.</summary>
public sealed class Ipv4ValidationTests
{
    [Fact]
    public void Valid_static_configuration_has_no_errors()
    {
        var result = Ipv4Validator.Validate(Ip.StaticTarget(dns: ["192.168.1.1", "1.1.1.1"]), Ip.Dhcp());

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Contains(result.Warnings, w => w.Contains("DHCP pool", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("guarantee", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("192.168.1.0", 24, "network address")]
    [InlineData("192.168.1.255", 24, "broadcast address")]
    [InlineData("127.0.0.5", 8, "loopback")]
    [InlineData("224.0.0.9", 24, "multicast")]
    [InlineData("0.1.2.3", 24, "0.0.0.0/8")]
    [InlineData("250.1.1.1", 24, "reserved")]
    public void Unusable_host_addresses_are_errors(string address, int prefix, string expected)
    {
        var result = Ipv4Validator.Validate(Ip.StaticTarget(address, prefix, null), Ip.Dhcp());

        Assert.Contains(result.Errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Slash_31_allows_both_addresses_and_explains_it()
    {
        var result = Ipv4Validator.Validate(Ip.StaticTarget("10.9.9.0", 31, "10.9.9.1"), Ip.Dhcp());

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Contains(result.Warnings, w => w.Contains("RFC 3021", StringComparison.Ordinal));
    }

    [Fact]
    public void Slash_32_cannot_have_a_gateway_but_is_allowed_without()
    {
        Assert.Contains(Ipv4Validator.Validate(Ip.StaticTarget("10.9.9.9", 32, "10.9.9.1"), Ip.Dhcp()).Errors,
            e => e.Contains("/32", StringComparison.Ordinal));

        var alone = Ipv4Validator.Validate(Ip.StaticTarget("10.9.9.9", 32, null), Ip.Dhcp());
        Assert.True(alone.IsValid, string.Join(" | ", alone.Errors));
        Assert.Contains(alone.Warnings, w => w.Contains("single host", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("192.168.2.1", "outside the subnet")]
    [InlineData("192.168.1.50", "own address")]
    [InlineData("192.168.1.255", "network or broadcast")]
    public void Incompatible_gateways_are_errors(string gateway, string expected)
    {
        var result = Ipv4Validator.Validate(Ip.StaticTarget("192.168.1.50", 24, gateway), Ip.Dhcp());

        Assert.Contains(result.Errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Isolated_equipment_without_gateway_or_dns_is_allowed_with_warnings()
    {
        var result = Ipv4Validator.Validate(Ip.StaticTarget("172.16.5.10", 24, null), Ip.Dhcp());

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Contains(result.Warnings, w => w.Contains("No gateway", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("No DNS server", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_and_unusable_dns_servers_are_errors()
    {
        var result = Ipv4Validator.Validate(Ip.StaticTarget(dns: ["1.1.1.1", "1.1.1.1", "239.1.1.1"]), Ip.Dhcp());

        Assert.Contains(result.Errors, e => e.Contains("Duplicate DNS", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Contains("239.1.1.1", StringComparison.Ordinal));
    }

    [Fact]
    public void Static_address_with_automatic_dns_is_refused()
    {
        var target = Ip.StaticTarget() with { DnsMode = Ipv4Mode.Automatic };

        Assert.Contains(Ipv4Validator.Validate(target, Ip.Dhcp()).Errors, e => e.Contains("cannot obtain DNS", StringComparison.Ordinal));
    }

    [Fact]
    public void Dhcp_address_with_manual_dns_is_allowed()
    {
        var target = new Ipv4Target { AddressMode = Ipv4Mode.Automatic, DnsMode = Ipv4Mode.Static, DnsServers = [Ip.A("9.9.9.9")] };

        Assert.True(Ipv4Validator.Validate(target, Ip.Dhcp()).IsValid);
    }

    [Fact]
    public void Keeping_the_leased_address_as_static_needs_an_explicit_acknowledgement()
    {
        var result = Ipv4Validator.Validate(Ip.StaticTarget("192.168.1.37", dns: ["192.168.1.1"]), Ip.Dhcp());

        Assert.Contains(Ipv4Acknowledgement.LeaseAddressAsStatic, result.Required);
        Assert.DoesNotContain(Ipv4Acknowledgement.DefaultRouteChange, result.Required); // same gateway
    }

    [Fact]
    public void Changing_or_removing_the_gateway_needs_an_acknowledgement()
    {
        Assert.Contains(Ipv4Acknowledgement.DefaultRouteChange, Ipv4Validator.Validate(Ip.StaticTarget(gateway: null), Ip.Dhcp()).Required);
        Assert.Contains(Ipv4Acknowledgement.DefaultRouteChange, Ipv4Validator.Validate(Ip.StaticTarget(gateway: "192.168.1.254"), Ip.Dhcp()).Required);
    }

    [Fact]
    public void Return_to_dhcp_needs_an_acknowledgement()
    {
        var result = Ipv4Validator.Validate(Ipv4Target.Automatic, Ip.Static());

        Assert.True(result.IsValid);
        Assert.Contains(Ipv4Acknowledgement.ReturnToDhcp, result.Required);
    }

    [Fact]
    public void Identical_configuration_is_nothing_to_change()
    {
        Assert.Contains(Ipv4Validator.Validate(Ipv4Target.Automatic, Ip.Dhcp()).Errors, e => e.Contains("nothing to change", StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_interface_is_an_error()
    {
        Assert.Contains(Ipv4Validator.Validate(Ip.StaticTarget(), null).Errors, e => e.Contains("not found", StringComparison.Ordinal));
    }

    [Fact]
    public void Complex_configurations_block_any_write()
    {
        var secondary = Ip.Static() with { Addresses = [new IpAddressInfo(Ip.A("10.0.0.20"), 24), new IpAddressInfo(Ip.A("10.0.1.20"), 24)] };
        var routes = Ip.Dhcp() with { CustomRoutes = [new Ipv4Route(Ip.A("172.20.0.0"), 16, Ip.A("192.168.1.254"))] };
        var gateways = Ip.Dhcp() with { Gateways = [Ip.A("192.168.1.1"), Ip.A("192.168.1.2")] };
        var unknownRoutes = Ip.Dhcp() with { RoutesKnown = false };

        foreach (var snapshot in new[] { secondary, routes, gateways, unknownRoutes })
        {
            Assert.NotEmpty(snapshot.Blockers());
            Assert.False(Ipv4Validator.Validate(Ip.StaticTarget(), snapshot).IsValid);
            Assert.Null(Ipv4Target.FromSnapshot(snapshot));
        }
    }

    [Fact]
    public void Draft_from_dhcp_copies_address_mask_gateway_and_all_dns()
    {
        var draft = Ipv4Target.StaticDraftFrom(Ip.Dhcp("192.168.1.1", "8.8.8.8"), out var notes);

        Assert.Equal(Ipv4Mode.Static, draft.AddressMode);
        Assert.Equal(Ip.A("192.168.1.37"), draft.Address);
        Assert.Equal(24, draft.PrefixLength);
        Assert.Equal(Ip.A("192.168.1.1"), draft.Gateway);
        Assert.Equal(new[] { Ip.A("192.168.1.1"), Ip.A("8.8.8.8") }, draft.DnsServers);
        Assert.Equal(Ipv4Mode.Static, draft.DnsMode);
        Assert.Contains(notes, n => n.Contains("currently leased by DHCP", StringComparison.Ordinal));
    }

    [Fact]
    public void Draft_never_copies_a_self_assigned_or_missing_value()
    {
        var apipa = Ip.Dhcp() with { Addresses = [new IpAddressInfo(Ip.A("169.254.12.7"), 16)], Gateways = [], DnsServers = [] };

        var draft = Ipv4Target.StaticDraftFrom(apipa, out var notes);

        Assert.Null(draft.Address);
        Assert.Null(draft.Gateway);
        Assert.Empty(draft.DnsServers);
        Assert.Contains(notes, n => n.Contains("self-assigned", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("No IPv4 gateway", StringComparison.Ordinal));
    }

    [Fact]
    public void Restore_targets_reproduce_the_captured_modes()
    {
        var automatic = Ipv4Target.FromSnapshot(Ip.Dhcp())!;
        Assert.Equal(Ipv4Mode.Automatic, automatic.AddressMode);
        Assert.Equal(Ipv4Mode.Automatic, automatic.DnsMode);
        Assert.Empty(automatic.DnsServers);

        var dhcpManualDns = Ip.Dhcp() with { DnsMode = Ipv4Mode.Static, StaticDnsServers = [Ip.A("9.9.9.9")] };
        var restored = Ipv4Target.FromSnapshot(dhcpManualDns)!;
        Assert.Equal(Ipv4Mode.Automatic, restored.AddressMode);
        Assert.Equal(Ipv4Mode.Static, restored.DnsMode);
        Assert.Equal(new[] { Ip.A("9.9.9.9") }, restored.DnsServers);

        var staticTarget = Ipv4Target.FromSnapshot(Ip.Static() with { GatewayMetric = 25 })!;
        Assert.Equal(Ip.A("10.0.0.20"), staticTarget.Address);
        Assert.Equal(25, staticTarget.GatewayMetric);
        Assert.True(staticTarget.Matches(Ip.Static() with { GatewayMetric = 25 }));
    }

    [Fact]
    public void Diff_shows_every_field_and_ipv6_unchanged()
    {
        var rows = Ipv4Diff.Compute(Ip.Dhcp(), Ip.StaticTarget(dns: ["1.1.1.1"]));

        Assert.Contains(rows, r => r.Field == "Address mode" && r.Changed && r.After == "Static");
        Assert.Contains(rows, r => r.Field == "Subnet mask" && r.After == "255.255.255.0 (/24)");
        var ipv6 = Assert.Single(rows, r => r.Field == "IPv6");
        Assert.False(ipv6.Changed);
        Assert.Contains("fe80::1234", ipv6.Before, StringComparison.Ordinal);
    }

    [Fact]
    public void Fingerprint_changes_with_the_configuration()
    {
        var a = Ip.Dhcp().Fingerprint();

        Assert.Equal(a, Ip.Dhcp().Fingerprint());
        Assert.NotEqual(a, (Ip.Dhcp() with { StaticDnsServers = [Ip.A("1.1.1.1")] }).Fingerprint());
        Assert.NotEqual(a, (Ip.Dhcp() with { Gateways = [Ip.A("192.168.1.254")] }).Fingerprint());
        Assert.NotEqual(a, Ip.Static().Fingerprint());
    }
}

/// <summary>Phase 6.2: request / result contract and the netsh allowlist.</summary>
public sealed class Ipv4ContractTests
{
    private static Ipv4ChangeRequest Request(Ipv4Target? target = null) => new()
    {
        RequestId = Guid.Parse("0f8b4c1e-6d2a-4c11-9a0b-1b2c3d4e5f60"),
        Operation = Ipv4Operation.Apply,
        AdapterId = Ip.AdapterId,
        AdapterName = "Ethernet",
        ExpectedFingerprint = Ip.Dhcp().Fingerprint(),
        Target = target ?? Ip.StaticTarget(dns: ["192.168.1.1", "1.1.1.1"]),
        Acknowledgements = new HashSet<Ipv4Acknowledgement> { Ipv4Acknowledgement.DefaultRouteChange },
    };

    [Fact]
    public void Request_round_trips()
    {
        var request = Request();

        var parsed = Ipv4ChangeRequest.Parse(request.ToJsonString());

        Assert.NotNull(parsed);
        Assert.Equal(request.RequestId, parsed.RequestId);
        Assert.Equal(request.Target.AddressMode, parsed.Target.AddressMode);
        Assert.Equal(request.Target.Address, parsed.Target.Address);
        Assert.Equal(request.Target.PrefixLength, parsed.Target.PrefixLength);
        Assert.Equal(request.Target.Gateway, parsed.Target.Gateway);
        Assert.Equal(request.Target.DnsServers, parsed.Target.DnsServers);
        Assert.Equal(request.ExpectedFingerprint, parsed.ExpectedFingerprint);
        Assert.Contains(Ipv4Acknowledgement.DefaultRouteChange, parsed.Acknowledgements);
    }

    [Theory]
    [InlineData("\"contract\":\"evapulse.ipv4change\"", "\"contract\":\"other\"")]
    [InlineData("\"version\":1", "\"version\":2")]
    [InlineData("\"operation\":\"apply\"", "\"operation\":\"runCommand\"")]
    [InlineData("\"address\":\"192.168.1.50\"", "\"address\":\"192.168.1.50 \\u0026 calc\"")]
    [InlineData("\"DefaultRouteChange\"", "\"Everything\"")]
    [InlineData("\"addressMode\":\"static\"", "\"addressMode\":\"maybe\"")]
    public void Malformed_or_foreign_requests_are_refused(string original, string replacement)
    {
        var json = Request().ToJsonString();
        Assert.Contains(original, json, StringComparison.Ordinal);

        Assert.Null(Ipv4ChangeRequest.Parse(json.Replace(original, replacement, StringComparison.Ordinal)));
    }

    [Fact]
    public void Result_round_trips_and_must_answer_the_request()
    {
        var id = Guid.NewGuid();
        var result = new Ipv4ChangeResult
        {
            RequestId = id,
            Outcome = Ipv4ChangeOutcome.RolledBack,
            Message = "A step failed.",
            Steps = [new Ipv4StepRecord("Set static address", 1, "The parameter is incorrect.")],
            Before = Ip.Dhcp(),
            After = Ip.Dhcp(),
        };

        var parsed = Ipv4ChangeResult.Parse(result.ToJsonString(), id);

        Assert.NotNull(parsed);
        Assert.Equal(Ipv4ChangeOutcome.RolledBack, parsed.Outcome);
        Assert.False(Assert.Single(parsed.Steps).Succeeded);
        Assert.Equal(Ip.Dhcp().Fingerprint(), parsed.Before!.Fingerprint());
        Assert.Null(Ipv4ChangeResult.Parse(result.ToJsonString(), Guid.NewGuid()));
        Assert.Null(Ipv4ChangeResult.Parse("{}", id));
    }

    [Fact]
    public void Snapshot_round_trips_through_json()
    {
        var snapshot = Ip.Dhcp() with
        {
            GatewayMetric = 10,
            StaticDnsServers = [Ip.A("1.1.1.1")],
            CustomRoutes = [new Ipv4Route(Ip.A("172.20.0.0"), 16, Ip.A("192.168.1.254"))],
        };

        var restored = Ipv4Snapshot.FromJson(JsonNode.Parse(snapshot.ToJson().ToJsonString()));

        Assert.NotNull(restored);
        Assert.Equal(snapshot.Fingerprint(), restored.Fingerprint());
        Assert.Equal(12, restored.InterfaceIndex);
        Assert.Single(restored.IPv6Addresses);
    }

    [Fact]
    public void Static_plan_uses_separate_arguments_and_the_interface_index()
    {
        var plan = NetshPlan.For(Ip.StaticTarget(dns: ["192.168.1.1", "1.1.1.1"]), 12, Ip.Dhcp());

        Assert.Equal(3, plan.Count);
        Assert.Equal(new[] { "interface", "ipv4", "set", "address", "name=12", "source=static", "address=192.168.1.50", "mask=255.255.255.0", "gateway=192.168.1.1" },
            plan[0].Arguments);
        Assert.Equal(new[] { "interface", "ipv4", "set", "dnsservers", "name=12", "source=static", "address=192.168.1.1", "register=primary", "validate=no" },
            plan[1].Arguments);
        Assert.Equal(new[] { "interface", "ipv4", "add", "dnsservers", "name=12", "address=1.1.1.1", "index=2", "validate=no" }, plan[2].Arguments);
        Assert.All(plan, c => Assert.True(NetshPlan.IsAllowed(c)));
        Assert.All(plan, c => Assert.DoesNotContain(c.Arguments, a => a.Contains("ipv6", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void No_gateway_no_dns_and_metric_are_explicit()
    {
        var isolated = NetshPlan.For(Ip.StaticTarget("172.16.5.10", 24, null), 7, null);
        Assert.Contains("gateway=none", isolated[0].Arguments);
        Assert.Contains("address=none", isolated[1].Arguments);

        var metric = NetshPlan.For(Ip.StaticTarget() with { GatewayMetric = 25 }, 7, null);
        Assert.Contains("gwmetric=25", metric[0].Arguments);
    }

    [Fact]
    public void Dhcp_plan_and_unchanged_parts_are_skipped()
    {
        var back = NetshPlan.For(Ipv4Target.Automatic, 12, Ip.Static());
        Assert.Equal(new[] { "interface", "ipv4", "set", "address", "name=12", "source=dhcp" }, back[0].Arguments);
        Assert.Equal(new[] { "interface", "ipv4", "set", "dnsservers", "name=12", "source=dhcp" }, back[1].Arguments);

        // Only the DNS changes: the address is not rewritten (no needless link interruption).
        var dnsOnly = NetshPlan.For(new Ipv4Target { AddressMode = Ipv4Mode.Automatic, DnsMode = Ipv4Mode.Static, DnsServers = [Ip.A("9.9.9.9")] }, 12, Ip.Dhcp());
        var command = Assert.Single(dnsOnly);
        Assert.Equal("dnsservers", command.Arguments[3]);
    }

    [Theory]
    [InlineData("interface|ipv4|delete|address|name=12|address=1.2.3.4")]
    [InlineData("interface|ipv6|set|address|name=12|source=dhcp")]
    [InlineData("interface|ipv4|set|address|name=Ethernet|source=dhcp")]
    [InlineData("interface|ipv4|set|address|name=12|source=dhcp & calc")]
    [InlineData("interface|ipv4|set|address|name=12|store=persistent")]
    [InlineData("interface|ipv4|set|address|name=12|address=1.2.3.4 mask=255.0.0.0")]
    [InlineData("firewall|ipv4|set|address|name=12|source=dhcp")]
    public void Anything_outside_the_allowlist_is_refused(string arguments)
    {
        Assert.False(NetshPlan.IsAllowed(new NetshCommand("test", arguments.Split('|'))));
    }

    [Fact]
    public void Helper_command_line_and_file_names_are_strict()
    {
        var folder = Path.Combine(Path.GetTempPath(), "evapulse-netconfig");
        var id = Guid.NewGuid();
        var request = Path.Combine(folder, $"ipv4-{id:N}.request.json");
        var result = Path.Combine(folder, $"ipv4-{id:N}.result.json");
        var hash = new string('A', 64);

        Assert.True(Ipv4HelperProtocol.TryParseArguments(["--request", request, "--sha256", hash, "--result", result], out _, out _, out _));
        Assert.Equal(id, Ipv4HelperProtocol.IdFromPaths(request, result));

        Assert.False(Ipv4HelperProtocol.TryParseArguments(["--request", request, "--sha256", "xyz", "--result", result], out _, out _, out _));
        Assert.False(Ipv4HelperProtocol.TryParseArguments(["--request", request, "--result", result], out _, out _, out _));
        Assert.False(Ipv4HelperProtocol.TryParseArguments(["--request", "relative.json", "--sha256", hash, "--result", result], out _, out _, out _));
        Assert.Null(Ipv4HelperProtocol.IdFromPaths(request, Path.Combine(folder, $"ipv4-{Guid.NewGuid():N}.result.json")));
        Assert.Null(Ipv4HelperProtocol.IdFromPaths(request, Path.Combine(Path.GetTempPath(), $"ipv4-{id:N}.result.json")));
        Assert.Null(Ipv4HelperProtocol.IdFromPaths(request, Path.Combine(folder, "settings.json")));
    }
}
