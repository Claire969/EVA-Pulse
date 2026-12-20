using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using EvaPulse.App.Tray;
using EvaPulse.Core.AccessPoints;
using EvaPulse.Core.Abstractions;
using EvaPulse.Core.Settings;
using EvaPulse.Platform.Windows;
using EvaPulse.Platform.Windows.Wlan;
using EvaPulse.Presentation;

namespace EvaPulse.App;

/// <summary>
/// Composition root. Creates the Windows services, the view model, the main window and the
/// notification-area icon, and drives the 10 Hz UI refresh.
/// </summary>
/// <remarks>
/// Lifetime: closing the main window (X) only hides it — monitoring continues and the icon stays in
/// the notification area. Minimizing keeps the normal taskbar button. "Quit" (tray menu or File)
/// stops monitoring, cancels pending probes and releases every native resource before exiting.
/// </remarks>
public partial class App : Application
{
    /// <summary>Placeholder interface id used when no adapter exists at start-up (state = disconnected).</summary>
    private const string NoAdapterId = "{00000000-0000-0000-0000-000000000000}";

    private Mutex? _singleInstance;

    // 6.5-m4: the one recording writer (lazy: no file until the first Record).
    private EvaPulse.Core.Recording.RecordingWriter? _recordings;
    private IReadOnlyList<IProbe>? _probes;
    private WindowsNetworkStateSource? _network;
    private WindowsPowerEventSource? _power;
    private WindowsWirelessInformationService? _wifi;
    private EvaPulse.Platform.Windows.Ipv4.WindowsNetworkChangeNotifier? _notifier;
    private IcmpProbe? _instanceIcmp;
    private MainViewModel? _viewModel;
    private MainWindow? _window;
    private ModuleWindowHost? _host;
    private TrayIconManager? _tray;
    private DispatcherTimer? _timer;
    private bool _quitting;
    private bool _showingError;

