using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using EvaPulse.Presentation.IpConfig;

namespace EvaPulse.App;

/// <summary>
/// r5.4.4 — the Configuration Overlay window: opaque, themed, owned by the window that shows its IP Navigator (so it is
/// never globally topmost, has no taskbar button, minimizes with its owner and stays above it). Escape / × cancel;
/// an outside click does nothing (the draft is never silently discarded, nothing is applied).
/// </summary>
public partial class ConfigurationOverlayWindow : Window
{
    public ConfigurationOverlayWindow(ConfigurationOverlayViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        PreviewKeyDown += OnKeyDown;
        Loaded += OnLoaded;
    }

    public ConfigurationOverlayViewModel ViewModel => (ConfigurationOverlayViewModel)DataContext;

    /// <summary>Side it opened on (for the short deployment animation).</summary>
    public OverlaySide Side { get; set; }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (ViewModel.CancelCommand.CanExecute(null))
            {
                ViewModel.CancelCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Keyboard: start on the non-destructive action (Check), else Apply; Force Apply is never the default.
        var first = CheckButton.IsVisible && CheckButton.IsEnabled ? CheckButton : ApplyButton.IsVisible && ApplyButton.IsEnabled ? ApplyButton : null;
        if (first is not null)
        {
            first.Focus();
        }

        if (!SystemParameters.ClientAreaAnimation)
        {
            return; // reduced motion: no animation
        }

        var duration = new Duration(TimeSpan.FromMilliseconds(140));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        var (from, property) = Side switch
        {
            OverlaySide.Right => (-8d, TranslateTransform.XProperty),
            OverlaySide.Left => (8d, TranslateTransform.XProperty),
            _ => (-8d, TranslateTransform.YProperty),
        };
        Slide.BeginAnimation(property, new DoubleAnimation(from, 0, duration) { EasingFunction = ease });
    }
}

/// <summary>
/// r5.4.4 — hosts at most one Configuration Overlay, anchored to the IP Navigator view that asked. It takes no layout
/// space (separate owned window), follows the anchor (move, resize, dock / detach re-anchor, monitor / DPI change),
/// hides with it, and closes without writing when it cannot be re-attached.
/// </summary>
internal static class ConfigurationOverlayHost
{
    private static ConfigurationOverlayWindow? _window;
    private static ConfigurationOverlayViewModel? _overlay;
    private static FrameworkElement? _anchor;
    private static Window? _owner;
    private static DispatcherTimer? _orphan;
    private static Rect _lastAnchor = Rect.Empty;

    /// <summary>Shows <paramref name="overlay"/> beside <paramref name="anchor"/>; false when the anchor is not visible.</summary>
    public static bool Show(FrameworkElement anchor, ConfigurationOverlayViewModel overlay)
    {
        if (!anchor.IsVisible || PresentationSource.FromVisual(anchor) is null)
        {
            return false;
        }

        if (_overlay is { } previous && !ReferenceEquals(previous, overlay))
        {
            previous.Dismiss(); // one active overlay: the other instance keeps its own draft
        }

        _overlay = overlay;
        overlay.CloseRequested += OnOverlayClosed;
        overlay.Completed += OnOverlayCompleted;
        _window = new ConfigurationOverlayWindow(overlay);
        // r5.4.4 (Kura): the content (inside the scroller) changes size when Check rows, errors or details appear; the
        // window is then re-sized to it explicitly — SizeToContent alone did not grow the shown window on Windows.
        _window.Body.SizeChanged += OnOverlaySizeChanged;
        Attach(anchor);
        return true;
    }

    /// <summary>Another view of the same instance became visible (dock / detach): the overlay follows it.</summary>
    public static void Reanchor(FrameworkElement anchor, ConfigurationOverlayViewModel overlay)
    {
        if (ReferenceEquals(overlay, _overlay) && _window is not null && !ReferenceEquals(anchor, _anchor) && anchor.IsVisible)
        {
            Attach(anchor);
        }
    }

    private static void Attach(FrameworkElement anchor)
    {
        Detach();
        _anchor = anchor;
        _owner = Window.GetWindow(anchor);
        _orphan?.Stop();
        _lastAnchor = Rect.Empty;
        if (_window is null)
        {
            return;
        }

        if (_owner is not null && !ReferenceEquals(_window.Owner, _owner) && _owner.IsLoaded)
        {
            _window.Owner = _owner;
        }

        anchor.LayoutUpdated += OnAnchorLayout;
        anchor.IsVisibleChanged += OnAnchorVisibility;
        anchor.Unloaded += OnAnchorUnloaded;
        if (_owner is not null)
        {
            _owner.LocationChanged += OnOwnerMoved;
            _owner.SizeChanged += OnOwnerMoved;
            _owner.DpiChanged += OnOwnerDpi;
            _owner.IsVisibleChanged += OnAnchorVisibility;
            _owner.Closed += OnOwnerClosed;
        }

        Reposition(force: true);
        if (anchor.IsVisible && !_window.IsVisible)
        {
            _window.Show();
        }
    }

