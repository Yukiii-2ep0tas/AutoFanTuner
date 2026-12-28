using System.Diagnostics;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;
using AutoFanTuner.Core.FanControl;
using AutoFanTuner.Core.Logging;
using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Hardware;

/// <summary>
/// Out-of-the-box hardware sensor + direct PWM control backend built on:
///   1) LibreHardwareMonitorLib 0.9.6 + PawnIO (CPU, Motherboard SuperIO PWM/RPM/Temps, NVIDIA NVAPI GPU)
///   2) Native AMD ADLX (C:\Windows\System32\amdadlx64.dll) for true RDNA3/RDNA4 (RX 9070 XT) fan control &amp; board power/hotspot/RPM!
/// Also normalizes SuperIO paths (/lpc/chip/0/control/N &lt;-&gt; /lpc/chip/control/N) so FanControl v262 export &amp; pump matching work seamlessly.
/// </summary>
public sealed class LhmHardwareBackend : IHardwareBackend
{
    private Computer? _computer;
    private AmdAdlxController? _adlx;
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
    private readonly TimeSpan _minPollInterval = TimeSpan.FromMilliseconds(550);

    public ControlBackendMode Mode => ControlBackendMode.DirectLhm;
    public bool IsInitialized { get; private set; }
    public bool IsAdlxActive => _adlx?.IsAvailable == true;

    public LhmHardwareBackend(ParsedFanControlBaseConfig? optionalFcConfig = null, AppLogger? logger = null)
    {
        _optionalFcConfig = optionalFcConfig;
        _log = logger ?? AppLogger.Shared;
    }

