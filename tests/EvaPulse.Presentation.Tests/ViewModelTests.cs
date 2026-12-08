using EvaPulse.Core.Configuration;
using EvaPulse.Core.Models;
using EvaPulse.Core.Settings;
using EvaPulse.Presentation.Tests.Support;

namespace EvaPulse.Presentation.Tests;

public sealed class CommandTests
{
    [Fact]
    public async Task Async_command_refuses_re_entry_while_running()
    {
        var gate = new TaskCompletionSource();
        var runs = 0;
        var command = new AsyncRelayCommand(async () =>
        {
            runs++;
            await gate.Task;
        });

        var first = command.ExecuteAsync();
        Assert.True(command.IsRunning);
        Assert.False(command.CanExecute(null));
        command.Execute(null);
        await command.ExecuteAsync();

        gate.SetResult();
        await first;

        Assert.Equal(1, runs);
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public async Task Async_command_reports_failures_instead_of_crashing()
    {
        var command = new AsyncRelayCommand(() => Task.FromException(new InvalidOperationException("boom")));
        Exception? reported = null;
        command.Failed += (_, ex) => reported = ex;

        command.Execute(null);
        await Task.Delay(50);

        Assert.IsType<InvalidOperationException>(reported);
        Assert.False(command.IsRunning);
    }

    [Fact]
    public void Can_execute_changes_are_announced()
    {
        var allowed = false;
        var command = new RelayCommand(() => { }, () => allowed);
        var raised = 0;
        command.CanExecuteChanged += (_, _) => raised++;

        Assert.False(command.CanExecute(null));
        allowed = true;
        command.RaiseCanExecuteChanged();

        Assert.True(command.CanExecute(null));
        Assert.Equal(1, raised);
    }
}

public sealed class SettingsViewModelTests
{
    private static MonitoringSettings Saved => new() { SelectedAdapterId = Adapters.WifiId, SelectedAdapterName = "Wi-Fi" };

    [Fact]
    public void Unchanged_form_builds_the_same_settings()
    {
        var editor = new SettingsViewModel(Saved, "here");
        Assert.True(editor.TryBuild(out var built));
        Assert.Equal(Saved, built);
        Assert.False(editor.HasErrors);
    }

    [Fact]
    public void Text_that_is_not_a_number_is_reported_and_nothing_is_built()
    {
        var editor = new SettingsViewModel(Saved, "here") { TimeoutMs = "fast", DegradedPercent = "a lot" };

        Assert.False(editor.TryBuild(out var built));
        Assert.Same(editor.Original, built);
        Assert.True(editor.HasErrors);
        Assert.Equal(2, editor.Errors.Count);
    }

    [Fact]
    public void Out_of_range_values_are_rejected_by_validation()
    {
        var editor = new SettingsViewModel(Saved, "here") { TimeoutMs = "5" };
        Assert.False(editor.TryBuild(out _));
        Assert.NotEmpty(editor.Errors);
    }

    [Fact]
    public void Edits_are_applied_and_decimal_comma_is_accepted()
    {
        var editor = new SettingsViewModel(Saved, "here")
        {
            IcmpIntervalMs = 500,
            DegradedPercent = "7,5",
            ChartHistorySeconds = 300,
            PublicIp = true,
            GatewayOverride = "  ",
        };

        Assert.True(editor.TryBuild(out var built));
        Assert.Equal(TimeSpan.FromMilliseconds(500), built.IcmpInterval);
        Assert.Equal(7.5, built.DegradedFailurePercent);
        Assert.Equal(TimeSpan.FromMinutes(5), built.ChartHistory);
        Assert.True(built.PublicIpLookupEnabled);
        Assert.Null(built.GatewayTargetOverride);
        Assert.Equal(Adapters.WifiId, built.SelectedAdapterId);
    }

    [Fact]
    public void Reset_restores_defaults_but_keeps_the_adapter()
    {
        var editor = new SettingsViewModel(Saved with { IcmpInterval = TimeSpan.FromSeconds(1), PublicIpLookupEnabled = true }, "here");
        editor.ResetCommand.Execute(null);

        Assert.True(editor.TryBuild(out var built));
        Assert.Equal(new MonitoringSettings().IcmpInterval, built.IcmpInterval);
        Assert.False(built.PublicIpLookupEnabled);
        Assert.Equal(Adapters.WifiId, built.SelectedAdapterId);
    }
}

/// <summary>The main view model wired to fakes, ticked as the 10 Hz UI timer would.</summary>
[Collection(ViewModelCollection.Name)]
public sealed class MainViewModelTests
{
    private const string NewerVersionFile = """{ "schemaVersion": 99, "intervals": { "icmpMs": 200 } }""";

