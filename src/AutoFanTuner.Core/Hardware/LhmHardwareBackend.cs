using LibreHardwareMonitor.Hardware;
using AutoFanTuner.Core.FanControl;
using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Hardware;

/// <summary>
/// Direct hardware sensor + PWM control backend built on LibreHardwareMonitorLib (0.9.6 + PawnIO).
/// </summary>
public sealed class LhmHardwareBackend : IHardwareBackend
{
    private Computer? _computer;
    private readonly UpdateVisitor _visitor = new();
    private readonly List<FanControlChannel> _fans = new();
    private readonly List<TempSensorInfo> _temps = new();
    private readonly Dictionary<string, ISensor> _controlSensors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ISensor> _rpmSensors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ISensor> _tempSensors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ISensor> _cpuClockSensors = new();
    private readonly List<ISensor> _gpuClockSensors = new();
    private readonly List<ISensor> _cpuPowerSensors = new();
    private readonly List<ISensor> _gpuPowerSensors = new();
    private readonly List<ISensor> _throttleSensors = new();
    private readonly ParsedFanControlBaseConfig? _baseConfig;
    private readonly object _sync = new();

    public ControlBackendMode Mode => ControlBackendMode.DirectLhm;
    public bool IsInitialized { get; private set; }

    public LhmHardwareBackend(ParsedFanControlBaseConfig? baseConfig = null)
    {
        _baseConfig = baseConfig;
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            DisposeComputer();

            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMotherboardEnabled = true,
                IsControllerEnabled = true,
                IsStorageEnabled = true,
                IsMemoryEnabled = false,
                IsNetworkEnabled = false
            };

            _computer.Open();
            _computer.Accept(_visitor);

