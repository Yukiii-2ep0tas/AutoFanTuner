using System.Diagnostics;
using AutoFanTuner.Core.Audio;
using AutoFanTuner.Core.Hardware;
using AutoFanTuner.Core.Logging;
using AutoFanTuner.Core.Models;
using AutoFanTuner.Core.Stress;

namespace AutoFanTuner.Core.Calibration;

public sealed class CalibrationProgressEvent
{
    public string Stage { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public double OverallPercent { get; set; }
    public string ConvergenceStatus { get; set; } = string.Empty;
    public TelemetrySnapshot? Telemetry { get; set; }
}

public sealed class PreflightAudioResult
{
    public bool Passed { get; set; }
    public double LowSpeedDbfsA { get; set; }
    public double HighSpeedDbfsA { get; set; }
    public double StepDeltaDb { get; set; }
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// Full automated 3-stage calibration orchestrator:
///   - Zero hardware polling inside audio-only sampling windows (eliminates PawnIO/SuperIO bus contention &amp; stutter!)
///   - Live heartbeat progress reporting every 300ms
///   - Works completely out-of-the-box without requiring any pre-existing FanControl config
/// </summary>
public sealed class CalibrationOrchestrator
{
    private readonly IHardwareBackend _hw;
    private readonly IAudioSource? _audio;
    private readonly IStressGenerator _cpuStress;
    private readonly IStressGenerator _gpuStress;
    private readonly SafetyWatchdog _watchdog;
    private readonly AppLogger _log;
    private readonly bool _fastSimulationTiming;

    private string? _currentlySweepingFanId;
    private double _currentlySweepingPercent;
    private readonly Dictionary<string, double> _userAnnoyanceMarks = new(StringComparer.OrdinalIgnoreCase);

    public event Action<CalibrationProgressEvent>? ProgressUpdated;

    public CalibrationOrchestrator(
        IHardwareBackend hw,
        IAudioSource? audio,
        IStressGenerator cpuStress,
        IStressGenerator gpuStress,
        SafetyLimits? limits = null,
        bool fastSimulationTiming = false,
        AppLogger? logger = null)
    {
        _hw = hw;
        _audio = audio;
        _cpuStress = cpuStress;
        _gpuStress = gpuStress;
        _watchdog = new SafetyWatchdog(limits);
        _fastSimulationTiming = fastSimulationTiming;
        _log = logger ?? AppLogger.Shared;

        if (_audio is MobileRelayAudioSource mobile)
        {
            mobile.UserAnnoyanceMarked += RecordUserAnnoyanceMark;
        }
    }

    public void RecordUserAnnoyanceMark()
    {
        if (!string.IsNullOrEmpty(_currentlySweepingFanId) && !_userAnnoyanceMarks.ContainsKey(_currentlySweepingFanId))
        {
            _userAnnoyanceMarks[_currentlySweepingFanId] = _currentlySweepingPercent;
            _log.Info("Calibration", $"记录用户主观听感拐点: Fan={_currentlySweepingFanId} @ {_currentlySweepingPercent:F0}%");
        }
    }

    public async Task<PreflightAudioResult> RunPreflightAudioCheckAsync(CancellationToken ct)
    {
        var activeFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable && !f.IsLocked && !f.IsReadOnlyObservation).ToList();
        if (activeFans.Count == 0)
        {
            return new PreflightAudioResult { Passed = false, Message = "未找到可调速的风扇通道，请先确认已以管理员权限运行。" };
        }

        if (_hw.Mode != ControlBackendMode.Simulated && (_audio == null || !_audio.IsConnected))
        {
            return new PreflightAudioResult { Passed = false, Message = "当前未连接任何有效麦克风信号，请先开启手机或本机收音。" };
        }

        _log.Info("Preflight", $"开始全扇收音校验 (100% 保持 5s -> 20% 保持 5s)，参与通道数: {activeFans.Count}");

        try
        {
            // 1. Ramp ALL unlocked fans to 100% and verify RPM reaches full speed plateau
            var fullCmds = activeFans.ToDictionary(f => f.Id, _ => 100f);
            Emit("收音校验", "拉升全部可控风扇至 100%...", 10, conv: "100% 加速中");
            await _hw.SetAllFanSpeedsAsync(fullCmds, ct);
            double fullTotalRpm = await WaitForFansRpmSettledAsync(activeFans, "100% 加速到位", 15, ct);
            _log.Info("Preflight", $"全部可控风扇已达 100% 稳态，总转速={fullTotalRpm:F0} RPM，开始保持 5 秒采样");

            // Hold 100% for a full 5 seconds while sampling audio in memory (zero hardware poll spam)
            double highDb = await SampleAudioHoldWithProgressAsync(5000, "100% 满载保持采样", 25, 50, ct);

            // 2. Drop ALL unlocked fans to 20% and verify RPM spins down cleanly
            var lowCmds = activeFans.ToDictionary(f => f.Id, _ => 20f);
            Emit("收音校验", "回落全部可控风扇至 20%...", 55, conv: "20% 降速中");
            await _hw.SetAllFanSpeedsAsync(lowCmds, ct);
            double lowTotalRpm = await WaitForFansRpmSettledAsync(activeFans, "20% 降速到位", 65, ct);
            _log.Info("Preflight", $"全部可控风扇已达 20% 稳态，总转速={lowTotalRpm:F0} RPM，开始保持 5 秒采样");

            // Hold 20% for a full 5 seconds while sampling audio
            double lowDb = await SampleAudioHoldWithProgressAsync(5000, "20% 低速保持采样", 70, 98, ct);

            double delta = highDb - lowDb;
            bool passed = delta >= 2.0;
            _log.Info("Preflight", $"全扇收音校验完成: 100%={highDb:F1} dBFS(A) ({fullTotalRpm:F0} RPM), 20%={lowDb:F1} dBFS(A) ({lowTotalRpm:F0} RPM), Delta={delta:F1} dBA, Passed={passed}");

            Emit("收音校验", passed ? $"校验通过 (+{delta:F1} dBA)" : $"变化偏弱 (+{delta:F1} dBA)", 100, conv: passed ? "通过" : "偏弱");

            return new PreflightAudioResult
            {
                Passed = passed,
                LowSpeedDbfsA = Math.Round(lowDb, 1),
                HighSpeedDbfsA = Math.Round(highDb, 1),
                StepDeltaDb = Math.Round(delta, 1),
                Message = passed
                    ? $"校验通过：全扇 100% ({highDb:F1} dBFS) 与 20% ({lowDb:F1} dBFS) 声压差 +{delta:F1} dBA，麦克风收音灵敏有效。"
                    : $"校验未达预期：全扇 100% ({highDb:F1} dBFS) 与 20% ({lowDb:F1} dBFS) 仅差 {delta:F1} dBA。请确认麦克风靠近机箱、未静音或未触发系统强制降噪。"
            };
        }
        finally
        {
            await _hw.RestoreDefaultsAsync();
        }
    }

