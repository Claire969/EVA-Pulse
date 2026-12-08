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
/// r5.4.1: three columns when wide, two or one when narrower (see SyncColumns).
/// </summary>
public partial class ThemeEditorView : UserControl
{
    private const double ThreeColumnWidth = 1000;
    private const double TwoColumnWidth = 640;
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

    /// <summary>
    /// r5.4.1 reflow: three columns (Colours | Appearance | Preview) from 1000 DIPs; two columns with the preview under
    /// them from 640; one column below. Each pane scrolls inside the module (never the Workspace).
    /// </summary>
    private void SyncColumns()
    {
        var width = ActualWidth;
        var three = width >= ThreeColumnWidth;
        var two = !three && width >= TwoColumnWidth;
        void Put(UIElement element, int row, int column, int span)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            Grid.SetColumnSpan(element, span);
        }

        if (three)
        {
            Put(ColorsPane, 0, 0, 1);
            Put(AppearancePane, 0, 1, 1);
            Put(PreviewPane, 0, 2, 1);
            AppearanceColumn.Width = new GridLength(250);
            PreviewColumn.Width = new GridLength(330);
        }
        else if (two)
        {
            Put(ColorsPane, 0, 0, 1);
            Put(AppearancePane, 0, 1, 2);
            Put(PreviewPane, 1, 0, 3);
            AppearanceColumn.Width = new GridLength(250);
            PreviewColumn.Width = new GridLength(0);
        }
        else
        {
            Put(ColorsPane, 0, 0, 3);
            Put(AppearancePane, 1, 0, 3);
            Put(PreviewPane, 2, 0, 3);
            AppearanceColumn.Width = new GridLength(0);
            PreviewColumn.Width = new GridLength(0);
        }

        AppearancePane.Margin = three ? new Thickness(0, 0, 10, 0) : two ? new Thickness(0) : new Thickness(0, 8, 0, 0);
        PreviewPane.Margin = three ? new Thickness(0) : new Thickness(0, 8, 0, 0);
        PreviewPane.MaxHeight = three ? double.PositiveInfinity : 300; // below the settings: a bounded, scrollable strip
        AppearancePane.MaxHeight = three || two ? double.PositiveInfinity : 220;
    }
}
