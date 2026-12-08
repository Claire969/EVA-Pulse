using EvaPulse.Core.Configuration;
using EvaPulse.Core.Events;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Settings;
using EvaPulse.Core.Tests.Support;

namespace EvaPulse.Core.Tests.Settings;

/// <summary>Stable adapter identity: matched by GUID, missing adapter reported explicitly.</summary>
public class AdapterSelectionTests
{
    private static NetworkAdapterInfo Adapter(string id, string name, bool up = true, bool defaultRoute = false, AdapterKind kind = AdapterKind.WiFi) =>
        new(id, name, name + " adapter", kind, up, null, null, defaultRoute);

    private static readonly NetworkAdapterInfo Wifi = Adapter("{AAAA}", "Wi-Fi", defaultRoute: true);
    private static readonly NetworkAdapterInfo Ethernet = Adapter("{BBBB}", "Ethernet", kind: AdapterKind.Ethernet);

    [Fact]
    public void SavedAdapter_IsFoundByIdentifier_NotByPositionOrName()
    {
        var renamed = Ethernet with { Name = "Ethernet 3" };
        var settings = new MonitoringSettings { SelectedAdapterId = "{bbbb}", SelectedAdapterName = "Ethernet" };

        var selection = AdapterSelection.Resolve(settings, [Wifi, renamed]);

        Assert.Equal(AdapterSelectionStatus.Saved, selection.Status);
        Assert.Same(renamed, selection.Adapter);
    }

    [Fact]
    public void MissingSavedAdapter_IsReportedExplicitly()
    {
        var settings = new MonitoringSettings { SelectedAdapterId = "{CCCC}", SelectedAdapterName = "USB Ethernet" };

        var selection = AdapterSelection.Resolve(settings, [Wifi, Ethernet]);

        Assert.Equal(AdapterSelectionStatus.SavedAdapterMissing, selection.Status);
        Assert.Same(Wifi, selection.Adapter);
        Assert.Contains("\"USB Ethernet\" is not present", selection.Message);
        Assert.Contains("saved choice is kept", selection.Message);
    }

    [Fact]
    public void NoSavedAdapter_IsAutomatic_AndNoAdapterIsSaidPlainly()
    {
        Assert.Equal(AdapterSelectionStatus.Automatic, AdapterSelection.Resolve(new MonitoringSettings(), [Ethernet, Wifi]).Status);

        var none = AdapterSelection.Resolve(new MonitoringSettings(), []);
        Assert.Equal(AdapterSelectionStatus.NoAdapter, none.Status);
        Assert.Null(none.Adapter);
    }
}

/// <summary>What each settings change requires.</summary>
public class SettingsChangesTests
{
    private static readonly MonitoringSettings Defaults = new();

    [Fact]
    public void NoChange_HasNoImpact()
    {
        Assert.Empty(SettingsChanges.Compare(Defaults, new MonitoringSettings()));
        Assert.Equal(SettingsImpact.None, SettingsChanges.OverallImpact([]));
    }

    [Theory]
    [InlineData("chart", SettingsImpact.DisplayOnly)]
    [InlineData("alert", SettingsImpact.DisplayOnly)]
    [InlineData("publicip", SettingsImpact.DisplayOnly)]
    [InlineData("threshold", SettingsImpact.DiagnosticsOnly)]
    [InlineData("degraded", SettingsImpact.DiagnosticsOnly)]
    [InlineData("interval", SettingsImpact.RestartMonitoring)]
    [InlineData("timeout", SettingsImpact.RestartMonitoring)]
    [InlineData("target", SettingsImpact.RestartMonitoring)]
    [InlineData("probe", SettingsImpact.RestartMonitoring)]
    [InlineData("window", SettingsImpact.RestartMonitoring)]
    [InlineData("adapter", SettingsImpact.ChangeAdapter)]
    public void EachSetting_HasTheRightImpact(string which, SettingsImpact expected)
    {
        var changed = which switch
        {
            "chart" => Defaults with { ChartHistory = TimeSpan.FromMinutes(5) },
            "alert" => Defaults with { AudibleAlertEnabled = true },
            "publicip" => Defaults with { PublicIpLookupEnabled = true },
            "threshold" => Defaults with { ConsecutiveFailureThreshold = 5 },
            "degraded" => Defaults with { DegradedFailurePercent = 10 },
            "interval" => Defaults with { IcmpInterval = TimeSpan.FromMilliseconds(500) },
            "timeout" => Defaults with { ProbeTimeout = TimeSpan.FromMilliseconds(2000) },
            "target" => Defaults with { InternetTarget = "9.9.9.9" },
            "probe" => Defaults with { DnsProbeEnabled = false },
            "window" => Defaults with { StatisticsWindow = TimeSpan.FromSeconds(120) },
            _ => Defaults with { SelectedAdapterId = "{AAAA}", SelectedAdapterName = "Wi-Fi" },
        };

        var change = Assert.Single(SettingsChanges.Compare(Defaults, changed));
        Assert.Equal(expected, change.Impact);
    }

