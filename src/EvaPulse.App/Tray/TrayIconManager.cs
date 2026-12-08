using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using EvaPulse.Presentation;

namespace EvaPulse.App.Tray;

/// <summary>
/// Notification-area heartbeat icon: colour per state, Quick View tooltip, double-click to open,
/// context menu (Open, Start/Stop, Copy IP, Quit).
/// </summary>
/// <remarks>
/// Reads only what the view model already computed on its 10 Hz tick — it never triggers a probe.
/// The Quick View uses the native tooltip (127 characters maximum, text prepared by
/// <see cref="TrayPresentation.QuickView"/>).
/// </remarks>
internal sealed class TrayIconManager : IDisposable
{
    private readonly MainViewModel _viewModel;
    private readonly NotifyIcon _icon;
    private readonly Dictionary<TrayState, Icon> _icons = [];
    private readonly ToolStripMenuItem _startStop;
    private readonly ToolStripMenuItem _copyIp;
    private TrayState? _shownState;
    private string? _shownText;
    private bool _hiddenNoticeShown;
    private bool _disposed;

    /// <param name="viewModel">Main view model.</param>
    /// <param name="open">"Show Pulse Workspace" menu item.</param>
    /// <param name="launcher">"Show Pulse Dock" menu item (Phase 6.2.2): always reachable, even with every window hidden.</param>
    /// <param name="recall">Double-click: Phase 6.2.2 routing (single instrument, Pulse Dock or Pulse Workspace).</param>
    /// <param name="quit">Quit (asks first while a network change is running).</param>
    public TrayIconManager(MainViewModel viewModel, Action open, Action launcher, Action recall, Action quit)
    {
        _viewModel = viewModel;
        // project icon pack (generated artwork), loaded once and cached (never per refresh).
        // Grey = stopped or no verdict yet; the tooltip (diagnosis headline) tells which:
        // colour is never the only signal.
        var size = SystemInformation.SmallIconSize.Width;
        _icons[TrayState.Stopped] = LoadIcon("EvaPulse_Stopped.ico", size, Color.FromArgb(0x89, 0x95, 0xA1));
        _icons[TrayState.Unknown] = LoadIcon("EvaPulse_Stopped.ico", size, Color.FromArgb(0x89, 0x95, 0xA1));
        _icons[TrayState.Healthy] = LoadIcon("EvaPulse_Active.ico", size, Color.FromArgb(0x55, 0xCB, 0xD8));
        _icons[TrayState.Degraded] = LoadIcon("EvaPulse_Degraded.ico", size, Color.FromArgb(0xE8, 0xB4, 0x5E));
        _icons[TrayState.Problem] = LoadIcon("EvaPulse_Error.ico", size, Color.FromArgb(0xF1, 0x7D, 0x7D));

        var launcherItem = new ToolStripMenuItem("Show Pulse Dock", null, (_, _) => launcher()) { Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold) };
        var openItem = new ToolStripMenuItem("Show Pulse Workspace", null, (_, _) => open());
        _startStop = new ToolStripMenuItem("Start monitoring", null, (_, _) => ToggleMonitoring());
        _copyIp = new ToolStripMenuItem("Copy IP address", null, (_, _) => CopyIp());
        var quitItem = new ToolStripMenuItem("Quit", null, (_, _) => quit());

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[] { launcherItem, openItem, new ToolStripSeparator(), _startStop, _copyIp, new ToolStripSeparator(), quitItem });
        menu.Opening += (_, _) => RefreshMenu();

        _icon = new NotifyIcon
        {
            ContextMenuStrip = menu,
            Icon = _icons[TrayState.Stopped],
            Text = "EVA Pulse",
            Visible = true,
        };
        _icon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                recall();
            }
        };
        Update();
    }

    /// <summary>Applies the latest state and Quick View; cheap when nothing changed.</summary>
    public void Update()
    {
        if (_disposed)
        {
            return;
        }

        var state = _viewModel.TrayState;
        if (_shownState != state)
        {
            _icon.Icon = _icons[state];
            _shownState = state;
        }

        var text = _viewModel.QuickView;
        if (!string.Equals(_shownText, text, StringComparison.Ordinal))
        {
            // NotifyIcon accepts at most 127 characters; QuickView is already limited to that.
            _icon.Text = text.Length > 127 ? text[..126] + "…" : text;
            _shownText = text;
        }
    }

    /// <summary>One balloon per session the first time the window is hidden with X.</summary>
    public void ShowHiddenNoticeOnce()
    {
        if (_hiddenNoticeShown || _disposed)
        {
            return;
        }

        _hiddenNoticeShown = true;
        _icon.ShowBalloonTip(4000, "EVA Pulse is still running",
            "Monitoring continues. Right-click the heartbeat > Show Pulse Dock or Show Pulse Workspace to reopen, or > Quit to exit.",
            ToolTipIcon.Info);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _icon.Visible = false; // removes the icon immediately instead of leaving a ghost until mouse-over
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
        foreach (var icon in _icons.Values)
        {
            icon.Dispose();
        }

        _icons.Clear();
    }

    /// <summary>
    /// Loads the frame closest to <paramref name="size"/> from the embedded icon. Falls back to a drawn
    /// heartbeat of the same colour if the resource cannot be read, so the icon never disappears.
    /// </summary>
    private static Icon LoadIcon(string fileName, int size, Color fallbackColor)
    {
        try
        {
            var info = System.Windows.Application.GetResourceStream(new Uri($"pack://application:,,,/Assets/Icons/{fileName}", UriKind.Absolute));
            if (info is not null)
            {
                using var stream = info.Stream;
                return new Icon(stream, size, size); // the icon copies the data: the stream can be closed
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }

        return HeartbeatIcon.Create(fallbackColor, size);
    }

    private void RefreshMenu()
    {
        _startStop.Text = _viewModel.IsRunning ? "Stop monitoring" : "Start monitoring";
        _startStop.Enabled = _viewModel.IsRunning
            ? _viewModel.StopCommand.CanExecute(null)
            : _viewModel.StartCommand.CanExecute(null);
        var ip = _viewModel.LocalIp;
        _copyIp.Text = ip is null ? "Copy IP address (none)" : $"Copy IP address ({ip})";
        _copyIp.Enabled = ip is not null;
    }

    private void ToggleMonitoring()
    {
        if (_viewModel.IsRunning)
        {
            _viewModel.StopCommand.Execute(null);
        }
        else
        {
            _viewModel.StartCommand.Execute(null);
        }
    }

    private void CopyIp()
    {
        if (_viewModel.LocalIp is not { } ip)
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(ip);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Clipboard held by another application: say so instead of failing silently.
            _icon.ShowBalloonTip(2500, "EVA Pulse", "The clipboard is busy. Try again in a moment.", ToolTipIcon.Warning);
        }
    }
}

