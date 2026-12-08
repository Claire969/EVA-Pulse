using System.Globalization;
using System.Net;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;
using EvaPulse.Core.Monitoring;

namespace EvaPulse.Presentation.IpConfig;

/// <summary>
/// When an IP Configuration instance reads its interface. Driven by the UI tick (monotonic time), pure and tested:
/// <list type="bullet">
/// <item>a Windows change notification schedules a read after a short coalescing delay (several notifications → one read);</item>
/// <item>after a change or while waiting for an address, reads every <see cref="FastInterval"/> for <see cref="FastWindow"/>;</item>
/// <item>otherwise every <see cref="StableInterval"/> (fallback when a notification is missed);</item>
/// <item>never two reads at once; a result started before <see cref="Rebind"/> is dropped (no stale result after an adapter switch).</item>
/// </list>
/// </summary>
public sealed class RefreshScheduler
{
    public static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(150);
    public static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(300);
    public static readonly TimeSpan StableInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan FastWindow = TimeSpan.FromSeconds(20);

    private TimeSpan? _due;
    private TimeSpan? _lastStart;
    private TimeSpan _fastUntil;
    private TimeSpan? _burstStart;

    /// <summary>Incremented by <see cref="Rebind"/>; results of older generations are discarded.</summary>
    public long Generation { get; private set; }

    public bool IsBusy { get; private set; }

    /// <summary>When the last change notification arrived (for the latency measurement), or null.</summary>
    public TimeSpan? LastNotification { get; private set; }

    /// <summary>A Windows notification arrived.</summary>
    /// <param name="now">Monotonic time.</param>
    public void Notify(TimeSpan now)
    {
        LastNotification = now;
        _burstStart ??= now; // a coalesced burst is measured from its first notification (conservative)
        var due = now + CoalesceDelay;
        _due = _due is { } existing && existing < due ? existing : due;
        _fastUntil = Max(_fastUntil, now + FastWindow);
    }

    /// <summary>Keeps reading fast (link just came up, waiting for a lease, an operation is pending).</summary>
    /// <param name="now">Monotonic time.</param>
    public void KeepFast(TimeSpan now) => _fastUntil = Max(_fastUntil, now + FastWindow);

    /// <summary>The instance targets another interface: read now, ignore results in flight.</summary>
    /// <param name="now">Monotonic time.</param>
    public void Rebind(TimeSpan now)
    {
        Generation++;
        _due = now;
        _fastUntil = now + FastWindow;
        LastNotification = null;
        _burstStart = null;
    }

    /// <summary>
    /// The notification the next read answers (first of a coalesced burst), returned once and then forgotten, so a later
    /// poll never reports the age of an old event as a latency. Call when a read starts.
    /// </summary>
    public TimeSpan? ConsumeNotification()
    {
        var start = _burstStart;
        _burstStart = null;
        return start;
    }

    /// <summary>True when a read must start now; the caller then reads and calls <see cref="Complete"/>.</summary>
    /// <param name="now">Monotonic time.</param>
    /// <param name="generation">Generation to pass back to <see cref="Complete"/>.</param>
    public bool TryStart(TimeSpan now, out long generation)
    {
        generation = Generation;
        if (IsBusy)
        {
            return false;
        }

        var interval = now < _fastUntil ? FastInterval : StableInterval;
        var periodic = _lastStart is { } last ? last + interval : now;
        var due = _due is { } d && d < periodic ? d : periodic;
        if (now < due)
        {
            return false;
        }

        IsBusy = true;
        _lastStart = now;
        _due = null;
        return true;
    }

    /// <summary>A read finished. Returns false when its result must be discarded (started before a rebind).</summary>
    /// <param name="generation">Generation given by <see cref="TryStart"/>.</param>
    public bool Complete(long generation)
    {
        IsBusy = false;
        return generation == Generation;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}

/// <summary>Phase 6.2.2-a5: state of an instance's own monitoring (reusable by future compatible widgets).</summary>
public enum MonitoringRunState
{
    /// <summary>Not started (grey).</summary>
    Stopped,

