using System.Text.Json.Nodes;
using EvaPulse.Core.Ipv4;

namespace EvaPulse.Core.Tests.Ipv4;

/// <summary>Phase 6.2: the elevated helper's logic — revalidation, write, read-back, rollback.</summary>
public sealed class Ipv4ExecutorTests
{
    private static Ipv4ChangeRequest Request(Ipv4Snapshot seen, Ipv4Target target, params Ipv4Acknowledgement[] acks) => new()
    {
        RequestId = Guid.NewGuid(),
        Operation = Ipv4Operation.Apply,
        AdapterId = Ip.AdapterId,
        AdapterName = "Ethernet",
        ExpectedFingerprint = seen.Fingerprint(),
        Target = target,
        Acknowledgements = new HashSet<Ipv4Acknowledgement>(acks),
    };

    private static Ipv4ChangeExecutor Executor(FakeReader reader, FakeNetsh netsh) =>
        new(reader, netsh, (_, _) => Task.CompletedTask) { ReadBackTimeout = TimeSpan.FromSeconds(2), ReadBackInterval = TimeSpan.FromMilliseconds(500) };

    /// <summary>Simulated Windows: each successful command moves the reader to the target once the last command ran.</summary>
    private static (FakeReader Reader, FakeNetsh Netsh) World(Ipv4Snapshot before, Ipv4Target target, int failAt = -1, Func<int, Ipv4Snapshot?>? stateAfter = null)
    {
        var reader = new FakeReader(before);
        var netsh = new FakeNetsh();
        var plan = NetshPlan.For(target, before.InterfaceIndex!.Value, before);
        var previous = Ipv4Target.FromSnapshot(before);
        netsh.OnRun = args =>
        {
            var n = netsh.Commands.Count; // 1-based index of this command
            if (n == failAt)
            {
                return 1;
            }

            if (stateAfter?.Invoke(n) is { } state)
            {
                reader.Current = state;
            }
            else if (n == plan.Count)
            {
                reader.Current = Ip.Applied(before, target);
            }
            else if (n > plan.Count && previous is not null)
            {
                reader.Current = Ip.Applied(before, previous); // rollback commands put the old configuration back
            }

            return 0;
        };
        return (reader, netsh);
    }

    [Fact]
    public async Task Static_change_is_written_and_read_back()
    {
        var before = Ip.Dhcp();
        var target = Ip.StaticTarget(dns: ["192.168.1.1"]);
        var (reader, netsh) = World(before, target);

        var result = await Executor(reader, netsh).ExecuteAsync(Request(before, target), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Applied, result.Outcome);
        Assert.Equal(2, netsh.Commands.Count);
        Assert.Equal(before.Fingerprint(), result.Before!.Fingerprint());
        Assert.True(target.Matches(result.After!));
        Assert.Empty(result.RollbackSteps);
    }

    [Fact]
    public async Task Changed_configuration_since_review_writes_nothing()
    {
        var seen = Ip.Dhcp();
        var reader = new FakeReader(seen with { Addresses = [new EvaPulse.Core.Models.IpAddressInfo(Ip.A("192.168.1.99"), 24)] });
        var netsh = new FakeNetsh();

        var result = await Executor(reader, netsh).ExecuteAsync(Request(seen, Ip.StaticTarget(dns: ["1.1.1.1"])), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Rejected, result.Outcome);
        Assert.Contains("changed since", result.Message, StringComparison.Ordinal);
        Assert.Empty(netsh.Commands);
    }

    [Fact]
    public async Task Missing_interface_writes_nothing()
    {
        var netsh = new FakeNetsh();

        var result = await Executor(new FakeReader(null), netsh).ExecuteAsync(Request(Ip.Dhcp(), Ip.StaticTarget()), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Rejected, result.Outcome);
        Assert.Empty(netsh.Commands);
    }

    [Fact]
    public async Task Unconfirmed_risk_writes_nothing()
    {
        var before = Ip.Dhcp();
        var netsh = new FakeNetsh();

        // Gateway removed, but the default-route change was not acknowledged.
        var result = await Executor(new FakeReader(before), netsh).ExecuteAsync(Request(before, Ip.StaticTarget(gateway: null)), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Rejected, result.Outcome);
        Assert.Contains("DefaultRouteChange", result.Message, StringComparison.Ordinal);
        Assert.Empty(netsh.Commands);
    }

