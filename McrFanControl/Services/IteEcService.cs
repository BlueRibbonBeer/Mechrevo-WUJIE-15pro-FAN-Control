using System.IO;
using System.Runtime.InteropServices;

namespace McrFanControl.Services;

/// <summary>
/// Direct hardware PWM & tachometer controller for the ITE IT5570 EC (ChipID 0x5570, Slot 1: 0x4E/0x4F)
/// powered by the signed PawnIO kernel driver and official LpcIO.bin module.
/// Verified live on MECHREVO WUJIE15 PRO (T153_HPT_V03):
///   - CTR0 (0x1801): PWM full-scale cycle count (0x3F = 63)
///   - DCR3 (0x1805): Fan 1 PWM duty register (0..CTR0)
///   - DCR2 (0x1804): Fan 2 PWM duty register (0..CTR0)
///   - 0x049B..0x049C: Fan 1 RPM (big-endian u16)
///   - 0x049D..0x049E: Fan 2 RPM (big-endian u16)
/// Note: The EC firmware naturally ramps DCR2/DCR3 back toward its own target over ~2-3s,
/// so callers in manual/curve mode should refresh SetFanDuty() every ~250ms.
/// This also provides natural fail-safe recovery if the app crashes or exits.
/// </summary>
public class IteEcService : IDisposable
{
    private const string PawnIoLibPath = @"C:\Program Files\PawnIO\PawnIOLib.dll";
    private const ushort AddrCtr0 = 0x1801;
    private const ushort AddrFan1Dcr = 0x1805; // DCR3 (mapped to Fan 1 RPM 0x049B..0x049C)
    private const ushort AddrFan2Dcr = 0x1804; // DCR2 (mapped to Fan 2 RPM 0x049D..0x049E)
    private const ushort AddrFan1RpmHi = 0x049B;
    private const ushort AddrFan1RpmLo = 0x049C;
    private const ushort AddrFan2RpmHi = 0x049D;
    private const ushort AddrFan2RpmLo = 0x049E;
    private const ushort AddrTempCpu = 0x041A; // TSR4: live CPU temperature (C); WMI TZ01_0 is frozen at 50.1C on this BIOS
    private const ushort AddrTempAlt1 = 0x041C; // TSR6
    private const ushort AddrTempAlt2 = 0x041E; // TSR8

    private static class Native
    {
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint uPeriod);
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

    private readonly object _lock = new();
    private IntPtr _handle = IntPtr.Zero;
    private bool _disposed;

    // Dedicated high-frequency hold loop (15ms) to beat the EC's ~150ms internal overwrite loop cleanly
    private Thread? _holdThread;
    private volatile bool _holdActive;
    private volatile int _holdFan1;
    private volatile int _holdFan2;

    public bool IsReady { get; private set; }
    public ushort ChipId { get; private set; }
    public byte PwmMax { get; private set; } = 0x3F;
    public string LastError { get; private set; } = string.Empty;

    public static bool IsDriverInstalled => File.Exists(PawnIoLibPath);

    public bool Open()
    {
        lock (_lock)
        {
            if (IsReady) return true;
            if (!IsDriverInstalled)
            {
                LastError = "未安装 PawnIO 驱动";
                return false;
            }

            string lpcPath = Path.Combine(AppContext.BaseDirectory, "Assets", "LpcIO.bin");
            if (!File.Exists(lpcPath))
                lpcPath = Path.Combine(AppContext.BaseDirectory, "LpcIO.bin");

            if (!File.Exists(lpcPath))
            {
                LastError = $"未找到 LpcIO.bin: {lpcPath}";
                return false;
            }

            try
            {
                int hr = Native.pawnio_open(out _handle);
                if (hr < 0 || _handle == IntPtr.Zero)
                {
                    LastError = $"pawnio_open 失败: 0x{hr:X8}";
                    _handle = IntPtr.Zero;
                    return false;
                }

                var blob = File.ReadAllBytes(lpcPath);
                hr = Native.pawnio_load(_handle, blob, (UIntPtr)blob.Length);
                if (hr < 0)
                {
                    LastError = $"pawnio_load LpcIO.bin 失败: 0x{hr:X8}";
                    Native.pawnio_close(_handle);
                    _handle = IntPtr.Zero;
                    return false;
                }

                // Select Super I/O slot 1 (0x4E/0x4F)
                Native.pawnio_execute(_handle, "ioctl_select_slot", [1], (UIntPtr)1, null, UIntPtr.Zero, out _);
                Native.pawnio_execute(_handle, "ioctl_find_bars", [], UIntPtr.Zero, null, UIntPtr.Zero, out _);

                var outId = new ulong[1];
                hr = Native.pawnio_execute(_handle, "ioctl_superio_inw", [0x20], (UIntPtr)1, outId, (UIntPtr)1, out _);
                ChipId = hr >= 0 ? (ushort)(outId[0] & 0xFFFF) : (ushort)0;

                if (ChipId != 0x5570 && ChipId != 0x5571)
                {
                    LastError = $"检测到非预期 EC 芯片: 0x{ChipId:X4}";
                    Native.pawnio_close(_handle);
                    _handle = IntPtr.Zero;
                    return false;
                }

                if (ReadXramUnsafe(AddrCtr0, out byte ctr0) && ctr0 is >= 10 and <= 255)
                    PwmMax = (byte)Math.Min((int)ctr0, HardwareDutyMax);
                else
                    PwmMax = 0x3F;

                IsReady = true;
                LastError = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"初始化 ITE EC 失败: {ex.Message}";
                if (_handle != IntPtr.Zero)
                {
                    try { Native.pawnio_close(_handle); } catch { }
                    _handle = IntPtr.Zero;
                }
                return false;
            }
        }
    }

