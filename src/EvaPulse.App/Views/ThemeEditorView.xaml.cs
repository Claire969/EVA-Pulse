using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EvaPulse.App.Themes;
using EvaPulse.Presentation.Themes;

namespace EvaPulse.App.Views;

/// <summary>
/// r5.4 — Space Shipyard view. The previews use the draft's resources, scoped to <c>PreviewHost</c> (the application's
/// theme is untouched); they are rebuilt after a short pause, so dragging a slider does not rebuild on every step.
/// Below about 720 DIPs the previews move under the settings.
/// </summary>
public partial class ThemeEditorView : UserControl
{
    private const double TwoColumnWidth = 720;
    private readonly DispatcherTimer _rebuild;
    private ThemeEditorViewModel? _viewModel;

    public ThemeEditorView()
    {
        InitializeComponent();
        WidgetMetricsProbe.Attach(this);
        _rebuild = new DispatcherTimer(TimeSpan.FromMilliseconds(120), DispatcherPriority.Background, (_, _) => RebuildPreview(), Dispatcher);
        DataContextChanged += OnDataContextChanged;
        SizeChanged += (_, _) => SyncColumns();
        Loaded += (_, _) =>
        {
            SyncColumns();
            RebuildPreview();
        };
        Unloaded += (_, _) => _rebuild.Stop();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PreviewThemeChanged -= OnPreviewThemeChanged;
        }

        _viewModel = e.NewValue as ThemeEditorViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PreviewThemeChanged += OnPreviewThemeChanged;
            RebuildPreview();
        }
    }

    private void OnPreviewThemeChanged(object? sender, EventArgs e)
    {
        _rebuild.Stop(); // coalesce: rebuilt once the changes pause
        _rebuild.Start();
    }

    private void RebuildPreview()
    {
        _rebuild.Stop();
        if (_viewModel is null || !IsLoaded)
        {
            return;
        }

        PreviewHost.Resources = ThemeResources.Build(_viewModel.PreviewTheme); // scoped: only the previews change
    }

    private void SyncColumns()
    {
        var wide = ActualWidth >= TwoColumnWidth;
        Grid.SetRow(PreviewHost, wide ? 0 : 1);
        Grid.SetColumn(PreviewHost, wide ? 1 : 0);
        Grid.SetColumnSpan(Settings, wide ? 1 : 2);
        Grid.SetColumnSpan(PreviewHost, wide ? 1 : 2);
        PreviewHost.Margin = wide ? new Thickness(0) : new Thickness(0, 12, 0, 0);
        Settings.Margin = wide ? new Thickness(0, 0, 12, 0) : new Thickness(0);
        RightColumn.Width = wide ? new GridLength(340) : new GridLength(0);
    }
}
