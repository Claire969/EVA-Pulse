using EvaPulse.Core.Recording;

namespace EvaPulse.Core.Tests;

/// <summary>6.5-m4 — the shared recording writer: lazy, bounded, ordered, honest about losses, bounded shutdown.</summary>
public sealed class RecordingWriterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);

    private sealed class FakeSink : IRecordingSink
    {
        public List<RecordingItem> Written { get; } = [];
        public int Opens { get; private set; }
        public int Retentions { get; private set; }
        public bool Exists { get; set; }
        public Func<IReadOnlyList<RecordingItem>, Exception?> Fail { get; set; } = _ => null;
        public ManualResetEventSlim? Gate { get; set; }
        public Exception? OpenFailure { get; set; }
        public string? Location => "fake";

        public void Open()
        {
            Opens++;
            if (OpenFailure is { } failure)
            {
                throw failure;
            }

            Exists = true;
        }

        public void Write(IReadOnlyList<RecordingItem> batch)
        {
            Gate?.Wait(TimeSpan.FromSeconds(10));
            if (Fail(batch) is { } error)
            {
                throw error;
            }

            lock (Written)
            {
                Written.AddRange(batch);
            }
        }

        public void ApplyRetention(RecordingRetention retention, IReadOnlyCollection<Guid> active) => Retentions++;

        public IReadOnlyList<RecordingSessionInfo> ListSessions() => [];

        public RecordingActionResult Rename(Guid sessionId, string name) => RecordingActionResult.Ok("renamed");

        public RecordingActionResult SetProtected(Guid sessionId, bool isProtected) => RecordingActionResult.Ok("protected");

        public RecordingActionResult Delete(Guid sessionId) => RecordingActionResult.Ok("deleted");

        public RecordingActionResult Import(PortableSession session, string? sourceApp, DateTimeOffset importedUtc) => RecordingActionResult.Ok("imported", Guid.NewGuid());

        public void Dispose()
        {
        }
    }

    private static RecordingSessionInfo Session(Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = "test",
        ModuleKind = "pulsator",
        ModuleInstanceId = Guid.NewGuid(),
        StartUtc = T0,
    };

    private static RecordedMeasurement M(Guid session, long seq) =>
        new(session, "pulsator:x:gateway", "Gateway", Guid.Empty, seq, T0.AddSeconds(seq), "192.0.2.1", "ICMP", "Success", 5);

    [Fact]
    public async Task Nothing_is_opened_before_the_first_record()
    {
        var created = 0;
        var sink = new FakeSink();
        using var writer = new RecordingWriter(() => { created++; return sink; });
        Assert.Equal(RecordingStoreHealth.Idle, writer.Status.Health);
        Assert.False(writer.Enqueue(M(Guid.NewGuid(), 1))); // no session: refused, nothing created
        Assert.Empty(await writer.ListSessionsAsync()); // listing an absent store never creates it
        Assert.Equal(0, sink.Opens);

        var session = Session();
        Assert.True(writer.Begin(session));
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, sink.Opens);
        Assert.Equal(RecordingStoreHealth.Ready, writer.Status.Health);
        await writer.ShutdownAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Items_are_written_in_order_and_the_end_follows_the_data()
    {
        var sink = new FakeSink();
        using var writer = new RecordingWriter(() => sink);
        var session = Session();
        writer.Begin(session);
        for (var i = 1; i <= 1200; i++)
        {
            Assert.True(writer.Enqueue(M(session.Id, i)));
        }

        writer.End(session.Id, T0.AddMinutes(30), "stopped by the user");
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(10)));
        Assert.IsType<RecordingBegin>(sink.Written[0]);
        Assert.Equal(Enumerable.Range(1, 1200).Select(i => (long)i), sink.Written.OfType<RecordedMeasurement>().Select(m => m.Sequence));
        Assert.IsType<RecordingEnd>(sink.Written[^1]);
        Assert.Equal(1200, writer.Status.Written);
        Assert.True(sink.Retentions >= 2); // after the start and after the end
        Assert.False(writer.Enqueue(M(session.Id, 9999))); // finalized: closed for writing
        await writer.ShutdownAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_full_queue_refuses_counts_and_records_an_honest_gap()
    {
        var gate = new ManualResetEventSlim(false);
        var sink = new FakeSink { Gate = gate };
        using var writer = new RecordingWriter(() => sink, capacity: 10);
        var session = Session();
        writer.Begin(session);
        await Task.Delay(100); // the writer is now blocked on the first batch
        var accepted = Enumerable.Range(1, 40).Count(i => writer.Enqueue(M(session.Id, i)));
        Assert.Equal(10, accepted); // bounded: never an unbounded queue
        Assert.Equal(RecordingStoreHealth.Degraded, writer.Status.Health);
        Assert.Equal(30, writer.Status.Lost);
        writer.End(session.Id, T0.AddMinutes(1), "stopped by the user"); // never refused
        gate.Set();
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(10)));

        var gap = Assert.Single(sink.Written.OfType<RecordingGap>());
        Assert.Equal(30, gap.Items);
        Assert.Equal(T0.AddSeconds(11), gap.FromUtc); // the refused items' real time range
        Assert.Equal(T0.AddSeconds(40), gap.ToUtc);
        Assert.Equal(10, sink.Written.OfType<RecordedMeasurement>().Count()); // nothing invented to fill it
        Assert.IsType<RecordingEnd>(sink.Written[^1]);
        await writer.ShutdownAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_transient_failure_is_retried_once_then_counted_as_lost()
    {
        var failures = 0;
        var sink = new FakeSink();
        using var writer = new RecordingWriter(() => sink);
        var session = Session();
        writer.Begin(session);
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(5)));

        sink.Fail = _ => ++failures == 1 ? new RecordingStorageException("locked", fatal: false) : null;
        writer.Enqueue(M(session.Id, 1));
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(sink.Written.OfType<RecordedMeasurement>()); // the retry succeeded
        Assert.Equal(RecordingStoreHealth.Ready, writer.Status.Health);

        sink.Fail = _ => new RecordingStorageException("disk full", fatal: false);
        writer.Enqueue(M(session.Id, 2));
        writer.Enqueue(M(session.Id, 3));
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(RecordingStoreHealth.Degraded, writer.Status.Health);
        Assert.Equal(2, writer.Status.Lost);
        Assert.Contains("disk full", writer.Status.Message, StringComparison.Ordinal);
        await writer.ShutdownAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_fatal_storage_failure_disables_recording_without_throwing()
    {
        var sink = new FakeSink { OpenFailure = new RecordingStorageException("created by a newer EVA Pulse", fatal: true) };
        using var writer = new RecordingWriter(() => sink);
        Assert.True(writer.Begin(Session()));
        Assert.True(await writer.FlushAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(RecordingStoreHealth.Failed, writer.Status.Health);
        Assert.Contains("newer EVA Pulse", writer.Status.Message, StringComparison.Ordinal);
        Assert.Contains("Monitoring continues", writer.Status.Message, StringComparison.Ordinal);
        Assert.False(writer.Begin(Session())); // disabled for this run
        await writer.ShutdownAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Shutdown_finalizes_open_sessions_and_never_waits_indefinitely()
    {
        var sink = new FakeSink();
        using var writer = new RecordingWriter(() => sink);
        var a = Session();
        var b = Session();
        writer.Begin(a);
        writer.Begin(b);
        writer.Enqueue(M(a.Id, 1));
        await writer.ShutdownAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, sink.Written.OfType<RecordingEnd>().Count(e => e.Reason == "application closed"));
        Assert.False(writer.Begin(Session())); // closed

        var gate = new ManualResetEventSlim(false); // a storage that hangs
        var stuck = new FakeSink { Gate = gate };
        using var hanging = new RecordingWriter(() => stuck);
        hanging.Begin(Session());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await hanging.ShutdownAsync(TimeSpan.FromMilliseconds(500));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3)); // bounded; the session becomes Interrupted at the next start
        gate.Set();
    }
}
