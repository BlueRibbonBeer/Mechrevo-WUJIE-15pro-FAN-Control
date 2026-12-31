using System.IO;
using System.Runtime.InteropServices;

namespace McrFanControl.Services;

/// <summary>
/// Reads true AMD Ryzen CPU Tctl temperature directly from the SMU THM_TCON_CUR_TMP
/// register (SMN 0x00059800) via PawnIO's signed AMDFamily17.bin module.
/// Same register and formula used by HWiNFO64, LibreHardwareMonitor, and Linux k10temp.
/// </summary>
public class AmdTctlService : IDisposable
{
    private const string PawnIoLibPath = @"C:\Program Files\PawnIO\PawnIOLib.dll";
    private const uint ThmTconCurTmpAddr = 0x00059800;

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

    private readonly object _lock = new();
    private IntPtr _handle = IntPtr.Zero;
    private bool _disposed;

    public bool IsReady { get; private set; }
    public string LastError { get; private set; } = string.Empty;

    public bool Open()
    {
        lock (_lock)
        {
            if (IsReady) return true;
            if (!File.Exists(PawnIoLibPath))
            {
                LastError = "未安装 PawnIO 驱动";
                return false;
            }

            string binPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AMDFamily17.bin");
            if (!File.Exists(binPath))
                binPath = Path.Combine(AppContext.BaseDirectory, "AMDFamily17.bin");
            if (!File.Exists(binPath))
            {
                LastError = $"未找到 AMDFamily17.bin: {binPath}";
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

                var blob = File.ReadAllBytes(binPath);
                hr = Native.pawnio_load(_handle, blob, (UIntPtr)blob.Length);
                if (hr < 0)
                {
                    LastError = $"pawnio_load AMDFamily17.bin 失败: 0x{hr:X8}";
                    Native.pawnio_close(_handle);
                    _handle = IntPtr.Zero;
                    return false;
                }

                IsReady = true;
                LastError = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                LastError = $"初始化 AMD Tctl 失败: {ex.Message}";
                return false;
            }
        }
    }

    public (bool Valid, double TempC, uint Raw) ReadTctlC()
    {
        lock (_lock)
        {
            if (!IsReady && !Open()) return (false, 0, 0);

            var outBuf = new ulong[1];
            int hr = Native.pawnio_execute(
                _handle, "ioctl_read_smn",
                [ThmTconCurTmpAddr], (UIntPtr)1,
                outBuf, (UIntPtr)1,
                out _);

            if (hr < 0)
                return (false, 0, 0);

            uint raw = (uint)(outBuf[0] & 0xFFFFFFFF);
            if (raw == 0 || raw == 0xFFFFFFFF)
                return (false, 0, raw);

            double tempC = ((raw >> 21) & 0x7FF) * 0.125;
            if ((raw & (1u << 19)) != 0) // RANGE_SEL bit
                tempC -= 49.0;

            if (tempC is < 0 or > 125)
                return (false, 0, raw);

            return (true, Math.Round(tempC, 1), raw);
        }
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
            IsReady = false;
        }
    }
}
