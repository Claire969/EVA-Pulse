using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Data;
using System.Windows.Threading;
using EvaPulse.Presentation.IpConfig;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App;

/// <summary>
/// Floating window of one instrument (Phase 6.2.2: Access Point or IP Configuration instance; first used by IP). Independent of the dashboard (no owner): it stays visible when the
/// dashboard is minimised or hidden in the notification area. Custom chrome: the module header is the caption.
/// The module's Close (or Alt+F4) releases the instance; Dock returns it to the dashboard; Quit closes it without
/// releasing it (layout saved). The same view model is used docked and floating: no second probe, no second monitor.
/// </summary>
/// <remarks>
/// Height follows the content (SizeToContent=Height) and is re-fitted on expand / collapse; it never exceeds the work
/// area of the monitor the window is on (the content scrolls instead). Width is the user's and is persisted with the
/// position. Maximise is refused: a maximised module has no use and would hide the dashboard.
/// </remarks>
public partial class FloatingModuleWindow : Window
{
    private readonly HostedModule _viewModel;
    private readonly Action<HostedModule> _saveBounds;
    private readonly DispatcherTimer _saveTimer;

    /// <param name="viewModel">The module (same instance in every presentation).</param>
    /// <param name="saveBounds">Saves the module's one desktop placement (Phase 6.3.2-a1: no per-mode memory).</param>
    public FloatingModuleWindow(HostedModule viewModel, Action<HostedModule> saveBounds)
    {
        InitializeComponent();
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _saveBounds = saveBounds ?? throw new ArgumentNullException(nameof(saveBounds));
        DataContext = viewModel;
        ApplyDevTransparency();
        _saveTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => SaveBounds(), Dispatcher);
        _saveTimer.Stop();
        ApplySizing();
        Place(viewModel.Bounds);
        LocationChanged += (_, _) => { FitToWorkArea(); ScheduleSave(); };
        SizeChanged += (_, _) => { KeepContentHeight(); FitToWorkArea(); ScheduleSave(); };
        StateChanged += OnStateChanged;
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(FitToWorkArea, DispatcherPriority.Loaded);
        _viewModel.PropertyChanged += OnViewModelChanged;
        SourceInitialized += OnSourceInitialized;
        Palette.Changed += OnThemeChanged;
    }

    // ----- r5.4.1 chassis: native edge like the Pulse Dock, resize only on the module's resizable axes -----------------

    /// <summary>Modules preferring more than this width (DIPs) open at their preferred size (Space Shipyard).</summary>
    private const double WideModule = 900;

    /// <summary>Thickness of the resize band of WindowChrome (DIPs), inside the visible window.</summary>
    private const double ResizeBand = 5;

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(WindowProc);
        ApplyNativeEdge();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        UpdateDevSurface();
        ApplyNativeEdge();
    }

    // ----- r5.4.2-C developer-only transparency prototype (opaque unless EVA_PULSE_DEV_WINDOW_OPACITY is set) -----------

    private static readonly double? DevOpacity = DevTransparency.FromEnvironment();
    private double? _transparency;

    /// <summary>
    /// Prototype only, IP Navigator only: a layered window (<c>AllowsTransparency</c>, which WPF accepts only before the
    /// window is first shown and with <c>WindowStyle=None</c>) whose panel surface — the window-scoped <c>PanelBrush</c> —
    /// is drawn at the prototype opacity; text, fields, tiles and the edge stay opaque. No Window.Opacity, no theme key.
    /// </summary>
    private void ApplyDevTransparency()
    {
        if (DevOpacity is not { } opacity || _viewModel is not IpInstanceViewModel)
        {
            return;
        }

        _transparency = opacity;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        Edge.ToolTip = $"Developer transparency prototype ({DevTransparency.Variable}={opacity:0.##})";
        UpdateDevSurface();
    }

    private void UpdateDevSurface()
    {
        if (_transparency is not { } opacity)
        {
            return;
        }

        var surface = Application.Current?.Resources["PanelBrush"] as System.Windows.Media.SolidColorBrush;
        var colour = surface?.Color ?? System.Windows.Media.Colors.Black;
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)Math.Round(colour.A * opacity), colour.R, colour.G, colour.B));
        brush.Freeze();
        Resources["PanelBrush"] = brush; // scoped to this window: the Dock, the Workspace and other windows keep the theme's
    }

    /// <summary>
    /// Windows 11: small rounded corners and a 1 px border in the theme's border colour, drawn by DWM along the visible
    /// window (as for the Pulse Dock); the WPF edge is then not drawn (one edge only). Elsewhere the WPF edge stays.
    /// </summary>
    private void ApplyNativeEdge()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var round = DwmRoundSmall;
        var c = Palette.Border.Color;
        var border = c.R | (c.G << 8) | (c.B << 16);
        var native = DwmSetWindowAttribute(handle, DwmWindowCornerPreference, ref round, sizeof(int)) == 0
            && DwmSetWindowAttribute(handle, DwmBorderColor, ref border, sizeof(int)) == 0;
        Edge.BorderThickness = new Thickness(native && _transparency is null ? 0 : 1); // a layered window has no DWM border
    }

    /// <summary>
    /// A content-fit module (height follows its content: IP Navigator, WiFi Comms, Theme Gallery…) cannot be resized
    /// vertically by hand: the top and bottom resize bands become caption / client (the side corners stay horizontal
    /// resize), and any vertical sizing that still starts (system menu Size, keyboard) is held to the current height.
    /// </summary>
    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_viewModel.Sizing.StretchHeight)
        {
            return IntPtr.Zero;
        }

        if (message == WmNcHitTest && GetWindowRect(hwnd, out var rect))
        {
            var x = (short)((long)lParam & 0xFFFF);
            var y = (short)(((long)lParam >> 16) & 0xFFFF);
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            var bandX = (int)Math.Ceiling(ResizeBand * dpi.DpiScaleX);
            var bandY = (int)Math.Ceiling(ResizeBand * dpi.DpiScaleY);
            var top = y < rect.Top + bandY;
            var bottom = y >= rect.Bottom - bandY;
            if (top || bottom)
            {
                handled = true;
                return x < rect.Left + bandX ? (IntPtr)HtLeft
                    : x >= rect.Right - bandX ? (IntPtr)HtRight
                    : top ? (IntPtr)HtCaption : (IntPtr)HtClient;
            }
        }
        else if (message == WmSizing && wParam.ToInt64() is >= WmszTop and <= WmszBottomRight && GetWindowRect(hwnd, out var current))
        {
            var wanted = Marshal.PtrToStructure<NativeRect>(lParam);
            wanted.Top = current.Top;
            wanted.Bottom = current.Bottom;
            Marshal.StructureToPtr(wanted, lParam, false);
            handled = true;
            return (IntPtr)1;
        }

        return IntPtr.Zero;
    }

    private const int WmNcHitTest = 0x0084;
    private const int WmSizing = 0x0214;
    private const long WmszTop = 3;
    private const long WmszBottomRight = 8;
    private const int HtClient = 1;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int DwmWindowCornerPreference = 33;
    private const int DwmBorderColor = 34;
    private const int DwmRoundSmall = 3;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    /// <summary>
    /// Phase 6.2.1: shows, restores (if minimised) and activates this window at its last valid position. The size, the
    /// view model, the draft and Pin (Topmost) are left as they are. If the position is no longer on any screen
    /// (monitor removed), the window is centred on the primary work area. Windows may still refuse the foreground when
    /// another application owns it; it then flashes the taskbar button instead (OS rule, not forced).
    /// </summary>
    public void BringToFront()
    {
        if (_closed)
        {
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (ActualWidth > 0 && !IsVisibleOnScreens(new WindowBounds(Left, Top, ActualWidth, Math.Max(ActualHeight, 100))))
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + Math.Max(0, (area.Width - ActualWidth) / 2);
            Top = area.Top + Math.Max(0, (area.Height - ActualHeight) / 2);
        }

        FitToWorkArea();
        Activate();
        if (Keyboard.FocusedElement is not DependencyObject focused || GetWindow(focused) != this)
        {
            MoveFocus(new TraversalRequest(FocusNavigationDirection.First)); // ready for the keyboard too
        }
    }

    private bool _closed;

    /// <summary>
    /// Phase 6.3.2-a1 Hide (not Close): the bounds are saved, then the same window (HWND, view, draft, pin) is hidden.
    /// </summary>
    public void HideKeepingPlace()
    {
        _saveTimer.Stop();
        if (WindowState == WindowState.Normal && IsLoaded && IsVisible && ActualWidth > 0)
        {
            // Last on-screen geometry (a move less than a second ago included), before the window disappears.
            _viewModel.Bounds = new WindowBounds(Left, Top, ActualWidth, ActualHeight);
            _saveBounds(_viewModel);
        }

        Hide();
    }

    /// <summary>Phase 6.3.2-a1 Show again: the same window where it was, without taking the focus (explicit actions activate).</summary>
    public void ShowKeepingPlace()
    {
        if (_closed)
        {
            return;
        }

        Show();
        FitToWorkArea();
    }

    /// <summary>Closed by code (dock, quit): the instance is not released.</summary>
    public bool ClosingByCode { get; set; }

    /// <summary>
    /// Phase 6.2.2: the window follows the module's Minimize (header, Launcher, tray) and the module follows Windows'
    /// own minimise / restore (taskbar, Win+Down). Maximise is refused as before.
    /// </summary>
    public void ApplyMinimized()
    {
        var wanted = _viewModel.IsMinimized ? WindowState.Minimized : WindowState.Normal;
        if (WindowState != wanted)
        {
            WindowState = wanted;
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (!IsVisible || !_viewModel.IsWindowed)
        {
            return; // being hidden or docked: a late state change never rewrites the presentation
        }

        switch (WindowState)
        {
            case WindowState.Maximized:
                WindowState = WindowState.Normal;
                break;
            case WindowState.Minimized:
                _viewModel.IsMinimized = true;
                break;
            default:
                _viewModel.IsMinimized = false;
                break;
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 6.5-m3: a module whose sizing policy depends on its mode (Pulsator: Simple content-fit / Advanced stretch).
        if (e.PropertyName == nameof(HostedModule.Sizing))
        {
            ReapplySizing();
            return;
        }

        // IP details, or r5.2 Simple ⇄ Advanced: a content-fit window fits its new content (a stretch one keeps its size).
        if (e.PropertyName is "IsExpanded" || (e.PropertyName == nameof(HostedModule.PresentationMode) && !_viewModel.Sizing.StretchHeight))
        {
            // Expand / collapse: fit the height to the new content again (a manual resize had switched it off).
            SizeToContent = SizeToContent.Height;
            Dispatcher.InvokeAsync(FitToWorkArea, DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// 6.5-m3: the module changed its policy at run time (Simple ⇄ Advanced): stretch → content-fit returns to its
    /// content height and compact width; content-fit → stretch keeps the window and lets the content fill it.
    /// </summary>
    private void ReapplySizing()
    {
        var sizing = _viewModel.Sizing;
        BindingOperations.ClearBinding(Body, MinHeightProperty);
        Body.MinHeight = 0;
        MaxWidth = double.PositiveInfinity;
        MinHeight = 120;
        MinWidth = sizing.MinWindowWidth ?? ChassisMinWidth;
        ApplySizing();
        if (sizing.StretchHeight)
        {
            SizeToContent = SizeToContent.Manual;
            Height = Math.Min(Math.Max(ActualHeight, _viewModel.Metrics.PreferredHeight), SystemParameters.WorkArea.Height);
            Width = Math.Max(ActualWidth, _viewModel.Metrics.PreferredWidth);
        }
        else
        {
            Width = Math.Min(ActualWidth, MaxWidth);
            SizeToContent = SizeToContent.Height;
        }

        Dispatcher.InvokeAsync(FitToWorkArea, DispatcherPriority.Loaded);
    }

    private const double ChassisMinWidth = 320;

    /// <summary>r5.1 (UX-02): the module's per-axis policy — useful maximum width; content-fit or stretch height.</summary>
    private void ApplySizing()
    {
        var sizing = _viewModel.Sizing;
        if (sizing.MinWindowWidth is { } floor)
        {
            MinWidth = floor; // 6.5-m3: a compact module (Simple Pulsator) may be narrower than the chassis default
        }

        if (sizing.MaxContentWidth is { } cap)
        {
            // r5.4.1: the window is exactly as wide as its content may be (the old +24 frame left empty side bands).
            MaxWidth = Math.Max(MinWidth, cap + ContentFrameWidth);
        }

        // r5.4.1: a module that prefers more room than the default width (Space Shipyard's three columns) opens at it;
        // the saved width wins when there is one, and the monitor's work area caps both.
        if (_viewModel.Metrics.PreferredWidth > WideModule)
        {
            Width = Math.Min(_viewModel.Metrics.PreferredWidth, SystemParameters.WorkArea.Width);
        }

        if (sizing.StretchHeight && _viewModel.Metrics.PreferredWidth > WideModule && _viewModel.Metrics.PreferredHeight > 0)
        {
            SizeToContent = SizeToContent.Manual;
            Height = Math.Min(_viewModel.Metrics.PreferredHeight, SystemParameters.WorkArea.Height);
        }

        if (sizing.StretchHeight)
        {
            MinHeight = Math.Max(MinHeight, _viewModel.Metrics.MinHeight);

            // r5.4.2 (Kura's tall Pulsator): the module fills the window's height — its own stretch part (chart, panes)
            // takes the room — and scrolls inside only when the window is lower than its content. Before, the host's
            // ScrollViewer measured it with infinite height: it kept its natural height and the window background
            // showed below it.
            Body.SetBinding(MinHeightProperty, new System.Windows.Data.Binding(nameof(System.Windows.Controls.ScrollViewer.ViewportHeight)) { Source = Scroller });
        }

        // r5.4.2: never narrower than the module's useful minimum (the content is not scrolled across: below it, the right
        // side of the header was cut off), within the monitor's work area.
        MinWidth = sizing.MinWindowWidth is { } compact
            ? Math.Min(compact, SystemParameters.WorkArea.Width)
            : DetachedWindowFit.MinWidth(MinWidth, _viewModel.Metrics, ContentFrameWidth, SystemParameters.WorkArea.Width);
    }

    /// <summary>
    /// r5.4.1: the window adds no frame around a module's view (WindowStyle None; the 1 px edge, when WPF draws it, is
    /// inside the cap). Was 24 (a frame that does not exist), which produced the empty bands beside capped modules.
    /// </summary>
    private const double ContentFrameWidth = 2;

    /// <summary>
    /// r5.1 (BUG-05): a content-fit module's height snaps back to its content after a manual resize (WPF switches
    /// SizeToContent off when the user drags an edge): no empty backdrop below it, no clipping. Deferred, so it never
    /// re-enters the layout pass; a change that keeps SizeToContent on does nothing (no loop).
    /// </summary>
    private void KeepContentHeight()
    {
        if (_viewModel.Sizing.StretchHeight || SizeToContent == SizeToContent.Height || WindowState != WindowState.Normal || _refitPending)
        {
            return;
        }

        _refitPending = true;
        Dispatcher.InvokeAsync(() =>
        {
            _refitPending = false;
            if (!_closed && WindowState == WindowState.Normal)
            {
                SizeToContent = SizeToContent.Height;
                FitToWorkArea();
            }
        }, DispatcherPriority.Loaded);
    }

    private bool _refitPending;

    /// <summary>Restores the saved position and width only if they are still on a visible screen (monitor removed, DPI change).</summary>
    private void Place(WindowBounds? bounds)
    {
        if (bounds is { } b && IsVisibleOnScreens(b))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = b.Left;
            Top = b.Top;
            // r5.4.2: saved sizes are normalized (a too-narrow or too-tall saved Pulsator came back clipped)
            var (width, height) = DetachedWindowFit.Restore(b, _viewModel.Sizing, MinWidth, MaxWidth, MinHeight, SystemParameters.WorkArea.Height);
            Width = width;
            if (height is { } h)
            {
                SizeToContent = SizeToContent.Manual; // r5.1: a stretch-height module keeps the height the user gave it
                Height = h;
            }
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            OpenAtPreferredSize();
        }
    }

    /// <summary>
    /// 6.5-m3.2: a stretch module that asks for it opens at its preferred size (within the work area) when there is no
    /// saved geometry — the Advanced Pulsator's chart gets ~200–260 DIP instead of its 60 DIP minimum.
    /// </summary>
    private void OpenAtPreferredSize()
    {
        var sizing = _viewModel.Sizing;
        var metrics = _viewModel.Metrics;
        if (!sizing.StretchHeight || !sizing.OpenAtPreferredSize || metrics.PreferredWidth <= 0 || metrics.PreferredHeight <= 0)
        {
            return;
        }

        SizeToContent = SizeToContent.Manual;
        Width = Math.Clamp(metrics.PreferredWidth, MinWidth, Math.Max(MinWidth, Math.Min(MaxWidth, SystemParameters.WorkArea.Width)));
        Height = Math.Clamp(metrics.PreferredHeight, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
    }

    /// <summary>At least 120 × 60 DIPs of the window must be inside the virtual screen (all monitors).</summary>
    internal static bool IsVisibleOnScreens(WindowBounds b)
    {
        var left = Math.Max(b.Left, SystemParameters.VirtualScreenLeft);
        var top = Math.Max(b.Top, SystemParameters.VirtualScreenTop);
        var right = Math.Min(b.Left + b.Width, SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth);
        var bottom = Math.Min(b.Top + b.Height, SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight);
        return right - left >= 120 && bottom - top >= 60 && b.Width >= 200 && b.Height >= 100;
    }

    private bool _fitting;

    /// <summary>Caps the height at the current monitor's work area and pulls the window back inside it vertically.</summary>
    private void FitToWorkArea()
    {
        if (_fitting || !IsLoaded || WindowState != WindowState.Normal || WorkArea() is not { } area)
        {
            return;
        }

        _fitting = true;
        try
        {
            MaxHeight = Math.Max(MinHeight, area.Height);
            if (ActualWidth > area.Width)
            {
                Width = Math.Max(MinWidth, area.Width); // r5.4.1: never wider than the monitor's work area either
            }

            if (Left < area.Left || Left + ActualWidth > area.Right)
            {
                Left = Math.Max(area.Left, Math.Min(Left, area.Right - Math.Min(ActualWidth, area.Width)));
            }
            if (ActualHeight > 0 && Top + ActualHeight > area.Bottom)
            {
                Top = Math.Max(area.Top, area.Bottom - ActualHeight);
            }

            if (Top < area.Top)
            {
                Top = area.Top;
            }
        }
        finally
        {
            _fitting = false;
        }
    }

    /// <summary>Work area (taskbar excluded) of the monitor nearest to this window, in DIPs.</summary>
    private Rect? WorkArea()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var source = PresentationSource.FromVisual(this);
        if (handle == IntPtr.Zero || source?.CompositionTarget is null)
        {
            return null;
        }

        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return SystemParameters.WorkArea;
        }

        var toDip = source.CompositionTarget.TransformFromDevice;
        var topLeft = toDip.Transform(new Point(info.Work.Left, info.Work.Top));
        var bottomRight = toDip.Transform(new Point(info.Work.Right, info.Work.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    private void ScheduleSave()
    {
        if (IsLoaded && WindowState == WindowState.Normal)
        {
            _saveTimer.Stop();
            _saveTimer.Start();
        }
    }

    private void SaveBounds()
    {
        _saveTimer.Stop();
        // Late geometry guard: only a shown, normal window of a widget still in a window writes its placement.
        if (WindowState == WindowState.Normal && IsLoaded && IsVisible && _viewModel.IsWindowed && ActualWidth > 0)
        {
            _viewModel.Bounds = new WindowBounds(Left, Top, ActualWidth, ActualHeight);
            _saveBounds(_viewModel);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _saveTimer.Stop();
        if (WindowState == WindowState.Normal && IsLoaded && IsVisible && ActualWidth > 0)
        {
            _viewModel.Bounds = new WindowBounds(Left, Top, ActualWidth, ActualHeight); // last on-screen geometry (dock, quit)
            _saveBounds(_viewModel);
        }

        if (!ClosingByCode && Application.Current is App { IsQuitting: false })
        {
            // Alt+F4 = the module's Close, with its safeguards (running change, unsaved draft). The window host closes
            // this window only if the module is actually closed.
            e.Cancel = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(_viewModel.RequestClose));
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _saveTimer.Stop();
        _viewModel.PropertyChanged -= OnViewModelChanged;
        Palette.Changed -= OnThemeChanged;
        base.OnClosed(e);
    }

    private const int MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public int Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
