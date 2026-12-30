using McrFanControl.Models;

namespace McrFanControl.Services;

public record FanDecision(
    int Fan1TargetPercent,
    int Fan2TargetPercent,
    string Reason,
    bool SafetyOverrideActive
);

/// <summary>
/// Evaluates piecewise-linear fan curves with:
/// - Start/stop temperature threshold (zero-RPM idle support)
/// - Temperature hysteresis (prevents rapid hunting near thresholds)
/// - Separate spin-up / spin-down delays
/// - Critical temperature safety override
/// </summary>
public class FanCurveEngine
{
    private double _effectiveTempFan1 = 45;
    private double _effectiveTempFan2 = 45;
    private int _currentFan1;
    private int _currentFan2;
    private DateTime _lastChangeFan1 = DateTime.MinValue;
    private DateTime _lastChangeFan2 = DateTime.MinValue;
    private DateTime _pendingUpFan1 = DateTime.MinValue;
    private DateTime _pendingDownFan1 = DateTime.MinValue;
    private DateTime _pendingUpFan2 = DateTime.MinValue;
    private DateTime _pendingDownFan2 = DateTime.MinValue;
    private bool _safetyActive;

    public void Reset()
    {
        _lastChangeFan1 = DateTime.MinValue;
        _lastChangeFan2 = DateTime.MinValue;
        _pendingUpFan1 = DateTime.MinValue;
        _pendingDownFan1 = DateTime.MinValue;
        _pendingUpFan2 = DateTime.MinValue;
        _pendingDownFan2 = DateTime.MinValue;
        _safetyActive = false;
    }

    public static double EvaluateCurve(IList<CurvePoint> curve, double tempC)
    {
        if (curve == null || curve.Count == 0)
            return 50;

        var sorted = curve.OrderBy(p => p.Temperature).ToList();

        if (tempC <= sorted[0].Temperature)
            return Math.Clamp(sorted[0].SpeedPercent, 0, 100);

        if (tempC >= sorted[^1].Temperature)
            return Math.Clamp(sorted[^1].SpeedPercent, 0, 100);

        for (int i = 0; i < sorted.Count - 1; i++)
        {
            var p0 = sorted[i];
            var p1 = sorted[i + 1];
            if (tempC >= p0.Temperature && tempC <= p1.Temperature)
            {
                double span = p1.Temperature - p0.Temperature;
                if (span <= 0.001) return Math.Clamp(p1.SpeedPercent, 0, 100);
                double t = (tempC - p0.Temperature) / span;
                return Math.Clamp(p0.SpeedPercent + (p1.SpeedPercent - p0.SpeedPercent) * t, 0, 100);
            }
        }

        return 50;
    }

    public FanDecision Evaluate(double currentTempC, FanConfig config, DateTime? nowOverride = null)
    {
        var now = nowOverride ?? DateTime.UtcNow;
        var strategy = config.Strategy;

        // Critical safety override
        if (currentTempC >= strategy.SafetyTempC)
        {
            _safetyActive = true;
            _currentFan1 = 100;
            _currentFan2 = 100;
            return new FanDecision(
                100,
                100,
                strategy.SafetyForceMax
                    ? $"高温保护触发 ({currentTempC:F1}°C ≥ {strategy.SafetyTempC:F0}°C)：强制 100%"
                    : $"高温保护触发 ({currentTempC:F1}°C ≥ {strategy.SafetyTempC:F0}°C)：交回 EC 自动控制",
                true
            );
        }

        if (_safetyActive && currentTempC <= strategy.SafetyTempC - Math.Max(3.0, strategy.HysteresisC))
        {
            _safetyActive = false;
        }
        else if (_safetyActive)
        {
            return new FanDecision(100, 100, "高温保护保持中", true);
        }

        var (f1, r1) = EvaluateSingleChannel(
            currentTempC, config.Fan1Curve, strategy, now,
            ref _effectiveTempFan1, ref _currentFan1, ref _lastChangeFan1,
            ref _pendingUpFan1, ref _pendingDownFan1);

        int f2;
        string reason;
        if (config.LinkFans)
        {
            f2 = f1;
            _currentFan2 = f1;
            _effectiveTempFan2 = _effectiveTempFan1;
            reason = r1;
        }
        else
        {
            var (val2, r2) = EvaluateSingleChannel(
                currentTempC, config.Fan2Curve, strategy, now,
                ref _effectiveTempFan2, ref _currentFan2, ref _lastChangeFan2,
                ref _pendingUpFan2, ref _pendingDownFan2);
            f2 = val2;
            reason = $"F1:{r1} | F2:{r2}";
        }

        return new FanDecision(f1, f2, reason, false);
    }

