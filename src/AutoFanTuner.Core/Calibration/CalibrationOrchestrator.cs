using System.Diagnostics;
using AutoFanTuner.Core.Audio;
using AutoFanTuner.Core.Hardware;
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
///   Stage 1: Single-fan acoustic sweep (Start/Stop/dead-zone, PWM-RPM, ΔdBA, FFT resonance bands)
///   Stage 2: Adaptive MIMO thermal & Boost-frequency identification (CPU load -> GPU load -> Dual load)
///   Stage 3: Short burst-pulse transient profiling (optimal Hysteresis & ResponseTime)
/// </summary>
public sealed class CalibrationOrchestrator
{
    private readonly IHardwareBackend _hw;
    private readonly IAudioSource? _audio;
    private readonly IStressGenerator _cpuStress;
    private readonly IStressGenerator _gpuStress;
    private readonly SafetyWatchdog _watchdog;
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
        bool fastSimulationTiming = false)
    {
        _hw = hw;
        _audio = audio;
        _cpuStress = cpuStress;
        _gpuStress = gpuStress;
        _watchdog = new SafetyWatchdog(limits);
        _fastSimulationTiming = fastSimulationTiming;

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
        }
    }

    /// <summary>
    /// 5-second pre-flight audio validation: toggles one unlocked fan 20% -> 80% and checks if the mic
    /// registers a clear acoustic step (catching phones with forced OS-level noise suppression / AGC).
    /// </summary>
    public async Task<PreflightAudioResult> RunPreflightAudioCheckAsync(CancellationToken ct)
    {
        var activeFans = _hw.GetFans().Where(f => f.IsAvailable && !f.IsLocked).ToList();
        if (activeFans.Count == 0)
        {
            return new PreflightAudioResult { Passed = false, Message = "未找到可用的未锁定风扇通道。" };
        }

        var testFan = activeFans.FirstOrDefault(f => f.Role == FanRole.GpuFan) ?? activeFans[0];
        var lowCmds = activeFans.ToDictionary(f => f.Id, _ => 20f);
        await _hw.SetAllFanSpeedsAsync(lowCmds, ct);
        await DelayScaledAsync(2200, ct);
        var lowDb = await SampleAverageDbfsAsync(1200, ct);

        var highCmds = new Dictionary<string, float>(lowCmds) { [testFan.Id] = 85f };
        await _hw.SetAllFanSpeedsAsync(highCmds, ct);
        await DelayScaledAsync(2200, ct);
        var highDb = await SampleAverageDbfsAsync(1200, ct);

        await _hw.RestoreDefaultsAsync();

        double delta = highDb - lowDb;
        bool passed = delta >= 1.8;
        return new PreflightAudioResult
        {
            Passed = passed,
            LowSpeedDbfsA = Math.Round(lowDb, 1),
            HighSpeedDbfsA = Math.Round(highDb, 1),
            StepDeltaDb = Math.Round(delta, 1),
            Message = passed
                ? $"收音质检通过！测试风扇 {testFan.Name} 拉高后检测到清晰声压增量 +{delta:F1} dBA。"
                : $"收音变化偏弱（仅 {delta:F1} dBA）。可能是手机系统强制开启了通话降噪/AGC，或麦克风距机箱过远。建议换用电脑本机麦、靠近机箱或改用无麦估算模式。"
        };
    }

    public async Task<CalibrationProfile> RunFullCalibrationAsync(
        CalibrationSpeedMode speedMode,
        string? fanControlBaseConfigPath,
        CancellationToken ct)
    {
        _userAnnoyanceMarks.Clear();
        var allFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable).ToList();
        var unlockedFans = allFans.Where(f => !f.IsLocked).ToList();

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
            Emit("阶段 1/3 · 听声辩扇", "正在将所有未锁定风扇降至最低速，采集房间环境底噪...", 2);

            var floorCommands = unlockedFans.ToDictionary(f => f.Id, f => f.Role == FanRole.GpuFan ? 0f : 15f);
            await _hw.SetAllFanSpeedsAsync(floorCommands, ct);
            await DelayScaledAsync(3000, ct);

            var idleSnap = ReadAugmentedSnapshot(0);
            profile.BaseCpuIdleC = Math.Round(idleSnap.CpuTempC, 1);
            profile.BaseGpuIdleC = Math.Round(idleSnap.GpuTempC, 1);
            profile.AmbientDbfsA = Math.Round(await SampleAverageDbfsAsync(2500, ct), 2);

            // Add locked pump profiles (unchanged)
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

            double[] sweepSteps = speedMode == CalibrationSpeedMode.Fast
                ? new double[] { 0, 20, 35, 50, 65, 80, 100 }
                : new double[] { 0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 };

            for (int fIdx = 0; fIdx < unlockedFans.Count; fIdx++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = unlockedFans[fIdx];
                _currentlySweepingFanId = fan.Id;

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
                    await DelayScaledAsync(1600, ct);

                    var (avgDb, avgRpm, peakHz, tonality, snap) = await SampleStepAudioAndRpmAsync(fan.Id, 1100, profile.AmbientDbfsA, ct);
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

                    double stagePct = 5.0 + 30.0 * ((fIdx + (sIdx + 1.0) / sweepSteps.Length) / Math.Max(1, unlockedFans.Count));
                    Emit("阶段 1/3 · 听声辩扇",
                        $"正在扫描 [{fan.Name}]：{pct:F0}% → {avgRpm:F0} RPM，增噪 +{deltaDba:F1} dBA{(isResonant ? $" ⚠️ 疑似共振 ({peakHz:F0}Hz)" : "")}",
                        stagePct, snap);
                }

                // Restore fan to floor before next fan
                await _hw.SetAllFanSpeedsAsync(floorCommands, ct);
                AnalyzeStartStopAndResonance(ac);
                if (_userAnnoyanceMarks.TryGetValue(fan.Id, out var mark))
                    ac.UserAnnoyancePercent = mark;

                profile.FanAcoustics.Add(ac);
            }
            _currentlySweepingFanId = null;

            // ===================== STAGE 2: ADAPTIVE MIMO THERMAL & FREQUENCY ID =====================
            bool useFastExtrap = speedMode == CalibrationSpeedMode.Fast;
            double minDwell = _fastSimulationTiming ? 1.0 : (useFastExtrap ? 22.0 : 24.0);
            double maxDwell = _fastSimulationTiming ? 2.6 : (useFastExtrap ? 65.0 : 150.0);
            double steadyWindow = _fastSimulationTiming ? 0.8 : 18.0;

            var midCmds = unlockedFans.ToDictionary(f => f.Id, _ => 45f);
            await _hw.SetAllFanSpeedsAsync(midCmds, ct);

            // 2A. CPU Load Baseline & Per-Fan Perturbations
            Emit("阶段 2/3 · 自适应散热与掉频辨识", "启动轻量 CPU 负载，等待系统达到初始热平衡...", 38);
            StartLoad(cpu: 0.90f, gpu: 0f);
            var cpuBase = await WaitAdaptiveThermalStepAsync(
                "CPU 基准 (全扇 45%)", "CPU", midCmds, trackGpu: false,
                useFastExtrap, minDwell, maxDwell, steadyWindow, profile.AmbientDbfsA, 38, 46, ct);
            profile.ThermalSteps.Add(cpuBase);
            profile.BaseCpuLoadBaselineC = cpuBase.EquilibriumCpuTempC;
            profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, cpuBase.AvgCpuClockMhz);

            // Low-fan step to capture higher-temp Boost frequency / throttle slope
            var cpuLowCmds = unlockedFans.ToDictionary(f => f.Id, f => Math.Max(25f, (float)(profile.FanAcoustics.FirstOrDefault(a => a.FanId == f.Id)?.MinEffectivePercent ?? 25)));
            var cpuLow = await WaitAdaptiveThermalStepAsync(
                "CPU 低转速摸底 (检测温升与掉频规律)", "CPU", cpuLowCmds, trackGpu: false,
                useFastExtrap, minDwell * 0.85, maxDwell * 0.85, steadyWindow, profile.AmbientDbfsA, 46, 51, ct);
            profile.ThermalSteps.Add(cpuLow);

            var cpuPerFanDelta = new Dictionary<string, (double CpuDegPer10, double VrmDegPer10, double Tau)>();
            for (int i = 0; i < unlockedFans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = unlockedFans[i];
                var perturb = new Dictionary<string, float>(midCmds) { [fan.Id] = 85f }; // +40% step
                double pStart = 51 + 13.0 * i / Math.Max(1, unlockedFans.Count);
                double pEnd = 51 + 13.0 * (i + 1) / Math.Max(1, unlockedFans.Count);
                var rec = await WaitAdaptiveThermalStepAsync(
                    $"辨识 [{fan.Name}] 对 CPU 散热贡献 (45%→85%)", "CPU", perturb, trackGpu: false,
                    useFastExtrap, minDwell * 0.75, maxDwell * 0.75, steadyWindow, profile.AmbientDbfsA, pStart, pEnd, ct);
                profile.ThermalSteps.Add(rec);
                profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, rec.AvgCpuClockMhz);

                double cpuCoolPer10 = (cpuBase.EquilibriumCpuTempC - rec.EquilibriumCpuTempC) / 4.0;
                double vrmCoolPer10 = (cpuBase.EquilibriumVrmTempC - rec.EquilibriumVrmTempC) / 4.0;
                cpuPerFanDelta[fan.Id] = (cpuCoolPer10, vrmCoolPer10, rec.TimeConstantSec);
            }

            // Cool briefly and switch to GPU load
            StartLoad(cpu: 0f, gpu: 0f);
            await DelayScaledAsync(2000, ct);

            // 2B. GPU Load Baseline & Per-Fan Perturbations
            Emit("阶段 2/3 · 自适应散热与掉频辨识", "切换内置轻量 GPU 计算负载，等待显卡到达热平衡...", 65);
            StartLoad(cpu: 0f, gpu: 0.90f);
            var gpuBase = await WaitAdaptiveThermalStepAsync(
                "GPU 基准 (全扇 45%)", "GPU", midCmds, trackGpu: true,
                useFastExtrap, minDwell, maxDwell, steadyWindow, profile.AmbientDbfsA, 65, 72, ct);
            profile.ThermalSteps.Add(gpuBase);
            profile.BaseGpuLoadBaselineC = gpuBase.EquilibriumGpuTempC;
            profile.PeakGpuClockMhz = Math.Max(profile.PeakGpuClockMhz, gpuBase.AvgGpuClockMhz);

            var gpuLow = await WaitAdaptiveThermalStepAsync(
                "GPU 低转速摸底 (检测 Boost 掉频拐点)", "GPU", cpuLowCmds, trackGpu: true,
                useFastExtrap, minDwell * 0.85, maxDwell * 0.85, steadyWindow, profile.AmbientDbfsA, 72, 76, ct);
            profile.ThermalSteps.Add(gpuLow);

            var gpuPerFanDelta = new Dictionary<string, (double GpuDegPer10, double Tau)>();
            for (int i = 0; i < unlockedFans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = unlockedFans[i];
                var perturb = new Dictionary<string, float>(midCmds) { [fan.Id] = 85f };
                double pStart = 76 + 11.0 * i / Math.Max(1, unlockedFans.Count);
                double pEnd = 76 + 11.0 * (i + 1) / Math.Max(1, unlockedFans.Count);
                var rec = await WaitAdaptiveThermalStepAsync(
                    $"辨识 [{fan.Name}] 对 GPU 散热贡献 (45%→85%)", "GPU", perturb, trackGpu: true,
                    useFastExtrap, minDwell * 0.75, maxDwell * 0.75, steadyWindow, profile.AmbientDbfsA, pStart, pEnd, ct);
                profile.ThermalSteps.Add(rec);
                profile.PeakGpuClockMhz = Math.Max(profile.PeakGpuClockMhz, rec.AvgGpuClockMhz);

                double gpuCoolPer10 = (gpuBase.EquilibriumGpuTempC - rec.EquilibriumGpuTempC) / 4.0;
                gpuPerFanDelta[fan.Id] = (gpuCoolPer10, rec.TimeConstantSec);
            }

            // 2C. Dual-load cross-coupling verification (captures GPU exhaust heating CPU/case)
            Emit("阶段 2/3 · 双烤积热校验", "短时 CPU+GPU 协同负载，捕捉机箱内部积热耦合效应...", 88);
            StartLoad(cpu: 0.75f, gpu: 0.75f);
            var dualStep = await WaitAdaptiveThermalStepAsync(
                "CPU+GPU 双烤积热校验 (全扇 60%)", "Dual",
                unlockedFans.ToDictionary(f => f.Id, _ => 60f), trackGpu: false,
                true, minDwell * 0.7, maxDwell * 0.65, steadyWindow, profile.AmbientDbfsA, 88, 93, ct);
            profile.ThermalSteps.Add(dualStep);
            profile.DualLoadCpuPenaltyC = Math.Clamp(dualStep.EquilibriumCpuTempC - cpuBase.EquilibriumCpuTempC + 2.0, 0.5, 12.0);
            profile.DualLoadGpuPenaltyC = Math.Clamp(dualStep.EquilibriumGpuTempC - gpuBase.EquilibriumGpuTempC + 1.5, 0.5, 10.0);

            StartLoad(cpu: 0f, gpu: 0f);

            // Build sensitivity matrix & throttle curves
            BuildSensitivityAndThrottleModels(profile, unlockedFans, cpuPerFanDelta, gpuPerFanDelta);

            // ===================== STAGE 3: BURST-PULSE TRANSIENT PROFILING =====================
            Emit("阶段 3/3 · 防拉风箱动态测绘", "模拟日常开网页/切应用的短脉冲发热，计算最佳滞回与调速时延...", 94);
            profile.DynamicProfile = await RunTransientPulseTestAsync(unlockedFans, profile, ct);

            Emit("标定完成", "整机声学-热力学-频率档案已构建完毕，正在生成最优三档曲线！", 100, ReadAugmentedSnapshot(profile.AmbientDbfsA));
            return profile;
        }
        finally
        {
            StartLoad(0f, 0f);
            await _hw.RestoreDefaultsAsync();
        }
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
        int sampleIntervalMs = _fastSimulationTiming ? 150 : 1000;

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
            Emit("阶段 2/3 · 自适应散热与掉频辨识", phaseName,
                progressStart + (progressEnd - progressStart) * frac, snap, eval.StatusText);

            if (eval.IsDone) break;
        }

        double eqCpu = trackGpu ? TailAvg(cpuTemps, 4) : eval.EstimatedEquilibriumTempC;
        double eqGpu = trackGpu ? eval.EstimatedEquilibriumTempC : TailAvg(gpuTemps, 4);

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
        List<FanControlChannel> unlockedFans,
        CalibrationProfile profile,
        CancellationToken ct)
    {
        var mid = unlockedFans.ToDictionary(f => f.Id, _ => 40f);
        await _hw.SetAllFanSpeedsAsync(mid, ct);
        await DelayScaledAsync(1500, ct);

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

            Emit("阶段 3/3 · 防拉风箱动态测绘", $"短脉冲响应测试 ({p + 1}/{pulses})：CPU 瞬时毛刺 +{maxCpuSpike:F1}°C", 94 + p * 2.0, restSnap);
        }

        double avgCpuTau = profile.FanSensitivities.Where(s => s.CpuWeight > 0.3).Select(s => s.AvgTimeConstantSec).DefaultIfEmpty(22).Average();
        double avgGpuTau = profile.FanSensitivities.Where(s => s.GpuWeight > 0.3).Select(s => s.AvgTimeConstantSec).DefaultIfEmpty(12).Average();

        // Larger spike amplitude -> slightly higher hysteresis; slower thermal mass (AIO) -> longer response time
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
        List<FanControlChannel> unlockedFans,
        Dictionary<string, (double CpuDegPer10, double VrmDegPer10, double Tau)> cpuDelta,
        Dictionary<string, (double GpuDegPer10, double Tau)> gpuDelta)
    {
        profile.FanSensitivities.Clear();
        foreach (var fan in unlockedFans)
        {
            (double CpuDegPer10, double VrmDegPer10, double Tau) c = cpuDelta.TryGetValue(fan.Id, out var cv) ? cv : (0.0, 0.0, 20.0);
            (double GpuDegPer10, double Tau) g = gpuDelta.TryGetValue(fan.Id, out var gv) ? gv : (0.0, 15.0);

            double cpuEff = Math.Max(0, c.CpuDegPer10);
            double gpuEff = Math.Max(0, g.GpuDegPer10);
            double vrmEff = Math.Max(0, c.VrmDegPer10);

            // GPU built-in fans naturally belong to GPU even if thermal noise is small
            if (fan.Role == FanRole.GpuFan)
            {
                gpuEff = Math.Max(gpuEff, 1.5);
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
                GpuCoolingDegPer10Pct = Math.Round(g.GpuDegPer10, 2),
                VrmCoolingDegPer10Pct = Math.Round(c.VrmDegPer10, 2),
                AvgTimeConstantSec = Math.Round((c.Tau + g.Tau) / 2.0, 1),
                DominantSource = dom,
                CpuWeight = Math.Round(cpuW, 2),
                GpuWeight = Math.Round(gpuW, 2)
            });
        }

        // Throttle curves from CPU and GPU thermal steps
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
            // No RPM tach (2-pin/hub) -> fall back to acoustic delta detection
            var audible = ordered.FirstOrDefault(p => p.RelativeDba >= 0.8);
            ac.StartPercent = audible?.CommandPercent ?? 20;
            ac.StopPercent = Math.Max(0, ac.StartPercent - 5);
            ac.MinEffectivePercent = ac.StartPercent;
        }

        // Merge consecutive resonant sweep points into clean ResonanceBands (Avoid Zones)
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

    private async Task<double> SampleAverageDbfsAsync(int durationMs, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? Math.Min(90, durationMs) : durationMs;
        int steps = Math.Max(3, scaled / (_fastSimulationTiming ? 30 : 120));
        var vals = new List<double>();
        for (int i = 0; i < steps; i++)
        {
            await Task.Delay(scaled / steps, ct);
            var s = ReadAugmentedSnapshot(-60);
            vals.Add(s.AudioDbfsA);
        }
        vals.Sort();
        // Trimmed mean (drop top/bottom outlier against sudden room knocks/coughs!)
        int trim = vals.Count >= 5 ? 1 : 0;
        return vals.Skip(trim).Take(vals.Count - 2 * trim).Average();
    }

    private async Task<(double AvgDb, double AvgRpm, double PeakHz, double Tonality, TelemetrySnapshot LastSnap)>
        SampleStepAudioAndRpmAsync(string fanId, int durationMs, double ambientDbfs, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? Math.Min(90, durationMs) : durationMs;
        int steps = Math.Max(3, scaled / (_fastSimulationTiming ? 30 : 150));
        var dbs = new List<double>();
        var rpms = new List<double>();
        double bestTonality = 0, bestPeak = 0;
        TelemetrySnapshot last = new();

        for (int i = 0; i < steps; i++)
        {
            await Task.Delay(scaled / steps, ct);
            last = ReadAugmentedSnapshot(ambientDbfs);
            dbs.Add(last.AudioDbfsA);
            rpms.Add(last.FanRpms.TryGetValue(fanId, out var r) ? r : 0);
            if (last.AudioTonalityDb > bestTonality)
            {
                bestTonality = last.AudioTonalityDb;
                bestPeak = last.AudioPeakHz;
            }
        }

        dbs.Sort();
        int trim = dbs.Count >= 5 ? 1 : 0;
        double avgDb = dbs.Skip(trim).Take(dbs.Count - 2 * trim).Average();
        return (avgDb, rpms.Average(), bestPeak, bestTonality, last);
    }

    private void CheckWatchdogOrThrow(TelemetrySnapshot snap)
    {
        if (_watchdog.CheckTrip(snap, out var reason))
        {
            StartLoad(0f, 0f);
            var panicCmds = _hw.GetFans().Where(f => !f.IsLocked).ToDictionary(f => f.Id, _ => 100f);
            _hw.SetAllFanSpeedsAsync(panicCmds).GetAwaiter().GetResult();
            throw new InvalidOperationException($"安全看门狗触发急停：{reason}。已立即停止烤机并将风扇拉满散热！");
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
