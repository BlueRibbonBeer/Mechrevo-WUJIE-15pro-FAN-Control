using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using McrFanControl.Models;

namespace McrFanControl.Services;

public class CurveFilePoint
{
    [JsonPropertyName("temperature")] public double Temperature { get; set; }
    [JsonPropertyName("speed")] public double Speed { get; set; }
}

public class CurveFileStrategy
{
    [JsonPropertyName("startTempC")] public double StartTempC { get; set; } = 45;
    [JsonPropertyName("stopBelowStartTemp")] public bool StopBelowStartTemp { get; set; } = true;
    [JsonPropertyName("hysteresisC")] public double HysteresisC { get; set; } = 3;
    [JsonPropertyName("spinUpDelaySeconds")] public double SpinUpDelaySeconds { get; set; } = 2;
    [JsonPropertyName("spinDownDelaySeconds")] public double SpinDownDelaySeconds { get; set; } = 5;
    [JsonPropertyName("safetyTempC")] public double SafetyTempC { get; set; } = 90;
    [JsonPropertyName("safetyForceMax")] public bool SafetyForceMax { get; set; } = true;
    [JsonPropertyName("minActiveDutyPercent")] public double MinActiveDutyPercent { get; set; } = 20;
}

public class CurveFileData
{
    [JsonPropertyName("format")] public string Format { get; set; } = "mcr-curve";
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("savedAt")] public DateTime SavedAt { get; set; }
    [JsonPropertyName("linkFans")] public bool LinkFans { get; set; }
    [JsonPropertyName("fan1")] public List<CurveFilePoint> Fan1 { get; set; } = new();
    [JsonPropertyName("fan2")] public List<CurveFilePoint> Fan2 { get; set; } = new();
    [JsonPropertyName("strategy")] public CurveFileStrategy? Strategy { get; set; }
}

/// <summary>
/// Saves/loads fan curve files (JSON) including optional thermal strategy parameters.
/// Loading validates and clamps everything into the editor's supported ranges.
/// </summary>
public static class CurveFileService
{
    public const string FormatId = "mcr-curve";
    public const int FormatVersion = 1;
    public const int MaxPoints = 12;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MCR Fan Control", "Curves");

    public static string EnsureDefaultDirectory()
    {
        try { Directory.CreateDirectory(DefaultDirectory); } catch { }
        return DefaultDirectory;
    }

    public static CurveFileData ToCurveFile(FanConfig config, string? name = null) => new()
    {
        Format = FormatId,
        Version = FormatVersion,
        Name = string.IsNullOrWhiteSpace(name) ? "未命名曲线" : name.Trim(),
        SavedAt = DateTime.Now,
        LinkFans = config.LinkFans,
        Fan1 = config.Fan1Curve.Select(p => new CurveFilePoint { Temperature = p.Temperature, Speed = p.SpeedPercent }).ToList(),
        Fan2 = config.Fan2Curve.Select(p => new CurveFilePoint { Temperature = p.Temperature, Speed = p.SpeedPercent }).ToList(),
        Strategy = new CurveFileStrategy
        {
            StartTempC = config.Strategy.StartTempC,
            StopBelowStartTemp = config.Strategy.StopBelowStartTemp,
            HysteresisC = config.Strategy.HysteresisC,
            SpinUpDelaySeconds = config.Strategy.SpinUpDelaySeconds,
            SpinDownDelaySeconds = config.Strategy.SpinDownDelaySeconds,
            SafetyTempC = config.Strategy.SafetyTempC,
            SafetyForceMax = config.Strategy.SafetyForceMax,
            MinActiveDutyPercent = config.Strategy.MinActiveDutyPercent
        }
    };