    /// <summary>Started, waiting for a usable address / the first answer (amber).</summary>
    Waiting,

    /// <summary>Requests are being sent (green).</summary>
    Running,

    /// <summary>Cannot send: service missing, invalid target, ICMP failure (red).</summary>
    Error,
}

/// <summary>Colour of an instance's connection dot.</summary>
public enum PingDot
{
    /// <summary>Play not pressed.</summary>
    Stopped,

    /// <summary>Started, no result yet.</summary>
    Collecting,

    Reachable,

    /// <summary>Some loss or high latency recently.</summary>
    Degraded,

    /// <summary>The last three attempts failed.</summary>
    Unreachable,
}

/// <summary>Recent ping results of one instance and the resulting dot. Pure.</summary>
public sealed class PingTracker
{
    public const int Window = 10;
    public static readonly TimeSpan SlowRoundTrip = TimeSpan.FromMilliseconds(150);

    private readonly Queue<TimeSpan?> _samples = new();

    public bool IsRunning { get; private set; }

    public TimeSpan? LastRoundTrip { get; private set; }

    public int Sent { get; private set; }

    public int Lost { get; private set; }

    public void Start()
    {
        IsRunning = true;
        Reset();
    }

    public void Stop() => IsRunning = false;

    /// <summary>Forgets the samples (intentional reconfiguration, interface change): not counted as loss.</summary>
    public void Reset()
    {
        _samples.Clear();
        LastRoundTrip = null;
        Sent = Lost = 0;
    }

    /// <summary>Adds one result: a round-trip time, or null when no reply came back.</summary>
    /// <param name="roundTrip">Round trip, or null.</param>
    public void Add(TimeSpan? roundTrip)
    {
        _samples.Enqueue(roundTrip);
        while (_samples.Count > Window)
        {
            _samples.Dequeue();
        }

        Sent++;
        if (roundTrip is null)
        {
            Lost++;
        }

        LastRoundTrip = roundTrip ?? LastRoundTrip;
    }

    public PingDot Dot
    {
        get
        {
            if (!IsRunning)
            {
                return PingDot.Stopped;
            }

            if (_samples.Count == 0)
            {
                return PingDot.Collecting;
            }

            var recent = _samples.Reverse().Take(3).ToList();
            if (recent.Count == 3 && recent.All(s => s is null))
            {
                return PingDot.Unreachable;
            }

            if (_samples.Last() is null && _samples.Count < 3)
            {
                return PingDot.Unreachable;
            }

            return _samples.Any(s => s is null) || _samples.Last() > SlowRoundTrip ? PingDot.Degraded : PingDot.Reachable;
        }
    }
}

/// <summary>
/// Prevents two writes on the same interface at once (two windows, a double click, a renew during an apply).
/// Thread-safe; shared by every instance.
/// </summary>
public sealed class AdapterOperationGate
{
    private readonly HashSet<string> _busy = new(StringComparer.OrdinalIgnoreCase);

    public bool TryEnter(string adapterId)
    {
        lock (_busy)
        {
            return _busy.Add(adapterId);
        }
    }

    public void Exit(string adapterId)
    {
        lock (_busy)
        {
            _busy.Remove(adapterId);
        }
    }

    public bool IsBusy(string adapterId)
    {
        lock (_busy)
        {
            return _busy.Contains(adapterId);
        }
    }
}

/// <summary>Outcome of a DNS cache flush, shared by every instance (the cache is machine-wide).</summary>
/// <param name="Succeeded">Windows reported success.</param>
/// <param name="AtUtc">When.</param>
public sealed record DnsFlushReport(bool Succeeded, DateTimeOffset AtUtc)
{
    public string Text => (Succeeded ? "Windows DNS cache flushed (all interfaces) at " : "Windows did not confirm the DNS cache flush at ")
                          + Format.LocalTime(AtUtc);
}

/// <summary>One DNS flush at a time for the whole application; every instance sees the result.</summary>
public sealed class DnsFlushCoordinator
{
    private readonly IDnsCacheFlusher _flusher;
    private readonly TimeProvider _time;
    private Task<DnsFlushReport>? _running;