    private static void Detach()
    {
        if (_anchor is { } anchor)
        {
            anchor.LayoutUpdated -= OnAnchorLayout;
            anchor.IsVisibleChanged -= OnAnchorVisibility;
            anchor.Unloaded -= OnAnchorUnloaded;
        }

        if (_owner is { } owner)
        {
            owner.LocationChanged -= OnOwnerMoved;
            owner.SizeChanged -= OnOwnerMoved;
            owner.DpiChanged -= OnOwnerDpi;
            owner.IsVisibleChanged -= OnAnchorVisibility;
            owner.Closed -= OnOwnerClosed;
        }

        _anchor = null;
        _owner = null;
    }

    private static void OnAnchorLayout(object? sender, EventArgs e) => Reposition(force: false);

    // The window keeps its place and grows downward; it only moves up if it would pass the bottom of the screen.
    private static void OnOverlaySizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged)
        {
            Reposition(force: true);
        }
    }

    private static void OnOwnerMoved(object? sender, EventArgs e) => Reposition(force: true);

    private static void OnOwnerDpi(object sender, DpiChangedEventArgs e) => Reposition(force: true);

    private static void OnAnchorVisibility(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_window is null || _anchor is null)
        {
            return;
        }

        if (_anchor.IsVisible && _owner?.IsVisible != false)
        {
            Reposition(force: true);
            _window.Show();
        }
        else
        {
            _window.Hide(); // hidden with its owner / zone; nothing is applied or discarded
        }
    }

    private static void OnAnchorUnloaded(object sender, RoutedEventArgs e)
    {
        _window?.Hide();
        // Dock / detach recreates the view elsewhere: give it a moment to re-anchor, otherwise close without writing.
        _orphan ??= new DispatcherTimer(TimeSpan.FromSeconds(1.5), DispatcherPriority.Background, (_, _) =>
        {
            _orphan!.Stop();
            if (_anchor is null || !_anchor.IsLoaded)
            {
                _overlay?.Dismiss();
            }
        }, Dispatcher.CurrentDispatcher);
        _orphan.Stop();
        _orphan.Start();
    }

    private static void OnOwnerClosed(object? sender, EventArgs e) => _overlay?.Dismiss();

    private static void OnOverlayCompleted(object? sender, bool applied) => Close();

    private static void OnOverlayClosed(object? sender, EventArgs e) => Close();

    private static void Close()
    {
        _orphan?.Stop();
        Detach();
        if (_overlay is { } overlay)
        {
            overlay.CloseRequested -= OnOverlayClosed;
            overlay.Completed -= OnOverlayCompleted;
        }

        _overlay = null;
        var window = _window;
        _window = null;
        window?.Close();
        if (window?.Owner is { IsVisible: true } owner)
        {
            owner.Activate(); // focus goes back to the module's window
        }
    }

    /// <summary>Right, left, below, else over the anchor — inside the anchor's monitor work area (DIPs of the anchor).</summary>
    private static void Reposition(bool force)
    {
        if (_window is null || _anchor is not { IsVisible: true } anchor || PresentationSource.FromVisual(anchor)?.CompositionTarget is not { } target)
        {
            return;
        }

        var fromDevice = target.TransformFromDevice;
        var a = anchor.PointToScreen(new Point(0, 0));
        var b = anchor.PointToScreen(new Point(anchor.ActualWidth, anchor.ActualHeight));
        var rect = new Rect(fromDevice.Transform(a), fromDevice.Transform(b));
        if (!force && rect == _lastAnchor)
        {
            return;
        }

        _lastAnchor = rect;
        var work = WorkArea(a, fromDevice) ?? SystemParameters.WorkArea;
        if (_window.Content is UIElement content)
        {
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        var size = _window.Content is UIElement measured ? measured.DesiredSize : new Size(_window.ActualWidth, _window.ActualHeight);
        var (bounds, side) = OverlayPlacement.Compute(
            new WindowBounds(rect.Left, rect.Top, rect.Width, rect.Height), size.Width, size.Height,
            new WindowBounds(work.Left, work.Top, work.Width, work.Height));
        _window.Side = side;
        // Explicit size from the content's own desired size (never capped at the opening height): the window grows to
        // fit, up to the work area height; only content taller than the screen itself scrolls inside.
        _window.SizeToContent = SizeToContent.Manual;
        _window.MaxHeight = work.Height;
        _window.Width = Math.Ceiling(bounds.Width);
        _window.Height = Math.Ceiling(bounds.Height);
        // No scroll bar unless the content is taller than the screen: a sub-pixel rounding (DPI) or a re-layout on click
        // must not make one appear (Kura's re-test).
        _window.Scroller.VerticalScrollBarVisibility = size.Height > work.Height
            ? System.Windows.Controls.ScrollBarVisibility.Auto
            : System.Windows.Controls.ScrollBarVisibility.Disabled;
        _window.Left = bounds.Left;
        _window.Top = bounds.Top;
    }

    private static Rect? WorkArea(Point pixels, Matrix fromDevice)
    {
        var monitor = MonitorFromPoint(new NativePoint { X = (int)pixels.X, Y = (int)pixels.Y }, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
        {
            return null;
        }

        return new Rect(fromDevice.Transform(new Point(info.Work.Left, info.Work.Top)), fromDevice.Transform(new Point(info.Work.Right, info.Work.Bottom)));
    }

    private const int MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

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
    private static extern IntPtr MonitorFromPoint(NativePoint point, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
