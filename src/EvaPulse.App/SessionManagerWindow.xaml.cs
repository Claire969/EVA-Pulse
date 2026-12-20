using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EvaPulse.App.Controls;
using EvaPulse.Presentation.Chart;
using EvaPulse.Presentation.Sessions;

namespace EvaPulse.App;

/// <summary>
/// Phase 6.5-m5 — Session Manager window: one reusable non-modal window (no owner). It only reads the recording archive
/// and runs the explicit actions of <see cref="SessionManagerViewModel"/>; it never starts a probe, monitoring or a
/// recording. PNG export renders the visible review timeline (with its header and legend) — real data only.
/// </summary>
public partial class SessionManagerWindow : Window
{
    private readonly SessionManagerViewModel _viewModel;

    public SessionManagerWindow(SessionManagerViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        DataContext = viewModel;
        viewModel.PngExportRequested += OnPngExportRequested;
        Loaded += async (_, _) => await viewModel.LoadAsync().ConfigureAwait(true);
        Closed += (_, _) =>
        {
            viewModel.PngExportRequested -= OnPngExportRequested;
            DataContext = null;
        };
    }

    public void BringToFront()
    {
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    /// <summary>Save dialog (asks before replacing an existing file).</summary>
    internal static string? Save(Window owner, string title, string name, string filter)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = title, FileName = name, Filter = filter, OverwritePrompt = true, AddExtension = true };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    internal static string? Open(Window owner, string title, string filter)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true, Multiselect = false };
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    }

    /// <summary>
    /// m5.1: the image is composed off-screen at a fixed layout size (in device-independent units) — title, time range,
    /// what the chart shows, legend, the chart with its full axes, and a footer — then rendered at the screen's scale. It
    /// is never a crop of the on-screen control, so nothing is clipped at 100 / 150 / 200 % display scaling.
    /// </summary>
    internal const double PngWidth = 1600;

    internal const double PngHeight = 800;

    private void OnPngExportRequested(object? sender, string path)
    {
        if (_viewModel.Review is not { } review)
        {
            return;
        }

        try
        {
            var root = ComposeExport(review);
            root.Measure(new Size(PngWidth, PngHeight));
            root.Arrange(new Rect(0, 0, PngWidth, PngHeight));
            root.UpdateLayout();
            foreach (var chart in FindCharts(root))
            {
                chart.RenderNow();
            }

            var dpi = VisualTreeHelper.GetDpi(this);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(PngWidth * dpi.DpiScaleX), (int)Math.Ceiling(PngHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            SessionManagerViewModel.WriteAtomically(path, encoder.Save);
            _viewModel.ReportStatus($"Timeline image written ({bitmap.PixelWidth} × {bitmap.PixelHeight}): {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _viewModel.ReportStatus($"PNG export failed, nothing was written: {ex.Message}");
        }
    }

    private Brush Resource(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private FrameworkElement ComposeExport(SessionReviewViewModel review)
    {
        var text = Resource("TextBrush", Brushes.White);
        var secondary = Resource("TextSecondaryBrush", Brushes.Gray);
        TextBlock Line(string value, double size, Brush brush, FontWeight? weight = null) => new()
        {
            Text = value, FontSize = size, Foreground = brush, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 3),
        };

        var legend = new TextBlock { FontSize = 13, Margin = new Thickness(0, 4, 0, 8), Foreground = secondary };
        void Key(string label, Brush brush, bool shown)
        {
            if (shown)
            {
                legend.Inlines.Add(new System.Windows.Documents.Run("■ " + label + "    ") { Foreground = brush });
            }
        }

        var gateway = Resource("SlotGateway", Brushes.Cyan);
        var upstream = Resource("SlotUpstream", Brushes.Violet);
        var internet = Resource("SlotInternet", Brushes.LightGreen);
        Key("Gateway", gateway, review.PlotGateway);
        Key("Upstream", upstream, review.PlotUpstream);
        Key("Internet", internet, review.PlotInternet);
        legend.Inlines.Add(new System.Windows.Documents.Run("◆ failed attempts (count on the chart)    ▬ observed outage    ¦ context change") { Foreground = Resource("ErrorBrush", Brushes.OrangeRed) });

        var chart = new LatencyChart
        {
            Metric = review.Metric, Events = review.Events, Outages = review.Outages, ShowGateway = review.PlotGateway, ShowDns = review.PlotUpstream,
            ShowInternet = review.PlotInternet, FullScale = review.FullScale, TimeFormatter = review.TimeFormatter, AxisTicks = review.AxisTicks,
            DnsLabel = "Upstream", Gateway = review.Gateway, Dns = review.Upstream, Internet = review.Internet,
            GatewayInterval = review.GatewayInterval, DnsInterval = review.UpstreamInterval, InternetInterval = review.InternetInterval,
            GatewayBrush = gateway, DnsBrush = upstream, InternetBrush = internet, Now = review.ChartNow, RangeStart = review.RangeStart,
            RangeEnd = review.RangeEnd, EmptyText = "No measurement in this range",
        };

        var header = new StackPanel();
        header.Children.Add(Line(review.Title, 22, text, FontWeights.SemiBold));
        header.Children.Add(Line(review.RangeText + " · " + review.Metric + " (" + ChartMetrics.Unit(review.Metric) + ")", 14, text));
        header.Children.Add(Line(review.DetailText, 12.5, secondary));
        header.Children.Add(legend);
        DockPanel.SetDock(header, Dock.Top);

        var footer = Line($"EVA Pulse · recorded data only · times in local time ({review.Zone.StandardName}), stored in UTC · {review.Session.InterfaceName ?? "—"}", 11.5, secondary);
        footer.Margin = new Thickness(0, 8, 0, 0);
        DockPanel.SetDock(footer, Dock.Bottom);

        var panel = new DockPanel { LastChildFill = true };
        panel.Children.Add(header);
        panel.Children.Add(footer);
        panel.Children.Add(new Border
        {
            Background = Resource("PulseTile", Brushes.Black), BorderBrush = Resource("BorderBrush", Brushes.Gray), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 6), Child = chart,
        });
        return new Border
        {
            Width = PngWidth, Height = PngHeight, Padding = new Thickness(24, 20, 24, 16), Background = Background ?? Brushes.Black, Child = panel,
            UseLayoutRounding = true,
        };
    }

    private static IEnumerable<LatencyChart> FindCharts(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is LatencyChart chart)
            {
                yield return chart;
            }

            foreach (var nested in FindCharts(child))
            {
                yield return nested;
            }
        }
    }
}