    private bool ReadXramUnsafe(ushort addr, out byte value)
    {
        value = 0;
        if (_handle == IntPtr.Zero) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2E, 0x11], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2F, (ulong)(addr >> 8)], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2E, 0x10], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2F, (ulong)(addr & 0xFF)], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2E, 0x12], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        var outVal = new ulong[1];
        if (Native.pawnio_execute(_handle, "ioctl_superio_inb", [0x2F], (UIntPtr)1, outVal, (UIntPtr)1, out _) < 0) return false;
        value = (byte)(outVal[0] & 0xFF);
        return true;
    }

    private bool WriteXramUnsafe(ushort addr, byte value)
    {
        if (_handle == IntPtr.Zero) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2E, 0x11], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2F, (ulong)(addr >> 8)], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2E, 0x10], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2F, (ulong)(addr & 0xFF)], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2E, 0x12], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        if (Native.pawnio_execute(_handle, "ioctl_superio_outb", [0x2F, value], (UIntPtr)2, null, UIntPtr.Zero, out _) < 0) return false;
        return true;
    }

    // Shared named mutex coordinating EC access with other EC tools / ACPI.
    private static readonly Mutex EcMutex = new(false, @"Global\Access_EC");

    /// <summary>
    /// Minimum non-zero duty (%) that reliably spins the fans. Below this the motors stall while
    /// PWM is still asserted, which makes the EC firmware enter its fan-protection state and
    /// continuously override DCR2/DCR3 (the "spin-stop-spin" pulsing).
    /// </summary>
    public const int MinSpinPercent = 25;

    /// <summary>
    /// DCR is a 7-bit duty register: 0x00..0x7F. Writing bit7 (>= 0x80) makes the fan stop.
    /// DCR = PwmMax (CTR0, 63 on this board) corresponds to the classic "100%"; values 64..127
    /// spin the fans noticeably faster (~6500/4900 RPM vs ~3850/2950 RPM).
    /// </summary>
    public const int HardwareDutyMax = 0x7F;

    /// <summary>Extended slider range when "unlock over 100%" is enabled (200% -> DCR 127).</summary>
    public const int OverdriveMaxPercent = 200;

    /// <summary>Turns 0 into 0 (intentional stop) and floors any non-zero target to MinSpinPercent.</summary>
    public static int ApplyDutyFloor(int percent)
    {
        percent = Math.Clamp(percent, 0, OverdriveMaxPercent);
        return percent == 0 ? 0 : Math.Max(percent, MinSpinPercent);
    }

    /// <summary>
    /// Maps UI percent to raw DCR preserving the existing 0..100% scale (0..PwmMax = 0..63):
    /// 101..200% linearly extends into DCR PwmMax+1..127. Never returns >= 0x80.
    /// </summary>
    public static byte PercentToRaw(int percent, int baseMax)
    {
        percent = ApplyDutyFloor(percent);
        if (percent == 0) return 0;
        baseMax = Math.Clamp(baseMax, 1, HardwareDutyMax);
        double raw = percent <= 100
            ? percent * baseMax / 100.0
            : baseMax + (percent - 100) * (HardwareDutyMax - baseMax) / 100.0;
        return (byte)Math.Clamp((int)Math.Round(raw), 0, HardwareDutyMax);
    }

    /// <summary>Inverse of <see cref="PercentToRaw"/> for duty readback.</summary>
    public static int RawToPercent(byte raw, int baseMax)
    {
        baseMax = Math.Clamp(baseMax, 1, HardwareDutyMax);
        raw = (byte)Math.Min((int)raw, HardwareDutyMax);
        double percent = raw <= baseMax
            ? raw * 100.0 / baseMax
            : 100.0 + (raw - baseMax) * 100.0 / (HardwareDutyMax - baseMax);
        return (int)Math.Round(Math.Clamp(percent, 0, OverdriveMaxPercent));
    }

    /// <summary>
    /// Runs <paramref name="body"/> while holding <c>Global\Access_EC</c> (up to 200ms).
    /// The mutex is always released on the acquiring thread - disposing a mutex without releasing
    /// it leaves it "abandoned", which previously made every later WaitOne time out and turned
    /// EC access into unguarded concurrent I/O.
    /// </summary>
    private static T WithEcMutex<T>(Func<T> body)
    {
        bool acquired = false;
        try
        {
            acquired = EcMutex.WaitOne(200);
        }
        catch (AbandonedMutexException)
        {
            acquired = true; // ownership is granted together with the exception
        }
        catch (ObjectDisposedException)
        {
            return body();
        }
        catch { }

        try
        {
            return body();
        }
        finally
        {
            if (acquired)
            {
                try { EcMutex.ReleaseMutex(); } catch { }
            }
        }
    }

    public (bool Valid, int Fan1Rpm, int Fan2Rpm) ReadFanRpm()
    {
        lock (_lock)
        {
            if (!IsReady && !Open()) return (false, 0, 0);
            return WithEcMutex(() =>
            {
                if (ReadXramUnsafe(AddrFan1RpmHi, out byte f1h) &&
                    ReadXramUnsafe(AddrFan1RpmLo, out byte f1l) &&
                    ReadXramUnsafe(AddrFan2RpmHi, out byte f2h) &&
                    ReadXramUnsafe(AddrFan2RpmLo, out byte f2l))
                {
                    return (true, (f1h << 8) | f1l, (f2h << 8) | f2l);
                }
                return (false, 0, 0);
            });
        }
    }

    public (bool Valid, double TempC, string Source) ReadCpuTempC()
    {
        lock (_lock)
        {
            if (!IsReady && !Open()) return (false, 0, "EC 未就绪");
            return WithEcMutex(() =>
            {
                if (ReadXramUnsafe(AddrTempCpu, out byte t4) &&
                    ReadXramUnsafe(AddrTempAlt1, out byte t6) &&
                    ReadXramUnsafe(AddrTempAlt2, out byte t8))
                {
                    // Pick the hottest valid sensor among TSR4/TSR6/TSR8
                    int best = 0;
                    string src = "EC TSR4";
                    if (t4 is >= 15 and <= 115 && t4 >= best) { best = t4; src = "EC TSR4"; }
                    if (t6 is >= 15 and <= 115 && t6 > best) { best = t6; src = "EC TSR6"; }
                    if (t8 is >= 15 and <= 115 && t8 > best) { best = t8; src = "EC TSR8"; }
                    if (best > 0) return (true, (double)best, src);
                }
                return (false, 0.0, "EC 温度无效");
            });
        }
    }

    public (bool Valid, int Fan1Percent, int Fan2Percent) ReadDutyPercent()
    {
        lock (_lock)
        {
            if (!IsReady && !Open()) return (false, 0, 0);
            return WithEcMutex(() =>
            {
                if (ReadXramUnsafe(AddrFan1Dcr, out byte d1) &&
                    ReadXramUnsafe(AddrFan2Dcr, out byte d2))
                {
                    int p1 = RawToPercent(d1, PwmMax);
                    int p2 = RawToPercent(d2, PwmMax);
                    return (true, p1, p2);
                }
                return (false, 0, 0);
            });
        }
    }

    public bool SetFanDuty(int fan1Percent, int fan2Percent)
    {
        int f1 = ApplyDutyFloor(fan1Percent);
        int f2 = ApplyDutyFloor(fan2Percent);
        lock (_lock)
        {
            if (!IsReady && !Open()) return false;
            return WithEcMutex(() =>
            {
                byte raw1 = PercentToRaw(f1, PwmMax);
                byte raw2 = PercentToRaw(f2, PwmMax);
                bool ok1 = WriteXramUnsafe(AddrFan1Dcr, raw1);
                bool ok2 = WriteXramUnsafe(AddrFan2Dcr, raw2);
                return ok1 && ok2;
            });
        }
    }

    public void StartHold(int fan1Percent, int fan2Percent, int intervalMs = 10)
    {
        _holdFan1 = ApplyDutyFloor(fan1Percent);
        _holdFan2 = ApplyDutyFloor(fan2Percent);

        if (_holdActive && _holdThread is { IsAlive: true })
            return;

        _holdActive = true;
        _holdThread = new Thread(() =>
        {
            int sleep = Math.Clamp(intervalMs, 5, 200);
            // Without 1ms timer resolution Thread.Sleep quantizes to the ~15.6ms system tick,
            // which is too slow to reliably beat the EC's low-temperature zero-RPM DCR overwrite.
            try { Native.timeBeginPeriod(1); } catch { }
            try
            {
                while (_holdActive && !_disposed)
                {
                    if (IsReady)
                        SetFanDuty(_holdFan1, _holdFan2);
                    Thread.Sleep(sleep);
                }
            }
            finally
            {
                try { Native.timeEndPeriod(1); } catch { }
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Normal,
            Name = "MCR-IT5570-PwmHold"
        };
        _holdThread.Start();
    }

    public void StopHold()
    {
        _holdActive = false;
        var t = _holdThread;
        _holdThread = null;
        if (t is { IsAlive: true } && t != Thread.CurrentThread)
        {
            t.Join(200);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopHold();
        lock (_lock)
        {
            if (_handle != IntPtr.Zero)
            {
                try { Native.pawnio_close(_handle); } catch { }
                _handle = IntPtr.Zero;
            }
            IsReady = false;
        }
    }
}
