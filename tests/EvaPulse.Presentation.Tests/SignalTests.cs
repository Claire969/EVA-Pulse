using System.ComponentModel;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Models;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.Presentation.Tests;

/// <summary>Phase 6.1 final refinements: needle / percentage consistency and band identification.</summary>
public sealed class SignalTweenTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Reaches_the_target_exactly_after_the_duration()
    {
        var tween = new SignalTween(TimeSpan.FromMilliseconds(300));
        tween.Jump(20);

        Assert.True(tween.Retarget(80, T0));
        var middle = tween.ValueAt(T0.AddMilliseconds(150));

        Assert.InRange(middle, 20.0001, 79.9999);
        Assert.Equal(80, tween.ValueAt(T0.AddMilliseconds(300)));
        Assert.True(tween.IsSettled(T0.AddMilliseconds(300)));
        Assert.Equal(80, tween.ValueAt(T0.AddSeconds(10)));
    }

    [Fact]
    public void Identical_samples_never_restart_the_movement()
    {
        var tween = new SignalTween(TimeSpan.FromMilliseconds(300));
        tween.Jump(50);
        tween.Retarget(70, T0);
        var startsAfterFirst = tween.Starts;

        // Same quality repeated at every read (RSSI may be changing meanwhile): no new movement, no stall.
        for (var i = 1; i <= 20; i++)
        {
            Assert.False(tween.Retarget(70, T0.AddMilliseconds(100 * i)));
        }

        Assert.Equal(startsAfterFirst, tween.Starts);
        Assert.Equal(70, tween.ValueAt(T0.AddMilliseconds(300)));
        Assert.True(tween.IsSettled(T0.AddSeconds(2)));
    }

    [Fact]
    public void Rapid_updates_continue_from_the_shown_position_and_end_on_the_latest_sample()
    {
        var tween = new SignalTween(TimeSpan.FromMilliseconds(300));
        tween.Jump(10);

        tween.Retarget(90, T0);
        var shown = tween.ValueAt(T0.AddMilliseconds(100));
        tween.Retarget(40, T0.AddMilliseconds(100));

        // No jump back to 0 or to the old start: the movement continues from where the needle is.
        Assert.Equal(shown, tween.ValueAt(T0.AddMilliseconds(100)), 6);
        tween.Retarget(60, T0.AddMilliseconds(150));
        Assert.Equal(60, tween.Target);
        Assert.Equal(60, tween.ValueAt(T0.AddMilliseconds(450)));
    }

    [Fact]
    public void Jump_places_the_needle_immediately_for_first_sample_and_style_switch()
    {
        var tween = new SignalTween();
        tween.Jump(64);

        Assert.Equal(64, tween.ValueAt(T0));
        Assert.True(tween.IsSettled(T0));
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(150, 100)]
    [InlineData(double.NaN, 0)]
    public void Targets_are_clamped(double input, double expected)
    {
        var tween = new SignalTween(TimeSpan.Zero);
        tween.Jump(50);
        tween.Retarget(input, T0);

        Assert.Equal(expected, tween.ValueAt(T0));
    }
}

public sealed class SignalSampleTests
{
    private static (AccessPointModuleViewModel Module, ManualTime Time) Create()
    {
        var time = new ManualTime();
        return (new AccessPointModuleViewModel(new AccessPointDirectory(Ap.Vendors()), WorkspaceLayout.Default, time), time);
    }

    [Fact]
    public void Quality_text_bar_and_gauge_share_the_same_latest_sample()
    {
        var (module, time) = Create();
        foreach (var q in new[] { 81, 64, 64, 35, 72 })
        {
            time.Now = time.Now.AddSeconds(1);
            module.Update(Ap.Connected(Ap.RuckusA, q), true);

            Assert.Equal<double?>(q, module.Quality);
            Assert.Equal($"{q} %", module.QualityText);
            Assert.Equal(AccessPointModuleViewModel.LevelOf(q), module.Level);
        }
    }

