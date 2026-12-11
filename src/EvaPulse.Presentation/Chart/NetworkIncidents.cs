using System.Globalization;
using System.Net;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.Chart;

// 6.5-m3.1 — the Pulsator as a network black box: interface observations turned into evidence-labelled events, and
// incidents that group them with probe failures. Facts and qualified possibilities are kept apart; nothing here sends
// anything, and nothing claims a cause the observations do not show.

/// <summary>One passive observation of the selected interface (from reads the Pulsator already makes).</summary>
/// <param name="Listed">Windows lists the adapter.</param>
/// <param name="Kind">Ethernet / Wi-Fi / other, as Windows reports it.</param>
/// <param name="Name">Adapter name.</param>
/// <param name="Snapshot">IPv4 configuration read, when any.</param>
/// <param name="Wifi">WLAN connection attributes (Wi-Fi adapters only), when read.</param>
public sealed record InterfaceObservation(bool Listed, AdapterKind Kind, string Name, Ipv4Snapshot? Snapshot, WifiInfo? Wifi);

/// <summary>Differences between two observations of the same interface → events (pure).</summary>
public static class InterfaceObserver
{
    /// <summary>Evidence label of every interface event (polling: the time is when it was detected).</summary>
    public static string Evidence(TimeSpan readInterval) =>
        string.Create(CultureInfo.InvariantCulture, $"Windows interface data, detected by a {readInterval.TotalSeconds:0.#} s read (occurred up to that long before)");

    public static IReadOnlyList<ChartEvent> Diff(InterfaceObservation? before, InterfaceObservation after, TimeSpan at, TimeSpan readInterval)
    {
        ArgumentNullException.ThrowIfNull(after);
        var events = new List<ChartEvent>();
        if (before is null)
        {
            return events; // the first observation is the baseline: nothing "changed"
        }

        var evidence = Evidence(readInterval);
        var media = after.Kind == AdapterKind.WiFi ? "Wi-Fi" : after.Kind == AdapterKind.Ethernet ? "Ethernet" : "interface";
        void Add(ChartEventKind kind, string text, string? detail = null) => events.Add(new ChartEvent(at, kind, text, null, detail, evidence, after.Name));

        if (before.Listed && !after.Listed)
        {
            Add(ChartEventKind.AdapterGone, "Adapter no longer listed by Windows", "removed, disabled or driver reset (not distinguished)");
            return events;
        }

        if (!before.Listed && after.Listed)
        {
            Add(ChartEventKind.AdapterBack, "Adapter listed again", "same adapter identity");
        }

        var wasUp = before.Snapshot?.IsUp;
        var isUp = after.Snapshot?.IsUp;
        if (wasUp == true && isUp == false)
        {
            Add(ChartEventKind.LinkDown, $"{media} link down", "operational status down (cause not reported)");
        }
        else if (wasUp == false && isUp == true)
        {
            Add(ChartEventKind.LinkUp, $"{media} link up", after.Snapshot?.LinkSpeedBitsPerSecond is { } speed ? $"{speed / 1_000_000} Mbit/s" : null);
        }

        WifiDiff(before.Wifi, after.Wifi, Add);
        if (before.Snapshot is { IsUp: true } b && after.Snapshot is { IsUp: true } a)
        {
            ConfigDiff(b, a, Add);
        }

        return events;
    }

    private static void WifiDiff(WifiInfo? before, WifiInfo? after, Action<ChartEventKind, string, string?> add)
    {
        if (before is null || after is null)
        {
            return;
        }

        var was = before.Status == WifiStatus.Connected;
        var now = after.Status == WifiStatus.Connected;
        if (was && after.Status == WifiStatus.NotConnected) // only a reported non-association; an unreadable WLAN state is not a disconnection
        {
            var signal = before.RssiDbm.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"last observed signal {before.RssiDbm.Value} dBm{(before.RssiDbm.Source == ReadingSource.Measured ? string.Empty : " (estimated)")}")
                : null;
            add(ChartEventKind.WifiDisconnected, "Wi-Fi disconnected", Join(signal, "reason not reported by Windows here"));
            return;
        }

