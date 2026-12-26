using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Hardware;

/// <summary>
/// Automatically detects AIO / custom loop water pumps so calibration never stalls them at 0%.
/// </summary>
public static class PumpDetector
{
    private static readonly string[] PumpKeywords =
    {
        "pump", "aio", "w_pump", "water_pump", "水泵", "冷头"
    };

    public static void ApplyDetection(
        IList<FanControlChannel> channels,
        IReadOnlyDictionary<string, double>? flatCurvePercents = null)
    {
        foreach (var ch in channels)
        {
            if (ch.Role == FanRole.GpuFan) continue;

            var reasons = new List<string>();
            var lowerName = (ch.Name + " " + ch.Id).ToLowerInvariant();

            if (PumpKeywords.Any(k => lowerName.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                reasons.Add("名称匹配水泵关键词");
            }

            if (ch.CurrentRpm >= 2600 && ch.Role != FanRole.GpuFan)
            {
                reasons.Add($"高转速特征 ({ch.CurrentRpm:F0} RPM)");
            }

            if (!string.IsNullOrEmpty(ch.ExistingCurveName) &&
                flatCurvePercents != null &&
                flatCurvePercents.TryGetValue(ch.ExistingCurveName, out var flatPct) &&
                flatPct >= 85 &&
                lowerName.Contains("water"))
            {
                reasons.Add($"原配置固定高功率曲线 ({ch.ExistingCurveName}: {flatPct:F0}%)");
            }

            if (reasons.Count > 0)
            {
                ch.Role = FanRole.Pump;
                ch.IsLocked = true;
                ch.LockReason = $"疑似水泵 ({string.Join(" / ", reasons)})，已自动锁定保护，可手动解锁";
            }
        }
    }
}
