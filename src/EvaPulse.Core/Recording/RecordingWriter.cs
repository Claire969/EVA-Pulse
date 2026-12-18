using System.Collections.Concurrent;

namespace EvaPulse.Core.Recording;

/// <summary>Storage operations behind the writer (the SQLite sink, or a fake in tests). Called on the writer thread only.</summary>
public interface IRecordingSink : IDisposable
{
    /// <summary>Where the data lives (shown to the user), or null.</summary>
    string? Location { get; }

    /// <summary>True when a store already exists (listing never creates one).</summary>
    bool Exists { get; }

    /// <summary>Creates / migrates the store and marks sessions left open by an earlier process as interrupted.</summary>
    void Open();

    /// <summary>Writes one batch in a single transaction (all or nothing).</summary>
    void Write(IReadOnlyList<RecordingItem> batch);

    /// <summary>Removes old sessions beyond the limits; never <paramref name="active"/> or protected ones.</summary>
    void ApplyRetention(RecordingRetention retention, IReadOnlyCollection<Guid> active);

    IReadOnlyList<RecordingSessionInfo> ListSessions();

    // m5: explicit metadata actions (writer thread, one transaction each)
    RecordingActionResult Rename(Guid sessionId, string name);

    RecordingActionResult SetProtected(Guid sessionId, bool isProtected);

    RecordingActionResult Delete(Guid sessionId);

    RecordingActionResult Import(PortableSession session, string? sourceApp, DateTimeOffset importedUtc);
}

/// <summary>A storage failure. <see cref="Fatal"/>: recording cannot continue (unreadable / newer schema, no permission).</summary>
public sealed class RecordingStorageException : Exception
{
    public RecordingStorageException(string message, bool fatal, Exception? inner = null) : base(message, inner) => Fatal = fatal;

    public RecordingStorageException()
    {
    }

    public RecordingStorageException(string message) : base(message)
    {
    }

    public RecordingStorageException(string message, Exception innerException) : base(message, innerException)
    {
    }

    public bool Fatal { get; }
}

/// <summary>
/// 6.5-m4 — the shared recording writer: one per application, one background thread, one bounded queue.
/// <list type="bullet">
/// <item>Callers (UI thread, every module) only enqueue: never a disk access, never a wait. Data items are bounded
/// (<see cref="Capacity"/>); when full they are refused, counted per session and written later as an honest gap with
/// its time range. Session start / end are never refused.</item>
/// <item>The sink is created lazily by the first <see cref="Begin"/>: no database exists until the user records.</item>
/// <item>Batches of up to <see cref="BatchSize"/> items are written in one transaction, FIFO (a session's end always follows
/// its data). A transient failure is retried once, then the batch is counted as lost (Degraded); a fatal failure
/// disables recording (Failed) — monitoring is never affected.</item>
/// <item><see cref="ShutdownAsync"/> finalizes open sessions and stops within its timeout; whatever is not written stays
/// "Recording" in storage and is marked Interrupted at the next start.</item>
/// </list>
/// </summary>
public sealed class RecordingWriter : IRecordingStore, IRecordingMaintenance, IDisposable
{
    public const int DefaultCapacity = 20_000;
    public const int BatchSize = 500;

    private readonly Func<IRecordingSink> _createSink;
    private readonly RecordingRetention _retention;
    private readonly TimeProvider _time;
    private readonly ConcurrentQueue<RecordingItem> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly ConcurrentDictionary<Guid, Drops> _active = new();
    private readonly object _gate = new();
    private IRecordingSink? _sink;
    private Task? _loop;
    private int _pendingData;
    private long _written;
    private long _lost;
    private volatile bool _closing;
    private volatile bool _stopped;
    private RecordingStoreHealth _health = RecordingStoreHealth.Idle;
    private string _message = "Not recording yet: no data file is created until Record.";
    private string? _location;

    public RecordingWriter(Func<IRecordingSink> createSink, RecordingRetention? retention = null, TimeProvider? time = null, int capacity = DefaultCapacity,
        string? location = null)
    {
        ArgumentNullException.ThrowIfNull(createSink);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _createSink = createSink;
        _retention = retention ?? new RecordingRetention();
        _time = time ?? TimeProvider.System;
        Capacity = capacity;
        _location = location;
    }

    public int Capacity { get; }

