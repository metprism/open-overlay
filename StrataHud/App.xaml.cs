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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        bool firstRun = !File.Exists(HudConfigStore.ConfigPath);
        _config = HudConfigStore.Load();

        HardwareMonitor.HotSpotMode = _config.HotSpotSource;
        _hw = new HardwareMonitor();
        _fps = new PresentMonService();
        if (_config.FpsEnabled && !string.IsNullOrWhiteSpace(_config.PresentMonPath))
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

    protected override void OnExit(ExitEventArgs e)
    {
        _fps.Dispose();
        _hw.Dispose();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        base.OnExit(e);
    }
}