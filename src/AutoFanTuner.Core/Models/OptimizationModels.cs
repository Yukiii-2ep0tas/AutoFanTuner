using System.Text.Json.Serialization;

namespace AutoFanTuner.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PresetMode
{
    Quiet,
    Balanced,
    Performance,
    Custom
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ExportedCurveType
{
    Graph,
    Mix,
    Flat
}

public sealed class OptimizationPreferences
{
    public PresetMode Preset { get; set; } = PresetMode.Balanced;

    /// <summary>0.0 = ultra quiet, 1.0 = high noise tolerated.</summary>
    public double NoiseTolerance { get; set; } = 0.45;

    /// <summary>0.0 = allow higher temp and mild downclocking, 1.0 = zero thermal throttling priority.</summary>
    public double TempThrottleTolerance { get; set; } = 0.55;

    /// <summary>Optional seasonal ambient temperature offset in °C (e.g. +8 for summer).</summary>
    public double AmbientTempOffsetC { get; set; }

    public static OptimizationPreferences ForPreset(PresetMode preset, double ambientOffsetC = 0) => preset switch
    {
        PresetMode.Quiet => new OptimizationPreferences
        {
            Preset = PresetMode.Quiet,
            NoiseTolerance = 0.18,
            TempThrottleTolerance = 0.22,
            AmbientTempOffsetC = ambientOffsetC
        },
        PresetMode.Balanced => new OptimizationPreferences
        {
            Preset = PresetMode.Balanced,
            NoiseTolerance = 0.48,
            TempThrottleTolerance = 0.60,
            AmbientTempOffsetC = ambientOffsetC
        },
        PresetMode.Performance => new OptimizationPreferences
        {
            Preset = PresetMode.Performance,
            NoiseTolerance = 0.85,
            TempThrottleTolerance = 0.94,
            AmbientTempOffsetC = ambientOffsetC
        },
        _ => new OptimizationPreferences
        {
            Preset = PresetMode.Custom,
            NoiseTolerance = 0.50,
            TempThrottleTolerance = 0.50,
            AmbientTempOffsetC = ambientOffsetC
        }
    };
}

public sealed class CurvePoint
{
    public double TempC { get; set; }
    public double Percent { get; set; }

    public CurvePoint() { }
    public CurvePoint(double tempC, double percent)
    {
        TempC = Math.Round(tempC, 1);
        Percent = Math.Round(Math.Clamp(percent, 0, 100), 1);
    }
}

public sealed class FittedCurveSpec
{
    public string CurveName { get; set; } = string.Empty;
    public string TempSensorFanControlId { get; set; } = string.Empty;
    public string TempSensorName { get; set; } = string.Empty;
    public List<CurvePoint> Points { get; set; } = new();
    public int ResponseTimeUpSec { get; set; } = 2;
    public int ResponseTimeDownSec { get; set; } = 3;
    public double HysteresisUpC { get; set; } = 2.0;
    public double HysteresisDownC { get; set; } = 2.0;
    public bool IgnoreHysteresisAtLimits { get; set; } = true;
    public double MinTempC { get; set; } = 20;
    public double MaxTempC { get; set; } = 120;
}

public sealed class FanOptimizationPlan
{
    public string FanId { get; set; } = string.Empty;
    public string FanControlId { get; set; } = string.Empty;
    public string FanName { get; set; } = string.Empty;
    public FanRole Role { get; set; }
    public bool IsLockedPump { get; set; }
    public bool ForceApply { get; set; }
    public ExportedCurveType CurveType { get; set; } = ExportedCurveType.Graph;
    public string PrimaryCurveName { get; set; } = string.Empty;
    public List<FittedCurveSpec> Curves { get; set; } = new();
    public int MixFunction { get; set; } // 0 = Max in FanControl
    public double FlatPercent { get; set; } = 100;
    public double TargetIdlePercent { get; set; }
    public double TargetLoadPercent { get; set; }
    public double StartPercent { get; set; }
    public double StopPercent { get; set; }
    public List<ResonanceBand> AvoidBands { get; set; } = new();
    public List<double[]> CalibrationPairs { get; set; } = new();
    public string Explanation { get; set; } = string.Empty;
}

public sealed class OptimizationResult
{
    public OptimizationPreferences Preferences { get; set; } = new();
    public double EstimatedFullLoadCpuTempC { get; set; }
    public double EstimatedFullLoadGpuTempC { get; set; }
    public double EstimatedFullLoadDeltaDba { get; set; }
    public double EstimatedCpuClockRetentionPct { get; set; }
    public double EstimatedGpuClockRetentionPct { get; set; }
    public string SummaryText { get; set; } = string.Empty;
    public List<FanOptimizationPlan> FanPlans { get; set; } = new();
}

public sealed class ExportBundleResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string OutputDirectory { get; set; } = string.Empty;
    public string? BackupPath { get; set; }
    public Dictionary<string, string> ExportedFiles { get; set; } = new();
    public string? CsvSummaryPath { get; set; }
}
