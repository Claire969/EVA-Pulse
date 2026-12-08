using System.Globalization;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Configuration;
using EvaPulse.Core.Diagnostics;
using EvaPulse.Core.Events;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;
using EvaPulse.Core.Network;
using EvaPulse.Core.Settings;
using EvaPulse.Platform.Windows;
using EvaPulse.Platform.Windows.Wlan;

// EVA Pulse smoke test — real network, read-only, no admin rights.
//
//   EvaPulse.SmokeTest                       auto-select the adapter, monitor 20 s
//   EvaPulse.SmokeTest --list                list adapters and exit
//   EvaPulse.SmokeTest --list --all          also show non-IP pseudo-interfaces (NDIS filters)
//   EvaPulse.SmokeTest --adapter "Wi-Fi"     choose an adapter by name (or its number from --list)
//   EvaPulse.SmokeTest --seconds 60          monitoring duration
//   EvaPulse.SmokeTest --public-ip           also look up the public IP (HTTPS, api.ipify.org)
//   EvaPulse.SmokeTest --write-settings      save the selected adapter to the settings file (only write action)
//
// Exit code: 0 = completed, 1 = no usable adapter or bad arguments, 2 = monitoring failed.

var options = SmokeOptions.Parse(args);
if (options is null)
{
    Console.WriteLine("Usage: EvaPulse.SmokeTest [--list] [--all] [--adapter NAME|NUMBER] [--seconds N] [--public-ip] [--write-settings]");
    return 1;
}

Banner();
var adapterService = new WindowsNetworkAdapterService();
var adapters = options.All ? adapterService.GetAllAdapters() : adapterService.GetAdapters();

Section(options.All ? "Network interfaces (all, including non-IP pseudo-interfaces)" : "Network adapters (IP-capable)");
for (var i = 0; i < adapters.Count; i++)
{
    var a = adapters[i];
    var speed = a.LinkSpeedBitsPerSecond is { } bps ? $"{bps / 1_000_000} Mbit/s" : "speed n/a";
    Line($"[{i + 1}] {a.Name} — {a.Description}", a.IsUp ? ConsoleColor.Gray : ConsoleColor.DarkGray);
    Line($"     {a.Kind}, {(a.IsUp ? "Up" : "Down")}, {a.MacAddress ?? "no MAC"}, {speed}{(a.IsDefaultRouteInterface ? ", default route" : "")}", ConsoleColor.DarkGray);
}

if (options.ListOnly)
{
    return 0;
}

// ----- Settings (read-only unless --write-settings) ---------------------------------------------------
var fileSystem = new PhysicalSettingsFileSystem();
var store = new SettingsService(SettingsLocator.ResolveDefault(fileSystem), fileSystem);
var loaded = store.Load();
Section("Settings");
Line($"File        {store.Location.FilePath}");
Line($"            {store.Location.Reason}", ConsoleColor.DarkGray);
Line($"Status      {loaded.Status}{(loaded.IsReadOnly ? " (protected: will not be overwritten)" : "")}");
foreach (var message in loaded.Messages)
{
    Line(message, ConsoleColor.Yellow);
}

var settings = loaded.Settings;
var selection = AdapterSelection.Resolve(settings, adapters);
if (options.Adapter is null)
{
    Line(selection.Message, selection.Status == AdapterSelectionStatus.SavedAdapterMissing ? ConsoleColor.Yellow : ConsoleColor.Gray);
}

var selected = options.Adapter is null
    ? selection.Adapter
    : adapters.FirstOrDefault(a => string.Equals(a.Name, options.Adapter, StringComparison.OrdinalIgnoreCase))
      ?? (int.TryParse(options.Adapter, out var n) && n >= 1 && n <= adapters.Count ? adapters[n - 1] : null);

if (selected is null)
{
    Line("No usable adapter found.", ConsoleColor.Red);
    return 1;
}

Section($"Selected adapter: {selected.Name}");
var config = adapterService.GetIpConfiguration(selected.Id);
if (config is not null)
{
    foreach (var a in config.IPv4Addresses)
    {
        Line($"IPv4        {a.Address} / {a.SubnetMask}{(a.IsAutomaticPrivate ? "  (self-assigned: DHCP did not answer)" : "")}");
    }

    foreach (var a in config.IPv6Addresses)
    {
        Line($"IPv6        {a}{(a.IsIPv6LinkLocal ? "  (link-local)" : "")}");
    }

    Line($"Gateway     {string.Join(", ", config.Gateways.Select(g => g.ToString())).OrIfEmpty("none")}");
    Line($"DNS         {string.Join(", ", config.DnsServers.Select(d => d.ToString())).OrIfEmpty("none")}");
    Line($"DHCP        {(config.DhcpEnabled is { } dhcp ? (dhcp ? "enabled" : "disabled") : "unknown")}" +
         $"{(config.DhcpServers.Count > 0 ? $", server {string.Join(", ", config.DhcpServers)}" : "")}");
}