    public DnsFlushCoordinator(IDnsCacheFlusher flusher, TimeProvider? time = null)
    {
        _flusher = flusher ?? throw new ArgumentNullException(nameof(flusher));
        _time = time ?? TimeProvider.System;
    }

    public DnsFlushReport? Last { get; private set; }

    public bool IsRunning => _running is { IsCompleted: false };

    /// <summary>Raised on the calling context when a flush finishes.</summary>
    public event EventHandler<DnsFlushReport>? Completed;

    /// <summary>Flushes, or joins the flush already running.</summary>
    public Task<DnsFlushReport> FlushAsync()
    {
        if (_running is { IsCompleted: false } running)
        {
            return running;
        }

        _running = RunAsync();
        return _running;
    }

    private async Task<DnsFlushReport> RunAsync()
    {
        bool ok;
        try
        {
            ok = await _flusher.FlushAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ok = false;
        }

        var report = new DnsFlushReport(ok, _time.GetUtcNow());
        Last = report;
        Completed?.Invoke(this, report);
        return report;
    }
}

/// <summary>
/// The pre-write address check: local duplicates, then — only on the interface's own link, from its own address —
/// one ICMP echo bound to that address and one ARP request. Never a scan, never through another interface.
/// </summary>
public sealed class AddressConflictChecker
{
    private readonly IProbe? _icmp;
    private readonly IAddressConflictProbe? _arp;
    private readonly Func<string, IReadOnlyList<IPAddress>> _otherLocalAddresses;

    /// <param name="icmp">ICMP probe (source-bound), or null.</param>
    /// <param name="arp">ARP check, or null.</param>
    /// <param name="otherLocalAddresses">IPv4 addresses of every other interface, given the checked interface's GUID.</param>
    public AddressConflictChecker(IProbe? icmp, IAddressConflictProbe? arp, Func<string, IReadOnlyList<IPAddress>> otherLocalAddresses)
    {
        _icmp = icmp;
        _arp = arp;
        _otherLocalAddresses = otherLocalAddresses ?? throw new ArgumentNullException(nameof(otherLocalAddresses));
    }

    public async Task<ConflictVerdict> CheckAsync(IPAddress candidate, Ipv4Snapshot? current, string adapterId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (ConflictRules.BeforeProbe(candidate, current, _otherLocalAddresses(adapterId)) is { } early)
        {
            return early;
        }

        var source = current!.PrimaryAddress!.Address;
        bool? replied = null;
        if (_icmp is not null)
        {
            try
            {
                var context = MonitoringContext.Create(ProbeKind.Internet, adapterId, current.AdapterName, source, candidate.ToString(), interfaceBindingGuaranteed: true);
                var response = await _icmp.ExecuteAsync(new ProbeRequest(context, 1, TimeSpan.FromSeconds(1)), cancellationToken).ConfigureAwait(true);
                replied = response.Outcome switch
                {
                    ProbeOutcome.Success => true,
                    ProbeOutcome.Timeout or ProbeOutcome.IcmpUnreachable => false,
                    _ => (bool?)null,
                };
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                replied = null;
            }
        }

        AddressCheck? arp = null;
        if (_arp is not null)
        {
            arp = await _arp.CheckAsync(adapterId, candidate, cancellationToken).ConfigureAwait(true);
        }

        return ConflictRules.AfterProbe(candidate, replied, arp);
    }
}

/// <summary>Formatting helpers for the instance view. Pure.</summary>
public static class IpText
{
    public static string Remaining(DateTimeOffset? expires, DateTimeOffset now)
    {
        if (expires is not { } e)
        {
            return Format.None;
        }

        var left = e - now;
        return left <= TimeSpan.Zero ? "expired" : Format.Duration(left);
    }

    public static string Seconds(TimeSpan value) => value.TotalSeconds.ToString(value.TotalSeconds < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " s";

    public static string Milliseconds(TimeSpan value) => value.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " ms";
}
