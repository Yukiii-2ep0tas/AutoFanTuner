using System.Diagnostics;
using AutoFanTuner.Core.Audio;
using AutoFanTuner.Core.Hardware;
using AutoFanTuner.Core.Logging;
using AutoFanTuner.Core.Models;
using AutoFanTuner.Core.Stress;

namespace AutoFanTuner.Core.Calibration;

public sealed class CalibrationProgressEvent
{
    public int StageIndex { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public double OverallPercent { get; set; }
    public string ConvergenceStatus { get; set; } = string.Empty;
    public string? ActiveFanId { get; set; }
    public string? ActiveFanName { get; set; }
    public double? ActiveFanPercent { get; set; }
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
/// Full automated 3-stage calibration orchestrator (v2):
///   - Global per-fan closed-loop RPM settling before every audio or thermal measurement
///   - Power Gate verification (validates real CPU Package W and GPU Board W rise before thermal modeling)
///   - Multi-sensor motherboard fusion (filters invalid pins, classifies VRM vs Case heat sensors)
///   - Power-normalized thermal resistance (R_th = dT / P) + Boost MHz gain so PBO never masks fan impact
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
    private string? _currentlySweepingFanName;
    private double _currentlySweepingPercent;
    private int _currentStageIndex = 1;
    private double _ambientDbfsA = -55.0;
    private bool _hasAmbientBaseline;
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

    /// <summary>
    /// Full-fan 100% (RPM settled + hold 5s) -> 20% (RPM settled + hold 5s) audio validation.
    /// Verifies every single fan's RPM independently before starting each 5-second sampling hold.
    /// </summary>
    public async Task<PreflightAudioResult> RunPreflightAudioCheckAsync(CancellationToken ct)
    {
        var activeFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable && !f.IsLocked && !f.IsReadOnlyObservation).ToList();
        if (activeFans.Count == 0)
            return new PreflightAudioResult { Passed = false, Message = "未找到可调速的风扇通道，请先确认已以管理员权限运行。" };

        if (_hw.Mode != ControlBackendMode.Simulated && (_audio == null || !_audio.IsConnected))
            return new PreflightAudioResult { Passed = false, Message = "当前未连接任何有效麦克风信号，请先开启手机或本机收音。" };

        _log.Info("Preflight", $"开始全扇收音校验 (100% 到位保持 5s -> 20% 到位保持 5s)，参与通道数: {activeFans.Count}");

        try
        {
            var fullCmds = activeFans.ToDictionary(f => f.Id, _ => 100f);
            var snapFull = await SetAndWaitFansSettledAsync(fullCmds, activeFans, "收音校验", "拉升至 100% 等待转速到位", 15, ct);
            double fullTotalRpm = activeFans.Sum(f => snapFull.FanRpms.TryGetValue(f.Id, out var r) ? r : 0);

            double highDb = await SampleAudioHoldWithProgressAsync(5000, "100% 满载保持采样", 25, 50, ct);

            var lowCmds = activeFans.ToDictionary(f => f.Id, _ => 20f);
            var snapLow = await SetAndWaitFansSettledAsync(lowCmds, activeFans, "收音校验", "回落至 20% 等待转速降稳", 60, ct);
            double lowTotalRpm = activeFans.Sum(f => snapLow.FanRpms.TryGetValue(f.Id, out var r) ? r : 0);

            double lowDb = await SampleAudioHoldWithProgressAsync(5000, "20% 低速保持采样", 70, 98, ct);

            double delta = highDb - lowDb;
            bool passed = delta >= 2.0;
            _log.Info("Preflight", $"收音校验完成: 100%={highDb:F1} dBFS(A) (总 {fullTotalRpm:F0} RPM), 20%={lowDb:F1} dBFS(A) (总 {lowTotalRpm:F0} RPM), Delta={delta:F1} dBA, Passed={passed}");

            Emit("收音校验", passed ? $"校验通过 (+{delta:F1} dBA)" : $"变化偏弱 (+{delta:F1} dBA)", 100, snapLow, passed ? "通过" : "偏弱");

            return new PreflightAudioResult
            {
                Passed = passed,
                LowSpeedDbfsA = Math.Round(lowDb, 1),
                HighSpeedDbfsA = Math.Round(highDb, 1),
                StepDeltaDb = Math.Round(delta, 1),
                Message = passed
                    ? $"校验通过：100% 满载 ({highDb:F1} dBFS / {fullTotalRpm:F0} RPM) 与 20% 低速 ({lowDb:F1} dBFS / {lowTotalRpm:F0} RPM) 声压差 +{delta:F1} dBA。"
                    : $"校验未达预期：100% ({highDb:F1} dBFS / {fullTotalRpm:F0} RPM) 与 20% ({lowDb:F1} dBFS / {lowTotalRpm:F0} RPM) 仅差 {delta:F1} dBA。请确认麦克风靠近机箱或未触发系统降噪。"
            };
        }
        finally
        {
            await _hw.RestoreDefaultsAsync();
        }
    }

    /// <summary>
    /// Full 3-stage pipeline convenience wrapper (chains Stage 1 -> Stage 2 -> Stage 3 seamlessly).
    /// </summary>
    public async Task<CalibrationProfile> RunFullCalibrationAsync(
        CalibrationSpeedMode speedMode,
        string? fanControlBaseConfigPath,
        CancellationToken ct)
    {
        var profile = await RunStage1AcousticSweepAsync(speedMode, fanControlBaseConfigPath, ct);
        await RunStage2ThermalIdAsync(profile, ct);
        await RunStage3TransientAsync(profile, ct);
        return profile;
    }

    /// <summary>
    /// Applies user drag-and-drop chassis placements to both live hardware channels and saved Stage 1 profile.
    /// Any channel placed in FanPlacement.Pump is locked at 100% for Stage 2 thermal safety.
    /// </summary>
    public static void ApplyUserPlacements(
        IHardwareBackend hw,
        CalibrationProfile? profile,
        IReadOnlyDictionary<string, FanPlacement> placements,
        AppLogger? log = null)
    {
        log ??= AppLogger.Shared;
        foreach (var (fanId, placement) in placements)
        {
            var hwFan = hw.GetFans().FirstOrDefault(f => f.Id.Equals(fanId, StringComparison.OrdinalIgnoreCase));
            var acFan = profile?.FanAcoustics.FirstOrDefault(a => a.FanId.Equals(fanId, StringComparison.OrdinalIgnoreCase));

            if (hwFan != null)
            {
                hwFan.Placement = placement;
                if (placement == FanPlacement.Pump)
                {
                    hwFan.Role = FanRole.Pump;
                    hwFan.IsLocked = true;
                    hwFan.LockReason = "已归位至水泵区并锁定 100%";
                }
                else if (placement == FanPlacement.Gpu)
                {
                    hwFan.Role = FanRole.GpuFan;
                    hwFan.IsLocked = false;
                    hwFan.LockReason = null;
                }
                else if (placement != FanPlacement.Unassigned)
                {
                    hwFan.Role = FanRole.CaseOrRadiator;
                    hwFan.IsLocked = false;
                    hwFan.LockReason = null;
                }

                hwFan.Name = FormatPlacementFriendlyName(hwFan.Name, placement);
            }

            if (acFan != null)
            {
                acFan.Placement = placement;
                if (placement == FanPlacement.Pump)
                {
                    acFan.Role = FanRole.Pump;
                    acFan.IsLocked = true;
                }
                else if (placement == FanPlacement.Gpu)
                {
                    acFan.Role = FanRole.GpuFan;
                    acFan.IsLocked = false;
                }
                else if (placement != FanPlacement.Unassigned)
                {
                    acFan.Role = FanRole.CaseOrRadiator;
                    acFan.IsLocked = false;
                }

                acFan.FanName = hwFan?.Name ?? FormatPlacementFriendlyName(acFan.FanName, placement);
            }

            log.Info("Placement", $"风扇定位更新: {hwFan?.Name ?? fanId} -> {placement} (Locked={hwFan?.IsLocked})");
        }
    }

