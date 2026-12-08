using System.Text.RegularExpressions;
using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Tests.Support;
using static EvaPulse.Core.Diagnostics.ProbeHealth;

namespace EvaPulse.Core.Tests.Diagnostics;

/// <summary>Every row of the unified truth table (docs/ARCHITECTURE.md).</summary>
public class DiagnosticTruthTableTests
{
    [Theory]
    //          Gateway          Internet         DNS                     Expected diagnosis
    [InlineData(Responding,      Responding,      Responding,             NetworkDiagnosis.Operational)]
    [InlineData(WaitingForData,  Responding,      Responding,             NetworkDiagnosis.Operational)]
    [InlineData(Responding,      Responding,      Disabled,               NetworkDiagnosis.Operational)]
    [InlineData(Degraded,        Responding,      Responding,             NetworkDiagnosis.ConnectionDegraded)]
    [InlineData(Responding,      Responding,      Degraded,               NetworkDiagnosis.ConnectionDegraded)]
    [InlineData(NotResponding,   NotResponding,   NotResponding,          NetworkDiagnosis.PossibleLocalNetworkIssue)]
    [InlineData(NotResponding,   NotResponding,   Disabled,               NetworkDiagnosis.PossibleLocalNetworkIssue)]
    [InlineData(NotResponding,   Disabled,        Disabled,               NetworkDiagnosis.PossibleLocalNetworkIssue)]
    [InlineData(NotResponding,   NotResponding,   Responding,             NetworkDiagnosis.PossibleIcmpFiltering)]
    [InlineData(NotResponding,   NotResponding,   DnsResolutionFailing,   NetworkDiagnosis.PossibleIcmpFiltering)]
    [InlineData(NotResponding,   Responding,      Responding,             NetworkDiagnosis.GatewayIcmpUnavailable)]
    [InlineData(NotResponding,   Disabled,        Responding,             NetworkDiagnosis.GatewayIcmpUnavailable)]
    [InlineData(NotResponding,   Responding,      NotResponding,          NetworkDiagnosis.PossibleDnsIssue)]
    [InlineData(Responding,      NotResponding,   NotResponding,          NetworkDiagnosis.PossibleInternetIssue)]
    [InlineData(Responding,      NotResponding,   DnsResolutionFailing,   NetworkDiagnosis.PossibleInternetIssue)]
    [InlineData(Responding,      NotResponding,   Disabled,               NetworkDiagnosis.PossibleInternetIssue)]
    [InlineData(Disabled,        NotResponding,   NotResponding,          NetworkDiagnosis.PossibleConnectivityIssue)]
    [InlineData(Responding,      NotResponding,   Responding,             NetworkDiagnosis.PossibleIcmpFiltering)]
    [InlineData(Responding,      Responding,      NotResponding,          NetworkDiagnosis.PossibleDnsIssue)]
    [InlineData(Responding,      Responding,      DnsResolutionFailing,   NetworkDiagnosis.PossibleDnsIssue)]
    [InlineData(LocalProbeError, Responding,      Responding,             NetworkDiagnosis.LocalProbeError)]
    [InlineData(Responding,      LocalProbeError, NotResponding,          NetworkDiagnosis.LocalProbeError)]
    [InlineData(WaitingForData,  WaitingForData,  WaitingForData,         NetworkDiagnosis.CollectingData)]
    [InlineData(Disabled,        Disabled,        Disabled,               NetworkDiagnosis.NothingToMonitor)]
    public void Row(ProbeHealth gateway, ProbeHealth internet, ProbeHealth dns, NetworkDiagnosis expected)
    {
        var report = DiagnosticEngine.Decide(running: true, Snap.Healths(gateway, internet, dns));

        Assert.Equal(expected, report.Diagnosis);
    }

