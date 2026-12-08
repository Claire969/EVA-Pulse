using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Monitoring;

public class ProbeTargetResolverTests
{
    private static readonly MonitoringSettings Defaults = new();

    [Fact]
    public void Disconnected_ResolvesNoTarget_ForEveryProbe()
    {
        foreach (var kind in new[] { ProbeKind.Gateway, ProbeKind.Internet, ProbeKind.Dns })
        {
            var resolution = ProbeTargetResolver.Resolve(kind, FakeNetwork.Disconnected(), Defaults);

            Assert.Null(resolution.Target);
            Assert.Equal(ProbeIdleReason.NetworkDisconnected, resolution.Reason);
        }
    }

    [Fact]
    public void Connected_UsesAdapterGatewayInternetTargetAndDnsServer()
    {
        var state = FakeNetwork.Connected(gateway: "192.168.77.1", dns: "192.168.77.2");

        var gateway = ProbeTargetResolver.Resolve(ProbeKind.Gateway, state, Defaults).Target!;
        var internet = ProbeTargetResolver.Resolve(ProbeKind.Internet, state, Defaults).Target!;
        var dns = ProbeTargetResolver.Resolve(ProbeKind.Dns, state, Defaults).Target!;

        Assert.Equal("192.168.77.1", gateway.Target);
        Assert.Equal("1.1.1.1", internet.Target);
        Assert.Equal("192.168.77.2", dns.Target);
        Assert.Equal("example.com", dns.DnsQueryName);
        Assert.Null(gateway.DnsQueryName);
        Assert.Equal("wifi-1", gateway.AdapterId);
        Assert.Equal(state.SourceAddress, internet.SourceAddress);
    }

    [Fact]
    public void Overrides_TakePrecedence()
    {
        var settings = new MonitoringSettings { GatewayTargetOverride = " 10.0.0.254 ", DnsServerOverride = "9.9.9.9" };

        var state = FakeNetwork.Connected(gateway: null, dns: null);

        Assert.Equal("10.0.0.254", ProbeTargetResolver.Resolve(ProbeKind.Gateway, state, settings).Target!.Target);
        Assert.Equal("9.9.9.9", ProbeTargetResolver.Resolve(ProbeKind.Dns, state, settings).Target!.Target);
    }

    [Fact]
    public void MissingGatewayOrDns_IsReported()
    {
        var state = FakeNetwork.Connected(gateway: null, dns: null);

        Assert.Equal(ProbeIdleReason.NoDefaultGateway, ProbeTargetResolver.Resolve(ProbeKind.Gateway, state, Defaults).Reason);
        Assert.Equal(ProbeIdleReason.NoDnsServer, ProbeTargetResolver.Resolve(ProbeKind.Dns, state, Defaults).Reason);
        Assert.NotNull(ProbeTargetResolver.Resolve(ProbeKind.Internet, state, Defaults).Target);
    }

    [Fact]
    public void BindingGuarantee_IsCarriedIntoTheContext()
    {
        var state = FakeNetwork.Connected() with { InterfaceBindingGuaranteed = false };

        var context = ProbeTargetResolver.Resolve(ProbeKind.Internet, state, Defaults).Target!.CreateContext();

        Assert.False(context.InterfaceBindingGuaranteed);
    }

    [Fact]
    public void EqualInputs_GiveEqualTargets_AndAnyChangeGivesADifferentTarget()
    {
        var a = ProbeTargetResolver.Resolve(ProbeKind.Gateway, FakeNetwork.Connected(), Defaults).Target;
        var b = ProbeTargetResolver.Resolve(ProbeKind.Gateway, FakeNetwork.Connected(), Defaults).Target;
        var otherAdapter = ProbeTargetResolver.Resolve(ProbeKind.Gateway, FakeNetwork.Connected(adapterId: "eth-1"), Defaults).Target;
        var otherSource = ProbeTargetResolver.Resolve(ProbeKind.Gateway, FakeNetwork.Connected(source: "192.168.1.51"), Defaults).Target;

        Assert.Equal(a, b);
        Assert.NotEqual(a, otherAdapter);
        Assert.NotEqual(a, otherSource);
    }
}

public class ProbeResponseTests
{
    [Fact]
    public void Success_CarriesResponseTime()
    {
        var response = ProbeResponse.Success(TimeSpan.FromMilliseconds(3), dnsResponseCode: 0, dnsUsedTcp: true);

        Assert.Equal(ProbeOutcome.Success, response.Outcome);
        Assert.Equal(TimeSpan.FromMilliseconds(3), response.RoundTripTime);
        Assert.True(response.DnsUsedTcp);
    }

    [Fact]
    public void Timeout_HasNoResponseTime()
    {
        Assert.Null(ProbeResponse.Timeout.RoundTripTime);
        Assert.Same(ProbeResponse.Timeout, ProbeResponse.NoResponse(ProbeOutcome.Timeout));
    }

    [Fact]
    public void FactoryMethods_RejectInconsistentOutcomes()
    {
        Assert.Throws<ArgumentException>(() => ProbeResponse.Responded(ProbeOutcome.Timeout, TimeSpan.FromMilliseconds(1)));
        Assert.Throws<ArgumentException>(() => ProbeResponse.NoResponse(ProbeOutcome.Success));
        Assert.Throws<ArgumentException>(() => ProbeResponse.NoResponse(ProbeOutcome.DnsServerFailure));
        Assert.Throws<ArgumentException>(() => ProbeResponse.NoResponse(ProbeOutcome.Cancelled));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProbeResponse.Success(TimeSpan.FromMilliseconds(-1)));
    }

    [Fact]
    public void DnsErrorAnswers_AreResponses()
    {
        var response = ProbeResponse.Responded(ProbeOutcome.DnsServerFailure, TimeSpan.FromMilliseconds(12), dnsResponseCode: 2);

        Assert.Equal(2, response.DnsResponseCode);
        Assert.NotNull(response.RoundTripTime);
    }
}