    [Fact]
    public async Task Starts_stopped_with_neutral_state_and_no_fake_health()
    {
        await using var h = new Harness();
        h.ViewModel.Tick();

        Assert.False(h.ViewModel.IsRunning);
        Assert.Equal("Monitoring stopped", h.ViewModel.ConnectionText);
        Assert.Equal(TrayState.Stopped, h.ViewModel.TrayState);
        Assert.NotEqual(StatusKind.Good, h.ViewModel.Banner.Kind);
        Assert.True(h.ViewModel.StartCommand.CanExecute(null));
        Assert.False(h.ViewModel.StopCommand.CanExecute(null));
    }

    [Fact]
    public async Task Start_shows_collecting_data_then_live_readings()
    {
        await using var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();

        Assert.True(h.ViewModel.IsRunning);
        Assert.False(h.ViewModel.StartCommand.CanExecute(null));

        Assert.True(await h.TickUntil(vm => vm.Gateway!.Health == "Responding" && vm.Internet!.Health == "Responding"));
        Assert.EndsWith("ms", h.ViewModel.Gateway!.Current, StringComparison.Ordinal);
        Assert.True(h.ViewModel.GatewaySeries.Count > 0);
        Assert.True(h.ViewModel.ChartNow > TimeSpan.Zero);
        Assert.True(await h.TickUntil(vm => vm.TrayState == TrayState.Healthy));
    }

    [Fact]
    public async Task Collecting_data_is_explicit_before_the_first_answer()
    {
        // Answers take 900 ms (timeout 1000 ms): for most of a second there is nothing to show yet.
        IReadOnlyList<EvaPulse.Core.Abstractions.IProbe> slow =
            [FakeProbe.Responding(ProbeKind.Gateway, 900), FakeProbe.Responding(ProbeKind.Internet, 900), FakeProbe.Responding(ProbeKind.Dns, 900)];
        await using var h = new Harness(probes: slow);
        await h.ViewModel.StartCommand.ExecuteAsync();
        h.ViewModel.Tick();

        Assert.Equal("Collecting data", h.ViewModel.Gateway!.Health);
        Assert.Equal(StatusKind.Info, h.ViewModel.Gateway.HealthKind);
        Assert.Equal("—", h.ViewModel.Gateway.Current);
        Assert.Equal(TrayState.Unknown, h.ViewModel.TrayState);
        Assert.Equal(StatusKind.Info, h.ViewModel.Banner.Kind);
    }

