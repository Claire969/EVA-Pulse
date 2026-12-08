using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;

namespace EvaPulse.Core.Tests.Models;

public class ReadingTests
{
    [Fact]
    public void Measured_IsGenuine()
    {
        var reading = Reading<int>.Measured(-55);

        Assert.True(reading.HasValue);
        Assert.True(reading.IsGenuineMeasurement);
        Assert.Equal(-55, reading.Value);
    }

    [Fact]
    public void Estimated_IsNeverGenuine_AndRequiresAnExplanation()
    {
        var reading = Reading<int>.Estimated(-60, "Derived from 80 % signal quality");

        Assert.True(reading.HasValue);
        Assert.False(reading.IsGenuineMeasurement);
        Assert.Equal(ReadingSource.Estimated, reading.Source);
        Assert.ThrowsAny<ArgumentException>(() => Reading<int>.Estimated(-60, ""));
    }

    [Fact]
    public void Simulated_IsNeverGenuine()
    {
        var reading = Reading<double>.Simulated(12.5);

        Assert.False(reading.IsGenuineMeasurement);
        Assert.Equal(ReadingSource.Simulated, reading.Source);
    }

    [Fact]
    public void Default_And_Unavailable_HaveNoValue()
    {
        Reading<int> defaultReading = default;
        var unavailable = Reading<int>.Unavailable("Location permission denied");

        Assert.False(defaultReading.HasValue);
        Assert.False(unavailable.HasValue);
        Assert.False(unavailable.IsGenuineMeasurement);
        Assert.Equal("Location permission denied", unavailable.Note);
    }
}

public class MonitoringSettingsTests
{
    [Fact]
    public void Defaults_MatchSpecificationAndApprovedDecisions()
    {
        var s = new MonitoringSettings();

        Assert.Equal("1.1.1.1", s.InternetTarget);
        Assert.Equal("example.com", s.DnsQueryHostname);
        Assert.Equal(TimeSpan.FromMilliseconds(200), s.IcmpInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), s.DnsInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), s.ProbeTimeout);
        Assert.Equal(TimeSpan.FromSeconds(60), s.ChartHistory);
        Assert.Equal(3, s.ConsecutiveFailureThreshold);
        Assert.Equal(5.0, s.DegradedFailurePercent);
        Assert.True(s.DegradedMinimumSamples > 1);
        Assert.False(s.AudibleAlertEnabled);
        Assert.True(s.GatewayProbeEnabled && s.InternetProbeEnabled && s.DnsProbeEnabled);
        Assert.Null(s.GatewayTargetOverride);
        Assert.Null(s.DnsServerOverride);
        Assert.Empty(s.Validate());
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(500)]
    [InlineData(1000)]
    public void SupportedIcmpIntervals_AreValid(int ms)
    {
        Assert.Empty(new MonitoringSettings { IcmpInterval = TimeSpan.FromMilliseconds(ms) }.Validate());
    }

    [Theory]
    [InlineData(50)]
    [InlineData(250)]
    [InlineData(2000)]
    public void OtherIcmpIntervals_AreRejected(int ms)
    {
        Assert.NotEmpty(new MonitoringSettings { IcmpInterval = TimeSpan.FromMilliseconds(ms) }.Validate());
    }

    [Fact]
    public void InvalidValues_AreReported()
    {
        var s = new MonitoringSettings
        {
            ChartHistory = TimeSpan.FromMinutes(2),
            ProbeTimeout = TimeSpan.Zero,
            ConsecutiveFailureThreshold = 0,
            DegradedFailurePercent = 0,
            DegradedMinimumSamples = 0,
            InternetTarget = " ",
            DnsQueryHostname = "",
            DnsInterval = TimeSpan.FromMilliseconds(100),
        };

        Assert.Equal(8, s.Validate().Count);
    }
}