if (selected.Kind == AdapterKind.WiFi)
{
    using var wlan = new WindowsWirelessInformationService();
    var wifi = wlan.GetWifiInfo(selected.Id);
    Section("Wi-Fi");
    if (wifi.Message is not null)
    {
        Line(wifi.Message, ConsoleColor.Yellow);
    }

    Line($"SSID        {Show(wifi.Ssid)}");
    Line($"BSSID       {Show(wifi.Bssid)}");
    Line($"Signal      {Show(wifi.SignalQualityPercent, "%")}   RSSI {Show(wifi.RssiDbm, " dBm")}");
    Line($"Channel     {Show(wifi.Channel)}   Band {(wifi.Band.HasValue ? WifiFacts.BandName(wifi.Band.Value) + Tag(wifi.Band.Source) : "n/a")}   Freq {Show(wifi.FrequencyMHz, " MHz")}");
    Line($"Standard    {Show(wifi.Standard)}");
    Line($"PHY rate    TX {Show(wifi.TxRateMbps, " Mbit/s")}   RX {Show(wifi.RxRateMbps, " Mbit/s")}");
}

if (options.PublicIp)
{
    Section("Public IP (HTTPS)");
    var state = NetworkStateMapper.ToNetworkState(selected, config);
    var publicIp = await new PublicIpService().LookupAsync(state.SourceAddress, CancellationToken.None);
    Line(publicIp.Address.HasValue ? $"Public IP   {publicIp.Address.Value}" : $"Public IP   unavailable: {publicIp.Address.Note}",
        publicIp.Address.HasValue ? ConsoleColor.Gray : ConsoleColor.Yellow);
    Line($"            {publicIp.Note}", ConsoleColor.DarkGray);
}

if (options.WriteSettings)
{
    var saved = store.Save(settings with { SelectedAdapterId = selected.Id, SelectedAdapterName = selected.Name });
    Section("Save settings");
    Line(saved.Message, saved.Success ? ConsoleColor.Green : ConsoleColor.Red);
}

// ----- Live monitoring --------------------------------------------------------------------------------
Section($"Monitoring for {options.Seconds} s (Ctrl+C to stop early)");
var probes = WindowsPlatform.CreateProbes();
using var network = new WindowsNetworkStateSource(adapterService, selected.Id);
using var power = new WindowsPowerEventSource();
var log = new EventLogService(new SystemMonotonicClock());
var diagnostics = new DiagnosticEngine(DiagnosticOptions.From(settings));
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(options.Seconds));
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

var exitCode = 0;
await using (var engine = new MonitoringEngine(probes, network, TimeProvider.System, power))
{
    engine.EventRaised += (_, e) => log.Record(e);
    log.RecordApplicationStarted();
    if (!power.IsAvailable)
    {
        log.Add(Severity.Warning, EventCategory.System, "Native suspend/resume notifications unavailable");
    }

    try
    {
        await engine.StartAsync(settings);
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, stop.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var snapshot = engine.GetSnapshot();
            var report = diagnostics.Evaluate(snapshot);
            log.ObserveDiagnosis(report);

            var parts = snapshot.Probes.Values.Select(p => ProbeColumn(p));
            Line($"{DateTime.Now:HH:mm:ss}  {string.Join("  ", parts)}  » {report.Headline}", ColorOf(report.Severity));
        }

        await engine.StopAsync();

        Section("Final statistics — current context only");
        Line("Counters restart whenever a probe gets a new context (reconnection, configuration change, resume).", ConsoleColor.DarkGray);
        foreach (var probe in engine.GetSnapshot().Probes.Values)
        {
            var s = probe.Statistics;
            if (s is null)
            {
                Line($"{probe.Kind,-9} {probe.Status} {ProbeAssessor.IdleText(probe.IdleReason)}");
                continue;
            }

            var l = s.Session.Latency;
            Line($"{probe.Kind,-9} contexts this session: {probe.ContextsStarted}, current context since {s.Duration.TotalSeconds:0} s", ConsoleColor.DarkGray);
            Line($"{probe.Kind,-9} target {s.Context.Target,-15} sent {s.Sent,5}  ok {s.Session.Succeeded,5}  failed {s.Session.Failed,4} " +
                 $"(local {s.Session.LocalErrors})  min/avg/max {Ms(l?.MinimumMs)}/{Ms(l?.AverageMs)}/{Ms(l?.MaximumMs)}  jitter {Ms(l?.JitterMs)}" +
                 $"{(s.Context.InterfaceBindingGuaranteed ? "" : "  [routing not guaranteed]")}");
        }
    }
    catch (Exception ex)
    {
        Line($"Monitoring failed: {ex.Message}", ConsoleColor.Red);
        exitCode = 2;
    }
}

