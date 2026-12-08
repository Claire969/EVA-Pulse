using EvaPulse.Core.Models;
using EvaPulse.Core.Statistics;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Statistics;

/// <summary>
/// Requirement 6: statistics from different adapters or connection contexts never mix.
/// </summary>
public class ContextIsolationTests
{
    [Fact]
    public void ResultFromAnotherContext_IsRejected()
    {
        var wifi = Probe.Context(adapterId: "adapter-wifi");
        var ethernet = Probe.Context(adapterId: "adapter-ethernet");
        var engine = Probe.Engine(wifi);
        Assert.True(engine.TryRegisterSent(1, Probe.SentAt(1)));

        var status = engine.RecordResult(Probe.Ok(ethernet, 1, 3));

        Assert.Equal(RecordStatus.ForeignContext, status);
        var snapshot = engine.GetSnapshot();
        Assert.Equal(0, snapshot.Session.Completed);
        Assert.Equal(1, snapshot.Pending);
        Assert.Equal(1, snapshot.Rejected);
    }

    [Fact]
    public void SameSettings_StillProduceDistinctContexts()
    {
        // Reconnecting to the same adapter is a new context: a late result from before the
        // disconnection must not be merged into the new statistics.
        var before = Probe.Context();
        var after = Probe.Context();

        Assert.NotEqual(before.Id, after.Id);

        var engine = Probe.Engine(after);
        Assert.True(engine.TryRegisterSent(1, Probe.SentAt(1)));
        Assert.Equal(RecordStatus.ForeignContext, engine.RecordResult(Probe.Timeout(before, 1)));
        Assert.Equal(0, engine.GetSnapshot().Session.Failed);
    }

    [Fact]
    public void Snapshot_ExposesItsContext()
    {
        var ctx = Probe.Context(ProbeKind.Internet);
        var snapshot = Probe.Engine(ctx).GetSnapshot();

        Assert.Same(ctx, snapshot.Context);
        Assert.Equal(ProbeKind.Internet, snapshot.Context.Kind);
    }

    [Fact]
    public void Context_RecordsBindingGuarantee()
    {
        var bound = MonitoringContext.Create(ProbeKind.Internet, "a", "Wi-Fi", null, "1.1.1.1", interfaceBindingGuaranteed: true);
        var unbound = MonitoringContext.Create(ProbeKind.Internet, "a", "Wi-Fi", null, "1.1.1.1", interfaceBindingGuaranteed: false);

        Assert.True(bound.InterfaceBindingGuaranteed);
        Assert.False(unbound.InterfaceBindingGuaranteed);
    }

    [Fact]
    public void Context_ValidatesDnsQueryName()
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            MonitoringContext.Create(ProbeKind.Dns, "a", "Wi-Fi", null, "192.168.1.1", true));
        Assert.Throws<ArgumentException>(() =>
            MonitoringContext.Create(ProbeKind.Gateway, "a", "Wi-Fi", null, "192.168.1.1", true, "example.com"));
        Assert.ThrowsAny<ArgumentException>(() =>
            MonitoringContext.Create(ProbeKind.Gateway, " ", "Wi-Fi", null, "192.168.1.1", true));
    }
}
