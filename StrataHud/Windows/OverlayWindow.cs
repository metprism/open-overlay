using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using StrataHud.Models;
using StrataHud.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace StrataHud.Windows;

public partial class OverlayWindow : Window
{
    private HudConfig _config;
    private readonly HardwareMonitor _hw;
    private readonly PresentMonService _fps;
    private readonly DispatcherTimer _timer;
    private readonly List<Row> _rows = new();
    private record Row(MetricEntry Entry, TextBlock Label, TextBlock Value);

    public event Action? PositionMoved;

    public OverlayWindow(HudConfig config, HardwareMonitor hw, PresentMonService fps)
    {
        _config = config;
        _hw = hw;
        _fps = fps;
        InitializeComponent();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Clamp(config.UpdateIntervalMs, 100, 5000)) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();

        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseLeftButtonUp += OnMouseLeftButtonUp;

        ApplyConfig(config);
    }

    public void ApplyConfig(HudConfig config)
    {
        _config = config;
        Left = config.X;
        Top = config.Y;
        _timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(config.UpdateIntervalMs, 100, 5000));
        _fps.SetWindow(config.FpsWindow);
        ApplyAppearance();
        ApplyClickThrough();
        Refresh();
    }

    private void ApplyAppearance()
    {
        RootBorder.Background = _config.ShowBackground ? ParseColor(_config.BackgroundColor, Brushes.Black) : Brushes.Transparent;
        RootBorder.CornerRadius = new CornerRadius(_config.CornerSize);
        RootBorder.Padding = new Thickness(_config.Padding);
        RowsHost.RowDefinitions.Clear();
        RowsHost.Children.Clear();
        _rows.Clear();

        var fontFamily = TryFontFamily(_config.FontFamily);
        var fontSize = Math.Clamp(_config.FontSize * _config.Scale, 6, 96);
        var textColor = ParseColor(_config.TextColor, Brushes.White);
        var labelColor = ParseColor(_config.LabelColor, Brushes.LightGray);

        foreach (var entry in _config.Metrics.Where(m => m.Enabled))
        {
            RowsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = entry.Label,
                FontFamily = fontFamily,
                FontSize = fontSize,
                Foreground = labelColor,
                TextAlignment = TextAlignment.Right,
                Margin = new Thickness(0, 0, 0, 0),
            };
            var value = new TextBlock
            {
                Text = "—",
                FontFamily = fontFamily,
                FontSize = fontSize,
                FontWeight = FontWeights.Bold,
                Foreground = ParseColorOr(entry.Color, textColor),
            };

            Grid.SetColumn(label, 0);
            Grid.SetColumn(value, 2);
            grid.Children.Add(label);
            grid.Children.Add(value);
            Grid.SetRow(grid, _rows.Count);
            RowsHost.Children.Add(grid);
            _rows.Add(new Row(entry, label, value));
        }

        var graphOn = _config.ShowFrametimeGraph && _config.GraphHeight > 0;
        Graph.Visibility = graphOn ? Visibility.Visible : Visibility.Collapsed;
        if (graphOn)
        {
            Graph.Height = Math.Clamp(_config.GraphHeight * _config.Scale, 8, 400);
            var lineColor = ParseColorC(_config.TextColor, Colors.White);
            Graph.Line = new SolidColorBrush(lineColor);
            Graph.Fill = new SolidColorBrush(Color.FromArgb(
                (byte)Math.Round(lineColor.A * 0.30), lineColor.R, lineColor.G, lineColor.B));
        }

        InvalidateMeasure();
    }

    private void Refresh()
    {
        EnsureTopmost();

        var snap = _hw.Snapshot;
        var stats = _fps.GetStats();

        if (Graph.Visibility == Visibility.Visible)
            Graph.SetTimes(_fps.GetFrameTimes(Math.Clamp(_config.FpsWindow, 30, 300)));

        foreach (var row in _rows)
        {
            row.Value.Text = FormatValue(row.Entry.Id, snap, stats);
            row.Value.Visibility = row.Value.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            row.Label.Visibility = row.Value.Visibility;
        }
    }

    private static string FormatValue(string id, HardwareSnapshot s, PresentMonService.FrameStats f) => id switch
    {
        "fps" => f.Fps is { } v ? v.ToString("F0") : "",
        "fps_low" => f.Low1 is { } l ? l.ToString("F0") : "",
        "frametime" => f.FrameTimeMs is { } t ? t.ToString("F1") + " ms" : "",
        // Latency and the frame-gen split show NA while capturing (they are measured, just not
        // available for this game) and stay blank entirely when no capture is running.
        "latency" => f.LatencyMs is { } lm ? lm.ToString("F1") + " ms" : (f.HasFrameData ? "NA" : ""),
        "fg_fps" => f.FrameGenFps is { } gf ? gf.ToString("F0") : (f.HasFrameData ? "NA" : ""),
        "fg_latency" => f.FrameGenLatencyMs is { } gl ? gl.ToString("F1") + " ms" : (f.HasFrameData ? "NA" : ""),
        "cpu_load" => s.CpuLoad is { } c ? c.ToString("F0") + " %" : "",
        "cpu_temp" => s.CpuTemp is { } t2 ? t2.ToString("F0") + " °C" : "",
        "cpu_clock" => s.CpuClock is { } k ? k.ToString("F0") + " MHz" : "",
        "cpu_boost" => s.CpuBoost is { } kb ? kb.ToString("F0") + " MHz" : "",
        "cpu_fabric" => s.CpuFabricClock is { } fc ? fc.ToString("F0") + " MHz" : "",
        "cpu_power" => s.CpuPower is { } p ? p.ToString("F0") + " W" : "",
        "gpu_load" => s.GpuLoad is { } g ? g.ToString("F0") + " %" : "",
        "gpu_temp" => s.GpuTemp is { } t3 ? t3.ToString("F0") + " °C" : "",
        "gpu_hotspot" => s.GpuHotSpot is { } hs ? hs.ToString("F0") + " °C" : "",
        "gpu_memtemp" => s.GpuMemTemp is { } mt ? mt.ToString("F0") + " °C" : "",
        "gpu_voltage" => s.GpuVoltage is { } vol ? vol.ToString("F3") + " V" : "",
        "gpu_clock" => s.GpuClock is { } k2 ? k2.ToString("F0") + " MHz" : "",
        "vram_clock" => s.GpuVramClock is { } vk ? vk.ToString("F0") + " MHz" : "",
        "gpu_crossbar" => s.GpuCrossbarClock is { } xc ? xc.ToString("F0") + " MHz" : "",
        "gpu_fan" => s.GpuFan is { } f2 ? f2.ToString("F0") + " RPM" : "",
        "gpu_power" => s.GpuPower is { } p2 ? p2.ToString("F0") + " W" : "",
        "ram" => s.RamUsed is { } ru && s.RamTotal is { } rt ? ru.ToString("F1") + " / " + rt.ToString("F0") + " GiB" : "",
        // MiB shown as "MB" (Afterburner/HWiNFO convention), integer precision.
        "vram" => s.VramUsed is { } vu && s.VramTotal is { } vt
            ? ((long)Math.Round(vu)) + " / " + ((long)Math.Round(vt)) + " MB"
            : "",
        _ => "",
    };

    /// <summary>Snap the HUD to a corner of the PRIMARY screen (GOverlay-style). Fires PositionMoved so it persists.</summary>
    public void PlaceAtCorner(int corner)
    {
        // Corners are relative to the primary monitor, not the whole virtual desktop,
        // so "top right" never lands on a secondary screen.
        var prim = System.Windows.Forms.Screen.PrimaryScreen?.Bounds
                   ?? System.Windows.Forms.SystemInformation.VirtualScreen; // pixels
        double scale = 1.0;
        if (PresentationSource.FromVisual(this) is { CompositionTarget: { } ct } && ct.TransformFromDevice.M11 > 0)
            scale = ct.TransformFromDevice.M11;

        double left = prim.Left / scale, top = prim.Top / scale;
        double w = prim.Width / scale, h = prim.Height / scale;
        const double margin = 16;
        double ow = ActualWidth > 1 ? ActualWidth : 240;
        double oh = ActualHeight > 1 ? ActualHeight : 240;

        double x = corner is 1 or 3 ? left + w - ow - margin : left + margin;
        double y = corner >= 2 ? top + h - oh - margin : top + margin;

        Left = Math.Clamp(x, left, Math.Max(left, left + w - ow));
        Top = Math.Clamp(y, top, Math.Max(top, top + h - oh));
        _config.X = Left;
        _config.Y = Top;
        PositionMoved?.Invoke();
    }

    // ---------- position / click-through / hotkey ----------

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_HOTKEY = 0x0312;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private bool _dragging;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, GWL_EXSTYLE, GetWindowLong(handle, GWL_EXSTYLE) | WS_EX_TOOLWINDOW);
        // ApplyConfig() runs from the constructor, before this window has a native handle, so
        // click-through was silently skipped there and the HUD swallowed every click on its own
        // area. The extended style can only be set once the HWND exists.
        ApplyClickThrough();
        HwndSource.FromHwnd(handle)?.AddHook(WndProc);
        RegisterHotKey(handle, 0xF10, 0, 0x79 /* VK_F10 */);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == 0xF10)
        {
            Visibility = Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            handled = true;
        }
        else if (msg == WM_WINDOWPOSCHANGING)
        {
            // Games and benchmark tools (FurMark, 3DMark, etc.) can try to push our window
            // down the z-order when they activate. Force it back to the topmost band.
            var pos = System.Runtime.InteropServices.Marshal.PtrToStructure<WINDOWPOS>(lParam);
            if (pos.hwndInsertAfter != HWND_TOPMOST)
            {
                pos.hwndInsertAfter = HWND_TOPMOST;
                System.Runtime.InteropServices.Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>Periodically re-assert TOPMOST so the HUD survives other apps stealing
    /// the top z-order slot (common with fullscreen benchmark tools and launchers).</summary>
    private void EnsureTopmost()
    {
        if (Visibility != Visibility.Visible) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        SetWindowPos(handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        ApplyClickThrough(); // self-healing: some tools reset the extended style
    }

    private void ApplyClickThrough()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        int style = GetWindowLong(handle, GWL_EXSTYLE);
        style = _config.LockPosition
            ? style | WS_EX_TRANSPARENT
            : style & ~WS_EX_TRANSPARENT;
        SetWindowLong(handle, GWL_EXSTYLE, style);
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_config.LockPosition) return;
        _dragging = true;
        try { DragMove(); } catch { _dragging = false; }
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _config.X = Left;
        _config.Y = Top;
        PositionMoved?.Invoke();
    }

    // ---------- helpers ----------

    internal static Brush ParseColor(string hex, Brush fallback)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(hex)) return fallback;
            var color = (Color)ColorConverter.ConvertFromString(hex);
            return new SolidColorBrush(color);
        }
        catch { return fallback; }
    }

    private static Color ParseColorC(string hex, Color fallback)
    {
        try { return string.IsNullOrWhiteSpace(hex) ? fallback : (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }

    private static Brush ParseColorOr(string? hex, Brush fallback) =>
        string.IsNullOrWhiteSpace(hex) ? fallback : ParseColor(hex!, fallback);

    private static FontFamily TryFontFamily(string name)
    {
        try { return new FontFamily(name); }
        catch { return new FontFamily("Consolas"); }
    }

    protected override void OnClosed(EventArgs e)
    {
        try { UnregisterHotKey(new WindowInteropHelper(this).Handle, 0xF10); } catch { }
        _timer.Stop();
        base.OnClosed(e);
    }
}