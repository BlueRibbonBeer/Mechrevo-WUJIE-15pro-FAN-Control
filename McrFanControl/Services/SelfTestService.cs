using System.IO;
using McrFanControl.Models;

namespace McrFanControl.Services;

public record SelfTestResult(bool AllPassed, int Passed, int Failed, List<string> Lines, string ReportPath);

public static class SelfTestService
{
    public static SelfTestResult Run(string? reportPath = null, bool testModeSwitch = true)
    {
        var lines = new List<string>();
        int passed = 0;
        int failed = 0;

        void Assert(string name, bool condition, string detail = "")
        {
            if (condition)
            {
                passed++;
                lines.Add($"[PASS] {name}" + (string.IsNullOrEmpty(detail) ? "" : $" — {detail}"));
            }
            else
            {
                failed++;
                lines.Add($"[FAIL] {name}" + (string.IsNullOrEmpty(detail) ? "" : $" — {detail}"));
            }
        }

        lines.Add($"=== MCR Fan Control Self-Test ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");

        // 1. Sensor telemetry
        var sensors = new SensorService();
        var snap = sensors.ReadSnapshot();
        lines.Add($"[INFO] Machine: {sensors.MachineModel} | Board: {sensors.BaseBoard} | BIOS: {sensors.BiosVersion}");
        Assert("CPU Temperature Read", snap.TempValid && snap.CpuTempC is > 10 and < 120,
            $"{snap.CpuTempC:F1}°C ({snap.TempSource})");
        Assert("CPU Load Read", snap.CpuLoadPercent is >= 0 and <= 100,
            $"{snap.CpuLoadPercent:F0}%");

        // 2. WMI connection & RPM
        using var wmi = new MifsWmiService();
        bool connected = wmi.Connect();
        Assert("WMI MICommonInterface Connect", connected, connected ? wmi.InstanceName : wmi.LastError);

        if (connected)
        {
            var rpm = wmi.ReadFanRpm();
            Assert("Dual Fan RPM Read (0x0D)", rpm.Valid && rpm.Fan1Rpm >= 0 && rpm.Fan2Rpm >= 0,
                $"Fan1={rpm.Fan1Rpm} RPM, Fan2={rpm.Fan2Rpm} RPM");

            var initialMode = wmi.GetPerformanceMode();
            Assert("Performance Mode Read (0x08)", initialMode.Success,
                $"Current={initialMode.Mode} [{initialMode.RawHex}]");

            if (testModeSwitch && initialMode.Success)
            {
                int orig = initialMode.Mode;
                byte[] modes = [MifsWmiService.PerfModeQuiet, MifsWmiService.PerfModeBalanced, MifsWmiService.PerfModePerformance];
                foreach (var m in modes)
                {
                    var setRes = wmi.SetPerformanceMode(m);
                    Thread.Sleep(250);
                    var readBack = wmi.GetPerformanceMode();
                    var modeRpm = wmi.ReadFanRpm();
                    Assert($"0x08 Mode Switch -> {m}", setRes.Success && readBack.Success && readBack.Mode == m,
                        $"ReadBack={readBack.Mode}, Fan1={modeRpm.Fan1Rpm} RPM, Fan2={modeRpm.Fan2Rpm} RPM");
                }

                // Restore original mode
                var restoreRes = wmi.SetPerformanceMode((byte)orig);
                var verifyOrig = wmi.GetPerformanceMode();
                Assert($"0x08 Restore Original -> {orig}", restoreRes.Success && verifyOrig.Success && verifyOrig.Mode == orig,
                    $"Restored={verifyOrig.Mode}");
            }
        }

        // 2b. PawnIO ITE IT5570 direct PWM backend check
        using var iteEc = new IteEcService();
        bool ecOk = iteEc.Open();
        Assert("PawnIO ITE IT5570 Connect", ecOk, ecOk ? $"ChipID=0x{iteEc.ChipId:X4}, DCR满量程={iteEc.PwmMax}, CTR0={iteEc.Ctr0}" : iteEc.LastError);
        if (ecOk)
        {
            var ecRpm = iteEc.ReadFanRpm();
            var ecDuty = iteEc.ReadDutyPercent();
            Assert("IT5570 Direct RPM Read", ecRpm.Valid, $"Fan1={ecRpm.Fan1Rpm} RPM, Fan2={ecRpm.Fan2Rpm} RPM");
            Assert("IT5570 Direct PWM Duty Read", ecDuty.Valid, $"DCR2={ecDuty.Fan1Percent}%, DCR3={ecDuty.Fan2Percent}%");
        }

        // 2c. AMD Ryzen Tctl (SMN 0x00059800) check
        using var amdTctl = new AmdTctlService();
        bool tctlOk = amdTctl.Open();
        if (tctlOk)
        {
            var tctl = amdTctl.ReadTctlC();
            Assert("AMD Tctl Read (SMN 0x00059800)", tctl.Valid, $"{tctl.TempC:F1}°C (raw=0x{tctl.Raw:X8})");
        }

        // 3. FanCurveEngine math & strategy tests
        var cfg = new FanConfig
        {
            LinkFans = true,
            Fan1Curve = [new(40, 0), new(60, 50), new(80, 100)],
            Fan2Curve = [new(40, 0), new(60, 50), new(80, 100)],
            Strategy = new FanStrategySettings
            {
                StopBelowStartTemp = true,
                StartTempC = 45,
                HysteresisC = 3,
                SpinUpDelaySeconds = 2,
                SpinDownDelaySeconds = 5,
                SafetyTempC = 90,
                SafetyForceMax = true,
                MinActiveDutyPercent = 20
            }
        };

        double mid = FanCurveEngine.EvaluateCurve(cfg.Fan1Curve, 60);
        Assert("Curve Interpolation (60°C)", Math.Abs(mid - 50) < 0.01, $"Expected=50%, Got={mid:F1}%");

        double quarter = FanCurveEngine.EvaluateCurve(cfg.Fan1Curve, 50);
        Assert("Curve Interpolation (50°C)", Math.Abs(quarter - 25) < 0.01, $"Expected=25%, Got={quarter:F1}%");

        var engine = new FanCurveEngine();
        var t0 = DateTime.UtcNow;
        var dBelow = engine.Evaluate(40, cfg, t0);
        Assert("Zero-RPM Below StartTemp (40°C)", dBelow.Fan1TargetPercent == 0, dBelow.Reason);

        var dSafety = engine.Evaluate(92, cfg, t0.AddSeconds(1));
        Assert("Safety Override (92°C >= 90°C)", dSafety.SafetyOverrideActive && dSafety.Fan1TargetPercent == 100, dSafety.Reason);

        // 4. ConfigService round-trip
        string tmpConfig = Path.Combine(Path.GetTempPath(), $"mcr_test_{Guid.NewGuid():N}.json");
        try
        {
            var cs = new ConfigService(tmpConfig);
            var sample = new FanConfig
            {
                ManualFan1Percent = 37,
                ManualFan2Percent = 63,
                ThemeMode = AppThemeMode.Light,
                MinimizeToTray = true
            };
            cs.Save(sample);
            var loaded = cs.Load();
            Assert("Config JSON Round-Trip",
                loaded.ManualFan1Percent == 37 &&
                loaded.ManualFan2Percent == 63 &&
                loaded.ThemeMode == AppThemeMode.Light &&
                loaded.MinimizeToTray,
                $"F1={loaded.ManualFan1Percent}%, F2={loaded.ManualFan2Percent}%, Theme={loaded.ThemeMode}");
        }
        finally
        {
            try { if (File.Exists(tmpConfig)) File.Delete(tmpConfig); } catch { }
        }

        // 4b. Curve file save/load round-trip (with strategy + validation)
        string tmpCurve = Path.Combine(Path.GetTempPath(), $"mcr_curve_{Guid.NewGuid():N}.json");
        try
        {
            var curveCfg = new FanConfig
            {
                LinkFans = true,
                Fan1Curve = FanConfig.CreateDefaultAggressiveCurve(),
                Fan2Curve = FanConfig.CreateDefaultAggressiveCurve()
            };
            curveCfg.Strategy.StartTempC = 52;
            curveCfg.Strategy.HysteresisC = 4;
            curveCfg.Strategy.SafetyTempC = 88;
            var (savedOk, savedMsg) = CurveFileService.Save(tmpCurve, curveCfg, "selftest");
            bool loadOk = CurveFileService.TryLoad(tmpCurve, out var curveData, out string curveErr) && curveData != null;
            Assert("Curve File Save/Load Round-Trip",
                savedOk && loadOk &&
                curveData!.Name == "selftest" &&
                curveData.Fan1.Count == curveCfg.Fan1Curve.Count &&
                Math.Abs(curveData.Strategy!.StartTempC - 52) < 0.01 &&
                Math.Abs(curveData.Strategy.SafetyTempC - 88) < 0.01 &&
                Math.Abs(curveData.Strategy.HysteresisC - 4) < 0.01,
                savedOk && loadOk ? $"points={curveData!.Fan1.Count}, strategy Start={curveData.Strategy!.StartTempC}, Safety={curveData.Strategy.SafetyTempC}" : $"{savedMsg} / {curveErr}");

            // Invalid file must be rejected
            string badFile = Path.Combine(Path.GetTempPath(), $"mcr_bad_{Guid.NewGuid():N}.json");
            File.WriteAllText(badFile, "{ \"format\": \"mcr-curve\", \"fan1\": [ {\"temperature\": 40, \"speed\": 50} ] }");
            bool badRejected = !CurveFileService.TryLoad(badFile, out _, out string badErr);
            try { File.Delete(badFile); } catch { }
            Assert("Curve File Rejects Invalid (<2 points)", badRejected, badErr);
        }
        finally
        {
            try { if (File.Exists(tmpCurve)) File.Delete(tmpCurve); } catch { }
        }

        // 5. App icon resource check
        var exeIconPath = Path.Combine(AppContext.BaseDirectory, "McrFanControl.exe");
        bool hasExe = File.Exists(exeIconPath);
        Assert("Executable Present", hasExe, exeIconPath);

        lines.Add($"=== Summary: {passed} passed, {failed} failed ===");

        string outPath = reportPath ?? Path.Combine(AppContext.BaseDirectory, "self_test_report.txt");
        File.WriteAllLines(outPath, lines);

        return new SelfTestResult(failed == 0, passed, failed, lines, outPath);
    }
}
