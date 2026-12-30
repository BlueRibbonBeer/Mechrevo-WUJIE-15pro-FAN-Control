using System.Management;

namespace McrFanControl.Services;

public record SystemSnapshot(
    double CpuTempC,
    double CpuLoadPercent,
    bool TempValid,
    string TempSource,
    string MachineModel,
    string BiosVersion
);

public class SensorService
{
    public string MachineModel { get; private set; } = "Unknown";
    public string BaseBoard { get; private set; } = "Unknown";
    public string BiosVersion { get; private set; } = "Unknown";
    public string CpuName { get; private set; } = "Unknown";

    public SensorService()
    {
        LoadStaticSystemInfo();
    }

    private void LoadStaticSystemInfo()
    {
        try
        {
            using var cs = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            foreach (ManagementObject obj in cs.Get())
            {
                MachineModel = $"{obj["Manufacturer"]} {obj["Model"]}".Trim();
                break;
            }
        }
        catch { }

        try
        {
            using var bb = new ManagementObjectSearcher("SELECT Product FROM Win32_BaseBoard");
            foreach (ManagementObject obj in bb.Get())
            {
                BaseBoard = obj["Product"]?.ToString()?.Trim() ?? "Unknown";
                break;
            }
        }
        catch { }

        try
        {
            using var bios = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            foreach (ManagementObject obj in bios.Get())
            {
                BiosVersion = obj["SMBIOSBIOSVersion"]?.ToString()?.Trim() ?? "Unknown";
                break;
            }
        }
        catch { }

        try
        {
            using var cpu = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
            foreach (ManagementObject obj in cpu.Get())
            {
                CpuName = obj["Name"]?.ToString()?.Trim() ?? "Unknown";
                break;
            }
        }
        catch { }
    }

    public SystemSnapshot ReadSnapshot()
    {
        double tempC = 0;
        bool tempValid = false;
        string tempSource = "ACPI ThermalZone";

        try
        {
            using var tz = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            double maxTemp = -1;
            string bestInstance = "";
            foreach (ManagementObject obj in tz.Get())
            {
                var raw = Convert.ToDouble(obj["CurrentTemperature"]);
                var celsius = (raw / 10.0) - 273.15;
                if (celsius is > 0 and < 130 && celsius > maxTemp)
                {
                    maxTemp = celsius;
                    bestInstance = obj["InstanceName"]?.ToString() ?? "TZ";
                }
            }

            if (maxTemp > 0)
            {
                tempC = Math.Round(maxTemp, 1);
                tempValid = true;
                tempSource = bestInstance.Replace(@"ACPI\ThermalZone\", "");
            }
        }
        catch
        {
            tempSource = "无法读取";
        }

        double cpuLoad = 0;
        try
        {
            using var proc = new ManagementObjectSearcher("SELECT LoadPercentage FROM Win32_Processor");
            double sum = 0;
            int count = 0;
            foreach (ManagementObject obj in proc.Get())
            {
                if (obj["LoadPercentage"] != null)
                {
                    sum += Convert.ToDouble(obj["LoadPercentage"]);
                    count++;
                }
            }
            if (count > 0) cpuLoad = Math.Round(sum / count, 0);
        }
        catch { }

        return new SystemSnapshot(tempC, cpuLoad, tempValid, tempSource, MachineModel, BiosVersion);
    }
}
