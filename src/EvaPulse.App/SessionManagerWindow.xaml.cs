using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

    private void OnPngExportRequested(object? sender, string path)
    {
        try
        {
            Capture.UpdateLayout();
            var width = Capture.ActualWidth;
            var height = Capture.ActualHeight;
            if (width < 10 || height < 10)
            {
                _viewModel.ReportStatus("PNG export failed: the timeline is not visible.");
                return;
            }

            var dpi = VisualTreeHelper.GetDpi(Capture);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * dpi.DpiScaleX), (int)Math.Ceiling(height * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                // the theme background behind the panel, so the image reads the same outside the app
                context.DrawRectangle(Background ?? Brushes.Black, null, new Rect(0, 0, width, height));
                context.DrawRectangle(new VisualBrush(Capture), null, new Rect(0, 0, width, height));
            }

            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            SessionManagerViewModel.WriteAtomically(path, encoder.Save);
            _viewModel.ReportStatus($"Timeline image written: {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _viewModel.ReportStatus($"PNG export failed: {ex.Message}");
        }
    }
}
