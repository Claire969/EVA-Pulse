using System.Text.Json;
using System.Text.Json.Nodes;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Settings;

namespace EvaPulse.Core.Tests.Settings;

/// <summary>Versioned JSON format: round trip, field-level validation, migration, unknown fields.</summary>
public class SettingsJsonTests
{
    private static MonitoringSettings Custom() => new()
    {
        SelectedAdapterId = "{7C1A2B3D-0000-4E5F-8A9B-112233445566}",
        SelectedAdapterName = "Wi-Fi",
        GatewayTargetOverride = "10.0.0.254",
        InternetTarget = "9.9.9.9",
        DnsServerOverride = "1.0.0.1",
        DnsQueryHostname = "clearcomputing.be",
        IcmpInterval = TimeSpan.FromMilliseconds(500),
        DnsInterval = TimeSpan.FromMilliseconds(2000),
        ProbeTimeout = TimeSpan.FromMilliseconds(800),
        GatewayProbeEnabled = false,
        ChartHistory = TimeSpan.FromMinutes(15),
        StatisticsWindow = TimeSpan.FromSeconds(120),
        ConsecutiveFailureThreshold = 5,
        DegradedFailurePercent = 2.5,
        DegradedMinimumSamples = 50,
        AudibleAlertEnabled = true,
        PublicIpLookupEnabled = true,
    };

    [Fact]
    public void Defaults_RoundTrip()
    {
        var document = SettingsJson.Read(SettingsJson.Write(new MonitoringSettings()));

        Assert.Equal(new MonitoringSettings(), document.Settings);
        Assert.Equal(SettingsJson.CurrentSchemaVersion, document.SchemaVersion);
        Assert.Empty(document.Warnings);
    }

    [Fact]
    public void CustomValues_RoundTrip()
    {
        var document = SettingsJson.Read(SettingsJson.Write(Custom()));

        Assert.Equal(Custom(), document.Settings);
        Assert.Empty(document.Warnings);
    }

    [Fact]
    public void WrittenFile_IsReadableByHumans()
    {
        var json = SettingsJson.Write(new MonitoringSettings());
        var root = JsonNode.Parse(json)!;

        Assert.Contains("\n", json);
        Assert.Equal(1, root["schemaVersion"]!.GetValue<int>());
        Assert.Equal(200, root["intervals"]!["icmpMs"]!.GetValue<int>());
        Assert.Equal(1000, root["intervals"]!["dnsMs"]!.GetValue<int>());
        Assert.Equal(1000, root["intervals"]!["timeoutMs"]!.GetValue<int>());
        Assert.Equal(60, root["display"]!["chartHistorySeconds"]!.GetValue<int>());
        Assert.Equal("1.1.1.1", root["targets"]!["internet"]!.GetValue<string>());
        Assert.Equal("example.com", root["targets"]!["dnsQueryName"]!.GetValue<string>());
        Assert.False(root["publicIp"]!["enabled"]!.GetValue<bool>());
        Assert.False(root["alerts"]!["audible"]!.GetValue<bool>());
        Assert.Null(root["adapter"]!["id"]);
    }

    [Fact]
    public void InvalidFields_FallBackToDefaults_OneByOne()
    {
        const string json = """
        {
          "schemaVersion": 1,
          "intervals": { "icmpMs": 250, "dnsMs": "fast", "timeoutMs": 800 },
          "display": { "chartHistorySeconds": 120 },
          "targets": { "internet": "one.one.one.one", "dnsQueryName": "" },
          "probes": { "dns": "yes" },
          "diagnostics": { "degradedFailurePercent": 150 }
        }
        """;

        var document = SettingsJson.Read(json);
        var s = document.Settings;

        Assert.Equal(TimeSpan.FromMilliseconds(200), s.IcmpInterval);      // 250 not allowed
        Assert.Equal(TimeSpan.FromMilliseconds(1000), s.DnsInterval);      // wrong type
        Assert.Equal(TimeSpan.FromMilliseconds(800), s.ProbeTimeout);      // valid value kept
        Assert.Equal(TimeSpan.FromSeconds(60), s.ChartHistory);            // 120 s not allowed
        Assert.Equal("1.1.1.1", s.InternetTarget);                          // host names refused
        Assert.Equal("example.com", s.DnsQueryHostname);                    // empty refused
        Assert.True(s.DnsProbeEnabled);                                     // "yes" is not a boolean
        Assert.Equal(5.0, s.DegradedFailurePercent);
        Assert.Equal(7, document.Warnings.Count);
        Assert.Contains(document.Warnings, w => w.StartsWith("\"intervals.icmpMs\" = 250 is not allowed", StringComparison.Ordinal));
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void NullOverrides_MeanAutomatic()
    {
        var document = SettingsJson.Read("""{ "schemaVersion": 1, "targets": { "gatewayOverride": null, "dnsServerOverride": "  " } }""");

        Assert.Null(document.Settings.GatewayTargetOverride);
        Assert.Null(document.Settings.DnsServerOverride);
        Assert.Empty(document.Warnings);
    }

    [Fact]
    public void HandEditedFiles_WithCommentsAndTrailingCommas_AreAccepted()
    {
        const string json = """
        {
          // edited by hand on site
          "schemaVersion": 1,
          "intervals": { "icmpMs": 100, },
        }
        """;

        Assert.Equal(TimeSpan.FromMilliseconds(100), SettingsJson.Read(json).Settings.IcmpInterval);
    }

    [Fact]
    public void DocumentWithoutVersion_IsMigratedFromVersion0()
    {
        var document = SettingsJson.Read("""{ "intervals": { "icmpMs": 1000 } }""");

        Assert.Equal(0, document.SchemaVersion);
        Assert.Equal(1, document.Root["schemaVersion"]!.GetValue<int>());
        Assert.Equal(TimeSpan.FromMilliseconds(1000), document.Settings.IcmpInterval);
    }

    [Fact]
    public void UnknownFields_ArePreservedWhenWriting()
    {
        var document = SettingsJson.Read("""{ "schemaVersion": 1, "ui": { "theme": "dark" }, "intervals": { "icmpMs": 500, "burst": 3 } }""");

        var written = JsonNode.Parse(SettingsJson.Write(document.Settings with { IcmpInterval = TimeSpan.FromMilliseconds(100) }, document.Root))!;

        Assert.Equal("dark", written["ui"]!["theme"]!.GetValue<string>());
        Assert.Equal(3, written["intervals"]!["burst"]!.GetValue<int>());
        Assert.Equal(100, written["intervals"]!["icmpMs"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("[1, 2, 3]")]
    [InlineData("{ not json")]
    [InlineData("\"text\"")]
    [InlineData("{ \"schemaVersion\": \"one\" }")]
    public void NonObjects_AndBrokenJson_AreRejected(string json)
    {
        Assert.ThrowsAny<JsonException>(() => SettingsJson.Read(json));
    }
}