    [Fact]
    public async Task Stop_freezes_the_chart_and_greys_the_figures()
    {
        await using var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();
        Assert.True(await h.TickUntil(vm => vm.Gateway!.Health == "Responding"));

        await h.ViewModel.StopCommand.ExecuteAsync();
        var frozen = h.ViewModel.ChartNow;
        await Task.Delay(150);
        h.ViewModel.Tick();

        Assert.False(h.ViewModel.IsRunning);
        Assert.Equal(frozen, h.ViewModel.ChartNow);
        Assert.True(h.ViewModel.Gateway!.IsStale);
        Assert.StartsWith("Monitoring stopped — as of", h.ViewModel.Gateway.StaleNote, StringComparison.Ordinal);
        Assert.Equal(TrayState.Stopped, h.ViewModel.TrayState);
        Assert.DoesNotContain("GW ", h.ViewModel.QuickView, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disconnection_is_shown_and_previous_figures_turn_grey()
    {
        await using var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();
        Assert.True(await h.TickUntil(vm => vm.Gateway!.Health == "Responding"));

        h.Network.Set(NetworkState.Disconnected(Adapters.WifiId, "Wi-Fi"));

        Assert.True(await h.TickUntil(vm => vm.Gateway!.IsStale));
        Assert.Equal("Wi-Fi: disconnected", h.ViewModel.ConnectionText);
        Assert.Equal(StatusKind.Error, h.ViewModel.ConnectionKind);
        Assert.StartsWith("Previous connection — as of", h.ViewModel.Gateway!.StaleNote, StringComparison.Ordinal);
        Assert.NotEqual(TrayState.Healthy, h.ViewModel.TrayState);
    }

    [Fact]
    public async Task Missing_saved_adapter_is_reported_never_silently_replaced()
    {
        var json = $$"""{ "schemaVersion": 1, "adapter": { "id": "{{Adapters.EthernetId}}", "name": "Ethernet" } }""";
        await using var h = new Harness(json, adapters: [Adapters.Wifi]);

        Assert.NotNull(h.ViewModel.AdapterNotice);
        Assert.Contains(h.ViewModel.Log.GetEntries(), e => e.Severity == Severity.Warning);
    }

    [Fact]
    public async Task No_adapter_disables_start()
    {
        await using var h = new Harness(adapters: []);
        Assert.False(h.ViewModel.StartCommand.CanExecute(null));
        Assert.NotNull(h.ViewModel.AdapterNotice);
    }

    [Fact]
    public async Task Settings_messages_are_surfaced_as_notices()
    {
        await using var h = new Harness("{ this is not json");
        Assert.NotEmpty(h.ViewModel.Notices);
    }

    [Fact]
    public async Task Applying_settings_saves_them_and_restarts_monitoring()
    {
        await using var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();

        var editor = h.ViewModel.CreateSettingsEditor();
        editor.IcmpIntervalMs = 500;
        editor.ChartHistorySeconds = 300;
        Assert.True(await h.ViewModel.ApplyEditedSettingsAsync(editor));

        Assert.Equal(TimeSpan.FromMilliseconds(500), h.ViewModel.IcmpInterval);
        Assert.Equal(TimeSpan.FromMinutes(5), h.ViewModel.ChartHistory);
        Assert.True(h.ViewModel.IsRunning);
        Assert.Contains("\"icmpMs\": 500", h.Files.Files[Harness.SettingsPath], StringComparison.Ordinal);
        Assert.Empty(h.ViewModel.Notices);
    }

    [Fact]
    public async Task Invalid_settings_are_not_applied()
    {
        await using var h = new Harness();
        var editor = h.ViewModel.CreateSettingsEditor();
        editor.TimeoutMs = "abc";

        Assert.False(await h.ViewModel.ApplyEditedSettingsAsync(editor));
        Assert.False(h.Files.Files.ContainsKey(Harness.SettingsPath));
    }

    [Fact]
    public async Task Protected_file_is_kept_when_the_user_declines()
    {
        await using var h = new Harness(NewerVersionFile) { ConfirmAnswer = false };
        var editor = h.ViewModel.CreateSettingsEditor();
        editor.ChartHistorySeconds = 300;

        Assert.True(await h.ViewModel.ApplyEditedSettingsAsync(editor));

        Assert.Single(h.ConfirmMessages);
        Assert.Equal(NewerVersionFile, h.Files.Files[Harness.SettingsPath]);
        Assert.Contains(h.ViewModel.Notices, n => n.StartsWith("Settings not saved", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.FromMinutes(5), h.ViewModel.ChartHistory); // still applied to this session
    }

    [Fact]
    public async Task Protected_file_is_overwritten_only_after_confirmation()
    {
        await using var h = new Harness(NewerVersionFile) { ConfirmAnswer = true };
        var editor = h.ViewModel.CreateSettingsEditor();
        editor.ChartHistorySeconds = 300;

        Assert.True(await h.ViewModel.ApplyEditedSettingsAsync(editor));

        Assert.Single(h.ConfirmMessages);
        Assert.Contains("Overwrite it with your new settings?", h.ConfirmMessages[0], StringComparison.Ordinal);
        Assert.NotEqual(NewerVersionFile, h.Files.Files[Harness.SettingsPath]);
    }

    [Fact]
    public async Task Public_ip_is_never_requested_when_disabled()
    {
        await using var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();
        h.Network.Set(FakeNetwork.Connected());
        Assert.True(await h.TickUntil(vm => vm.IpRows.Any(r => r.Label == "Public IP")));

        Assert.Equal(0, h.PublicIp.Calls);
        Assert.False(h.ViewModel.RefreshPublicIpCommand.CanExecute(null));
        Assert.Equal("Off", Assert.Single(h.ViewModel.IpRows, r => r.Label == "Public IP").Value);
    }

    [Fact]
    public async Task Choosing_another_adapter_saves_it_and_selects_it()
    {
        await using var h = new Harness(adapters: [Adapters.Wifi, Adapters.Ethernet]);
        h.Network.Set(FakeNetwork.Connected(Adapters.WifiId)); // marks the network dirty: adapter list loads
        Assert.True(await h.TickUntil(vm => vm.AdapterChoices.Count == 2));

        h.ViewModel.SelectedAdapter = h.ViewModel.AdapterChoices.Single(a => a.Info.Id == Adapters.EthernetId);

        Assert.True(await h.TickUntil(_ => h.Network.Selected.Contains(Adapters.EthernetId)));
        Assert.True(await h.TickUntil(_ => h.Files.Files.TryGetValue(Harness.SettingsPath, out var f) && f.Contains(Adapters.EthernetId, StringComparison.Ordinal)));
        Assert.False(h.ViewModel.IsWifi);
    }

    [Fact]
    public async Task Event_log_is_listed_newest_first()
    {
        await using var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();
        await h.ViewModel.StopCommand.ExecuteAsync();

        Assert.True(h.ViewModel.LogLines.Count >= 2);
        var entries = h.ViewModel.Log.GetEntries();
        Assert.Equal(DetailMapper.LogLine(entries[^1]), h.ViewModel.LogLines[0]);
    }

    [Fact]
    public async Task Dispose_stops_monitoring_and_ticks_become_no_ops()
    {
        var h = new Harness();
        await h.ViewModel.StartCommand.ExecuteAsync();
        await h.DisposeAsync();

        var exception = Record.Exception(h.ViewModel.Tick);
        Assert.Null(exception);
    }
}