    [Fact]
    public void Stopped_IsReportedFirst()
    {
        var report = DiagnosticEngine.Decide(running: false, Snap.Healths(NotResponding, NotResponding, NotResponding));

        Assert.Equal(NetworkDiagnosis.MonitoringStopped, report.Diagnosis);
        Assert.Equal(Certainty.Observed, report.Certainty);
    }

    [Fact]
    public void DisconnectedAdapter_IsAFact_NotAGuess()
    {
        var probes = new Dictionary<ProbeKind, ProbeAssessment>
        {
            [ProbeKind.Gateway] = Snap.Health(ProbeKind.Gateway, Idle, ProbeIdleReason.NetworkDisconnected),
            [ProbeKind.Internet] = Snap.Health(ProbeKind.Internet, Idle, ProbeIdleReason.NetworkDisconnected),
            [ProbeKind.Dns] = Snap.Health(ProbeKind.Dns, Disabled),
        };

        var report = DiagnosticEngine.Decide(running: true, probes);

        Assert.Equal(NetworkDiagnosis.NetworkDisconnected, report.Diagnosis);
        Assert.Equal(Certainty.Observed, report.Certainty);
        Assert.Equal(Severity.Error, report.Severity);
    }

    [Fact]
    public void LocalProbeError_IsNeverDescribedAsPacketLoss()
    {
        var report = DiagnosticEngine.Decide(running: true, Snap.Healths(Responding, LocalProbeError, Responding));

        Assert.Contains("not packet loss", report.Explanation);
        Assert.Contains("Internet", report.Explanation);
    }

    [Fact]
    public void Degraded_NamesTheAffectedProbe()
    {
        var report = DiagnosticEngine.Decide(running: true, Snap.Healths(Responding, Degraded, Responding));

        Assert.StartsWith("Internet:", report.Explanation);
        Assert.Contains("7.5 %", report.Explanation);
    }

    [Fact]
    public void Operational_ListsProbesThatAreNotMeasured()
    {
        var report = DiagnosticEngine.Decide(running: true, Snap.Healths(Idle, Responding, Responding));

        Assert.Equal(NetworkDiagnosis.Operational, report.Diagnosis);
        Assert.Contains("Not measured: Gateway", report.Explanation);
    }

    /// <summary>
    /// Exhaustive check over all 9 × 9 × 9 health combinations: the table never throws, always answers,
    /// and every probable cause is worded as a possibility — never as a certainty.
    /// </summary>
    [Fact]
    public void AllCombinations_HintsAreNeverWordedAsCertainties()
    {
        var wording = new Regex(@"\b(Possible|may|probably)\b");
        var healths = Enum.GetValues<ProbeHealth>();
        var combinations = 0;

        foreach (var g in healths)
        {
            foreach (var i in healths)
            {
                foreach (var d in healths)
                {
                    var report = DiagnosticEngine.Decide(running: true, Snap.Healths(g, i, d));
                    combinations++;

                    Assert.False(string.IsNullOrWhiteSpace(report.Headline));
                    Assert.False(string.IsNullOrWhiteSpace(report.Explanation));
                    if (report.Certainty == Certainty.Hint)
                    {
                        Assert.Matches(wording, report.Headline);
                    }
                }
            }
        }

        Assert.Equal(729, combinations);
    }

    [Fact]
    public void Evaluate_UsesMeasuredSnapshots()
    {
        var engine = new DiagnosticEngine(DiagnosticOptions.Default);
        var snapshot = Snap.Running(
            Snap.NotResponding(ProbeKind.Gateway),
            Snap.Responding(ProbeKind.Internet),
            Snap.Responding(ProbeKind.Dns));

        var report = engine.Evaluate(snapshot);

        Assert.Equal(NetworkDiagnosis.GatewayIcmpUnavailable, report.Diagnosis);
        Assert.Equal(ProbeHealth.NotResponding, report.Probes[ProbeKind.Gateway].Health);
        Assert.Equal(ProbeHealth.Responding, report.Probes[ProbeKind.Internet].Health);
    }
}