WindowsPlatform.DisposeProbes(probes);

Section("Event log");
foreach (var entry in log.GetEntries())
{
    // Grouped lines: first time on the left, number of occurrences and last time on the right.
    var repeat = entry.Count > 1 ? $"  (×{entry.Count}, last {entry.LastOccurrenceUtc.ToLocalTime():HH:mm:ss})" : "";
    Line($"{entry.LocalTime:HH:mm:ss}  {entry.Severity,-11} {entry.Message}{repeat}", ColorOf(entry.Severity));
}

Console.WriteLine();
return exitCode;

// ----- helpers -------------------------------------------------------------------------------------------------

static void Banner()
{
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine();
    Console.WriteLine("  E V A   P U L S E   —   smoke test        ___/\\  /\\____");
    Console.WriteLine("  Every network has a heartbeat.                \\/");
    Console.ResetColor();
    Console.WriteLine("  Read-only. Real network. Powered by Clearcomputing.");
}

static void Section(string title)
{
    Console.WriteLine();
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"── {title} ".PadRight(72, '─'));
    Console.ResetColor();
}

static void Line(string text, ConsoleColor color = ConsoleColor.Gray)
{
    Console.ForegroundColor = color;
    Console.WriteLine("  " + text);
    Console.ResetColor();
}

static string ProbeColumn(ProbeSnapshot p)
{
    var name = p.Kind switch { ProbeKind.Gateway => "GW", ProbeKind.Internet => "NET", _ => "DNS" };
    var latest = p.Statistics?.Latest;
    if (p.Status != ProbeRunStatus.Active || latest is null)
    {
        return $"{name} {"--",7}";
    }

    return latest.RoundTripTime is { } rtt
        ? $"{name} {(rtt.TotalMilliseconds < 1 ? "<1 ms" : rtt.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms"),7}"
        : $"{name} {ShortOutcome(latest.Outcome),7}";
}

static string ShortOutcome(ProbeOutcome outcome) => outcome switch
{
    ProbeOutcome.Timeout => "timeout",
    ProbeOutcome.LocalError => "local!",
    ProbeOutcome.IcmpUnreachable => "unreach",
    ProbeOutcome.DnsServerFailure => "SERVFAIL",
    ProbeOutcome.DnsNameError => "NXDOMAIN",
    ProbeOutcome.DnsRefused => "REFUSED",
    _ => outcome.ToString(),
};

static string Ms(double? value) => value is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) : "-";

static string Tag(ReadingSource source) => source switch
{
    ReadingSource.Estimated => " (estimated)",
    ReadingSource.Simulated => " (simulated)",
    _ => "",
};

static string Show<T>(Reading<T> reading, string unit = "") =>
    reading.HasValue ? $"{reading.Value}{unit}{Tag(reading.Source)}" : $"n/a ({reading.Note ?? "not reported"})";

static ConsoleColor ColorOf(Severity severity) => severity switch
{
    Severity.Success => ConsoleColor.Green,
    Severity.Warning => ConsoleColor.Yellow,
    Severity.Error => ConsoleColor.Red,
    _ => ConsoleColor.Gray,
};

internal sealed record SmokeOptions(bool ListOnly, bool All, string? Adapter, int Seconds, bool PublicIp, bool WriteSettings)
{
    public static SmokeOptions? Parse(string[] args)
    {
        var list = false;
        var all = false;
        string? adapter = null;
        var seconds = 20;
        var publicIp = false;
        var writeSettings = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--list":
                    list = true;
                    break;
                case "--all":
                    all = true;
                    break;
                case "--adapter" when i + 1 < args.Length:
                    adapter = args[++i];
                    break;
                case "--seconds" when i + 1 < args.Length && int.TryParse(args[i + 1], out var s) && s is > 0 and <= 86_400:
                    seconds = s;
                    i++;
                    break;
                case "--public-ip":
                    publicIp = true;
                    break;
                case "--write-settings":
                    writeSettings = true;
                    break;
                default:
                    return null;
            }
        }

        return new SmokeOptions(list, all, adapter, seconds, publicIp, writeSettings);
    }
}

internal static class StringExtensions
{
    public static string OrIfEmpty(this string value, string fallback) => string.IsNullOrEmpty(value) ? fallback : value;
}
