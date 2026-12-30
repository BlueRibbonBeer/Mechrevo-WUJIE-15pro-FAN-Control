using System.IO;
using System.Text.Json;
using McrFanControl.Models;

namespace McrFanControl.Services;

public class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string ConfigPath { get; }

    public ConfigService(string? configPath = null)
    {
        ConfigPath = configPath ?? Path.Combine(AppContext.BaseDirectory, "mcr_fan_config.json");
    }

    public FanConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<FanConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    if (cfg.Fan1Curve.Count < 2) cfg.Fan1Curve = FanConfig.CreateDefaultBalancedCurve();
                    if (cfg.Fan2Curve.Count < 2) cfg.Fan2Curve = FanConfig.CreateDefaultBalancedCurve();
                    cfg.Strategy ??= new FanStrategySettings();
                    return cfg;
                }
            }
        }
        catch
        {
            // Fall through to default config
        }

        var defaults = new FanConfig();
        Save(defaults);
        return defaults;
    }

    public void Save(FanConfig config)
    {
        try
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Ignore write failures (e.g., read-only directory)
        }
    }
}
