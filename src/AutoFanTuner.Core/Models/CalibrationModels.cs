using System.Text.Json.Serialization;

namespace AutoFanTuner.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CalibrationSpeedMode
{
    Standard,
    Fast
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DominantHeatSource
{
    Cpu,
    Gpu,
    Mixed,
    Board,
    LowImpact
}

public sealed class AcousticPoint
{
    public double CommandPercent { get; set; }
    public double Rpm { get; set; }
    public double RelativeDba { get; set; }
    public double RawDbfsA { get; set; }
    public double PeakHz { get; set; }
    public double TonalityDb { get; set; }
    public bool IsResonant { get; set; }
}

public sealed class ResonanceBand
{
    public double StartPercent { get; set; }
    public double EndPercent { get; set; }
    public double PeakHz { get; set; }
    public double ProminenceDb { get; set; }
}

public sealed class FanAcousticProfile
{
    public string FanId { get; set; } = string.Empty;
    public string FanControlId { get; set; } = string.Empty;
    public string FanName { get; set; } = string.Empty;
    public FanRole Role { get; set; }
    public FanPlacement Placement { get; set; } = FanPlacement.Unassigned;
    public bool IsLocked { get; set; }
    public bool SuspectedPump { get; set; }
    public string? SuspectedPumpReason { get; set; }
    public double MaxDeltaDba { get; set; }
    public double RpmSpan { get; set; }
    public bool ForceApply { get; set; }
    public string? ExistingCurveName { get; set; }

    public double StartPercent { get; set; }
    public double StopPercent { get; set; }
    public double MinEffectivePercent { get; set; }
    public bool ZeroRpmCapable { get; set; }
    public double? UserAnnoyancePercent { get; set; }

    public List<AcousticPoint> Points { get; set; } = new();
    public List<ResonanceBand> ResonanceBands { get; set; } = new();

    public double InterpolateDeltaDba(double percent)
    {
        if (Points.Count == 0) return 0;
        var ordered = Points.OrderBy(p => p.CommandPercent).ToList();
        if (percent <= ordered[0].CommandPercent) return ordered[0].RelativeDba;
        if (percent >= ordered[^1].CommandPercent) return ordered[^1].RelativeDba;

        for (int i = 0; i < ordered.Count - 1; i++)
        {
            var a = ordered[i];
            var b = ordered[i + 1];
            if (percent >= a.CommandPercent && percent <= b.CommandPercent)
            {
                double span = b.CommandPercent - a.CommandPercent;
                if (span <= 1e-6) return a.RelativeDba;
                double t = (percent - a.CommandPercent) / span;
                return a.RelativeDba + t * (b.RelativeDba - a.RelativeDba);
            }
        }
        return ordered[^1].RelativeDba;
    }

    public double InterpolateRpm(double percent)
    {
        if (Points.Count == 0) return 0;
        var ordered = Points.OrderBy(p => p.CommandPercent).ToList();
        if (percent <= ordered[0].CommandPercent) return ordered[0].Rpm;
        if (percent >= ordered[^1].CommandPercent) return ordered[^1].Rpm;

        for (int i = 0; i < ordered.Count - 1; i++)
        {
            var a = ordered[i];
            var b = ordered[i + 1];
            if (percent >= a.CommandPercent && percent <= b.CommandPercent)
            {
                double span = b.CommandPercent - a.CommandPercent;
                if (span <= 1e-6) return a.Rpm;
                double t = (percent - a.CommandPercent) / span;
                return a.Rpm + t * (b.Rpm - a.Rpm);
            }
        }
        return ordered[^1].Rpm;
    }
}

public sealed class ThermalStepRecord
{
    public string PhaseName { get; set; } = string.Empty;
    public string ActiveLoad { get; set; } = "None";
    public Dictionary<string, float> FanCommands { get; set; } = new();
    public bool Converged { get; set; }
    public bool UsedExtrapolation { get; set; }
    public double ExtrapolationR2 { get; set; }
    public double TimeConstantSec { get; set; }
    public double EquilibriumCpuTempC { get; set; }
    public double EquilibriumGpuTempC { get; set; }
    public double EquilibriumGpuHotspotC { get; set; }
    public double EquilibriumVrmTempC { get; set; }
    public double AvgCpuClockMhz { get; set; }
    public double AvgGpuClockMhz { get; set; }
    public double AvgCpuPowerW { get; set; }
    public double AvgGpuPowerW { get; set; }
    public double AvgCpuBenchScore { get; set; }
    public double CpuBenchNormalized { get; set; }
    public double CpuBenchSlopePctPerSec { get; set; }
    public Dictionary<string, double> BoardTemps { get; set; } = new();
    public bool CpuThrottled { get; set; }
    public bool GpuThrottled { get; set; }
    public double EquilibriumDeltaDba { get; set; }
    public double DurationSec { get; set; }
}

public sealed class CpuInflectionPoint
{
    public double Percent { get; set; }
    public double Rpm { get; set; }
    public double BenchNormalized { get; set; }
    public double DeltaDba { get; set; }
    public double CpuPowerW { get; set; }
    public double CpuTempC { get; set; }
    public double CpuClockMhz { get; set; }
}

public sealed class FanThermalSensitivity
{
    public string FanId { get; set; } = string.Empty;
    public string FanName { get; set; } = string.Empty;
    public double CpuCoolingDegPer10Pct { get; set; }
    public double GpuCoolingDegPer10Pct { get; set; }
    public double VrmCoolingDegPer10Pct { get; set; }
    public double BenchGainPctPer10Pct { get; set; }
    public double BoardCoolingDegPer10Pct { get; set; }
    public double DualLoadCoolingScore { get; set; }
    public double OptimalKneePercent { get; set; }
    public List<CpuInflectionPoint> CpuInflectionCurve { get; set; } = new();
    public string? BestBoardSensorId { get; set; }
    public string? BestBoardSensorFanControlId { get; set; }
    public string? BestBoardSensorName { get; set; }
    public bool LowSpeedScoreDeclining { get; set; }
    public double AvgTimeConstantSec { get; set; } = 25.0;
    public DominantHeatSource DominantSource { get; set; } = DominantHeatSource.Mixed;
    public double CpuWeight { get; set; }
    public double GpuWeight { get; set; }
}

public sealed class ThrottleCurvePoint
{
    public double TempC { get; set; }
    public double ClockMhz { get; set; }
    public double RetentionRatio { get; set; }
    public double PowerW { get; set; }
    public bool ThermalThrottled { get; set; }
}

public sealed class DynamicTransientProfile
{
    public double CpuSpikeAmplitudeC { get; set; } = 6.0;
    public double CpuPeakSlopeCPerSec { get; set; } = 3.0;
    public double GpuSpikeAmplitudeC { get; set; } = 3.0;
    public double GpuPeakSlopeCPerSec { get; set; } = 1.5;

