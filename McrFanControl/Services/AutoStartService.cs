using System.Diagnostics;

namespace McrFanControl.Services;

/// <summary>
/// Manages Windows login auto-start using Task Scheduler with Highest privileges
/// so the elevated app starts cleanly without a UAC prompt at every logon.
/// </summary>
public static class AutoStartService
{
    private const string TaskName = "McrFanControl";

    public static bool IsEnabled()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{TaskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            return p?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Success, string Message) SetEnabled(bool enable, string? exePath = null)
    {
        try
        {
            string targetExe = exePath ?? Environment.ProcessPath ?? string.Empty;
            if (enable && (string.IsNullOrEmpty(targetExe) || !System.IO.File.Exists(targetExe)))
                return (false, "未找到可执行文件路径");

            string args = enable
                ? $"/Create /TN \"{TaskName}\" /TR \"\\\"{targetExe}\\\"\" /SC ONLOGON /RL HIGHEST /F"
                : $"/Delete /TN \"{TaskName}\" /F";

            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (false, "无法启动 schtasks.exe");
            p.WaitForExit(5000);
            if (p.ExitCode == 0)
                return (true, enable ? "已开启开机自启（管理员计划任务）" : "已关闭开机自启");

            var err = p.StandardError.ReadToEnd().Trim();
            return (false, string.IsNullOrEmpty(err) ? $"schtasks 返回 {p.ExitCode}" : err);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
