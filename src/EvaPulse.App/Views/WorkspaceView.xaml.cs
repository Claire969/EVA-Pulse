using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App.Views;

/// <summary>
/// Phase 6.3 Dynamic Workspace: zones laid out by shares (<see cref="Controls.ShareCanvas"/>), separator handles, the
/// pencil drawing surface and drop targets. Geometry and rules live in <see cref="DockTopology"/> /
/// <see cref="WorkspaceViewModel"/>; this view only converts pixels to shares and back.
/// </summary>
public partial class WorkspaceView : UserControl
{
    /// <summary>Distance (pixels) within which a stroke end snaps to an edge or a separator.</summary>
    private const double SnapPixels = 16;

    private Point? _strokeStart;

    public WorkspaceView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) =>
        {
            AccessPointModuleView.DraggingChanged += OnDraggingChanged;
            DockTargets.Register(this);
            UpdateMinimumSize();
        };
        Unloaded += (_, _) =>
        {
            AccessPointModuleView.DraggingChanged -= OnDraggingChanged;
            DockTargets.Unregister(this);
        };
        PreviewKeyDown += OnPreviewKeyDown;
        Area.SizeChanged += (_, _) =>
        {
            ViewModel?.SetAreaSize(Area.ActualWidth, Area.ActualHeight);
            ShowJunctions(); // markers follow the area size
        };
    }

    private WorkspaceViewModel? ViewModel => DataContext as WorkspaceViewModel;

    private void OnDraggingChanged(object? sender, bool dragging)
    {
        if (ViewModel is { } vm)
        {
            vm.IsPlacing = dragging;
            if (!dragging)
            {
                vm.HighlightZone(null);
            }
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is WorkspaceViewModel old)
        {
            old.PropertyChanged -= OnViewModelChanged;
        }

        if (e.NewValue is WorkspaceViewModel vm)
        {
            vm.PropertyChanged += OnViewModelChanged;
            UpdateMinimumSize();
            ShowJunctions();
        }
    }

    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(WorkspaceViewModel.Topology):
            case nameof(WorkspaceViewModel.RequiredAreaSize):
                UpdateMinimumSize();
                break;
            case nameof(WorkspaceViewModel.Ghost):
                ShowGhost();
                break;
            case nameof(WorkspaceViewModel.DrawPreview):
                ShowStroke();
                break;
            case nameof(WorkspaceViewModel.Junctions):
            case nameof(WorkspaceViewModel.Crossings):
                ShowJunctions();
                break;
        }
    }

    // ----- Phase 6.3.2-a1: aligned junction markers (weld / split) ------------------------------------------------

    /// <summary>One focusable marker per aligned junction (Edit layout): click / Enter / Space / menu key opens its menu.</summary>
    private void ShowJunctions()
    {
        JunctionLayer.Children.Clear();
        if (ViewModel is not { } vm || Area.ActualWidth <= 0 || Area.ActualHeight <= 0)
        {
            return;
        }

        foreach (var junction in vm.Junctions)
        {
            var item = new MenuItem { Header = junction.ActionLabel };
            var target = junction;
            item.Click += (_, _) => ViewModel?.ReorientJunction(target);
            var menu = new ContextMenu();
            menu.Items.Add(item);
            menu.Items.Add(new MenuItem { Header = junction.SplitLabel, IsEnabled = false, ToolTip = "Same change, seen from the other separator." });
            AddMarker(menu, junction.X, junction.Y, "Junction: " + junction.ActionLabel + ". Zones and widgets do not move; Undo restores it.");
        }

        ShowCrossings(vm);
    }

    /// <summary>Plain crossings: the marker's menu splits either separator there (the other stays continuous).</summary>
    private void ShowCrossings(WorkspaceViewModel vm)
    {
        foreach (var crossing in vm.Crossings)
        {
            var menu = new ContextMenu();
            foreach (var axis in new[] { SeparatorAxis.Vertical, SeparatorAxis.Horizontal })
            {
                var item = new MenuItem { Header = axis == SeparatorAxis.Vertical ? "Split the _vertical separator here" : "Split the _horizontal separator here" };
                var target = crossing;
                var which = axis;
                item.Click += (_, _) => ViewModel?.SplitAtCrossing(target, which);
                menu.Items.Add(item);
            }

            AddMarker(menu, crossing.X, crossing.Y, "Crossing: split the vertical or the horizontal separator here. Zones and widgets do not move; Undo restores it.");
        }
    }

    private void AddMarker(ContextMenu menu, double x, double y, string help)
    {
        var marker = new Button
        {
            Width = 16,
            Height = 16,
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = help,
            ContextMenu = menu,
            Template = MarkerTemplate(),
        };
        System.Windows.Automation.AutomationProperties.SetName(marker, help);
        marker.Click += (_, _) =>
        {
            menu.PlacementTarget = marker;
            menu.IsOpen = true; // keyboard: Enter / Space open it too (Button click)
        };
        Canvas.SetLeft(marker, (x * Area.ActualWidth) - 8);
        Canvas.SetTop(marker, (y * Area.ActualHeight) - 8);
        JunctionLayer.Children.Add(marker);
    }

    private ControlTemplate? _markerTemplate;

    private ControlTemplate MarkerTemplate()
    {
        if (_markerTemplate is not null)
        {
            return _markerTemplate;
        }

        var ring = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse));
        ring.SetValue(System.Windows.Shapes.Shape.StrokeProperty, FindResource("CyanBrush"));
        ring.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 2.0);
        ring.SetValue(System.Windows.Shapes.Shape.FillProperty, FindResource("PanelBrush"));
        _markerTemplate = new ControlTemplate(typeof(Button)) { VisualTree = ring };
        return _markerTemplate;
    }

    /// <summary>
    /// Phase 6.3.1: small screens / high DPI — the area never gets smaller than what every zone's content needs at the
    /// current shares (zones are never removed or squeezed because of a resize); the whole workspace scrolls instead,
    /// with dark scroll bars and an explicit note.
    /// </summary>
    private void UpdateMinimumSize()
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        // r5.1 (BUG-06): only the width keeps a content minimum (horizontal clipping is never acceptable). The height
        // follows the viewport: content that does not fit scrolls inside its zone, and a zone that needs more first
        // borrows from an adjacent empty zone (WorkspaceViewModel local adaptation) — the whole area never grows because
        // a widget's details were opened.
        // r5.4 (bounded Workspace): the area is exactly the visible viewport, whatever the content needs; zones too narrow
        // for their modules scroll inside (ZoneScroll), and local adaptation borrows from adjacent empty zones first.
        Area.MinWidth = 0;
        Area.MinHeight = 0;
        vm.SetAreaSize(Area.ActualWidth, Area.ActualHeight);
    }

    /// <summary>Drag ghost: cyan = where it goes; amber = blocked at its limit; green = merge; red = merge refused.</summary>
    private void ShowGhost()
    {
        if (ViewModel?.Ghost is not { } g || Area.ActualWidth <= 0)
        {
            GhostLine.Visibility = Visibility.Collapsed;
            GhostPartner.Visibility = Visibility.Collapsed;
            GhostJunction.Visibility = Visibility.Collapsed;
            return;
        }

        var thickness = g.Merge ? 4.0 : 2.0;
        double w = Area.ActualWidth, h = Area.ActualHeight;
        if (g.IsHorizontal)
        {
            Canvas.SetLeft(GhostLine, g.Start * w);
            Canvas.SetTop(GhostLine, (g.Position * h) - (thickness / 2));
            GhostLine.Width = Math.Max(1, (g.End - g.Start) * w);
            GhostLine.Height = thickness;
        }
        else
        {
            Canvas.SetLeft(GhostLine, (g.Position * w) - (thickness / 2));
            Canvas.SetTop(GhostLine, g.Start * h);
            GhostLine.Width = thickness;
            GhostLine.Height = Math.Max(1, (g.End - g.Start) * h);
        }

        var key = g.Merge ? (g.Blocked ? "ErrorBrush" : "GreenBrush") : (g.Blocked ? "WarningBrush" : "CyanBrush");
        GhostLine.Fill = (Brush)FindResource(key);
        GhostLine.Visibility = Visibility.Visible;
        ShowAlignment(g, w, h);
    }

    /// <summary>Phase 6.3.2-a1: alignment cue — the partner segment across the junction and a ring on the junction.</summary>
    private void ShowAlignment(SeparatorGhost g, double w, double h)
    {
        if (g.Junction is not { } junction || ViewModel is not { } vm)
        {
            GhostPartner.Visibility = Visibility.Collapsed;
            GhostJunction.Visibility = Visibility.Collapsed;
            return;
        }

        // The partner is the junction segment that is not the dragged one (the ghost carries the dragged span).
        var partner = vm.Topology.Segments().FirstOrDefault(s =>
            (s.Separator.Id == junction.LowId || s.Separator.Id == junction.HighId)
            && (Math.Abs(s.Start - g.Start) > 1e-6 || Math.Abs(s.End - g.End) > 1e-6));
        if (partner is not null)
        {
            if (g.IsHorizontal)
            {
                Canvas.SetLeft(GhostPartner, partner.Start * w);
                Canvas.SetTop(GhostPartner, (g.Position * h) - 1);
                GhostPartner.Width = Math.Max(1, (partner.End - partner.Start) * w);
                GhostPartner.Height = 2;
            }
            else
            {
                Canvas.SetLeft(GhostPartner, (g.Position * w) - 1);
                Canvas.SetTop(GhostPartner, partner.Start * h);
                GhostPartner.Width = 2;
                GhostPartner.Height = Math.Max(1, (partner.End - partner.Start) * h);
            }

            GhostPartner.Visibility = Visibility.Visible;
        }

        Canvas.SetLeft(GhostJunction, (junction.X * w) - 7);
        Canvas.SetTop(GhostJunction, (junction.Y * h) - 7);
        GhostJunction.Visibility = Visibility.Visible;
    }

    // ----- Shares <-> pixels ----------------------------------------------------------------------------------

    private Point ToShare(Point pixel) => new(
        Area.ActualWidth > 0 ? Math.Clamp(pixel.X / Area.ActualWidth, 0, 1) : 0,
        Area.ActualHeight > 0 ? Math.Clamp(pixel.Y / Area.ActualHeight, 0, 1) : 0);

    private double ToleranceX => Area.ActualWidth > 0 ? SnapPixels / Area.ActualWidth : 0.02;

    private double ToleranceY => Area.ActualHeight > 0 ? SnapPixels / Area.ActualHeight : 0.02;

    /// <summary>Zone under a screen point (device pixels) when the workspace is visible, for drags from other windows.</summary>
    internal DockZone? ZoneAtScreen(Point screenPixels)
    {
        if (ViewModel is not { ZonesVisible: true } vm || !Area.IsVisible || PresentationSource.FromVisual(Area) is null)
        {
            return null;
        }

        var local = Area.PointFromScreen(screenPixels);
        if (local.X < 0 || local.Y < 0 || local.X > Area.ActualWidth || local.Y > Area.ActualHeight)
        {
            return null;
        }

        var share = ToShare(local);
        return vm.ZoneAt(share.X, share.Y);
    }

    internal WorkspaceViewModel? Workspace => ViewModel;

    // ----- Pencil -----------------------------------------------------------------------------------------------

    private void OnDrawDown(object sender, MouseButtonEventArgs e)
    {
        _strokeStart = ToShare(e.GetPosition(Area));
        DrawSurface.CaptureMouse();
        e.Handled = true;
    }

    private void OnDrawMove(object sender, MouseEventArgs e)
    {
        if (_strokeStart is { } start && ViewModel is { } vm && e.LeftButton == MouseButtonState.Pressed)
        {
            var p = ToShare(e.GetPosition(Area));
            vm.PreviewDraw(start.X, start.Y, p.X, p.Y, ToleranceX, ToleranceY);
        }
    }

    private void OnDrawUp(object sender, MouseButtonEventArgs e)
    {
        if (_strokeStart is { } start && ViewModel is { } vm)
        {
            _strokeStart = null;
            var p = ToShare(e.GetPosition(Area));
            DrawSurface.ReleaseMouseCapture();
            vm.CommitDraw(start.X, start.Y, p.X, p.Y, ToleranceX, ToleranceY);
            e.Handled = true;
        }
    }

    private void OnDrawLostCapture(object sender, MouseEventArgs e)
    {
        if (_strokeStart is not null)
        {
            _strokeStart = null; // capture lost (Alt+Tab, another window): no accidental commit
            ViewModel?.CancelDraw();
        }
    }

    /// <summary>Cyan line for a valid candidate, red (dashed) for an invalid one with the reason in the toolbar.</summary>
    private void ShowStroke()
    {
        if (ViewModel?.DrawPreview is not { } c || Area.ActualWidth <= 0)
        {
            StrokePreview.Visibility = Visibility.Collapsed;
            return;
        }

        const double thickness = 4;
        double w = Area.ActualWidth, h = Area.ActualHeight;
        if (c.Axis == SeparatorAxis.Horizontal)
        {
            Canvas.SetLeft(StrokePreview, c.Start * w);
            Canvas.SetTop(StrokePreview, (c.Position * h) - (thickness / 2));
            StrokePreview.Width = Math.Max(1, (c.End - c.Start) * w);
            StrokePreview.Height = thickness;
        }
        else
        {
            Canvas.SetLeft(StrokePreview, (c.Position * w) - (thickness / 2));
            Canvas.SetTop(StrokePreview, c.Start * h);
            StrokePreview.Width = thickness;
            StrokePreview.Height = Math.Max(1, (c.End - c.Start) * h);
        }

        StrokePreview.Fill = c.IsValid ? (Brush)FindResource("CyanBrush") : (Brush)FindResource("ErrorBrush");
        StrokePreview.Opacity = c.IsValid ? 1 : 0.75;
        StrokePreview.Visibility = Visibility.Visible;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (_strokeStart is not null || vm.HasDrawPreview)
            {
                _strokeStart = null;
                DrawSurface.ReleaseMouseCapture();
                vm.CancelDraw();
                e.Handled = true;
            }
            else if (_draggedThumb is { } thumb)
            {
                thumb.CancelDrag(); // DragCompleted with Canceled: previous position restored
                e.Handled = true;
            }
            else if (vm.IsEditingLayout && Keyboard.FocusedElement is not TextBoxBase)
            {
                vm.IsEditingLayout = false;
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && vm.IsEditingLayout && Keyboard.FocusedElement is not TextBoxBase)
        {
            vm.UndoLayout();
            e.Handled = true;
        }
    }

    // ----- Separators -----------------------------------------------------------------------------------------

    private Thumb? _draggedThumb;

    private static SeparatorHandle? HandleOf(object sender) => (sender as FrameworkElement)?.DataContext as SeparatorHandle;

    private void OnSeparatorMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is { IsErasing: true } vm && HandleOf(sender) is { } handle)
        {
            vm.RemoveSeparator(handle.Id);
            e.Handled = true; // no drag
        }
    }

    private bool _released;

    private void OnSeparatorDragStarted(object sender, DragStartedEventArgs e)
    {
        if (ViewModel is { } vm && HandleOf(sender) is { } handle)
        {
            _draggedThumb = sender as Thumb;
            _released = false;
            vm.BeginResize(handle.Id);
        }
    }

    /// <summary>Only a real button release commits; a lost capture (Alt+Tab, another window) cancels.</summary>
    private void OnSeparatorMouseUp(object sender, MouseButtonEventArgs e) => _released = true;

    private void OnSeparatorDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is { IsErasing: false } vm && HandleOf(sender) is { } handle)
        {
            _draggedThumb?.CancelDrag(); // the second press started a drag: drop it (no mutation) before fitting
            vm.EndResize(commit: false);
            vm.AutoFitSeparator(handle.Id);
            e.Handled = true;
        }
    }

    private void OnSeparatorAutoFit(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && HandleOf(sender) is { } handle)
        {
            vm.AutoFitSeparator(handle.Id);
        }
    }

    private void OnSeparatorRemove(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm && HandleOf(sender) is { } handle)
        {
            if (!vm.IsEditingLayout)
            {
                vm.IsEditingLayout = true; // removal is a structural edit: done in Edit layout (undoable)
            }

            vm.RemoveSeparator(handle.Id);
        }
    }

    private void OnSeparatorDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (ViewModel is { } vm && HandleOf(sender) is { } handle)
        {
            var share = ToShare(Mouse.GetPosition(Area));
            vm.PreviewResize(handle.IsHorizontal ? share.Y : share.X);
        }
    }

    private void OnSeparatorDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _draggedThumb = null;
        // Phase 6.3.2-a1: Shift at the release welds a highlighted alignment (plain release only aligns).
        ViewModel?.EndResize(!e.Canceled && _released, weld: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        _released = false;
    }

    private void OnSeparatorKeyDown(object sender, KeyEventArgs e)
    {
        if (ViewModel is not { } vm || HandleOf(sender) is not { } handle)
        {
            return;
        }

        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0.05 : 0.01;
        switch (e.Key)
        {
            case Key.Up when handle.IsHorizontal:
            case Key.Left when !handle.IsHorizontal:
                vm.NudgeSeparator(handle.Id, -step);
                e.Handled = true;
                break;
            case Key.Down when handle.IsHorizontal:
            case Key.Right when !handle.IsHorizontal:
                vm.NudgeSeparator(handle.Id, step);
                e.Handled = true;
                break;
            case Key.Delete when vm.IsEditingLayout:
                vm.RemoveSeparator(handle.Id);
                e.Handled = true;
                break;
            case Key.Enter:
                vm.AutoFitSeparator(handle.Id);
                e.Handled = true;
                break;
        }
    }

    // ----- Zones: size label, split buttons, drop targets ----------------------------------------------------

    private void OnZoneSizeLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock label && FindZoneBorder(label) is { } border)
        {
            void Show() => label.Text = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{Math.Max(0, border.ActualWidth - 14):0} × {Math.Max(0, border.ActualHeight - 14):0}");
            border.SizeChanged += (_, _) => Show();
            Show();
        }
    }

    private static Border? FindZoneBorder(DependencyObject element)
    {
        for (var current = VisualTreeHelper.GetParent(element); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Border { Name: "ZoneBorder" } border)
            {
                return border;
            }
        }

        return null;
    }

    private void OnSplitHorizontal(object sender, RoutedEventArgs e) => Split(sender, SeparatorAxis.Horizontal);

    private void OnSplitVertical(object sender, RoutedEventArgs e) => Split(sender, SeparatorAxis.Vertical);

    private void Split(object sender, SeparatorAxis axis)
    {
        if (ViewModel is { } vm && (sender as FrameworkElement)?.DataContext is WorkspaceZone zone)
        {
            vm.SplitZone(zone.Zone, axis);
        }
    }

    private static WorkspaceZone? ZoneOf(object sender) => (sender as FrameworkElement)?.DataContext as WorkspaceZone;

    private static bool CarriesModule(DragEventArgs e) => e.Data.GetDataPresent(AccessPointModuleView.ModuleFormat);

    private void OnZoneDragEnter(object sender, DragEventArgs e)
    {
        if (CarriesModule(e) && ViewModel is { } vm && ZoneOf(sender) is { } zone)
        {
            vm.HighlightZone(zone.Zone);
        }
    }

    private void OnZoneDragOver(object sender, DragEventArgs e)
    {
        e.Effects = CarriesModule(e) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnZoneDragLeave(object sender, DragEventArgs e)
    {
        if (ZoneOf(sender) is { IsTarget: true } zone)
        {
            zone.IsTarget = false;
        }
    }

    private void OnZoneDrop(object sender, DragEventArgs e)
    {
        if (ViewModel is { } vm && ZoneOf(sender) is { } zone && e.Data.GetData(AccessPointModuleView.ModuleFormat) is string id)
        {
            vm.HighlightZone(null);
            ModuleDragging.MarkDroppedInside();
            vm.Move(id, zone.Zone);
            e.Handled = true;
        }
    }
}
