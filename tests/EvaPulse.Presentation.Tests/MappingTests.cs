using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>Number formatting shown everywhere in the window and tray.</summary>
public sealed class FormatTests
{
    [Theory]
    [InlineData(null, "—")]
    [InlineData(0.4, "<1 ms")]
    [InlineData(5.25, "5.3 ms")]
    [InlineData(9.94, "9.9 ms")]
    [InlineData(42.4, "42 ms")]
    [InlineData(1234.0, "1234 ms")]
    public void Latency(double? ms, string expected) => Assert.Equal(expected, Format.Latency(ms));

    [Theory]
    [InlineData(null, "—")]
    [InlineData(0.0, "0.0 %")]
    [InlineData(2.5, "2.5 %")]
    [InlineData(37.4, "37 %")]
    public void Percent(double? value, string expected) => Assert.Equal(expected, Format.Percent(value));

    [Fact]
    public void Duration_switches_to_hours()
    {
        Assert.Equal("02:05", Format.Duration(TimeSpan.FromSeconds(125)));
        Assert.Equal("1:00:07", Format.Duration(TimeSpan.FromSeconds(3607)));
    }

    [Fact]
    public void Link_speed_uses_gigabits_from_one_gigabit()
    {
        Assert.Equal("866 Mbit/s", Format.LinkSpeed(866_000_000));
        Assert.Equal("2.5 Gbit/s", Format.LinkSpeed(2_500_000_000));
        Assert.Equal("—", Format.LinkSpeed(null));
    }

    [Fact]
    public void Unavailable_reading_is_never_shown_as_a_value()
    {
        var view = Format.ReadingOf(Reading<int>.Unavailable("Location services off"), v => v.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("—", view.Text);
        Assert.True(view.IsUnavailable);
        Assert.Equal("Location services off", view.Note);
    }

    [Fact]
    public void Estimated_reading_keeps_its_badge()
    {
        var view = Format.ReadingOf(Reading<int>.Estimated(-61, "From signal quality"), v => $"{v} dBm");
        Assert.Equal("-61 dBm", view.Text);
        Assert.True(view.IsEstimated);
        Assert.False(string.IsNullOrEmpty(view.Badge));
    }
}

/// <summary>Probe cards: what the technician reads first.</summary>
public sealed class ProbePanelMapperTests
{
    private static ProbeAssessment Assess(ProbeKind kind, ProbeHealth health) => new(kind, health, "summary");

    [Fact]
    public void Waiting_for_data_while_running_says_collecting_data()
    {
        var panel = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Gateway, null), Assess(ProbeKind.Gateway, ProbeHealth.WaitingForData), monitoringRunning: true);

