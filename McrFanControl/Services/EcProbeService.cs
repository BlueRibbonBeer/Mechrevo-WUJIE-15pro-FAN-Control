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
