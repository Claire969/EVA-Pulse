using System.Text.Json.Nodes;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Tests.Ipv4;

/// <summary>Phase 6.2 rev. 2: state classification, conflict rules, DHCP cache, renew in the helper.</summary>
public sealed class Ipv4LiveTests
{
    [Fact]
    public void Link_and_address_states_are_truthful()
    {
        Assert.Equal(LinkState.Missing, Ipv4Status.LinkOf(null));
        Assert.Equal(LinkState.Down, Ipv4Status.LinkOf(Ip.Dhcp() with { IsUp = false }));
        Assert.Equal(AddressState.None, Ipv4Status.AddressOf(Ip.Dhcp() with { IsUp = false }));
        Assert.Equal(AddressState.Dhcp, Ipv4Status.AddressOf(Ip.Dhcp()));
        Assert.Equal(AddressState.Static, Ipv4Status.AddressOf(Ip.Static()));
        Assert.Equal(AddressState.Waiting, Ipv4Status.AddressOf(Ip.Dhcp() with { Addresses = [] }));
        Assert.Equal(AddressState.SelfAssigned, Ipv4Status.AddressOf(Ip.Dhcp() with { Addresses = [new IpAddressInfo(Ip.A("169.254.1.2"), 16)] }));
    }

    [Fact]
    public void Current_lease_is_only_the_address_in_use_and_takes_times_from_the_matching_record()
    {
        var obtained = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);
        var recordedOld = new DhcpLease(Ip.A("10.9.9.9"), 24, null, [], null, obtained, null);
        Assert.Null(Ipv4Status.CurrentLease(Ip.Dhcp() with { Addresses = [], RecordedLease = recordedOld })); // old lease is not current

