using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Hardware;

/// <summary>
/// High-fidelity physics simulator (AIO radiator + locked pump + rear exhaust + AMD RX 9070 XT GPU)
/// with realistic 1st-order thermal RC dynamics, incoherent acoustic power summation, narrowband
/// resonance spikes, and Boost clock thermal throttling. Enables instant dry-run and unit tests.
/// </summary>
public sealed class SimulatedHardwareBackend : IHardwareBackend
{
    private readonly double _timeScale;
    private readonly List<FanControlChannel> _fans = new();
    private readonly List<TempSensorInfo> _temps = new();
    private readonly Dictionary<string, float> _cmd = new();
    private readonly Dictionary<string, float> _rpm = new();
    private readonly Random _rng = new(42);

    private float _cpuLoad;
    private float _gpuLoad;
    private double _cpuTemp = 40.0;
    private double _waterTemp = 30.0;
    private double _gpuTemp = 35.0;
    private double _gpuHotspot = 41.0;
    private double _vrmTemp = 38.0;
    private DateTime _lastTick = DateTime.UtcNow;

    public ControlBackendMode Mode => ControlBackendMode.Simulated;
    public bool IsInitialized { get; private set; }

    /// <param name="timeScale">1.0 for real-time interactive demo; >1.0 for fast automated tests.</param>
    public SimulatedHardwareBackend(double timeScale = 1.0)
    {
        _timeScale = Math.Max(0.1, timeScale);
    }

    public Task InitializeAsync(CancellationToken ct = default)
    {
        _fans.Clear();
        _temps.Clear();

        _fans.AddRange(new[]
        {
            new FanControlChannel
            {
                Id = "/lpc/it8689e/control/0",
                FanControlId = "/lpc/it8689e/control/0",
                PairedRpmSensorId = "/lpc/it8689e/fan/0",
                Name = "Water Cooling (冷排风扇)",
                HardwareName = "Simulated IT8689E",
                Role = FanRole.CaseOrRadiator,
                IsAvailable = true,
                CurrentPercent = 30,
                CurrentRpm = 960
            },
            new FanControlChannel
            {
                Id = "/lpc/it8689e/control/4",
                FanControlId = "/lpc/it8689e/control/4",
                PairedRpmSensorId = "/lpc/it8689e/fan/4",
                Name = "Water Pump (水泵)",
                HardwareName = "Simulated IT8689E",
                Role = FanRole.Pump,
                IsLocked = true,
                LockReason = "疑似水泵 (名称匹配水泵关键词)，已自动锁定保护",
                IsAvailable = true,
                ExistingCurveName = "100% Power",
                CurrentPercent = 100,
                CurrentRpm = 1940
            },
            new FanControlChannel
            {
                Id = "/lpc/it8689e/control/5",
                FanControlId = "/lpc/it8689e/control/5",
                PairedRpmSensorId = "/lpc/it8689e/fan/5",
                Name = "Back Fan (机箱后排风)",
                HardwareName = "Simulated IT8689E",
                Role = FanRole.CaseOrRadiator,
                IsAvailable = true,
                ForceApply = true,
                CurrentPercent = 40,
                CurrentRpm = 1270
            },
            new FanControlChannel
            {
                Id = "ADLX/AMD Radeon RX 9070 XT/768/control",
                FanControlId = "ADLX/AMD Radeon RX 9070 XT/768/control",
                PairedRpmSensorId = "ADLX/AMD Radeon RX 9070 XT/768/fan",
                Name = "AMD Radeon RX 9070 XT",
                HardwareName = "Simulated AMD ADLX",
                Role = FanRole.GpuFan,
                IsAvailable = true,
                ForceApply = true,
                RequiresCoDrive = true,
                CurrentPercent = 30,
                CurrentRpm = 1400
            }
        });

        foreach (var f in _fans)
        {
            _cmd[f.Id] = f.CurrentPercent;
            _rpm[f.Id] = f.CurrentRpm;
        }

        _temps.AddRange(new[]
        {
            new TempSensorInfo { Id = "/amdcpu/0/temperature/10", FanControlId = "/amdcpu/0/temperature/10", Name = "CCDs Average (Tdie)", Category = TempSensorCategory.Cpu, CurrentTempC = 40 },
            new TempSensorInfo { Id = "ADLX/AMD Radeon RX 9070 XT/768/temp/GPU", FanControlId = "ADLX/AMD Radeon RX 9070 XT/768/temp/GPU", Name = "GPU Core", Category = TempSensorCategory.GpuCore, CurrentTempC = 35 },
            new TempSensorInfo { Id = "ADLX/AMD Radeon RX 9070 XT/768/temp/Hotspot", FanControlId = "ADLX/AMD Radeon RX 9070 XT/768/temp/Hotspot", Name = "GPU Hotspot", Category = TempSensorCategory.GpuHotspot, CurrentTempC = 41 },
            new TempSensorInfo { Id = "/lpc/it8689e/temperature/1", FanControlId = "/lpc/it8689e/temperature/1", Name = "VRM / Motherboard", Category = TempSensorCategory.VrmOrBoard, CurrentTempC = 38 }
        });

        _lastTick = DateTime.UtcNow;
        IsInitialized = true;
        return Task.CompletedTask;
    }

