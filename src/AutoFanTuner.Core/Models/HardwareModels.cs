using System.Text.Json.Serialization;

namespace AutoFanTuner.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ControlBackendMode
{
    CoDriveFanControl,
    DirectLhm,
    Simulated
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FanRole
{
    Unknown,
    CaseOrRadiator,
    GpuFan,
    Pump
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FanPlacement
{
    Unassigned,
    Top,
    Front,
    Rear,
    Bottom,
    Gpu,
    Pump
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TempSensorCategory
{
    Cpu,
    GpuCore,
    GpuHotspot,
    GpuMemory,
    VrmOrBoard,
    Storage,
    Other
}

public sealed class FanControlChannel
{
    public string Id { get; set; } = string.Empty;
    public string FanControlId { get; set; } = string.Empty;
    public string? PairedRpmSensorId { get; set; }
    public string? FanControlPairedRpmId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string HardwareName { get; set; } = string.Empty;
    public FanRole Role { get; set; } = FanRole.Unknown;
    public FanPlacement Placement { get; set; } = FanPlacement.Unassigned;
    public bool IsLocked { get; set; }
    public string? LockReason { get; set; }
    public bool IsHidden { get; set; }
    public bool IsAvailable { get; set; } = true;
    public bool IsReadOnlyObservation { get; set; }
    public bool ForceApply { get; set; }
    public bool RequiresCoDrive { get; set; }
    public float CurrentPercent { get; set; }
    public float CurrentRpm { get; set; }
    public string? ExistingCurveName { get; set; }
    public List<double[]> ExistingCalibration { get; set; } = new();
}

public sealed class TempSensorInfo
{
    public string Id { get; set; } = string.Empty;
    public string FanControlId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string HardwareName { get; set; } = string.Empty;
    public TempSensorCategory Category { get; set; } = TempSensorCategory.Other;
    public float CurrentTempC { get; set; }
}

public sealed class AudioDeviceInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
}

public sealed class AudioSample
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public double DbfsA { get; set; } = -70.0;
    public double RawDbfs { get; set; } = -70.0;
    public double PeakFrequencyHz { get; set; }
    public double TonalityProminenceDb { get; set; }
    public double Rms { get; set; }
    public string Source { get; set; } = "none";
}

public sealed class TelemetrySnapshot
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public Dictionary<string, float> FanRpms { get; set; } = new();
    public Dictionary<string, float> FanCommands { get; set; } = new();
    public Dictionary<string, float> Temperatures { get; set; } = new();

    public float CpuTempC { get; set; }
    public float CpuClockMhz { get; set; }
    public float CpuPowerW { get; set; }
    public double CpuBenchScore { get; set; }
    public double CpuBenchNormalized { get; set; }
    public bool CpuThermalThrottle { get; set; }

    public float GpuTempC { get; set; }
    public float GpuHotspotC { get; set; }
    public float GpuMemTempC { get; set; }
    public float GpuClockMhz { get; set; }
    public float GpuPowerW { get; set; }
    public bool GpuThermalThrottle { get; set; }

    public float VrmOrBoardTempC { get; set; }

    public double AudioDbfsA { get; set; } = -70.0;
    public double AudioDeltaDba { get; set; }
    public double AudioPeakHz { get; set; }
    public double AudioTonalityDb { get; set; }
}

public sealed class SystemCheckReport
{
    public bool IsAdmin { get; set; }
    public bool PawnIoInstalled { get; set; }
    public string? PawnIoVersion { get; set; }
    public bool FanControlFound { get; set; }
    public string? FanControlExePath { get; set; }
    public string? FanControlConfigDir { get; set; }
    public string? FanControlConfigPath { get; set; }
    public string? FanControlVersion { get; set; }
    public bool FanControlRunning { get; set; }
    public ControlBackendMode RecommendedBackend { get; set; } = ControlBackendMode.DirectLhm;
    public ControlBackendMode ActiveBackend { get; set; } = ControlBackendMode.DirectLhm;
    public List<FanControlChannel> Fans { get; set; } = new();
    public List<TempSensorInfo> TempSensors { get; set; } = new();
    public List<AudioDeviceInfo> AudioDevices { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public bool AdlxActive { get; set; }
    public bool FurMarkFound { get; set; }
    public string? FurMarkPath { get; set; }
    public string CpuStressEngine { get; set; } = string.Empty;
    public string GpuStressEngine { get; set; } = string.Empty;
    public bool WingetAvailable { get; set; }
}