    public double RecommendedCpuHysteresisC { get; set; } = 3.0;
    public int RecommendedCpuResponseUpSec { get; set; } = 3;
    public int RecommendedCpuResponseDownSec { get; set; } = 4;

    public double RecommendedGpuHysteresisC { get; set; } = 2.0;
    public int RecommendedGpuResponseUpSec { get; set; } = 2;
    public int RecommendedGpuResponseDownSec { get; set; } = 3;
}

public sealed class CalibrationProfile
{
    public string SchemaVersion { get; set; } = "4.1";
    public int CompletedStage { get; set; } = 3;
    public string CoolingType { get; set; } = "water";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string MachineName { get; set; } = Environment.MachineName;
    public CalibrationSpeedMode SpeedMode { get; set; } = CalibrationSpeedMode.Standard;
    public ControlBackendMode BackendUsed { get; set; } = ControlBackendMode.CoDriveFanControl;
    public bool UsedMicrophone { get; set; } = true;
    public string AudioSourceName { get; set; } = string.Empty;

    public double AmbientDbfsA { get; set; } = -55.0;
    public double BaseCpuIdleC { get; set; } = 40.0;
    public double BaseGpuIdleC { get; set; } = 36.0;
    public double IdleCpuPowerW { get; set; } = 35.0;
    public double IdleGpuPowerW { get; set; } = 25.0;
    public Dictionary<string, double> IdleBoardTemps { get; set; } = new();
    public Dictionary<string, string> BoardSensorRoles { get; set; } = new();
    public double BaseCpuLoadBaselineC { get; set; } = 74.0;
    public double BaseGpuLoadBaselineC { get; set; } = 68.0;
    public double BaseGpuLoadHotspotC { get; set; } = 85.0;
    public double BaseCpuBenchScore { get; set; }
    public double PeakCpuClockMhz { get; set; } = 5200.0;
    public double PeakCpuBenchScore { get; set; }
    public double PeakGpuClockMhz { get; set; } = 2950.0;
    public double DualLoadCpuBenchRatio { get; set; } = 1.0;

    public string PrimaryCpuTempSensorId { get; set; } = string.Empty;
    public string PrimaryCpuTempFanControlId { get; set; } = string.Empty;
    public string PrimaryCpuTempSensorName { get; set; } = "CPU";

    public string PrimaryGpuTempSensorId { get; set; } = string.Empty;
    public string PrimaryGpuTempFanControlId { get; set; } = string.Empty;
    public string PrimaryGpuTempSensorName { get; set; } = "GPU";

    public double DualLoadCpuPenaltyC { get; set; } = 3.5;
    public double DualLoadGpuPenaltyC { get; set; } = 2.0;
    public string? FanControlBaseConfigPath { get; set; }

    public List<FanAcousticProfile> FanAcoustics { get; set; } = new();
    public List<FanThermalSensitivity> FanSensitivities { get; set; } = new();
    public List<ThrottleCurvePoint> CpuThrottleCurve { get; set; } = new();
    public List<ThrottleCurvePoint> GpuThrottleCurve { get; set; } = new();
    public List<ThermalStepRecord> ThermalSteps { get; set; } = new();
    public DynamicTransientProfile DynamicProfile { get; set; } = new();
}