        var recorded = recordedOld with { Address = Ip.A("192.168.1.37") };
        var lease = Ipv4Status.CurrentLease(Ip.Dhcp() with { RecordedLease = recorded });
        Assert.NotNull(lease);
        Assert.Equal(obtained, lease.ObtainedUtc);
        Assert.Equal(Ip.A("192.168.1.1"), lease.Gateway);
        Assert.Null(Ipv4Status.CurrentLease(Ip.Static()));
    }

    [Fact]
    public void Conflict_rules_never_check_through_another_interface()
    {
        var current = Ip.Dhcp();

        Assert.Equal(ConflictOutcome.NotNeeded, ConflictRules.BeforeProbe(Ip.A("192.168.1.37"), current, [])!.Outcome);
        Assert.Equal(ConflictOutcome.LocalDuplicate, ConflictRules.BeforeProbe(Ip.A("192.168.1.50"), current, [Ip.A("192.168.1.50")])!.Outcome);
        Assert.Equal(ConflictOutcome.UnableToVerify, ConflictRules.BeforeProbe(Ip.A("10.0.0.5"), current, [])!.Outcome);
        Assert.Equal(ConflictOutcome.UnableToVerify, ConflictRules.BeforeProbe(Ip.A("192.168.1.50"), current with { IsUp = false }, [])!.Outcome);
        Assert.Equal(ConflictOutcome.UnableToVerify, ConflictRules.BeforeProbe(Ip.A("192.168.1.50"), current with { Addresses = [] }, [])!.Outcome);
        Assert.Null(ConflictRules.BeforeProbe(Ip.A("192.168.1.50"), current, [])); // on-link: probe it
    }

    [Fact]
    public void Probe_answers_block_and_silence_is_never_called_free()
    {
        var candidate = Ip.A("192.168.1.50");

        Assert.True(ConflictRules.AfterProbe(candidate, true, null).Blocks);
        Assert.True(ConflictRules.AfterProbe(candidate, false, new AddressCheck(AddressCheckOutcome.InUse, "answered")).Blocks);

        var silent = ConflictRules.AfterProbe(candidate, false, new AddressCheck(AddressCheckOutcome.NoAnswer, "no answer"));
        Assert.Equal(ConflictOutcome.NoConflictDetected, silent.Outcome);
        Assert.Contains("does not prove", silent.Message, StringComparison.Ordinal);

        Assert.Equal(ConflictOutcome.UnableToVerify, ConflictRules.AfterProbe(candidate, null, null).Outcome);
    }

    [Fact]
    public void Dhcp_cache_is_kept_per_adapter_and_round_trips()
    {
        var book = new IpProfileBook();
        var lease = new DhcpLease(Ip.A("192.168.1.37"), 24, Ip.A("192.168.1.1"), [Ip.A("192.168.1.1")], Ip.A("192.168.1.1"), DateTimeOffset.UnixEpoch, null);
        Assert.True(book.SetCachedLease(new DhcpCacheEntry(Ip.AdapterId, lease, DateTimeOffset.UnixEpoch)));
        Assert.False(book.SetCachedLease(new DhcpCacheEntry(Ip.AdapterId, lease, DateTimeOffset.UnixEpoch.AddMinutes(1)))); // same lease: no save needed

        var restored = IpProfileBook.FromJson(JsonNode.Parse(book.ToJson().ToJsonString()), new List<string>());

        Assert.Equal(Ip.A("192.168.1.37"), restored.CachedLease(Ip.AdapterId)!.Lease.Address);
        Assert.Null(restored.CachedLease("{99999999-9999-9999-9999-999999999999}"));
        Assert.True(restored.CachedLease(Ip.AdapterId)!.IsStale(DateTimeOffset.UnixEpoch.AddDays(2)));
    }

    private sealed class FakeLease(int renew, int release = 0) : IDhcpLeaseNative
    {
        public List<string> Calls { get; } = [];

        public int Renew(int interfaceIndex, string adapterId)
        {
            Calls.Add("renew");
            return renew;
        }

        public int Release(int interfaceIndex, string adapterId)
        {
            Calls.Add("release");
            return release;
        }
    }

    private static Ipv4ChangeRequest Renew(Ipv4Operation operation) => new()
    {
        RequestId = Guid.NewGuid(),
        Operation = operation,
        AdapterId = Ip.AdapterId,
        ExpectedFingerprint = "not checked for renew",
        Target = Ipv4Target.Automatic,
    };

    [Fact]
    public async Task Helper_renews_dhcp_interfaces_only_and_reports_windows_errors()
    {
        var native = new FakeLease(0);
        var ok = await new Ipv4ChangeExecutor(new FakeReader(Ip.Dhcp()), new FakeNetsh(), dhcp: native).ExecuteAsync(Renew(Ipv4Operation.ReleaseRenew), CancellationToken.None);
        Assert.Equal(Ipv4ChangeOutcome.Applied, ok.Outcome);
        Assert.Equal(new[] { "release", "renew" }, native.Calls);

        var failing = await new Ipv4ChangeExecutor(new FakeReader(Ip.Dhcp()), new FakeNetsh(), dhcp: new FakeLease(1231)).ExecuteAsync(Renew(Ipv4Operation.Renew), CancellationToken.None);
        Assert.Equal(Ipv4ChangeOutcome.Failed, failing.Outcome);

        var staticOne = new FakeLease(0);
        var refused = await new Ipv4ChangeExecutor(new FakeReader(Ip.Static()), new FakeNetsh(), dhcp: staticOne).ExecuteAsync(Renew(Ipv4Operation.Renew), CancellationToken.None);
        Assert.Equal(Ipv4ChangeOutcome.Rejected, refused.Outcome);
        Assert.Empty(staticOne.Calls);
    }

    [Fact]
    public void Renew_operations_round_trip_in_the_request_contract()
    {
        var parsed = Ipv4ChangeRequest.Parse(Renew(Ipv4Operation.ReleaseRenew).ToJsonString());

        Assert.Equal(Ipv4Operation.ReleaseRenew, parsed!.Operation);
    }
}
