using System.Management;

namespace McrFanControl.Services;

public record MifsResult(bool Success, byte[] OutData, ushort Reserved, byte StatusCode, string Message)
{
    public string OutHex => OutData.Length > 0
        ? string.Join(" ", OutData.Take(12).Select(b => b.ToString("X2")))
        : "(empty)";
}

public record FanRpmReading(int Fan1Rpm, int Fan2Rpm, bool Valid, string RawHex);

/// <summary>
/// Native Windows WMI client for MICommonInterface (MIFS / Tongfang / Bitland).
/// GUID: {b60bfb48-3e5b-49e4-a0e9-8cffe1b3434b}
/// Instance: ACPI\PNP0C14\MIFS_0
/// Requires Administrator privileges. No third-party kernel drivers needed.
/// </summary>
public class MifsWmiService : IDisposable
{
    public const string WmiNamespace = @"root\wmi";
    public const string WmiClass = "MICommonInterface";
    public const string MethodName = "MiInterface";

    private const byte OpGet = 0xFA;
    private const byte OpSet = 0xFB;

    public const byte CmdPerformanceMode = 0x08;
    public const byte CmdFanRpm = 0x0D;
    public const byte CmdMaxFanSwitch = 0x14;
    public const byte CmdFanPwmDuty = 0x15;

    // Bitland/MIFS SystemPerMode (0x08) mapping verified against live OSD on WUJIE15 PRO (T153_HPT_V03):
    // 0 = 狂暴 (3rd gear), 1 = 均衡 (2nd gear), 2 = 静音 (1st gear). Setting 3 clamps back to 2.
    public const byte PerfModePerformance = 0;
    public const byte PerfModeBalanced = 1;
    public const byte PerfModeQuiet = 2;

    private readonly object _lock = new();
    private ManagementObject? _instance;
    private bool _disposed;

    public bool IsConnected => _instance != null;
    public string InstanceName { get; private set; } = string.Empty;
    public string LastError { get; private set; } = string.Empty;

    public event Action<string>? LogMessage;

    public bool Connect()
    {
        lock (_lock)
        {
            try
            {
                _instance?.Dispose();
                _instance = null;

                using var searcher = new ManagementObjectSearcher(WmiNamespace, $"SELECT * FROM {WmiClass}");
                foreach (ManagementObject obj in searcher.Get())
                {
                    _instance = obj;
                    InstanceName = obj["InstanceName"]?.ToString() ?? WmiClass;
                    LastError = string.Empty;
                    Log($"已连接 WMI 接口: {InstanceName}");
                    return true;
                }

                LastError = $"未在 {WmiNamespace} 中找到 {WmiClass} 实例";
                Log(LastError);
                return false;
            }
            catch (Exception ex)
            {
                LastError = $"连接 WMI 失败: {ex.Message}";
                Log(LastError);
                return false;
            }
        }
    }

    public MifsResult InvokeRaw(byte op, byte cmd, byte[]? payload = null)
    {
        lock (_lock)
        {
            if (_instance == null && !Connect())
            {
                return new MifsResult(false, Array.Empty<byte>(), 0, 0xFF, LastError);
            }

            var inData = new byte[32];
            inData[0] = 0x00;
            inData[1] = op;
            inData[2] = 0x00;
            inData[3] = cmd;

            if (payload != null)
            {
                var len = Math.Min(payload.Length, inData.Length - 4);
                Array.Copy(payload, 0, inData, 4, len);
            }

            try
            {
                using var inParams = _instance!.GetMethodParameters(MethodName);
                inParams["InData"] = inData;

                using var outParams = _instance.InvokeMethod(MethodName, inParams, null);
                var outData = outParams?["OutData"] as byte[] ?? Array.Empty<byte>();
                var reserved = outParams?["Reserved"] is ushort r ? r : (ushort)0;
                byte status = outData.Length > 1 ? outData[1] : (byte)0x00;

                // On MIFS firmware, OutData[1] == 0x80 indicates success; 0xE0 indicates unsupported/denied
                bool ok = status == 0x80;
                string msg = ok
                    ? "OK"
                    : status == 0xE0
                        ? "固件拒绝或当前供电/BIOS不支持 (0xE0)"
                        : $"返回状态码 0x{status:X2}";

                return new MifsResult(ok, outData, reserved, status, msg);
            }
            catch (ManagementException mex)
            {
                return new MifsResult(false, Array.Empty<byte>(), 0, 0xFF, $"WMI 异常: {mex.Message}");
            }
            catch (Exception ex)
            {
                return new MifsResult(false, Array.Empty<byte>(), 0, 0xFF, $"调用异常: {ex.Message}");
            }
        }
    }

