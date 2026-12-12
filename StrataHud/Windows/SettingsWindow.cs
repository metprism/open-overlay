using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using StrataHud.Models;
using StrataHud.Services;
using WinForms = System.Windows.Forms;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using FontFamily = System.Windows.Media.FontFamily;

namespace StrataHud.Windows;

public class MetricItem : INotifyPropertyChanged
{
    private string _label = "", _color = "";
    private bool _enabled = true;
    private Brush _rowBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255)); // "unset" hint

    public string Id { get; init; } = "";
    public string Label { get => _label; set { _label = value; OnChanged(); } }
    public bool Enabled { get => _enabled; set { _enabled = value; OnChanged(); } }

    public string Color
    {
        get => _color;
        set
        {
            _color = value;
            RowBrush = string.IsNullOrWhiteSpace(value)
                ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 255, 255, 255))
                : SafeBrush(value);
            OnChanged();
        }
    }

    public Brush RowBrush
    {
        get => _rowBrush;
        set { _rowBrush = value; OnChanged(); }
    }

    internal static Brush SafeBrush(string hex)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); }
        catch { return Brushes.Transparent; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([System.Runtime.CompilerServices.CallerMemberName] string? n = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public MetricEntry ToEntry() => new() { Id = Id, Label = Label, Enabled = Enabled, Color = Color };
}

public class PresetInfo
{
    public string Name = "";
    public string FileName = "";
    public DateTime Modified;
    public override string ToString() => $"{Name}   ({Modified:yyyy-MM-dd HH:mm})";
}

public partial class SettingsWindow : Window
{
    private readonly HudConfig _config;
    private readonly OverlayWindow _overlay;
    private readonly PresentMonService _fps;
    private readonly List<MetricItem> _metricItems = new();
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _previewTimer;
    private (int Fps, bool Unlock) _lastLimiterState = (-1, false);

    private static string PresetFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StrataHud", "presets");

    private static readonly Dictionary<string, string> SampleValues = new()
    {
        ["fps"] = "144", ["fps_low"] = "101", ["frametime"] = "6.9 ms",
        ["cpu_load"] = "23 %", ["cpu_temp"] = "58 °C", ["cpu_clock"] = "4500 MHz", ["cpu_boost"] = "5200 MHz", ["cpu_power"] = "65 W",
        ["cpu_fabric"] = "2033 MHz",
        ["gpu_load"] = "87 %", ["gpu_temp"] = "64 °C", ["gpu_hotspot"] = "78 °C",
        ["gpu_memtemp"] = "70 °C", ["gpu_voltage"] = "1.050 V", ["gpu_clock"] = "2619 MHz",
        ["gpu_fan"] = "1450 RPM", ["gpu_power"] = "210 W", ["vram_clock"] = "11202 MHz",
        ["ram"] = "8.2 / 16 GiB", ["vram"] = "12288 / 16384 MB",
        ["gpu_crossbar"] = "2625 MHz",
    };

    public SettingsWindow(HudConfig config, OverlayWindow overlay, PresentMonService fps)
    {
        _config = config;
        _overlay = overlay;
        _fps = fps;
        InitializeComponent();

        // Fonts
        CmbFont.Items.Add("Consolas");
        foreach (var f in Fonts.SystemFontFamilies
                     .Select(f => f.FamilyNames.Values.FirstOrDefault())
                     .Where(n => n != null && !n.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)))
            if (!CmbFont.Items.Contains(f!)) CmbFont.Items.Add(f!);

        foreach (var m in _config.Metrics)
        {
            var item = new MetricItem { Id = m.Id, Label = m.Label, Enabled = m.Enabled };
            item.Color = m.Color; // sets RowBrush
            _metricItems.Add(item);
        }
        MetricsList.ItemsSource = _metricItems;

        BuildThemeButtons();

        Nav.SelectedIndex = 0;
        LoadFromConfig();
        RefreshPresets();

        BtnApply.Click += (_, _) => { ApplyToConfig(); SyncFps(); SyncFrameLimiter(); _overlay.ApplyConfig(_config); };
        BtnSave.Click += (_, _) => { ApplyToConfig(); SyncFps(); SyncFrameLimiter(); HudConfigStore.Save(_config); };
        BtnReset.Click += (_, _) => ResetToDefaults();
        BtnBrowse.Click += (_, _) =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "PresentMon|presentmon*.exe|All files|*.*" };
            if (dlg.ShowDialog() == true) TxtPresentMonPath.Text = dlg.FileName;
        };
        BtnDetect.Click += (_, _) =>
        {
            var found = PresentMonService.AutoDetect();
            if (found != null)
            {
                TxtPresentMonPath.Text = found;
                TxtFpsStatus.Text = PresentMonService.BundledExeExists
                    ? $"Using the PresentMon {PresentMonService.BundledVersion} build shipped with Open Overlay: {found}"
                    : $"Found PresentMon console app: {found}";
            }
            else
            {
                TxtFpsStatus.Text = "No PresentMon console app found in the usual install locations — use Browse… or download it from intel.github.io/PresentMon.";
            }
        };
        BtnRestartFps.Click += (_, _) => RestartFps();

        BtnCornerTL.Click += (_, _) => SnapCorner(0);
        BtnCornerTR.Click += (_, _) => SnapCorner(1);
        BtnCornerBL.Click += (_, _) => SnapCorner(2);
        BtnCornerBR.Click += (_, _) => SnapCorner(3);

        BtnPresetSave.Click += (_, _) => SavePreset();
        BtnPresetApply.Click += (_, _) => ApplySelectedPreset();
        BtnPresetDelete.Click += (_, _) => DeleteSelectedPreset();
        BtnPresetFolder.Click += (_, _) =>
        {
            Directory.CreateDirectory(PresetFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{PresetFolder}\"") { UseShellExecute = true });
        };

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _statusTimer.Tick += (_, _) =>
        {
            TxtFpsStatus.Text =
                _fps.IsRunning && !string.IsNullOrEmpty(_fps.TargetApp)
                    ? $"{_fps.Status} — tracking {_fps.TargetApp}"
                    : _fps.Status;
            TxtHWiNFOStatus.Text = HWiNFOStatusLine();
        };
        _statusTimer.Start();

        CmbHotSpotSource.ItemsSource = new[]
        {
            "Automatic (built-in, HWiNFO fallback)",
            "HWiNFO only",
            "Built-in only",
        };
        CmbHotSpotSource.SelectedIndex = ModeToIndex(_config.HotSpotSource);
        TxtHWiNFOStatus.Text = HWiNFOStatusLine();

        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _previewTimer.Tick += (_, _) => UpdatePreview();
        _previewTimer.Start();

        Closed += (_, _) => { _statusTimer.Stop(); _previewTimer.Stop(); };
        TxtFpsStatus.Text = _fps.Status;
    }

    private void Sld_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblFontSize == null || LblScale == null) return; // firing during InitializeComponent
        LblFontSize.Text = ((int)SldFontSize.Value).ToString();
        LblScale.Text = SldScale.Value.ToString("0.##");
    }

    // ---------- navigation ----------

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PageAppearance == null) return; // firing during InitializeComponent
        PageAppearance.Visibility = Nav.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageMetrics.Visibility = Nav.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageFps.Visibility = Nav.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        PagePresets.Visibility = Nav.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        if (Nav.SelectedIndex == 3) RefreshPresets();
    }

    // ---------- live preview ----------

    private void UpdatePreview()
    {
        if (PreviewRows == null) return;

        var bg = ChkShowBackground.IsChecked == true
            ? MetricItem.SafeBrush(TxtBgColor.Text)
            : Brushes.Transparent;
        if (bg is SolidColorBrush sb && sb.Color.A == 255 && ChkShowBackground.IsChecked == true)
            bg = new SolidColorBrush(Color.FromArgb(0x73, sb.Color.R, sb.Color.G, sb.Color.B)); // hint of transparency like the real HUD
        PreviewHud.Background = bg;
        PreviewHud.CornerRadius = new CornerRadius(Math.Max(0, Dbl(TxtCorner.Text, 6)) * 0.8);
        PreviewHud.Padding = new Thickness(Math.Max(0, Dbl(TxtPadding.Text, 8)) * 0.8);

        var fontFamily = TryFont(TxtFontName());
        var fontSize = Math.Clamp(SldFontSize.Value * SldScale.Value * 0.8, 6, 48);
        var labelBrush = MetricItem.SafeBrush(TxtLabelColor.Text);
        var valueBrush = MetricItem.SafeBrush(TxtTextColor.Text);

        PreviewRows.Children.Clear();
        foreach (var item in _metricItems.Where(i => i.Enabled))
        {
            var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = item.Label,
                FontFamily = fontFamily,
                FontSize = fontSize,
                Foreground = labelBrush,
                TextAlignment = TextAlignment.Right,
            };
            var value = new TextBlock
            {
                Text = SampleValues.TryGetValue(item.Id, out var sv) ? sv : "—",
                FontFamily = fontFamily,
                FontSize = fontSize,
                FontWeight = FontWeights.Bold,
                Foreground = string.IsNullOrWhiteSpace(item.Color) ? valueBrush : item.RowBrush,
            };

            Grid.SetColumn(label, 0);
            Grid.SetColumn(value, 2);
            grid.Children.Add(label);
            grid.Children.Add(value);
            PreviewRows.Children.Add(grid);
        }

        // Keep swatches in sync with the hex boxes.
        BtnSwText.Background = MetricItem.SafeBrush(TxtTextColor.Text);
        BtnSwLabel.Background = MetricItem.SafeBrush(TxtLabelColor.Text);
        BtnSwBg.Background = MetricItem.SafeBrush(TxtBgColor.Text);
        LblFontSize.Text = ((int)SldFontSize.Value).ToString();
        LblScale.Text = SldScale.Value.ToString("0.##");
    }

    private string TxtFontName() => string.IsNullOrWhiteSpace(CmbFont.Text) ? "Consolas" : CmbFont.Text.Trim();

    // ---------- color pickers ----------

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        var target = sender switch
        {
            Button b when b == BtnSwText => TxtTextColor,
            Button b when b == BtnSwLabel => TxtLabelColor,
            Button b when b == BtnSwBg => TxtBgColor,
            _ => null,
        };
        if (target == null) return;
        var picked = PickColor(target.Text);
        if (picked != null) target.Text = picked;
    }

    private void RowSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MetricItem item })
        {
            var picked = PickColor(item.Color);
            if (picked != null) item.Color = picked;
        }
    }

    private void RowSwatch_Clear(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button { DataContext: MetricItem item })
            item.Color = "";
        e.Handled = true;
    }

    /// <summary>Opens the WinForms color dialog; preserves any existing alpha channel.</summary>
    private static string? PickColor(string currentHex)
    {
        Color current = Colors.White;
        try
        {
            if (!string.IsNullOrWhiteSpace(currentHex))
                current = (Color)ColorConverter.ConvertFromString(currentHex);
        }
        catch { /* keep white default */ }

        using var dlg = new WinForms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.Color.FromArgb(current.A, current.R, current.G, current.B),
        };
        if (dlg.ShowDialog() != WinForms.DialogResult.OK) return null;
        return $"#{current.A:X2}{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
    }

    private void SnapCorner(int corner)
    {
        _overlay.PlaceAtCorner(corner);
        TxtX.Text = Fmt(_config.X);
        TxtY.Text = Fmt(_config.Y);
    }

    // ---------- themes (MangoHud-style one-click color schemes) ----------

    private void BuildThemeButtons()
    {
        ThemePanel.Children.Clear();
        foreach (var t in HudTheme.All)
        {
            var panel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            panel.Children.Add(new TextBlock
            {
                Text = t.Name,
                FontWeight = FontWeights.SemiBold,
                Foreground = MetricItem.SafeBrush(t.Text),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
            });
            foreach (var accent in new[] { t.Fps, t.Cpu, t.Gpu, t.Mem })
            {
                if (string.IsNullOrWhiteSpace(accent)) continue;
                panel.Children.Add(new Border
                {
                    Width = 10,
                    Height = 10,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(5, 0, 0, 0),
                    Background = MetricItem.SafeBrush(accent),
                    VerticalAlignment = System.Windows.VerticalAlignment.Center,
                });
            }

            var btn = new Button
            {
                Content = panel,
                Tag = t.Name,
                Background = MetricItem.SafeBrush(t.Background),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                ToolTip = $"Apply the \"{t.Name}\" theme",
            };
            btn.Click += (_, _) => ApplyTheme(t);
            ThemePanel.Children.Add(btn);
        }
    }

    /// <summary>Applies a theme to the live config, the editor controls, the preview and the HUD itself.</summary>
    private void ApplyTheme(HudTheme t)
    {
        _config.Theme = t.Name;
        TxtTextColor.Text = t.Text;
        TxtLabelColor.Text = t.Label;
        TxtBgColor.Text = t.Background;
        foreach (var item in _metricItems)
            item.Color = t.ColorFor(item.Id);
        MarkSelectedTheme(t.Name);
        UpdatePreview();
        ApplyToConfig();
        _overlay.ApplyConfig(_config);
    }

    private void MarkSelectedTheme(string? name)
    {
        var t = HudTheme.Find(name);
        foreach (var child in ThemePanel.Children.OfType<Button>())
        {
            bool sel = string.Equals(child.Tag as string, name, StringComparison.OrdinalIgnoreCase);
            child.BorderThickness = new Thickness(sel ? 2 : 1);
            child.BorderBrush = sel
                ? MetricItem.SafeBrush(!string.IsNullOrWhiteSpace(t?.Fps) ? t!.Fps : (t?.Text ?? "#FFFFFFFF"))
                : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        }
    }

    // ---------- config <-> controls ----------

    private void LoadFromConfig()
    {
        TxtX.Text = Fmt(_config.X);
        TxtY.Text = Fmt(_config.Y);
        SldFontSize.Value = Math.Clamp(_config.FontSize, 8, 48);
        SldScale.Value = Math.Clamp(_config.Scale, 0.5, 3);
        CmbFont.Text = _config.FontFamily;
        TxtTextColor.Text = _config.TextColor;
        TxtLabelColor.Text = _config.LabelColor;
        TxtBgColor.Text = _config.BackgroundColor;
        ChkShowBackground.IsChecked = _config.ShowBackground;
        TxtCorner.Text = Fmt(_config.CornerSize);
        TxtPadding.Text = Fmt(_config.Padding);
        TxtUpdateMs.Text = _config.UpdateIntervalMs.ToString();
        TxtFpsWindow.Text = _config.FpsWindow.ToString();
        ChkLockPosition.IsChecked = _config.LockPosition;
        ChkFpsEnabled.IsChecked = _config.FpsEnabled;
        TxtPresentMonPath.Text = _config.PresentMonPath;
        TxtProcFilter.Text = _config.PresentMonProcessFilter;
        // With no path configured the capture is automatic, so show which PresentMon that picked.
        TxtFpsStatus.Text = string.IsNullOrWhiteSpace(_config.PresentMonPath) && _fps.CurrentSource.Length == 0
            ? PresentMonService.ResolveConfigured(null) is { } auto
                ? $"Auto — using {auto}"
                : "Auto-detection found no PresentMon on this PC — browse to presentmon.exe to enable capture"
            : _fps.Status;
        ChkFpsLimit.IsChecked = _config.FpsLimitEnabled;
        TxtFpsLimit.Text = Math.Clamp(_config.FpsLimit, 1, NvFrameLimiter.MaxFps).ToString();
        ChkFpsUnlock.IsChecked = _config.FpsUnlockAboveRefresh;
        TxtFpsLimitStatus.Text = NvFrameLimiter.DescribeCurrent();
        _lastLimiterState = NvFrameLimiter.CurrentState() ?? _lastLimiterState;
        ChkGraph.IsChecked = _config.ShowFrametimeGraph;
        TxtGraphHeight.Text = _config.GraphHeight.ToString();
        MarkSelectedTheme(_config.Theme);
        CmbHotSpotSource.SelectedIndex = ModeToIndex(_config.HotSpotSource);
        TxtHWiNFOStatus.Text = HWiNFOStatusLine();
        UpdatePreview();
    }

    // ---------- HOT SPOT source ----------

    private static string IndexToMode(int i) => i switch
    {
        1 => "HWiNFO",
        2 => "BuiltIn",
        _ => "Auto",
    };

    private static int ModeToIndex(string mode) => mode switch
    {
        "HWiNFO" => 1,
        "BuiltIn" => 2,
        _ => 0,
    };

    private static string HWiNFOStatusLine()
    {
        if (HardwareMonitor.HotSpotMode.Equals("BuiltIn", StringComparison.OrdinalIgnoreCase))
            return "HWiNFO is not read (Built-in only).";

        // HWiNFO is freeware and is never shipped with the overlay, so the most we can do is
        // report what is installed and whether it is new enough to publish the readings we use.
        var version = HwiNfoSensorSource.VersionStatus();
        if (HardwareMonitor.HWiNFOConnected)
            return $"{version}; shared memory: connected.";
        return $"{version}; shared memory not found — open HWiNFO → Settings → Integration → enable “Shared Memory Support” (free builds switch it off after 12 hours).";
    }

    private void ApplyToConfig()
    {
        _config.X = Dbl(TxtX.Text, _config.X);
        _config.Y = Dbl(TxtY.Text, _config.Y);
        _config.Scale = Math.Clamp(SldScale.Value, 0.25, 8);
        _config.FontSize = Math.Clamp(SldFontSize.Value, 6, 96);
        _config.FontFamily = TxtFontName();
        _config.TextColor = TxtTextColor.Text.Trim();
        _config.LabelColor = TxtLabelColor.Text.Trim();
        _config.BackgroundColor = TxtBgColor.Text.Trim();
        _config.ShowBackground = ChkShowBackground.IsChecked == true;
        _config.CornerSize = Math.Max(0, Dbl(TxtCorner.Text, _config.CornerSize));
        _config.Padding = Math.Max(0, Dbl(TxtPadding.Text, _config.Padding));
        _config.UpdateIntervalMs = (int)Math.Clamp(Dbl(TxtUpdateMs.Text, _config.UpdateIntervalMs), 100, 5000);
        _config.FpsWindow = (int)Math.Clamp(Dbl(TxtFpsWindow.Text, _config.FpsWindow), 10, 5000);
        _config.LockPosition = ChkLockPosition.IsChecked == true;
        _config.FpsEnabled = ChkFpsEnabled.IsChecked == true;
        _config.PresentMonPath = TxtPresentMonPath.Text.Trim();
        _config.PresentMonProcessFilter = TxtProcFilter.Text.Trim();
        _config.FpsLimitEnabled = ChkFpsLimit.IsChecked == true;
        _config.FpsLimit = (int)Math.Clamp(Dbl(TxtFpsLimit.Text, _config.FpsLimit), 1, NvFrameLimiter.MaxFps);
        _config.FpsUnlockAboveRefresh = ChkFpsUnlock.IsChecked == true;
        _config.ShowFrametimeGraph = ChkGraph.IsChecked == true;
        _config.GraphHeight = (int)Math.Clamp(Dbl(TxtGraphHeight.Text, _config.GraphHeight), 0, 400);
        _config.HotSpotSource = IndexToMode(CmbHotSpotSource.SelectedIndex);
        HardwareMonitor.HotSpotMode = _config.HotSpotSource;
        _config.Metrics = _metricItems.Select(i => i.ToEntry()).ToList();
    }

    private void ResetToDefaults()
    {
        var d = new HudConfig();
        _config.X = d.X; _config.Y = d.Y; _config.Scale = d.Scale;
        _config.FontFamily = d.FontFamily; _config.FontSize = d.FontSize;
        _config.TextColor = d.TextColor; _config.LabelColor = d.LabelColor;
        _config.BackgroundColor = d.BackgroundColor; _config.ShowBackground = d.ShowBackground;
        _config.CornerSize = d.CornerSize; _config.Padding = d.Padding;
        _config.UpdateIntervalMs = d.UpdateIntervalMs; _config.FpsWindow = d.FpsWindow;
        _config.LockPosition = d.LockPosition;
        _config.ShowFrametimeGraph = d.ShowFrametimeGraph; _config.GraphHeight = d.GraphHeight;
        _config.Theme = d.Theme;

        var defaults = HudConfig.DefaultMetrics();
        foreach (var item in _metricItems)
        {
            var def = defaults.FirstOrDefault(m => m.Id == item.Id);
            if (def == null) continue;
            item.Label = def.Label;
            item.Enabled = def.Enabled;
            item.Color = "";
        }

        LoadFromConfig();
        ApplyToConfig();
        _overlay.ApplyConfig(_config);
    }

    private void RestartFps()
    {
        ApplyToConfig();
        // An empty path is not "off": Start() resolves the bundled or detected PresentMon itself.
        if (_config.FpsEnabled)
            _fps.Start(_config.PresentMonPath, _config.PresentMonProcessFilter);
        else
            _fps.Stop();
        TxtFpsStatus.Text = _fps.Status;
    }

    /// <summary>Restart capture only when the enabled state, exe path, or process filter changed.</summary>
    private void SyncFps()
    {
        var resolved = _config.FpsEnabled ? PresentMonService.ResolveConfigured(_config.PresentMonPath) : null;
        var wantSource = resolved != null
            ? resolved + "|" + _config.PresentMonProcessFilter.Trim()
            : "";
        if (wantSource == _fps.CurrentSource && (_fps.IsRunning || wantSource == "")) return;
        RestartFps();
    }

    /// <summary>
    /// Push the frame-limiter choices into the NVIDIA driver, but only when they changed —
    /// writing driver settings on every Apply would churn the driver profile.
    /// </summary>
    private void SyncFrameLimiter()
    {
        int wanted = _config.FpsLimitEnabled ? Math.Clamp(_config.FpsLimit, 1, NvFrameLimiter.MaxFps) : 0;
        var state = (wanted, _config.FpsUnlockAboveRefresh);
        if (state == _lastLimiterState) return;

        var (ok, message, vsyncRestore) = NvFrameLimiter.Apply(wanted, _config.FpsUnlockAboveRefresh, (uint)_config.FpsVsyncRestoreValue);
        _config.FpsVsyncRestoreValue = (int)vsyncRestore;
        TxtFpsLimitStatus.Text = message;
        // A driver change outlives the window, so persist the config with it.
        if (ok) HudConfigStore.Save(_config);
        // Only remember it as applied when the driver actually took it.
        _lastLimiterState = ok ? state : _lastLimiterState;
    }

    // ---------- presets ----------

    private void RefreshPresets()
    {
        var list = new List<PresetInfo>();
        try
        {
            foreach (var file in Directory.GetFiles(PresetFolder, "*.json"))
            {
                var fi = new FileInfo(file);
                list.Add(new PresetInfo
                {
                    Name = Path.GetFileNameWithoutExtension(file),
                    FileName = file,
                    Modified = fi.LastWriteTime,
                });
            }
        }
        catch { /* folder may not exist yet */ }
        PresetList.ItemsSource = list.OrderByDescending(p => p.Modified).ToList();
    }

    private void SavePreset()
    {
        ApplyToConfig();
        var name = Microsoft.VisualBasic.Interaction.InputBox("Preset name:", "Save preset", "My look").Trim();
        if (string.IsNullOrEmpty(name)) return;
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');

        Directory.CreateDirectory(PresetFolder);
        var path = Path.Combine(PresetFolder, name + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(_config, new JsonSerializerOptions { WriteIndented = true }));
        RefreshPresets();
    }

    private void ApplySelectedPreset()
    {
        if (PresetList.SelectedItem is not PresetInfo preset) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<HudConfig>(File.ReadAllText(preset.FileName));
            if (loaded == null) return;
            CopyFrom(loaded);

            // Rebuild metric rows from the preset.
            _metricItems.Clear();
            foreach (var m in _config.Metrics)
            {
                var item = new MetricItem { Id = m.Id, Label = m.Label, Enabled = m.Enabled };
                item.Color = m.Color;
                _metricItems.Add(item);
            }
            MetricsList.ItemsSource = null;
            MetricsList.ItemsSource = _metricItems;

            LoadFromConfig();
            ApplyToConfig();
            _overlay.ApplyConfig(_config);
        }
        catch
        {
            // Corrupt preset file; ignore.
        }
    }

    private void DeleteSelectedPreset()
    {
        if (PresetList.SelectedItem is not PresetInfo preset) return;
        try { File.Delete(preset.FileName); } catch { }
        RefreshPresets();
    }

    /// <summary>Copies every field from src into this window's live config object (keeps references valid).</summary>
    private void CopyFrom(HudConfig src)
    {
        _config.X = src.X; _config.Y = src.Y;
        _config.Scale = src.Scale; _config.FontFamily = src.FontFamily; _config.FontSize = src.FontSize;
        _config.TextColor = src.TextColor; _config.LabelColor = src.LabelColor;
        _config.BackgroundColor = src.BackgroundColor; _config.ShowBackground = src.ShowBackground;
        _config.CornerSize = src.CornerSize; _config.Padding = src.Padding;
        _config.UpdateIntervalMs = src.UpdateIntervalMs; _config.FpsWindow = src.FpsWindow;
        _config.LockPosition = src.LockPosition;
        _config.ShowFrametimeGraph = src.ShowFrametimeGraph; _config.GraphHeight = src.GraphHeight;
        _config.FpsEnabled = src.FpsEnabled;
        _config.PresentMonPath = src.PresentMonPath;
        _config.PresentMonProcessFilter = src.PresentMonProcessFilter;
        _config.Theme = src.Theme;
        _config.Metrics = src.Metrics.Select(m => new MetricEntry { Id = m.Id, Label = m.Label, Enabled = m.Enabled, Color = m.Color }).ToList();
    }

    // ---------- helpers ----------

    private static string Fmt(double v) => v.ToString("0.##");
    private static double Dbl(string s, double fallback) =>
        double.TryParse(s, out var v) ? v : fallback;
    private static FontFamily TryFont(string name)
    {
        try { return new FontFamily(name); }
        catch { return new FontFamily("Consolas"); }
    }
}