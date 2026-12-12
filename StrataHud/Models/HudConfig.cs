using System.Text.Json.Serialization;

namespace StrataHud.Models;

/// <summary>One toggleable HUD row, MangoHud-style.</summary>
public class MetricEntry
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Optional per-row color override (hex, e.g. "#FF5555"). Empty = use global text color.</summary>
    public string Color { get; set; } = "";
}

public class HudConfig
{
    // Position / appearance
    public double X { get; set; } = 40;
    public double Y { get; set; } = 40;
    public double Scale { get; set; } = 1.0;
    public string FontFamily { get; set; } = "Consolas";
    public double FontSize { get; set; } = 16;
    public string TextColor { get; set; } = "#F2FFFFFF";
    public string LabelColor { get; set; } = "#99FFFFFF";
    public string BackgroundColor { get; set; } = "#73000000";
    public bool ShowBackground { get; set; } = true;
    /// <summary>Active built-in theme name (see HudTheme.All). Colors below are kept in sync when a theme is picked.</summary>
    public string Theme { get; set; } = "Natural";
    public double CornerSize { get; set; } = 6;
    public double Padding { get; set; } = 8;

    // Behavior
    public int UpdateIntervalMs { get; set; } = 500;
    /// <summary>When true the overlay is click-through (games keep mouse focus). Disable to drag it around.</summary>
    public bool LockPosition { get; set; } = true;
    /// <summary>Number of frames kept for FPS average / 1% low.</summary>
    public int FpsWindow { get; set; } = 250;
    /// <summary>Show a frametime area graph beneath the metric rows.</summary>
    public bool ShowFrametimeGraph { get; set; } = true;
    /// <summary>
    /// Where HOT SPOT comes from: "Auto" = built-in sensors first, HWiNFO shared memory as the
    /// fallback (recommended); "HWiNFO" = HWiNFO only; "BuiltIn" = never read HWiNFO.
    /// </summary>
    public string HotSpotSource { get; set; } = "Auto";
    /// <summary>Graph height in DIPs at scale 1.0 (0 hides it).</summary>
    public int GraphHeight { get; set; } = 56;

    // FPS capture (PresentMon)
    public string PresentMonPath { get; set; } = "";
    /// <summary>Optional process-name filter for PresentMon, e.g. "game.exe". Empty = all processes.</summary>
    public string PresentMonProcessFilter { get; set; } = "";
    public bool FpsEnabled { get; set; } = true;

    /// <summary>
    /// Ask the NVIDIA driver to cap the game's real frame rate (its "Max Frame Rate" setting).
    /// Off means the driver imposes no cap.
    /// </summary>
    public bool FpsLimitEnabled { get; set; } = false;
    /// <summary>Frame rate the driver caps the game at, 1-1023. Only used when FpsLimitEnabled is true.</summary>
    public int FpsLimit { get; set; } = 144;
    /// <summary>
    /// Unlock frames past the monitor's refresh rate in windowed / borderless play by forcing the
    /// driver's Vertical Sync off. Off restores the driver default (follow the game).
    /// </summary>
    public bool FpsUnlockAboveRefresh { get; set; } = false;
    /// <summary>
    /// The driver's own Vertical Sync value saved before Open Overlay forced it off, so switching
    /// the unlock back off restores the user's Control Panel setting. 0 = never changed anything.
    /// </summary>
    public int FpsVsyncRestoreValue { get; set; } = 0;

    [JsonExtensionData]
    public Dictionary<string, object> Extra { get; set; } = new();

    public List<MetricEntry> Metrics { get; set; } = DefaultMetrics();

    public static List<MetricEntry> DefaultMetrics() => new()
    {
        new() { Id = "cpu_load",        Label = "CPU",        Enabled = true },
        new() { Id = "cpu_temp",        Label = "CPU TEMP",   Enabled = true },
        new() { Id = "cpu_clock",       Label = "CPU CLOCK",  Enabled = false },
        new() { Id = "cpu_boost",       Label = "CPU BOOST",  Enabled = true },
        new() { Id = "cpu_fabric",      Label = "FABRIC CLOCK", Enabled = true },
        new() { Id = "cpu_power",       Label = "CPU PWR",    Enabled = false },
        new() { Id = "gpu_load",        Label = "GPU",        Enabled = true },
        new() { Id = "gpu_temp",        Label = "GPU TEMP",   Enabled = true },
        new() { Id = "gpu_hotspot",     Label = "HOT SPOT",   Enabled = true },
        new() { Id = "gpu_memtemp",     Label = "MEM TEMP",   Enabled = true },
        new() { Id = "gpu_voltage",     Label = "GPU VOLT",   Enabled = true },
        new() { Id = "gpu_clock",       Label = "GPU CLOCK",  Enabled = false },
        new() { Id = "vram_clock",      Label = "VRAM CLOCK", Enabled = true },
        // HWiNFO's own "GPU Crossbar Clock" reading; NVAPI/NVML have no such domain, so the
        // SM clock is only ever a fallback when HWiNFO isn't publishing.
        new() { Id = "gpu_crossbar",    Label = "CROSSBAR CLOCK", Enabled = true },
        new() { Id = "gpu_fan",         Label = "FAN",        Enabled = false },
        new() { Id = "gpu_power",       Label = "GPU PWR",    Enabled = false },
        new() { Id = "ram",             Label = "RAM",        Enabled = true },
        new() { Id = "vram",            Label = "VRAM",       Enabled = true },
        // FPS group last, per user preference.
        new() { Id = "fps",             Label = "FPS",        Enabled = true },
        new() { Id = "fps_low",         Label = "1% LOW",     Enabled = true },
        new() { Id = "frametime",       Label = "FRAME TIME", Enabled = true },
        // PresentMon latency + frame-generation split (DLSS/FSR), kept with the FPS group.
        new() { Id = "latency",         Label = "LATENCY",    Enabled = true },
        new() { Id = "fg_fps",          Label = "FRAME GEN FPS", Enabled = true },
        new() { Id = "fg_latency",      Label = "FRAME GEN LATENCY", Enabled = true },
    };

    /// <summary>True for the PresentMon-driven rows (FPS, 1% low, frametime, latency, frame gen).</summary>
    public static bool IsFpsGroup(string id) =>
        id is "fps" or "fps_low" or "frametime" or "latency" or "fg_fps" or "fg_latency";

    public MetricEntry? Metric(string id) => Metrics.FirstOrDefault(m => m.Id == id);
}