using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EvaPulse.Presentation;
using EvaPulse.Presentation.Workspace;

namespace EvaPulse.App.Views;

/// <summary>
/// Phase 6.2.2-a4 — the shared header and module palette of the Pulse shell (a2 look, a3 IP flyout). Window actions
/// (drag, minimize, maximize / restore) act on the window that hosts the bar (<see cref="MainWindow"/>).
/// </summary>
public partial class PulseDockBar : UserControl
{
    private LauncherViewModel? _dock;
    private Window? _window;
    private Point _tileDragStart;
    private bool _tilePressed;

    public PulseDockBar()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (_dock is not null)
            {
                _dock.IpFlyoutRequested -= OnIpFlyoutRequested;
            }

            _dock = e.NewValue as LauncherViewModel;
            if (_dock is not null)
            {
                _dock.IpFlyoutRequested += OnIpFlyoutRequested;
            }
        };
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null)
            {
                _window.StateChanged += (_, _) => UpdateMaximizeButton();
                UpdateMaximizeButton();
            }
        };
    }

    private MainViewModel? Main => _dock?.Main;

    // ----- Window actions -------------------------------------------------------------------------------------------

    /// <summary>Header drag (borderless shell, no system caption); double-click in expanded mode = maximize / restore.</summary>
    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_window is null || e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        if (e.ClickCount == 2 && Main?.IsWorkspaceVisible == true)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        if (_window.WindowState == WindowState.Normal)
        {
            try
            {
                _window.DragMove();
            }
            catch (InvalidOperationException)
            {
                // The button was released before the drag started.
            }
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        if (_window is not null)
        {
            _window.WindowState = WindowState.Minimized;
        }
    }

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        if (_window is not null)
        {
            _window.WindowState = _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
    }

    private void UpdateMaximizeButton()
    {
        var maximized = _window?.WindowState == WindowState.Maximized;
        MaximizeIcon.Data = (Geometry)FindResource(maximized ? "Icon.RestoreWindow" : "Icon.Maximize");
        MaximizeButton.ToolTip = maximized ? "Restore down (normal window, resizable)" : "Maximize (within the screen's work area; the taskbar stays visible)";
        AutomationProperties.SetName(MaximizeButton, maximized ? "Restore Pulse Workspace" : "Maximize Pulse Workspace");
    }

    // ----- Module tiles: drag into a Workspace zone (expanded mode), as the former module palette --------------------

    private void OnTileDown(object sender, MouseButtonEventArgs e)
    {
        _tileDragStart = e.GetPosition(this);
        _tilePressed = true;
    }

    private void OnApTileMove(object sender, MouseEventArgs e) => TileMove(sender, e, WorkspaceLayout.AccessPointModuleId);

    private void OnIpTileMove(object sender, MouseEventArgs e) => TileMove(sender, e, WorkspaceLayout.IpConfigurationModuleId);

    private void TileMove(object sender, MouseEventArgs e, string moduleId)
    {
        if (!_tilePressed || e.LeftButton != MouseButtonState.Pressed || Main?.IsWorkspaceVisible != true || sender is not DependencyObject source)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _tilePressed = false;
            }

            return;
        }

        var delta = e.GetPosition(this) - _tileDragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        _tilePressed = false;
        AccessPointModuleView.RaiseDragging(true);
        try
        {
            DragDrop.DoDragDrop(source, new DataObject(AccessPointModuleView.ModuleFormat, moduleId), DragDropEffects.Move);
        }
        finally
        {
            AccessPointModuleView.RaiseDragging(false);
        }

        e.Handled = true;
    }

    // ----- IP Configuration flyout (a3; a4: open instances only) ----------------------------------------------------

    private void OnIpFlyoutRequested(object? sender, EventArgs e) => OpenIpFlyout();

    /// <summary>Opens the IP list under the tile and puts the keyboard on its first entry.</summary>
    private void OpenIpFlyout()
    {
        IpFlyout.IsOpen = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            if (IpFlyout.Child is FrameworkElement root)
            {
                root.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            }
        }));
    }

    /// <summary>Alt+Down or F4 on the IP tile opens the list (keyboard path, like a drop-down).</summary>
    private void OnIpTileKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F4 || (e.SystemKey == Key.Down && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)))
        {
            OpenIpFlyout();
            e.Handled = true;
        }
    }

    private void OnFlyoutKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            IpFlyout.IsOpen = false;
            e.Handled = true;
        }
    }

    /// <summary>An entry was chosen: the list closes (the command itself opens, restores or shows the instrument).</summary>
    private void OnFlyoutItemClick(object sender, RoutedEventArgs e) => IpFlyout.IsOpen = false;

    private void OnFlyoutClosed(object? sender, EventArgs e)
    {
        if (_window?.IsActive == true && !IpTile.IsKeyboardFocusWithin)
        {
            IpTile.Focus(); // keyboard users come back to the tile
        }
    }

    // ----- Settings menu: start-up options, global actions, configuration file actions -----------------------------

    /// <summary>Phase 6.3: the ⋯ main menu (monitoring, configuration, quit) — same in compact and expanded modes.</summary>
    private void OnMenuClick(object sender, RoutedEventArgs e)
    {
        if (MenuButton.ContextMenu is { } menu)
        {
            menu.DataContext = DataContext;
            menu.PlacementTarget = MenuButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void OnMainSettings(object sender, RoutedEventArgs e) => Main?.OpenSettingsCommand.Execute(null);

    private void OnQuit(object sender, RoutedEventArgs e) => (Application.Current as App)?.RequestQuit();

    /// <summary>Save configuration…: explicit file choice, written to a temporary file then moved into place.</summary>
    private void OnSaveConfiguration(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main)
        {
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save EVA Pulse configuration",
            Filter = "EVA Pulse configuration (*.json)|*.json",
            FileName = "EVA Pulse configuration " + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json",
            AddExtension = true,
            OverwritePrompt = true,
        };
        if ((_window is null ? dialog.ShowDialog() : dialog.ShowDialog(_window)) != true)
        {
            return;
        }

        var temp = dialog.FileName + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, main.ExportConfiguration());
            File.Move(temp, dialog.FileName, overwrite: true);
            Inform($"Configuration saved to {dialog.FileName}.", MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            Inform($"The configuration could not be saved ({ex.Message}).", MessageBoxImage.Warning);
        }
    }

    /// <summary>Restore configuration…: explicit file choice; preview and confirmations happen in the view model.</summary>
    private async void OnRestoreConfiguration(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Restore EVA Pulse configuration",
            Filter = "EVA Pulse configuration (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if ((_window is null ? dialog.ShowDialog() : dialog.ShowDialog(_window)) != true)
        {
            return;
        }

        string text;
        try
        {
            if (new FileInfo(dialog.FileName).Length > ConfigurationSnapshot.MaximumLength)
            {
                Inform("Configuration not restored: the file is too large to be an EVA Pulse configuration. Nothing was changed.", MessageBoxImage.Warning);
                return;
            }

            text = File.ReadAllText(dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Inform($"Configuration not restored: the file could not be read ({ex.Message}). Nothing was changed.", MessageBoxImage.Warning);
            return;
        }

        try
        {
            Inform(await main.RestoreConfigurationAsync(text).ConfigureAwait(true), MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Inform($"Configuration not restored ({ex.Message}).", MessageBoxImage.Warning);
        }
    }

    private async void OnResetConfiguration(object sender, RoutedEventArgs e)
    {
        if (Main is not { } main)
        {
            return;
        }

        try
        {
            Inform(await main.ResetToDefaultsAsync().ConfigureAwait(true), MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Inform($"Reset not completed ({ex.Message}).", MessageBoxImage.Warning);
        }
    }

    private void Inform(string message, MessageBoxImage image)
    {
        if (_window is { IsVisible: true } owner)
        {
            MessageBox.Show(owner, message, "EVA Pulse — configuration", MessageBoxButton.OK, image);
        }
        else
        {
            MessageBox.Show(message, "EVA Pulse — configuration", MessageBoxButton.OK, image);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temporary file is harmless.
        }
    }
}

/// <summary>
/// r5.3 — Dock icon state: a module icon is shown in the theme's accent with a subtle glow while the module is visibly
/// shown, neutral (muted) while hidden, minimised or closed. Visibility only, never monitoring activity (the status marks
/// under the icons say that).
/// </summary>
public static class DockTile
{
    public static readonly DependencyProperty IsShownProperty = DependencyProperty.RegisterAttached(
        "IsShown", typeof(bool), typeof(DockTile), new FrameworkPropertyMetadata(false));

    public static bool GetIsShown(DependencyObject element) => (bool)element.GetValue(IsShownProperty);

    public static void SetIsShown(DependencyObject element, bool value) => element.SetValue(IsShownProperty, value);
}