        if (before.Status == WifiStatus.NotConnected && now)
        {
            add(ChartEventKind.WifiConnected, $"Wi-Fi connected to {Text(after.Ssid)}", Text(after.Bssid));
            return;
        }

        if (!was || !now)
        {
            return;
        }

        if (Text(before.Ssid) != Text(after.Ssid))
        {
            add(ChartEventKind.WifiChange, "Wi-Fi network changed", $"{Text(before.Ssid)} → {Text(after.Ssid)}");
        }
        else if (before.Bssid.HasValue && after.Bssid.HasValue && !string.Equals(before.Bssid.Value, after.Bssid.Value, StringComparison.OrdinalIgnoreCase))
        {
            add(ChartEventKind.WifiChange, "Access point changed (roam)", Join($"{before.Bssid.Value} → {after.Bssid.Value}", ChannelText(before, after)));
        }
        else if (before.Channel.HasValue && after.Channel.HasValue && before.Channel.Value != after.Channel.Value)
        {
            add(ChartEventKind.WifiChange, "Wi-Fi channel changed", ChannelText(before, after));
        }
    }

    private static string? ChannelText(WifiInfo before, WifiInfo after) =>
        before.Channel.HasValue && after.Channel.HasValue && before.Channel.Value != after.Channel.Value
            ? string.Create(CultureInfo.InvariantCulture, $"channel {before.Channel.Value} → {after.Channel.Value}")
            : null;

    private static void ConfigDiff(Ipv4Snapshot before, Ipv4Snapshot after, Action<ChartEventKind, string, string?> add)
    {
        static string Addr(Ipv4Snapshot s) => s.PrimaryAddress is { } p ? string.Create(CultureInfo.InvariantCulture, $"{p.Address}/{p.PrefixLength}") : "none";
        static string List(IEnumerable<IPAddress> list) => string.Join(", ", list.Select(a => a.ToString())) is { Length: > 0 } t ? t : "none";
        static string Mode(Ipv4Mode m) => m == Ipv4Mode.Automatic ? "DHCP" : m == Ipv4Mode.Static ? "static" : "unknown";

        if (before.AddressMode != after.AddressMode)
        {
            add(ChartEventKind.ConfigChange, "Addressing mode changed", $"{Mode(before.AddressMode)} → {Mode(after.AddressMode)}");
        }

        if (Addr(before) != Addr(after))
        {
            add(ChartEventKind.ConfigChange, "IPv4 address changed", $"{Addr(before)} → {Addr(after)} (interface in {Mode(after.AddressMode)} mode; cause not reported)");
        }

        if (List(before.Gateways) != List(after.Gateways))
        {
            add(ChartEventKind.ConfigChange, "Default gateway changed", $"{List(before.Gateways)} → {List(after.Gateways)}");
        }

        if (List(before.DnsServers) != List(after.DnsServers))
        {
            add(ChartEventKind.ConfigChange, "DNS servers changed", $"{List(before.DnsServers)} → {List(after.DnsServers)}");
        }

        // A renewal is claimed only from changed lease metadata for the same address (unchanged settings prove nothing).
        if (before.RecordedLease is { ObtainedUtc: { } was } bl && after.RecordedLease is { ObtainedUtc: { } now } al
            && now != was && bl.Address.Equals(al.Address) && Addr(before) == Addr(after))
        {
            add(ChartEventKind.ConfigChange, "DHCP lease renewed", "lease time changed in Windows' record, same address");
        }
    }

    private static string Text(Reading<string> reading) => reading.HasValue && !string.IsNullOrEmpty(reading.Value) ? reading.Value : "unknown";

    private static string? Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p))) is { Length: > 0 } t ? t : null;
}

/// <summary>A group of related observations: what was observed, and what it may mean (qualified).</summary>
/// <param name="Start">First problem observation.</param>
/// <param name="End">Resolution (all affected probes answering, link / Wi-Fi / adapter back), or null while open.</param>
/// <param name="Events">Correlated events, in order.</param>
/// <param name="Affected">Probes that measured failures.</param>
/// <param name="Observed">Facts, concise.</param>
/// <param name="Interpretation">Possible meaning, always qualified; "cause unknown" without evidence.</param>
public sealed record NetworkIncident(TimeSpan Start, TimeSpan? End, IReadOnlyList<ChartEvent> Events, IReadOnlyList<string> Affected,
    string Observed, string Interpretation)
{
    public TimeSpan? Duration => End - Start;

    public bool IsOpen => End is null;
}