    public static (bool Ok, string Message) Save(string path, FanConfig config, string? name = null)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var data = ToCurveFile(config, name ?? Path.GetFileNameWithoutExtension(path));
            string json = JsonSerializer.Serialize(data, JsonOptions);
            File.WriteAllText(path, json);
            return (true, $"曲线已保存: {path}");
        }
        catch (Exception ex)
        {
            return (false, $"保存曲线失败: {ex.Message}");
        }
    }

    public static bool TryLoad(string path, out CurveFileData? data, out string error)
    {
        data = null;
        error = string.Empty;
        try
        {
            string json = File.ReadAllText(path);
            var raw = JsonSerializer.Deserialize<CurveFileData>(json, JsonOptions);
            if (raw == null)
            {
                error = "文件内容为空或格式不正确";
                return false;
            }

            if (!string.IsNullOrEmpty(raw.Format) &&
                !raw.Format.Equals(FormatId, StringComparison.OrdinalIgnoreCase))
            {
                error = $"不是 MCR 曲线文件 (format={raw.Format})";
                return false;
            }

            if (raw.Version > FormatVersion)
            {
                error = $"不支持的曲线文件版本: {raw.Version}";
                return false;
            }

            if (!TryNormalizeCurve(raw.Fan1, out var fan1, out string err1))
            {
                error = $"风扇 1 曲线无效: {err1}";
                return false;
            }

            // Fan2 optional: fall back to fan1 when missing (e.g. hand-written files)
            List<CurvePoint> fan2;
            if (raw.Fan2 == null || raw.Fan2.Count == 0)
            {
                fan2 = fan1.Select(p => p.Clone()).ToList();
            }
            else if (!TryNormalizeCurve(raw.Fan2, out fan2, out string err2))
            {
                error = $"风扇 2 曲线无效: {err2}";
                return false;
            }

            var strategy = raw.Strategy == null ? null : NormalizeStrategy(raw.Strategy);

            data = new CurveFileData
            {
                Format = FormatId,
                Version = FormatVersion,
                Name = string.IsNullOrWhiteSpace(raw.Name) ? Path.GetFileNameWithoutExtension(path) : raw.Name.Trim(),
                SavedAt = raw.SavedAt,
                LinkFans = raw.LinkFans,
                Fan1 = fan1.Select(ToPoint).ToList(),
                Fan2 = fan2.Select(ToPoint).ToList(),
                Strategy = strategy
            };
            return true;
        }
        catch (JsonException ex)
        {
            error = $"JSON 解析失败: {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            error = $"读取曲线文件失败: {ex.Message}";
            return false;
        }
    }

    public static List<CurvePoint> ToCurvePoints(IEnumerable<CurveFilePoint> points) =>
        points.Select(p => new CurvePoint(Math.Clamp(p.Temperature, 30, 100), Math.Clamp(p.Speed, 0, 100)))
              .OrderBy(p => p.Temperature).ToList();

    private static CurveFilePoint ToPoint(CurvePoint p) => new() { Temperature = p.Temperature, Speed = p.SpeedPercent };

    private static bool TryNormalizeCurve(List<CurveFilePoint>? source, out List<CurvePoint> curve, out string error)
    {
        curve = new List<CurvePoint>();
        error = string.Empty;
        if (source == null || source.Count == 0)
        {
            error = "没有任何控制点";
            return false;
        }

        var cleaned = new List<CurvePoint>();
        foreach (var p in source)
        {
            if (p == null || double.IsNaN(p.Temperature) || double.IsNaN(p.Speed) ||
                double.IsInfinity(p.Temperature) || double.IsInfinity(p.Speed))
                continue;
            cleaned.Add(new CurvePoint(
                Math.Round(Math.Clamp(p.Temperature, 30, 100)),
                Math.Round(Math.Clamp(p.Speed, 0, 100))));
        }

        // Sort by temperature and merge duplicate temperatures (keep the last value given)
        var byTemp = new SortedDictionary<double, CurvePoint>();
        foreach (var p in cleaned)
            byTemp[p.Temperature] = p;
        curve = byTemp.Values.Select(p => new CurvePoint(p.Temperature, p.SpeedPercent)).ToList();

        if (curve.Count < 2)
        {
            error = "至少需要 2 个不同温度的控制点";
            return false;
        }

        if (curve.Count > MaxPoints)
        {
            // keep first and last, subsample the middle evenly
            var trimmed = new List<CurvePoint> { curve[0] };
            int inner = MaxPoints - 2;
            double step = (curve.Count - 2.0) / inner;
            for (int i = 0; i < inner; i++)
                trimmed.Add(curve[(int)Math.Round((i + 1) * step)]);
            trimmed.Add(curve[^1]);
            curve = trimmed.OrderBy(p => p.Temperature).ToList();
        }
        return true;
    }

    private static CurveFileStrategy NormalizeStrategy(CurveFileStrategy s)
    {
        var r = new CurveFileStrategy
        {
            StartTempC = Math.Clamp(Math.Round(s.StartTempC), 30, 75),
            StopBelowStartTemp = s.StopBelowStartTemp,
            HysteresisC = Math.Clamp(Math.Round(s.HysteresisC), 1, 10),
            SpinUpDelaySeconds = Math.Clamp(Math.Round(s.SpinUpDelaySeconds), 0, 10),
            SpinDownDelaySeconds = Math.Clamp(Math.Round(s.SpinDownDelaySeconds), 0, 20),
            SafetyTempC = Math.Clamp(Math.Round(s.SafetyTempC), 75, 100),
            SafetyForceMax = s.SafetyForceMax,
            MinActiveDutyPercent = Math.Clamp(Math.Round(s.MinActiveDutyPercent), 0, 100)
        };
        // Keep the start threshold safely below the protection threshold
        if (r.StartTempC > r.SafetyTempC - 5)
            r.StartTempC = Math.Max(30, r.SafetyTempC - 5);
        return r;
    }
}