    public RecordingStoreStatus Status
    {
        get
        {
            lock (_gate)
            {
                return new RecordingStoreStatus(_health, _message, Interlocked.Read(ref _written), Interlocked.Read(ref _lost), Volatile.Read(ref _pendingData), _location);
            }
        }
    }

    /// <summary>Sessions currently open in this process.</summary>
    public IReadOnlyCollection<Guid> ActiveSessions => _active.Keys.ToArray();

    public bool Begin(RecordingSessionInfo session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (_closing || Health == RecordingStoreHealth.Failed || !_active.TryAdd(session.Id, new Drops()))
        {
            return false;
        }

        _queue.Enqueue(new RecordingBegin(session));
        EnsureLoop();
        Wake();
        return true;
    }

    public bool Enqueue(RecordingItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is RecordingBegin or RecordingEnd || !_active.TryGetValue(item.SessionId, out var drops) || _stopped)
        {
            return false;
        }

        if (Interlocked.Increment(ref _pendingData) > Capacity)
        {
            Interlocked.Decrement(ref _pendingData);
            drops.Add(TimeOf(item) ?? _time.GetUtcNow());
            Interlocked.Increment(ref _lost);
            SetHealth(RecordingStoreHealth.Degraded, "Recording is falling behind: some items were not recorded (gap recorded with its time range).");
            return false;
        }