    public FanRpmReading ReadFanRpm()
    {
        var res = InvokeRaw(OpGet, CmdFanRpm);
        if (!res.Success || res.OutData.Length < 8)
        {
            return new FanRpmReading(0, 0, false, res.OutHex);
        }

        int fan1 = BitConverter.ToUInt16(res.OutData, 4);
        int fan2 = BitConverter.ToUInt16(res.OutData, 6);
        return new FanRpmReading(fan1, fan2, true, res.OutHex);
    }

    public (bool Success, int Mode, string RawHex) GetPerformanceMode()
    {
        var res = InvokeRaw(OpGet, CmdPerformanceMode);
        if (!res.Success || res.OutData.Length < 5)
            return (false, -1, res.OutHex);
        return (true, res.OutData[4], res.OutHex);
    }

    public MifsResult SetPerformanceMode(byte mode)
    {
        var res = InvokeRaw(OpSet, CmdPerformanceMode, [mode]);
        var label = mode switch
        {
            PerfModePerformance => "狂暴(0)",
            PerfModeBalanced => "均衡(1)",
            PerfModeQuiet => "静音(2)",
            _ => $"模式({mode})"
        };

        if (res.Success)
        {
            var verify = GetPerformanceMode();
            Log($"SET 性能模式 (0x08 -> {label}): 成功 | 回读={(verify.Success ? verify.Mode.ToString() : "失败")}");
        }
        else
        {
            Log($"SET 性能模式 (0x08 -> {label}): {res.Message} [{res.OutHex}]");
        }
        return res;
    }

    public (bool Success, byte Value, string RawHex) GetMaxFanSwitch()
    {
        var res = InvokeRaw(OpGet, CmdMaxFanSwitch);
        if (!res.Success || res.OutData.Length < 5)
            return (false, 0, res.OutHex);
        return (true, res.OutData[4], res.OutHex);
    }

    public MifsResult SetManualFanSwitch(bool enable)
    {
        byte val = enable ? (byte)0x01 : (byte)0x00;
        var res = InvokeRaw(OpSet, CmdMaxFanSwitch, [val]);
        Log($"SET 风扇手动/强冷开关 (0x14 -> {val}): {(res.Success ? "成功" : res.Message)} [{res.OutHex}]");
        return res;
    }

    public MifsResult SetFanDuty(int fan1Percent, int fan2Percent)
    {
        // Convert 0-100% into 0-255 PWM byte
        byte p1 = (byte)Math.Clamp((int)Math.Round(fan1Percent * 2.55), 0, 255);
        byte p2 = (byte)Math.Clamp((int)Math.Round(fan2Percent * 2.55), 0, 255);
        var res = InvokeRaw(OpSet, CmdFanPwmDuty, [p1, p2]);
        if (!res.Success)
        {
            Log($"SET 风扇PWM (0x15 -> {fan1Percent}%/{fan2Percent}%): {res.Message} [{res.OutHex}]");
        }
        return res;
    }

    public MifsResult RestoreAutoEc()
    {
        var r1 = SetFanDuty(0, 0);
        var r2 = SetManualFanSwitch(false);
        Log($"已尝试恢复 EC 自动温控 (0x14=0)");
        return r2.Success ? r2 : r1;
    }

    /// <summary>
    /// Safe read-only scan of GET (0xFA) commands 0x00..0x28 for diagnostics.
    /// </summary>
    public List<string> RunReadOnlyProbe()
    {
        var lines = new List<string>();
        lines.Add($"=== MIFS 只读探测 ({DateTime.Now:HH:mm:ss}) ===");
        lines.Add($"实例: {(IsConnected ? InstanceName : "未连接")}");

        foreach (byte cmd in Enumerable.Range(0x00, 0x29).Select(i => (byte)i))
        {
            var res = InvokeRaw(OpGet, cmd);
            if (res.Success)
            {
                bool hasPayload = res.OutData.Skip(4).Take(16).Any(b => b != 0);
                if (hasPayload || cmd is 0x08 or 0x0D or 0x13 or 0x14 or 0x15)
                {
                    var u16a = res.OutData.Length >= 6 ? BitConverter.ToUInt16(res.OutData, 4) : 0;
                    var u16b = res.OutData.Length >= 8 ? BitConverter.ToUInt16(res.OutData, 6) : 0;
                    lines.Add($"CMD 0x{cmd:X2} ({cmd,2}): {res.OutHex}  | u16[4..5]={u16a}, u16[6..7]={u16b}");
                }
            }
            else if (cmd is 0x08 or 0x0D or 0x14 or 0x15)
            {
                lines.Add($"CMD 0x{cmd:X2} ({cmd,2}): FAIL - {res.Message}");
            }
        }

        lines.Add("=== 探测完成 (未执行任何写入指令) ===");
        return lines;
    }

    private void Log(string msg) => LogMessage?.Invoke($"[{DateTime.Now:HH:mm:ss}] {msg}");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            _instance?.Dispose();
            _instance = null;
        }
    }
}
