using System.Runtime.InteropServices;
using System.Windows;
using McrFanControl.Services;

namespace McrFanControl;

public partial class App : Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private const int AttachParentProcess = -1;
    private const string SingleInstanceMutexName = @"Global\McrFanControl_SingleInstance";
    private const string ShowWindowEventName = @"Global\McrFanControl_ShowWindow";

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _activateCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase) ||
                            a.Equals("--test", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var result = SelfTestService.Run();
            foreach (var line in result.Lines)
            {
                Console.WriteLine(line);
            }
            Shutdown(result.AllPassed ? 0 : 1);
            return;
        }

        if (e.Args.Any(a => a.StartsWith("--wmi-perf=", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var wa = e.Args.First(a => a.StartsWith("--wmi-perf=", StringComparison.OrdinalIgnoreCase));
            int mode = 0;
            int.TryParse(wa.Split('=')[1], out mode);
            using var wmi = new MifsWmiService();
            bool ok = wmi.Connect();
            var res = ok ? wmi.SetPerformanceMode((byte)mode) : null;
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "wmi_perf_report.txt");
            System.IO.File.WriteAllLines(outPath, new[] { $"connect={ok} set 0x08={mode} result={res?.Message ?? "n/a"} [{res?.OutHex}]" });
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-dump", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var ok = RunEcDump();
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-probe", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var lines = EcProbeService.RunReadOnlyChipProbe();
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_probe_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-pwm-probe", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var lines = EcProbeService.RunItePwmReadOnlyProbe();
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_pwm_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-pwm-test", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var lines = EcProbeService.RunItePwmWriteTest();
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_pwm_test_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-trace", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var lines = EcProbeService.RunIteOverwriteTrace();
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_trace_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-hold-trace", StringComparison.OrdinalIgnoreCase) ||
                            a.StartsWith("--ec-hold-trace=", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            int secs = 100, pct = 60, iv = 30;
            var ha = e.Args.FirstOrDefault(a => a.StartsWith("--ec-hold-trace=", StringComparison.OrdinalIgnoreCase));
            if (ha != null)
            {
                var parts = ha.Split('=')[1].Split(',');
                if (parts.Length > 0 && int.TryParse(parts[0], out int v1) && v1 > 0) secs = v1;
                if (parts.Length > 1 && int.TryParse(parts[1], out int v2) && v2 >= 0) pct = v2;
                if (parts.Length > 2 && int.TryParse(parts[2], out int v3) && v3 >= 1) iv = v3;
            }
            var lines = EcProbeService.RunHoldTrace(secs, pct, iv);
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_hold_trace_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-watch", StringComparison.OrdinalIgnoreCase) ||
                            a.StartsWith("--ec-watch=", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            int secs = 120;
            var wa = e.Args.FirstOrDefault(a => a.StartsWith("--ec-watch=", StringComparison.OrdinalIgnoreCase));
            if (wa != null && int.TryParse(wa.Split('=')[1], out int sv) && sv > 0) secs = sv;
            var lines = EcProbeService.RunWatch(secs);
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_watch_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--wmi-watch", StringComparison.OrdinalIgnoreCase) ||
                            a.StartsWith("--wmi-watch=", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            int secs = 90;
            var wa = e.Args.FirstOrDefault(a => a.StartsWith("--wmi-watch=", StringComparison.OrdinalIgnoreCase));
            if (wa != null && int.TryParse(wa.Split('=')[1], out int parsed) && parsed > 0)
                secs = parsed;
            var lines = EcProbeService.RunWmiWatch(secs);
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "wmi_watch_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-rate", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var lines = EcProbeService.RunDcrOverwriteRate();
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_rate_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--wmi-raw", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var lines = EcProbeService.RunWmiRaw();
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "wmi_raw_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-dcr-sweep", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var lines = EcProbeService.RunDcrSweep();
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_dcr_sweep_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--ec-xram-scan", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(AttachParentProcess);
            var lines = EcProbeService.RunXramReadOnlyScan();
            var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_xram_report.txt");
            System.IO.File.WriteAllLines(outPath, lines);
            Shutdown(0);
            return;
        }

        // Enforce single instance for GUI launches
        _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ShowWindowEventName);
                evt.Set();
            }
            catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown(0);
            return;
        }

        base.OnStartup(e);
        System.Windows.Application.Current.DispatcherUnhandledException += (_, ex) =>
            LogUnhandled(ex.Exception, "Dispatcher");
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
            LogUnhandled(ex.ExceptionObject as Exception ?? new Exception(ex.ExceptionObject?.ToString() ?? "unknown"), "AppDomain");
        MainWindow main;
        try
        {
            main = new MainWindow();
        }
        catch (Exception ex)
        {
            LogUnhandled(ex, "Startup");
            MessageBox.Show(ex.ToString(), "MCR Fan Control 启动失败");
            Shutdown(1);
            return;
        }
        MainWindow = main;
        main.Show();

        // Listen for activation signals from subsequent launch attempts
        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _activateCts = new CancellationTokenSource();
        var token = _activateCts.Token;
        Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_showWindowEvent.WaitOne(250))
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (MainWindow is MainWindow mw)
                                mw.BringToFront();
                        });
                    }
                }
                catch { }
            }
        }, token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateCts?.Cancel();
        _activateCts?.Dispose();
        _showWindowEvent?.Dispose();
        if (_singleInstanceMutex != null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
        }
        base.OnExit(e);
    }

    private static void LogUnhandled(Exception ex, string source)
    {
        try
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(AppContext.BaseDirectory, "error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}]{Environment.NewLine}{ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}");
        }
        catch { }
    }

    private static bool RunEcDump()
    {
        var outPath = System.IO.Path.Combine(AppContext.BaseDirectory, "ec_dump_report.txt");
        var lines = new List<string>();
        lines.Add($"=== PawnIO Read-Only EC RAM Dump ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");

        using var ec = new PawnIoEcService();
        if (!ec.Open())
        {
            lines.Add($"[FAIL] PawnIO open failed: {ec.LastError}");
            System.IO.File.WriteAllLines(outPath, lines);
            return false;
        }

        lines.Add("[PASS] PawnIO + LpcACPIEC.bin loaded successfully!");

        using var wmi = new MifsWmiService();
        bool wmiOk = wmi.Connect();
        int origMode = 0;
        if (wmiOk)
        {
            var m = wmi.GetPerformanceMode();
            if (m.Success) origMode = m.Mode;
            lines.Add($"[INFO] Original WMI 0x08 mode: {origMode}");
        }

        byte[]? DumpAndLog(string label)
        {
            var dump = ec.DumpEcRam(256);
            if (dump == null)
            {
                lines.Add($"[FAIL] Dump '{label}' failed: {ec.LastError}");
                return null;
            }
            int f1 = (dump[0x9B] << 8) | dump[0x9C];
            int f2 = (dump[0x9D] << 8) | dump[0x9E];
            lines.Add($"\n--- {label} | ITSM(0xE4)=0x{dump[0xE4]:X2} | ECTP(0xE7)={dump[0xE7]}C | F1={f1} RPM | F2={f2} RPM ---");
            for (int row = 0; row < 256; row += 16)
            {
                var hex = string.Join(" ", Enumerable.Range(row, 16).Select(i => dump[i].ToString("X2")));
                lines.Add($"0x{row:X2}: {hex}");
            }
            return dump;
        }

        var d0 = DumpAndLog("Baseline");
        if (d0 == null)
        {
            System.IO.File.WriteAllLines(outPath, lines);
            return false;
        }

        if (wmiOk)
        {
            byte[]? dQuiet = null, dPerf = null;
            wmi.SetPerformanceMode(MifsWmiService.PerfModeQuiet);
            Thread.Sleep(400);
            dQuiet = DumpAndLog("Quiet (0x08=2)");

            wmi.SetPerformanceMode(MifsWmiService.PerfModePerformance);
            Thread.Sleep(400);
            dPerf = DumpAndLog("Performance (0x08=1)");

            wmi.SetPerformanceMode((byte)origMode);

            if (dQuiet != null && dPerf != null)
            {
                lines.Add("\n=== Diff (Baseline vs Quiet vs Performance) ===");
                for (int i = 0; i < 256; i++)
                {
                    if (d0[i] != dQuiet[i] || d0[i] != dPerf[i])
                    {
                        lines.Add($"  0x{i:X2}: Base=0x{d0[i]:X2} ({d0[i],3}) | Quiet=0x{dQuiet[i]:X2} ({dQuiet[i],3}) | Perf=0x{dPerf[i]:X2} ({dPerf[i],3})");
                    }
                }
            }
        }

        System.IO.File.WriteAllLines(outPath, lines);
        return true;
    }
}
