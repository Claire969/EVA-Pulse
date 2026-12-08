using EvaPulse.Core.Models;
using EvaPulse.Presentation.Interfaces;
using EvaPulse.Presentation.Pulsator;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

/// <summary>
/// 6.5-r2 — the shared, passive interface context: one bounded background read for every module instance, explicit and
/// independent per-instance selections, each read delivered once per instance, full list only while needed, clean
/// disposal, nothing read at registration. It only reads operating-system lists (no probe exists in these tests).
/// </summary>
public sealed class InterfaceContextTests
{
    private readonly FakeClock _clock = new();
    private readonly List<NetworkAdapterInfo> _adapters = [Adapters.Ethernet, Adapters.Wifi];
    private readonly NetworkAdapterInfo _tunnel = new("{33333333-3333-3333-3333-333333333333}", "Tunnel", "Test tunnel", AdapterKind.Other, true, null, null, false);
    private int _defaultReads;
    private int _allReads;

    private InterfaceContext NewContext() => new(
        () =>
        {
            Interlocked.Increment(ref _defaultReads);
            lock (_adapters)
            {
                return [.. _adapters];
            }
        },
        () =>
        {
            Interlocked.Increment(ref _allReads);
            lock (_adapters)
            {
                return [.. _adapters, _tunnel];
            }
        },
        _clock);

    /// <summary>Ticks (100 ms steps) until the selection has a newer read, or gives up.</summary>
    private async Task<IReadOnlyList<NetworkAdapterInfo>?> PollUntilUpdate(InterfaceSelection selection, int maxTicks = 40)
    {
        for (var i = 0; i < maxTicks; i++)
        {
            if (selection.Poll() is { } list)
            {
                return list;
            }

            await Task.Delay(5);
            _clock.Elapsed += TimeSpan.FromMilliseconds(100);
        }

        return null;
    }

    [Fact]
    public void Creating_selections_reads_nothing()
    {
        var context = NewContext();
        using var a = context.CreateSelection(Adapters.EthernetId);
        using var b = context.CreateSelection(null);

        Assert.Equal(2, context.SelectionCount);
        Assert.Equal(0, _defaultReads + _allReads); // registration is not a read, and never a probe
        Assert.Equal(0, context.Current.Generation);
    }

    [Fact]
    public void Selections_are_independent_per_instance()
    {
        var context = NewContext();
        context.ReadNow(includeAll: false);
        using var a = context.CreateSelection(Adapters.EthernetId);
        using var b = context.CreateSelection(Adapters.EthernetId);

        a.Select(Adapters.WifiId);

        Assert.Equal(Adapters.WifiId, a.AdapterId);
        Assert.Equal(Adapters.EthernetId, b.AdapterId); // no global selection couples the instances
        Assert.Equal("Wi-Fi", a.Adapter?.Name);
        Assert.Equal("Ethernet", b.Adapter?.Name);
    }

    [Fact]
    public async Task One_background_read_serves_every_instance_and_each_read_is_delivered_once()
    {
        var context = NewContext();
        using var a = context.CreateSelection(Adapters.EthernetId);
        using var b = context.CreateSelection(Adapters.WifiId);
        using var c = context.CreateSelection(null);

        // The clock does not move: only the first poll can start a read; every instance then takes that read once.
        var selections = new[] { a, b, c };
        var received = new int[3];
        for (var i = 0; i < 200 && received.Any(r => r == 0); i++)
        {
            for (var j = 0; j < 3; j++)
            {
                if (selections[j].Poll() is not null)
                {
                    received[j]++;
                }
            }

            await Task.Delay(5);
        }

        Assert.Equal(new[] { 1, 1, 1 }, received);
        Assert.Null(a.Poll()); // already seen
        Assert.Equal(1, context.BackgroundReads);
        Assert.Equal(1, _defaultReads);
    }

    [Fact]
    public async Task Reads_are_bounded_by_the_interval_and_an_invalidation_reads_sooner()
    {
        var context = NewContext();
        using var a = context.CreateSelection(Adapters.EthernetId);
        Assert.NotNull(await PollUntilUpdate(a));
        var reads = context.BackgroundReads;

        await Task.Delay(20); // the finished read releases its slot
        _clock.Elapsed += TimeSpan.FromSeconds(1); // well inside the 5 s interval
        a.Poll();
        Assert.Equal(reads, context.BackgroundReads);

        context.Invalidate(); // a Windows change notification
        a.Poll();
        Assert.Equal(reads + 1, context.BackgroundReads);

        _clock.Elapsed += InterfaceContext.DefaultRefreshInterval;
        await Task.Delay(20);
        a.Poll();
        Assert.Equal(reads + 2, context.BackgroundReads);
    }

