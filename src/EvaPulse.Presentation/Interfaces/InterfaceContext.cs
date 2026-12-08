using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Ipv4;
using EvaPulse.Core.Models;

namespace EvaPulse.Presentation.Interfaces;

/// <summary>
/// One passive read of the machine's interfaces (operating-system lists only: nothing is sent on the network).
/// </summary>
/// <param name="Generation">Increases with every published read (0: nothing read yet).</param>
/// <param name="ReadAt">Monotonic time of the read.</param>
/// <param name="Adapters">Interfaces offered by default (physical / usable adapters).</param>
/// <param name="AllInterfaces">Every interface (advanced view); null when no selection asked for it during this read.</param>
public sealed record InterfaceSnapshot(long Generation, TimeSpan ReadAt, IReadOnlyList<NetworkAdapterInfo> Adapters, IReadOnlyList<NetworkAdapterInfo>? AllInterfaces)
{
    /// <summary>Nothing read yet.</summary>
    public static InterfaceSnapshot Empty { get; } = new(0, TimeSpan.Zero, [], null);

    /// <summary>The interface with this id in this read (default list first, then the full list), or null.</summary>
    /// <param name="adapterId">Interface id (case-insensitive), or null.</param>
    public NetworkAdapterInfo? Find(string? adapterId) =>
        adapterId is null ? null
        : Adapters.FirstOrDefault(a => Same(a.Id, adapterId)) ?? AllInterfaces?.FirstOrDefault(a => Same(a.Id, adapterId));

    internal static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 6.5-r2 — shared, passive interface context of the modules. One background read of the adapter lists at a bounded
/// rate (default every 5 s, sooner after <see cref="Invalidate"/>) is shared by every module instance, instead of one
/// read per instance. It only reads operating-system lists: no probe, no packet, no change to any interface.
/// </summary>
/// <remarks>
/// <para>
/// There is no global selection: each module instance owns an <see cref="InterfaceSelection"/> with its own selected
/// adapter, created by <see cref="CreateSelection"/> and released by its <c>Dispose</c>. Selecting an adapter in one
/// instance never changes another instance or the Classic monitoring selection.
/// </para>
/// <para>
/// Threading: <see cref="Tick"/>, <see cref="ReadNow"/>, <see cref="Invalidate"/> and selection changes are called on
/// the UI thread (the application tick). Only the list read itself runs in the background; its result is published by
/// the next <see cref="Tick"/>, so every snapshot a module sees is complete and immutable.
/// </para>
/// </remarks>
public sealed class InterfaceContext
{
    /// <summary>Default rate of the background read (the previous per-instance IP Configuration rate).</summary>
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(5);

    /// <summary>r5.1: a manual Refresh within this time of the last read reuses it (repeated clicks are coalesced).</summary>
    public static readonly TimeSpan ManualRefreshFloor = TimeSpan.FromMilliseconds(500);

    private readonly Func<IReadOnlyList<NetworkAdapterInfo>> _adapters;
    private readonly Func<IReadOnlyList<NetworkAdapterInfo>>? _allInterfaces;
    private readonly IMonotonicClock _clock;
    private readonly List<InterfaceSelection> _selections = [];
    private InterfaceSnapshot _current = InterfaceSnapshot.Empty;
    private RawRead? _pending;
    private TimeSpan? _lastStart;
    private int _busy;
    private int _invalidated;
    private long _generation;

    private sealed record RawRead(IReadOnlyList<NetworkAdapterInfo> Adapters, IReadOnlyList<NetworkAdapterInfo>? All, TimeSpan At);

