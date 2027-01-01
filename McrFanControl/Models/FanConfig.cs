using System.Text.Json.Serialization;

namespace McrFanControl.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FanControlMode
{
    AutoEc = 0,
    Quiet = 1,
    Balanced = 2,
    Performance = 3,
    CustomCurve = 4,
    ManualFixed = 5
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppThemeMode
{
    System = 0,
    Light = 1,
    Dark = 2
}

public class CurvePoint
{
    public double Temperature { get; set; }
    public double SpeedPercent { get; set; }

    public CurvePoint() { }

    public CurvePoint(double temperature, double speedPercent)
    {
        Temperature = temperature;
        SpeedPercent = speedPercent;
    }

    public CurvePoint Clone() => new(Temperature, SpeedPercent);
}

public class FanStrategySettings
{
    /// <summary>Temperature (°C) below which the fan stays off (0%) when StopBelowStartTemp is enabled.</summary>
    public double StartTempC { get; set; } = 45;

    /// <summary>Whether to allow 0% fan speed below StartTempC (for quiet idle / zero-RPM strategy).</summary>
    public bool StopBelowStartTemp { get; set; } = true;

    /// <summary>Hysteresis (°C): temp must drop by this much below a threshold before stepping down.</summary>
    public double HysteresisC { get; set; } = 3.0;

    /// <summary>Seconds to wait before increasing fan speed (filters brief spikes).</summary>
    public double SpinUpDelaySeconds { get; set; } = 2.0;

    /// <summary>Seconds to wait before decreasing fan speed (prevents oscillation).</summary>
    public double SpinDownDelaySeconds { get; set; } = 5.0;

    /// <summary>Critical temperature (°C) where safety override takes over immediately.</summary>
    public double SafetyTempC { get; set; } = 90.0;

    /// <summary>If true, force 100% fan speed at SafetyTempC; if false, release control back to Auto EC.</summary>
    public bool SafetyForceMax { get; set; } = true;

    /// <summary>Minimum fan duty (%) once the fan is spinning (prevents stall).</summary>
    public double MinActiveDutyPercent { get; set; } = 20.0;
}

public class FanConfig
{
    public FanControlMode Mode { get; set; } = FanControlMode.AutoEc;
    public int ManualFan1Percent { get; set; } = 50;
    public int ManualFan2Percent { get; set; } = 50;
    /// <summary>When true the manual sliders extend to 200% (DCR 64..127 overdrive).</summary>
    public bool EnableOverdrive { get; set; } = false;
    public int PollIntervalMs { get; set; } = 1500;
    public bool LinkFans { get; set; } = true;
    public bool RestoreAutoOnExit { get; set; } = true;
    public bool SafeReadOnlyMode { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;

    public FanStrategySettings Strategy { get; set; } = new();

    public List<CurvePoint> Fan1Curve { get; set; } = CreateDefaultBalancedCurve();
    public List<CurvePoint> Fan2Curve { get; set; } = CreateDefaultBalancedCurve();

    public static List<CurvePoint> CreateDefaultQuietCurve() =>
    [
        new(35, 0),
        new(50, 0),
        new(60, 28),
        new(72, 48),
        new(82, 72),
        new(92, 100)
    ];

    public static List<CurvePoint> CreateDefaultBalancedCurve() =>
    [
        new(35, 0),
        new(45, 22),
        new(55, 35),
        new(65, 52),
        new(75, 72),
        new(85, 92),
        new(92, 100)
    ];

    public static List<CurvePoint> CreateDefaultAggressiveCurve() =>
    [
        new(35, 25),
        new(45, 38),
        new(55, 55),
        new(65, 75),
        new(75, 90),
        new(82, 100)
    ];
}
