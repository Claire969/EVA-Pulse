using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.Workspace;

/// <summary>
/// r5.2.1 — Periodic passive Wi-Fi read of one adapter (the Access Point's own source): one read at a time, never on the
/// UI thread. Rebinding to another adapter discards a read still in flight for the previous one, so nothing read from
/// it is ever shown as current.
/// </summary>
public sealed class WifiReadChannel
{
    private readonly Func<string, WifiInfo> _read;
    private long _generation;
    private long _failedGeneration = -1;
    private int _busy;
    private Pending? _pending;

    public WifiReadChannel(Func<string, WifiInfo> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        _read = read;
    }

    /// <summary>Adapter read by this channel (null: none).</summary>
    public string? AdapterId { get; private set; }

    /// <summary>Last read request (monotonic clock).</summary>
    public TimeSpan? LastRequest { get; private set; }

    /// <summary>Last successful read (monotonic clock).</summary>
    public TimeSpan? LastSuccess { get; private set; }

    /// <summary>Last successful read (wall clock).</summary>
    public DateTimeOffset? LastSuccessUtc { get; private set; }

    /// <summary>The last read failed.</summary>
    public bool Error { get; private set; }

    /// <summary>Reads started (tests).</summary>
    public int Reads { get; private set; }

    public bool IsBusy => Volatile.Read(ref _busy) == 1;

    /// <summary>Follows another adapter (or none): previous state and any read in flight are dropped.</summary>
    public void Bind(string? adapterId)
    {
        if (string.Equals(adapterId, AdapterId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        AdapterId = adapterId;
        Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _pending, null);
        LastRequest = null;
        LastSuccess = null;
        LastSuccessUtc = null;
        Error = false;
    }

    /// <summary>Starts a background read when one is due and none is running.</summary>
    public void TryStart(TimeSpan now, TimeSpan interval)
    {
        if (AdapterId is not { } id || (LastRequest is { } last && now - last < interval)
            || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return;
        }

        LastRequest = now;
        Reads++;
        var generation = Interlocked.Read(ref _generation);
        _ = Task.Run(() =>
        {
            try
            {
                Interlocked.Exchange(ref _pending, new Pending(generation, _read(id)));
            }
#pragma warning disable CA1031 // a failed passive read is reported as a failure, never as a sample
            catch (Exception)
#pragma warning restore CA1031
            {
                Interlocked.Exchange(ref _failedGeneration, generation);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        });
    }

    /// <summary>The newest sample for the current adapter, if any (UI thread).</summary>
    public WifiInfo? Take(TimeSpan now, DateTimeOffset utcNow)
    {
        var current = Interlocked.Read(ref _generation);
        if (Interlocked.Exchange(ref _failedGeneration, -1) == current)
        {
            Error = true;
        }

        if (Interlocked.Exchange(ref _pending, null) is not { } pending || pending.Generation != current)
        {
            return null; // nothing new, or read from a previous source: dropped
        }

        Error = pending.Info.Status == WifiStatus.Error;
        if (!Error)
        {
            LastSuccess = now;
            LastSuccessUtc = utcNow;
        }

        return pending.Info;
    }

    /// <summary>Progress toward the next read and its state (the strip at the top of the module).</summary>
    public (double Progress, ReadCycleState State) Cycle(TimeSpan now, TimeSpan interval)
    {
        if (AdapterId is null)
        {
            return (0, ReadCycleState.Idle);
        }

        var sinceRequest = LastRequest is { } request ? now - request : TimeSpan.Zero;
        var staleAfter = TimeSpan.FromTicks(Math.Max(interval.Ticks * 3, TimeSpan.FromSeconds(5).Ticks));
        var state = Error ? ReadCycleState.Error
            : (LastSuccess is { } ok ? now - ok > staleAfter : sinceRequest > staleAfter) ? ReadCycleState.Stale
            : IsBusy && sinceRequest > TimeSpan.FromSeconds(1) ? ReadCycleState.Reading
            : ReadCycleState.Waiting;
        return (sinceRequest / interval, state);
    }

    private sealed record Pending(long Generation, WifiInfo Info);
}