    /// <param name="adapters">Default interface list (operating-system read).</param>
    /// <param name="allInterfaces">Full interface list (advanced view), or null when the platform has none.</param>
    /// <param name="clock">Monotonic clock (rate of the background read).</param>
    /// <param name="refreshInterval">Rate of the background read; default <see cref="DefaultRefreshInterval"/>.</param>
    /// <param name="notifier">
    /// r5.1: Windows interface / address change notifications. Every notification makes the next tick read again, for every
    /// module (before, only IP instances listened, so a Pulsator or another module waited for the interval).
    /// </param>
    public InterfaceContext(
        Func<IReadOnlyList<NetworkAdapterInfo>> adapters,
        Func<IReadOnlyList<NetworkAdapterInfo>>? allInterfaces,
        IMonotonicClock clock,
        TimeSpan? refreshInterval = null,
        INetworkChangeNotifier? notifier = null)
    {
        if (notifier is not null)
        {
            notifier.Changed += (_, _) => Invalidate();
        }

        _adapters = adapters ?? throw new ArgumentNullException(nameof(adapters));
        _allInterfaces = allInterfaces;
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        RefreshInterval = refreshInterval is { } interval && interval > TimeSpan.Zero ? interval : DefaultRefreshInterval;
    }

    /// <summary>Rate of the background read.</summary>
    public TimeSpan RefreshInterval { get; }

    /// <summary>Latest published read (immutable).</summary>
    public InterfaceSnapshot Current => _current;

    /// <summary>Open selections (one per module instance that uses the context).</summary>
    public int SelectionCount => _selections.Count;

    /// <summary>Background reads started so far (diagnostics and tests).</summary>
    public int BackgroundReads { get; private set; }

    /// <summary>True while at least one open selection shows every interface (the full list is read too).</summary>
    public bool WantsAllInterfaces => _selections.Any(s => s.IncludeAllInterfaces);

    /// <summary>A new selection for one module instance (explicit, independent of every other selection).</summary>
    /// <param name="adapterId">Initially selected interface, or null.</param>
    public InterfaceSelection CreateSelection(string? adapterId)
    {
        var selection = new InterfaceSelection(this, adapterId);
        _selections.Add(selection);
        return selection;
    }

    internal void Remove(InterfaceSelection selection) => _selections.Remove(selection);

    /// <summary>A Windows change notification: the next <see cref="Tick"/> reads again without waiting for the interval.</summary>
    public void Invalidate() => Interlocked.Exchange(ref _invalidated, 1);

    /// <summary>
    /// r5.1 (UX-01): manual Refresh of an adapter selector — a synchronous passive read, unless the last read is younger
    /// than <see cref="ManualRefreshFloor"/> and already has the lists needed (then it is reused). Never a probe.
    /// </summary>
    /// <param name="includeAll">Also read every interface.</param>
    public InterfaceSnapshot Refresh(bool includeAll)
    {
        var current = _current;
        if (current.Generation > 0 && _clock.Elapsed - current.ReadAt < ManualRefreshFloor && (!includeAll || current.AllInterfaces is not null))
        {
            return current;
        }

        ManualRefreshes++;
        return ReadNow(includeAll);
    }

    /// <summary>Manual refreshes that actually read (diagnostics and tests).</summary>
    public int ManualRefreshes { get; private set; }

    /// <summary>
    /// Synchronous passive read (module opening, a change of list view): published at once and returned. The full
    /// list is read too when <paramref name="includeAll"/> or another open selection needs it.
    /// </summary>
    /// <param name="includeAll">Also read every interface.</param>
    public InterfaceSnapshot ReadNow(bool includeAll)
    {
        var adapters = _adapters();
        var all = includeAll || WantsAllInterfaces ? _allInterfaces?.Invoke() ?? adapters : null;
        return Publish(new RawRead(adapters, all, _clock.Elapsed));
    }

    /// <summary>
    /// Application tick: publishes a completed background read, then starts the next one when due (never two at once).
    /// Idempotent within one tick: several module instances may call it; only the first one can start a read.
    /// </summary>
    public void Tick()
    {
        var now = _clock.Elapsed;
        if (Interlocked.Exchange(ref _invalidated, 0) == 1)
        {
            _lastStart = null;
        }

        if (Interlocked.Exchange(ref _pending, null) is { } read)
        {
            Publish(read);
        }

        if ((_lastStart is not { } last || now - last >= RefreshInterval) && Interlocked.CompareExchange(ref _busy, 1, 0) == 0)
        {
            _lastStart = now;
            BackgroundReads++;
            var all = WantsAllInterfaces;
            var adaptersRead = _adapters;
            var allRead = _allInterfaces;
            _ = Task.Run(() =>
            {
                try
                {
                    var adapters = adaptersRead();
                    _pending = new RawRead(adapters, all ? allRead?.Invoke() ?? adapters : null, now);
                }
                finally
                {
                    Volatile.Write(ref _busy, 0);
                }
            });
        }
    }