    [Fact]
    public void Changes_AreDescribedReadably_AndTheMostDisruptiveWins()
    {
        var changed = Defaults with { IcmpInterval = TimeSpan.FromMilliseconds(500), ChartHistory = TimeSpan.FromMinutes(5) };

        var changes = SettingsChanges.Compare(Defaults, changed);

        var interval = changes.Single(c => c.Name == "ICMP interval");
        Assert.Equal("200 ms", interval.OldValue);
        Assert.Equal("500 ms", interval.NewValue);
        Assert.Equal(SettingsImpact.RestartMonitoring, SettingsChanges.OverallImpact(changes));
    }

    [Fact]
    public void AdapterNameAlone_IsNotAChange()
    {
        Assert.Empty(SettingsChanges.Compare(Defaults with { SelectedAdapterName = "Wi-Fi" }, Defaults with { SelectedAdapterName = "Wi-Fi 2" }));
    }
}

/// <summary>Applying settings to a running engine: controlled restart, never mixed statistics.</summary>
[Collection(TimingCollection.Name)]
public class SettingsApplyTests
{
    [Fact]
    public async Task MeasurementChange_RestartsWithNewContexts_AndLogsIt()
    {
        var network = new FakeNetwork(FakeNetwork.Connected());
        await using var engine = new MonitoringEngine(new ProbeSet().All, network);
        var log = new EventLogService(new FakeClock());
        var before = EngineTest.FastSettings;
        await engine.StartAsync(before);
        Assert.True(await EngineTest.Eventually(() => engine.GetSnapshot().Probes[ProbeKind.Gateway].Statistics!.Session.Completed >= 3));
        var oldContext = engine.GetSnapshot().Probes[ProbeKind.Gateway].Statistics!.Context.Id;

        var after = before with { InternetTarget = "9.9.9.9" };
        var result = await SettingsChanges.ApplyAsync(engine, before, after, log: log);

        Assert.True(result.MonitoringRestarted);
        Assert.Equal(MonitoringState.Running, engine.State);
        Assert.Equal(after, engine.CurrentSettings);
        var snapshot = engine.GetSnapshot();
        Assert.NotEqual(oldContext, snapshot.Probes[ProbeKind.Gateway].Statistics!.Context.Id);
        Assert.Equal("9.9.9.9", snapshot.Probes[ProbeKind.Internet].Statistics!.Context.Target);
        Assert.Contains(log.GetEntries(), e => e.Message == "Settings changed: Internet target 1.1.1.1 → 9.9.9.9");
    }

    [Fact]
    public async Task DisplayAndDiagnosticChanges_DoNotInterruptMonitoring()
    {
        await using var engine = new MonitoringEngine(new ProbeSet().All, new FakeNetwork(FakeNetwork.Connected()));
        var before = EngineTest.FastSettings;
        await engine.StartAsync(before);
        var context = engine.GetSnapshot().Probes[ProbeKind.Gateway].Statistics!.Context.Id;

        var result = await SettingsChanges.ApplyAsync(engine, before,
            before with { ChartHistory = TimeSpan.FromMinutes(5), ConsecutiveFailureThreshold = 5 });

        Assert.False(result.MonitoringRestarted);
        Assert.True(result.DiagnosticsChanged);
        Assert.Equal(context, engine.GetSnapshot().Probes[ProbeKind.Gateway].Statistics!.Context.Id);
    }

    [Fact]
    public async Task AdapterChange_SelectsTheNewAdapter_ThenRestarts()
    {
        await using var engine = new MonitoringEngine(new ProbeSet().All, new FakeNetwork(FakeNetwork.Connected()));
        var before = EngineTest.FastSettings;
        await engine.StartAsync(before);
        string? selected = null;

        var result = await SettingsChanges.ApplyAsync(engine, before,
            before with { SelectedAdapterId = "{BBBB}", SelectedAdapterName = "Ethernet" }, id => selected = id);

        Assert.Equal(SettingsImpact.ChangeAdapter, result.Impact);
        Assert.Equal("{BBBB}", selected);
        Assert.True(result.MonitoringRestarted);
    }

    [Fact]
    public async Task InvalidSettings_AreRejected_AndMonitoringContinues()
    {
        await using var engine = new MonitoringEngine(new ProbeSet().All, new FakeNetwork(FakeNetwork.Connected()));
        await engine.StartAsync(EngineTest.FastSettings);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.RestartAsync(EngineTest.FastSettings with { IcmpInterval = TimeSpan.FromMilliseconds(42) }));

        Assert.Equal(MonitoringState.Running, engine.State);
    }

    [Fact]
    public async Task StoppedEngine_IsNotStartedByASettingsChange()
    {
        await using var engine = new MonitoringEngine(new ProbeSet().All, new FakeNetwork(FakeNetwork.Connected()));

        var result = await SettingsChanges.ApplyAsync(engine, new MonitoringSettings(), new MonitoringSettings { InternetTarget = "9.9.9.9" });

        Assert.False(result.MonitoringRestarted);
        Assert.Equal(MonitoringState.Stopped, engine.State);
    }
}