    private static string FormatPlacementFriendlyName(string rawName, FanPlacement placement)
    {
        if (placement == FanPlacement.Unassigned) return rawName;
        string prefix = placement switch
        {
            FanPlacement.Top => "顶部",
            FanPlacement.Front => "前部",
            FanPlacement.Rear => "背部",
            FanPlacement.Bottom => "底部",
            FanPlacement.Gpu => "显卡",
            FanPlacement.Pump => "水泵",
            _ => ""
        };
        if (string.IsNullOrEmpty(prefix)) return rawName;

        // Strip any prior placement tag like "[顶部] " so repeated drags stay clean
        var cleaned = rawName;
        foreach (var tag in new[] { "顶部", "前部", "背部", "底部", "显卡", "水泵" })
        {
            if (cleaned.StartsWith($"[{tag}] ")) cleaned = cleaned[(tag.Length + 3)..];
        }
        if (cleaned.Contains(prefix, StringComparison.OrdinalIgnoreCase)) return cleaned;
        return $"[{prefix}] {cleaned}";
    }

    /// <summary>
    /// STAGE 3-1: RPM-settled per-fan acoustic sweep + acoustic water-pump fingerprint detection.
    /// Restores fan defaults when finished so the user can review results and drag-assign chassis positions calmly.
    /// </summary>
    public async Task<CalibrationProfile> RunStage1AcousticSweepAsync(
        CalibrationSpeedMode speedMode,
        string? fanControlBaseConfigPath,
        CancellationToken ct)
    {
        _currentStageIndex = 1;
        _userAnnoyanceMarks.Clear();
        _hasAmbientBaseline = false;
        _ambientDbfsA = -55.0;
        var allFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable).ToList();
        var controllableFans = allFans.Where(f => !f.IsLocked && !f.IsReadOnlyObservation).ToList();
        var readOnlyFans = allFans.Where(f => !f.IsLocked && f.IsReadOnlyObservation).ToList();

        _log.Info("Calibration", $"启动阶段 3-1 声学扫频: Mode={speedMode}, 可控风扇={controllableFans.Count}, 锁定水泵={allFans.Count(f => f.IsLocked)}");

        var profile = new CalibrationProfile
        {
            CreatedAtUtc = DateTime.UtcNow,
            CompletedStage = 0,
            SpeedMode = speedMode,
            BackendUsed = _hw.Mode,
            UsedMicrophone = _hw.Mode == ControlBackendMode.Simulated || (_audio != null && _audio.IsConnected),
            AudioSourceName = _audio?.SourceName ?? (_hw.Mode == ControlBackendMode.Simulated ? "内置声学仿真源" : "无麦经验估算"),
            FanControlBaseConfigPath = fanControlBaseConfigPath
        };

        BindPrimaryTempSensors(profile);