    /// <summary>True once "Quit" has been chosen: the main window must then really close.</summary>
    internal bool IsQuitting => _quitting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        // 6.5-m5.1 (Windows validation only): "--recordings <folder>" uses a separate recordings database (the normal one is
        // not touched); "--synthetic-session <hours>" with it writes one long synthetic session there and exits.
        var defaultRecordings = EvaPulse.Storage.SqliteRecordingSink.DefaultPath(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));
        if (!ValidationOptions.TryParse(e.Args, out var validation, out var usage))
        {
            MessageBox.Show(usage, "EVA Pulse", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        if (validation.SyntheticHours is { } hours)
        {
            Shutdown(ValidationOptions.GenerateSynthetic(validation.RecordingsFolder!, hours, defaultRecordings));
            return;
        }

        _singleInstance = new Mutex(initiallyOwned: true, @"Local\Clearcomputing.EvaPulse", out var created);
        if (!created)
        {
            MessageBox.Show("EVA Pulse is already running. Look for the heartbeat icon in the notification area.",
                "EVA Pulse", MessageBoxButton.OK, MessageBoxImage.Information);
            _singleInstance.Dispose();
            _singleInstance = null;
            Shutdown();
            return;
        }

        // ----- Settings and adapter (never silently substituted: AdapterSelection reports every fallback) -----
        var adapterService = new WindowsNetworkAdapterService();
        var fileSystem = new PhysicalSettingsFileSystem();
        var settingsService = new SettingsService(SettingsLocator.ResolveDefault(fileSystem), fileSystem);
        var loaded = settingsService.Load();
        var selection = AdapterSelection.Resolve(loaded.Settings, adapterService.GetAdapters());

        // ----- Platform services -----
        _probes = WindowsPlatform.CreateProbes();
        _network = new WindowsNetworkStateSource(adapterService, selection.Adapter?.Id ?? NoAdapterId);
        _power = new WindowsPowerEventSource();
        _wifi = new WindowsWirelessInformationService();
        var ipv4Reader = new EvaPulse.Platform.Windows.Ipv4.WindowsIpv4ConfigurationReader();
        var ipv4Writer = new EvaPulse.Platform.Windows.Ipv4.ElevatedIpv4Writer(
            AppContext.BaseDirectory,
            System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
                "Clearcomputing", "EVA Pulse", "NetConfig"));
        _notifier = new EvaPulse.Platform.Windows.Ipv4.WindowsNetworkChangeNotifier();
        _instanceIcmp = new IcmpProbe(EvaPulse.Core.Models.ProbeKind.Internet); // IP instances' Play / Stop and the pre-write check

        var recordingPath = validation.RecordingsFolder is { } folder
            ? System.IO.Path.Combine(folder, EvaPulse.Storage.SqliteRecordingSink.FileName)
            : defaultRecordings;
        _recordings = new EvaPulse.Core.Recording.RecordingWriter(() => new EvaPulse.Storage.SqliteRecordingSink(recordingPath), location: recordingPath);

        var services = new AppServices
        {
            Adapters = adapterService,
            AllAdapters = adapterService.GetAllAdapters,
            Network = _network,
            Wifi = _wifi,
            PublicIp = new PublicIpService(),
            Probes = _probes,
            Power = _power,
            Settings = settingsService,
            Clock = new SystemMonotonicClock(),
            // Manufacturer database: read in the background after start-up from MacVendors next to EvaPulse.exe
            // (fallback %LOCALAPPDATA%\Clearcomputing\EVA Pulse\MacVendors); downloaded only when the user asks.
            Vendors = MacVendorDatabase.Empty,
            VendorStore = new MacVendorStore(
                AppContext.BaseDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
                fileSystem,
                new HttpVendorFileDownloader()),
            // Phase 6.2: IPv4 reading is non-elevated; changes go through EvaPulse.NetConfig.exe (UAC, one change at a time).
            Ipv4Reader = ipv4Reader,
            Ipv4Writer = ipv4Writer,
            AddressProbe = new EvaPulse.Platform.Windows.Ipv4.ArpAddressConflictProbe(ipv4Reader),
            TcpProbe = new EvaPulse.Platform.Windows.Ipv4.TcpReachabilityProbe(), // r5.4.4: explicit overlay Check only
            Dhcp = new EvaPulse.Platform.Windows.Ipv4.DhcpLeaseControl(ipv4Reader, new EvaPulse.Platform.Windows.Ipv4.DhcpLeaseNative(), ipv4Writer),
            DnsFlusher = new EvaPulse.Platform.Windows.Ipv4.DnsCacheFlusher(),
            InstanceIcmp = _instanceIcmp, // Phase 6.4: the one ICMP transport of Pulse Core (Classic Gateway / Internet too)
            Routes = new WindowsRouteVerifier(), // Phase 6.4: read-only route verification before each send
            HopProbe = _instanceIcmp, // 6.5-m2: TTL-limited echo (same native ICMP, same source binding) for upstream discovery
            HostResolver = new DnsHostResolver(), // 6.5-m2: host names through the interface's own DNS server
            Recording = _recordings, // 6.5-m4: explicit recording (Black Box), local SQLite created by the first Record
            RecordingArchive = new EvaPulse.Storage.SqliteRecordingArchive(recordingPath), // 6.5-m5: read-only, never creates the file
            NetworkNotifier = _notifier,
            PlayApChangeSound = () => System.Media.SystemSounds.Asterisk.Play(),
            Confirm = message => MessageBox.Show(message, "EVA Pulse — Confirm", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes,
            ThemeFiles = new EvaPulse.App.Themes.WpfThemeFiles(), // r5.3: import / export dialogs
            ShipUpdateScript = System.IO.File.Exists(ShipUpdatePath) ? ShipUpdatePath : null, // development helper only
        };

        // r5.3: the theme dictionary is in place before any view is created (Upper Deck), then the saved theme is applied.
        Resources.MergedDictionaries.Insert(0, EvaPulse.App.Themes.ThemeResources.Build(EvaPulse.Presentation.Themes.OfficialThemes.UpperDeck));
        _viewModel = new MainViewModel(services, loaded, selection);
        _viewModel.ShipUpdateRequested += (_, _) => StartShipUpdate();
        _viewModel.Themes.Attach(new EvaPulse.App.Themes.WpfThemeApplier(this));
        _window = new MainWindow(_viewModel);
        var shell = _window;
        _host = new ModuleWindowHost(_viewModel, Dispatcher, shell.DockBounds, shell.WorkAreaOf); // Phase 6.3.2: compact placement
        _viewModel.PropertyChanged += OnViewModelChanged;
        _tray = new TrayIconManager(_viewModel, ShowMainWindow, ShowLauncher, RecallFromTray, RequestQuit);
        _ = new PulsatorNotifier(_viewModel); // 6.5-m3: opt-in sound / taskbar flash on Pulsator alarms (kept alive by its subscriptions)
        _window.ApplyMode(); // Phase 6.2.2-a4: one Pulse shell, compact or expanded
        _viewModel.StartCommand.Failed += (_, ex) => ShowError("Monitoring could not start.", ex);
        _viewModel.StopCommand.Failed += (_, ex) => ShowError("Monitoring could not stop cleanly.", ex);

        // 10 Hz refresh on the UI thread: reads snapshots only, never waits for the network.
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, OnTick, Dispatcher);
        _viewModel.Tick();
        _timer.Start();

        // Phase 6.2.2-a4: the one Pulse shell (compact Pulse Dock, or expanded Pulse Workspace when the start-up policy
        // says so) and the floating instruments, without taking the focus. DesktopLayout.Recovered() guarantees that
        // something besides the tray is shown.
        if (_viewModel.IsLauncherVisible)
        {
            _window.Show();
        }

        _host.Start();

        // Reads the IEEE listings (several MB) off the UI thread; offers the first-run download when missing.
        // Phase 6.2.2 (lazy modules): only once the Access Point module is open — it is the module that uses them.
        _viewModel.ModulesChanged += (_, _) => StartVendorDataWhenNeeded();
        StartVendorDataWhenNeeded();
    }

    /// <summary>Tray "Show Pulse Workspace", docking, a docked module shown: the shell, expanded, brought forward.</summary>
    internal void ShowMainWindow()
    {
        if (_window is null || _viewModel is null)
        {
            return;
        }

        _viewModel.ShowPulseWorkspace(); // mode change is applied by OnViewModelChanged
        _window.ApplyMode();
        _window.BringToFront();
    }

    private bool _vendorDataStarted;

    private void StartVendorDataWhenNeeded()
    {
        if (_vendorDataStarted || _viewModel is null || _quitting || !_viewModel.Workspace.IsAccessPointOpen)
        {
            return;
        }

        _vendorDataStarted = true;
        _ = _viewModel.VendorData.StartAsync();
    }

    /// <summary>Tray "Show Pulse Dock": the shell, compact, brought forward.</summary>
    internal void ShowLauncher()
    {
        if (_viewModel is null || _window is null)
        {
            return;
        }

        _viewModel.ShowPulseDock();
        _window.ApplyMode();
        _window.BringToFront();
    }

    /// <summary>
    /// Phase 6.2.2-a4 tray double-click: a hidden shell comes back compact (Pulse Dock); a visible shell is brought forward
    /// in its current mode. Never another widget, never a second shell, Pin untouched.
    /// </summary>
    internal void RecallFromTray()
    {
        if (_viewModel is null || _window is null || _viewModel.TrayRoute() != EvaPulse.Presentation.Workspace.TrayTarget.Launcher)
        {
            return;
        }

        _viewModel.RecallShellFromTray();
        _window.ApplyMode();
        _window.BringToFront();
    }

    /// <summary>Development: the Ship Update script, expected next to EvaPulse.exe.</summary>
    private static string ShipUpdatePath => System.IO.Path.Combine(AppContext.BaseDirectory, "Update-EvaPulse.ps1");

    /// <summary>
    /// Development: starts the Ship Update script in its own console (it waits for this process to exit, updates if you
    /// confirm, and always reopens EVA Pulse), then quits normally (monitoring stopped, settings saved).
    /// </summary>
    private void StartShipUpdate()
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            foreach (var argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", ShipUpdatePath,
                         "-WaitPid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "-RestartAlways" })
            {
                start.ArgumentList.Add(argument);
            }

            System.Diagnostics.Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.IO.IOException)
        {
            ShowError("Ship Update could not start; EVA Pulse keeps running.", ex);
            return;
        }

        _ = QuitAsync();
    }

    /// <summary>Quit chosen by the user: asks first while a privileged network change is still running.</summary>
    internal void RequestQuit()
    {
        if (_viewModel?.QuitBlocker() is { } blocker
            && MessageBox.Show(blocker + "\n\nQuit anyway?", "EVA Pulse — Quit", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            return;
        }

        _ = QuitAsync();
    }

    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_viewModel is null || _quitting)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsWorkspaceVisible):
                // Expand / collapse the one shell (Workspace tile, docking, recall of a docked module, restore of a session).
                _window?.ApplyMode();
                if (_viewModel.IsLauncherVisible)
                {
                    _window?.BringToFront();
                }

                break;
            case nameof(MainViewModel.IsLauncherVisible) when _viewModel.IsLauncherVisible:
                _window?.ApplyMode();
                _window?.BringToFront();
                break;
            case nameof(MainViewModel.IsLauncherVisible):
                _window?.Hide(); // floating instruments and monitoring keep running
                break;
        }
    }

    /// <summary>Called when the window is closed with X: it is hidden, monitoring continues.</summary>
    internal void OnMainWindowHidden() => _tray?.ShowHiddenNoticeOnce();

    /// <summary>Stops monitoring, releases native resources (ICMP, WLAN, power, timers, icon) and exits.</summary>
    internal async Task QuitAsync()
    {
        if (_quitting)
        {
            return;
        }

        _quitting = true;
        _timer?.Stop();
        _viewModel?.VendorData.Cancel(); // a download in progress stops; existing data is kept
        try
        {
            if (_viewModel is not null)
            {
                await _viewModel.DisposeAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            // Exiting anyway: nothing useful can be shown once the window is gone.
            System.Diagnostics.Debug.WriteLine(ex);
        }

        if (_recordings is not null)
        {
            // 6.5-m4: open recordings are finalized ("application closed") and flushed, bounded to 3 s; anything left
            // unwritten stays "Recording" and is marked Interrupted at the next start. Never an indefinite wait.
            try
            {
                await _recordings.ShutdownAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        _host?.CloseAll();
        _window?.CloseProbeManager(); // Phase 6.4.1

        ReleaseNativeResources();
        _window?.Close();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Windows sign-out or shutdown: release native resources synchronously-enough and let Windows proceed.
        base.OnSessionEnding(e);
        _ = QuitAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ReleaseNativeResources();
        if (_singleInstance is not null)
        {
            _singleInstance.ReleaseMutex();
            _singleInstance.Dispose();
            _singleInstance = null;
        }

        base.OnExit(e);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_viewModel is null || _quitting)
        {
            return;
        }

        _viewModel.Tick();
        _tray?.Update();
    }

    private void ReleaseNativeResources()
    {
        _tray?.Dispose();
        _tray = null;
        if (_probes is not null)
        {
            WindowsPlatform.DisposeProbes(_probes);
            _probes = null;
        }

        _network?.Dispose();
        _network = null;
        _power?.Dispose();
        _power = null;
        _wifi?.Dispose();
        _wifi = null;
        _notifier?.Dispose();
        _notifier = null;
        _instanceIcmp?.Dispose();
        _instanceIcmp = null;
        _recordings?.Dispose(); // after QuitAsync's bounded shutdown; on an abrupt exit open sessions become Interrupted
        _recordings = null;
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the monitor alive on a UI error; the message explains what failed.
        ShowError("An unexpected error occurred in the user interface.", e.Exception);
        e.Handled = true;
    }

    private void ShowError(string title, Exception ex)
    {
        // A failure inside the 10 Hz tick would otherwise stack a new message box every 100 ms.
        if (_showingError)
        {
            return;
        }

        _showingError = true;
        try
        {
            MessageBox.Show($"{title}\n\n{ex.Message}", "EVA Pulse", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _showingError = false;
        }
    }
}
