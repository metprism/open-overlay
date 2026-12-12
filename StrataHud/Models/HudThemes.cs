namespace StrataHud.Models;

/// <summary>
/// One-click color schemes, modeled on MangoHud's built-in themes. Each theme tints the
/// HUD background, labels, values, and the per-group metric accents (FPS / CPU / GPU / memory).
/// Empty accent strings fall back to the theme's global value color.
/// </summary>
public sealed class HudTheme
{
    public string Name { get; init; } = "";
    public string Background { get; init; } = "#73000000";
    public string Label { get; init; } = "#99FFFFFF";
    public string Text { get; init; } = "#F2FFFFFF";
    public string Fps { get; init; } = "";
    public string Cpu { get; init; } = "";
    public string Gpu { get; init; } = "";
    public string Mem { get; init; } = "";

    public static readonly HudTheme[] All =
    {
        new() { Name = "Natural", Background = "#73000000", Label = "#99FFFFFF", Text = "#F2FFFFFF" },
        new()
        {
            Name = "Mango Juice", Background = "#8C261200", Label = "#CCFFC46B", Text = "#FFF6E7CF",
            Fps = "#FFB347", Cpu = "#FFD98E32", Gpu = "#FFE0763A", Mem = "#FFCC853D",
        },
        new()
        {
            Name = "Green Tea", Background = "#8C0C160C", Label = "#99C9E6C9", Text = "#FFE9F5E9",
            Fps = "#FF66BB6A", Cpu = "#FF81C784", Gpu = "#FF4CAF50", Mem = "#FFA5D6A7",
        },
        new()
        {
            Name = "Sapphire", Background = "#8C060D1F", Label = "#99BBDEFB", Text = "#FFE3F2FD",
            Fps = "#FF64B5F6", Cpu = "#FF4FC3F7", Gpu = "#FF42A5F5", Mem = "#FF90CAF9",
        },
        new()
        {
            Name = "Synth", Background = "#8C1C0526", Label = "#CCF8BBF0", Text = "#FFF9E8FF",
            Fps = "#FFFF4FD8", Cpu = "#FFB388FF", Gpu = "#FF40C4FF", Mem = "#FFCE93D8",
        },
        new()
        {
            Name = "Crimson", Background = "#8C1C0505", Label = "#99FFCDD2", Text = "#FFFDECEC",
            Fps = "#FFEF5350", Cpu = "#FFFF7043", Gpu = "#FFE53935", Mem = "#FFFFAB91",
        },
    };

    /// <summary>Accent color for a metric row; "" means "use the theme's global value color".</summary>
    public string ColorFor(string metricId) => metricId switch
    {
        "fps" or "fps_low" or "frametime" => Fps,
        var s when s.StartsWith("cpu_", StringComparison.Ordinal) => Cpu,
        var s when s.StartsWith("gpu_", StringComparison.Ordinal) || s == "vram_clock" => Gpu,
        "ram" or "vram" => Mem,
        _ => "",
    };

    public static HudTheme? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null :
        All.FirstOrDefault(t => t.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
}