    [Fact]
    public void Unchanged_quality_with_changing_rssi_updates_only_the_dbm()
    {
        var (module, time) = Create();
        module.Update(Ap.Connected(Ap.RuckusA, 70, Reading<int>.Measured(-60)), true);
        var qualityChanged = module.QualityChangedText;
        var raised = new List<string?>();
        ((INotifyPropertyChanged)module).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        time.Now = time.Now.AddSeconds(2);
        module.Update(Ap.Connected(Ap.RuckusA, 70, Reading<int>.Measured(-55)), true);

        Assert.DoesNotContain(nameof(AccessPointModuleViewModel.Quality), raised);
        Assert.Contains(nameof(AccessPointModuleViewModel.RssiText), raised);
        Assert.Equal("-55 dBm", module.RssiText);
        Assert.Equal(qualityChanged, module.QualityChangedText);
        Assert.NotEqual(qualityChanged, module.RssiChangedText);
    }

    [Fact]
    public void Measured_quality_is_never_replaced_by_a_conversion_from_rssi()
    {
        var (module, _) = Create();

        // A strong RSSI with a low reported quality: the reported quality is what is shown.
        module.Update(Ap.Connected(Ap.RuckusA, 30, Reading<int>.Measured(-45)), true);

        Assert.Equal<double?>(30, module.Quality);
        Assert.Equal(SignalLevel.Poor, module.Level);
    }

    [Fact]
    public void Style_switch_keeps_the_latest_sample()
    {
        var (module, _) = Create();
        module.Update(Ap.Connected(Ap.RuckusA, 58), true);

        module.UseGaugeCommand.Execute(null);
        Assert.Equal<double?>(58, module.Quality);
        module.UseBarCommand.Execute(null);
        Assert.Equal<double?>(58, module.Quality);
        Assert.Equal("58 %", module.QualityText);
    }

    [Fact]
    public void Lost_quality_clears_the_sample_instead_of_keeping_a_stale_value()
    {
        var (module, _) = Create();
        module.Update(Ap.Connected(Ap.RuckusA, 75), true);

        module.Update(Ap.Connected(Ap.RuckusA) with { SignalQualityPercent = Reading<int>.Unavailable("not reported") }, true);

        Assert.Null(module.Quality);
        Assert.Equal(SignalLevel.None, module.Level);
    }

    [Theory]
    [InlineData(WifiBand.Band2_4GHz, WifiBandKind.Ghz2_4)]
    [InlineData(WifiBand.Band5GHz, WifiBandKind.Ghz5)]
    [InlineData(WifiBand.Band6GHz, WifiBandKind.Ghz6)]
    public void Band_is_exposed_for_the_badge(WifiBand band, WifiBandKind expected)
    {
        var (module, _) = Create();
        module.Update(Ap.Connected(Ap.RuckusA) with { Band = Reading<WifiBand>.Measured(band) }, true);

        Assert.Equal(expected, module.Band);
        Assert.Equal(expected, Assert.Single(module.HistoryRows).Band);
    }

    [Fact]
    public void Band_is_cleared_when_disconnected()
    {
        var (module, _) = Create();
        module.Update(Ap.Connected(Ap.RuckusA), true);

        module.Update(Ap.NotConnected(), true);

        Assert.Equal(WifiBandKind.None, module.Band);
    }

    [Fact]
    public void History_row_follows_the_band_of_the_latest_read()
    {
        var (module, time) = Create();
        module.Update(Ap.Connected(Ap.RuckusA), true);
        time.Now = time.Now.AddSeconds(2);
        module.Update(Ap.Connected(Ap.RuckusA) with { Band = Reading<WifiBand>.Measured(WifiBand.Band2_4GHz), Channel = Reading<int>.Measured(11) }, true);

        var row = Assert.Single(module.HistoryRows);
        Assert.Equal(WifiBandKind.Ghz2_4, row.Band);
        Assert.Contains("ch 11", row.BandChannel, StringComparison.Ordinal);
    }
}