        _queue.Enqueue(item);
        Wake();
        return true;
    }

    public void End(Guid sessionId, DateTimeOffset endUtc, string reason)
    {
        if (_stopped || !_active.ContainsKey(sessionId))
        {
            return;
        }

        _queue.Enqueue(new RecordingEnd(sessionId, endUtc, reason));
        Wake();
    }

    public Task<IReadOnlyList<RecordingSessionInfo>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        var marker = new Marker(Marker.Kinds.List);
        if (_stopped)
        {
            return Task.FromResult<IReadOnlyList<RecordingSessionInfo>>([]);
        }

        _queue.Enqueue(marker);
        EnsureLoop();
        Wake();
        return marker.Sessions.Task.WaitAsync(cancellationToken);
    }

    // ----- m5: explicit metadata actions, queued in order with the recording writes --------------------------------------

    public Task<RecordingActionResult> RenameAsync(Guid sessionId, string name) =>
        string.IsNullOrWhiteSpace(name) || name.Length > 200
            ? Task.FromResult(RecordingActionResult.Refused("A name of 1 to 200 characters is required."))
            : RunAsync(sink => sink.Rename(sessionId, name.Trim()), createsStore: false);

    public Task<RecordingActionResult> SetProtectedAsync(Guid sessionId, bool isProtected) =>
        RunAsync(sink => sink.SetProtected(sessionId, isProtected), createsStore: false);

    public Task<RecordingActionResult> DeleteAsync(Guid sessionId) =>
        _active.ContainsKey(sessionId)
            ? Task.FromResult(RecordingActionResult.Refused("This session is still recording: stop it first."))
            : RunAsync(sink => sink.Delete(sessionId), createsStore: false);

    public Task<RecordingActionResult> ImportAsync(PortableSession session, string? sourceApp)
    {
        ArgumentNullException.ThrowIfNull(session);
        return RunAsync(sink => sink.Import(session, sourceApp, _time.GetUtcNow()), createsStore: true); // explicit: may create the store
    }

    private Task<RecordingActionResult> RunAsync(Func<IRecordingSink, RecordingActionResult> operation, bool createsStore)
    {
        if (_closing || _stopped)
        {
            return Task.FromResult(RecordingActionResult.Refused("EVA Pulse is closing."));
        }

        var marker = new Marker(Marker.Kinds.Operation) { Operation = operation, CreatesStore = createsStore };
        _queue.Enqueue(marker);
        EnsureLoop();
        Wake();
        return marker.Result.Task;
    }

    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        if (_loop is null || _stopped)
        {
            return true;
        }

        var marker = new Marker(Marker.Kinds.Flush);
        _queue.Enqueue(marker);
        Wake();
        try
        {
            await marker.Done.Task.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public async Task ShutdownAsync(TimeSpan timeout)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        var now = _time.GetUtcNow();
        foreach (var session in _active.Keys)
        {
            End(session, now, "application closed");
        }

        var started = _time.GetTimestamp();
        if (_loop is not null)
        {
            await FlushAsync(timeout).ConfigureAwait(false);
        }

        _stopped = true;
        Wake();
        if (_loop is { } loop)
        {
            var left = timeout - _time.GetElapsedTime(started);
            try
            {
                await loop.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.FromMilliseconds(1)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // bounded: what is not written stays "Recording" and is marked Interrupted at the next start
            }
        }
    }

    public void Dispose()
    {
        _stopped = true;
        _closing = true;
        Wake();
        if (_loop is null)
        {
            _signal.Dispose();
        }
    }

    private RecordingStoreHealth Health
    {
        get
        {
            lock (_gate)
            {
                return _health;
            }
        }
    }

    private void SetHealth(RecordingStoreHealth health, string message)
    {
        lock (_gate)
        {
            if (_health == RecordingStoreHealth.Failed && health != RecordingStoreHealth.Failed)
            {
                return; // failed stays failed for this run
            }

            _health = health;
            _message = message;
        }
    }

    private void EnsureLoop()
    {
        lock (_gate)
        {
            _loop ??= Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
    }

    private void Run()
    {
        while (true)
        {
            _signal.Wait(TimeSpan.FromMilliseconds(250));
            DrainOnce();
            if (_stopped && _queue.IsEmpty)
            {
                break;
            }
        }

        try
        {
            _sink?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // closing the file must never throw out of the writer
        }

        _signal.Dispose();
    }

    private void DrainOnce()
    {
        var batch = new List<RecordingItem>(BatchSize);
        var markers = new List<Marker>();
        var retention = false;
        var stop = false;
        while (!stop && batch.Count < BatchSize && _queue.TryDequeue(out var item))
        {
            switch (item)
            {
                case Marker marker:
                    markers.Add(marker);
                    stop = true; // a marker is answered after everything queued before it is written
                    break;
                case RecordingBegin or RecordingEnd:
                    if (item is RecordingEnd end)
                    {
                        AddGap(batch, end.SessionId, "writer overload");
                    }

                    batch.Add(item);
                    retention = true;
                    break;
                default:
                    Interlocked.Decrement(ref _pendingData);
                    batch.Add(item);
                    break;
            }
        }

        if (!stop)
        {
            foreach (var session in _active.Keys)
            {
                AddGap(batch, session, "writer overload"); // pending refusals become a gap as soon as there is room
            }
        }

        WriteBatch(batch, retention);
        foreach (var marker in markers)
        {
            marker.Complete(this);
        }
    }

    private void AddGap(List<RecordingItem> batch, Guid session, string reason)
    {
        if (_active.TryGetValue(session, out var drops) && drops.Take() is { } gap)
        {
            batch.Add(new RecordingGap(session, gap.From, gap.To, gap.Count, reason));
        }
    }

    private void WriteBatch(List<RecordingItem> batch, bool retention)
    {
        if (batch.Count == 0)
        {
            return;
        }

        if (!EnsureSink())
        {
            Lose(batch);
            return;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                _sink!.Write(batch);
                Interlocked.Add(ref _written, batch.Count(i => i is RecordedMeasurement or RecordedEvent or RecordedOutage));
                if (Health == RecordingStoreHealth.Degraded && Volatile.Read(ref _pendingData) == 0 && _active.Values.All(d => d.Count == 0))
                {
                    lock (_gate)
                    {
                        _message = "Recording (earlier gaps are recorded with their time range).";
                    }
                }
                else if (Health == RecordingStoreHealth.Idle)
                {
                    SetHealth(RecordingStoreHealth.Ready, "Recording storage ready.");
                }

                break;
            }
            catch (RecordingStorageException ex) when (!ex.Fatal && attempt == 0)
            {
                Thread.Sleep(200); // one bounded retry (e.g. the file is briefly locked)
            }
            catch (RecordingStorageException ex)
            {
                Lose(batch);
                SetHealth(ex.Fatal ? RecordingStoreHealth.Failed : RecordingStoreHealth.Degraded,
                    ex.Fatal ? $"Recording disabled: {ex.Message} Monitoring continues." : $"Some items were not recorded: {ex.Message}");
                return;
            }
        }

        foreach (var end in batch.OfType<RecordingEnd>())
        {
            _active.TryRemove(end.SessionId, out _);
        }

        if (retention)
        {
            try
            {
                _sink!.ApplyRetention(_retention, _active.Keys.ToArray());
            }
            catch (RecordingStorageException ex)
            {
                SetHealth(RecordingStoreHealth.Degraded, $"Retention could not run: {ex.Message}");
            }
        }
    }

    private bool EnsureSink()
    {
        if (_sink is not null)
        {
            return true;
        }

        if (Health == RecordingStoreHealth.Failed)
        {
            return false;
        }

        IRecordingSink? sink = null;
        try
        {
            sink = _createSink();
            sink.Open();
            _sink = sink;
            lock (_gate)
            {
                _location = sink.Location ?? _location;
            }

            SetHealth(RecordingStoreHealth.Ready, "Recording storage ready.");
            return true;
        }
        catch (Exception ex) when (ex is RecordingStorageException or IOException or UnauthorizedAccessException)
        {
            sink?.Dispose();
            SetHealth(RecordingStoreHealth.Failed, $"Recording disabled: {ex.Message} Monitoring continues.");
            return false;
        }
    }

    private bool SinkExists()
    {
        try
        {
            using var probe = _createSink();
            return probe.Exists;
        }
        catch (Exception ex) when (ex is RecordingStorageException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void Wake()
    {
        try
        {
            _signal.Release();
        }
        catch (ObjectDisposedException)
        {
            // the writer already stopped
        }
    }

    private void Lose(List<RecordingItem> batch)
    {
        var lost = batch.Count(i => i is RecordedMeasurement or RecordedEvent or RecordedOutage or RecordingGap);
        Interlocked.Add(ref _lost, lost);
        foreach (var end in batch.OfType<RecordingEnd>())
        {
            _active.TryRemove(end.SessionId, out _);
        }

        if (Health == RecordingStoreHealth.Failed)
        {
            foreach (var session in batch.OfType<RecordingBegin>())
            {
                _active.TryRemove(session.SessionId, out _);
            }
        }
    }

    private static DateTimeOffset? TimeOf(RecordingItem item) => item switch
    {
        RecordedMeasurement m => m.SentUtc,
        RecordedEvent e => e.AtUtc,
        RecordedOutage o => o.EndUtc ?? o.StartUtc,
        _ => null,
    };

    private sealed class Drops
    {
        private readonly object _gate = new();
        private long _count;
        private DateTimeOffset _from;
        private DateTimeOffset _to;

        public long Count
        {
            get
            {
                lock (_gate)
                {
                    return _count;
                }
            }
        }

        public void Add(DateTimeOffset at)
        {
            lock (_gate)
            {
                _from = _count == 0 || at < _from ? at : _from;
                _to = _count == 0 || at > _to ? at : _to;
                _count++;
            }
        }

        public (DateTimeOffset From, DateTimeOffset To, long Count)? Take()
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    return null;
                }

                var gap = (_from, _to, _count);
                _count = 0;
                return gap;
            }
        }
    }

    private sealed record Marker(Marker.Kinds Kind) : RecordingItem(Guid.Empty)
    {
        public enum Kinds
        {
            Flush,
            List,
            Operation,
        }

        public Func<IRecordingSink, RecordingActionResult>? Operation { get; init; }

        public bool CreatesStore { get; init; }

        public TaskCompletionSource<RecordingActionResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<IReadOnlyList<RecordingSessionInfo>> Sessions { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(RecordingWriter writer)
        {
            if (Kind == Kinds.List)
            {
                try
                {
                    // listing never creates a store: nothing exists until the first Record
                    var exists = writer._sink is not null || writer.SinkExists();
                    Sessions.TrySetResult(exists && writer.EnsureSink() ? writer._sink!.ListSessions() : []);
                }
                catch (RecordingStorageException ex)
                {
                    Sessions.TrySetException(ex);
                }
            }

            if (Kind == Kinds.Operation && Operation is { } operation)
            {
                try
                {
                    var exists = writer._sink is not null || writer.SinkExists();
                    Result.TrySetResult(!exists && !CreatesStore
                        ? RecordingActionResult.Refused("There are no recordings yet.")
                        : writer.EnsureSink() ? operation(writer._sink!) : RecordingActionResult.Refused(writer.Status.Message));
                }
                catch (RecordingStorageException ex)
                {
                    Result.TrySetResult(RecordingActionResult.Refused(ex.Message));
                }
            }

            Done.TrySetResult();
        }
    }
}