    [Fact]
    public async Task The_full_list_is_read_only_while_a_selection_shows_it_and_disposal_drops_the_need()
    {
        var context = NewContext();
        using var plain = context.CreateSelection(Adapters.EthernetId);
        var advanced = context.CreateSelection(Adapters.EthernetId);
        Assert.False(context.WantsAllInterfaces);

        advanced.IncludeAllInterfaces = true;
        var list = advanced.ReadNow();
        Assert.Contains(list, a => a.Id == _tunnel.Id);
        Assert.True(context.WantsAllInterfaces);

        advanced.Dispose();
        Assert.True(advanced.IsDisposed);
        Assert.False(context.WantsAllInterfaces);
        Assert.Equal(1, context.SelectionCount);

        var allBefore = _allReads;
        Assert.NotNull(plain.Poll()); // the synchronous read above; this poll also starts a background read
        Assert.NotNull(await PollUntilUpdate(plain));
        Assert.Equal(allBefore, _allReads); // nobody needs the full list any more
        Assert.Null(advanced.Poll()); // a disposed selection never updates
        Assert.Throws<ObjectDisposedException>(() => advanced.ReadNow());
    }

    [Fact]
    public void A_vanished_interface_is_kept_as_last_seen_and_reported_absent()
    {
        var context = NewContext();
        context.ReadNow(includeAll: false);
        using var selection = context.CreateSelection(Adapters.WifiId);
        Assert.True(selection.IsPresent);

        lock (_adapters)
        {
            _adapters.Remove(Adapters.Wifi);
        }

        context.ReadNow(includeAll: false);

        Assert.False(selection.IsPresent);
        Assert.Equal("Wi-Fi", selection.Adapter?.Name); // never replaced silently
        Assert.Equal(Adapters.WifiId, selection.AdapterId);
    }

    [Fact]
    public async Task Ip_instances_share_one_context_keep_their_own_adapter_and_release_their_selection()
    {
        var world = new IpWorld();
        var context = new InterfaceContext(() => world.Adapters, () => world.Adapters, world.Clock);
        var services = world.Services with { Interfaces = context };
        var ethernet = new EvaPulse.Presentation.IpConfig.IpInstanceViewModel(Guid.NewGuid(), Adapters.EthernetId, services);
        var wifi = new EvaPulse.Presentation.IpConfig.IpInstanceViewModel(Guid.NewGuid(), Adapters.WifiId, services);

        Assert.Equal(2, context.SelectionCount);
        await world.Pump(ethernet, maxTicks: 3);
        await world.Pump(wifi, maxTicks: 3);

        Assert.Equal(Adapters.EthernetId, ethernet.AdapterId);
        Assert.Equal(Adapters.WifiId, wifi.AdapterId); // independent selections
        Assert.Equal(1, context.BackgroundReads); // one shared read for both instances in 0.6 s
        Assert.Equal(0, world.PingCalls); // passive: nothing was sent

        ethernet.Dispose();
        Assert.Equal(1, context.SelectionCount);
        wifi.Dispose();
        Assert.Equal(0, context.SelectionCount);
    }

    [Fact]
    public async Task A_pulsator_uses_its_own_selection_and_follows_new_interfaces_without_sending()
    {
        var context = NewContext();
        await using var core = new EvaPulse.Core.Pulse.PulseCore(_clock, new ManualTime(), new EvaPulse.Core.Pulse.PulseCoreOptions { ManualScheduling = true });
        var services = new PulsatorServices { Pulse = core, Interfaces = context, Adapters = () => [] };
        var pulsator = new PulsatorViewModel(Guid.NewGuid(), Adapters.EthernetId, services);
        Assert.Equal(1, context.SelectionCount);
        Assert.Equal(2, pulsator.AdapterChoices.Count);

        var usb = new NetworkAdapterInfo("{44444444-4444-4444-4444-444444444444}", "USB Ethernet", "Test dongle", AdapterKind.Ethernet, true, null, null, false);
        lock (_adapters)
        {
            _adapters.Add(usb);
        }

        for (var i = 0; i < 60 && pulsator.AdapterChoices.Count < 3; i++)
        {
            _clock.Elapsed += TimeSpan.FromMilliseconds(100);
            pulsator.Tick();
            await Task.Delay(5);
        }

        Assert.Contains(pulsator.AdapterChoices, a => a.Id == usb.Id); // offered without reopening the Pulsator
        Assert.Equal(Adapters.EthernetId, pulsator.AdapterId);
        Assert.Equal(PulsatorRunState.Stopped, pulsator.RunState);
        Assert.Equal(0, core.TotalDispatches); // reading interfaces never sends anything

        pulsator.Dispose();
        Assert.Equal(0, context.SelectionCount);
    }
}