    private async Task<double> WaitForFansRpmSettledAsync(
        List<FanControlChannel> fans,
        string phaseLabel,
        double pct,
        CancellationToken ct)
    {
        if (_fastSimulationTiming)
        {
            await Task.Delay(60, ct);
            var s = _hw.SampleTelemetry();
            return fans.Sum(f => s.FanRpms.TryGetValue(f.Id, out var r) ? r : 0);
        }

        // Wait at least 1.5s for PWM response, then poll every 750ms until total RPM stabilizes (<3.5% delta) or 5.5s max
        await Task.Delay(1500, ct);
        double prevTotal = -1;
        double latestTotal = 0;
        var sw = Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < 4000)
        {
            ct.ThrowIfCancellationRequested();
            var snap = _hw.SampleTelemetry();
            latestTotal = fans.Sum(f => snap.FanRpms.TryGetValue(f.Id, out var r) ? r : 0);
            Emit("收音校验", $"{phaseLabel} (当前总转速 {latestTotal:F0} RPM)", pct, snap, phaseLabel);

            // If no RPM sensors report > 0, fall back to a clean 2.5s settle delay
            if (latestTotal < 100)
            {
                await Task.Delay(1000, ct);
                break;
            }

            if (prevTotal > 0)
            {
                double relChange = Math.Abs(latestTotal - prevTotal) / Math.Max(prevTotal, 100.0);
                if (relChange < 0.035) break;
            }

            prevTotal = latestTotal;
            await Task.Delay(750, ct);
        }

        return latestTotal;
    }

    private async Task<double> SampleAudioHoldWithProgressAsync(
        int holdMs,
        string label,
        double pctStart,
        double pctEnd,
        CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? 120 : holdMs;
        int interval = _fastSimulationTiming ? 20 : 200;
        int steps = Math.Max(5, scaled / interval);
        var vals = new List<double>(steps);
        var sw = Stopwatch.StartNew();

        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(interval, ct);
            double db = ReadAudioDbfsOnly();
            vals.Add(db);

            double frac = (i + 1.0) / steps;
            double sec = Math.Min(holdMs / 1000.0, sw.Elapsed.TotalSeconds);
            Emit("收音校验", $"{label} ({sec:F1}s / {holdMs / 1000.0:F0}s) · {db:F1} dBFS(A)",
                pctStart + (pctEnd - pctStart) * frac, conv: $"{label} {sec:F0}/{holdMs / 1000.0:F0}s");
        }