    public IReadOnlyList<FanControlChannel> GetFans() => _fans;
    public IReadOnlyList<TempSensorInfo> GetTempSensors() => _temps;

    public void NotifySyntheticLoad(float cpuLoadRatio, float gpuLoadRatio)
    {
        _cpuLoad = Math.Clamp(cpuLoadRatio, 0f, 1f);
        _gpuLoad = Math.Clamp(gpuLoadRatio, 0f, 1f);
    }

    public Task SetFanSpeedAsync(string fanId, float percent, CancellationToken ct = default)
    {
        var fan = _fans.FirstOrDefault(f => f.Id == fanId);
        if (fan != null && !fan.IsLocked)
        {
            _cmd[fanId] = Math.Clamp(percent, 0f, 100f);
            fan.CurrentPercent = _cmd[fanId];
        }
        return Task.CompletedTask;
    }

    public Task SetAllFanSpeedsAsync(IReadOnlyDictionary<string, float> commands, CancellationToken ct = default)
    {
        foreach (var (id, pct) in commands)
        {
            var fan = _fans.FirstOrDefault(f => f.Id == id);
            if (fan != null && !fan.IsLocked)
            {
                _cmd[id] = Math.Clamp(pct, 0f, 100f);
                fan.CurrentPercent = _cmd[id];
            }
        }
        return Task.CompletedTask;
    }

    public Task RestoreDefaultsAsync()
    {
        _cpuLoad = 0;
        _gpuLoad = 0;
        _cmd["/lpc/it8689e/control/0"] = 35;
        _cmd["/lpc/it8689e/control/5"] = 40;
        _cmd["ADLX/AMD Radeon RX 9070 XT/768/control"] = 30;
        return Task.CompletedTask;
    }