        try
        {
            // ===================== STAGE 1: RPM-SETTLED ACOUSTIC SWEEP =====================
            var initialSnap = ReadAugmentedSnapshot(double.NaN);
            var initialRpms = controllableFans.ToDictionary(
                f => f.Id,
                f => initialSnap.FanRpms.TryGetValue(f.Id, out var r) && r > 0 ? r : (double)f.CurrentRpm);

            var floorCommands = controllableFans.ToDictionary(f => f.Id, f => f.Role == FanRole.GpuFan ? 0f : 20f);
            var idleSnap = floorCommands.Count > 0
                ? await SetAndWaitFansSettledAsync(floorCommands, controllableFans, "阶段 1/3 · 声学扫频", "等待全部风扇降至底速基准", 8, ct, stage1IdleCpuGuardC: 76f)
                : ReadAugmentedSnapshot(double.NaN);

            // Out-of-box anti-stall protection: if a motherboard channel (e.g. an unlabeled AIO water pump!)
            // was spinning at >=500 RPM before calibration and stalls to 0 RPM at 20% floor, bump its floor
            // up until it spins so coolant / critical airflow never stalls while sweeping other fans!
            if (!_fastSimulationTiming && _hw.Mode != ControlBackendMode.Simulated)
            {
                var stalledNonGpu = controllableFans
                    .Where(f => f.Role != FanRole.GpuFan &&
                                initialRpms.TryGetValue(f.Id, out var initRpm) && initRpm >= 500 &&
                                (idleSnap.FanRpms.TryGetValue(f.Id, out var curRpm) ? curRpm : 0) < 250)
                    .ToList();

                foreach (var stFan in stalledNonGpu)
                {
                    foreach (var bumpPct in new[] { 45f, 65f, 85f, 100f })
                    {
                        floorCommands[stFan.Id] = bumpPct;
                        _log.Warn("PumpGuard", $"通道 [{stFan.Name}] 在底速下停转 (原 {initialRpms[stFan.Id]:F0} RPM -> 0 RPM)，防停转保护将其底速抬升至 {bumpPct:F0}%");
                        idleSnap = await SetAndWaitFansSettledAsync(
                            floorCommands, new List<FanControlChannel> { stFan },
                            "阶段 1/3 · 声学扫频", $"[{stFan.Name}] 防停转抬升至 {bumpPct:F0}%", 10, ct, stage1IdleCpuGuardC: 76f);
                        double newRpm = idleSnap.FanRpms.TryGetValue(stFan.Id, out var nr) ? nr : 0;
                        if (newRpm >= 300) break;
                    }
                }
            }

            profile.BaseCpuIdleC = Math.Round(idleSnap.CpuTempC, 1);
            profile.BaseGpuIdleC = Math.Round(idleSnap.GpuTempC, 1);
            profile.IdleCpuPowerW = Math.Round(idleSnap.CpuPowerW, 1);
            profile.IdleGpuPowerW = Math.Round(idleSnap.GpuPowerW, 1);
            profile.IdleBoardTemps = CaptureBoardTemps(idleSnap);
            float stage1IdleCpuGuardC = Math.Clamp((float)profile.BaseCpuIdleC + 26f, 72f, 80f);

            Emit("阶段 1/3 · 声学扫频", "正在采集房间环境底噪...", 14, idleSnap, "底噪采集中");
            profile.AmbientDbfsA = Math.Round(await SampleAudioOnlyDbfsAsync(2400, "采集环境底噪", 14, ct), 2);
            _ambientDbfsA = profile.AmbientDbfsA;
            _hasAmbientBaseline = true;
            _log.Info("Calibration", $"待机基准: Ambient={profile.AmbientDbfsA:F1} dBFS(A), CPU={profile.BaseCpuIdleC}°C ({profile.IdleCpuPowerW:F1}W), GPU={profile.BaseGpuIdleC}°C ({profile.IdleGpuPowerW:F1}W), 阶段1空载温控红线={stage1IdleCpuGuardC:F0}°C");

            foreach (var locked in allFans.Where(f => f.IsLocked))
            {
                profile.FanAcoustics.Add(new FanAcousticProfile
                {
                    FanId = locked.Id,
                    FanControlId = locked.FanControlId,
                    FanName = locked.Name,
                    Role = locked.Role,
                    Placement = locked.Role == FanRole.Pump ? FanPlacement.Pump : locked.Placement,
                    IsLocked = true,
                    SuspectedPump = locked.Role == FanRole.Pump,
                    SuspectedPumpReason = locked.LockReason,
                    ForceApply = locked.ForceApply,
                    ExistingCurveName = locked.ExistingCurveName
                });
            }

            foreach (var ro in readOnlyFans)
            {
                profile.FanAcoustics.Add(BuildReadOnlyFallbackProfile(ro));
            }

            double[] sweepSteps = speedMode == CalibrationSpeedMode.Fast
                ? new double[] { 0, 20, 35, 50, 65, 80, 100 }
                : new double[] { 0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100 };

            for (int fIdx = 0; fIdx < controllableFans.Count; fIdx++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = controllableFans[fIdx];
                _currentlySweepingFanId = fan.Id;
                _currentlySweepingFanName = fan.Name;
                _log.Info("Stage1", $"开始单扇扫频 [{fan.Name}] ({sweepSteps.Length} 档，每档按 RPM 闭环判稳)");

                var preFanSnap = ReadAugmentedSnapshot(_ambientDbfsA);
                double cpuBeforeFan = preFanSnap.CpuTempC;
                bool detectedAsPump = false;

                var ac = new FanAcousticProfile
                {
                    FanId = fan.Id,
                    FanControlId = fan.FanControlId,
                    FanName = fan.Name,
                    Role = fan.Role,
                    Placement = fan.Role == FanRole.GpuFan ? FanPlacement.Gpu : fan.Placement,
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
                    double stagePct = 15.0 + 82.0 * ((fIdx + (sIdx + 0.5) / sweepSteps.Length) / Math.Max(1, controllableFans.Count));

                    // Closed-loop RPM settling on THIS fan before sampling its acoustic level!
                    var settledSnap = await SetAndWaitFansSettledAsync(
                        cmd, new List<FanControlChannel> { fan },
                        "阶段 1/3 · 声学扫频", $"正在扫频 [{fan.Name}] {pct:F0}%", stagePct, ct,
                        stage1IdleCpuGuardC: _fastSimulationTiming ? null : stage1IdleCpuGuardC);

                    double rpm = settledSnap.FanRpms.TryGetValue(fan.Id, out var r) ? r : 0;

                    // Thermal-physics out-of-box AIO Water Pump auto-detection:
                    bool idleCpuRunaway = !_fastSimulationTiming &&
                                          _hw.Mode != ControlBackendMode.Simulated &&
                                          fan.Role != FanRole.GpuFan &&
                                          pct <= 30 &&
                                          (settledSnap.CpuTempC >= stage1IdleCpuGuardC ||
                                           (rpm < 350 && settledSnap.CpuTempC - cpuBeforeFan >= 12.0));

                    if (idleCpuRunaway)
                    {
                        detectedAsPump = true;
                        fan.Role = FanRole.Pump;
                        fan.Placement = FanPlacement.Pump;
                        fan.IsLocked = true;
                        fan.LockReason = $"空载温升识别：降速至 {pct:F0}% ({rpm:F0} RPM) 时 CPU 升至 {settledSnap.CpuTempC:F1}°C，已锁定水泵 100%";
                        floorCommands[fan.Id] = 100f;

                        _log.Warn("PumpGuard", $"空载温升自动识别水泵 [{fan.Name}]！立即拉回 100% 并锁定保护！");

                        var rescueCmds = new Dictionary<string, float>(floorCommands);
                        foreach (var other in controllableFans.Where(o => o.Role != FanRole.GpuFan && o.Id != fan.Id))
                            rescueCmds[other.Id] = Math.Max(rescueCmds.GetValueOrDefault(other.Id, 20f), 65f);
                        await _hw.SetAllFanSpeedsAsync(rescueCmds, ct);

                        var coolSw = Stopwatch.StartNew();
                        while (coolSw.ElapsedMilliseconds < 15000)
                        {
                            ct.ThrowIfCancellationRequested();
                            await Task.Delay(800, ct);
                            var cs = ReadAugmentedSnapshot(_ambientDbfsA);
                            Emit("阶段 1/3 · 声学扫频", $"水泵自动保护已触发：[{fan.Name}] 锁定 100%，降温中...", stagePct, cs, "水泵保护降温");
                            if (cs.CpuTempC <= Math.Max(56f, (float)profile.BaseCpuIdleC + 10f)) break;
                        }

                        await _hw.SetAllFanSpeedsAsync(floorCommands, ct);
                        await DelayScaledAsync(2000, ct);

                        profile.FanAcoustics.Add(new FanAcousticProfile
                        {
                            FanId = fan.Id,
                            FanControlId = fan.FanControlId,
                            FanName = fan.Name,
                            Role = FanRole.Pump,
                            Placement = FanPlacement.Pump,
                            IsLocked = true,
                            SuspectedPump = true,
                            SuspectedPumpReason = fan.LockReason,
                            ForceApply = fan.ForceApply,
                            ExistingCurveName = fan.ExistingCurveName
                        });
                        break;
                    }

                    var (avgDb, peakHz, tonality) = await SampleAudioWindowOnlyAsync(950, ct);
                    CheckWatchdogOrThrow(settledSnap);

                    double deltaDba = profile.UsedMicrophone
                        ? Math.Max(0, avgDb - profile.AmbientDbfsA)
                        : EstimateRelativeDbaFromRpm(rpm, fan.Role);

                    bool isResonant = profile.UsedMicrophone && tonality >= 8.0 && deltaDba >= 1.5;

                    ac.Points.Add(new AcousticPoint
                    {
                        CommandPercent = pct,
                        Rpm = Math.Round(rpm, 0),
                        RawDbfsA = Math.Round(avgDb, 2),
                        RelativeDba = Math.Round(deltaDba, 2),
                        PeakHz = Math.Round(peakHz, 1),
                        TonalityDb = Math.Round(tonality, 2),
                        IsResonant = isResonant
                    });

                    settledSnap.AudioDbfsA = Math.Round(avgDb, 2);
                    settledSnap.AudioDeltaDba = Math.Round(deltaDba, 2);
                    settledSnap.AudioPeakHz = Math.Round(peakHz, 1);
                    settledSnap.AudioTonalityDb = Math.Round(tonality, 2);

                    _log.Info("Stage1", $"  [{fan.Name}] {pct:F0}% ({rpm:F0} RPM): {avgDb:F1} dBFS(A), +{deltaDba:F1} dBA, Peak={peakHz:F0}Hz (Ton={tonality:F1}dB)");

                    Emit("阶段 1/3 · 声学扫频",
                        $"正在扫频 [{fan.Name}] {pct:F0}%",
                        stagePct, settledSnap, $"扫频 {sIdx + 1}/{sweepSteps.Length}");
                }

                if (detectedAsPump) continue;

                // CRITICAL: Wait for THIS fan to truly spin all the way back down to floor BEFORE sweeping the next fan!
                await SetAndWaitFansSettledAsync(
                    floorCommands, new List<FanControlChannel> { fan },
                    "阶段 1/3 · 声学扫频", $"[{fan.Name}] 降回底速清场等待...",
                    15.0 + 82.0 * ((fIdx + 1.0) / Math.Max(1, controllableFans.Count)), ct,
                    stage1IdleCpuGuardC: _fastSimulationTiming ? null : stage1IdleCpuGuardC);

                AnalyzeStartStopAndResonance(ac);
                if (_userAnnoyanceMarks.TryGetValue(fan.Id, out var mark))
                    ac.UserAnnoyancePercent = mark;

                double minRpm = ac.Points.Min(p => p.Rpm);
                double maxRpm = ac.Points.Max(p => p.Rpm);
                double maxDba = ac.Points.Max(p => p.RelativeDba);
                double minRawDb = ac.Points.Min(p => p.RawDbfsA);
                double maxRawDb = ac.Points.Max(p => p.RawDbfsA);
                ac.RpmSpan = Math.Round(maxRpm - minRpm, 0);
                ac.MaxDeltaDba = Math.Round(maxDba, 2);

                // Acoustic Fingerprint Water Pump Auto-Detection:
                // Huge RPM swing (>=1000 RPM) with near-zero acoustic rise (<2.5 dBA & raw span <4.5 dB)
                // => submerged AIO water pump impeller! Auto-assign to Pump slot & lock 100% (user can still override by dragging!).
                bool acousticPumpMatch = profile.UsedMicrophone &&
                                         fan.Role != FanRole.GpuFan &&
                                         ac.RpmSpan >= 1000 &&
                                         ac.MaxDeltaDba < 2.5 &&
                                         (maxRawDb - minRawDb) < 5.5;
                if (acousticPumpMatch)
                {
                    ac.SuspectedPump = true;
                    ac.SuspectedPumpReason = $"声学指纹识别：转速跨度 {ac.RpmSpan:F0} RPM 但增噪仅 +{ac.MaxDeltaDba:F1} dBA";
                    ac.Role = FanRole.Pump;
                    ac.Placement = FanPlacement.Pump;
                    ac.IsLocked = true;
                    fan.Role = FanRole.Pump;
                    fan.Placement = FanPlacement.Pump;
                    fan.IsLocked = true;
                    fan.LockReason = ac.SuspectedPumpReason;
                    floorCommands[fan.Id] = 100f;
                    _log.Warn("PumpGuard", $"声学指纹自动识别水泵 [{fan.Name}]: ΔRPM={ac.RpmSpan:F0}, MaxΔdBA=+{ac.MaxDeltaDba:F1} dBA -> 自动归入水泵位并锁定 100%！");
                }

                _log.Info("Stage1", $"完成 [{fan.Name}]: Start={ac.StartPercent}%, RPM=[{minRpm:F0}..{maxRpm:F0}], MaxΔdBA=+{ac.MaxDeltaDba:F1}, Pump={ac.SuspectedPump}, Resonances={ac.ResonanceBands.Count}");
                profile.FanAcoustics.Add(ac);
            }

            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;
            profile.CompletedStage = 1;
            Emit("阶段 1/3 · 声学扫频", "阶段 1 完成，请确认风扇定位与水泵锁定后进入下一步", 100, ReadAugmentedSnapshot(_ambientDbfsA), "等待用户确认");
            return profile;
        }
        finally
        {
            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;
            StartLoad(0f, 0f);
            await _hw.RestoreDefaultsAsync();
        }
    }

    /// <summary>
    /// STAGE 3-2: Power-gated full-wattage CPU (AVX2/FMA) + GPU (FurMark 2) burn-in, per-fan sensitivity, and dual-load check.
    /// Pins all confirmed/locked water pumps at 100% throughout the thermal test!
    /// </summary>
    public async Task<CalibrationProfile> RunStage2ThermalIdAsync(
        CalibrationProfile profile,
        CancellationToken ct)
    {
        _currentStageIndex = 2;
        _ambientDbfsA = profile.AmbientDbfsA;
        _hasAmbientBaseline = true;
        profile.ThermalSteps.Clear();
        profile.FanSensitivities.Clear();
        profile.CpuThrottleCurve.Clear();
        profile.GpuThrottleCurve.Clear();
        profile.BoardSensorRoles.Clear();

        var allFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable).ToList();
        var pumpFans = allFans.Where(f => f.IsLocked && f.Role == FanRole.Pump).ToList();
        var controllableFans = allFans.Where(f => !f.IsLocked && !f.IsReadOnlyObservation).ToList();
        var readOnlyFans = allFans.Where(f => !f.IsLocked && f.IsReadOnlyObservation).ToList();

        _log.Info("Calibration", $"启动阶段 3-2 烤机与散热测算: Mode={profile.SpeedMode}, CPU引擎=[{_cpuStress.Name}], GPU引擎=[{_gpuStress.Name}], 可控风扇={controllableFans.Count}, 100%锁定水泵={pumpFans.Count}");

        // Helper that always merges 100% pin for every locked water pump into any command map!
        Dictionary<string, float> WithPumpPins(Dictionary<string, float> cmds)
        {
            var merged = new Dictionary<string, float>(cmds, StringComparer.OrdinalIgnoreCase);
            foreach (var p in pumpFans) merged[p.Id] = 100f;
            return merged;
        }

        try
        {
            bool useFastExtrap = profile.SpeedMode == CalibrationSpeedMode.Fast;
            double minDwell = _fastSimulationTiming ? 1.0 : (useFastExtrap ? 22.0 : 28.0);
            double maxDwell = _fastSimulationTiming ? 2.6 : (useFastExtrap ? 65.0 : 150.0);
            double steadyWindow = _fastSimulationTiming ? 0.8 : 18.0;

            var midCmds = WithPumpPins(controllableFans.ToDictionary(f => f.Id, _ => 45f));
            var initWatch = controllableFans.Concat(pumpFans).ToList();
            if (midCmds.Count > 0)
                await SetAndWaitFansSettledAsync(midCmds, initWatch, "阶段 2/3 · 散热与掉频", "水泵全速锁定 100%，风扇切至 45% 基准", 5, ct);

            // 2A. CPU Full-Power Burn + Power Gate + Heat Soak
            Emit("阶段 2/3 · 散热与掉频", $"启动 CPU 烤机 [{_cpuStress.Name}]，校验功耗拉升...", 8, conv: "CPU功耗校验中");
            StartLoad(cpu: 1.0f, gpu: 0f);
            await WaitForPowerGateAsync(isGpu: false, idlePowerW: profile.IdleCpuPowerW, minRiseW: 25.0, minAbsW: 50.0, progressPct: 10, ct);

            var cpuBase = await WaitAdaptiveThermalStepAsync(
                "CPU 满载基准 (45%)", "CPU", midCmds, controllableFans, trackGpu: false,
                useFastExtrap, minDwell, maxDwell, steadyWindow, profile.AmbientDbfsA, 12, 24, ct);
            profile.ThermalSteps.Add(cpuBase);
            profile.BaseCpuLoadBaselineC = cpuBase.EquilibriumCpuTempC;
            profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, cpuBase.AvgCpuClockMhz);
            var cpuLoadBoardTemps = CaptureBoardTemps(ReadAugmentedSnapshot(profile.AmbientDbfsA));

            var lowCmds = WithPumpPins(controllableFans.ToDictionary(f => f.Id, f => Math.Max(25f, (float)(profile.FanAcoustics.FirstOrDefault(a => a.FanId == f.Id)?.MinEffectivePercent ?? 25))));
            var cpuLow = await WaitAdaptiveThermalStepAsync(
                "CPU 低速掉频摸底", "CPU", lowCmds, controllableFans, trackGpu: false,
                useFastExtrap, minDwell * 0.85, maxDwell * 0.85, steadyWindow, profile.AmbientDbfsA, 24, 33, ct, isLowSpeedProbe: true);
            profile.ThermalSteps.Add(cpuLow);

            var cpuPerFanDelta = new Dictionary<string, (double CpuEquivDegPer10, double VrmDegPer10, double Tau)>();
            for (int i = 0; i < controllableFans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = controllableFans[i];
                _currentlySweepingFanId = fan.Id;
                _currentlySweepingFanName = fan.Name;
                var perturb = new Dictionary<string, float>(midCmds) { [fan.Id] = 85f };
                double pStart = 33 + 20.0 * i / Math.Max(1, controllableFans.Count);
                double pEnd = 33 + 20.0 * (i + 1) / Math.Max(1, controllableFans.Count);
                var rec = await WaitAdaptiveThermalStepAsync(
                    $"CPU 灵敏度 [{fan.Name}] 85%", "CPU", perturb, new List<FanControlChannel> { fan }, trackGpu: false,
                    useFastExtrap, minDwell * 0.8, maxDwell * 0.8, steadyWindow, profile.AmbientDbfsA, pStart, pEnd, ct);
                profile.ThermalSteps.Add(rec);
                profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, rec.AvgCpuClockMhz);

                double equivCoolPer10 = ComputePowerNormalizedCoolingPer10Pct(
                    baseTemp: cpuBase.EquilibriumCpuTempC, basePower: cpuBase.AvgCpuPowerW, baseClock: cpuBase.AvgCpuClockMhz,
                    testTemp: rec.EquilibriumCpuTempC, testPower: rec.AvgCpuPowerW, testClock: rec.AvgCpuClockMhz,
                    ambientRef: Math.Max(25.0, profile.BaseCpuIdleC - 8.0), stepPct: 40.0);

                double vrmCoolPer10 = (cpuBase.EquilibriumVrmTempC - rec.EquilibriumVrmTempC) / 4.0;
                cpuPerFanDelta[fan.Id] = (equivCoolPer10, vrmCoolPer10, rec.TimeConstantSec);
                _log.Info("Stage2", $"CPU 灵敏度 [{fan.Name}]: ΔT={cpuBase.EquilibriumCpuTempC - rec.EquilibriumCpuTempC:F2}°C, 功耗 {cpuBase.AvgCpuPowerW:F0}W→{rec.AvgCpuPowerW:F0}W, 频率 {cpuBase.AvgCpuClockMhz:F0}→{rec.AvgCpuClockMhz:F0}MHz => 等效降温 {equivCoolPer10:F2}°C/10%");
            }
            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;

            StartLoad(cpu: 0f, gpu: 0f);
            await DelayScaledAsync(2000, ct);

            // 2B. GPU Full-Power Burn (FurMark 2 CLI) + Power Gate + Heat Soak
            Emit("阶段 2/3 · 散热与掉频", $"启动 GPU 烤机 [{_gpuStress.Name}]，校验显卡功耗拉升...", 55, conv: "GPU功耗校验中");
            StartLoad(cpu: 0f, gpu: 1.0f);
            await WaitForPowerGateAsync(isGpu: true, idlePowerW: profile.IdleGpuPowerW, minRiseW: 50.0, minAbsW: 90.0, progressPct: 57, ct);

            var gpuBase = await WaitAdaptiveThermalStepAsync(
                "GPU 满载基准 (45%)", "GPU", midCmds, controllableFans, trackGpu: true,
                useFastExtrap, minDwell, maxDwell, steadyWindow, profile.AmbientDbfsA, 58, 68, ct);
            profile.ThermalSteps.Add(gpuBase);
            profile.BaseGpuLoadBaselineC = gpuBase.EquilibriumGpuTempC;
            profile.PeakGpuClockMhz = Math.Max(profile.PeakGpuClockMhz, gpuBase.AvgGpuClockMhz);
            var gpuLoadBoardTemps = CaptureBoardTemps(ReadAugmentedSnapshot(profile.AmbientDbfsA));

            var gpuLowCmds = WithPumpPins(controllableFans.ToDictionary(f => f.Id, f =>
            {
                float minEff = (float)(profile.FanAcoustics.FirstOrDefault(a => a.FanId == f.Id)?.MinEffectivePercent ?? 25);
                return f.Role == FanRole.GpuFan ? Math.Max(32f, minEff) : Math.Max(25f, minEff);
            }));
            var gpuLow = await WaitAdaptiveThermalStepAsync(
                "GPU 低速掉频摸底", "GPU", gpuLowCmds, controllableFans, trackGpu: true,
                useFastExtrap, minDwell * 0.85, maxDwell * 0.85, steadyWindow, profile.AmbientDbfsA, 68, 74, ct, isLowSpeedProbe: true);
            profile.ThermalSteps.Add(gpuLow);

            var gpuPerFanDelta = new Dictionary<string, (double GpuEquivDegPer10, double Tau)>();
            for (int i = 0; i < controllableFans.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = controllableFans[i];
                _currentlySweepingFanId = fan.Id;
                _currentlySweepingFanName = fan.Name;
                var perturb = new Dictionary<string, float>(midCmds) { [fan.Id] = 85f };
                double pStart = 74 + 16.0 * i / Math.Max(1, controllableFans.Count);
                double pEnd = 74 + 16.0 * (i + 1) / Math.Max(1, controllableFans.Count);
                var rec = await WaitAdaptiveThermalStepAsync(
                    $"GPU 灵敏度 [{fan.Name}] 85%", "GPU", perturb, new List<FanControlChannel> { fan }, trackGpu: true,
                    useFastExtrap, minDwell * 0.8, maxDwell * 0.8, steadyWindow, profile.AmbientDbfsA, pStart, pEnd, ct);
                profile.ThermalSteps.Add(rec);
                profile.PeakGpuClockMhz = Math.Max(profile.PeakGpuClockMhz, rec.AvgGpuClockMhz);

                double baseComposite = Math.Max(gpuBase.EquilibriumGpuTempC, gpuBase.EquilibriumGpuHotspotC - 14.0);
                double testComposite = Math.Max(rec.EquilibriumGpuTempC, rec.EquilibriumGpuHotspotC - 14.0);
                double gpuCoolPer10 = ComputePowerNormalizedCoolingPer10Pct(
                    baseTemp: baseComposite, basePower: gpuBase.AvgGpuPowerW, baseClock: gpuBase.AvgGpuClockMhz,
                    testTemp: testComposite, testPower: rec.AvgGpuPowerW, testClock: rec.AvgGpuClockMhz,
                    ambientRef: Math.Max(25.0, profile.BaseGpuIdleC - 8.0), stepPct: 40.0);

                gpuPerFanDelta[fan.Id] = (gpuCoolPer10, rec.TimeConstantSec);
                _log.Info("Stage2", $"GPU 灵敏度 [{fan.Name}]: Core {gpuBase.EquilibriumGpuTempC:F1}→{rec.EquilibriumGpuTempC:F1}°C, Hot {gpuBase.EquilibriumGpuHotspotC:F1}→{rec.EquilibriumGpuHotspotC:F1}°C, 功耗 {gpuBase.AvgGpuPowerW:F0}→{rec.AvgGpuPowerW:F0}W => 等效降温 {gpuCoolPer10:F2}°C/10%");
            }
            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;

            // 2C. Dual-load cross-coupling verification
            Emit("阶段 2/3 · 散热与掉频", "CPU + GPU 双载积热校验...", 91, conv: "双烤校验中");
            StartLoad(cpu: 0.80f, gpu: 1.0f);
            var dualCmds = WithPumpPins(controllableFans.ToDictionary(f => f.Id, _ => 60f));
            var dualStep = await WaitAdaptiveThermalStepAsync(
                "双载积热校验 (60%)", "Dual", dualCmds, controllableFans, trackGpu: false,
                true, minDwell * 0.75, maxDwell * 0.7, steadyWindow, profile.AmbientDbfsA, 91, 98, ct);
            profile.ThermalSteps.Add(dualStep);
            var dualBoardTemps = CaptureBoardTemps(ReadAugmentedSnapshot(profile.AmbientDbfsA));

            profile.DualLoadCpuPenaltyC = Math.Clamp(dualStep.EquilibriumCpuTempC - cpuBase.EquilibriumCpuTempC + 2.0, 0.5, 12.0);
            profile.DualLoadGpuPenaltyC = Math.Clamp(dualStep.EquilibriumGpuTempC - gpuBase.EquilibriumGpuTempC + 1.5, 0.5, 10.0);

            StartLoad(cpu: 0f, gpu: 0f);

            LogBoardSensorCorrelation(profile, profile.IdleBoardTemps, cpuLoadBoardTemps, gpuLoadBoardTemps, dualBoardTemps);

            var allAnalyzedFans = controllableFans.Concat(readOnlyFans).ToList();
            BuildSensitivityAndThrottleModels(profile, allAnalyzedFans, cpuPerFanDelta, gpuPerFanDelta);

            profile.CompletedStage = Math.Max(profile.CompletedStage, 2);
            Emit("阶段 2/3 · 散热与掉频", "阶段 2 完成，请查看散热耦合报告后进入下一步", 100, ReadAugmentedSnapshot(_ambientDbfsA), "等待用户确认");
            return profile;
        }
        finally
        {
            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;
            StartLoad(0f, 0f);
            await _hw.RestoreDefaultsAsync();
        }
    }

    /// <summary>
    /// STAGE 3-3: Short burst-pulse transient profiling to calibrate hysteresis and response delays.
    /// </summary>
    public async Task<CalibrationProfile> RunStage3TransientAsync(
        CalibrationProfile profile,
        CancellationToken ct)
    {
        _currentStageIndex = 3;
        _ambientDbfsA = profile.AmbientDbfsA;
        _hasAmbientBaseline = true;

        var allFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable).ToList();
        var pumpFans = allFans.Where(f => f.IsLocked && f.Role == FanRole.Pump).ToList();
        var controllableFans = allFans.Where(f => !f.IsLocked && !f.IsReadOnlyObservation).ToList();

        _log.Info("Calibration", "启动阶段 3-3 短脉冲波动与延时测绘...");
        try
        {
            if (pumpFans.Count > 0)
            {
                await _hw.SetAllFanSpeedsAsync(pumpFans.ToDictionary(p => p.Id, _ => 100f), ct);
            }

            Emit("阶段 3/3 · 波动与延时", "短脉冲波动测绘中...", 25, conv: "瞬态测绘中");
            profile.DynamicProfile = await RunTransientPulseTestAsync(controllableFans, profile, ct);
            profile.CompletedStage = 3;

            _log.Info("Calibration", "全部三阶段标定圆满完成！");
            Emit("阶段 3/3 · 波动与延时", "阶段 3 完成，已生成最优曲线模型", 100, ReadAugmentedSnapshot(_ambientDbfsA), "已完成");
            return profile;
        }
        finally
        {
            StartLoad(0f, 0f);
            await _hw.RestoreDefaultsAsync();
        }
    }

    /// <summary>
    /// Core closed-loop fan actuator: sets target PWM commands and waits until EVERY watched fan's
    /// real RPM tach stabilizes (3 consecutive readings within max(25 RPM, 2.2%) after moving in expected direction).
    /// Eliminates fan rotational inertia contamination across all stages!
    /// </summary>
    private async Task<TelemetrySnapshot> SetAndWaitFansSettledAsync(
        Dictionary<string, float> commands,
        List<FanControlChannel> watchedFans,
        string stage,
        string statusPrefix,
        double progressPct,
        CancellationToken ct,
        float? stage1IdleCpuGuardC = null)
    {
        double ambRef = _hasAmbientBaseline ? _ambientDbfsA : double.NaN;
        var beforeSnap = ReadAugmentedSnapshot(ambRef);
        var prevCmds = watchedFans.ToDictionary(f => f.Id, f => f.CurrentPercent);
        var startRpms = watchedFans.ToDictionary(f => f.Id, f => beforeSnap.FanRpms.TryGetValue(f.Id, out var r) ? r : f.CurrentRpm);

        await _hw.SetAllFanSpeedsAsync(commands, ct);

        if (_fastSimulationTiming)
        {
            await Task.Delay(50, ct);
            return ReadAugmentedSnapshot(ambRef);
        }

        // Wait initial PWM + driver response delay
        await Task.Delay(1300, ct);

        bool hasLargeDrop = watchedFans.Any(f =>
            (commands.TryGetValue(f.Id, out var tp) ? tp : f.CurrentPercent) - prevCmds.GetValueOrDefault(f.Id, 50f) <= -40f);
        int maxWaitMs = hasLargeDrop ? 14500 : 9500;

        var sw = Stopwatch.StartNew();
        var history = watchedFans.ToDictionary(f => f.Id, _ => new Queue<double>());
        TelemetrySnapshot snap = ReadAugmentedSnapshot(ambRef);

        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            ct.ThrowIfCancellationRequested();
            snap = ReadAugmentedSnapshot(ambRef);
            CheckWatchdogOrThrow(snap);

            // Early exit to Stage 1 pump rescue guard before CPU gets anywhere near 95°C watchdog!
            if (stage1IdleCpuGuardC.HasValue && snap.CpuTempC >= stage1IdleCpuGuardC.Value)
            {
                _log.Warn("PumpGuard", $"等待转速期间空载 CPU 升至 {snap.CpuTempC:F1}°C (≥ {stage1IdleCpuGuardC.Value:F0}°C)，立即中断等待交由水泵保护接管");
                break;
            }

            bool allSettled = true;
            var statusParts = new List<string>();

            foreach (var f in watchedFans)
            {
                double curRpm = snap.FanRpms.TryGetValue(f.Id, out var r) ? r : 0;
                double targetPct = commands.TryGetValue(f.Id, out var tp) ? tp : f.CurrentPercent;
                double prevPct = prevCmds.TryGetValue(f.Id, out var pp) ? pp : targetPct;
                double startRpm = startRpms.TryGetValue(f.Id, out var sr) ? sr : curRpm;

                var q = history[f.Id];
                q.Enqueue(curRpm);
                while (q.Count > 3) q.Dequeue();

                bool hasMovedOrFlat = true;
                double pctDelta = targetPct - prevPct;
                // If we commanded a large drop (>=25%) and fan was spinning fast, don't accept premature settle before RPM actually begins dropping!
                if (pctDelta <= -25 && startRpm > 800 && curRpm > startRpm * 0.92 && sw.ElapsedMilliseconds < 4500)
                    hasMovedOrFlat = false;
                // Similarly for a large ramp up (>=25%)
                if (pctDelta >= 25 && startRpm < 1800 && curRpm < startRpm + 80 && sw.ElapsedMilliseconds < 4500)
                    hasMovedOrFlat = false;

                bool stableWindow = false;
                if (q.Count >= 3)
                {
                    double minV = q.Min();
                    double maxV = q.Max();
                    double tol = Math.Max(25.0, curRpm * 0.022);
                    stableWindow = (maxV - minV) <= tol;
                }

                bool fanSettled = hasMovedOrFlat && stableWindow;
                if (!fanSettled) allSettled = false;

                statusParts.Add($"{f.Name}:{curRpm:F0}");
            }

            Emit(stage, $"{statusPrefix} ({string.Join(" · ", statusParts.Take(3))} RPM)", progressPct, snap,
                allSettled ? "转速已到位" : $"等转速稳定 {sw.Elapsed.TotalSeconds:F1}s");

            if (allSettled) break;
            await Task.Delay(650, ct);
        }

        var finalLog = string.Join(", ", watchedFans.Select(f =>
        {
            double r = snap.FanRpms.TryGetValue(f.Id, out var v) ? v : 0;
            double tp = commands.TryGetValue(f.Id, out var c) ? c : f.CurrentPercent;
            return $"{f.Name}({tp:F0}%)={r:F0}RPM";
        }));
        _log.Info("RPM", $"转速到位 ({sw.Elapsed.TotalSeconds:F1}s): {finalLog}");
        return snap;
    }

    /// <summary>
    /// Power Gate: confirms real wattage rises significantly above idle and heat-soaks briefly before measuring equilibrium.
    /// </summary>
    private async Task WaitForPowerGateAsync(
        bool isGpu,
        double idlePowerW,
        double minRiseW,
        double minAbsW,
        double progressPct,
        CancellationToken ct)
    {
        if (_fastSimulationTiming)
        {
            await Task.Delay(60, ct);
            return;
        }

        var sw = Stopwatch.StartNew();
        int consecutiveOk = 0;
        double peakW = 0;
        string label = isGpu ? "GPU" : "CPU";

        while (sw.ElapsedMilliseconds < 15000)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(800, ct);
            var snap = ReadAugmentedSnapshot(_hasAmbientBaseline ? _ambientDbfsA : double.NaN);
            CheckWatchdogOrThrow(snap);

            double curW = isGpu ? snap.GpuPowerW : snap.CpuPowerW;
            peakW = Math.Max(peakW, curW);
            bool powerOk = curW >= minAbsW && (curW - idlePowerW >= minRiseW || curW >= minAbsW * 1.4);

            if (powerOk) consecutiveOk++;
            else consecutiveOk = 0;

            Emit("阶段 2/3 · 散热与掉频",
                $"{label} 功耗校验与热浸预热：当前 {curW:F1}W (待机 {idlePowerW:F1}W)",
                progressPct, snap, powerOk ? $"功耗达标 ({curW:F0}W)" : $"拉升中 ({curW:F0}W)");

            if (consecutiveOk >= 4)
            {
                _log.Info("PowerGate", $"{label} 满载功耗门控通过: {idlePowerW:F1}W -> {curW:F1}W (耗时 {sw.Elapsed.TotalSeconds:F1}s)");
                return;
            }
        }

        _log.Warn("PowerGate", $"{label} 功耗门控超时: 待机={idlePowerW:F1}W, 峰值={peakW:F1}W（请检查烤机工具是否正确启动或主板功耗传感器权限）");
    }

    /// <summary>
    /// Computes power-normalized thermal cooling effectiveness (°C per +10% PWM) plus PBO/Boost frequency gain bonus.
    /// Prevents dynamic Boost/PBO wattage scaling from masking a radiator or case fan's true cooling contribution.
    /// </summary>
    private static double ComputePowerNormalizedCoolingPer10Pct(
        double baseTemp, double basePower, double baseClock,
        double testTemp, double testPower, double testClock,
        double ambientRef, double stepPct)
    {
        double rawDrop = baseTemp - testTemp;
        double normalizedDrop = rawDrop;

        if (basePower >= 35.0 && testPower >= 35.0 && baseTemp > ambientRef + 5.0 && testTemp > ambientRef + 5.0)
        {
            double rBase = (baseTemp - ambientRef) / basePower;
            double rTest = (testTemp - ambientRef) / testPower;
            // Convert thermal-resistance drop (dR in °C/W) back to equivalent °C at baseline power
            double rDropEquiv = (rBase - rTest) * basePower;
            normalizedDrop = Math.Max(rawDrop, rDropEquiv);
        }

        // If higher fan speed let CPU/GPU hold higher Boost MHz at similar temp, credit ~1°C per +60 MHz retained
        double clockBonus = Math.Max(0, (testClock - baseClock) / 60.0);
        return (normalizedDrop + clockBonus * 0.6) / (stepPct / 10.0);
    }

    private Dictionary<string, double> CaptureBoardTemps(TelemetrySnapshot snap)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _hw.GetTempSensors().Where(s => s.Category == TempSensorCategory.VrmOrBoard))
        {
            if (snap.Temperatures.TryGetValue(t.Id, out var v) && v >= 10 && v <= 120)
                map[$"{t.Name} ({t.Id})"] = v;
        }
        return map;
    }

    private void LogBoardSensorCorrelation(
        CalibrationProfile profile,
        Dictionary<string, double> idle,
        Dictionary<string, double> cpuLoad,
        Dictionary<string, double> gpuLoad,
        Dictionary<string, double> dualLoad)
    {
        foreach (var (key, idleV) in idle)
        {
            double cRise = cpuLoad.TryGetValue(key, out var cv) ? cv - idleV : 0;
            double gRise = gpuLoad.TryGetValue(key, out var gv) ? gv - idleV : 0;
            double dRise = dualLoad.TryGetValue(key, out var dv) ? dv - idleV : 0;
            double maxRise = Math.Max(Math.Max(cRise, gRise), dRise);

            string role = maxRise < 1.2 ? "冷区/无效点"
                : cRise >= gRise + 2.0 ? "CPU 周边 / VRM 热区"
                : "机箱内部积热区";

            if (maxRise >= 1.2)
                profile.BoardSensorRoles[key] = $"{role} (+{maxRise:F1}°C)";

            _log.Info("Sensors", $"主板测温归类 [{key}]: 待机={idleV:F1}°C, CPU烤+{cRise:F1}°C, GPU烤+{gRise:F1}°C, 双烤+{dRise:F1}°C => {role}");
        }
    }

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
                Emit("阶段 1/3 · 声学扫频", $"{label} ({i + 1}/{steps}) · {db:F1} dBFS(A)", pct, conv: "收音中");
        }

        vals.Sort();
        int trim = vals.Count >= 5 ? 1 : 0;
        return vals.Skip(trim).Take(vals.Count - 2 * trim).Average();
    }

    private async Task<(double AvgDb, double PeakHz, double Tonality)> SampleAudioWindowOnlyAsync(int durationMs, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? 75 : durationMs;
        int steps = Math.Max(4, scaled / (_fastSimulationTiming ? 25 : 160));
        var dbs = new List<double>(steps);
        double bestTon = 0, bestHz = 0;

        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(scaled / steps, ct);
            var (db, hz, ton) = ReadAudioMetricsOnly();
            dbs.Add(db);
            if (ton > bestTon) { bestTon = ton; bestHz = hz; }
        }

        dbs.Sort();
        int trim = dbs.Count >= 5 ? 1 : 0;
        return (dbs.Skip(trim).Take(dbs.Count - 2 * trim).Average(), bestHz, bestTon);
    }

    private async Task<double> SampleAudioHoldWithProgressAsync(int holdMs, string label, double pctStart, double pctEnd, CancellationToken ct)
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
        List<FanControlChannel> changedFans,
        bool trackGpu,
        bool allowFastExtrapolation,
        double minDwellSec,
        double maxDwellSec,
        double steadyWindowSec,
        double ambientDbfs,
        double progressStart,
        double progressEnd,
        CancellationToken ct,
        bool isLowSpeedProbe = false)
    {
        // First wait for the fan RPMs to actually settle at the target speeds BEFORE starting thermal slope timing!
        if (fanCommands.Count > 0 && changedFans.Count > 0)
        {
            await SetAndWaitFansSettledAsync(fanCommands, changedFans, "阶段 2/3 · 散热与掉频", $"{phaseName} 调速到位中", progressStart, ct);
        }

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
            Emit("阶段 2/3 · 散热与掉频",
                $"{phaseName} · CPU {snap.CpuPowerW:F0}W / GPU {snap.GpuPowerW:F0}W",
                progressStart + (progressEnd - progressStart) * frac, snap, eval.StatusText);

            if (eval.IsDone) break;

            // In low-speed throttle probes, gracefully conclude once approaching thermal ceiling so we record
            // the throttle boundary safely without tripping the emergency 100°C/108°C watchdog abort!
            if (isLowSpeedProbe && (snap.CpuTempC >= 96f || snap.GpuTempC >= 89f || snap.GpuHotspotC >= 102f))
            {
                _log.Info("Stage2", $"{phaseName} 已触及高温安全边界 (CPU={snap.CpuTempC:F1}°C, GPU={snap.GpuTempC:F1}°C/Hot={snap.GpuHotspotC:F1}°C)，提前记录掉频摸底结果并切回安全转速。");
                cpuThrottled |= !trackGpu;
                gpuThrottled |= trackGpu;
                eval.IsDone = true;
                eval.EstimatedEquilibriumTempC = primaryT;
                break;
            }
        }

        double eqCpu = trackGpu ? TailAvg(cpuTemps, 4) : eval.EstimatedEquilibriumTempC;
        double eqGpu = trackGpu ? eval.EstimatedEquilibriumTempC : TailAvg(gpuTemps, 4);
        double avgCpuW = TailAvg(cpuPowers, 6);
        double avgGpuW = TailAvg(gpuPowers, 6);

        _log.Info("Stage2", $"{phaseName} 完成 ({sw.Elapsed.TotalSeconds:F1}s): CPU={eqCpu:F1}°C ({avgCpuW:F0}W, {TailAvg(cpuClocks, 6):F0}MHz), GPU={eqGpu:F1}°C/Hot={TailAvg(gpuHotTemps, 4):F1}°C ({avgGpuW:F0}W, {TailAvg(gpuClocks, 6):F0}MHz), τ={eval.TimeConstantSec:F0}s");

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
            AvgCpuPowerW = Math.Round(avgCpuW, 1),
            AvgGpuPowerW = Math.Round(avgGpuW, 1),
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
        if (mid.Count > 0)
            await SetAndWaitFansSettledAsync(mid, controllableFans, "阶段 3/3 · 波动与延时", "稳定风扇至 40% 准备脉冲测绘", 94, ct);

        double baseCpu = ReadAugmentedSnapshot(profile.AmbientDbfsA).CpuTempC;
        double baseGpu = ReadAugmentedSnapshot(profile.AmbientDbfsA).GpuTempC;
        double maxCpuSpike = 0, maxGpuSpike = 0;

        int pulses = _fastSimulationTiming ? 2 : 3;
        int pulseMs = _fastSimulationTiming ? 200 : 2500;
        int restMs = _fastSimulationTiming ? 200 : 3000;

        for (int p = 0; p < pulses; p++)
        {
            ct.ThrowIfCancellationRequested();
            StartLoad(cpu: 0.90f, gpu: 0f);
            await Task.Delay(pulseMs, ct);
            var peakSnap = ReadAugmentedSnapshot(profile.AmbientDbfsA);
            maxCpuSpike = Math.Max(maxCpuSpike, peakSnap.CpuTempC - baseCpu);
            maxGpuSpike = Math.Max(maxGpuSpike, peakSnap.GpuTempC - baseGpu);

            StartLoad(cpu: 0f, gpu: 0f);
            await Task.Delay(restMs, ct);
            var restSnap = ReadAugmentedSnapshot(profile.AmbientDbfsA);
            baseCpu = Math.Min(baseCpu, restSnap.CpuTempC);
            baseGpu = Math.Min(baseGpu, restSnap.GpuTempC);

            Emit("阶段 3/3 · 波动与延时", $"脉冲测绘 {p + 1}/{pulses} · CPU 毛刺 +{maxCpuSpike:F1}°C", 95 + p * 1.5, restSnap, $"脉冲 {p + 1}/{pulses}");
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

    private static FanAcousticProfile BuildReadOnlyFallbackProfile(FanControlChannel ro)
    {
        var p = new FanAcousticProfile
        {
            FanId = ro.Id, FanControlId = ro.FanControlId, FanName = ro.Name,
            Role = ro.Role, IsLocked = false, ForceApply = ro.ForceApply,
            ExistingCurveName = ro.ExistingCurveName,
            StartPercent = 25, StopPercent = 15, MinEffectivePercent = 25, ZeroRpmCapable = true
        };
        if (ro.ExistingCalibration.Count >= 3)
        {
            foreach (var pair in ro.ExistingCalibration)
                p.Points.Add(new AcousticPoint { CommandPercent = pair[0], Rpm = pair[1], RelativeDba = Math.Round(EstimateRelativeDbaFromRpm(pair[1], ro.Role), 2) });
        }
        else
        {
            for (int pct = 0; pct <= 100; pct += 20)
            {
                double rpm = pct < 20 ? 0 : 900 + pct * 22;
                p.Points.Add(new AcousticPoint { CommandPercent = pct, Rpm = rpm, RelativeDba = Math.Round(EstimateRelativeDbaFromRpm(rpm, ro.Role), 2) });
            }
        }
        return p;
    }

    private static void BuildSensitivityAndThrottleModels(
        CalibrationProfile profile,
        List<FanControlChannel> analyzedFans,
        Dictionary<string, (double CpuEquivDegPer10, double VrmDegPer10, double Tau)> cpuDelta,
        Dictionary<string, (double GpuEquivDegPer10, double Tau)> gpuDelta)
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
               ?? temps.FirstOrDefault(t => t.Category == TempSensorCategory.Cpu && t.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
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
            snap.AudioDeltaDba = double.IsNaN(ambientDbfs) ? 0.0 : Math.Max(0, a.DbfsA - ambientDbfs);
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
            StageIndex = _currentStageIndex,
            Stage = stage,
            Message = msg,
            OverallPercent = Math.Round(Math.Clamp(pct, 0, 100), 1),
            ConvergenceStatus = conv ?? string.Empty,
            ActiveFanId = _currentlySweepingFanId,
            ActiveFanName = _currentlySweepingFanName,
            ActiveFanPercent = _currentlySweepingFanId != null ? _currentlySweepingPercent : null,
            Telemetry = snap
        });
    }
}
