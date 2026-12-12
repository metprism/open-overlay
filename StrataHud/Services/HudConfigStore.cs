using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using StrataHud.Models;

namespace StrataHud.Services;

/// <summary>Loads/saves the HUD config as JSON in %APPDATA%\StrataHud\config.json.</summary>
public static class HudConfigStore
{
    public static string ConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StrataHud", "config.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static HudConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<HudConfig>(json, Options);
                if (cfg != null)
                {
                    // Merge in any metric ids added in newer versions, placing each new
                    // row next to its neighbours from the default list (the metrics tab
                    // has no reorder UI, so position here is what the user gets).
                    var defaults = HudConfig.DefaultMetrics();
                    var known = cfg.Metrics.Select(m => m.Id).ToHashSet();
                    for (int di = 0; di < defaults.Count; di++)
                    {
                        var def = defaults[di];
                        if (known.Contains(def.Id)) continue;
                        int insertAt = cfg.Metrics.Count; // no known neighbour: append
                        for (int i = di - 1; i >= 0; i--)
                        {
                            int pos = cfg.Metrics.FindIndex(m => m.Id == defaults[i].Id);
                            if (pos >= 0) { insertAt = pos + 1; break; }
                        }
                        cfg.Metrics.Insert(insertAt, def);
                        known.Add(def.Id);
                    }
                    // Drop ids this version no longer provides (retired rows such as the old
                    // FABRIC CLOCK), so a saved config does not resurrect them.
                    var currentIds = defaults.Select(d => d.Id).ToHashSet();
                    cfg.Metrics.RemoveAll(m => !currentIds.Contains(m.Id));

                    // Keep the FPS group at the bottom (stable sort preserves other order).
                    cfg.Metrics = cfg.Metrics
                        .OrderBy(m => HudConfig.IsFpsGroup(m.Id) ? 1 : 0)
                        .ToList();
                    return cfg;
                }
            }
        }
        catch
        {
            // Corrupt config -> fall through to defaults.
        }

        var fresh = new HudConfig();
        Save(fresh);
        return fresh;
    }

    public static void Save(HudConfig config)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config, Options));
    }
}