/// <summary>Groups events into incidents (pure; bounded by the event log).</summary>
public static class IncidentBuilder
{
    /// <summary>Configuration / Wi-Fi changes this close to an incident are listed with it (correlated, not causal).</summary>
    public static readonly TimeSpan Correlation = TimeSpan.FromSeconds(15);

    public static IReadOnlyList<NetworkIncident> Build(IReadOnlyList<ChartEvent> events, IReadOnlyCollection<string> probes)
    {
        ArgumentNullException.ThrowIfNull(events);
        var ordered = events.OrderBy(e => e.Time).ToArray();
        var incidents = new List<NetworkIncident>();
        List<ChartEvent>? current = null;
        TimeSpan start = default;
        var failing = new HashSet<string>(StringComparer.Ordinal);
        var everFailed = new List<string>();
        var linkDown = false;

        void Close(TimeSpan? end)
        {
            if (current is null)
            {
                return;
            }

            // correlated changes just before the start
            var before = ordered.Where(e => e.Time < start && start - e.Time <= Correlation && e.Kind is ChartEventKind.ConfigChange or ChartEventKind.WifiChange);
            var all = before.Concat(current).OrderBy(e => e.Time).ToArray();
            incidents.Add(new NetworkIncident(start, end, all, everFailed.Distinct().ToArray(), Observed(all), Interpret(all, everFailed.Distinct().ToArray(), probes)));
            current = null;
            failing.Clear();
            everFailed.Clear();
            linkDown = false;
        }

        foreach (var e in ordered)
        {
            if (e.Kind == ChartEventKind.UserAction && e.Text.StartsWith("Stopped", StringComparison.Ordinal))
            {
                Close(null); // monitoring stopped: the incident's end was not observed
                continue;
            }

            if (current is null)
            {
                if (!e.IsProblem)
                {
                    continue;
                }

                current = [];
                start = e.Time;
            }

            current.Add(e);
            switch (e.Kind)
            {
                case ChartEventKind.Failure when e.Probe is { } p:
                    failing.Add(p);
                    everFailed.Add(p);
                    break;
                case ChartEventKind.Recovery when e.Probe is { } p:
                    failing.Remove(p);
                    break;
                case ChartEventKind.LinkDown or ChartEventKind.WifiDisconnected or ChartEventKind.AdapterGone:
                    linkDown = true;
                    break;
                case ChartEventKind.LinkUp or ChartEventKind.WifiConnected or ChartEventKind.AdapterBack:
                    linkDown = false;
                    break;
            }

            if (failing.Count == 0 && !linkDown && e.Kind is ChartEventKind.Recovery or ChartEventKind.LinkUp or ChartEventKind.WifiConnected or ChartEventKind.AdapterBack)
            {
                Close(e.Time);
            }
        }

        Close(null); // still open at the end of the log

        return incidents;
    }

    private static string Observed(IReadOnlyList<ChartEvent> events)
    {
        var parts = events.Where(e => !e.IsNeutral)
            .GroupBy(e => e.Text)
            .Select(g => g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key);
        return string.Join("; ", parts);
    }