            DiscoverSensors();
            IsInitialized = true;
        }
        return Task.CompletedTask;
    }

    private void DiscoverSensors()
    {
        _fans.Clear();
        _temps.Clear();
        _controlSensors.Clear();
        _rpmSensors.Clear();
        _tempSensors.Clear();
        _cpuClockSensors.Clear();
        _gpuClockSensors.Clear();
        _cpuPowerSensors.Clear();
        _gpuPowerSensors.Clear();
        _throttleSensors.Clear();

        if (_computer == null) return;

        var allSensors = new List<(IHardware Hw, ISensor Sensor)>();
        foreach (var hw in _computer.Hardware)
        {
            CollectSensorsRecursive(hw, allSensors);
        }

        var baseControlMap = _baseConfig?.Controls.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase)
                             ?? new Dictionary<string, FanControlChannel>(StringComparer.OrdinalIgnoreCase);

        foreach (var (hw, sensor) in allSensors)
        {
            var id = sensor.Identifier.ToString();
            switch (sensor.SensorType)
            {
                case SensorType.Fan:
                    _rpmSensors[id] = sensor;
                    break;

                case SensorType.Temperature:
                    _tempSensors[id] = sensor;
                    var cat = ClassifyLhmTemp(hw, sensor);
                    _temps.Add(new TempSensorInfo
                    {
                        Id = id,
                        FanControlId = MapToFanControlTempId(id, cat),
                        Name = sensor.Name,
                        HardwareName = hw.Name,
                        Category = cat,
                        CurrentTempC = sensor.Value ?? 0f
                    });
                    break;

                case SensorType.Clock:
                    if (hw.HardwareType == HardwareType.Cpu)
                        _cpuClockSensors.Add(sensor);
                    else if (IsGpuHardware(hw.HardwareType) &&
                             sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                        _gpuClockSensors.Add(sensor);
                    break;

                case SensorType.Power:
                    if (hw.HardwareType == HardwareType.Cpu &&
                        (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                         sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase)))
                        _cpuPowerSensors.Add(sensor);
                    else if (IsGpuHardware(hw.HardwareType))
                        _gpuPowerSensors.Add(sensor);
                    break;

                case SensorType.Factor:
                case SensorType.Level:
                    if (sensor.Name.Contains("Throttl", StringComparison.OrdinalIgnoreCase) ||
                        sensor.Name.Contains("PROCHOT", StringComparison.OrdinalIgnoreCase) ||
                        sensor.Name.Contains("PerfCap", StringComparison.OrdinalIgnoreCase))
                    {
                        _throttleSensors.Add(sensor);
                    }
                    break;
            }
        }

        // Build controllable fan list
        foreach (var (hw, sensor) in allSensors)
        {
            if (sensor.SensorType != SensorType.Control || sensor.Control == null) continue;
            var id = sensor.Identifier.ToString();
            _controlSensors[id] = sensor;

            baseControlMap.TryGetValue(id, out var fcMeta);
            bool isGpu = IsGpuHardware(hw.HardwareType);

            // Try to match paired RPM sensor (either from FanControl config or same index under same SuperIO/GPU)
            string? pairedRpmId = fcMeta?.PairedRpmSensorId;
            if (string.IsNullOrEmpty(pairedRpmId) || !_rpmSensors.ContainsKey(pairedRpmId))
            {
                var guessedRpmId = id.Replace("/control/", "/fan/");
                if (_rpmSensors.ContainsKey(guessedRpmId))
                    pairedRpmId = guessedRpmId;
            }

            float currentRpm = (pairedRpmId != null && _rpmSensors.TryGetValue(pairedRpmId, out var rpmS))
                ? (rpmS.Value ?? 0f)
                : 0f;

            // Map LHM GPU control id to FanControl ADLX/NVAPI id if present in baseConfig
            string fcId = fcMeta?.FanControlId ?? id;
            if (isGpu && fcMeta == null && _baseConfig != null)
            {
                var fcGpuCtrl = _baseConfig.Controls.FirstOrDefault(c => c.Role == FanRole.GpuFan && !c.IsHidden);
                if (fcGpuCtrl != null) fcId = fcGpuCtrl.FanControlId;
            }

            bool isHidden = fcMeta?.IsHidden ?? false;
            var channel = new FanControlChannel
            {
                Id = id,
                FanControlId = fcId,
                PairedRpmSensorId = pairedRpmId,
                FanControlPairedRpmId = fcMeta?.FanControlPairedRpmId ?? pairedRpmId,
                Name = fcMeta?.Name ?? $"{hw.Name} - {sensor.Name}",
                HardwareName = hw.Name,
                Role = isGpu ? FanRole.GpuFan : FanRole.CaseOrRadiator,
                IsHidden = isHidden,
                IsAvailable = !isHidden && (currentRpm > 0 || fcMeta?.IsAvailable == true || isGpu),
                ForceApply = fcMeta?.ForceApply ?? isGpu,
                CurrentPercent = sensor.Value ?? 0f,
                CurrentRpm = currentRpm,
                ExistingCurveName = fcMeta?.ExistingCurveName,
                ExistingCalibration = fcMeta?.ExistingCalibration ?? new List<double[]>()
            };

            _fans.Add(channel);
        }

        PumpDetector.ApplyDetection(_fans, _baseConfig?.FlatCurvePercents);
    }

    private string MapToFanControlTempId(string lhmId, TempSensorCategory category)
    {
        if (_baseConfig == null) return lhmId;
        if (_baseConfig.TempSensors.Any(t => t.FanControlId.Equals(lhmId, StringComparison.OrdinalIgnoreCase)))
            return lhmId;

        // If GPU uses ADLX/NVAPI in FanControl, map LHM GPU temp to the FanControl ADLX/NVAPI temp ID
        if (category is TempSensorCategory.GpuCore or TempSensorCategory.GpuHotspot or TempSensorCategory.GpuMemory)
        {
            var match = _baseConfig.TempSensors.FirstOrDefault(t => t.Category == category);
            if (match != null) return match.FanControlId;
        }
        return lhmId;
    }

    public IReadOnlyList<FanControlChannel> GetFans() => _fans;
    public IReadOnlyList<TempSensorInfo> GetTempSensors() => _temps;

    public TelemetrySnapshot SampleTelemetry()
    {
        lock (_sync)
        {
            if (_computer == null) return new TelemetrySnapshot();
            _computer.Accept(_visitor);

            var snap = new TelemetrySnapshot { TimestampUtc = DateTime.UtcNow };

            foreach (var f in _fans)
            {
                if (_controlSensors.TryGetValue(f.Id, out var cSensor))
                {
                    f.CurrentPercent = cSensor.Value ?? f.CurrentPercent;
                    snap.FanCommands[f.Id] = f.CurrentPercent;
                }
                if (f.PairedRpmSensorId != null && _rpmSensors.TryGetValue(f.PairedRpmSensorId, out var rSensor))
                {
                    f.CurrentRpm = rSensor.Value ?? 0f;
                    snap.FanRpms[f.Id] = f.CurrentRpm;
                }
            }

            foreach (var t in _temps)
            {
                if (_tempSensors.TryGetValue(t.Id, out var ts) && ts.Value.HasValue)
                {
                    t.CurrentTempC = ts.Value.Value;
                    snap.Temperatures[t.Id] = t.CurrentTempC;
                }
            }

            // Pick best representative CPU temp (prefer CCDs Average / Tctl/Tdie / Package)
            var cpuTemps = _temps.Where(t => t.Category == TempSensorCategory.Cpu && t.CurrentTempC > 5).ToList();
            var primaryCpu = cpuTemps.FirstOrDefault(t => t.Name.Contains("CCDs Average", StringComparison.OrdinalIgnoreCase))
                          ?? cpuTemps.FirstOrDefault(t => t.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase))
                          ?? cpuTemps.FirstOrDefault(t => t.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                          ?? cpuTemps.FirstOrDefault();
            snap.CpuTempC = primaryCpu?.CurrentTempC ?? 0f;

            var gpuCore = _temps.FirstOrDefault(t => t.Category == TempSensorCategory.GpuCore && t.CurrentTempC > 5);
            var gpuHot = _temps.FirstOrDefault(t => t.Category == TempSensorCategory.GpuHotspot && t.CurrentTempC > 5);
            var gpuMem = _temps.FirstOrDefault(t => t.Category == TempSensorCategory.GpuMemory && t.CurrentTempC > 5);
            var vrm = _temps.FirstOrDefault(t => t.Category == TempSensorCategory.VrmOrBoard && t.CurrentTempC > 5);

            snap.GpuTempC = gpuCore?.CurrentTempC ?? 0f;
            snap.GpuHotspotC = gpuHot?.CurrentTempC ?? snap.GpuTempC;
            snap.GpuMemTempC = gpuMem?.CurrentTempC ?? snap.GpuTempC;
            snap.VrmOrBoardTempC = vrm?.CurrentTempC ?? 0f;

            var activeCpuClocks = _cpuClockSensors
                .Where(s => s.Value.HasValue && s.Value.Value > 500 && !s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Value!.Value)
                .ToList();
            snap.CpuClockMhz = activeCpuClocks.Count > 0 ? activeCpuClocks.Average() : 0f;

            var gpuClock = _gpuClockSensors.FirstOrDefault(s => s.Value.HasValue && s.Value.Value > 100);
            snap.GpuClockMhz = gpuClock?.Value ?? 0f;

            snap.CpuPowerW = _cpuPowerSensors.FirstOrDefault(s => s.Value.HasValue)?.Value ?? 0f;
            snap.GpuPowerW = _gpuPowerSensors.FirstOrDefault(s => s.Value.HasValue)?.Value ?? 0f;

            snap.CpuThermalThrottle = snap.CpuTempC >= 92f || _throttleSensors.Any(s =>
                s.Hardware.HardwareType == HardwareType.Cpu && (s.Value ?? 0f) > 0.5f);
            snap.GpuThermalThrottle = snap.GpuTempC >= 86f || snap.GpuHotspotC >= 102f || _throttleSensors.Any(s =>
                IsGpuHardware(s.Hardware.HardwareType) && (s.Value ?? 0f) > 0.5f);

            return snap;
        }
    }

    public Task SetFanSpeedAsync(string fanId, float percent, CancellationToken ct = default)
    {
        lock (_sync)
        {
            var fan = _fans.FirstOrDefault(f => f.Id == fanId);
            if (fan != null && fan.IsLocked) return Task.CompletedTask;

            if (_controlSensors.TryGetValue(fanId, out var sensor) && sensor.Control != null)
            {
                float clamped = Math.Clamp(percent, sensor.Control.MinSoftwareValue, sensor.Control.MaxSoftwareValue);
                sensor.Control.SetSoftware(clamped);
                if (fan != null) fan.CurrentPercent = clamped;
            }
        }
        return Task.CompletedTask;
    }

    public Task SetAllFanSpeedsAsync(IReadOnlyDictionary<string, float> commands, CancellationToken ct = default)
    {
        lock (_sync)
        {
            foreach (var (fanId, pct) in commands)
            {
                var fan = _fans.FirstOrDefault(f => f.Id == fanId);
                if (fan != null && fan.IsLocked) continue;

                if (_controlSensors.TryGetValue(fanId, out var sensor) && sensor.Control != null)
                {
                    float clamped = Math.Clamp(pct, sensor.Control.MinSoftwareValue, sensor.Control.MaxSoftwareValue);
                    sensor.Control.SetSoftware(clamped);
                    if (fan != null) fan.CurrentPercent = clamped;
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task RestoreDefaultsAsync()
    {
        lock (_sync)
        {
            foreach (var sensor in _controlSensors.Values)
            {
                try { sensor.Control?.SetDefault(); } catch { }
            }
        }
        return Task.CompletedTask;
    }

    public float? ReadRpmByIdentifier(string? rpmSensorId)
    {
        lock (_sync)
        {
            if (string.IsNullOrEmpty(rpmSensorId)) return null;
            if (_rpmSensors.TryGetValue(rpmSensorId, out var s)) return s.Value;
            return null;
        }
    }

    private static void CollectSensorsRecursive(IHardware hw, List<(IHardware, ISensor)> acc)
    {
        foreach (var s in hw.Sensors) acc.Add((hw, s));
        foreach (var sub in hw.SubHardware) CollectSensorsRecursive(sub, acc);
    }

    private static bool IsGpuHardware(HardwareType type) =>
        type is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;

    private static TempSensorCategory ClassifyLhmTemp(IHardware hw, ISensor sensor)
    {
        if (hw.HardwareType == HardwareType.Cpu) return TempSensorCategory.Cpu;
        if (IsGpuHardware(hw.HardwareType))
        {
            var n = sensor.Name.ToLowerInvariant();
            if (n.Contains("hot spot") || n.Contains("hotspot")) return TempSensorCategory.GpuHotspot;
            if (n.Contains("mem")) return TempSensorCategory.GpuMemory;
            return TempSensorCategory.GpuCore;
        }
        if (hw.HardwareType == HardwareType.Storage) return TempSensorCategory.Storage;
        if (hw.HardwareType is HardwareType.Motherboard or HardwareType.SuperIO) return TempSensorCategory.VrmOrBoard;
        return TempSensorCategory.Other;
    }

    private void DisposeComputer()
    {
        if (_computer != null)
        {
            try { _computer.Close(); } catch { }
            _computer = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            try
            {
                foreach (var sensor in _controlSensors.Values)
                {
                    try { sensor.Control?.SetDefault(); } catch { }
                }
            }
            catch { }
            DisposeComputer();
        }
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);
        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (var sub in hardware.SubHardware) sub.Accept(this);
        }
        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}
