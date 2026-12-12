using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Windows;
using StrataHud.Models;
using StrataHud.Services;
using StrataHud.Windows;
using WinForms = System.Windows.Forms;
using Application = System.Windows.Application;

namespace StrataHud;

public partial class App : Application
{
    private HudConfig _config = null!;
    private HardwareMonitor _hw = null!;
    private PresentMonService _fps = null!;
    private OverlayWindow _overlay = null!;
    private SettingsWindow? _settings;
    private WinForms.NotifyIcon? _tray;

    /// <summary>Held for the whole process lifetime; the name keeps a second copy out.</summary>
    private Mutex? _singleInstance;

    /// <summary>
    /// Session-local so it works whether the overlay is started elevated or not (a Global\ name
    /// needs a privilege the overlay does not ask for). Same logon session = same name space, which
    /// is exactly the case that matters: double-clicking the icon while the tray copy is running.
    /// </summary>
    private const string SingleInstanceName = "Local\\OpenOverlay.SingleInstance";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // One HUD per PC: PresentMon capture and the tray icon are both single-owner resources, so a
        // second copy would just fight the first over the trace session. Tell the user where the
        // running one is instead of starting it.
        _singleInstance = new Mutex(true, SingleInstanceName, out bool weAreFirst);
        if (!weAreFirst)
        {
            ShowAlreadyRunning();
            Shutdown();
            return;
        }

        bool firstRun = !File.Exists(HudConfigStore.ConfigPath);
        _config = HudConfigStore.Load();

        HardwareMonitor.HotSpotMode = _config.HotSpotSource;
        _hw = new HardwareMonitor();
        _fps = new PresentMonService();
        // FPS capture is on by default and needs nothing from the user: an empty configured path
        // means "auto", which picks the bundled PresentMon or the best one found on this PC.
        if (_config.FpsEnabled)
            _ = Task.Run(() => _fps.Start(_config.PresentMonPath, _config.PresentMonProcessFilter));

        _overlay = new OverlayWindow(_config, _hw, _fps);
        _overlay.PositionMoved += () => HudConfigStore.Save(_config);
        _overlay.Show();

        SetupTray();

        if (firstRun) OpenSettings();
    }

    private void SetupTray()
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Settings", null, (_, _) => OpenSettings());
        menu.Items.Add("Show / hide HUD", null, (_, _) =>
            _overlay.Visibility = _overlay.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible);
        menu.Items.Add("Reload config from disk", null, (_, _) =>
        {
            _config = HudConfigStore.Load();
            HardwareMonitor.HotSpotMode = _config.HotSpotSource;
            _overlay.ApplyConfig(_config);
        });
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Shutdown());

        _tray = new WinForms.NotifyIcon
        {
            Icon = MakeTrayIcon(),
            Text = "Open Overlay — F10 toggles the HUD",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) => OpenSettings();
    }

    private void OpenSettings()
    {
        if (_settings is { IsLoaded: true })
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(_config, _overlay, _fps);
        _settings.Show();
        _settings.Closed += (_, _) => _settings = null;
    }

    private static Icon MakeTrayIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(Color.FromArgb(255, 240, 170, 40)); // mango orange
            g.FillEllipse(brush, 2, 2, 28, 28);
            using var f = new System.Drawing.Font("Segoe UI", 11, System.Drawing.FontStyle.Bold);
            var s = g.MeasureString("OO", f);
            g.DrawString("OO", f, Brushes.Black, new PointF((32 - s.Width) / 2, (32 - s.Height) / 2));
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    /// <summary>Told the user a copy is already up; nothing was created, so nothing to clean up.</summary>
    private void ShowAlreadyRunning()
    {
        // A plain dialog rather than a tray balloon: it cannot be missed, and it says where the
        // running overlay is so the user does not keep launching more copies.
        WinForms.MessageBox.Show(
            "Open Overlay is already running.\n\n" +
            "Its HUD is on screen and its icon is in the system tray (bottom right) — right-click that " +
            "icon for Settings, Show / hide HUD, or Exit.\n\n" +
            "Only one copy can run at a time, so this second one is closing.",
            "Open Overlay is already running",
            WinForms.MessageBoxButtons.OK,
            WinForms.MessageBoxIcon.Information);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // The early exit for a second copy never built these.
        _fps?.Dispose();
        _hw?.Dispose();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        if (_singleInstance != null)
        {
            try { _singleInstance.ReleaseMutex(); } catch { /* never held it */ }
            _singleInstance.Dispose();
        }
        base.OnExit(e);
    }
}