    /// <summary>Qualified possibilities from the observed pattern; "cause unknown" when the evidence does not say more.</summary>
    internal static string Interpret(IReadOnlyList<ChartEvent> events, IReadOnlyList<string> failed, IReadOnlyCollection<string> probes)
    {
        var notes = new List<string>();
        bool Has(ChartEventKind kind) => events.Any(e => e.Kind == kind);
        if (Has(ChartEventKind.AdapterGone))
        {
            notes.Add("The adapter disappeared from Windows (removed, disabled or driver reset — not distinguished).");
        }
        else if (Has(ChartEventKind.WifiDisconnected))
        {
            notes.Add("Observed Wi-Fi disconnection; the underlying reason is unknown (Windows did not report one here).");
        }
        else if (Has(ChartEventKind.LinkDown))
        {
            notes.Add(events.First(e => e.Kind == ChartEventKind.LinkDown).Text.StartsWith("Ethernet", StringComparison.Ordinal)
                ? "Observed local Ethernet link loss (not necessarily an unplugged cable)."
                : "Observed local link loss.");
        }
        else if (failed.Count > 0)
        {
            var set = failed.ToHashSet(StringComparer.Ordinal);
            var dnsFailed = events.Any(e => e.Kind == ChartEventKind.Failure && e.Protocol == "DNS");
            var icmpFailed = events.Any(e => e.Kind == ChartEventKind.Failure && e.Protocol != "DNS");
            if (dnsFailed && !icmpFailed)
            {
                notes.Add("A DNS transaction failed while IP reachability answered: a DNS issue is possible.");
            }
            else if (probes.Count >= 3 && probes.All(set.Contains))
            {
                notes.Add("All three probes failed with the link up: a local path or gateway issue is possible (not proven).");
            }
            else if (set.Contains("Upstream") && set.Contains("Internet") && !set.Contains("Gateway"))
            {
                notes.Add("The gateway answered while upstream and Internet did not: an upstream path or target failure is possible (not proof of a provider outage).");
            }
            else if (set.SetEquals(["Upstream"]))
            {
                notes.Add("Only the upstream hop stopped answering while the Internet answered: the hop may not answer or filter pings; forwarding may be fine.");
            }
            else if (set.SetEquals(["Internet"]))
            {
                notes.Add("Only the Internet target failed: the target or the path beyond the upstream hop is possible (one target is not an Internet outage).");
            }
            else if (set.SetEquals(["Gateway"]))
            {
                notes.Add("Only the gateway failed while further probes answered: the gateway may have dropped or deprioritised pings.");
            }

            var recoveries = events.Where(e => e.Kind == ChartEventKind.Recovery).ToArray();
            if (recoveries.Length > 0 && recoveries.All(r => r.Count == 1))
            {
                notes.Add("Transient: one failed attempt.");
            }
        }

        if (events.Any(e => e.Kind is ChartEventKind.ConfigChange or ChartEventKind.WifiChange))
        {
            notes.Add("A configuration or Wi-Fi change was observed close to it (correlated, not necessarily the cause).");
        }

        return notes.Count == 0 ? "Cause unknown from the available evidence." : string.Join(" ", notes);
    }
}

/// <summary>
/// m3.1 — readable automatic scale: a robust ceiling from the visible columns' maxima (95th percentile with headroom),
/// so one rare spike does not flatten the normal variation; sustained high values (more than 5 % of the columns above)
/// make the scale follow them. Clipped columns are flagged by the chart; data are never altered.
/// </summary>
public static class ChartScalePolicy
{
    public static double RobustCeiling(IReadOnlyList<double> columnMaxima, double minimum = 5)
    {
        ArgumentNullException.ThrowIfNull(columnMaxima);
        if (columnMaxima.Count == 0)
        {
            return minimum;
        }

        var sorted = columnMaxima.Order().ToArray();
        var p95 = sorted[(int)Math.Clamp(Math.Ceiling(0.95 * sorted.Length) - 1, 0, sorted.Length - 1)];
        return Math.Max(minimum, p95 * 1.25);
    }

}

/// <summary>
/// m3.1 hysteresis of the automatic scale: it grows at once (a new high is never clipped for long) and shrinks only after
/// the lower ceiling has held for <see cref="Hold"/> — no jump at every sample. Values are expected "nice" ceilings.
/// </summary>
public sealed class ScaleSmoother
{
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(3);
    private double _current;
    private TimeSpan? _lowerSince;

    public double Current => _current;

    public void Reset()
    {
        _current = 0;
        _lowerSince = null;
    }

    public double Next(double ceiling, TimeSpan now)
    {
        if (_current <= 0 || ceiling >= _current)
        {
            _current = ceiling;
            _lowerSince = null;
        }
        else if (_lowerSince is not { } since)
        {
            _lowerSince = now;
        }
        else if (now - since >= Hold)
        {
            _current = ceiling;
            _lowerSince = null;
        }

        return _current;
    }
}