    public TelemetrySnapshot SampleTelemetry()
    {
        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastTick).TotalSeconds, 0.05, 2.0) * _timeScale;
        _lastTick = now;

        float radPct = _cmd["/lpc/it8689e/control/0"];
        float pumpPct = _cmd["/lpc/it8689e/control/4"];
        float backPct = _cmd["/lpc/it8689e/control/5"];
        float gpuPct = _cmd["ADLX/AMD Radeon RX 9070 XT/768/control"];

        // Realistic RPM mapping including dead zones (Back Fan starts ~32%, GPU jumps 0->1126 at 10% and scales above 25%)
        float radRpm = radPct < 8 ? 0 : 400 + radPct * 19.0f;
        float pumpRpm = 400 + pumpPct * 15.4f;
        float backRpm = backPct < 28 ? 0 : 450 + backPct * 19.5f;
        float gpuRpm = gpuPct < 8 ? 0 : (gpuPct < 25 ? 1126 : 620 + gpuPct * 25.8f);

        _rpm["/lpc/it8689e/control/0"] = radRpm;
        _rpm["/lpc/it8689e/control/4"] = pumpRpm;
        _rpm["/lpc/it8689e/control/5"] = backRpm;
        _rpm["ADLX/AMD Radeon RX 9070 XT/768/control"] = gpuRpm;

        foreach (var f in _fans) f.CurrentRpm = _rpm[f.Id];

        // Thermal equilibrium targets (MIMO coupled system!)
        double ambient = 25.0;
        double cpuPower = 28.0 + _cpuLoad * 145.0; // up to 173W
        double gpuPower = 18.0 + _gpuLoad * 285.0; // up to 303W

        // Radiator + Back fan cool water/CPU; GPU exhaust mildly warms case air
        double radEff = 0.45 + 0.55 * (radRpm / 2300.0);
        double caseEff = 0.55 + 0.45 * (backRpm / 2400.0);
        double gpuEff = 0.35 + 0.65 * (gpuRpm / 3200.0);

        double targetWater = ambient + 3.5 + (cpuPower / (13.0 * radEff + 2.2 * caseEff)) + _gpuLoad * (4.5 / caseEff);
        double targetCpu = targetWater + 9.0 + _cpuLoad * (33.5 - 3.5 * (radRpm / 2300.0) - 1.5 * (backRpm / 2400.0));
        double targetGpu = ambient + 7.5 + (gpuPower / (6.8 * gpuEff + 1.8 * caseEff)) + _cpuLoad * 1.4;
        double targetHotspot = targetGpu + 5.0 + _gpuLoad * 14.0;
        double targetVrm = ambient + 10.0 + _cpuLoad * (22.0 / caseEff) + _gpuLoad * (8.0 / caseEff);

        // Two-time-constant AIO response for CPU, faster response for GPU
        _waterTemp += (targetWater - _waterTemp) * (1.0 - Math.Exp(-dt / 22.0));
        _cpuTemp += (targetCpu - _cpuTemp) * (1.0 - Math.Exp(-dt / 7.5));
        _gpuTemp += (targetGpu - _gpuTemp) * (1.0 - Math.Exp(-dt / 9.0));
        _gpuHotspot += (targetHotspot - _gpuHotspot) * (1.0 - Math.Exp(-dt / 7.0));
        _vrmTemp += (targetVrm - _vrmTemp) * (1.0 - Math.Exp(-dt / 14.0));

        // Realistic boost frequency & thermal throttling curve
        double cpuClock = _cpuLoad < 0.05 ? 3600 : Math.Max(3800, 5450 - Math.Max(0, _cpuTemp - 72.0) * 28.0);
        bool cpuThrottle = _cpuTemp >= 89.0;
        if (cpuThrottle) cpuClock -= (_cpuTemp - 89.0) * 65.0;

        double gpuClock = _gpuLoad < 0.05 ? 600 : Math.Max(2200, 3050 - Math.Max(0, _gpuTemp - 62.0) * 12.0);
        bool gpuThrottle = _gpuTemp >= 84.0 || _gpuHotspot >= 99.0;
        if (gpuThrottle) gpuClock -= 140.0;

        // Incoherent acoustic power synthesis + synthetic resonance spike on Back Fan around 48-52% (620 Hz)
        double ambientDbfs = -56.0;
        double radNoise = FanAcousticDbfs(radRpm, 2300, -34.0);
        double pumpNoise = FanAcousticDbfs(pumpRpm, 2200, -52.0);
        double backNoise = FanAcousticDbfs(backRpm, 2400, -33.0);
        double gpuNoise = FanAcousticDbfs(gpuRpm, 3200, -28.0);

        double tonality = 1.5;
        double peakHz = 280;
        if (backPct >= 46 && backPct <= 54)
        {
            backNoise += 4.2; // synthetic cabinet resonance hum
            tonality = 11.5;
            peakHz = 620;
        }
        else if (gpuPct >= 72 && gpuPct <= 78)
        {
            gpuNoise += 3.0;
            tonality = 9.2;
            peakHz = 1850;
        }

        double totalLinear = Math.Pow(10, ambientDbfs / 10.0)
                           + Math.Pow(10, radNoise / 10.0)
                           + Math.Pow(10, pumpNoise / 10.0)
                           + Math.Pow(10, backNoise / 10.0)
                           + Math.Pow(10, gpuNoise / 10.0);
        double totalDbfs = 10.0 * Math.Log10(totalLinear) + (_rng.NextDouble() - 0.5) * 0.25;

        double jitter = (_rng.NextDouble() - 0.5) * 0.35;
        var cpuFinal = (float)(_cpuTemp + jitter);
        var gpuFinal = (float)(_gpuTemp + jitter * 0.6);
        var hotspotFinal = (float)(_gpuHotspot + jitter);
        var vrmFinal = (float)(_vrmTemp + jitter * 0.4);

        _temps[0].CurrentTempC = cpuFinal;
        _temps[1].CurrentTempC = gpuFinal;
        _temps[2].CurrentTempC = hotspotFinal;
        _temps[3].CurrentTempC = vrmFinal;

        return new TelemetrySnapshot
        {
            TimestampUtc = now,
            FanRpms = new Dictionary<string, float>(_rpm),
            FanCommands = new Dictionary<string, float>(_cmd),
            Temperatures = new Dictionary<string, float>
            {
                ["/amdcpu/0/temperature/10"] = cpuFinal,
                ["ADLX/AMD Radeon RX 9070 XT/768/temp/GPU"] = gpuFinal,
                ["ADLX/AMD Radeon RX 9070 XT/768/temp/Hotspot"] = hotspotFinal,
                ["/lpc/it8689e/temperature/1"] = vrmFinal
            },
            CpuTempC = cpuFinal,
            CpuClockMhz = (float)cpuClock,
            CpuPowerW = (float)cpuPower,
            CpuThermalThrottle = cpuThrottle,
            GpuTempC = gpuFinal,
            GpuHotspotC = hotspotFinal,
            GpuMemTempC = gpuFinal + 6f,
            GpuClockMhz = (float)gpuClock,
            GpuPowerW = (float)gpuPower,
            GpuThermalThrottle = gpuThrottle,
            VrmOrBoardTempC = vrmFinal,
            AudioDbfsA = totalDbfs,
            AudioDeltaDba = Math.Max(0, totalDbfs - ambientDbfs),
            AudioPeakHz = peakHz,
            AudioTonalityDb = tonality
        };
    }

    private static double FanAcousticDbfs(double rpm, double maxRpm, double maxDbfs)
    {
        if (rpm <= 50) return -90.0;
        double ratio = Math.Clamp(rpm / maxRpm, 0.05, 1.2);
        // Classic aeroacoustic scaling: ~50 * log10(N/N_max)
        return maxDbfs + 42.0 * Math.Log10(ratio);
    }

    public void Dispose() { }
}
