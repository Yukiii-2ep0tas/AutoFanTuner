using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Stress;

public sealed class SafetyLimits
{
    public float MaxCpuTempC { get; set; } = 100f;
    public float MaxGpuCoreTempC { get; set; } = 93f;
    public float MaxGpuHotspotTempC { get; set; } = 108f;
    public float MaxVrmTempC { get; set; } = 108f;
}

public sealed class SafetyWatchdog
{
    public SafetyLimits Limits { get; }

    public SafetyWatchdog(SafetyLimits? limits = null)
    {
        Limits = limits ?? new SafetyLimits();
    }

    public bool CheckTrip(TelemetrySnapshot snap, out string? tripReason)
    {
        if (snap.CpuTempC >= Limits.MaxCpuTempC)
        {
            tripReason = $"CPU 温度达到安全红线 ({snap.CpuTempC:F1}°C ≥ {Limits.MaxCpuTempC:F0}°C)";
            return true;
        }
        if (snap.GpuTempC >= Limits.MaxGpuCoreTempC)
        {
            tripReason = $"GPU 核心温度达到安全红线 ({snap.GpuTempC:F1}°C ≥ {Limits.MaxGpuCoreTempC:F0}°C)";
            return true;
        }
        if (snap.GpuHotspotC >= Limits.MaxGpuHotspotTempC)
        {
            tripReason = $"GPU 热点温度达到安全红线 ({snap.GpuHotspotC:F1}°C ≥ {Limits.MaxGpuHotspotTempC:F0}°C)";
            return true;
        }
        if (snap.VrmOrBoardTempC >= Limits.MaxVrmTempC)
        {
            tripReason = $"主板/VRM 温度达到安全红线 ({snap.VrmOrBoardTempC:F1}°C ≥ {Limits.MaxVrmTempC:F0}°C)";
            return true;
        }

        tripReason = null;
        return false;
    }
}