    private InterfaceSnapshot Publish(RawRead read)
    {
        _current = new InterfaceSnapshot(++_generation, read.At, read.Adapters, read.All);
        return _current;
    }
}

/// <summary>
/// 6.5-r2 — the interface selection of one module instance. Holds that instance's selected adapter (explicit, never
/// shared) and tells the instance when a newer read of the shared <see cref="InterfaceContext"/> is available.
/// Dispose it when the instance closes: the context stops counting it (and its full-list need).
/// </summary>
public sealed class InterfaceSelection : IDisposable
{
    private long _seen;
    private NetworkAdapterInfo? _lastKnown;
    private bool _disposed;

    internal InterfaceSelection(InterfaceContext context, string? adapterId)
    {
        Context = context;
        AdapterId = adapterId;
        _lastKnown = context.Current.Find(adapterId);
    }

    /// <summary>Shared context this selection reads from.</summary>
    public InterfaceContext Context { get; }

    /// <summary>Selected interface of this module instance (null: none chosen).</summary>
    public string? AdapterId { get; private set; }

    /// <summary>This instance shows every interface (advanced view): the context reads the full list too.</summary>
    public bool IncludeAllInterfaces { get; set; }

    /// <summary>The selected interface in the latest read, else as last seen (kept, never replaced silently); null when none.</summary>
    public NetworkAdapterInfo? Adapter => Context.Current.Find(AdapterId) is { } fresh ? _lastKnown = fresh : _lastKnown;

    /// <summary>The selected interface is in the latest read.</summary>
    public bool IsPresent => Context.Current.Find(AdapterId) is not null;

    public bool IsDisposed => _disposed;

    /// <summary>Selects another interface for this instance only.</summary>
    /// <param name="adapterId">Interface id, or null.</param>
    public void Select(string? adapterId)
    {
        if (InterfaceSnapshot.Same(adapterId, AdapterId) && adapterId is not null)
        {
            return;
        }

        AdapterId = adapterId;
        _lastKnown = Context.Current.Find(adapterId);
    }

    /// <summary>The list this instance offers from a read (full list in the advanced view when it was read).</summary>
    /// <param name="snapshot">A read.</param>
    /// <returns>Null when the advanced view is on but this read did not include the full list (keep the current list).</returns>
    public IReadOnlyList<NetworkAdapterInfo>? ChoicesOf(InterfaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return IncludeAllInterfaces ? snapshot.AllInterfaces : snapshot.Adapters;
    }

    /// <summary>r5.1 (UX-01): the selector's Refresh — bounded passive read; the selection never changes because of it.</summary>
    public IReadOnlyList<NetworkAdapterInfo> Refresh()
    {
        ThrowIfDisposed();
        var snapshot = Context.Refresh(IncludeAllInterfaces);
        _seen = snapshot.Generation;
        return ChoicesOf(snapshot) ?? snapshot.Adapters;
    }

    /// <summary>Synchronous passive read (opening, list view change); returns the list this instance offers.</summary>
    public IReadOnlyList<NetworkAdapterInfo> ReadNow()
    {
        ThrowIfDisposed();
        var snapshot = Context.ReadNow(IncludeAllInterfaces);
        _seen = snapshot.Generation;
        return ChoicesOf(snapshot) ?? snapshot.Adapters;
    }

    /// <summary>
    /// Tick: lets the context read when due, then returns the list this instance offers when a read newer than the last
    /// one it saw is available; otherwise null (nothing to update).
    /// </summary>
    public IReadOnlyList<NetworkAdapterInfo>? Poll()
    {
        if (_disposed)
        {
            return null;
        }

        Context.Tick();
        var snapshot = Context.Current;
        if (snapshot.Generation <= _seen)
        {
            return null;
        }

        if (ChoicesOf(snapshot) is not { } choices)
        {
            return null; // advanced view, but this read has no full list: wait for the next one
        }

        _seen = snapshot.Generation;
        return choices;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Context.Remove(this);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
