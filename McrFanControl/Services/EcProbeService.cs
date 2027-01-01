using System.IO;
using System.Runtime.InteropServices;

namespace McrFanControl.Services;

/// <summary>
/// Read-only Super I/O & EC chip identification via PawnIO (LpcIO.bin + IsaBridgeEC.bin).
/// </summary>
public static class EcProbeService
{
    private const string PawnIoLibPath = @"C:\Program Files\PawnIO\PawnIOLib.dll";

    private static class Native
    {
        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall)]
        public static extern int pawnio_open(out IntPtr handle);

        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall)]
        public static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);

        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        public static extern int pawnio_execute(
            IntPtr handle, string name,
            ulong[] input, UIntPtr inSize,
            ulong[]? output, UIntPtr outSize,
            out UIntPtr returnSize);

        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall)]
        public static extern int pawnio_close(IntPtr handle);
    }

    public static List<string> RunReadOnlyChipProbe()
    {
        var lines = new List<string>();
        lines.Add($"=== Read-Only EC / Super I/O Chip Probe ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");

        // 1. IsaBridgeEC.bin -> ioctl_find_superio_mmio
        string isaPath = Path.Combine(AppContext.BaseDirectory, "Assets", "IsaBridgeEC.bin");
        if (File.Exists(isaPath))
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                int hr = Native.pawnio_open(out h);
                if (hr >= 0 && h != IntPtr.Zero)
                {
                    var blob = File.ReadAllBytes(isaPath);
                    hr = Native.pawnio_load(h, blob, (UIntPtr)blob.Length);
                    if (hr >= 0)
                    {
                        var outBuf = new ulong[6];
                        hr = Native.pawnio_execute(h, "ioctl_find_superio_mmio", [], UIntPtr.Zero, outBuf, (UIntPtr)6, out _);
                        lines.Add($"[IsaBridgeEC] ioctl_find_superio_mmio HR=0x{hr:X8}");
                        lines.Add($"  Slot0 (0x2E): Base=0x{outBuf[0]:X} Size=0x{outBuf[1]:X} ChipID=0x{outBuf[2]:X4}");
                        lines.Add($"  Slot1 (0x4E): Base=0x{outBuf[3]:X} Size=0x{outBuf[4]:X} ChipID=0x{outBuf[5]:X4}");
                    }
                    else
                    {
                        lines.Add($"[IsaBridgeEC] load failed: 0x{hr:X8}");
                    }
                }
            }
            catch (Exception ex) { lines.Add($"[IsaBridgeEC] Exception: {ex.Message}"); }
            finally { if (h != IntPtr.Zero) Native.pawnio_close(h); }
        }
        else lines.Add("[IsaBridgeEC] bin not found");

        // 2. LpcIO.bin -> select slot 0/1, read ChipID register 0x20/0x21 (word) and version 0x22
        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        if (File.Exists(lpcPath))
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                int hr = Native.pawnio_open(out h);
                if (hr >= 0 && h != IntPtr.Zero)
                {
                    var blob = File.ReadAllBytes(lpcPath);
                    hr = Native.pawnio_load(h, blob, (UIntPtr)blob.Length);
                    if (hr >= 0)
                    {
                        foreach (ulong slot in new ulong[] { 0, 1 })
                        {
                            int sHr = Native.pawnio_execute(h, "ioctl_select_slot", [slot], (UIntPtr)1, null, UIntPtr.Zero, out _);
                            int bHr = Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);
                            var outId = new ulong[1];
                            var outRev = new ulong[1];
                            int idHr = Native.pawnio_execute(h, "ioctl_superio_inw", [0x20], (UIntPtr)1, outId, (UIntPtr)1, out _);
                            int revHr = Native.pawnio_execute(h, "ioctl_superio_inb", [0x22], (UIntPtr)1, outRev, (UIntPtr)1, out _);
                            lines.Add($"[LpcIO Slot {slot} ({(slot == 0 ? "0x2E" : "0x4E")})] select=0x{sHr:X8} bars=0x{bHr:X8} ChipID(0x20)=0x{outId[0]:X4} (hr=0x{idHr:X8}) Rev(0x22)=0x{outRev[0]:X2} (hr=0x{revHr:X8})");
                        }
                    }
                    else
                    {
                        lines.Add($"[LpcIO] load failed: 0x{hr:X8}");
                    }
                }
            }
            catch (Exception ex) { lines.Add($"[LpcIO] Exception: {ex.Message}"); }
            finally { if (h != IntPtr.Zero) Native.pawnio_close(h); }
        }
        else lines.Add("[LpcIO] bin not found");

        return lines;
    }

    private static bool IteReadXram(IntPtr h, ushort addr, out byte value)
    {
        value = 0;
        // ITE IT5570 Super I/O I2EC indirect read via 0x4E/0x4F (slot 1):
        //   reg 0x2E = 0x11 -> reg 0x2F = high byte of addr
        //   reg 0x2E = 0x10 -> reg 0x2F = low byte of addr
        //   reg 0x2E = 0x12 -> reg 0x2F = read data
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2E, 0x11], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2F, (ulong)(addr >> 8)], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2E, 0x10], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2F, (ulong)(addr & 0xFF)], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2E, 0x12], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        var outVal = new ulong[1];
        if (Native.pawnio_execute(h, "ioctl_superio_inb", [0x2F], (UIntPtr)1, outVal, (UIntPtr)1, out _) < 0) return false;
        value = (byte)(outVal[0] & 0xFF);
        return true;
    }

    private static bool IteWriteXram(IntPtr h, ushort addr, byte value)
    {
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2E, 0x11], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2F, (ulong)(addr >> 8)], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2E, 0x10], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2F, (ulong)(addr & 0xFF)], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2E, 0x12], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(h, "ioctl_superio_outb", [0x2F, value], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        return true;
    }

    public static List<string> RunItePwmWriteTest()
    {
        var lines = new List<string>();
        lines.Add($"=== ITE IT5570 Safe 3s PWM Write Test ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");

        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        IntPtr h = IntPtr.Zero;
        try
        {
            if (Native.pawnio_open(out h) < 0 || h == IntPtr.Zero) { lines.Add("[FAIL] open"); return lines; }
            var blob = File.ReadAllBytes(lpcPath);
            if (Native.pawnio_load(h, blob, (UIntPtr)blob.Length) < 0) { lines.Add("[FAIL] load"); return lines; }
            Native.pawnio_execute(h, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
            Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);

            (byte Dcr2, byte Dcr3, int F1, int F2) ReadState()
            {
                IteReadXram(h, 0x1804, out byte d2);
                IteReadXram(h, 0x1805, out byte d3);
                IteReadXram(h, 0x049B, out byte f1h);
                IteReadXram(h, 0x049C, out byte f1l);
                IteReadXram(h, 0x049D, out byte f2h);
                IteReadXram(h, 0x049E, out byte f2l);
                return (d2, d3, (f1h << 8) | f1l, (f2h << 8) | f2l);
            }

            IteReadXram(h, 0x1801, out byte ctr0);
            var s0 = ReadState();
            lines.Add($"CTR0(0x1801)=0x{ctr0:X2} ({ctr0})");
            lines.Add($"BEFORE: DCR2(0x1804)=0x{s0.Dcr2:X2} ({s0.Dcr2}), DCR3(0x1805)=0x{s0.Dcr3:X2} ({s0.Dcr3}) | F1={s0.F1} RPM, F2={s0.F2} RPM");

            byte target = (byte)Math.Min(255, Math.Max(1, (int)Math.Round(ctr0 * 0.85)));
            lines.Add($"Writing DCR2=0x{target:X2} ({target}), DCR3=0x{target:X2} ({target}) and waiting 2.5s (no refresh)...");
            IteWriteXram(h, 0x1804, target);
            IteWriteXram(h, 0x1805, target);

            Thread.Sleep(500);
            var sMid = ReadState();
            lines.Add($"  +0.5s: DCR2=0x{sMid.Dcr2:X2} ({sMid.Dcr2}), DCR3=0x{sMid.Dcr3:X2} ({sMid.Dcr3}) | F1={sMid.F1} RPM, F2={sMid.F2} RPM");

            Thread.Sleep(2000);
            var sAfter = ReadState();
            lines.Add($"  +2.5s: DCR2=0x{sAfter.Dcr2:X2} ({sAfter.Dcr2}), DCR3=0x{sAfter.Dcr3:X2} ({sAfter.Dcr3}) | F1={sAfter.F1} RPM, F2={sAfter.F2} RPM");

            // Restore original duty
            IteWriteXram(h, 0x1804, s0.Dcr2);
            IteWriteXram(h, 0x1805, s0.Dcr3);
            var sRest = ReadState();
            lines.Add($"RESTORED: DCR2=0x{sRest.Dcr2:X2} ({sRest.Dcr2}), DCR3=0x{sRest.Dcr3:X2} ({sRest.Dcr3}) | F1={sRest.F1} RPM, F2={sRest.F2} RPM");
        }
        catch (Exception ex) { lines.Add($"[FAIL] Exception: {ex.Message}"); }
        finally { if (h != IntPtr.Zero) Native.pawnio_close(h); }

        return lines;
    }

    public static List<string> RunItePwmReadOnlyProbe()
    {
        var lines = new List<string>();
        lines.Add($"=== ITE IT5570 Read-Only PWM/XRAM Probe ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");

        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        if (!File.Exists(lpcPath))
        {
            lines.Add("[FAIL] LpcIO.bin not found");
            return lines;
        }

        IntPtr h = IntPtr.Zero;
        try
        {
            int hr = Native.pawnio_open(out h);
            if (hr < 0 || h == IntPtr.Zero)
            {
                lines.Add($"[FAIL] pawnio_open: 0x{hr:X8}");
                return lines;
            }
            var blob = File.ReadAllBytes(lpcPath);
            hr = Native.pawnio_load(h, blob, (UIntPtr)blob.Length);
            if (hr < 0)
            {
                lines.Add($"[FAIL] pawnio_load: 0x{hr:X8}");
                return lines;
            }

            Native.pawnio_execute(h, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
            Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);

            // Read ITE IT5570 hardware PWM register block 0x1800..0x183F
            lines.Add("\n--- IT5570 PWM Block (0x1800..0x183F) ---");
            for (int row = 0x1800; row <= 0x1830; row += 16)
            {
                var rowBytes = new List<string>();
                for (int i = 0; i < 16; i++)
                {
                    if (IteReadXram(h, (ushort)(row + i), out byte b))
                        rowBytes.Add(b.ToString("X2"));
                    else
                        rowBytes.Add("??");
                }
                lines.Add($"0x{row:X4}: {string.Join(" ", rowBytes)}");
            }

            // Read IT5570 Tachometer / Fan block 0x1818..0x1825 summary
            lines.Add("\n--- IT5570 DCR (Duty Cycle Registers 0x1802..0x1809) ---");
            for (ushort addr = 0x1802; addr <= 0x1809; addr++)
            {
                if (IteReadXram(h, addr, out byte dcr))
                    lines.Add($"  DCR{addr - 0x1802} (0x{addr:X4}): 0x{dcr:X2} ({dcr,3} / 255 = {dcr * 100.0 / 255.0:F1}%)");
            }

            // Also peek Tongfang/Bitland typical extended RAM 0x0740..0x07CF? No, 0x0400..0x04FF & 0x0700..0x07FF summary (non-zero only)
            lines.Add("\n--- IT5570 Extended RAM Check (0x0400..0x04FF, non-zero) ---");
            var nz = new List<string>();
            for (ushort addr = 0x0400; addr <= 0x04FF; addr++)
            {
                if (IteReadXram(h, addr, out byte b) && b != 0)
                    nz.Add($"{addr:X4}={b:X2}");
            }
            lines.Add(nz.Count > 0 ? string.Join(" ", nz.Take(48)) : "(all zero)");
        }
        catch (Exception ex) { lines.Add($"[FAIL] Exception: {ex.Message}"); }
        finally { if (h != IntPtr.Zero) Native.pawnio_close(h); }

        return lines;
    }

    /// <summary>
    /// High-resolution 50ms trace of DCR2/DCR3 after writing a target value to measure the exact EC overwrite period
    /// and check whether raw value == CTR0 (63) behaves properly.
    /// </summary>
    public static List<string> RunIteOverwriteTrace()
    {
        var lines = new List<string>();
        lines.Add($"=== ITE IT5570 DCR2/DCR3 Overwrite Trace ({DateTime.Now:HH:mm:ss}) ===");
        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        IntPtr h = IntPtr.Zero;
        try
        {
            if (Native.pawnio_open(out h) < 0 || h == IntPtr.Zero) { lines.Add("[FAIL] open"); return lines; }
            var blob = File.ReadAllBytes(lpcPath);
            if (Native.pawnio_load(h, blob, (UIntPtr)blob.Length) < 0) { lines.Add("[FAIL] load"); return lines; }
            Native.pawnio_execute(h, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
            Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);

            IteReadXram(h, 0x1801, out byte ctr0);
            IteReadXram(h, 0x1804, out byte orig2);
            IteReadXram(h, 0x1805, out byte orig3);
            lines.Add($"CTR0=0x{ctr0:X2} ({ctr0}), ORIG DCR2=0x{orig2:X2} ({orig2}), DCR3=0x{orig3:X2} ({orig3})");

            // Test A: write CTR0 (63 = 100%)
            lines.Add($"\n--- Trace A: write DCR2/DCR3 = 0x{ctr0:X2} ({ctr0}) [100%] ---");
            IteWriteXram(h, 0x1804, ctr0);
            IteWriteXram(h, 0x1805, ctr0);
            for (int t = 0; t <= 1200; t += 100)
            {
                IteReadXram(h, 0x1804, out byte d2);
                IteReadXram(h, 0x1805, out byte d3);
                IteReadXram(h, 0x049B, out byte f1h);
                IteReadXram(h, 0x049C, out byte f1l);
                IteReadXram(h, 0x049D, out byte f2h);
                IteReadXram(h, 0x049E, out byte f2l);
                lines.Add($"  +{t,4}ms: DCR2={d2,2} (0x{d2:X2}) DCR3={d3,2} (0x{d3:X2}) | F1={(f1h << 8) | f1l} F2={(f2h << 8) | f2l}");
                Thread.Sleep(100);
            }

            // Test B: write 0x3A (58)
            byte testB = (byte)Math.Max(1, ctr0 - 5);
            lines.Add($"\n--- Trace B: write DCR2/DCR3 = 0x{testB:X2} ({testB}) [~92%] ---");
            IteWriteXram(h, 0x1804, testB);
            IteWriteXram(h, 0x1805, testB);
            for (int t = 0; t <= 1200; t += 100)
            {
                IteReadXram(h, 0x1804, out byte d2);
                IteReadXram(h, 0x1805, out byte d3);
                IteReadXram(h, 0x049B, out byte f1h);
                IteReadXram(h, 0x049C, out byte f1l);
                IteReadXram(h, 0x049D, out byte f2h);
                IteReadXram(h, 0x049E, out byte f2l);
                lines.Add($"  +{t,4}ms: DCR2={d2,2} (0x{d2:X2}) DCR3={d3,2} (0x{d3:X2}) | F1={(f1h << 8) | f1l} F2={(f2h << 8) | f2l}");
                Thread.Sleep(100);
            }

            IteWriteXram(h, 0x1804, orig2);
            IteWriteXram(h, 0x1805, orig3);
            lines.Add($"\nRestored ORIG DCR2={orig2}, DCR3={orig3}");
        }
        catch (Exception ex) { lines.Add($"[FAIL] {ex.Message}"); }
        finally { if (h != IntPtr.Zero) Native.pawnio_close(h); }
        return lines;
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);

    /// <summary>
    /// Reproduces IteEcService's 30ms PWM hold loop for ~100s while sampling DCR readback, RPM,
    /// write failures and Global\Access_EC mutex contention once per second.
    /// Used to diagnose the "fans pulse after 30-60s in manual mode" issue.
    /// </summary>
    public static List<string> RunHoldTrace(int seconds = 100, int percent = 60, int intervalMs = 30)
    {
        var lines = new List<string>();
        lines.Add($"=== IT5570 Hold Loop Trace ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        IntPtr h = IntPtr.Zero;
        timeBeginPeriod(1);
        try
        {
            if (Native.pawnio_open(out h) < 0 || h == IntPtr.Zero) { lines.Add("[FAIL] open"); return lines; }
            var blob = File.ReadAllBytes(lpcPath);
            if (Native.pawnio_load(h, blob, (UIntPtr)blob.Length) < 0) { lines.Add("[FAIL] load"); return lines; }
            Native.pawnio_execute(h, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
            Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);

            IteReadXram(h, 0x1801, out byte ctr0);
            IteReadXram(h, 0x1804, out byte orig2);
            IteReadXram(h, 0x1805, out byte orig3);
            byte target = (byte)Math.Clamp((int)Math.Round(ctr0 * percent / 100.0), 0, ctr0);
            lines.Add($"CTR0={ctr0}, ORIG DCR2={orig2}, DCR3={orig3}, TARGET={target} ({percent}%)");

            long mutexTimeouts = 0, mutexAbandoned = 0, writeFails = 0, readFails = 0;
            int readMin = 255, readMax = 0, rpmMin = 99999, rpmMax = 0;
            long writes = 0;
            long firstTimeoutAt = -1, firstAbandonAt = -1;
            object cntLock = new();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            bool MutexWithBug()
            {
                // Mirrors IteEcService.AcquireEcMutex + "using var mutex = ..." (acquire, dispose w/o ReleaseMutex)
                try
                {
                    var m = new Mutex(false, @"Global\Access_EC");
                    if (m.WaitOne(200)) { m.Dispose(); return true; }
                    m.Dispose();
                    lock (cntLock) { mutexTimeouts++; if (firstTimeoutAt < 0) firstTimeoutAt = (long)sw.Elapsed.TotalSeconds; }
                }
                catch (AbandonedMutexException)
                {
                    lock (cntLock) { mutexAbandoned++; if (firstAbandonAt < 0) firstAbandonAt = (long)sw.Elapsed.TotalSeconds; }
                    return true;
                }
                catch { }
                return false;
            }

            // Simulated poll thread (like MainWindow.PollOnce: every 1.5s reads RPM/temp with the same mutex pattern)
            bool stopPoller = false;
            var poller = new Thread(() =>
            {
                IntPtr h2 = IntPtr.Zero;
                try
                {
                    if (Native.pawnio_open(out h2) < 0 || h2 == IntPtr.Zero) return;
                    var b2 = File.ReadAllBytes(lpcPath);
                    if (Native.pawnio_load(h2, b2, (UIntPtr)b2.Length) < 0) return;
                    Native.pawnio_execute(h2, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
                    Native.pawnio_execute(h2, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);
                    while (!Volatile.Read(ref stopPoller))
                    {
                        Thread.Sleep(1500);
                        MutexWithBug();
                        IteReadXram(h2, 0x049B, out byte a);
                        IteReadXram(h2, 0x049C, out byte b);
                        IteReadXram(h2, 0x049D, out byte c);
                        IteReadXram(h2, 0x049E, out byte d);
                        IteReadXram(h2, 0x041A, out byte t);
                    }
                }
                catch { }
                finally { if (h2 != IntPtr.Zero) Native.pawnio_close(h2); }
            }) { IsBackground = true, Name = "PollerSim" };
            // poller disabled: concurrent LpcIO access from the same tool interferes with the hold being measured
            // poller.Start();

            long lastSecond = -1;
            int iter = 0;
            int sampleEvery = Math.Max(1, 250 / Math.Max(1, intervalMs));
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                // --- hold write (same cadence as IteEcService.StartHold) ---
                MutexWithBug();
                bool ok = IteWriteXram(h, 0x1804, target) && IteWriteXram(h, 0x1805, target);
                writes++;
                iter++;
                if (!ok) writeFails++;

                // --- readback sample (every ~250ms) ---
                if (iter % sampleEvery == 0)
                {
                    MutexWithBug();
                    if (IteReadXram(h, 0x1804, out byte d2) && IteReadXram(h, 0x1805, out byte d3))
                    {
                        int mn = Math.Min(d2, d3), mx = Math.Max(d2, d3);
                        if (mn < readMin) readMin = mn;
                        if (mx > readMax) readMax = mx;
                    }
                    else readFails++;

                    if (IteReadXram(h, 0x049B, out byte f1h) && IteReadXram(h, 0x049C, out byte f1l) &&
                        IteReadXram(h, 0x049D, out byte f2h) && IteReadXram(h, 0x049E, out byte f2l))
                    {
                        int f1 = (f1h << 8) | f1l, f2 = (f2h << 8) | f2l;
                        int mn = Math.Min(f1, f2), mx = Math.Max(f1, f2);
                        if (mn < rpmMin) rpmMin = mn;
                        if (mx > rpmMax) rpmMax = mx;
                    }
                    else readFails++;
                }

                long sec = (long)sw.Elapsed.TotalSeconds;
                if (sec != lastSecond)
                {
                    if (lastSecond >= 0 && sec > 0)
                    {
                        lines.Add($"+{lastSecond,3}s: DCR[{readMin,2}..{readMax,2}] RPM[{rpmMin,5}..{rpmMax,5}] writes={writes} wFail={writeFails} rFail={readFails} mTimeout={mutexTimeouts} mAbandon={mutexAbandoned}");
                    }
                    lastSecond = sec;
                    readMin = 255; readMax = 0; rpmMin = 99999; rpmMax = 0;
                }
                Thread.Sleep(intervalMs);
            }

            stopPoller = true;
            poller.Join(300);

            IteWriteXram(h, 0x1804, orig2);
            IteWriteXram(h, 0x1805, orig3);
            lines.Add($"\nDONE writes={writes} wFail={writeFails} rFail={readFails} mTimeout={mutexTimeouts} mAbandon={mutexAbandoned}");
            lines.Add($"First mutex timeout at +{firstTimeoutAt}s, first abandoned at +{firstAbandonAt}s");
            lines.Add($"Restored ORIG DCR2={orig2}, DCR3={orig3}");
        }
        catch (Exception ex) { lines.Add($"[FAIL] {ex}"); }
        finally { if (h != IntPtr.Zero) Native.pawnio_close(h); timeEndPeriod(1); }
        return lines;
    }

    /// <summary>
    /// Read-only watcher: samples DCR2/DCR3 and fan RPM every 200ms and reports 1s ranges.
    /// Used to observe the real app's manual hold behavior from outside.
    /// </summary>
    public static List<string> RunWatch(int seconds = 120)
    {
        var lines = new List<string>();
        lines.Add($"=== IT5570 Read-Only Watch ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        IntPtr h = IntPtr.Zero;
        try
        {
            if (Native.pawnio_open(out h) < 0 || h == IntPtr.Zero) { lines.Add("[FAIL] open"); return lines; }
            var blob = File.ReadAllBytes(lpcPath);
            if (Native.pawnio_load(h, blob, (UIntPtr)blob.Length) < 0) { lines.Add("[FAIL] load"); return lines; }
            Native.pawnio_execute(h, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
            Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            int d1min = 255, d1max = 0, d3min = 255, d3max = 0, rpm1min = 99999, rpm1max = 0, rpm2min = 99999, rpm2max = 0;
            long lastSec = -1;
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                var m = new Mutex(false, @"Global\Access_EC");
                try { m.WaitOne(200); } catch { }
                IteReadXram(h, 0x1804, out byte d2);
                IteReadXram(h, 0x1805, out byte d3);
                IteReadXram(h, 0x049B, out byte f1h);
                IteReadXram(h, 0x049C, out byte f1l);
                IteReadXram(h, 0x049D, out byte f2h);
                IteReadXram(h, 0x049E, out byte f2l);
                try { m.ReleaseMutex(); } catch { }
                m.Dispose();
                int f1 = (f1h << 8) | f1l, f2 = (f2h << 8) | f2l;
                if (f1 is > 0 and < 12000) { if (f1 < rpm1min) rpm1min = f1; if (f1 > rpm1max) rpm1max = f1; }
                if (f2 is > 0 and < 12000) { if (f2 < rpm2min) rpm2min = f2; if (f2 > rpm2max) rpm2max = f2; }
                if (d2 < d1min) d1min = d2; if (d2 > d1max) d1max = d2;
                if (d3 < d3min) d3min = d3; if (d3 > d3max) d3max = d3;

                long sec = (long)sw.Elapsed.TotalSeconds;
                if (sec != lastSec)
                {
                    if (lastSec >= 0)
                        lines.Add($"+{lastSec,3}s: DCR2[{d1min,2}..{d1max,2}] DCR3[{d3min,2}..{d3max,2}] F1[{rpm1min,5}..{rpm1max,5}] F2[{rpm2min,5}..{rpm2max,5}]");
                    lastSec = sec;
                    d1min = 255; d1max = 0; d3min = 255; d3max = 0;
                    rpm1min = 99999; rpm1max = 0; rpm2min = 99999; rpm2max = 0;
                }
                Thread.Sleep(150);
            }
        }
        catch (Exception ex) { lines.Add($"[FAIL] {ex}"); }
        finally { if (h != IntPtr.Zero) Native.pawnio_close(h); }
        return lines;
    }

    /// <summary>
    /// Interference-free watcher: samples fan RPM ONLY via WMI 0x0D (ACPI EC path, no LpcIO/Super I/O access),
    /// used to verify whether the real app's manual hold causes RPM dips on its own.
    /// </summary>
    public static List<string> RunWmiWatch(int seconds = 90)
    {
        var lines = new List<string>();
        lines.Add($"=== WMI 0x0D Read-Only RPM Watch ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        using var wmi = new MifsWmiService();
        if (!wmi.Connect()) { lines.Add($"[FAIL] WMI connect: {wmi.LastError}"); return lines; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        long lastSec = -1;
        int f1min = 99999, f1max = 0, f2min = 99999, f2max = 0, ok = 0, fail = 0;
        double tmin = 999, tmax = 0;
        using var tctl = new AmdTctlService();
        if (tctl.IsReady || tctl.Open()) { }
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            var r = wmi.ReadFanRpm();
            if (r.Valid)
            {
                ok++;
                if (r.Fan1Rpm < f1min) f1min = r.Fan1Rpm;
                if (r.Fan1Rpm > f1max) f1max = r.Fan1Rpm;
                if (r.Fan2Rpm < f2min) f2min = r.Fan2Rpm;
                if (r.Fan2Rpm > f2max) f2max = r.Fan2Rpm;
            }
            else fail++;
            if (tctl.IsReady)
            {
                var t = tctl.ReadTctlC();
                if (t.Valid) { if (t.TempC < tmin) tmin = t.TempC; if (t.TempC > tmax) tmax = t.TempC; }
            }
            long sec = (long)sw.Elapsed.TotalSeconds;
            if (sec != lastSec)
            {
                if (lastSec >= 0)
                    lines.Add($"+{lastSec,3}s: F1[{f1min,5}..{f1max,5}] F2[{f2min,5}..{f2max,5}] T[{tmin,5:F1}..{tmax,5:F1}] ok={ok} fail={fail}");
                lastSec = sec;
                f1min = 99999; f1max = 0; f2min = 99999; f2max = 0;
                tmin = 999; tmax = 0;
            }
            Thread.Sleep(250);
        }
        lines.Add($"[DONE] ok={ok} fail={fail}");
        return lines;
    }

    /// <summary>Measures how fast the EC firmware overwrites DCR after we write 63 (read-only polling, no hold).</summary>
    public static List<string> RunDcrOverwriteRate(int trials = 10)
    {
        var lines = new List<string>();
        lines.Add($"=== DCR2/3 EC Overwrite Latency ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        IntPtr h = IntPtr.Zero;
        try
        {
            if (Native.pawnio_open(out h) < 0 || h == IntPtr.Zero) { lines.Add("[FAIL] open"); return lines; }
            var blob = File.ReadAllBytes(lpcPath);
            if (Native.pawnio_load(h, blob, (UIntPtr)blob.Length) < 0) { lines.Add("[FAIL] load"); return lines; }
            Native.pawnio_execute(h, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
            Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);
            IteReadXram(h, 0x1801, out byte ctr0);
            IteReadXram(h, 0x1804, out byte orig2);
            IteReadXram(h, 0x1805, out byte orig3);
            lines.Add($"CTR0={ctr0}, ORIG DCR2={orig2}, DCR3={orig3}");
            for (int i = 0; i < trials; i++)
            {
                IteWriteXram(h, 0x1804, ctr0);
                IteWriteXram(h, 0x1805, ctr0);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long changedAt = -1;
                byte v2 = ctr0;
                while (sw.ElapsedMilliseconds < 300)
                {
                    IteReadXram(h, 0x1804, out v2);
                    if (v2 != ctr0) { changedAt = sw.ElapsedMilliseconds; break; }
                }
                lines.Add($"trial {i + 1}: overwritten after {(changedAt < 0 ? ">300" : changedAt.ToString())}ms -> DCR2={v2}");
                Thread.Sleep(250);
            }
            IteWriteXram(h, 0x1804, orig2);
            IteWriteXram(h, 0x1805, orig3);
        }
        catch (Exception ex) { lines.Add($"[FAIL] {ex}"); }
        finally { if (h != IntPtr.Zero) Native.pawnio_close(h); }
        return lines;
    }

    /// <summary>High-rate raw RPM sampler (WMI 0x0D), prints every sample for waveform analysis.</summary>
    public static List<string> RunWmiRaw(int seconds = 10)
    {
        var lines = new List<string>();
        using var wmi = new MifsWmiService();
        if (!wmi.Connect()) { lines.Add($"[FAIL] {wmi.LastError}"); return lines; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            var r = wmi.ReadFanRpm();
            lines.Add($"{sw.Elapsed.TotalMilliseconds,7:F0}ms valid={r.Valid} F1={r.Fan1Rpm,5} F2={r.Fan2Rpm,5} raw={r.RawHex}");
            Thread.Sleep(20);
        }
        return lines;
    }

    /// <summary>
    /// Experiments with PWM duty values above CTR0 (63..255) and with a raised CTR0 (0xFF) to see
    /// whether the IT5570 can produce fan speeds beyond the current 100% (DCR = CTR0). Restores all
    /// registers on exit. ~25 seconds total.
    /// </summary>
    public static List<string> RunDcrSweep()
    {
        var lines = new List<string>();
        lines.Add($"=== IT5570 DCR / CTR0 Overdrive Sweep ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        IntPtr h = IntPtr.Zero;
        timeBeginPeriod(1);
        bool ctrChanged = false;
        byte origCtr = 63, orig2 = 0, orig3 = 0;
        try
        {
            if (Native.pawnio_open(out h) < 0 || h == IntPtr.Zero) { lines.Add("[FAIL] open"); return lines; }
            var blob = File.ReadAllBytes(lpcPath);
            if (Native.pawnio_load(h, blob, (UIntPtr)blob.Length) < 0) { lines.Add("[FAIL] load"); return lines; }
            Native.pawnio_execute(h, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
            Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);

            IteReadXram(h, 0x1801, out origCtr);
            IteReadXram(h, 0x1804, out orig2);
            IteReadXram(h, 0x1805, out orig3);
            lines.Add($"ORIG: CTR0=0x{origCtr:X2} ({origCtr}), DCR2={orig2}, DCR3={orig3}");
            lines.Add("Current 100% baseline = DCR 0x3F (63).");

            void HoldAndMeasure(string label, byte ctrVal, byte dcrVal, int ms)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                int f1min = 99999, f1max = 0, f2min = 99999, f2max = 0;
                int lastRaw1 = -1, lastRaw2 = -1;
                byte rb2 = 0, rb3 = 0;
                long nextSample = 0;
                while (sw.ElapsedMilliseconds < ms)
                {
                    IteWriteXram(h, 0x1804, dcrVal);
                    IteWriteXram(h, 0x1805, dcrVal);
                    if (sw.ElapsedMilliseconds >= nextSample)
                    {
                        IteReadXram(h, 0x1804, out rb2);
                        IteReadXram(h, 0x1805, out rb3);
                        if (IteReadXram(h, 0x049B, out byte f1h) && IteReadXram(h, 0x049C, out byte f1l))
                        {
                            int v = (f1h << 8) | f1l;
                            lastRaw1 = v;
                            if (v is > 0 and < 12000) { if (v < f1min) f1min = v; if (v > f1max) f1max = v; }
                        }
                        if (IteReadXram(h, 0x049D, out byte f2h) && IteReadXram(h, 0x049E, out byte f2l))
                        {
                            int v = (f2h << 8) | f2l;
                            lastRaw2 = v;
                            if (v is > 0 and < 12000) { if (v < f2min) f2min = v; if (v > f2max) f2max = v; }
                        }
                        nextSample = sw.ElapsedMilliseconds + 400;
                    }
                    Thread.Sleep(10);
                }
                lines.Add($"{label}: DCR=0x{dcrVal:X2} ({dcrVal}) CTR0=0x{ctrVal:X2} ({ctrVal}) -> rb DCR2=0x{rb2:X2} DCR3=0x{rb3:X2} | F1=[{f1min}..{f1max}] F2=[{f2min}..{f2max}] RPM | lastRaw F1={lastRaw1} F2={lastRaw2}");
            }

            foreach (byte dcr in new byte[] { 63, 112, 126, 127, 128, 130, 136, 144, 160, 63 })
                HoldAndMeasure("sweep", origCtr, dcr, 2500);

            // Test raising CTR0 (PWM period register) while keeping DCR constant / at max
            IteWriteXram(h, 0x1801, 0xFF); ctrChanged = true;
            IteReadXram(h, 0x1801, out byte ctrRb);
            lines.Add($"After writing CTR0=0xFF -> readback 0x{ctrRb:X2}");
            HoldAndMeasure("ctr255,dcr63", 0xFF, 63, 2500);
            HoldAndMeasure("ctr255,dcr255", 0xFF, 255, 2500);

            // Restore CTR0 and verify fans spin again at baseline
            IteWriteXram(h, 0x1801, origCtr);
            IteReadXram(h, 0x1801, out byte ctrRb2);
            lines.Add($"After restoring CTR0=0x{origCtr:X2} -> readback 0x{ctrRb2:X2}");
            HoldAndMeasure("restore,dcr63", origCtr, 63, 2500);
        }
        catch (Exception ex) { lines.Add($"[FAIL] {ex}"); }
        finally
        {
            if (h != IntPtr.Zero)
            {
                if (ctrChanged) IteWriteXram(h, 0x1801, origCtr);
                IteWriteXram(h, 0x1804, orig2);
                IteWriteXram(h, 0x1805, orig3);
                IteReadXram(h, 0x1801, out byte ctrFinal);
                lines.Add($"RESTORED: CTR0=0x{ctrFinal:X2}, DCR2={orig2}, DCR3={orig3}");
                Native.pawnio_close(h);
            }
            timeEndPeriod(1);
        }
        return lines;
    }

    public static List<string> RunXramReadOnlyScan()
    {
        var lines = new List<string>();
        lines.Add($"=== ITE IT5570 Read-Only XRAM Scan (0x0400..0x07FF, 0x1800..0x183F) ({DateTime.Now:HH:mm:ss}) ===");
        string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
        IntPtr h = IntPtr.Zero;
        try
        {
            if (Native.pawnio_open(out h) < 0 || h == IntPtr.Zero) { lines.Add("[FAIL] open"); return lines; }
            var blob = File.ReadAllBytes(lpcPath);
            if (Native.pawnio_load(h, blob, (UIntPtr)blob.Length) < 0) { lines.Add("[FAIL] load"); return lines; }
            Native.pawnio_execute(h, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
            Native.pawnio_execute(h, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);

            using var mutex = new Mutex(false, @"Global\Access_EC");
            bool gotMutex = mutex.WaitOne(500);
            try
            {
                foreach (var (name, start, end) in new[]
                {
                    ("0x0500..0x05FF", (ushort)0x0500, (ushort)0x05FF),
                    ("0x0600..0x06FF", (ushort)0x0600, (ushort)0x06FF),
                    ("0x0700..0x07FF", (ushort)0x0700, (ushort)0x07FF),
                    ("0x1800..0x183F", (ushort)0x1800, (ushort)0x183F)
                })
                {
                    var nz = new List<string>();
                    for (int addr = start; addr <= end; addr++)
                    {
                        if (IteReadXram(h, (ushort)addr, out byte b) && b != 0)
                            nz.Add($"{addr:X4}={b:X2}");
                    }
                    lines.Add($"\n--- {name} ({nz.Count} non-zero) ---");
                    for (int i = 0; i < nz.Count; i += 12)
                        lines.Add("  " + string.Join(" ", nz.Skip(i).Take(12)));
                }
            }
            finally
            {
                if (gotMutex) mutex.ReleaseMutex();
            }
        }
        catch (Exception ex) { lines.Add($"[FAIL] {ex.Message}"); }
        finally { if (h != IntPtr.Zero) Native.pawnio_close(h); }
        return lines;
    }
}