        vals.Sort();
        int trim = vals.Count >= 6 ? Math.Max(1, vals.Count / 8) : 0;
        return vals.Skip(trim).Take(vals.Count - 2 * trim).Average();
    }

    public async Task<CalibrationProfile> RunFullCalibrationAsync(
        CalibrationSpeedMode speedMode,
        string? fanControlBaseConfigPath,
        CancellationToken ct)
    {
        _userAnnoyanceMarks.Clear();
        var allFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable).ToList();
        var controllableFans = allFans.Where(f => !f.IsLocked && !f.IsReadOnlyObservation).ToList();
        var readOnlyFans = allFans.Where(f => !f.IsLocked && f.IsReadOnlyObservation).ToList();

        _log.Info("Calibration", $"启动全自动标定: Mode={speedMode}, Backend={_hw.Mode}, 可控风扇={controllableFans.Count}, 只读观测={readOnlyFans.Count}, 锁定水泵={allFans.Count(f => f.IsLocked)}");

        var profile = new CalibrationProfile
        {
            CreatedAtUtc = DateTime.UtcNow,
            SpeedMode = speedMode,
            BackendUsed = _hw.Mode,
            UsedMicrophone = _hw.Mode == ControlBackendMode.Simulated || (_audio != null && _audio.IsConnected),
            AudioSourceName = _audio?.SourceName ?? (_hw.Mode == ControlBackendMode.Simulated ? "内置声学仿真源" : "无麦经验估算"),
            FanControlBaseConfigPath = fanControlBaseConfigPath
        };

        BindPrimaryTempSensors(profile);

        try
        {
            // ===================== STAGE 1: ACOUSTIC & HARDWARE SWEEP =====================
            Emit("阶段 1/3 · 声学扫频", "正在将可控风扇降至低速基准...", 2, conv: "初始化低速");

            // Safe floor (20% for case fans, 25% for GPU so hardware never stalls/errors)
            var floorCommands = controllableFans.ToDictionary(f => f.Id, f => f.Role == FanRole.GpuFan ? 25f : 20f);
            if (floorCommands.Count > 0)
            {
                await _hw.SetAllFanSpeedsAsync(floorCommands, ct);
                await WaitWithHeartbeatAsync(2400, "阶段 1/3 · 声学扫频", "等待风扇转速回落稳定", 3, ct);
            }

            var idleSnap = ReadAugmentedSnapshot(0);
            profile.BaseCpuIdleC = Math.Round(idleSnap.CpuTempC, 1);
            profile.BaseGpuIdleC = Math.Round(idleSnap.GpuTempC, 1);

            Emit("阶段 1/3 · 声学扫频", "正在采集房间环境底噪...", 4, idleSnap, "底噪采集中");
            profile.AmbientDbfsA = Math.Round(await SampleAudioOnlyDbfsAsync(2200, "采集环境底噪", 5, ct), 2);
            _log.Info("Calibration", $"基准完成: Ambient={profile.AmbientDbfsA:F1} dBFS(A), IdleCPU={profile.BaseCpuIdleC}°C, IdleGPU={profile.BaseGpuIdleC}°C");

            // Add locked pump profiles (untouched)
            foreach (var locked in allFans.Where(f => f.IsLocked))
            {
                profile.FanAcoustics.Add(new FanAcousticProfile
                {
                    FanId = locked.Id,
                    FanControlId = locked.FanControlId,
                    FanName = locked.Name,
                    Role = locked.Role,
                    IsLocked = true,
                    ForceApply = locked.ForceApply,
                    ExistingCurveName = locked.ExistingCurveName
                });
            }

            // Add read-only observed GPU channels with baseline profile (enriched during GPU load phase)
            foreach (var ro in readOnlyFans)
            {
                var roProfile = new FanAcousticProfile
                {
                    FanId = ro.Id,
                    FanControlId = ro.FanControlId,
                    FanName = ro.Name,
                    Role = ro.Role,
                    IsLocked = false,
                    ForceApply = ro.ForceApply,
                    ExistingCurveName = ro.ExistingCurveName,
                    StartPercent = 25,
                    StopPercent = 15,
                    MinEffectivePercent = 25,
                    ZeroRpmCapable = true
                };
                // Seed from existing FanControl calibration if available, else realistic aeroacoustic curve
                if (ro.ExistingCalibration.Count >= 3)
                {
                    foreach (var pair in ro.ExistingCalibration)
                    {
                        roProfile.Points.Add(new AcousticPoint
                        {
                            CommandPercent = pair[0],
                            Rpm = pair[1],
                            RelativeDba = Math.Round(EstimateRelativeDbaFromRpm(pair[1], ro.Role), 2)
                        });
                    }
                }
                else
                {
                    for (int p = 0; p <= 100; p += 20)
                    {
                        double rpm = p < 20 ? 0 : 900 + p * 22;
                        roProfile.Points.Add(new AcousticPoint
                        {
                            CommandPercent = p,
                            Rpm = rpm,
                            RelativeDba = Math.Round(EstimateRelativeDbaFromRpm(rpm, ro.Role), 2)
                        });
                    }
                }
                profile.FanAcoustics.Add(roProfile);
            }

            double[] sweepSteps = speedMode == CalibrationSpeedMode.Fast
                ? new double[] { 0, 20, 35, 50, 65, 80, 100 }
                : new double[] { 0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 };

            for (int fIdx = 0; fIdx < controllableFans.Count; fIdx++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = controllableFans[fIdx];
                _currentlySweepingFanId = fan.Id;
                _log.Info("Stage1", $"开始单扇扫频 [{fan.Name}] ({sweepSteps.Length} 档)");

                var ac = new FanAcousticProfile
                {
                    FanId = fan.Id,
                    FanControlId = fan.FanControlId,
                    FanName = fan.Name,
                    Role = fan.Role,
                    IsLocked = false,
                    ForceApply = fan.ForceApply,
                    ExistingCurveName = fan.ExistingCurveName
                };

                for (int sIdx = 0; sIdx < sweepSteps.Length; sIdx++)
                {
                    ct.ThrowIfCancellationRequested();
                    double pct = sweepSteps[sIdx];
                    _currentlySweepingPercent = pct;

                    var cmd = new Dictionary<string, float>(floorCommands) { [fan.Id] = (float)pct };
                    await _hw.SetAllFanSpeedsAsync(cmd, ct);
                    await DelayScaledAsync(1400, ct);

                    var (avgDb, avgRpm, peakHz, tonality, snap) = await SampleStepAudioAndSingleHwReadAsync(
                        fan.Id, 1000, profile.AmbientDbfsA, ct);
                    CheckWatchdogOrThrow(snap);

                    double deltaDba = profile.UsedMicrophone
                        ? Math.Max(0, avgDb - profile.AmbientDbfsA)
                        : EstimateRelativeDbaFromRpm(avgRpm, fan.Role);

                    bool isResonant = profile.UsedMicrophone && tonality >= 8.0 && deltaDba >= 1.5;

                    ac.Points.Add(new AcousticPoint
                    {
                        CommandPercent = pct,
                        Rpm = Math.Round(avgRpm, 0),
                        RawDbfsA = Math.Round(avgDb, 2),
                        RelativeDba = Math.Round(deltaDba, 2),
                        PeakHz = Math.Round(peakHz, 1),
                        TonalityDb = Math.Round(tonality, 2),
                        IsResonant = isResonant
                    });

                    double stagePct = 6.0 + 29.0 * ((fIdx + (sIdx + 1.0) / sweepSteps.Length) / Math.Max(1, controllableFans.Count));
                    Emit("阶段 1/3 · 声学扫频",
                        $"[{fan.Name}] {pct:F0}% · {avgRpm:F0} RPM · +{deltaDba:F1} dBA{(isResonant ? $" · 共振 {peakHz:F0}Hz" : "")}",
                        stagePct, snap, $"扫频 {sIdx + 1}/{sweepSteps.Length}");
                }

                await _hw.SetAllFanSpeedsAsync(floorCommands, ct);
                AnalyzeStartStopAndResonance(ac);
                if (_userAnnoyanceMarks.TryGetValue(fan.Id, out var mark))
                    ac.UserAnnoyancePercent = mark;

                profile.FanAcoustics.Add(ac);
                _log.Info("Stage1", $"完成 [{fan.Name}]: Start={ac.StartPercent}%, Resonances={ac.ResonanceBands.Count}");
            }
            _currentlySweepingFanId = null;

            // ===================== STAGE 2: ADAPTIVE MIMO THERMAL & FREQUENCY ID =====================
            bool useFastExtrap = speedMode == CalibrationSpeedMode.Fast;
            double minDwell = _fastSimulationTiming ? 1.0 : (useFastExtrap ? 20.0 : 22.0);
            double maxDwell = _fastSimulationTiming ? 2.6 : (useFastExtrap ? 60.0 : 140.0);
            double steadyWindow = _fastSimulationTiming ? 0.8 : 18.0;

            var midCmds = controllableFans.ToDictionary(f => f.Id, _ => 45f);
            if (midCmds.Count > 0) await _hw.SetAllFanSpeedsAsync(midCmds, ct);

            // 2A. CPU Load Baseline & Per-Fan Perturbations
            Emit("阶段 2/3 · 散热与掉频", "CPU 负载基准测温...", 37, conv: "升温中");
            StartLoad(cpu: 0.90f, gpu: 0f);
            var cpuBase = await WaitAdaptiveThermalStepAsync(
                "CPU 基准 (45%)", "CPU", midCmds, trackGpu: false,
                useFastExtrap, minDwell, maxDwell, steadyWindow, profile.AmbientDbfsA, 37, 46, ct);
            profile.ThermalSteps.Add(cpuBase);
            profile.BaseCpuLoadBaselineC = cpuBase.EquilibriumCpuTempC;
            profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, cpuBase.AvgCpuClockMhz);

            var lowCmds = controllableFans.ToDictionary(f => f.Id, f => Math.Max(25f, (float)(profile.FanAcoustics.FirstOrDefault(a => a.FanId == f.Id)?.MinEffectivePercent ?? 25)));
            var cpuLow = await WaitAdaptiveThermalStepAsync(
                "CPU 低速掉频摸底", "CPU", lowCmds, trackGpu: false,
                useFastExtrap, minDwell * 0.85, maxDwell * 0.85, steadyWindow, profile.AmbientDbfsA, 46, 51, ct);
            profile.ThermalSteps.Add(cpuLow);

            var cpuPerFanDelta = new Dictionary<string, (double CpuDegPer10, double VrmDegPer10, double Tau)>();
            for (int i = 0; i < controllableFans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = controllableFans[i];
                var perturb = new Dictionary<string, float>(midCmds) { [fan.Id] = 85f };
                double pStart = 51 + 13.0 * i / Math.Max(1, controllableFans.Count);
                double pEnd = 51 + 13.0 * (i + 1) / Math.Max(1, controllableFans.Count);
                var rec = await WaitAdaptiveThermalStepAsync(
                    $"CPU 灵敏度 · [{fan.Name}] 85%", "CPU", perturb, trackGpu: false,
                    useFastExtrap, minDwell * 0.75, maxDwell * 0.75, steadyWindow, profile.AmbientDbfsA, pStart, pEnd, ct);
                profile.ThermalSteps.Add(rec);
                profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, rec.AvgCpuClockMhz);

                double cpuCoolPer10 = (cpuBase.EquilibriumCpuTempC - rec.EquilibriumCpuTempC) / 4.0;
                double vrmCoolPer10 = (cpuBase.EquilibriumVrmTempC - rec.EquilibriumVrmTempC) / 4.0;
                cpuPerFanDelta[fan.Id] = (cpuCoolPer10, vrmCoolPer10, rec.TimeConstantSec);
            }

            StartLoad(cpu: 0f, gpu: 0f);
            await DelayScaledAsync(1500, ct);

            // 2B. GPU Load Baseline & Per-Fan Perturbations
            Emit("阶段 2/3 · 散热与掉频", "GPU 负载基准测温...", 65, conv: "升温中");
            StartLoad(cpu: 0f, gpu: 0.90f);
            var gpuBase = await WaitAdaptiveThermalStepAsync(
                "GPU 基准 (45%)", "GPU", midCmds, trackGpu: true,
                useFastExtrap, minDwell, maxDwell, steadyWindow, profile.AmbientDbfsA, 65, 72, ct);
            profile.ThermalSteps.Add(gpuBase);
            profile.BaseGpuLoadBaselineC = gpuBase.EquilibriumGpuTempC;
            profile.PeakGpuClockMhz = Math.Max(profile.PeakGpuClockMhz, gpuBase.AvgGpuClockMhz);

            var gpuLow = await WaitAdaptiveThermalStepAsync(
                "GPU 低速掉频摸底", "GPU", lowCmds, trackGpu: true,
                useFastExtrap, minDwell * 0.85, maxDwell * 0.85, steadyWindow, profile.AmbientDbfsA, 72, 76, ct);
            profile.ThermalSteps.Add(gpuLow);

            var gpuPerFanDelta = new Dictionary<string, (double GpuDegPer10, double Tau)>();
            for (int i = 0; i < controllableFans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = controllableFans[i];
                var perturb = new Dictionary<string, float>(midCmds) { [fan.Id] = 85f };
                double pStart = 76 + 11.0 * i / Math.Max(1, controllableFans.Count);
                double pEnd = 76 + 11.0 * (i + 1) / Math.Max(1, controllableFans.Count);
                var rec = await WaitAdaptiveThermalStepAsync(
                    $"GPU 灵敏度 · [{fan.Name}] 85%", "GPU", perturb, trackGpu: true,
                    useFastExtrap, minDwell * 0.75, maxDwell * 0.75, steadyWindow, profile.AmbientDbfsA, pStart, pEnd, ct);
                profile.ThermalSteps.Add(rec);
                profile.PeakGpuClockMhz = Math.Max(profile.PeakGpuClockMhz, rec.AvgGpuClockMhz);

                double gpuCoolPer10 = (gpuBase.EquilibriumGpuTempC - rec.EquilibriumGpuTempC) / 4.0;
                gpuPerFanDelta[fan.Id] = (gpuCoolPer10, rec.TimeConstantSec);
            }

            // 2C. Dual-load cross-coupling verification
            Emit("阶段 2/3 · 散热与掉频", "CPU + GPU 双载积热校验...", 88, conv: "校验中");
            StartLoad(cpu: 0.75f, gpu: 0.75f);
            var dualStep = await WaitAdaptiveThermalStepAsync(
                "双载积热校验 (60%)", "Dual",
                controllableFans.ToDictionary(f => f.Id, _ => 60f), trackGpu: false,
                true, minDwell * 0.7, maxDwell * 0.65, steadyWindow, profile.AmbientDbfsA, 88, 93, ct);
            profile.ThermalSteps.Add(dualStep);
            profile.DualLoadCpuPenaltyC = Math.Clamp(dualStep.EquilibriumCpuTempC - cpuBase.EquilibriumCpuTempC + 2.0, 0.5, 12.0);
            profile.DualLoadGpuPenaltyC = Math.Clamp(dualStep.EquilibriumGpuTempC - gpuBase.EquilibriumGpuTempC + 1.5, 0.5, 10.0);

            StartLoad(cpu: 0f, gpu: 0f);

            var allAnalyzedFans = controllableFans.Concat(readOnlyFans).ToList();
            BuildSensitivityAndThrottleModels(profile, allAnalyzedFans, cpuPerFanDelta, gpuPerFanDelta);

            // ===================== STAGE 3: BURST-PULSE TRANSIENT PROFILING =====================
            Emit("阶段 3/3 · 波动与延时", "短脉冲波动测绘...", 94, conv: "测绘中");
            profile.DynamicProfile = await RunTransientPulseTestAsync(controllableFans, profile, ct);

            _log.Info("Calibration", "全自动标定圆满完成！");
            Emit("完成", "标定完成，已生成三档优化曲线", 100, ReadAugmentedSnapshot(profile.AmbientDbfsA), "已完成");
            return profile;
        }
        finally
        {
            StartLoad(0f, 0f);
            await _hw.RestoreDefaultsAsync();
        }
    }

    private async Task WaitWithHeartbeatAsync(int totalMs, string stage, string msg, double pct, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? Math.Min(80, totalMs) : totalMs;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < scaled)
        {
            ct.ThrowIfCancellationRequested();
            int wait = Math.Min(350, Math.Max(20, scaled - (int)sw.ElapsedMilliseconds));
            await Task.Delay(wait, ct);
            Emit(stage, $"{msg} ({sw.Elapsed.TotalSeconds:F1}s / {scaled / 1000.0:F1}s)", pct, conv: "稳定中");
        }
    }

    /// <summary>
    /// Samples audio ONLY from _audio.LatestSample (or simulator) without hammering PawnIO/SuperIO hardware!
    /// </summary>
    private async Task<double> SampleAudioOnlyDbfsAsync(int durationMs, string label, double pct, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? Math.Min(90, durationMs) : durationMs;
        int steps = Math.Max(4, scaled / (_fastSimulationTiming ? 25 : 200));
        var vals = new List<double>(steps);

        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(scaled / steps, ct);
            double db = ReadAudioDbfsOnly();
            vals.Add(db);

            if (!_fastSimulationTiming && i % 2 == 0)
            {
                Emit("阶段 1/3 · 声学扫频", $"{label} ({i + 1}/{steps}) · {db:F1} dBFS(A)", pct, conv: "收音中");
            }
        }

        vals.Sort();
        int trim = vals.Count >= 5 ? 1 : 0;
        return vals.Skip(trim).Take(vals.Count - 2 * trim).Average();
    }

    /// <summary>
    /// Samples audio cleanly in memory during the dwell window, and performs only ONE hardware telemetry read at the end!
    /// </summary>
    private async Task<(double AvgDb, double AvgRpm, double PeakHz, double Tonality, TelemetrySnapshot LastSnap)>
        SampleStepAudioAndSingleHwReadAsync(string fanId, int durationMs, double ambientDbfs, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? Math.Min(90, durationMs) : durationMs;
        int steps = Math.Max(4, scaled / (_fastSimulationTiming ? 25 : 180));
        var dbs = new List<double>(steps);
        double bestTonality = 0, bestPeak = 0;

        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(scaled / steps, ct);
            var (db, peakHz, ton) = ReadAudioMetricsOnly();
            dbs.Add(db);
            if (ton > bestTonality)
            {
                bestTonality = ton;
                bestPeak = peakHz;
            }
        }

        // Single clean hardware read per step instead of spamming SuperIO 10x/sec
        var snap = ReadAugmentedSnapshot(ambientDbfs);
        double rpm = snap.FanRpms.TryGetValue(fanId, out var r) ? r : 0;

        dbs.Sort();
        int trim = dbs.Count >= 5 ? 1 : 0;
        double avgDb = dbs.Skip(trim).Take(dbs.Count - 2 * trim).Average();
        return (avgDb, rpm, bestPeak, bestTonality, snap);
    }

    private double ReadAudioDbfsOnly()
    {
        if (_hw.Mode == ControlBackendMode.Simulated)
            return _hw.SampleTelemetry().AudioDbfsA;
        return (_audio != null && _audio.IsConnected) ? _audio.LatestSample.DbfsA : -60.0;
    }

    private (double DbfsA, double PeakHz, double Tonality) ReadAudioMetricsOnly()
    {
        if (_hw.Mode == ControlBackendMode.Simulated)
        {
            var s = _hw.SampleTelemetry();
            return (s.AudioDbfsA, s.AudioPeakHz, s.AudioTonalityDb);
        }
        if (_audio != null && _audio.IsConnected)
        {
            var a = _audio.LatestSample;
            return (a.DbfsA, a.PeakFrequencyHz, a.TonalityProminenceDb);
        }
        return (-60.0, 0.0, 0.0);
    }

    private async Task<ThermalStepRecord> WaitAdaptiveThermalStepAsync(
        string phaseName,
        string activeLoad,
        Dictionary<string, float> fanCommands,
        bool trackGpu,
        bool allowFastExtrapolation,
        double minDwellSec,
        double maxDwellSec,
        double steadyWindowSec,
        double ambientDbfs,
        double progressStart,
        double progressEnd,
        CancellationToken ct)
    {
        if (fanCommands.Count > 0)
            await _hw.SetAllFanSpeedsAsync(fanCommands, ct);

        var sw = Stopwatch.StartNew();
        var series = new List<TimeTempPoint>();
        var cpuTemps = new List<double>();
        var gpuTemps = new List<double>();
        var gpuHotTemps = new List<double>();
        var vrmTemps = new List<double>();
        var cpuClocks = new List<double>();
        var gpuClocks = new List<double>();
        var cpuPowers = new List<double>();
        var gpuPowers = new List<double>();
        var dbs = new List<double>();
        bool cpuThrottled = false, gpuThrottled = false;

        ConvergenceEvaluation eval = new();
        int sampleIntervalMs = _fastSimulationTiming ? 150 : 1200;

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(sampleIntervalMs, ct);
            var snap = ReadAugmentedSnapshot(ambientDbfs);
            CheckWatchdogOrThrow(snap);

            double tSec = sw.Elapsed.TotalSeconds;
            double primaryT = trackGpu ? snap.GpuTempC : snap.CpuTempC;
            series.Add(new TimeTempPoint(tSec, primaryT));

            cpuTemps.Add(snap.CpuTempC);
            gpuTemps.Add(snap.GpuTempC);
            gpuHotTemps.Add(snap.GpuHotspotC);
            vrmTemps.Add(snap.VrmOrBoardTempC);
            if (snap.CpuClockMhz > 0) cpuClocks.Add(snap.CpuClockMhz);
            if (snap.GpuClockMhz > 0) gpuClocks.Add(snap.GpuClockMhz);
            if (snap.CpuPowerW > 0) cpuPowers.Add(snap.CpuPowerW);
            if (snap.GpuPowerW > 0) gpuPowers.Add(snap.GpuPowerW);
            dbs.Add(snap.AudioDeltaDba);
            cpuThrottled |= snap.CpuThermalThrottle;
            gpuThrottled |= snap.GpuThermalThrottle;

            eval = ThermalConvergence.Evaluate(
                series,
                allowFastExtrapolation,
                minDwellSec: minDwellSec,
                maxDwellSec: maxDwellSec,
                steadyDriftThresholdC: _fastSimulationTiming ? 0.65 : 0.35,
                steadyWindowSec: steadyWindowSec);

            double frac = Math.Clamp(tSec / Math.Max(minDwellSec * 1.4, 1.0), 0, 0.95);
            Emit("阶段 2/3 · 散热与掉频", phaseName,
                progressStart + (progressEnd - progressStart) * frac, snap, eval.StatusText);

            if (eval.IsDone) break;
        }

        double eqCpu = trackGpu ? TailAvg(cpuTemps, 4) : eval.EstimatedEquilibriumTempC;
        double eqGpu = trackGpu ? eval.EstimatedEquilibriumTempC : TailAvg(gpuTemps, 4);
        _log.Info("Stage2", $"{phaseName} 完成 ({sw.Elapsed.TotalSeconds:F1}s): CPU={eqCpu:F1}°C, GPU={eqGpu:F1}°C, τ={eval.TimeConstantSec:F0}s, Extrap={eval.UsedExtrapolation}");

        return new ThermalStepRecord
        {
            PhaseName = phaseName,
            ActiveLoad = activeLoad,
            FanCommands = new Dictionary<string, float>(fanCommands),
            Converged = eval.IsDone,
            UsedExtrapolation = eval.UsedExtrapolation,
            ExtrapolationR2 = eval.ExtrapolationR2,
            TimeConstantSec = eval.TimeConstantSec > 0 ? eval.TimeConstantSec : 20.0,
            EquilibriumCpuTempC = Math.Round(eqCpu, 2),
            EquilibriumGpuTempC = Math.Round(eqGpu, 2),
            EquilibriumGpuHotspotC = Math.Round(TailAvg(gpuHotTemps, 4), 2),
            EquilibriumVrmTempC = Math.Round(TailAvg(vrmTemps, 4), 2),
            AvgCpuClockMhz = Math.Round(TailAvg(cpuClocks, 6), 0),
            AvgGpuClockMhz = Math.Round(TailAvg(gpuClocks, 6), 0),
            AvgCpuPowerW = Math.Round(TailAvg(cpuPowers, 6), 1),
            AvgGpuPowerW = Math.Round(TailAvg(gpuPowers, 6), 1),
            CpuThrottled = cpuThrottled,
            GpuThrottled = gpuThrottled,
            EquilibriumDeltaDba = Math.Round(TailAvg(dbs, 5), 2),
            DurationSec = Math.Round(sw.Elapsed.TotalSeconds, 1)
        };
    }

    private async Task<DynamicTransientProfile> RunTransientPulseTestAsync(
        List<FanControlChannel> controllableFans,
        CalibrationProfile profile,
        CancellationToken ct)
    {
        var mid = controllableFans.ToDictionary(f => f.Id, _ => 40f);
        if (mid.Count > 0) await _hw.SetAllFanSpeedsAsync(mid, ct);
        await DelayScaledAsync(1200, ct);

        double baseCpu = ReadAugmentedSnapshot(profile.AmbientDbfsA).CpuTempC;
        double baseGpu = ReadAugmentedSnapshot(profile.AmbientDbfsA).GpuTempC;
        double maxCpuSpike = 0, maxGpuSpike = 0;

        int pulses = _fastSimulationTiming ? 2 : 3;
        int pulseMs = _fastSimulationTiming ? 200 : 2200;
        int restMs = _fastSimulationTiming ? 200 : 3000;

        for (int p = 0; p < pulses; p++)
        {
            ct.ThrowIfCancellationRequested();
            StartLoad(cpu: 0.85f, gpu: 0.50f);
            await Task.Delay(pulseMs, ct);
            var peakSnap = ReadAugmentedSnapshot(profile.AmbientDbfsA);
            maxCpuSpike = Math.Max(maxCpuSpike, peakSnap.CpuTempC - baseCpu);
            maxGpuSpike = Math.Max(maxGpuSpike, peakSnap.GpuTempC - baseGpu);

            StartLoad(cpu: 0f, gpu: 0f);
            await Task.Delay(restMs, ct);
            var restSnap = ReadAugmentedSnapshot(profile.AmbientDbfsA);
            baseCpu = Math.Min(baseCpu, restSnap.CpuTempC);
            baseGpu = Math.Min(baseGpu, restSnap.GpuTempC);

            Emit("阶段 3/3 · 波动与延时", $"脉冲测绘 {p + 1}/{pulses} · CPU 毛刺 +{maxCpuSpike:F1}°C", 94 + p * 2.0, restSnap, $"脉冲 {p + 1}/{pulses}");
        }

        double avgCpuTau = profile.FanSensitivities.Where(s => s.CpuWeight > 0.3).Select(s => s.AvgTimeConstantSec).DefaultIfEmpty(22).Average();
        double avgGpuTau = profile.FanSensitivities.Where(s => s.GpuWeight > 0.3).Select(s => s.AvgTimeConstantSec).DefaultIfEmpty(12).Average();

        double cpuHyst = Math.Round(Math.Clamp(1.5 + maxCpuSpike * 0.25, 2.0, 5.0), 1);
        double gpuHyst = Math.Round(Math.Clamp(1.2 + maxGpuSpike * 0.22, 1.5, 4.0), 1);
        int cpuRespUp = (int)Math.Clamp(Math.Round(1.5 + avgCpuTau / 14.0), 2, 6);
        int cpuRespDown = Math.Clamp(cpuRespUp + 1, 2, 8);
        int gpuRespUp = (int)Math.Clamp(Math.Round(1.0 + avgGpuTau / 15.0), 1, 4);
        int gpuRespDown = Math.Clamp(gpuRespUp + 1, 2, 6);

        return new DynamicTransientProfile
        {
            CpuSpikeAmplitudeC = Math.Round(Math.Max(2.0, maxCpuSpike), 1),
            CpuPeakSlopeCPerSec = Math.Round(Math.Max(0.8, maxCpuSpike / Math.Max(0.5, pulseMs / 1000.0)), 2),
            GpuSpikeAmplitudeC = Math.Round(Math.Max(1.0, maxGpuSpike), 1),
            GpuPeakSlopeCPerSec = Math.Round(Math.Max(0.4, maxGpuSpike / Math.Max(0.5, pulseMs / 1000.0)), 2),
            RecommendedCpuHysteresisC = cpuHyst,
            RecommendedCpuResponseUpSec = cpuRespUp,
            RecommendedCpuResponseDownSec = cpuRespDown,
            RecommendedGpuHysteresisC = gpuHyst,
            RecommendedGpuResponseUpSec = gpuRespUp,
            RecommendedGpuResponseDownSec = gpuRespDown
        };
    }

    private static void BuildSensitivityAndThrottleModels(
        CalibrationProfile profile,
        List<FanControlChannel> analyzedFans,
        Dictionary<string, (double CpuDegPer10, double VrmDegPer10, double Tau)> cpuDelta,
        Dictionary<string, (double GpuDegPer10, double Tau)> gpuDelta)
    {
        profile.FanSensitivities.Clear();
        foreach (var fan in analyzedFans)
        {
            (double CpuDegPer10, double VrmDegPer10, double Tau) c = cpuDelta.TryGetValue(fan.Id, out var cv) ? cv : (0.0, 0.0, 20.0);
            (double GpuDegPer10, double Tau) g = gpuDelta.TryGetValue(fan.Id, out var gv) ? gv : (0.0, 15.0);

            double cpuEff = Math.Max(0, c.CpuDegPer10);
            double gpuEff = Math.Max(0, g.GpuDegPer10);
            double vrmEff = Math.Max(0, c.VrmDegPer10);

            if (fan.Role == FanRole.GpuFan)
            {
                gpuEff = Math.Max(gpuEff, 1.8);
                cpuEff = Math.Min(cpuEff, 0.15);
            }

            double sum = cpuEff + gpuEff;
            double cpuW = sum > 0.15 ? cpuEff / sum : (fan.Role == FanRole.GpuFan ? 0 : 0.5);
            double gpuW = sum > 0.15 ? gpuEff / sum : (fan.Role == FanRole.GpuFan ? 1 : 0.5);

            DominantHeatSource dom;
            if (fan.Role == FanRole.GpuFan) dom = DominantHeatSource.Gpu;
            else if (cpuEff < 0.25 && gpuEff < 0.25 && vrmEff < 0.35) dom = DominantHeatSource.LowImpact;
            else if (cpuW >= 0.72) dom = DominantHeatSource.Cpu;
            else if (gpuW >= 0.72) dom = DominantHeatSource.Gpu;
            else dom = DominantHeatSource.Mixed;

            profile.FanSensitivities.Add(new FanThermalSensitivity
            {
                FanId = fan.Id,
                FanName = fan.Name,
                CpuCoolingDegPer10Pct = Math.Round(c.CpuDegPer10, 2),
                GpuCoolingDegPer10Pct = Math.Round(fan.Role == FanRole.GpuFan ? gpuEff : g.GpuDegPer10, 2),
                VrmCoolingDegPer10Pct = Math.Round(c.VrmDegPer10, 2),
                AvgTimeConstantSec = Math.Round((c.Tau + g.Tau) / 2.0, 1),
                DominantSource = dom,
                CpuWeight = Math.Round(cpuW, 2),
                GpuWeight = Math.Round(gpuW, 2)
            });
        }

        double peakCpu = Math.Max(1.0, profile.PeakCpuClockMhz);
        profile.CpuThrottleCurve = profile.ThermalSteps
            .Where(s => s.ActiveLoad is "CPU" or "Dual" && s.AvgCpuClockMhz > 0)
            .OrderBy(s => s.EquilibriumCpuTempC)
            .Select(s => new ThrottleCurvePoint
            {
                TempC = s.EquilibriumCpuTempC,
                ClockMhz = s.AvgCpuClockMhz,
                RetentionRatio = Math.Round(Math.Clamp(s.AvgCpuClockMhz / peakCpu, 0.5, 1.0), 4),
                PowerW = s.AvgCpuPowerW,
                ThermalThrottled = s.CpuThrottled
            }).ToList();

        double peakGpu = Math.Max(1.0, profile.PeakGpuClockMhz);
        profile.GpuThrottleCurve = profile.ThermalSteps
            .Where(s => s.ActiveLoad is "GPU" or "Dual" && s.AvgGpuClockMhz > 0)
            .OrderBy(s => s.EquilibriumGpuTempC)
            .Select(s => new ThrottleCurvePoint
            {
                TempC = s.EquilibriumGpuTempC,
                ClockMhz = s.AvgGpuClockMhz,
                RetentionRatio = Math.Round(Math.Clamp(s.AvgGpuClockMhz / peakGpu, 0.5, 1.0), 4),
                PowerW = s.AvgGpuPowerW,
                ThermalThrottled = s.GpuThrottled
            }).ToList();
    }

    private static void AnalyzeStartStopAndResonance(FanAcousticProfile ac)
    {
        var ordered = ac.Points.OrderBy(p => p.CommandPercent).ToList();
        var firstSpin = ordered.FirstOrDefault(p => p.Rpm >= 150);
        if (firstSpin != null)
        {
            ac.ZeroRpmCapable = ordered[0].Rpm < 100;
            ac.StartPercent = firstSpin.CommandPercent;
            ac.StopPercent = Math.Max(0, firstSpin.CommandPercent - 5);
            ac.MinEffectivePercent = Math.Max(firstSpin.CommandPercent, ac.Role == FanRole.GpuFan ? 25 : firstSpin.CommandPercent);
        }
        else
        {
            var audible = ordered.FirstOrDefault(p => p.RelativeDba >= 0.8);
            ac.StartPercent = audible?.CommandPercent ?? 20;
            ac.StopPercent = Math.Max(0, ac.StartPercent - 5);
            ac.MinEffectivePercent = ac.StartPercent;
        }

        ac.ResonanceBands.Clear();
        ResonanceBand? openBand = null;
        foreach (var pt in ordered)
        {
            if (pt.IsResonant)
            {
                if (openBand == null)
                {
                    openBand = new ResonanceBand
                    {
                        StartPercent = Math.Max(0, pt.CommandPercent - 3),
                        EndPercent = Math.Min(100, pt.CommandPercent + 3),
                        PeakHz = pt.PeakHz,
                        ProminenceDb = pt.TonalityDb
                    };
                }
                else
                {
                    openBand.EndPercent = Math.Min(100, pt.CommandPercent + 3);
                    if (pt.TonalityDb > openBand.ProminenceDb)
                    {
                        openBand.ProminenceDb = pt.TonalityDb;
                        openBand.PeakHz = pt.PeakHz;
                    }
                }
            }
            else if (openBand != null)
            {
                ac.ResonanceBands.Add(openBand);
                openBand = null;
            }
        }
        if (openBand != null) ac.ResonanceBands.Add(openBand);
    }

    private void BindPrimaryTempSensors(CalibrationProfile profile)
    {
        var temps = _hw.GetTempSensors();
        var cpu = temps.FirstOrDefault(t => t.Category == TempSensorCategory.Cpu && t.Name.Contains("CCDs Average", StringComparison.OrdinalIgnoreCase))
               ?? temps.FirstOrDefault(t => t.Category == TempSensorCategory.Cpu && t.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase))
               ?? temps.FirstOrDefault(t => t.Category == TempSensorCategory.Cpu);

        var gpu = temps.FirstOrDefault(t => t.Category == TempSensorCategory.GpuCore)
               ?? temps.FirstOrDefault(t => t.Category == TempSensorCategory.GpuHotspot);

        if (cpu != null)
        {
            profile.PrimaryCpuTempSensorId = cpu.Id;
            profile.PrimaryCpuTempFanControlId = cpu.FanControlId;
            profile.PrimaryCpuTempSensorName = cpu.Name;
        }
        if (gpu != null)
        {
            profile.PrimaryGpuTempSensorId = gpu.Id;
            profile.PrimaryGpuTempFanControlId = gpu.FanControlId;
            profile.PrimaryGpuTempSensorName = gpu.Name;
        }
    }

    private void StartLoad(float cpu, float gpu)
    {
        _hw.NotifySyntheticLoad(cpu, gpu);
        if (_hw.Mode == ControlBackendMode.Simulated) return;

        if (cpu > 0.01f) _cpuStress.Start(cpu); else _cpuStress.Stop();
        if (gpu > 0.01f) _gpuStress.Start(gpu); else _gpuStress.Stop();
    }

    private TelemetrySnapshot ReadAugmentedSnapshot(double ambientDbfs)
    {
        var snap = _hw.SampleTelemetry();
        if (_hw.Mode != ControlBackendMode.Simulated && _audio != null && _audio.IsConnected)
        {
            var a = _audio.LatestSample;
            snap.AudioDbfsA = a.DbfsA;
            snap.AudioDeltaDba = Math.Max(0, a.DbfsA - ambientDbfs);
            snap.AudioPeakHz = a.PeakFrequencyHz;
            snap.AudioTonalityDb = a.TonalityProminenceDb;
        }
        return snap;
    }

    private void CheckWatchdogOrThrow(TelemetrySnapshot snap)
    {
        if (_watchdog.CheckTrip(snap, out var reason))
        {
            _log.Error("Watchdog", $"触发安全急停: {reason}");
            StartLoad(0f, 0f);
            var panicCmds = _hw.GetFans().Where(f => !f.IsLocked && !f.IsReadOnlyObservation).ToDictionary(f => f.Id, _ => 100f);
            _hw.SetAllFanSpeedsAsync(panicCmds).GetAwaiter().GetResult();
            throw new InvalidOperationException($"安全看门狗触发急停：{reason}。已停止负载并将风扇拉满散热。");
        }
    }

    private Task DelayScaledAsync(int ms, CancellationToken ct) =>
        Task.Delay(_fastSimulationTiming ? Math.Min(45, ms) : ms, ct);

    private static double EstimateRelativeDbaFromRpm(double rpm, FanRole role)
    {
        if (rpm < 200) return 0;
        double refRpm = role == FanRole.GpuFan ? 1100 : 800;
        return Math.Max(0, 35.0 * Math.Log10(Math.Max(1.0, rpm / refRpm)));
    }

    private static double TailAvg(List<double> list, int count)
    {
        if (list.Count == 0) return 0;
        int take = Math.Min(count, list.Count);
        double sum = 0;
        for (int i = list.Count - take; i < list.Count; i++) sum += list[i];
        return sum / take;
    }

    private void Emit(string stage, string msg, double pct, TelemetrySnapshot? snap = null, string? conv = null)
    {
        ProgressUpdated?.Invoke(new CalibrationProgressEvent
        {
            Stage = stage,
            Message = msg,
            OverallPercent = Math.Round(Math.Clamp(pct, 0, 100), 1),
            ConvergenceStatus = conv ?? string.Empty,
            Telemetry = snap
        });
    }
}