    /// <summary>
    /// Normalizes LHM 0.9.6 SuperIO paths (/lpc/it8689e/0/control/4) to match FanControl v262 (/lpc/it8689e/control/4).
    /// </summary>
    public static string NormalizeLpcIdentifier(string id)
    {
        if (string.IsNullOrEmpty(id)) return id;
        return Regex.Replace(id, @"^(/lpc/[^/]+)/0/(control|fan|temperature)/", "$1/$2/", RegexOptions.IgnoreCase);
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        lock (_sync)
        {
            var sw = Stopwatch.StartNew();
            DisposeHardware();

            // Try initializing native AMD ADLX first (gracefully skipped on non-AMD machines)
            _adlx = new AmdAdlxController(_log);
            if (!_adlx.TryInitialize())
            {
                _adlx.Dispose();
                _adlx = null;
            }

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
            _log.Info("Hardware", $"硬件初始化完成 ({sw.ElapsedMilliseconds}ms)：发现 {_fans.Count(f => !f.IsHidden)} 组活跃风扇，{_temps.Count} 个有效温度传感器，ADLX={IsAdlxActive}");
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

        // Index optional FanControl config using BOTH raw and normalized SuperIO identifiers!
        var optionalFcMap = new Dictionary<string, FanControlChannel>(StringComparer.OrdinalIgnoreCase);
        if (_optionalFcConfig != null)
        {
            foreach (var c in _optionalFcConfig.Controls)
            {
                optionalFcMap[c.Id] = c;
                optionalFcMap[NormalizeLpcIdentifier(c.Id)] = c;
            }
        }

        foreach (var (hw, sensor) in allSensors)
        {
            var id = sensor.Identifier.ToString();
            switch (sensor.SensorType)
            {
                case SensorType.Fan:
                    _rpmSensors[id] = sensor;
                    break;

                case SensorType.Temperature:
                    float tv = sensor.Value ?? 0f;
                    // Filter out obvious disconnected/bogus motherboard ADC pins (< 5°C or > 125°C)
                    if (hw.HardwareType is HardwareType.SuperIO or HardwareType.Motherboard && (tv < 5f || tv > 125f))
                        break;

                    _tempSensors[id] = sensor;
                    var cat = ClassifyLhmTemp(hw, sensor);
                    _temps.Add(new TempSensorInfo
                    {
                        Id = id,
                        FanControlId = MapToFanControlTempId(id, cat),
                        Name = sensor.Name,
                        HardwareName = hw.Name,
                        Category = cat,
                        CurrentTempC = tv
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
                         sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase) ||
                         sensor.Name.Contains("PPT", StringComparison.OrdinalIgnoreCase)))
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

        // 1. Add native ADLX AMD GPU channel FIRST (real working manual fan control on RX 9070 XT!)
        if (_adlx != null && _adlx.IsAvailable)
        {
            var m = _adlx.ReadMetrics();
            optionalFcMap.TryGetValue(_adlx.FanControlControlId, out var fcGpuMeta);
            _fans.Add(new FanControlChannel
            {
                Id = _adlx.FanControlControlId,
                FanControlId = _adlx.FanControlControlId,
                PairedRpmSensorId = _adlx.FanControlFanId,
                FanControlPairedRpmId = _adlx.FanControlFanId,
                Name = fcGpuMeta?.Name ?? $"{_adlx.GpuName} 风扇 (ADLX)",
                HardwareName = $"AMD ADLX ({_adlx.GpuName})",
                Role = FanRole.GpuFan,
                IsHidden = false,
                IsAvailable = true,
                IsReadOnlyObservation = false,
                ForceApply = true,
                CurrentPercent = 0f,
                CurrentRpm = m?.FanRpm ?? 0f,
                ExistingCurveName = fcGpuMeta?.ExistingCurveName,
                ExistingCalibration = fcGpuMeta?.ExistingCalibration ?? new List<double[]>()
            });
        }

        // 2. Discover LHM controls (motherboard SuperIO + NVIDIA/Intel GPUs; skip broken legacy ADL AMD GPU control when ADLX is active)
        int mbIndex = 1;
        foreach (var (hw, sensor) in allSensors)
        {
            if (sensor.SensorType != SensorType.Control || sensor.Control == null) continue;
            bool isAmdGpu = hw.HardwareType == HardwareType.GpuAmd;
            if (isAmdGpu && _adlx != null && _adlx.IsAvailable) continue; // Replaced by real ADLX control!

            var id = sensor.Identifier.ToString();
            var normId = NormalizeLpcIdentifier(id);
            _controlSensors[id] = sensor;

            if (!optionalFcMap.TryGetValue(id, out var fcMeta))
                optionalFcMap.TryGetValue(normId, out fcMeta);

            bool isGpu = IsGpuHardware(hw.HardwareType);

            string? pairedRpmId = null;
            var guessedRpmId = id.Replace("/control/", "/fan/");
            if (_rpmSensors.ContainsKey(guessedRpmId))
                pairedRpmId = guessedRpmId;
            else if (fcMeta?.PairedRpmSensorId != null)
            {
                // Find LHM rpm sensor matching FanControl's normalized paired ID
                var targetNorm = NormalizeLpcIdentifier(fcMeta.PairedRpmSensorId);
                pairedRpmId = _rpmSensors.Keys.FirstOrDefault(k => NormalizeLpcIdentifier(k).Equals(targetNorm, StringComparison.OrdinalIgnoreCase));
            }

            float currentRpm = (pairedRpmId != null && _rpmSensors.TryGetValue(pairedRpmId, out var rpmS))
                ? (rpmS.Value ?? 0f)
                : 0f;

            bool looksConnected = isGpu || currentRpm > 50 || (fcMeta != null && !fcMeta.IsHidden && fcMeta.IsAvailable);

            // Export FanControl ID uses normalized SuperIO format (/lpc/it8689e/control/0) to match FanControl v262!
            string fcId = fcMeta?.FanControlId ?? normId;

            string displayName = !string.IsNullOrWhiteSpace(fcMeta?.Name)
                ? fcMeta!.Name
                : (isGpu ? $"{hw.Name} 风扇" : $"主板风扇 #{mbIndex} ({hw.Name})");
            if (!isGpu) mbIndex++;

            _fans.Add(new FanControlChannel
            {
                Id = id,
                FanControlId = fcId,
                PairedRpmSensorId = pairedRpmId,
                FanControlPairedRpmId = fcMeta?.FanControlPairedRpmId ?? (pairedRpmId != null ? NormalizeLpcIdentifier(pairedRpmId) : null),
                Name = displayName,
                HardwareName = hw.Name,
                Role = isGpu ? FanRole.GpuFan : FanRole.CaseOrRadiator,
                IsHidden = !looksConnected,
                IsAvailable = looksConnected,
                IsReadOnlyObservation = isAmdGpu, // Legacy ADL on AMD without ADLX is read-only
                ForceApply = fcMeta?.ForceApply ?? isGpu,
                CurrentPercent = sensor.Value ?? 0f,
                CurrentRpm = currentRpm,
                ExistingCurveName = fcMeta?.ExistingCurveName,
                ExistingCalibration = fcMeta?.ExistingCalibration ?? new List<double[]>()
            });
        }

        // 2B. Out-of-box Zero-RPM Fan Wake-Probe: when no FanControl config exists, briefly pulse 0-RPM motherboard headers
        // to 55% for 1.8s so real Zero-RPM case fans stopped by BIOS (e.g. Back Fan #6) are discovered while empty headers stay hidden!
        if (FanControlDiscovery.IsAdministrator())
        {
            var zeroRpmCandidates = _fans
                .Where(f => f.IsHidden && f.Role != FanRole.GpuFan && !string.IsNullOrEmpty(f.PairedRpmSensorId) && _controlSensors.ContainsKey(f.Id))
                .ToList();

            if (zeroRpmCandidates.Count > 0)
            {
                _log.Info("Hardware", $"正在对 {zeroRpmCandidates.Count} 个当前 0 RPM 主板接口执行 1.8s 零转速停转唤醒探测...");
                var probedSensors = new List<ISensor>();
                try
                {
                    foreach (var cand in zeroRpmCandidates)
                    {
                        if (_controlSensors.TryGetValue(cand.Id, out var ctrlSensor) && ctrlSensor.Control != null)
                        {
                            try { ctrlSensor.Control.SetSoftware(55f); probedSensors.Add(ctrlSensor); } catch { }
                        }
                    }

                    if (probedSensors.Count > 0)
                    {
                        Thread.Sleep(1800);
                        lock (_sync)
                        {
                            foreach (var hw in _computer.Hardware.Where(h => h.HardwareType == HardwareType.Motherboard))
                            {
                                try { hw.Update(); foreach (var sub in hw.SubHardware) sub.Update(); } catch { }
                            }
                        }

                        foreach (var cand in zeroRpmCandidates)
                        {
                            if (cand.PairedRpmSensorId != null && _rpmSensors.TryGetValue(cand.PairedRpmSensorId, out var rpmS))
                            {
                                float wokenRpm = rpmS.Value ?? 0f;
                                if (wokenRpm > 100f)
                                {
                                    cand.IsHidden = false;
                                    cand.IsAvailable = true;
                                    cand.CurrentRpm = wokenRpm;
                                    _log.Info("Hardware", $"唤醒探测发现零转速风扇: [{cand.Name}] ({wokenRpm:F0} RPM)");
                                }
                            }
                        }
                    }
                }
                finally
                {
                    foreach (var s in probedSensors)
                    {
                        try { s.Control?.SetDefault(); } catch { }
                    }
                }
            }
        }

        PumpDetector.ApplyDetection(_fans, _optionalFcConfig?.FlatCurvePercents);

        foreach (var f in _fans)
        {
            if (f.Role == FanRole.GpuFan) f.Placement = FanPlacement.Gpu;
            else if (f.Role == FanRole.Pump) f.Placement = FanPlacement.Pump;
        }

        foreach (var f in _fans.Where(x => !x.IsHidden))
        {
            _log.Info("Hardware", $"通道就绪: [{f.Name}] Id={f.Id} -> FCId={f.FanControlId} Role={f.Role} Placement={f.Placement} RPM={f.CurrentRpm:F0} Locked={f.IsLocked}");
        }
    }

    private string MapToFanControlTempId(string lhmId, TempSensorCategory category)
    {
        if (category == TempSensorCategory.GpuCore && _adlx != null && _adlx.IsAvailable)
            return _adlx.FanControlTempGpuId;
        if (category == TempSensorCategory.GpuHotspot && _adlx != null && _adlx.IsAvailable)
            return _adlx.FanControlTempHotspotId;

        var norm = NormalizeLpcIdentifier(lhmId);
        if (_optionalFcConfig == null) return norm;
        if (_optionalFcConfig.TempSensors.Any(t => t.FanControlId.Equals(norm, StringComparison.OrdinalIgnoreCase)))
            return norm;

        if (category is TempSensorCategory.GpuCore or TempSensorCategory.GpuHotspot or TempSensorCategory.GpuMemory)
        {
            var match = _optionalFcConfig.TempSensors.FirstOrDefault(t => t.Category == category);
            if (match != null) return match.FanControlId;
        }
        return norm;
    }

    public IReadOnlyList<FanControlChannel> GetFans() => _fans;
    public IReadOnlyList<TempSensorInfo> GetTempSensors() => _temps;

    public TelemetrySnapshot SampleTelemetry()
    {
        lock (_sync)
        {
            if (_computer == null) return new TelemetrySnapshot();

            var now = DateTime.UtcNow;
            if (_cachedSnap != null && (now - _lastPollUtc) < _minPollInterval)
                return _cachedSnap;

            var sw = Stopwatch.StartNew();
            _computer.Accept(_visitor);
            var adlxMetrics = _adlx?.ReadMetrics();
            sw.Stop();
            _lastPollUtc = now;

            if (sw.ElapsedMilliseconds > 350)
                _log.Warn("Hardware", $"硬件轮询耗时偏长: {sw.ElapsedMilliseconds}ms");

            var snap = new TelemetrySnapshot { TimestampUtc = now };

            foreach (var f in _fans)
            {
                if (_adlx != null && f.Id.Equals(_adlx.FanControlControlId, StringComparison.OrdinalIgnoreCase))
                {
                    if (adlxMetrics != null)
                    {
                        f.CurrentRpm = adlxMetrics.FanRpm;
                        snap.FanRpms[f.Id] = f.CurrentRpm;
                    }
                    snap.FanCommands[f.Id] = f.CurrentPercent;
                    continue;
                }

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

            // CPU primary steady temperature (CCDs Average / Package) & peak safety temperature (Tctl/Tdie / CCDs Max)
            var cpuTemps = _temps.Where(t => t.Category == TempSensorCategory.Cpu && t.CurrentTempC > 5).ToList();
            var primaryCpu = cpuTemps.FirstOrDefault(t => t.Name.Contains("CCDs Average", StringComparison.OrdinalIgnoreCase))
                          ?? cpuTemps.FirstOrDefault(t => t.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                          ?? cpuTemps.FirstOrDefault(t => t.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase))
                          ?? cpuTemps.FirstOrDefault();
            var maxCpu = cpuTemps.MaxBy(t => t.CurrentTempC);
            snap.CpuTempC = primaryCpu?.CurrentTempC ?? 0f;

            var gpuCore = _temps.FirstOrDefault(t => t.Category == TempSensorCategory.GpuCore && t.CurrentTempC > 5);
            var gpuHot = _temps.FirstOrDefault(t => t.Category == TempSensorCategory.GpuHotspot && t.CurrentTempC > 5);
            var gpuMem = _temps.FirstOrDefault(t => t.Category == TempSensorCategory.GpuMemory && t.CurrentTempC > 5);

            snap.GpuTempC = adlxMetrics != null && adlxMetrics.GpuTempC > 5 ? (float)adlxMetrics.GpuTempC : (gpuCore?.CurrentTempC ?? 0f);
            snap.GpuHotspotC = adlxMetrics != null && adlxMetrics.GpuHotspotC > 5 ? (float)adlxMetrics.GpuHotspotC : (gpuHot?.CurrentTempC ?? snap.GpuTempC);
            snap.GpuMemTempC = gpuMem?.CurrentTempC ?? snap.GpuTempC;

            // Aggregate valid motherboard temps (take highest valid board temp as VRM/Board summary while all individual points are in snap.Temperatures)
            var validBoardTemps = _temps.Where(t => t.Category == TempSensorCategory.VrmOrBoard && t.CurrentTempC >= 10 && t.CurrentTempC <= 120).ToList();
            snap.VrmOrBoardTempC = validBoardTemps.Count > 0 ? validBoardTemps.Max(t => t.CurrentTempC) : 0f;

            var activeCpuClocks = _cpuClockSensors
                .Where(s => s.Value.HasValue && s.Value.Value > 500 && !s.Name.Contains("Bus", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Value!.Value)
                .ToList();
            snap.CpuClockMhz = activeCpuClocks.Count > 0 ? activeCpuClocks.Average() : 0f;

            snap.GpuClockMhz = adlxMetrics != null && adlxMetrics.GpuClockMhz > 0
                ? adlxMetrics.GpuClockMhz
                : (_gpuClockSensors.FirstOrDefault(s => s.Value.HasValue && s.Value.Value > 100)?.Value ?? 0f);

            snap.CpuPowerW = _cpuPowerSensors.Where(s => s.Value.HasValue && s.Value.Value > 0).Select(s => s.Value!.Value).DefaultIfEmpty(0f).Max();
            snap.GpuPowerW = adlxMetrics != null && adlxMetrics.TotalBoardPowerW > 0
                ? (float)adlxMetrics.TotalBoardPowerW
                : (adlxMetrics != null && adlxMetrics.GpuPowerW > 0
                    ? (float)adlxMetrics.GpuPowerW
                    : _gpuPowerSensors.Where(s => s.Value.HasValue && s.Value.Value > 0).Select(s => s.Value!.Value).DefaultIfEmpty(0f).Max());

            snap.CpuThermalThrottle = (maxCpu?.CurrentTempC ?? snap.CpuTempC) >= 94f || _throttleSensors.Any(s =>
                s.Hardware.HardwareType == HardwareType.Cpu && (s.Value ?? 0f) > 0.5f);
            snap.GpuThermalThrottle = snap.GpuTempC >= 86f || snap.GpuHotspotC >= 102f || _throttleSensors.Any(s =>
                IsGpuHardware(s.Hardware.HardwareType) && (s.Value ?? 0f) > 0.5f);

            _cachedSnap = snap;
            return snap;
        }
    }

    public Task SetFanSpeedAsync(string fanId, float percent, CancellationToken ct = default)
        => SetAllFanSpeedsAsync(new Dictionary<string, float> { [fanId] = percent }, ct);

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
                    if (fan != null && fan.IsReadOnlyObservation) continue;
                    // Locked channels (e.g. Water Pump) can never be slowed down, only pinned to >=95% during thermal load!
                    if (fan != null && fan.IsLocked && !(fan.Role == FanRole.Pump && pct >= 95f)) continue;

                    // Route AMD ADLX GPU fan directly to native amdadlx64.dll!
                    if (_adlx != null && _adlx.IsAvailable &&
                        fanId.Equals(_adlx.FanControlControlId, StringComparison.OrdinalIgnoreCase))
                    {
                        bool ok = _adlx.SetManualFanSpeedPercent(pct);
                        if (ok && fan != null) fan.CurrentPercent = Math.Clamp(pct, 0f, 100f);
                        continue;
                    }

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
                // Invalidate cache so immediate RPM check reads fresh hardware state
                _lastPollUtc = DateTime.MinValue;
            }
            sw.Stop();
            var summary = string.Join(", ", commands.Select(kv =>
            {
                var shortName = _fans.FirstOrDefault(f => f.Id.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))?.Name ?? kv.Key;
                return $"{shortName}={kv.Value:F0}%";
            }));
            _log.Info("PWM", $"下发转速 [{summary}] ({sw.ElapsedMilliseconds}ms)");
        }, ct);
    }

    public Task RestoreDefaultsAsync()
    {
        return Task.Run(() =>
        {
            lock (_sync)
            {
                _adlx?.RestoreDefault();
                int restored = 0;
                foreach (var sensor in _controlSensors.Values)
                {
                    try { sensor.Control?.SetDefault(); restored++; } catch { }
                }
                _log.Info("PWM", $"已归还默认控制 (主板/LHM={restored}, ADLX={_adlx != null})");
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

    private void DisposeHardware()
    {
        if (_adlx != null)
        {
            try { _adlx.Dispose(); } catch { }
            _adlx = null;
        }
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
                _adlx?.RestoreDefault();
                foreach (var sensor in _controlSensors.Values)
                {
                    try { sensor.Control?.SetDefault(); } catch { }
                }
            }
            catch { }
            DisposeHardware();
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