    private static (int Target, string Reason) EvaluateSingleChannel(
        double tempC,
        IList<CurvePoint> curve,
        FanStrategySettings strategy,
        DateTime now,
        ref double effectiveTemp,
        ref int currentDuty,
        ref DateTime lastChange,
        ref DateTime pendingUp,
        ref DateTime pendingDown)
    {
        // Apply hysteresis to effective temperature
        if (tempC >= effectiveTemp)
        {
            effectiveTemp = tempC;
        }
        else if (tempC <= effectiveTemp - strategy.HysteresisC)
        {
            effectiveTemp = tempC;
        }

        // Start/stop temperature strategy
        double rawTarget;
        if (strategy.StopBelowStartTemp)
        {
            double stopTemp = strategy.StartTempC - strategy.HysteresisC;
            if (currentDuty == 0 && tempC < strategy.StartTempC)
            {
                pendingUp = DateTime.MinValue;
                pendingDown = DateTime.MinValue;
                return (0, $"低于启转温度 ({tempC:F1}°C < {strategy.StartTempC:F0}°C)");
            }
            if (currentDuty > 0 && tempC <= stopTemp)
            {
                rawTarget = 0;
            }
            else
            {
                rawTarget = EvaluateCurve(curve, effectiveTemp);
                if (rawTarget > 0 && rawTarget < strategy.MinActiveDutyPercent)
                    rawTarget = strategy.MinActiveDutyPercent;
            }
        }
        else
        {
            rawTarget = EvaluateCurve(curve, effectiveTemp);
            if (rawTarget > 0 && rawTarget < strategy.MinActiveDutyPercent)
                rawTarget = strategy.MinActiveDutyPercent;
        }

        int desired = (int)Math.Round(Math.Clamp(rawTarget, 0, 100));

        // First evaluation initializes immediately
        if (lastChange == DateTime.MinValue)
        {
            currentDuty = desired;
            lastChange = now;
            return (desired, $"曲线目标 {desired}%");
        }

        if (desired == currentDuty)
        {
            pendingUp = DateTime.MinValue;
            pendingDown = DateTime.MinValue;
            return (currentDuty, $"稳定 {currentDuty}%");
        }

        if (desired > currentDuty)
        {
            pendingDown = DateTime.MinValue;
            if (pendingUp == DateTime.MinValue)
            {
                pendingUp = now;
            }

            if ((now - pendingUp).TotalSeconds >= strategy.SpinUpDelaySeconds)
            {
                currentDuty = desired;
                lastChange = now;
                pendingUp = DateTime.MinValue;
                return (currentDuty, $"升温提速 → {currentDuty}%");
            }

            return (currentDuty, $"升速延时中 (目标 {desired}%)");
        }
        else
        {
            pendingUp = DateTime.MinValue;
            if (pendingDown == DateTime.MinValue)
            {
                pendingDown = now;
            }

            if ((now - pendingDown).TotalSeconds >= strategy.SpinDownDelaySeconds)
            {
                currentDuty = desired;
                lastChange = now;
                pendingDown = DateTime.MinValue;
                return (currentDuty, $"降温降速 → {currentDuty}%");
            }

            return (currentDuty, $"降速延时中 (目标 {desired}%)");
        }
    }
}
