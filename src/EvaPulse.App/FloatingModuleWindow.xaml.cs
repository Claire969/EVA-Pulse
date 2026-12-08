using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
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
        _saveTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => SaveBounds(), Dispatcher);
        _saveTimer.Stop();
        ApplySizing();
        Place(viewModel.Bounds);
        LocationChanged += (_, _) => { FitToWorkArea(); ScheduleSave(); };
        SizeChanged += (_, _) => { KeepContentHeight(); FitToWorkArea(); ScheduleSave(); };
        StateChanged += OnStateChanged;
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(FitToWorkArea, DispatcherPriority.Loaded);
        _viewModel.PropertyChanged += OnViewModelChanged;
    }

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
        // IP details, or r5.2 Simple ⇄ Advanced: a content-fit window fits its new content (a stretch one keeps its size).
        if (e.PropertyName is "IsExpanded" || (e.PropertyName == nameof(HostedModule.PresentationMode) && !_viewModel.Sizing.StretchHeight))
        {
            // Expand / collapse: fit the height to the new content again (a manual resize had switched it off).
            SizeToContent = SizeToContent.Height;
            Dispatcher.InvokeAsync(FitToWorkArea, DispatcherPriority.Loaded);
        }
    }

    /// <summary>r5.1 (UX-02): the module's per-axis policy — useful maximum width; content-fit or stretch height.</summary>
    private void ApplySizing()
    {
        var sizing = _viewModel.Sizing;
        if (sizing.MaxContentWidth is { } cap)
        {
            MaxWidth = Math.Max(MinWidth, cap + ContentFrameWidth);
        }

        if (sizing.StretchHeight)
        {
            MinHeight = Math.Max(MinHeight, _viewModel.Metrics.MinHeight);
        }
    }

    /// <summary>Window frame and the content scroll bar around a module's view (DIPs).</summary>
    private const double ContentFrameWidth = 24;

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
            Width = Math.Clamp(b.Width, MinWidth, Math.Max(MinWidth, MaxWidth));
            if (_viewModel.Sizing.StretchHeight && b.Height >= MinHeight)
            {
                SizeToContent = SizeToContent.Manual; // r5.1: a stretch-height module keeps the height the user gave it
                Height = b.Height;
            }
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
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
