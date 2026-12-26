using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Hardware;

public interface IHardwareBackend : IDisposable
{
    ControlBackendMode Mode { get; }
    bool IsInitialized { get; }

    Task InitializeAsync(CancellationToken ct = default);
    IReadOnlyList<FanControlChannel> GetFans();
    IReadOnlyList<TempSensorInfo> GetTempSensors();

    TelemetrySnapshot SampleTelemetry();
    Task SetFanSpeedAsync(string fanId, float percent, CancellationToken ct = default);
    Task SetAllFanSpeedsAsync(IReadOnlyDictionary<string, float> commands, CancellationToken ct = default);
    Task RestoreDefaultsAsync();

    /// <summary>Optional hook for simulated backend to react to synthetic stress load.</summary>
    void NotifySyntheticLoad(float cpuLoadRatio, float gpuLoadRatio) { }
}
