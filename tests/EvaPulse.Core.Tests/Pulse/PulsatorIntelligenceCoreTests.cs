using System.Net;
using EvaPulse.Core.Dns;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Core.Tests.Dns;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Pulse;

/// <summary>Phase 6.5-m2 (Core): A-record answers for host-name targets, strict explicit Classic adapter, sleep in Pulse Core, target text.</summary>
public sealed class PulsatorIntelligenceCoreTests
{
    private static byte[] WithAnswers(ushort id, string name, params string[] addresses)
    {
        var header = DnsMessageTests.Response(id, name, answers: addresses.Length);
        var list = new List<byte>(header);
        foreach (var address in addresses)
        {
            list.AddRange([0xC0, 0x0C]); // pointer to the question name
            list.AddRange([0x00, 0x01, 0x00, 0x01]); // A, IN
            list.AddRange([0x00, 0x00, 0x00, 0x3C]); // TTL 60
            list.AddRange([0x00, 0x04]);
            list.AddRange(IPAddress.Parse(address).GetAddressBytes());
        }

        return [.. list];
    }

    [Fact]
    public void A_records_are_read_only_from_a_matching_noerror_answer()
    {
        var answer = WithAnswers(0x1234, "probe.example", "203.0.113.53", "203.0.113.54");
        Assert.Equal(new[] { IPAddress.Parse("203.0.113.53"), IPAddress.Parse("203.0.113.54") }, DnsMessage.ReadIPv4Answers(answer, 0x1234, "probe.example"));
        Assert.Empty(DnsMessage.ReadIPv4Answers(answer, 0x9999, "probe.example")); // another query
        Assert.Empty(DnsMessage.ReadIPv4Answers(answer, 0x1234, "other.example"));
        Assert.Empty(DnsMessage.ReadIPv4Answers(DnsMessageTests.Response(0x1234, "probe.example", rcode: 3, answers: 0), 0x1234, "probe.example"));
        var truncatedRecord = answer[..^2];
        Assert.Single(DnsMessage.ReadIPv4Answers(truncatedRecord, 0x1234, "probe.example")); // the damaged record is ignored
    }

    [Theory]
    [InlineData("probe.example", true)]
    [InlineData("gw", true)]
    [InlineData("-bad.example", false)]
    [InlineData("a b.example", false)]
    [InlineData("10.0.0", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("2001:db8::1", false)]
    public void Host_names_are_validated_without_ipv6(string text, bool expected) => Assert.Equal(expected, ProbeTargetText.IsHostName(text));

    [Fact]
    public async Task An_explicit_classic_adapter_is_interface_constrained_and_automatic_stays_automatic()
    {
        var set = new ProbeSet();
        await using (var engine = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected())))
        {
            await engine.StartAsync(EngineTest.FastSettings with { SelectedAdapterId = FakeNetwork.Connected().AdapterId });
            Assert.True(await EngineTest.Eventually(() => engine.Core.GetSnapshot().Streams.Count > 0));
            Assert.All(engine.Core.GetSnapshot().Streams.SelectMany(s => s.Consumers), c => Assert.Equal(PulseRouteRequirement.InterfaceConstrained, c.Route));
        }

        await using (var automatic = new MonitoringEngine(set.All, new FakeNetwork(FakeNetwork.Connected())))
        {
            await automatic.StartAsync(EngineTest.FastSettings with { SelectedAdapterId = null });
            Assert.True(await EngineTest.Eventually(() => automatic.Core.GetSnapshot().Streams.Count > 0));
            Assert.All(automatic.Core.GetSnapshot().Streams.SelectMany(s => s.Consumers), c => Assert.Equal(PulseRouteRequirement.Automatic, c.Route));
        }
    }

    [Fact]
    public void Discovery_options_are_bounded()
    {
        var options = new UpstreamDiscoveryOptions();
        Assert.Equal(2, options.FirstTtl);
        Assert.Equal(8, options.MaxTtl);
        Assert.Equal(14, options.MaximumRequests);
        Assert.Equal(TimeSpan.FromSeconds(1), options.AttemptTimeout);
    }
}
