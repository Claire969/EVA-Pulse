using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EvaPulse.App.Views;
using EvaPulse.Presentation;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.App;

/// <summary>Main window. All state lives in <see cref="MainViewModel"/>; this class only handles window lifetime.</summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private bool _settingsOpen;
    private HistoryWindow? _history;
    private IpProfilesWindow? _profiles;
    private ProbeManagerWindow? _probeManager;
    private SessionManagerWindow? _sessions;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.SettingsRequested += (_, _) => OpenSettings();
        viewModel.AccessPoint.HistoryRequested += (_, _) => OpenHistory();
        viewModel.Ipv4EditorRequested += (_, editor) => OpenIpv4Editor(editor);
        viewModel.IpProfilesRequested += (_, profiles) => OpenProfiles(profiles);
        viewModel.IpFocusRequested += (_, instance) => FocusInstance(instance);
        viewModel.ModuleFocusRequested += (_, module) => ShowDocked(module);
        viewModel.ProbeMonitor.ManagerRequested += (_, _) => OpenProbeManager();
        viewModel.SessionManagerRequested += (_, _) => OpenSessionManager();

        _saveTimer = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => SaveBoundsNow(), Dispatcher);
        _saveTimer.Stop();
        SourceInitialized += OnSourceInitialized;
        // Phase 6.3.2-a1: Windows re-adds a taskbar button when a window is shown again (tray recall): re-apply.
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(UpdateTaskbarButton));
            }
        };
        Loaded += (_, _) =>
        {
            if (!_expanded)
            {
                PlaceCompact(useSaved: true);
            }
        };
        LocationChanged += (_, _) => ScheduleSave();
        SizeChanged += (_, _) => ScheduleSave();
        StateChanged += (_, _) => ScheduleSave();
    }

    // Phase 6.2.2: floating windows of every instrument are owned by ModuleWindowHost (App), not by this window, so
    // hiding the Workspace never closes them.

    /// <summary>
    /// Shows an existing IP instance instead of creating a duplicate, where its presentation says (Phase 6.3.2-a1: its
    /// window, its zone, or a recalled window while collapsed — the shell mode is never changed for it).
    /// </summary>
    private void FocusInstance(EvaPulse.Presentation.IpConfig.IpInstanceViewModel instance) => _viewModel.ActivateModule(instance);

    /// <summary>A docked instrument asked from the Launcher: the Workspace (just shown) brings it into view.</summary>
    private void ShowDocked(EvaPulse.Presentation.Workspace.HostedModule module)
    {
        (Application.Current as App)?.ShowMainWindow();
        _viewModel.ShowClassicDashboard = false; // modules live in the Workspace view, not in the Classic view
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => BringModuleIntoView(module)));
    }

    private void BringModuleIntoView(EvaPulse.Presentation.Workspace.HostedModule module)
    {
        foreach (var element in FindVisualChildren<FrameworkElement>(this))
        {
            if (ReferenceEquals(element.DataContext, module) && element is UserControl)
            {
                element.BringIntoView();
                return;
            }
        }
    }

    private static System.Collections.Generic.IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindVisualChildren<T>(child))
            {
                yield return nested;
            }
        }
    }

    /// <summary>IPv4 editor: modal (one change at a time). Monitoring keeps ticking meanwhile.</summary>
    private void OpenIpv4Editor(EvaPulse.Presentation.IpConfig.Ipv4EditViewModel editor)
    {
        var owner = _profiles is { IsLoaded: true, IsActive: true } ? (Window)_profiles : this;
        var window = new Ipv4EditWindow(editor) { Owner = owner.IsVisible ? owner : null };
        window.ShowDialog();
    }

    /// <summary>One IP profiles window at a time.</summary>
    private void OpenProfiles(EvaPulse.Presentation.IpConfig.IpProfilesViewModel profiles)
    {
        if (_profiles is { IsLoaded: true })
        {
            _profiles.DataContext = profiles; // now bound to the instance that asked
            _profiles.Activate();
            return;
        }

        _profiles = new IpProfilesWindow(profiles) { Owner = IsVisible ? this : null };
        _profiles.Closed += (_, _) => _profiles = null;
        _profiles.Show();
    }

    /// <summary>
    /// Phase 6.4.1: one reusable Probe Manager window, without owner (independent of the shell's visibility). Opening it
    /// again brings the same window forward; it never creates a second instance.
    /// </summary>
    private void OpenProbeManager()
    {
        if (_probeManager is { IsLoaded: true })
        {
            _probeManager.BringToFront();
            return;
        }

        _probeManager = new ProbeManagerWindow(_viewModel.ProbeMonitor);
        _probeManager.Closed += (_, _) => _probeManager = null;
        _probeManager.Show();
        _probeManager.Activate();
    }

    /// <summary>Quit: the Probe Manager closes with the application (its refresh stops; no probe is affected).</summary>
    internal void CloseProbeManager()
    {
        _probeManager?.Close();
        _sessions?.Close(); // 6.5-m5
    }

    /// <summary>6.5-m5: one reusable Session Manager window (offline: never a probe, monitoring or recording).</summary>
    private void OpenSessionManager()
    {
        if (_sessions is { IsLoaded: true })
        {
            _sessions.BringToFront();
            return;
        }

        if (_viewModel.RecordingArchive is not { } archive || _viewModel.RecordingMaintenance is not { } maintenance)
        {
            return;
        }

        SessionManagerWindow? window = null;
        var sessions = new EvaPulse.Presentation.Sessions.SessionManagerViewModel(new EvaPulse.Presentation.Sessions.SessionManagerServices
        {
            Archive = archive,
            Maintenance = maintenance,
            SaveFile = (title, name, filter) => SessionManagerWindow.Save(window!, title, name, filter),
            OpenFile = (title, filter) => SessionManagerWindow.Open(window!, title, filter),
            Confirm = message => MessageBox.Show(window!, message, "EVA Pulse — Recorded sessions", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes,
            AppName = "EVA Pulse " + (System.Reflection.Assembly.GetEntryAssembly()?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                is [System.Reflection.AssemblyInformationalVersionAttribute version, ..] ? version.InformationalVersion.Split('+')[0] : string.Empty),
        });
        window = new SessionManagerWindow(sessions);
        _sessions = window;
        window.Closed += (_, _) => _sessions = null;
        window.Show();
        window.Activate();
    }

    /// <summary>One AP History window, independent of the main window (stays open while working).</summary>
    private void OpenHistory()
    {
        if (_history is { IsLoaded: true })
        {
            _history.Activate();
            return;
        }

        _history = new HistoryWindow(_viewModel.AccessPoint) { Owner = IsVisible ? this : null };
        _history.Closed += (_, _) => _history = null;
        _history.Show();
    }

    /// <summary>X / Alt+F4 hides the Pulse shell (either mode): monitoring, floating instruments and the tray icon keep running.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        SaveBoundsNow();
        if (Application.Current is App app && !app.IsQuitting)
        {
            e.Cancel = true;
            _viewModel.IsLauncherVisible = false; // the App hides the shell; it comes back compact
            app.OnMainWindowHidden();
            return;
        }

        base.OnClosing(e);
    }

    private void OpenSettings()
    {
        if (_settingsOpen)
        {
            return;
        }

        _settingsOpen = true;
        try
        {
            var dialog = new SettingsWindow(_viewModel, _viewModel.CreateSettingsEditor()) { Owner = IsVisible ? this : null };
            dialog.ShowDialog();
        }
        finally
        {
            _settingsOpen = false;
        }
    }

    // ----- Phase 6.2.2-a4: one Pulse shell, two modes --------------------------------------------------------------

    private readonly System.Windows.Threading.DispatcherTimer _saveTimer;
    private bool _expanded;
    private bool _modeApplied;
    private bool _applying;

    /// <summary>Default normal size of the expanded shell (DIPs), clamped to the monitor work area.</summary>
    private const double DefaultExpandedWidth = 1280;
    private const double DefaultExpandedHeight = 860;
    private const double ExpandedMinWidth = 980;
    private const double ExpandedMinHeight = 640;

    /// <summary>
    /// Applies the view model's mode to the window: compact (Pulse Dock) or expanded (Pulse Workspace). Called by the
    /// App at start-up and whenever the mode changes. Re-applying the current mode changes nothing (no move, no forced
    /// maximize on a recall).
    /// </summary>
    /// <remarks>
    /// Phase 6.3.2-a1 — smooth, flash-free transition. Root causes of the 6.3.2 flash / harsh jump, removed here:
    /// (1) the window host closed and re-created every floating widget on each switch (now: widgets are independent);
    /// (2) toggling <see cref="Window.ShowInTaskbar"/> on a visible window makes WPF hide and re-show it (blank frame,
    /// focus handed to another window — the "activation of unrelated widgets"): the property now stays on and the
    /// compact Dock's taskbar button is removed / restored through ITaskbarList instead;
    /// (3) the work area was collapsed by a binding before the window shrank (empty frame) and shown before it grew;
    /// (4) Maximized → Normal → SizeToContent → deferred move = three visible geometry steps; expanding did Normal →
    /// bounds → Maximized. Now one native SetWindowPlacement per switch (true maximize with normal bounds kept, or the
    /// compact rectangle), with the work area shown / collapsed in the same step.
    /// A restrained fade of the work area (≈200 ms in, ≈140 ms out, eased) is added only where Windows allows client
    /// animations and rendering is hardware-accelerated; otherwise (reduced motion, remote / software rendering, native
    /// call refused) the switch is immediate. Rapid toggles cancel a pending fade; no intermediate geometry is saved.
    /// </remarks>
    internal void ApplyMode()
    {
        var expand = _viewModel.IsWorkspaceVisible;
        if (_collapsePending is not null)
        {
            if (expand)
            {
                CancelCollapse(); // toggled back during the fade-out: nothing moved yet
                return;
            }

            return; // the collapse in progress completes on its own
        }

        if (_modeApplied && expand == _expanded)
        {
            return;
        }

        _applying = true;
        try
        {
            if (expand)
            {
                Expand();
            }
            else if (_modeApplied && _expanded && IsVisible && Animate)
            {
                BeginCollapseFade();
                return; // _applying stays as is; Collapse() runs when the fade ends
            }
            else
            {
                Collapse();
            }
        }
        finally
        {
            _modeApplied = true;
            _applying = false;
        }

        UpdateTaskbarButton();
    }

    /// <summary>Shows the shell in its current mode and brings it forward (explicit request: tray, Dock, docking).</summary>
    internal void BringToFront()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = _expanded && _viewModel.Desktop.ExpandedMaximized ? WindowState.Maximized : WindowState.Normal;
        }

        if (!_expanded)
        {
            PlaceCompact(useSaved: false);
        }

        Activate();
        UpdateTaskbarButton();
    }

    // ----- Phase 6.3.2-a1: restrained fade (work area only; never the window, never independent widgets) -----

    private const int FadeInMs = 200;
    private const int FadeOutMs = 140;
    private object? _collapsePending;

    /// <summary>
    /// Animation allowed: Windows "Animate controls and elements inside windows" on (reduced-motion preference) and
    /// hardware rendering (tier 2). Otherwise every switch is immediate.
    /// </summary>
    private static bool Animate =>
        SystemParameters.ClientAreaAnimation && (System.Windows.Media.RenderCapability.Tier >> 16) >= 2;

    private void BeginCollapseFade()
    {
        var token = new object();
        _collapsePending = token;
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(FadeOutMs))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn },
            FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd,
        };
        fade.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_collapsePending, token))
            {
                return; // cancelled or superseded
            }

            _collapsePending = null;
            if (_viewModel.IsWorkspaceVisible)
            {
                StopFade(1); // the mode changed back meanwhile
                return;
            }

            _applying = true;
            try
            {
                Collapse();
            }
            finally
            {
                _applying = false;
            }

            StopFade(1); // the area is collapsed: reset for the next expansion
            UpdateTaskbarButton();
        };
        ExpandedArea.BeginAnimation(OpacityProperty, fade);
    }

    private void CancelCollapse()
    {
        _collapsePending = null;
        StopFade(1);
    }

    private void StopFade(double opacity)
    {
        ExpandedArea.BeginAnimation(OpacityProperty, null);
        ExpandedArea.Opacity = opacity;
    }

    private void FadeIn()
    {
        if (!Animate || !IsVisible)
        {
            StopFade(1);
            return;
        }

        ExpandedArea.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(FadeInMs))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop, // ends at the base value (1)
        });
    }

    /// <summary>
    /// Compact → expanded: on the monitor that holds Pulse Dock, maximized by default within that monitor's work area
    /// (taskbar visible), with the last normal bounds (clamped to that work area) for Restore. Phase 6.3.2-a1: one native
    /// placement (normal bounds + maximized state together), then the work area appears (fading in when allowed).
    /// </summary>
    private void Expand()
    {
        if (_modeApplied && !_expanded && IsLoaded)
        {
            _viewModel.SaveLauncherWindow(new WindowBounds(Left, Top, ActualWidth, ActualHeight)); // compact position to come back to
        }

        var area = WorkAreaNear(CompactAnchor());
        var minWidth = Math.Min(ExpandedMinWidth, area.Width);
        var minHeight = Math.Min(ExpandedMinHeight, area.Height);
        var normal = Clamp(_viewModel.Desktop.ExpandedBounds, area, minWidth, minHeight);
        var maximized = _viewModel.Desktop.ExpandedMaximized;

        _expanded = true;
        SizeToContent = SizeToContent.Manual; // first: the visible content must not size the window any more
        ResizeMode = ResizeMode.CanResize;
        SetChrome(resizeBorder: 6);
        MinWidth = minWidth;
        MinHeight = minHeight;
        StopFade(1); // base value 1: the fade-in animates from 0 over it and ends at 1 (FillBehavior.Stop)
        if (!(IsVisible && PlaceNative(normal, maximized)))
        {
            // Hidden shell (tray) or native placement refused: the managed path (no visible window to flash).
            WindowState = WindowState.Normal;
            Left = normal.Left;
            Top = normal.Top;
            Width = normal.Width;
            Height = normal.Height;
            if (maximized)
            {
                WindowState = WindowState.Maximized; // WM_GETMINMAXINFO keeps it inside this monitor's work area
            }
        }
        // Native path: Width / Height stay unset (Manual sizing follows the window; setting them on a maximized window
        // would be re-applied as a resize). The normal bounds live in the native placement (RestoreBounds).

        ExpandedArea.Visibility = Visibility.Visible;
        FadeIn();
    }

    /// <summary>
    /// Expanded → compact. Phase 6.3.2: a real collapse keeps the compact shell next to where the Workspace header was
    /// (its top-left, same monitor), clamped inside that monitor's work area, and saves that as the Dock position. At
    /// start-up (no expanded shell yet) the remembered compact position is used as before. Phase 6.3.2-a1: the compact
    /// size is measured first, then the work area is collapsed and the window takes its compact rectangle in one native
    /// step (no Normal-size frame, no second move).
    /// </summary>
    private void Collapse()
    {
        Point? header = null;
        if (_modeApplied && _expanded)
        {
            SaveExpanded();
            header = HeaderTopLeft();
        }

        _expanded = false;
        ExpandedArea.Visibility = Visibility.Collapsed;
        MinWidth = 300; // before the shrink (minimum tracking size)
        MinHeight = 0;
        WindowBounds? target = null;
        if (header is { } anchor && IsVisible)
        {
            Shell.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = Shell.DesiredSize;
            var area = WorkAreaNear(new Point(anchor.X + 20, anchor.Y + 20));
            target = EvaPulse.Presentation.Workspace.ShellPlacement.CollapseTo(anchor.X, anchor.Y, Math.Max(MinWidth, size.Width), Math.Max(40, size.Height),
                new WindowBounds(area.Left, area.Top, area.Width, area.Height));
        }

        var placed = target is { } t && PlaceNative(new Rect(t.Left, t.Top, t.Width, t.Height), maximized: false);
        if (placed && IsLoaded)
        {
            // Phase 6.4.1-fix4: safety net once the content size is final (a taskbar at the top must never cover the Dock).
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(EnsureDockInsideWorkArea));
        }

        if (!placed)
        {
            WindowState = WindowState.Normal;
        }

        ResizeMode = ResizeMode.NoResize;
        SetChrome(resizeBorder: 0);
        ClearValue(WidthProperty);
        ClearValue(HeightProperty);
        SizeToContent = SizeToContent.WidthAndHeight;
        if (placed)
        {
            _viewModel.SaveLauncherWindow(target!); // the current Dock placement from now on
            return;
        }

        if (IsLoaded)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (header is { } anchor2)
                {
                    PlaceAfterCollapse(anchor2);
                }
                else
                {
                    PlaceCompact(useSaved: true);
                }

                EnsureDockInsideWorkArea();
            }));
        }
    }

    /// <summary>
    /// Phase 6.3.2-a1: one SetWindowPlacement — the normal (restore) rectangle and the shown state together, so the
    /// window goes straight to its final geometry. <paramref name="dip"/> is converted with the window's current DPI (the
    /// target is on the window's own monitor in both directions). Workspace coordinates are relative to the primary
    /// monitor's work area. False when refused (the caller uses the managed path).
    /// </summary>
    private bool PlaceNative(Rect dip, bool maximized)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || System.Windows.PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
        {
            return false;
        }

        var topLeft = target.TransformToDevice.Transform(dip.TopLeft);
        var bottomRight = target.TransformToDevice.Transform(dip.BottomRight);
        var primary = MonitorFromPoint(new NativePoint { X = 0, Y = 0 }, MonitorDefaultToPrimary);
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (primary == IntPtr.Zero || !GetMonitorInfo(primary, ref info))
        {
            return false;
        }

        int dx = info.Work.Left - info.Monitor.Left, dy = info.Work.Top - info.Monitor.Top;
        var placement = new WindowPlacement
        {
            Length = System.Runtime.InteropServices.Marshal.SizeOf<WindowPlacement>(),
            Flags = 0,
            ShowCmd = maximized ? SwShowMaximized : SwShowNormal,
            MinPosition = new NativePoint { X = -1, Y = -1 },
            MaxPosition = new NativePoint { X = -1, Y = -1 },
            NormalPosition = new NativeRect
            {
                Left = (int)Math.Round(topLeft.X) - dx,
                Top = (int)Math.Round(topLeft.Y) - dy,
                Right = (int)Math.Round(bottomRight.X) - dx,
                Bottom = (int)Math.Round(bottomRight.Y) - dy,
            },
        };
        return SetWindowPlacement(handle, ref placement);
    }

    // ----- Phase 6.3.2-a1: taskbar button without hiding the window (ITaskbarList) -----

    /// <summary>
    /// Compact Dock: no taskbar button; expanded Workspace: a taskbar button — as since 6.2.2-a4, but without toggling
    /// ShowInTaskbar (which hides and re-shows a visible WPF window). Best effort: if the shell refuses, the button stays
    /// (never a hidden or re-shown window).
    /// </summary>
    private void UpdateTaskbarButton()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero || !IsVisible)
        {
            return;
        }

        try
        {
            // Phase 6.4.1-fix4 (Windows testing): the shell keeps its taskbar button in both modes, so the compact Pulse Dock has a
            // live taskbar thumbnail beside the widget windows (before: removed while compact, and Explorer could show
            // a stale Workspace thumbnail when it re-added the button).
            _taskbar ??= CreateTaskbarList();
            _taskbar?.AddTab(handle);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            _taskbar = null;
        }
        catch (InvalidCastException)
        {
            _taskbar = null;
        }
    }

    private ITaskbarList? _taskbar;

    private static ITaskbarList? CreateTaskbarList()
    {
        var list = (ITaskbarList)new TaskbarListCoClass();
        list.HrInit();
        return list;
    }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
    [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList
    {
        void HrInit();

        void AddTab(IntPtr hwnd);

        void DeleteTab(IntPtr hwnd);

        void ActivateTab(IntPtr hwnd);

        void SetActiveAlt(IntPtr hwnd);
    }

    [System.Runtime.InteropServices.ComImport]
    [System.Runtime.InteropServices.Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    [System.Runtime.InteropServices.ClassInterface(System.Runtime.InteropServices.ClassInterfaceType.None)]
    private class TaskbarListCoClass
    {
    }

    /// <summary>Top-left of the shell header in DIPs (screen), read before the window changes size.</summary>
    private Point? HeaderTopLeft()
    {
        if (!IsVisible || PresentationSource.FromVisual(Shell)?.CompositionTarget is not { } target)
        {
            return null;
        }

        return target.TransformFromDevice.Transform(Shell.PointToScreen(new Point(0, 0)));
    }

    private void PlaceAfterCollapse(Point anchor)
    {
        if (_expanded)
        {
            return;
        }

        var area = WorkAreaNear(new Point(anchor.X + 20, anchor.Y + 20));
        var bounds = EvaPulse.Presentation.Workspace.ShellPlacement.CollapseTo(anchor.X, anchor.Y, ActualWidth > 0 ? ActualWidth : 400, ActualHeight > 0 ? ActualHeight : 120,
            new WindowBounds(area.Left, area.Top, area.Width, area.Height));
        _applying = true;
        try
        {
            Left = bounds.Left;
            Top = bounds.Top;
        }
        finally
        {
            _applying = false;
        }

        _viewModel.SaveLauncherWindow(bounds); // the current Dock placement from now on
    }

    /// <summary>Phase 6.3.2: current Pulse Dock bounds (DIPs), for the first compact widget placement.</summary>
    internal WindowBounds? DockBounds()
    {
        if (!_expanded && IsVisible && !double.IsNaN(Left) && ActualWidth > 0)
        {
            return new WindowBounds(Left, Top, ActualWidth, ActualHeight);
        }

        return _viewModel.Desktop.LauncherBounds;
    }

    /// <summary>Phase 6.3.2: work area (DIPs) of the monitor nearest to a rectangle's centre.</summary>
    internal WindowBounds WorkAreaOf(WindowBounds bounds)
    {
        var area = WorkAreaNear(new Point(bounds.Left + (bounds.Width / 2), bounds.Top + (Math.Min(bounds.Height, 60) / 2)));
        return new WindowBounds(area.Left, area.Top, area.Width, area.Height);
    }

    private void SetChrome(double resizeBorder) =>
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(resizeBorder),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

    /// <summary>
    /// Phase 6.4.1-fix4: the compact Dock lies inside the work area of its monitor (never under a taskbar, wherever the
    /// taskbar is: top, left, right or bottom). Moves it — and saves the corrected placement — only when it is outside.
    /// </summary>
    private void EnsureDockInsideWorkArea()
    {
        if (_expanded || !IsVisible || double.IsNaN(Left) || double.IsNaN(Top) || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var area = WorkAreaNear(new Point(Left + (ActualWidth / 2), Top + (Math.Min(ActualHeight, 60) / 2)));
        var inside = EvaPulse.Presentation.Workspace.ShellPlacement.Clamp(new WindowBounds(Left, Top, ActualWidth, ActualHeight),
            new WindowBounds(area.Left, area.Top, area.Width, area.Height));
        if (Math.Abs(inside.Left - Left) < 0.5 && Math.Abs(inside.Top - Top) < 0.5)
        {
            return;
        }

        _applying = true;
        try
        {
            Left = inside.Left;
            Top = inside.Top;
        }
        finally
        {
            _applying = false;
        }

        _viewModel.SaveLauncherWindow(inside);
    }

    /// <summary>Compact: saved position if still on a screen, otherwise centred at the top of the primary work area.</summary>
    private void PlaceCompact(bool useSaved)
    {
        if (_expanded)
        {
            return;
        }

        var area = SystemParameters.WorkArea;
        var width = ActualWidth > 0 ? ActualWidth : 400;
        var height = ActualHeight > 0 ? ActualHeight : 120;
        if (useSaved && _viewModel.Desktop.LauncherBounds is { } b
            && FloatingModuleWindow.IsVisibleOnScreens(new WindowBounds(b.Left, b.Top, Math.Max(width, 200), Math.Max(height, 100))))
        {
            Left = b.Left;
            Top = b.Top;
        }
        else if (double.IsNaN(Left) || double.IsNaN(Top)
                 || !FloatingModuleWindow.IsVisibleOnScreens(new WindowBounds(Left, Top, Math.Max(width, 200), Math.Max(height, 100))))
        {
            Left = area.Left + Math.Max(0, (area.Width - width) / 2);
            Top = area.Top + 8;
        }

        EnsureDockInsideWorkArea(); // a saved position "on a screen" may still be under a taskbar
    }

    /// <summary>A point of the compact Dock (current position, else the saved one, else the primary work area).</summary>
    private Point CompactAnchor()
    {
        if (IsVisible && !_expanded && !double.IsNaN(Left))
        {
            return new Point(Left + (ActualWidth / 2), Top + (ActualHeight / 2));
        }

        if (_viewModel.Desktop.LauncherBounds is { } b && FloatingModuleWindow.IsVisibleOnScreens(new WindowBounds(b.Left, b.Top, 200, 100)))
        {
            return new Point(b.Left + 20, b.Top + 20);
        }

        var primary = SystemParameters.WorkArea;
        return new Point(primary.Left + (primary.Width / 2), primary.Top + (primary.Height / 2));
    }

    /// <summary>Normal expanded bounds inside <paramref name="area"/>: saved ones moved / shrunk to fit, or the default size centred.</summary>
    private static Rect Clamp(WindowBounds? saved, Rect area, double minWidth, double minHeight)
    {
        var width = Math.Clamp(saved?.Width ?? DefaultExpandedWidth, minWidth, area.Width);
        var height = Math.Clamp(saved?.Height ?? DefaultExpandedHeight, minHeight, area.Height);
        var onThisMonitor = saved is { } s && area.Contains(new Point(s.Left + 40, s.Top + 20));
        var left = onThisMonitor ? Math.Clamp(saved!.Left, area.Left, area.Right - width) : area.Left + ((area.Width - width) / 2);
        var top = onThisMonitor ? Math.Clamp(saved!.Top, area.Top, area.Bottom - height) : area.Top + ((area.Height - height) / 2);
        return new Rect(left, top, width, height);
    }

    private void ScheduleSave()
    {
        if (IsLoaded && !_applying)
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }
    }

    private void SaveBoundsNow()
    {
        _saveTimer.Stop();
        if (!IsLoaded || _applying || !_modeApplied)
        {
            return;
        }

        if (_expanded)
        {
            SaveExpanded();
        }
        else if (WindowState == WindowState.Normal && !double.IsNaN(Left))
        {
            _viewModel.SaveLauncherWindow(new WindowBounds(Left, Top, ActualWidth, ActualHeight));
        }
    }

    private void SaveExpanded()
    {
        if (WindowState == WindowState.Minimized)
        {
            return; // keep the last normal / maximized state
        }

        var maximized = WindowState == WindowState.Maximized;
        var normal = maximized ? RestoreBounds : new Rect(Left, Top, ActualWidth, ActualHeight);
        var bounds = normal.IsEmpty || normal.Width < 200 || double.IsInfinity(normal.Width)
            ? null
            : new WindowBounds(normal.Left, normal.Top, normal.Width, normal.Height);
        _viewModel.SaveExpandedWindow(bounds, maximized);
    }

    // ----- Native: work area of a monitor, maximize inside it, Windows 11 corners -----------------------------------

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        System.Windows.Interop.HwndSource.FromHwnd(handle)?.AddHook(WindowProc);
        var round = DwmRoundSmall;
        if (DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref round, sizeof(int)) == 0)
        {
            if (ApplyNativeBorder())
            {
                Shell.BorderThickness = new Thickness(0); // Windows 11 draws the border along the rounded edge
            }
        }

        Palette.Changed += (_, _) => ApplyNativeBorder(); // r5.3: the window border follows the theme
    }

    /// <summary>Windows 11 window border in the active theme's border colour (COLORREF 0x00BBGGRR).</summary>
    private bool ApplyNativeBorder()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        var c = Palette.Border.Color;
        var border = c.R | (c.G << 8) | (c.B << 16);
        return DwmSetWindowAttribute(handle, DwmBorderColor, ref border, sizeof(int)) == 0;
    }

    /// <summary>
    /// WM_GETMINMAXINFO: a borderless window would otherwise maximize over the taskbar (screen bounds). Maximized = the
    /// work area of the monitor the window is on; minimum tracking size = MinWidth / MinHeight at this DPI.
    /// </summary>
    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmGetMinMaxInfo = 0x0024;
        if (msg != WmGetMinMaxInfo)
        {
            return IntPtr.Zero;
        }

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return IntPtr.Zero;
        }

        var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<MinMaxInfo>(lParam);
        mmi.MaxPosition = new NativePoint { X = info.Work.Left - info.Monitor.Left, Y = info.Work.Top - info.Monitor.Top };
        mmi.MaxSize = new NativePoint { X = info.Work.Right - info.Work.Left, Y = info.Work.Bottom - info.Work.Top };
        if (System.Windows.PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
        {
            var min = target.TransformToDevice.Transform(new Point(MinWidth, MinHeight));
            mmi.MinTrackSize = new NativePoint { X = (int)Math.Ceiling(min.X), Y = (int)Math.Ceiling(min.Y) };
        }

        System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, fDeleteOld: true);
        handled = true;
        return IntPtr.Zero;
    }

    /// <summary>Work area (DIPs) of the monitor containing <paramref name="dip"/> (nearest), or the primary work area.</summary>
    private Rect WorkAreaNear(Point dip)
    {
        var source = System.Windows.PresentationSource.FromVisual(this);
        var toDevice = source?.CompositionTarget?.TransformToDevice ?? System.Windows.Media.Matrix.Identity;
        var toDip = source?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
        var device = toDevice.Transform(dip);
        var monitor = MonitorFromPoint(new NativePoint { X = (int)device.X, Y = (int)device.Y }, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return SystemParameters.WorkArea;
        }

        // Note: converted with this window's DPI; on a monitor with another scaling the window gets that monitor's DPI
        // once it is there (per-monitor aware), and WM_GETMINMAXINFO then sizes the maximized window natively.
        return new Rect(toDip.Transform(new Point(info.Work.Left, info.Work.Top)), toDip.Transform(new Point(info.Work.Right, info.Work.Bottom)));
    }

    private const int MonitorDefaultToNearest = 2;
    private const int MonitorDefaultToPrimary = 1;
    private const int SwShowNormal = 1;
    private const int SwShowMaximized = 3;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmRoundSmall = 3;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public NativePoint MinPosition;
        public NativePoint MaxPosition;
        public NativeRect NormalPosition;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(IntPtr hwnd, ref WindowPlacement placement);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, int flags);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