        Assert.Equal("Collecting data", panel.Health);
        Assert.Equal(StatusKind.Info, panel.HealthKind);
        Assert.Equal("—", panel.Current);
        Assert.False(panel.IsStale);
    }

    [Fact]
    public void Waiting_for_data_while_stopped_is_not_collecting()
    {
        var panel = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Gateway, null, ProbeRunStatus.Stopped), Assess(ProbeKind.Gateway, ProbeHealth.WaitingForData), false);
        Assert.Equal("No data", panel.Health);
    }

    [Fact]
    public void Timeout_is_never_shown_as_zero_milliseconds()
    {
        var stats = Snap.Stats(ProbeKind.Internet, Snap.Ok(12), Snap.Ok(14), Snap.Timeout());
        var panel = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Internet, stats), Assess(ProbeKind.Internet, ProbeHealth.Responding), true);

        Assert.Equal("Timeout", panel.Current);
        Assert.Equal(StatusKind.Error, panel.CurrentKind);
        Assert.DoesNotContain("0 ms", panel.Current, StringComparison.Ordinal);
        Assert.Equal("Packet loss", panel.FailureLabel);
        Assert.Equal("12 ms", panel.Minimum);
        Assert.Equal("14 ms", panel.Maximum);
    }

    [Fact]
    public void Local_errors_are_shown_apart_and_not_counted_as_failures()
    {
        var stats = Snap.Stats(ProbeKind.Gateway, Snap.Ok(3), Snap.Local(), Snap.Local(), Snap.Timeout());
        var panel = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Gateway, stats), Assess(ProbeKind.Gateway, ProbeHealth.Responding), true);

        Assert.True(panel.HasLocalErrors);
        Assert.Equal("2", panel.LocalErrors);
        Assert.Equal("1", panel.Failed); // the timeout only
    }

    [Fact]
    public void Latest_local_error_reads_local_error()
    {
        var stats = Snap.Stats(ProbeKind.Gateway, Snap.Ok(3), Snap.Local());
        var panel = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Gateway, stats), Assess(ProbeKind.Gateway, ProbeHealth.Responding), true);
        Assert.Equal("Local error", panel.Current);
        Assert.Equal(StatusKind.Warning, panel.CurrentKind);
    }

    [Fact]
    public void Dns_card_uses_query_wording_and_shows_error_code_with_latency()
    {
        var stats = Snap.Stats(ProbeKind.Dns, Snap.Ok(20), (ProbeOutcome.DnsServerFailure, 12, 2));
        var panel = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Dns, stats), Assess(ProbeKind.Dns, ProbeHealth.DnsResolutionFailing), true);

        Assert.Equal("Query failures", panel.FailureLabel);
        Assert.Equal("12 ms (SERVFAIL)", panel.Current);
        Assert.Equal("Resolution failing", panel.Health);
        Assert.NotNull(panel.ServerSilence);
        Assert.StartsWith("DNS query example.com", panel.Method, StringComparison.Ordinal);
    }

    [Fact]
    public void Ended_context_is_grey_and_timestamped()
    {
        var stats = Snap.Stats(ProbeKind.Gateway, Snap.Ok(3), Snap.Ok(4));
        var panel = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Gateway, stats, endedContext: true), Assess(ProbeKind.Gateway, ProbeHealth.WaitingForData), true);

        Assert.True(panel.IsStale);
        Assert.Equal(StatusKind.Stale, panel.HealthKind);
        Assert.Equal(StatusKind.Stale, panel.CurrentKind);
        Assert.StartsWith("Previous connection — as of ", panel.StaleNote, StringComparison.Ordinal);
    }

    [Fact]
    public void Stopped_monitoring_keeps_figures_marked_as_stopped()
    {
        var stats = Snap.Stats(ProbeKind.Internet, Snap.Ok(10));
        var panel = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Internet, stats, ProbeRunStatus.Stopped), Assess(ProbeKind.Internet, ProbeHealth.Stopped), false);

        Assert.True(panel.IsStale);
        Assert.StartsWith("Monitoring stopped — as of ", panel.StaleNote, StringComparison.Ordinal);
        Assert.Equal("10 ms", panel.Current); // last value kept, in grey
    }

    [Theory]
    [InlineData(ProbeHealth.Responding, "Responding", StatusKind.Good)]
    [InlineData(ProbeHealth.Degraded, "Degraded", StatusKind.Warning)]
    [InlineData(ProbeHealth.NotResponding, "Not responding", StatusKind.Error)]
    [InlineData(ProbeHealth.LocalProbeError, "Probe error (local)", StatusKind.Warning)]
    [InlineData(ProbeHealth.Idle, "Paused", StatusKind.Neutral)]
    [InlineData(ProbeHealth.Disabled, "Disabled", StatusKind.Neutral)]
    public void Health_labels(ProbeHealth health, string text, StatusKind kind) =>
        Assert.Equal((text, kind), ProbePanelMapper.HealthOf(health, monitoringRunning: true));
}

/// <summary>Diagnosis banner and notification-area icon.</summary>
public sealed class DiagnosticAndTrayTests
{
    private static DiagnosticReport Report(NetworkDiagnosis diagnosis, Severity severity, Certainty certainty = Certainty.Observed) =>
        new(diagnosis, severity, certainty, "Headline", "Explanation", new Dictionary<ProbeKind, ProbeAssessment>());

    [Fact]
    public void Hint_is_labelled_as_probable_cause()
    {
        Assert.Equal("Probable cause — not a certainty", DiagnosticBanner.From(Report(NetworkDiagnosis.PossibleDnsIssue, Severity.Warning, Certainty.Hint)).CertaintyLabel);
        Assert.Equal("Measured", DiagnosticBanner.From(Report(NetworkDiagnosis.Operational, Severity.Success)).CertaintyLabel);
    }

    [Fact]
    public void Collecting_data_is_info_never_good()
    {
        var banner = DiagnosticBanner.From(Report(NetworkDiagnosis.CollectingData, Severity.Information));
        Assert.Equal(StatusKind.Info, banner.Kind);
        Assert.Equal(TrayState.Unknown, TrayPresentation.StateOf(Report(NetworkDiagnosis.CollectingData, Severity.Information)));
    }

