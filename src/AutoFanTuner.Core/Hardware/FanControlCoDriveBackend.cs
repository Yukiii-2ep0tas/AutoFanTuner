using System.Text;
using AutoFanTuner.Core.FanControl;
using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Hardware;

/// <summary>
/// Co-Drive Hardware Backend: reads live temperatures/clocks/power via LibreHardwareMonitorLib (PawnIO)
/// while actuating ALL fan speeds (including AMD RX 9070 XT ADLX and 3rd-party plugins!) via
/// FanControl's official CLI (-c temp_step.json). Safely restores original FanControl config on exit.
/// </summary>
public sealed class FanControlCoDriveBackend : IHardwareBackend
{
    private readonly FanControlInstallation _installation;
    private readonly ParsedFanControlBaseConfig _baseConfig;
    private readonly string _baseJsonText;
    private readonly LhmHardwareBackend _lhmTelemetry;
    private readonly FanControlExporter _exporter = new();
    private readonly List<FanControlChannel> _fans = new();
    private readonly Dictionary<string, float> _currentCommands = new(StringComparer.OrdinalIgnoreCase);
    private string? _backupPath;
    private string? _tempConfigFileName;
    private string? _tempConfigFullPath;
    private readonly SemaphoreSlim _actuateLock = new(1, 1);

    public ControlBackendMode Mode => ControlBackendMode.CoDriveFanControl;
    public bool IsInitialized { get; private set; }

    public FanControlCoDriveBackend(FanControlInstallation installation, ParsedFanControlBaseConfig baseConfig)
    {
        _installation = installation;
        _baseConfig = baseConfig;
        _baseJsonText = File.ReadAllText(baseConfig.SourcePath);
        _lhmTelemetry = new LhmHardwareBackend(baseConfig);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _lhmTelemetry.InitializeAsync(ct);

        _backupPath = FanControlDiscovery.BackupConfig(_baseConfig.SourcePath);

        _fans.Clear();
        var lhmFans = _lhmTelemetry.GetFans();

        // Use FanControl's authoritative control list (includes ADLX RX 9070 XT, NVAPI, plugins, SuperIO)
        foreach (var fcCtrl in _baseConfig.Controls)
        {
            if (fcCtrl.IsHidden) continue;

            // Enrich live RPM from LHM if matched
            var lhmMatch = lhmFans.FirstOrDefault(f =>
                f.Id.Equals(fcCtrl.Id, StringComparison.OrdinalIgnoreCase) ||
                (fcCtrl.Role == FanRole.GpuFan && f.Role == FanRole.GpuFan));

            var clone = new FanControlChannel
            {
                Id = fcCtrl.Id,
                FanControlId = fcCtrl.FanControlId,
                PairedRpmSensorId = lhmMatch?.PairedRpmSensorId ?? fcCtrl.PairedRpmSensorId,
                FanControlPairedRpmId = fcCtrl.FanControlPairedRpmId,
                Name = fcCtrl.Name,
                HardwareName = fcCtrl.HardwareName,
                Role = fcCtrl.Role,
                IsHidden = fcCtrl.IsHidden,
                IsAvailable = fcCtrl.IsAvailable,
                ForceApply = fcCtrl.ForceApply,
                RequiresCoDrive = fcCtrl.RequiresCoDrive,
                CurrentPercent = lhmMatch?.CurrentPercent ?? 50f,
                CurrentRpm = lhmMatch?.CurrentRpm ?? 0f,
                ExistingCurveName = fcCtrl.ExistingCurveName,
                ExistingCalibration = fcCtrl.ExistingCalibration
            };

            _fans.Add(clone);
            _currentCommands[clone.Id] = clone.CurrentPercent;
        }

        PumpDetector.ApplyDetection(_fans, _baseConfig.FlatCurvePercents);

        if (!string.IsNullOrEmpty(_installation.ConfigDir))
        {
            _tempConfigFileName = "_autofan_codrive_step.json";
            _tempConfigFullPath = Path.Combine(_installation.ConfigDir, _tempConfigFileName);
        }

        IsInitialized = true;
    }

    public IReadOnlyList<FanControlChannel> GetFans() => _fans;
    public IReadOnlyList<TempSensorInfo> GetTempSensors() => _lhmTelemetry.GetTempSensors();

    public TelemetrySnapshot SampleTelemetry()
    {
        var snap = _lhmTelemetry.SampleTelemetry();
        var lhmFans = _lhmTelemetry.GetFans();

        // Map LHM RPM readings onto FanControl IDs (including ADLX GPU -> LHM GPU fan RPM)
        foreach (var f in _fans)
        {
            float rpm = 0f;
            if (snap.FanRpms.TryGetValue(f.Id, out var directRpm))
            {
                rpm = directRpm;
            }
            else if (f.PairedRpmSensorId != null)
            {
                rpm = _lhmTelemetry.ReadRpmByIdentifier(f.PairedRpmSensorId) ?? 0f;
            }
            else if (f.Role == FanRole.GpuFan)
            {
                var lhmGpu = lhmFans.FirstOrDefault(x => x.Role == FanRole.GpuFan);
                if (lhmGpu != null) rpm = lhmGpu.CurrentRpm;
            }

            f.CurrentRpm = rpm;
            snap.FanRpms[f.Id] = rpm;
            if (_currentCommands.TryGetValue(f.Id, out var cmd))
            {
                f.CurrentPercent = cmd;
                snap.FanCommands[f.Id] = cmd;
            }
        }

        return snap;
    }

    public async Task SetFanSpeedAsync(string fanId, float percent, CancellationToken ct = default)
    {
        var copy = new Dictionary<string, float>(_currentCommands, StringComparer.OrdinalIgnoreCase)
        {
            [fanId] = Math.Clamp(percent, 0f, 100f)
        };
        await SetAllFanSpeedsAsync(copy, ct);
    }

    public async Task SetAllFanSpeedsAsync(IReadOnlyDictionary<string, float> commands, CancellationToken ct = default)
    {
        await _actuateLock.WaitAsync(ct);
        try
        {
            var lockedIds = new HashSet<string>(
                _fans.Where(f => f.IsLocked).Select(f => f.FanControlId),
                StringComparer.OrdinalIgnoreCase);

            foreach (var (id, pct) in commands)
            {
                if (!lockedIds.Contains(id))
                    _currentCommands[id] = Math.Clamp(pct, 0f, 100f);
            }

            if (!string.IsNullOrEmpty(_tempConfigFullPath) && !string.IsNullOrEmpty(_installation.ExePath))
            {
                var stepJson = _exporter.BuildCoDriveManualStepJson(_baseJsonText, _currentCommands, lockedIds);
                await File.WriteAllTextAsync(_tempConfigFullPath, stepJson, new UTF8Encoding(false), ct);
                FanControlDiscovery.SwitchConfigCli(_installation.ExePath, _tempConfigFileName!);
            }
        }
        finally
        {
            _actuateLock.Release();
        }
    }

    public Task RestoreDefaultsAsync()
    {
        try
        {
            if (!string.IsNullOrEmpty(_installation.ExePath))
            {
                var restoreTarget = Path.GetFileName(_baseConfig.SourcePath);
                FanControlDiscovery.SwitchConfigCli(_installation.ExePath, restoreTarget);
            }
            if (!string.IsNullOrEmpty(_tempConfigFullPath) && File.Exists(_tempConfigFullPath))
            {
                File.Delete(_tempConfigFullPath);
            }
        }
        catch { }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        RestoreDefaultsAsync().GetAwaiter().GetResult();
        _lhmTelemetry.Dispose();
        _actuateLock.Dispose();
    }
}
