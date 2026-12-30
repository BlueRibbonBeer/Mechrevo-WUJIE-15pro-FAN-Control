using System.IO;
using System.Runtime.InteropServices;

namespace McrFanControl.Services;

/// <summary>
/// Safe ACPI Embedded Controller (EC) accessor powered by the signed PawnIO kernel driver
/// and namazso's official LpcACPIEC.bin module (strictly restricted to ports 0x62 / 0x66).
/// </summary>
public class PawnIoEcService : IDisposable
{
    private const string PawnIoLibPath = @"C:\Program Files\PawnIO\PawnIOLib.dll";
    private const ushort EcDataPort = 0x62;
    private const ushort EcCmdPort = 0x66;
    private const byte EcCmdRead = 0x80;
    private const byte EcCmdWrite = 0x81;
    private const byte EcStatusObf = 0x01; // Output Buffer Full
    private const byte EcStatusIbf = 0x02; // Input Buffer Full

    private static class Native
    {
        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall)]
        public static extern int pawnio_version(out uint version);

        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall)]
        public static extern int pawnio_open(out IntPtr handle);

        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall)]
        public static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);

        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        public static extern int pawnio_execute(
            IntPtr handle,
            string name,
            ulong[] input,
            UIntPtr inSize,
            ulong[]? output,
            UIntPtr outSize,
            out UIntPtr returnSize);

        [DllImport(PawnIoLibPath, CallingConvention = CallingConvention.StdCall)]
        public static extern int pawnio_close(IntPtr handle);
    }

    private readonly object _lock = new();
    private IntPtr _handle = IntPtr.Zero;
    private bool _loaded;
    private bool _disposed;

    public bool IsReady => _handle != IntPtr.Zero && _loaded;
    public string LastError { get; private set; } = string.Empty;

    public static bool IsDriverInstalled => File.Exists(PawnIoLibPath);

    public bool Open(string? modulePath = null)
    {
        lock (_lock)
        {
            if (IsReady) return true;
            if (!IsDriverInstalled)
            {
                LastError = $"未找到 {PawnIoLibPath}";
                return false;
            }

            string binPath = modulePath ?? Path.Combine(AppContext.BaseDirectory, "Assets", "LpcACPIEC.bin");
            if (!File.Exists(binPath))
            {
                binPath = Path.Combine(AppContext.BaseDirectory, "LpcACPIEC.bin");
            }
            if (!File.Exists(binPath))
            {
                LastError = $"未找到 LpcACPIEC.bin 模块: {binPath}";
                return false;
            }

            try
            {
                int hr = Native.pawnio_open(out _handle);
                if (hr < 0 || _handle == IntPtr.Zero)
                {
                    LastError = $"pawnio_open 失败: HRESULT=0x{hr:X8}";
                    _handle = IntPtr.Zero;
                    return false;
                }

                byte[] blob = File.ReadAllBytes(binPath);
                hr = Native.pawnio_load(_handle, blob, (UIntPtr)blob.Length);
                if (hr < 0)
                {
                    LastError = $"pawnio_load LpcACPIEC.bin 失败: HRESULT=0x{hr:X8}";
                    Native.pawnio_close(_handle);
                    _handle = IntPtr.Zero;
                    return false;
                }

                _loaded = true;
                LastError = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"初始化 PawnIO 失败: {ex.Message}";
                return false;
            }
        }
    }

    private bool PioRead(ushort port, out byte value)
    {
        value = 0;
        var input = new ulong[] { port };
        var output = new ulong[1];
        int hr = Native.pawnio_execute(
            _handle, "ioctl_pio_read",
            input, (UIntPtr)1,
            output, (UIntPtr)1,
            out _);
        if (hr < 0)
        {
            LastError = $"pio_read(0x{port:X2}) 失败: 0x{hr:X8}";
            return false;
        }
        value = (byte)(output[0] & 0xFF);
        return true;
    }

    private bool PioWrite(ushort port, byte value)
    {
        var input = new ulong[] { port, value };
        int hr = Native.pawnio_execute(
            _handle, "ioctl_pio_write",
            input, (UIntPtr)2,
            null, UIntPtr.Zero,
            out _);
        if (hr < 0)
        {
            LastError = $"pio_write(0x{port:X2}, 0x{value:X2}) 失败: 0x{hr:X8}";
            return false;
        }
        return true;
    }

    private bool WaitStatus(byte mask, byte expected, int maxSpin = 20000)
    {
        byte last = 0xFF;
        for (int i = 0; i < maxSpin; i++)
        {
            if (!PioRead(EcCmdPort, out byte st)) return false;
            last = st;
            if ((st & mask) == expected) return true;
            if (i > 100 && (i % 50) == 0) Thread.Sleep(1);
        }
        LastError = $"EC 等待超时 (mask=0x{mask:X2}, expected=0x{expected:X2}, lastStatus=0x{last:X2})";
        return false;
    }

    private static Mutex? AcquireEcMutex()
    {
        try
        {
            var m = new Mutex(false, @"Global\Access_EC");
            if (m.WaitOne(1000)) return m;
            m.Dispose();
        }
        catch { }
        return null;
    }

    public bool ReadEcByte(byte addr, out byte value)
    {
        value = 0;
        lock (_lock)
        {
            if (!IsReady && !Open()) return false;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                using var mutex = AcquireEcMutex();
                // Drain stale OBF if present
                for (int d = 0; d < 4; d++)
                {
                    if (PioRead(EcCmdPort, out byte st) && (st & EcStatusObf) != 0)
                        PioRead(EcDataPort, out _);
                    else
                        break;
                }

                if (!WaitStatus(EcStatusIbf, 0)) continue;
                if (!PioWrite(EcCmdPort, EcCmdRead)) continue;
                if (!WaitStatus(EcStatusIbf, 0)) continue;
                if (!PioWrite(EcDataPort, addr)) continue;
                if (!WaitStatus(EcStatusObf, EcStatusObf)) continue;
                if (PioRead(EcDataPort, out value)) return true;
            }
            return false;
        }
    }

    public bool WriteEcByte(byte addr, byte value)
    {
        lock (_lock)
        {
            if (!IsReady && !Open()) return false;

            using var mutex = AcquireEcMutex();
            if (!WaitStatus(EcStatusIbf, 0)) return false;
            if (!PioWrite(EcCmdPort, EcCmdWrite)) return false;
            if (!WaitStatus(EcStatusIbf, 0)) return false;
            if (!PioWrite(EcDataPort, addr)) return false;
            if (!WaitStatus(EcStatusIbf, 0)) return false;
            return PioWrite(EcDataPort, value);
        }
    }

    /// <summary>
    /// Strictly read-only dump of EC RAM 0x00..0xFF.
    /// </summary>
    public byte[]? DumpEcRam(int length = 256)
    {
        if (!IsReady && !Open()) return null;
        var buf = new byte[length];
        for (int i = 0; i < length; i++)
        {
            if (!ReadEcByte((byte)i, out byte b))
                return null;
            buf[i] = b;
        }
        return buf;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            if (_handle != IntPtr.Zero)
            {
                try { Native.pawnio_close(_handle); } catch { }
                _handle = IntPtr.Zero;
            }
            _loaded = false;
        }
    }
}