/// <summary>Fallback only: draws a heartbeat icon in memory (PNG-in-ICO stream, no native handle to leak).</summary>
internal static class HeartbeatIcon
{
    public static Icon Create(Color color, int size)
    {
        size = Math.Clamp(size, 16, 64);
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // Dark rounded tile so the pulse stays readable on light and dark taskbars.
            using var tile = RoundedRectangle(new RectangleF(0.5f, 0.5f, size - 1, size - 1), size / 4f);
            using var background = new SolidBrush(Color.FromArgb(0x10, 0x18, 0x20));
            g.FillPath(background, tile);

            // Same shape as the window logo (32 x 22 design units).
            var s = size / 32f;
            var y0 = (size - (22 * s)) / 2f;
            PointF P(float x, float y) => new(x * s, y0 + (y * s));
            PointF[] line = [P(1, 12), P(7, 12), P(9.5f, 7), P(13, 20), P(17, 2), P(20.5f, 15), P(22.5f, 12), P(31, 12)];
            using var pen = new Pen(color, Math.Max(1.6f, 2.6f * s)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLines(pen, line);
        }

        using var png = new MemoryStream();
        bitmap.Save(png, ImageFormat.Png);
        var pngBytes = png.ToArray();

        // ICONDIR + one ICONDIRENTRY pointing at the PNG payload (supported since Windows Vista).
        using var ico = new MemoryStream();
        using (var w = new BinaryWriter(ico, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((short)0);
            w.Write((short)1);
            w.Write((short)1);
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((short)1);
            w.Write((short)32);
            w.Write(pngBytes.Length);
            w.Write(6 + 16);
            w.Write(pngBytes);
        }

        ico.Position = 0;
        return new Icon(ico);
    }

    private static GraphicsPath RoundedRectangle(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
