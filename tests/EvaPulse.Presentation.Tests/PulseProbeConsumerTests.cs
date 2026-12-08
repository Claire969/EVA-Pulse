using System.Net;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Pulse;
using EvaPulse.Presentation.Probes;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-r1 — the shared Pulse Core consumer component used by IP instances and Pulsator probes: lease lifecycle, each
/// sample delivered once, new measurement / new context detection, pause, refusal, release.
/// </summary>
public sealed class PulseProbeConsumerTests : IAsyncLifetime
{
    private readonly FakeClock _clock = new();
    private readonly PulseCore _core;
    private readonly FakeProbe _icmp;
    private int _calls;

    public PulseProbeConsumerTests()
    {
        _core = new PulseCore(_clock, new ManualTime(), new PulseCoreOptions { ManualScheduling = true });
        _icmp = new FakeProbe(ProbeKind.Internet, (_, _) =>
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(ProbeResponse.Success(TimeSpan.FromMilliseconds(5)));
        });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _core.DisposeAsync();

    private PulseSubscription Wanted(string target = "1.1.1.1", string id = "test:1") => new()
    {
        ConsumerId = id,
        ConsumerName = "Test",
        Purpose = "test",
        Probe = new PulseProbeDefinition
        {
            Protocol = ProbeProtocol.IcmpEcho,
            ContextKind = ProbeKind.Internet,
            AdapterId = "{ETH}",
            SourceAddress = IPAddress.Parse("10.0.0.2"),
            Target = target,
            Timeout = TimeSpan.FromSeconds(1),
            Transport = _icmp,
        },
        Interval = TimeSpan.FromSeconds(1),
    };

    private void Seconds(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _core.RunDue();
            _clock.Elapsed += TimeSpan.FromSeconds(1);
        }
    }

    [Fact]
    public void Each_sample_is_delivered_once_and_the_first_read_is_a_new_measurement()
    {
        using var consumer = new PulseProbeConsumer(_core);
        Assert.False(consumer.IsSubscribed);
        Assert.Same(ProbeConsumerRead.None, consumer.Read());

        Assert.Null(consumer.Sync(Wanted()));
        Seconds(3);
        var first = consumer.Read();
        Assert.True(first.NewMeasurement);
        Assert.False(first.NewContext);
        Assert.Equal(3, first.Samples.Count);

        Seconds(2);
        var second = consumer.Read();
        Assert.False(second.NewMeasurement);
        Assert.Equal(2, second.Samples.Count);
        Assert.Empty(consumer.Read().Samples); // nothing new: nothing delivered twice
        Assert.Equal(5, consumer.Statistics()!.Session.Completed);
    }

    [Fact]
    public void A_changed_definition_is_a_new_measurement_and_a_renewal_a_new_context()
    {
        using var consumer = new PulseProbeConsumer(_core);
        consumer.Sync(Wanted());
        Seconds(2);
        consumer.Read();

        consumer.Sync(Wanted(target: "9.9.9.9"));
        Seconds(1);
        var moved = consumer.Read();
        Assert.True(moved.NewMeasurement);
        Assert.Single(_core.GetSnapshot().Streams); // the old stream was released with its last consumer

        consumer.Lease!.RenewContext();
        Seconds(1);
        var renewed = consumer.Read();
        Assert.False(renewed.NewMeasurement);
        Assert.True(renewed.NewContext);
    }

    [Fact]
    public void Pause_attributes_nothing_and_release_unsubscribes()
    {
        using var consumer = new PulseProbeConsumer(_core);
        consumer.Sync(Wanted());
        Seconds(2);
        consumer.Read();

        consumer.Sync(Wanted(), paused: true);
        Seconds(3);
        Assert.Equal(PulseConsumerState.Paused, consumer.State);
        Assert.True(PulseProbeConsumer.IsWaiting(consumer.State));
        Assert.Empty(consumer.Read().Samples);
        Assert.Equal(2, _calls); // only consumer, paused: the stream does not send

        consumer.Sync(Wanted(), paused: false);
        Seconds(1);
        Assert.Single(consumer.Read().Samples);

        Assert.True(consumer.Release());
        Assert.False(consumer.Release());
        Assert.Equal(PulseConsumerState.Released, consumer.State);
        Assert.Equal(0, _core.GetSnapshot().Consumers);
        Assert.Null(consumer.Sync(null));
    }

    [Fact]
    public void A_refused_request_returns_the_reason_and_holds_nothing()
    {
        using var consumer = new PulseProbeConsumer(_core);

        var refused = consumer.Sync(Wanted() with { Interval = TimeSpan.FromMilliseconds(1) });

        Assert.NotNull(refused);
        Assert.False(consumer.IsSubscribed);
        Assert.Equal(0, _core.GetSnapshot().Consumers);
    }

    [Fact]
    public void Route_descriptions_never_claim_a_result()
    {
        Assert.Contains("route mismatch", PulseProbeConsumer.RouteRefusal(PulseConsumerState.RouteMismatch), StringComparison.Ordinal);
        Assert.Contains("nothing is sent", PulseProbeConsumer.RouteRefusal(PulseConsumerState.RouteUnavailable), StringComparison.Ordinal);
        Assert.Null(PulseProbeConsumer.RouteRefusal(PulseConsumerState.Active));
        Assert.Equal("route check matches this interface", PulseProbeConsumer.RouteText(RouteVerdict.Matched));
        Assert.Equal("route not checked yet", PulseProbeConsumer.RouteText(RouteVerdict.NotChecked));
    }
}