    [Theory]
    [InlineData(NetworkDiagnosis.MonitoringStopped, Severity.Information, TrayState.Stopped)]
    [InlineData(NetworkDiagnosis.Operational, Severity.Success, TrayState.Healthy)]
    [InlineData(NetworkDiagnosis.ConnectionDegraded, Severity.Warning, TrayState.Degraded)]
    [InlineData(NetworkDiagnosis.PossibleDnsIssue, Severity.Warning, TrayState.Degraded)]
    [InlineData(NetworkDiagnosis.PossibleDnsIssue, Severity.Error, TrayState.Problem)]
    [InlineData(NetworkDiagnosis.NetworkDisconnected, Severity.Error, TrayState.Problem)]
    [InlineData(NetworkDiagnosis.PossibleInternetIssue, Severity.Error, TrayState.Problem)]
    public void Tray_colour_follows_the_diagnosis(NetworkDiagnosis diagnosis, Severity severity, TrayState expected) =>
        Assert.Equal(expected, TrayPresentation.StateOf(Report(diagnosis, severity)));

    [Fact]
    public void Quick_view_fits_the_native_tooltip_and_keeps_the_headline()
    {
        var text = TrayPresentation.QuickView(
            "Possible Internet issue — the gateway answers but the Internet target does not",
            "Wi-Fi with a very long adapter name for testing purposes",
            "EventNet-Backstage-5GHz · 5 GHz ch 36 · 78 %",
            "192.168.100.123",
            "203.0.113.200",
            "3.2 ms, 0.0 % loss",
            "Timeout, 100 % loss");

        Assert.True(text.Length <= TrayPresentation.MaximumTooltipLength);
        Assert.StartsWith("EVA Pulse — Possible Internet issue", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Quick_view_contains_everything_when_it_fits()
    {
        var text = TrayPresentation.QuickView("Operational", "Wi-Fi", "Hall-A · ch 36", "10.0.0.5", null, "2 ms, 0.0 % loss", "15 ms, 0.0 % loss");
        Assert.Equal("EVA Pulse — Operational\nWi-Fi: Hall-A · ch 36\nIP 10.0.0.5\nGW 2 ms, 0.0 % loss\nNET 15 ms, 0.0 % loss", text);
    }

    [Fact]
    public void Single_overlong_line_is_truncated_with_an_ellipsis()
    {
        var text = TrayPresentation.QuickView(new string('x', 300), null, null, null, null, null, null);
        Assert.Equal(TrayPresentation.MaximumTooltipLength, text.Length);
        Assert.EndsWith("…", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Stale_probe_gives_no_tray_line()
    {
        var stats = Snap.Stats(ProbeKind.Gateway, Snap.Ok(3));
        var stale = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Gateway, stats, endedContext: true), new ProbeAssessment(ProbeKind.Gateway, ProbeHealth.WaitingForData, "s"), true);
        var live = ProbePanelMapper.Map(Snap.Probe(ProbeKind.Gateway, stats), new ProbeAssessment(ProbeKind.Gateway, ProbeHealth.Responding, "s"), true);

        Assert.Null(TrayPresentation.ProbeLine(stale));
        Assert.StartsWith("3.0 ms, ", TrayPresentation.ProbeLine(live), StringComparison.Ordinal);
    }
}

/// <summary>Adapter, IP and Wi-Fi detail rows.</summary>
public sealed class DetailMapperTests
{
    [Fact]
    public void Public_ip_is_shown_as_off_when_disabled()
    {
        var ip = new FakeAdapters().GetIpConfiguration(Adapters.WifiId);
        var rows = DetailMapper.AdapterAndIp(Adapters.Wifi, ip, null, publicIpEnabled: false);
        var row = Assert.Single(rows, r => r.Label == "Public IP");
        Assert.Equal("Off", row.Value);
    }

    [Fact]
    public void Missing_ip_configuration_is_unavailable_not_empty()
    {
        var rows = DetailMapper.AdapterAndIp(Adapters.Wifi, null, null, publicIpEnabled: false);
        var ipv4 = Assert.Single(rows, r => r.Label == "IPv4");
        Assert.Equal("—", ipv4.Value);
        Assert.True(ipv4.IsUnavailable);
    }

    [Fact]
    public void Known_ip_configuration_is_listed()
    {
        var ip = new FakeAdapters().GetIpConfiguration(Adapters.WifiId);
        var rows = DetailMapper.AdapterAndIp(Adapters.Wifi, ip, null, publicIpEnabled: true);
        Assert.Equal("192.168.1.50/24", Assert.Single(rows, r => r.Label == "IPv4").Value);
        Assert.Equal("Looking up…", Assert.Single(rows, r => r.Label == "Public IP").Value);
        Assert.Equal("Enabled", Assert.Single(rows, r => r.Label == "DHCP").Value);
    }

    [Fact]
    public void Not_connected_wifi_explains_itself()
    {
        var rows = DetailMapper.Wifi(WifiInfo.Unavailable(WifiStatus.NotConnected, "Not connected to a wireless network."));
        var row = Assert.Single(rows);
        Assert.Equal("Not connected", row.Value);
        Assert.True(row.IsUnavailable);
    }
}
