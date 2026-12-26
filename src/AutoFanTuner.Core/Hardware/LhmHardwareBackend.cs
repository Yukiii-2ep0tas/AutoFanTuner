using System.Diagnostics;
using LibreHardwareMonitor.Hardware;
using AutoFanTuner.Core.FanControl;
using AutoFanTuner.Core.Logging;
using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Hardware;

/// <summary>
/// Out-of-the-box hardware sensor + direct PWM control backend built on LibreHardwareMonitorLib 0.9.6 + PawnIO.
/// Does NOT require any pre-existing FanControl userConfig.json!
/// Explicitly disables Storage/Controller/Memory/Network polling to eliminate Windows stutter and PawnIO contention.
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
    private readonly ParsedFanControlBaseConfig? _optionalFcConfig;
    private readonly AppLogger _log;
    private readonly object _sync = new();

    private TelemetrySnapshot? _cachedSnap;
    private DateTime _lastPollUtc = DateTime.MinValue;
    private readonly TimeSpan _minPollInterval = TimeSpan.FromMilliseconds(650);

    public ControlBackendMode Mode => ControlBackendMode.DirectLhm;
    public bool IsInitialized { get; private set; }

    public LhmHardwareBackend(ParsedFanControlBaseConfig? optionalFcConfig = null, AppLogger? logger = null)
    {
        _optionalFcConfig = optionalFcConfig;
        _log = logger ?? AppLogger.Shared;
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            var sw = Stopwatch.StartNew();
            DisposeComputer();

            // CRITICAL: Only enable CPU + GPU + Motherboard (matching FanControl's own safe settings!).
            // Disabling Storage/Controller/Memory/Network prevents DiskInfoToolkit/HidSharp IOCTL freezes!
            _computer = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true,
                IsMotherboardEnabled = true,
                IsControllerEnabled = false,
                IsStorageEnabled = false,
                IsMemoryEnabled = false,
                IsNetworkEnabled = false,
                IsPsuEnabled = false
            };

            _computer.Open();
            _computer.Accept(_visitor);

            DiscoverSensors();
            IsInitialized = true;
            _lastPollUtc = DateTime.MinValue;
            sw.Stop();
            _log.Info("Hardware", $"LHM 初始化完成 ({sw.ElapsedMilliseconds}ms)：发现 {_fans.Count} 组风扇通道，{_temps.Count} 个温度传感器");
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
            CollectSensorsRecursive(hw, allSensors);

        var optionalFcMap = _optionalFcConfig?.Controls.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase)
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

        // 1. Discover every writable PWM/DC control exposed directly by LHM (works with ZERO FanControl config!)
        bool discoveredGpuControl = false;
        int mbIndex = 1;
        foreach (var (hw, sensor) in allSensors)
        {
            if (sensor.SensorType != SensorType.Control || sensor.Control == null) continue;
            var id = sensor.Identifier.ToString();
            _controlSensors[id] = sensor;

            optionalFcMap.TryGetValue(id, out var fcMeta);
            bool isGpu = IsGpuHardware(hw.HardwareType);
            if (isGpu) discoveredGpuControl = true;

            // Match paired RPM sensor automatically (no userConfig.json required)
            string? pairedRpmId = fcMeta?.PairedRpmSensorId;
            if (string.IsNullOrEmpty(pairedRpmId) || !_rpmSensors.ContainsKey(pairedRpmId))
            {
                var guessed = id.Replace("/control/", "/fan/");
                if (_rpmSensors.ContainsKey(guessed))
                    pairedRpmId = guessed;
            }

            float currentRpm = (pairedRpmId != null && _rpmSensors.TryGetValue(pairedRpmId, out var rpmS))
                ? (rpmS.Value ?? 0f)
                : 0f;

            // Skip completely dead/empty motherboard headers when no FanControl config explicitly enabled them
            bool looksConnected = isGpu || currentRpm > 50 || (fcMeta != null && !fcMeta.IsHidden && fcMeta.IsAvailable);

            // Map to FanControl ID (uses LHM ID natively out-of-the-box; inherits ADLX/NVAPI ID if present)
            string fcId = fcMeta?.FanControlId ?? id;
            if (isGpu && fcMeta == null && _optionalFcConfig != null)
            {
                var fcGpu = _optionalFcConfig.Controls.FirstOrDefault(c => c.Role == FanRole.GpuFan && !c.IsHidden);
                if (fcGpu != null) fcId = fcGpu.FanControlId;
            }

            string displayName = !string.IsNullOrWhiteSpace(fcMeta?.Name)
                ? fcMeta!.Name
                : (isGpu ? $"{hw.Name} 风扇" : $"风扇通道 #{mbIndex} ({hw.Name})");
            if (!isGpu) mbIndex++;

            _fans.Add(new FanControlChannel
            {
                Id = id,
                FanControlId = fcId,
                PairedRpmSensorId = pairedRpmId,
                FanControlPairedRpmId = fcMeta?.FanControlPairedRpmId ?? pairedRpmId,
                Name = displayName,
                HardwareName = hw.Name,
                Role = isGpu ? FanRole.GpuFan : FanRole.CaseOrRadiator,
                IsHidden = !looksConnected,
                IsAvailable = looksConnected,
                IsReadOnlyObservation = false,
                ForceApply = fcMeta?.ForceApply ?? isGpu,
                CurrentPercent = sensor.Value ?? 0f,
                CurrentRpm = currentRpm,
                ExistingCurveName = fcMeta?.ExistingCurveName,
                ExistingCalibration = fcMeta?.ExistingCalibration ?? new List<double[]>()
            });
        }

        // 2. If GPU has an RPM fan sensor in LHM (e.g. AMD RX 9070 XT via ADLX) but LHM didn't expose a writable IControl,
        // still expose it as an observable GPU channel so we monitor its temp/clock/RPM and export its optimized FanControl curve!
        if (!discoveredGpuControl)
        {
            var gpuFanRpm = allSensors.FirstOrDefault(x => IsGpuHardware(x.Hw.HardwareType) && x.Sensor.SensorType == SensorType.Fan);
            var fcGpuCtrl = _optionalFcConfig?.Controls.FirstOrDefault(c => c.Role == FanRole.GpuFan && !c.IsHidden);
            if (gpuFanRpm.Sensor != null || fcGpuCtrl != null)
            {
                var gpuHwName = gpuFanRpm.Hw?.Name ?? fcGpuCtrl?.HardwareName ?? "GPU";
                var rpmId = gpuFanRpm.Sensor?.Identifier.ToString();
                var fcId = fcGpuCtrl?.FanControlId ?? (rpmId?.Replace("/fan/", "/control/") ?? "GPU/control/0");
                _fans.Add(new FanControlChannel
                {
                    Id = fcId,
                    FanControlId = fcId,
                    PairedRpmSensorId = rpmId,
                    FanControlPairedRpmId = fcGpuCtrl?.FanControlPairedRpmId ?? rpmId,
                    Name = fcGpuCtrl?.Name ?? $"{gpuHwName} 风扇",
                    HardwareName = gpuHwName,
                    Role = FanRole.GpuFan,
                    IsHidden = false,
                    IsAvailable = true,
                    IsReadOnlyObservation = true,
                    ForceApply = true,
                    CurrentPercent = 30f,
                    CurrentRpm = gpuFanRpm.Sensor?.Value ?? 0f,
                    ExistingCurveName = fcGpuCtrl?.ExistingCurveName,
                    ExistingCalibration = fcGpuCtrl?.ExistingCalibration ?? new List<double[]>()
                });
                _log.Info("Hardware", $"GPU 通道 [{gpuHwName}] 以只读观测模式接入（测算中实时追踪温度/频率/RPM，导出时直接写入 FanControl 曲线）");
            }
        }

        PumpDetector.ApplyDetection(_fans, _optionalFcConfig?.FlatCurvePercents);

        foreach (var f in _fans.Where(x => !x.IsHidden))
        {
            _log.Info("Hardware", $"通道就绪: [{f.Name}] Id={f.Id} Role={f.Role} RPM={f.CurrentRpm:F0} Locked={f.IsLocked} ReadOnly={f.IsReadOnlyObservation}");
        }
    }

    private string MapToFanControlTempId(string lhmId, TempSensorCategory category)
    {
        if (_optionalFcConfig == null) return lhmId;
        if (_optionalFcConfig.TempSensors.Any(t => t.FanControlId.Equals(lhmId, StringComparison.OrdinalIgnoreCase)))
            return lhmId;

        if (category is TempSensorCategory.GpuCore or TempSensorCategory.GpuHotspot or TempSensorCategory.GpuMemory)
        {
            var match = _optionalFcConfig.TempSensors.FirstOrDefault(t => t.Category == category);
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

            // Strict poll throttle so no caller can ever hammer PawnIO/SuperIO faster than ~1.5 Hz
            var now = DateTime.UtcNow;
            if (_cachedSnap != null && (now - _lastPollUtc) < _minPollInterval)
            {
                return _cachedSnap;
            }

            var sw = Stopwatch.StartNew();
            _computer.Accept(_visitor);
            sw.Stop();
            _lastPollUtc = now;

            if (sw.ElapsedMilliseconds > 350)
            {
                _log.Warn("Hardware", $"硬件轮询耗时偏长: {sw.ElapsedMilliseconds}ms");
            }

            var snap = new TelemetrySnapshot { TimestampUtc = now };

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

            _cachedSnap = snap;
            return snap;
        }
    }

    public Task SetFanSpeedAsync(string fanId, float percent, CancellationToken ct = default)
    {
        return SetAllFanSpeedsAsync(new Dictionary<string, float> { [fanId] = percent }, ct);
    }

    public Task SetAllFanSpeedsAsync(IReadOnlyDictionary<string, float> commands, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            lock (_sync)
            {
                foreach (var (fanId, pct) in commands)
                {
                    var fan = _fans.FirstOrDefault(f => f.Id.Equals(fanId, StringComparison.OrdinalIgnoreCase));
                    if (fan != null && (fan.IsLocked || fan.IsReadOnlyObservation)) continue;

                    if (_controlSensors.TryGetValue(fanId, out var sensor) && sensor.Control != null)
                    {
                        try
                        {
                            float clamped = Math.Clamp(pct, sensor.Control.MinSoftwareValue, sensor.Control.MaxSoftwareValue);
                            sensor.Control.SetSoftware(clamped);
                            if (fan != null) fan.CurrentPercent = clamped;
                        }
                        catch (Exception ex)
                        {
                            _log.Warn("PWM", $"设置通道 [{fan?.Name ?? fanId}] 到 {pct:F0}% 失败: {ex.Message}");
                        }
                    }
                }
            }
            sw.Stop();
            var summary = string.Join(", ", commands.Select(kv => $"{kv.Key.Split('/').Last()}={kv.Value:F0}%"));
            _log.Info("PWM", $"下发转速 [{summary}] ({sw.ElapsedMilliseconds}ms)");
        }, ct);
    }

    public Task RestoreDefaultsAsync()
    {
        return Task.Run(() =>
        {
            lock (_sync)
            {
                int restored = 0;
                foreach (var sensor in _controlSensors.Values)
                {
                    try
                    {
                        sensor.Control?.SetDefault();
                        restored++;
                    }
                    catch { }
                }
                _log.Info("PWM", $"已将 {restored} 个风扇控制通道归还默认控制");
            }
        });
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