    [Fact]
    public async Task Invalid_target_writes_nothing_even_if_the_application_was_bypassed()
    {
        var before = Ip.Dhcp();
        var netsh = new FakeNetsh();

        var result = await Executor(new FakeReader(before), netsh).ExecuteAsync(
            Request(before, Ip.StaticTarget("192.168.1.255"), Ipv4Acknowledgement.DefaultRouteChange), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Rejected, result.Outcome);
        Assert.Empty(netsh.Commands);
    }

    [Fact]
    public async Task Complex_configuration_is_never_written()
    {
        var before = Ip.Dhcp() with { CustomRoutes = [new Ipv4Route(Ip.A("172.20.0.0"), 16, Ip.A("192.168.1.254"))] };
        var netsh = new FakeNetsh();

        var result = await Executor(new FakeReader(before), netsh).ExecuteAsync(Request(before, Ip.StaticTarget()), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Rejected, result.Outcome);
        Assert.Contains("Custom static routes", result.Message, StringComparison.Ordinal);
        Assert.Empty(netsh.Commands);
    }

    [Fact]
    public async Task First_step_refused_by_windows_leaves_everything_unchanged()
    {
        var before = Ip.Dhcp();
        var target = Ip.StaticTarget(dns: ["192.168.1.1"]);
        var (reader, netsh) = World(before, target, failAt: 1);

        var result = await Executor(reader, netsh).ExecuteAsync(Request(before, target), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Rejected, result.Outcome);
        Assert.Single(netsh.Commands);
        Assert.Contains("unchanged", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Partial_failure_restores_the_previous_configuration()
    {
        var before = Ip.Dhcp();
        var target = Ip.StaticTarget(dns: ["192.168.1.1", "1.1.1.1"]);
        // Address applied (command 1), first DNS fails (command 2): the interface is half-changed.
        var (reader, netsh) = World(before, target, failAt: 2, stateAfter: n => n == 1 ? Ip.Applied(before, target with { DnsServers = [] }) : null);

        var result = await Executor(reader, netsh).ExecuteAsync(Request(before, target), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.RolledBack, result.Outcome);
        Assert.NotEmpty(result.RollbackSteps);
        Assert.Equal("source=dhcp", netsh.Commands[2][5]); // first rollback command: back to DHCP
        Assert.Equal(before.Fingerprint(), reader.Current!.Fingerprint());
        Assert.Contains("restored", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_rollback_is_reported_as_such()
    {
        var before = Ip.Dhcp();
        var target = Ip.StaticTarget(dns: ["192.168.1.1", "1.1.1.1"]);
        var half = Ip.Applied(before, target with { DnsServers = [] });
        var (reader, netsh) = World(before, target, failAt: 2, stateAfter: _ => half); // nothing moves after the first command

        var result = await Executor(reader, netsh).ExecuteAsync(Request(before, target), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.RollbackFailed, result.Outcome);
        Assert.Contains("could NOT be fully restored", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_back_mismatch_triggers_a_rollback()
    {
        var before = Ip.Dhcp();
        var target = Ip.StaticTarget(dns: ["192.168.1.1"]);
        var plan = NetshPlan.For(target, 12, before);
        // Every command "succeeds" but Windows keeps reporting something else until the rollback runs.
        var (reader, netsh) = World(before, target, stateAfter: n => n <= plan.Count ? before with { DnsMode = Ipv4Mode.Unknown } : null);

        var result = await Executor(reader, netsh).ExecuteAsync(Request(before, target), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.RolledBack, result.Outcome);
        Assert.Contains("did not report the requested configuration", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Return_to_dhcp_with_confirmation_is_applied()
    {
        var before = Ip.Static();
        var (reader, netsh) = World(before, Ipv4Target.Automatic);

        var result = await Executor(reader, netsh).ExecuteAsync(Request(before, Ipv4Target.Automatic, Ipv4Acknowledgement.ReturnToDhcp), CancellationToken.None);

        Assert.Equal(Ipv4ChangeOutcome.Applied, result.Outcome);
        Assert.Contains(netsh.Commands, c => c.Contains("source=dhcp") && c[3] == "address");
        Assert.Contains("lease", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ipv6_is_never_touched()
    {
        var before = Ip.Dhcp();
        var target = Ip.StaticTarget(dns: ["192.168.1.1"]);
        var (reader, netsh) = World(before, target);

        await Executor(reader, netsh).ExecuteAsync(Request(before, target), CancellationToken.None);

        Assert.All(netsh.Commands, c => Assert.Equal("ipv4", c[1]));
    }
}

/// <summary>Phase 6.2: profiles and the saved previous configuration.</summary>
public sealed class IpProfileBookTests
{
    private static IpProfile Profile(string name, Ipv4Target? target = null) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Target = target ?? Ip.StaticTarget(dns: ["1.1.1.1"]),
        CreatedUtc = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero),
        ModifiedUtc = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    public void Profiles_and_previous_configuration_round_trip()
    {
        var book = new IpProfileBook();
        Assert.Null(book.Add(Profile("Stage network")));
        Assert.Null(book.Add(Profile("Isolated console", Ip.StaticTarget("172.16.5.10", 24, null)) with { AdapterId = Ip.AdapterId, AdapterName = "Ethernet" }));
        book.SetPrevious(new IpPreviousConfiguration(Ip.AdapterId, DateTimeOffset.UnixEpoch, Ip.Dhcp()));

        var warnings = new List<string>();
        var restored = IpProfileBook.FromJson(JsonNode.Parse(book.ToJson().ToJsonString()), warnings);

        Assert.Empty(warnings);
        Assert.Equal(2, restored.Profiles.Count);
        var isolated = Assert.Single(restored.Profiles, p => p.Name == "Isolated console");
        Assert.Equal(Ip.AdapterId, isolated.AdapterId);
        Assert.Null(isolated.Target.Gateway);
        Assert.Equal(Ip.Dhcp().Fingerprint(), restored.PreviousOf(Ip.AdapterId)!.Snapshot.Fingerprint());
    }

    [Fact]
    public void Names_are_required_limited_and_unique()
    {
        var book = new IpProfileBook();
        Assert.Null(book.Add(Profile("Office")));

        Assert.NotNull(book.Add(Profile("  ")));
        Assert.NotNull(book.Add(Profile(new string('x', 61))));
        Assert.NotNull(book.Add(Profile("office ")));
        Assert.Single(book.Profiles);
    }

    [Fact]
    public void Unknown_fields_and_entries_are_kept()
    {
        var book = new IpProfileBook();
        book.Add(Profile("Office"));
        var json = book.ToJson();
        json["futureTopLevel"] = "keep me";
        json["profiles"]![0]!["color"] = "teal";

        var reread = IpProfileBook.FromJson(JsonNode.Parse(json.ToJsonString()), new List<string>());
        var saved = reread.ToJson();

        Assert.Equal("keep me", saved["futureTopLevel"]!.GetValue<string>());
        Assert.Equal("teal", saved["profiles"]![0]!["color"]!.GetValue<string>());
    }

    [Fact]
    public void Newer_versions_are_read_only()
    {
        var warnings = new List<string>();

        var book = IpProfileBook.FromJson(JsonNode.Parse("""{ "version": 9, "profiles": [] }"""), warnings);

        Assert.False(book.CanSave);
        Assert.Single(warnings);
    }

    [Fact]
    public void Bad_entries_are_skipped_not_the_whole_list()
    {
        var good = new IpProfileBook();
        good.Add(Profile("Good"));
        var json = good.ToJson();
        json["profiles"]!.AsArray().Add(new JsonObject { ["id"] = "not-a-guid", ["name"] = "Bad" });
        json["profiles"]!.AsArray().Add(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["name"] = "Broken", ["target"] = new JsonObject { ["addressMode"] = "static", ["dnsMode"] = "static", ["address"] = "999.1.1.1", ["prefixLength"] = 24 } });
        var warnings = new List<string>();

        var book = IpProfileBook.FromJson(JsonNode.Parse(json.ToJsonString()), warnings);

        Assert.Single(book.Profiles);
        Assert.Contains("2 saved profile", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.True(book.CanSave);
    }

    [Fact]
    public void Invalid_section_is_ignored_and_never_overwritten()
    {
        var warnings = new List<string>();

        var book = IpProfileBook.FromJson(JsonValue.Create(42), warnings);

        Assert.Empty(book.Profiles);
        Assert.False(book.CanSave);
        Assert.Single(warnings);
    }

    [Fact]
    public void Rename_and_delete()
    {
        var book = new IpProfileBook();
        var office = Profile("Office");
        book.Add(office);
        book.Add(Profile("Stage"));

        Assert.NotNull(book.Update(office with { Name = "stage" }));
        Assert.Null(book.Update(office with { Name = "Office 2" }));
        Assert.True(book.Remove(office.Id));
        Assert.Equal("Stage", Assert.Single(book.Profiles).Name);
    }
}
