using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App.Views;

/// <summary>
/// 6.5-r2 — the common ModuleShell header of every module view (Access Point, IP Configuration, Probe Launcher,
/// Pulsator, later modules). It owns what every module used to repeat: the grip and its drag gestures, the standard
/// actions (More, Minimize, Pin, Close) and the More menu (the module's own <see cref="ModuleMenu"/> followed by the
/// common window section). The module view only supplies its icon, its heading and its own menu entries.
/// Hosting semantics are unchanged: every action goes through <see cref="HostedModule"/>.
/// </summary>
public partial class ModuleShellHeader : UserControl
{
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.Register(nameof(Icon), typeof(object), typeof(ModuleShellHeader));

    public static readonly DependencyProperty HeadingProperty =
        DependencyProperty.Register(nameof(Heading), typeof(object), typeof(ModuleShellHeader));

    public static readonly DependencyProperty ModuleMenuProperty =
        DependencyProperty.Register(nameof(ModuleMenu), typeof(ContextMenu), typeof(ModuleShellHeader));

    public static readonly DependencyProperty GripToolTipProperty =
        DependencyProperty.Register(nameof(GripToolTip), typeof(string), typeof(ModuleShellHeader),
            new PropertyMetadata("Drag to another zone, or outside the window to detach. Floating: drag to move, release over a workspace zone to dock."));

    private HostedModule? _module;
    private Point _dragStart;
    private bool _pressed;

    public ModuleShellHeader()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Type icon of the module (left of the heading).</summary>
    public object? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    /// <summary>Identity shown in the header (title, SSID…).</summary>
    public object? Heading
    {
        get => GetValue(HeadingProperty);
        set => SetValue(HeadingProperty, value);
    }

    /// <summary>The module's own More entries; the common window section is appended once.</summary>
    public ContextMenu? ModuleMenu
    {
        get => (ContextMenu?)GetValue(ModuleMenuProperty);
        set => SetValue(ModuleMenuProperty, value);
    }

    /// <summary>Tooltip of the grip.</summary>
    public string GripToolTip
    {
        get => (string)GetValue(GripToolTipProperty);
        set => SetValue(GripToolTipProperty, value);
    }

    /// <summary>Anchor of the More menu.</summary>
    public FrameworkElement SettingsAnchor => Actions.SettingsAnchor;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_module is not null)
        {
            _module.SettingsRequested -= OnMoreRequested;
        }

        _module = e.NewValue as HostedModule;
        if (_module is not null)
        {
            _module.SettingsRequested += OnMoreRequested;
        }
    }

    /// <summary>More (⋯): opens the menu on the active presentation only (a hidden docked view never does).</summary>
    private void OnMoreRequested(object? sender, EventArgs e)
    {
        if (!IsVisible || _module is null)
        {
            return;
        }

        var menu = ModuleMenu ??= new ContextMenu();
        EnsureWindowSection(menu);
        menu.DataContext = _module;
        menu.PlacementTarget = Actions.SettingsAnchor;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private const string WindowSectionTag = "ModuleShell.WindowSection";

    /// <summary>Appends the common window section (Dock / Detach, Move to zone) to the module's menu, once.</summary>
    private void EnsureWindowSection(ContextMenu menu)
    {
        foreach (var item in menu.Items)
        {
            if (item is FrameworkElement { Tag: WindowSectionTag })
            {
                return;
            }
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add((Separator)FindResource("ShellWindowSeparator"));
        }

        var dock = (MenuItem)FindResource("ShellDockItem");
        dock.Tag = WindowSectionTag;
        menu.Items.Add(dock);
        menu.Items.Add((MenuItem)FindResource("ShellMoveItem"));
    }

    private void OnGripDown(object sender, MouseButtonEventArgs e)
    {
        if (_module is null)
        {
            return;
        }

        // In a window: the grip moves it (a module that can dock is docked when released over a Workspace zone).
        if (_module.IsWindowed && Window.GetWindow(this) is { } window)
        {
            e.Handled = true;
            if (_module.CanDock)
            {
                ModuleDragging.MoveFloating(window, _module);
            }
            else
            {
                try
                {
                    window.DragMove();
                }
                catch (InvalidOperationException)
                {
                    // The button was released before the move loop started: nothing to do.
                }
            }

            return;
        }

        _dragStart = e.GetPosition(this);
        _pressed = true;
    }

    private void OnGripMove(object sender, MouseEventArgs e)
    {
        if (!_pressed || e.LeftButton != MouseButtonState.Pressed || _module is not { IsWindowed: false } docked)
        {
            _pressed = false;
            return;
        }

        var delta = e.GetPosition(this) - _dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _pressed = false;
        ModuleDragging.StartDockedDrag(GripHandle, docked); // zone → move; outside the shell → detach
    }
}
