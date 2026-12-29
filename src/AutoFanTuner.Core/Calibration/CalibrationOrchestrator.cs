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

public sealed class FanPlacementPromptEvent
{
    public string FanId { get; set; } = string.Empty;
    public string FanName { get; set; } = string.Empty;
    public double MaxRpm { get; set; }
    public double MaxDeltaDba { get; set; }
}

public sealed class PumpLocatorProgressEvent
{
    public string? ActiveFanId { get; set; }
    public string? ActiveFanName { get; set; }
    public string Phase { get; set; } = string.Empty;
    public double TargetPercent { get; set; }
    public double CurrentRpm { get; set; }
    public double CpuTempC { get; set; }
    public double OverallPercent { get; set; }
    public string Message { get; set; } = string.Empty;
    public List<string> SuspectedPumpIds { get; set; } = new();
    public bool Finished { get; set; }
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
    private double _lastEmittedPercent;
    private int _currentStageIndex = 1;
    private double _ambientDbfsA = -55.0;
    private bool _hasAmbientBaseline;
    private double _cpuBenchRefScore;
    private TaskCompletionSource<bool>? _placementWaitTcs;
    private string? _waitingPlacementFanId;
    private volatile bool _holdingFullSpeedForPlacement;
    private readonly Dictionary<string, double> _userAnnoyanceMarks = new(StringComparer.OrdinalIgnoreCase);

    public event Action<CalibrationProgressEvent>? ProgressUpdated;
    public event Action<FanPlacementPromptEvent>? PlacementPromptRequested;
    public event Action<PumpLocatorProgressEvent>? PumpLocatorProgressUpdated;
    public event Action<string, string>? AttentionRequested;

    public void NotifyFanPlaced(string fanId)
    {
        if (!string.IsNullOrEmpty(_waitingPlacementFanId) &&
            _waitingPlacementFanId.Equals(fanId, StringComparison.OrdinalIgnoreCase))
        {
            _log.Info("Placement", $"收到用户拖放定位确认 [{fanId}]，自动继续下一把风扇扫频");
            _placementWaitTcs?.TrySetResult(true);
        }
    }

    /// <summary>
    /// Guided Water-Pump Locator: sequentially pulses each non-GPU motherboard fan channel 100% -> 20% -> 85%
    /// while keeping other motherboard channels safe at 75% and watching CPU idle temperature for pump-stall spikes.
    /// </summary>
    public async Task<List<string>> RunPumpLocatorGuideAsync(CancellationToken ct)
    {
        var candidates = _hw.GetFans()
            .Where(f => !f.IsHidden && f.IsAvailable && f.Role != FanRole.GpuFan && !f.IsReadOnlyObservation)
            .ToList();
        var suspected = new List<string>();
        if (candidates.Count == 0)
        {
            PumpLocatorProgressUpdated?.Invoke(new PumpLocatorProgressEvent { Finished = true, OverallPercent = 100, Message = "未找到可测试的主板风扇通道" });
            return suspected;
        }

        _log.Info("PumpLocator", $"启动水泵自动轮测向导 (100% -> 20%)，候选主板通道数: {candidates.Count}");
        var baseSnap = ReadAugmentedSnapshot(double.NaN);
        float baseCpuC = baseSnap.CpuTempC;
        float cpuGuardC = Math.Clamp(baseCpuC + 8f, 68f, 76f);

        try
        {
            // Keep non-tested motherboard channels at quiet 30% so the tested fan's 100% blast stands out clearly
            var safeMap = candidates.ToDictionary(f => f.Id, _ => 30f);
            await _hw.SetAllFanSpeedsAsync(safeMap, ct);
            await DelayScaledAsync(1000, ct);

            for (int i = 0; i < candidates.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = candidates[i];
                double basePct = 100.0 * i / candidates.Count;
                double midPct = 100.0 * (i + 0.5) / candidates.Count;
                double endPct = 100.0 * (i + 1.0) / candidates.Count;

                // 1) Full speed 100% for 5 seconds
                var highCmds = new Dictionary<string, float>(safeMap) { [fan.Id] = 100f };
                await _hw.SetAllFanSpeedsAsync(highCmds, ct);
                int highMs = _fastSimulationTiming ? 80 : 5000;
                int stepMs = _fastSimulationTiming ? 40 : 400;
                for (int elapsed = 0; elapsed < highMs; elapsed += stepMs)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(stepMs, ct);
                    var snap = ReadAugmentedSnapshot(double.NaN);
                    double rpm = snap.FanRpms.TryGetValue(fan.Id, out var r) ? r : 0;
                    PumpLocatorProgressUpdated?.Invoke(new PumpLocatorProgressEvent
                    {
                        ActiveFanId = fan.Id,
                        ActiveFanName = fan.Name,
                        Phase = "100%",
                        TargetPercent = 100,
                        CurrentRpm = Math.Round(rpm, 0),
                        CpuTempC = Math.Round(snap.CpuTempC, 1),
                        OverallPercent = Math.Round(basePct + (midPct - basePct) * ((double)elapsed / highMs), 1),
                        Message = $"正在拉满 {fan.Name} 至 100% 转速，请听声音变化",
                        SuspectedPumpIds = new List<string>(suspected)
                    });
                }

                // 2) Low speed 20% with live CPU idle spike guard
                var lowCmds = new Dictionary<string, float>(safeMap) { [fan.Id] = 20f };
                await _hw.SetAllFanSpeedsAsync(lowCmds, ct);
                int lowMs = _fastSimulationTiming ? 80 : 4200;
                bool spiked = false;
                for (int elapsed = 0; elapsed < lowMs; elapsed += stepMs)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(stepMs, ct);
                    var snap = ReadAugmentedSnapshot(double.NaN);
                    double rpm = snap.FanRpms.TryGetValue(fan.Id, out var r) ? r : 0;

                    if (!_fastSimulationTiming && (snap.CpuTempC >= cpuGuardC || snap.CpuTempC >= baseCpuC + 7.0f))
                    {
                        spiked = true;
                        if (!suspected.Contains(fan.Id)) suspected.Add(fan.Id);
                        _log.Warn("PumpLocator", $"[{fan.Name}] 降至 20% 后 CPU 升至 {snap.CpuTempC:F1}°C (基准 {baseCpuC:F1}°C)，立即恢复 100% 并标为强烈疑似水泵");
                        var rescue = new Dictionary<string, float>(safeMap) { [fan.Id] = 100f };
                        await _hw.SetAllFanSpeedsAsync(rescue, ct);
                        PumpLocatorProgressUpdated?.Invoke(new PumpLocatorProgressEvent
                        {
                            ActiveFanId = fan.Id,
                            ActiveFanName = fan.Name,
                            Phase = "温升保护",
                            TargetPercent = 100,
                            CurrentRpm = Math.Round(rpm, 0),
                            CpuTempC = Math.Round(snap.CpuTempC, 1),
                            OverallPercent = Math.Round(endPct, 1),
                            Message = $"{fan.Name} 降速后 CPU 快速升温，高度疑似水泵，已自动拉回 100%",
                            SuspectedPumpIds = new List<string>(suspected)
                        });
                        await DelayScaledAsync(1500, ct);
                        break;
                    }

                    PumpLocatorProgressUpdated?.Invoke(new PumpLocatorProgressEvent
                    {
                        ActiveFanId = fan.Id,
                        ActiveFanName = fan.Name,
                        Phase = "20%",
                        TargetPercent = 20,
                        CurrentRpm = Math.Round(rpm, 0),
                        CpuTempC = Math.Round(snap.CpuTempC, 1),
                        OverallPercent = Math.Round(midPct + (endPct - midPct) * ((double)elapsed / lowMs), 1),
                        Message = $"正在将 {fan.Name} 降至 20% 转速，对比风声变化",
                        SuspectedPumpIds = new List<string>(suspected)
                    });
                }

                // 3) Always restore current channel to safe 85% before advancing
                if (!spiked)
                {
                    safeMap[fan.Id] = 85f;
                    await _hw.SetAllFanSpeedsAsync(safeMap, ct);
                    await DelayScaledAsync(600, ct);
                }
            }

            PumpLocatorProgressUpdated?.Invoke(new PumpLocatorProgressEvent
            {
                Finished = true,
                OverallPercent = 100,
                Message = "全部通道轮测完成，请点击对应通道的「设为水泵」",
                SuspectedPumpIds = new List<string>(suspected)
            });
            return suspected;
        }
        finally
        {
            await _hw.RestoreDefaultsAsync();
        }
    }

    /// <summary>
    /// Builds a complete fan command map isolating one target fan at <paramref name="targetPct"/> while explicitly
    /// pinning all other unlocked fans to quiet floor (20% case / 0% GPU) and keeping locked water pumps at 100%.
    /// Prevents motherboard BIOS default curves from taking over non-target fans when FanControl is paused!
    /// </summary>
    public Dictionary<string, float> BuildIsolatedSingleFanCommands(string targetFanId, float targetPct)
    {
        var cmds = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var activeFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable && !f.IsReadOnlyObservation);
        foreach (var f in activeFans)
        {
            if (f.Id.Equals(targetFanId, StringComparison.OrdinalIgnoreCase))
            {
                cmds[f.Id] = Math.Clamp(targetPct, 0f, 100f);
            }
            else if (f.IsLocked && f.Role == FanRole.Pump)
            {
                cmds[f.Id] = 100f;
            }
            else if (!f.IsLocked)
            {
                cmds[f.Id] = f.Role == FanRole.GpuFan ? 0f : 20f;
            }
        }
        return cmds;
    }

    /// <summary>
    /// Pins all unlocked fans to quiet low speed (20% case / 0% GPU) and locked pumps to 100%
    /// while the Pump Locator dialog holds FanControl paused, preventing BIOS default curves from spinning up.
    /// </summary>
    public async Task PinQuietFloorForPumpLocatorAsync(CancellationToken ct)
    {
        var cmds = BuildIsolatedSingleFanCommands(string.Empty, 20f);
        if (cmds.Count > 0)
            await _hw.SetAllFanSpeedsAsync(cmds, ct);
    }

    /// <summary>
    /// Holds a single fan at 100% speed continuously during Stage 3-1 placement pause until user drags &amp; places the fan,
    /// while explicitly holding all other unlocked fans at quiet 20% (GPU 0%, locked Pump 100%) so only the target roars.
    /// </summary>
    public async Task HoldSingleFanAtFullSpeedAsync(string fanId, CancellationToken ct)
    {
        var target = _hw.GetFans().FirstOrDefault(f => !f.IsHidden && f.IsAvailable && f.Id.Equals(fanId, StringComparison.OrdinalIgnoreCase));
        if (target == null) return;

        _holdingFullSpeedForPlacement = true;
        var cmds = BuildIsolatedSingleFanCommands(target.Id, 100f);
        _log.Info("Placement", $"用户点击「再吹一下」：将 [{target.Name}] 拉满至 100% 并压低其余未锁定风扇至底速，等待拖入定位后自动取消");
        await _hw.SetAllFanSpeedsAsync(cmds, ct);
    }

    /// <summary>
    /// Blows a single fan channel to 100% while pinning all other unlocked fans at quiet 20% (preventing BIOS takeover),
    /// waits via closed-loop RPM feedback until real tach RPM reaches 100%, then holds for the full duration (default 10s).
    /// Includes a live CPU idle temperature guard in case a suppressed non-target fan is an unidentified water pump.
    /// </summary>
    public async Task PulseSingleFanAsync(string fanId, float highPct, float lowPct, int holdMs, bool keepLowAfter, CancellationToken ct)
    {
        var allFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable && !f.IsReadOnlyObservation).ToList();
        var target = allFans.FirstOrDefault(f => f.Id.Equals(fanId, StringComparison.OrdinalIgnoreCase));
        if (target == null) return;

        var baseSnap = ReadAugmentedSnapshot(double.NaN);
        float baseCpuC = baseSnap.CpuTempC;
        float cpuGuardC = Math.Clamp(baseCpuC + 10f, 68f, 76f);
        float clampedHigh = Math.Clamp(highPct, 20f, 100f);
        int scaledHold = _fastSimulationTiming ? 80 : Math.Clamp(holdMs, 1500, 20000);
        int stepMs = _fastSimulationTiming ? 30 : 400;

        double startRpm = baseSnap.FanRpms.TryGetValue(target.Id, out var sr) ? sr : target.CurrentRpm;
        double startPct = baseSnap.FanCommands.TryGetValue(target.Id, out var sp) ? sp : target.CurrentPercent;
        _log.Info("PumpLocator", $"吹一下 [{target.Name}]: 初始 {startRpm:F0} RPM ({startPct:F0}%)，拉满 {clampedHigh:F0}%（其余未锁定风扇压低至 20% 防 BIOS 接管），等待实测转速到位后保持 {scaledHold / 1000.0:F1}s");

        bool rescuedOtherFans = false;
        try
        {
            var highCmds = BuildIsolatedSingleFanCommands(target.Id, clampedHigh);
            await _hw.SetAllFanSpeedsAsync(highCmds, ct);

            // Phase 1: Closed-loop wait until hardware PWM feedback >= 97% AND real RPM stabilizes at 100% peak (up to 12s)
            double peakSettledRpm = startRpm;
            if (!_fastSimulationTiming)
            {
                const int maxRampMs = 12000;
                var rampSw = Stopwatch.StartNew();
                var rpmWindow = new Queue<double>();
                int reassertCount = 0;

                while (rampSw.ElapsedMilliseconds < maxRampMs)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(500, ct);

                    var rs = ReadAugmentedSnapshot(double.NaN);
                    double curRpm = rs.FanRpms.TryGetValue(target.Id, out var r) ? r : 0;
                    double curPct = rs.FanCommands.TryGetValue(target.Id, out var cp) ? cp : clampedHigh;
                    peakSettledRpm = Math.Max(peakSettledRpm, curRpm);

                    // Thermal safety guard: if suppressing an unidentified motherboard fan causes idle CPU spike, release non-target fans to 100%
                    if (!rescuedOtherFans && rs.CpuTempC >= cpuGuardC)
                    {
                        rescuedOtherFans = true;
                        _log.Warn("PumpGuard", $"吹风期间空载 CPU 升至 {rs.CpuTempC:F1}°C (≥ {cpuGuardC:F0}°C)，立即将非目标主板通道拉至 100% 保护未识别水泵");
                        foreach (var other in allFans.Where(o => o.Role != FanRole.GpuFan && !o.Id.Equals(target.Id, StringComparison.OrdinalIgnoreCase)))
                            highCmds[other.Id] = 100f;
                        await _hw.SetAllFanSpeedsAsync(highCmds, ct);
                    }

                    // Re-assert full command map up to 4 times if anything transiently reset PWM below target
                    if (reassertCount < 4 && rampSw.ElapsedMilliseconds >= 800 && curPct < clampedHigh - 5.0)
                    {
                        reassertCount++;
                        _log.Info("PumpLocator", $"[{target.Name}] 检测到反馈转速比例仅 {curPct:F0}%，第 {reassertCount} 次重新下发 {clampedHigh:F0}% 及底速抑制");
                        await _hw.SetAllFanSpeedsAsync(highCmds, ct);
                        rpmWindow.Clear();
                        continue;
                    }

                    rpmWindow.Enqueue(curRpm);
                    while (rpmWindow.Count > 4) rpmWindow.Dequeue();

                    double rampFrac = Math.Min(1.0, rampSw.ElapsedMilliseconds / 6000.0);
                    PumpLocatorProgressUpdated?.Invoke(new PumpLocatorProgressEvent
                    {
                        ActiveFanId = target.Id,
                        ActiveFanName = target.Name,
                        Phase = "加速至 100%",
                        TargetPercent = clampedHigh,
                        CurrentRpm = Math.Round(curRpm, 0),
                        CpuTempC = Math.Round(rs.CpuTempC, 1),
                        OverallPercent = Math.Round(rampFrac * 20.0, 1),
                        Message = $"正在等待 {target.Name} 加速至 100% 满转（当前 {curRpm:F0} RPM）"
                    });

                    bool pwmReached = curPct >= clampedHigh - 3.0;
                    bool alreadyAtMax = startPct >= clampedHigh - 5.0 && rampSw.ElapsedMilliseconds >= 2000;
                    bool clearlyAccelerated = curRpm >= startRpm + 150.0 && rampSw.ElapsedMilliseconds >= 2500;
                    bool minWaitPassed = rampSw.ElapsedMilliseconds >= 4500;

                    if (pwmReached && rpmWindow.Count >= 4 && (alreadyAtMax || clearlyAccelerated || minWaitPassed))
                    {
                        double minW = rpmWindow.Min();
                        double maxW = rpmWindow.Max();
                        double tol = Math.Max(35.0, curRpm * 0.025);
                        if (maxW - minW <= tol)
                        {
                            peakSettledRpm = curRpm;
                            var allRpmSummary = string.Join(", ", allFans.Select(f =>
                            {
                                double fr = rs.FanRpms.TryGetValue(f.Id, out var v) ? v : 0;
                                double fp = rs.FanCommands.TryGetValue(f.Id, out var c) ? c : f.CurrentPercent;
                                return $"{f.Name}={fr:F0}RPM({fp:F0}%)";
                            }));
                            _log.Info("PumpLocator", $"[{target.Name}] 实际转速已达到 100% 满转 ({curRpm:F0} RPM, 加速耗时 {rampSw.Elapsed.TotalSeconds:F1}s)，开始保持 {scaledHold / 1000.0:F0}s | 全扇状态: {allRpmSummary}");
                            break;
                        }
                    }
                }
            }

            // Phase 2: Sustained 10-second full-speed hold AFTER reaching 100% RPM
            var holdSw = Stopwatch.StartNew();
            TelemetrySnapshot lastHoldSnap = baseSnap;
            while (holdSw.ElapsedMilliseconds < scaledHold)
            {
                ct.ThrowIfCancellationRequested();
                int remainDelay = Math.Min(stepMs, Math.Max(20, scaledHold - (int)holdSw.ElapsedMilliseconds));
                await Task.Delay(remainDelay, ct);
                var snap = ReadAugmentedSnapshot(double.NaN);
                lastHoldSnap = snap;
                double curRpm = snap.FanRpms.TryGetValue(target.Id, out var r) ? r : peakSettledRpm;
                double curPct = snap.FanCommands.TryGetValue(target.Id, out var cp) ? cp : clampedHigh;

                if (!_fastSimulationTiming && curPct < clampedHigh - 5.0)
                {
                    _log.Warn("PumpLocator", $"[{target.Name}] 保持期间反馈跌至 {curPct:F0}%，立即补发 {clampedHigh:F0}%");
                    await _hw.SetAllFanSpeedsAsync(highCmds, ct);
                }

                if (!_fastSimulationTiming && !rescuedOtherFans && snap.CpuTempC >= cpuGuardC)
                {
                    rescuedOtherFans = true;
                    _log.Warn("PumpGuard", $"100% 保持期间空载 CPU 升至 {snap.CpuTempC:F1}°C，立即将非目标主板通道拉至 100% 保护水泵");
                    foreach (var other in allFans.Where(o => o.Role != FanRole.GpuFan && !o.Id.Equals(target.Id, StringComparison.OrdinalIgnoreCase)))
                        highCmds[other.Id] = 100f;
                    await _hw.SetAllFanSpeedsAsync(highCmds, ct);
                }

                double frac = Math.Clamp((double)holdSw.ElapsedMilliseconds / scaledHold, 0, 1);
                int secLeft = Math.Max(1, (int)Math.Ceiling((scaledHold - holdSw.ElapsedMilliseconds) / 1000.0));
                PumpLocatorProgressUpdated?.Invoke(new PumpLocatorProgressEvent
                {
                    ActiveFanId = target.Id,
                    ActiveFanName = target.Name,
                    Phase = $"100% 保持 {secLeft}s",
                    TargetPercent = clampedHigh,
                    CurrentRpm = Math.Round(curRpm, 0),
                    CpuTempC = Math.Round(snap.CpuTempC, 1),
                    OverallPercent = Math.Round(20.0 + frac * 80.0, 1),
                    Message = $"{target.Name} 已达 100% 满转（{curRpm:F0} RPM），保持中（剩余 {secLeft} 秒）"
                });
            }

            if (!_fastSimulationTiming)
            {
                var endSummary = string.Join(", ", allFans.Select(f =>
                {
                    double fr = lastHoldSnap.FanRpms.TryGetValue(f.Id, out var v) ? v : 0;
                    double fp = lastHoldSnap.FanCommands.TryGetValue(f.Id, out var c) ? c : f.CurrentPercent;
                    return $"{f.Name}={fr:F0}RPM({fp:F0}%)";
                }));
                _log.Info("PumpLocator", $"[{target.Name}] 100% 保持结束 | 全扇实测: {endSummary}");
            }

            if (lowPct >= 0)
            {
                var lowCmds = BuildIsolatedSingleFanCommands(target.Id, Math.Clamp(lowPct, 0f, 100f));
                await _hw.SetAllFanSpeedsAsync(lowCmds, ct);
                for (int e = 0; e < scaledHold; e += stepMs)
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(stepMs, ct);
                    var s = ReadAugmentedSnapshot(double.NaN);
                    if (!_fastSimulationTiming && s.CpuTempC >= Math.Clamp(baseCpuC + 8f, 70f, 78f))
                        break;
                }
            }
        }
        finally
        {
            if (keepLowAfter && !rescuedOtherFans)
            {
                float afterTargetPct = (target.IsLocked && target.Role == FanRole.Pump) ? 100f : (target.Role == FanRole.GpuFan ? 0f : 20f);
                var quietCmds = BuildIsolatedSingleFanCommands(target.Id, afterTargetPct);
                await _hw.SetAllFanSpeedsAsync(quietCmds, CancellationToken.None);
            }
            else
            {
                await _hw.RestoreDefaultsAsync();
            }
        }
    }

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
                    ? $"校验通过：100% 满载 ({highDb:F1} dBFS，{fullTotalRpm:F0} RPM) 与 20% 低速 ({lowDb:F1} dBFS，{lowTotalRpm:F0} RPM) 声压差 +{delta:F1} dBA。"
                    : $"校验未达预期：100% ({highDb:F1} dBFS，{fullTotalRpm:F0} RPM) 与 20% ({lowDb:F1} dBFS，{lowTotalRpm:F0} RPM) 仅差 {delta:F1} dBA。请确认麦克风靠近机箱或未触发系统降噪。"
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
                bool wasPump = hwFan.Placement == FanPlacement.Pump || hwFan.Role == FanRole.Pump;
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
                    if (wasPump)
                    {
                        hwFan.IsLocked = false;
                        hwFan.LockReason = null;
                    }
                }
                else if (placement != FanPlacement.Unassigned)
                {
                    hwFan.Role = FanRole.CaseOrRadiator;
                    // Only unlock when dragged OUT of Pump; never overwrite user's manual lock!
                    if (wasPump)
                    {
                        hwFan.IsLocked = false;
                        hwFan.LockReason = null;
                    }
                }

                hwFan.Name = FormatPlacementFriendlyName(hwFan.Name, placement);
            }

            if (acFan != null)
            {
                bool wasPump = acFan.Placement == FanPlacement.Pump || acFan.Role == FanRole.Pump;
                acFan.Placement = placement;
                if (placement == FanPlacement.Pump)
                {
                    acFan.Role = FanRole.Pump;
                    acFan.IsLocked = true;
                }
                else if (placement == FanPlacement.Gpu)
                {
                    acFan.Role = FanRole.GpuFan;
                    if (wasPump) acFan.IsLocked = false;
                }
                else if (placement != FanPlacement.Unassigned)
                {
                    acFan.Role = FanRole.CaseOrRadiator;
                    if (wasPump) acFan.IsLocked = false;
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
        CancellationToken ct,
        string coolingType = "water")
    {
        _currentStageIndex = 1;
        _userAnnoyanceMarks.Clear();
        _hasAmbientBaseline = false;
        _ambientDbfsA = -55.0;
        bool isWaterCooling = !string.Equals(coolingType, "air", StringComparison.OrdinalIgnoreCase);

        var allFans = _hw.GetFans().Where(f => !f.IsHidden && f.IsAvailable).ToList();
        var controllableFans = allFans.Where(f => !f.IsLocked && !f.IsReadOnlyObservation).ToList();
        var readOnlyFans = allFans.Where(f => !f.IsLocked && f.IsReadOnlyObservation).ToList();

        _log.Info("Calibration", $"启动阶段 3-1 声学扫频: Mode={speedMode}, Cooling={coolingType}, 可控风扇={controllableFans.Count}, 锁定通道={allFans.Count(f => f.IsLocked)}");

        var profile = new CalibrationProfile
        {
            CreatedAtUtc = DateTime.UtcNow,
            CompletedStage = 0,
            CoolingType = isWaterCooling ? "water" : "air",
            SpeedMode = speedMode,
            BackendUsed = _hw.Mode,
            UsedMicrophone = _hw.Mode == ControlBackendMode.Simulated || (_audio != null && _audio.IsConnected),
            AudioSourceName = _audio?.SourceName ?? (_hw.Mode == ControlBackendMode.Simulated ? "内置声学仿真源" : "无麦"),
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
                ? await SetAndWaitFansSettledAsync(floorCommands, controllableFans, "阶段 3-1 声学扫频", "全部风扇降至底速基准", 8, ct,
                    stage1IdleCpuGuardC: isWaterCooling ? 76f : null,
                    forceInitialDropWait: true)
                : ReadAugmentedSnapshot(double.NaN);

            // Out-of-box anti-stall protection (Water Cooling mode): prevent an unlabeled AIO pump from stalling at 20%!
            if (isWaterCooling && !_fastSimulationTiming && _hw.Mode != ControlBackendMode.Simulated)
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
                        _log.Warn("PumpGuard", $"通道 [{stFan.Name}] 在底速下停转 (原 {initialRpms[stFan.Id]:F0} RPM -> 0 RPM)，防停转保护抬升至 {bumpPct:F0}%");
                        idleSnap = await SetAndWaitFansSettledAsync(
                            floorCommands, new List<FanControlChannel> { stFan },
                            "阶段 3-1 声学扫频", $"{stFan.Name} 防停转抬升 {bumpPct:F0}%", 10, ct, stage1IdleCpuGuardC: 76f);
                        double newRpm = idleSnap.FanRpms.TryGetValue(stFan.Id, out var nr) ? nr : 0;
                        if (newRpm >= 300) break;
                    }
                }
            }

            profile.BaseCpuIdleC = Math.Round(idleSnap.CpuTempC, 1);
            profile.BaseGpuIdleC = Math.Round(idleSnap.GpuTempC, 1);
            profile.IdleCpuPowerW = Math.Round(idleSnap.CpuPowerW, 1);
            profile.IdleGpuPowerW = Math.Round(idleSnap.GpuPowerW, 1);
            profile.IdleBoardTemps = CaptureBoardTempsById(idleSnap);
            float stage1IdleCpuGuardC = Math.Clamp((float)profile.BaseCpuIdleC + 26f, 72f, 80f);

            Emit("阶段 3-1 声学扫频", "正在采集房间环境底噪", 14, idleSnap, "采集底噪");
            profile.AmbientDbfsA = Math.Round(await SampleAudioOnlyDbfsAsync(2400, "采集环境底噪", 14, ct), 2);
            _ambientDbfsA = profile.AmbientDbfsA;
            _hasAmbientBaseline = true;
            _log.Info("Calibration", $"待机基准: Ambient={profile.AmbientDbfsA:F1} dBFS(A), CPU={profile.BaseCpuIdleC}°C ({profile.IdleCpuPowerW:F1}W), GPU={profile.BaseGpuIdleC}°C ({profile.IdleGpuPowerW:F1}W)");

            foreach (var locked in allFans.Where(f => f.IsLocked))
            {
                profile.FanAcoustics.Add(new FanAcousticProfile
                {
                    FanId = locked.Id,
                    FanControlId = locked.FanControlId,
                    FanName = locked.Name,
                    Role = locked.Role,
                    Placement = locked.Role == FanRole.Pump ? FanPlacement.Pump : (locked.Role == FanRole.GpuFan ? FanPlacement.Gpu : locked.Placement),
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
                : new double[] { 0, 20, 30, 40, 50, 60, 70, 85, 100 };

            for (int fIdx = 0; fIdx < controllableFans.Count; fIdx++)
            {
                ct.ThrowIfCancellationRequested();
                var fan = controllableFans[fIdx];
                _currentlySweepingFanId = fan.Id;
                _currentlySweepingFanName = fan.Name;
                if (fan.Role == FanRole.GpuFan) fan.Placement = FanPlacement.Gpu;

                // Capture an independent per-fan local quiet floor right before sweeping this fan so
                // cross-minute mobile OS AGC / noise-gate drift never contaminates earlier fans!
                double fanLocalFloorDbfs = profile.AmbientDbfsA;
                if (profile.UsedMicrophone && _hw.Mode != ControlBackendMode.Simulated)
                {
                    double prePct = 15.0 + 82.0 * (fIdx / (double)Math.Max(1, controllableFans.Count));
                    fanLocalFloorDbfs = await SampleAudioOnlyDbfsAsync(1200, $"校准 {fan.Name} 局部底噪", prePct, ct);
                }

                _log.Info("Stage1", $"开始单扇扫频 [{fan.Name}] ({sweepSteps.Length} 档，局部底噪={fanLocalFloorDbfs:F1} dBFS(A)，每档按 RPM 闭环判稳)");

                var preFanSnap = ReadAugmentedSnapshot(fanLocalFloorDbfs);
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

                    var settledSnap = await SetAndWaitFansSettledAsync(
                        cmd, new List<FanControlChannel> { fan },
                        "阶段 3-1 声学扫频", $"正在扫频 {fan.Name} {pct:F0}%", stagePct, ct,
                        stage1IdleCpuGuardC: (isWaterCooling && !_fastSimulationTiming) ? stage1IdleCpuGuardC : null);

                    double rpm = settledSnap.FanRpms.TryGetValue(fan.Id, out var r) ? r : 0;

                    // Thermal-physics out-of-box AIO Water Pump auto-detection (Water Cooling mode only)
                    bool idleCpuRunaway = isWaterCooling &&
                                          !_fastSimulationTiming &&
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
                        fan.LockReason = $"空载温升识别：降速至 {pct:F0}% 时 CPU 升至 {settledSnap.CpuTempC:F1}°C，已锁定水泵 100%";
                        floorCommands[fan.Id] = 100f;

                        _log.Warn("PumpGuard", $"空载温升自动识别水泵 [{fan.Name}]，立即锁定 100%");

                        var rescueCmds = new Dictionary<string, float>(floorCommands);
                        foreach (var other in controllableFans.Where(o => o.Role != FanRole.GpuFan && o.Id != fan.Id))
                            rescueCmds[other.Id] = Math.Max(rescueCmds.GetValueOrDefault(other.Id, 20f), 65f);
                        await _hw.SetAllFanSpeedsAsync(rescueCmds, ct);

                        var coolSw = Stopwatch.StartNew();
                        while (coolSw.ElapsedMilliseconds < 15000)
                        {
                            ct.ThrowIfCancellationRequested();
                            await Task.Delay(800, ct);
                            var cs = ReadAugmentedSnapshot(fanLocalFloorDbfs);
                            Emit("阶段 3-1 声学扫频", $"水泵自动保护锁定 {fan.Name} 等待降温", stagePct, cs, "水泵保护");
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

                    var (avgDb, peakHz, tonality) = await SampleAudioWindowOnlyAsync(1200, ct);
                    CheckWatchdogOrThrow(settledSnap);

                    double deltaDba = profile.UsedMicrophone
                        ? Math.Max(0, avgDb - fanLocalFloorDbfs)
                        : EstimateRelativeDbaFromRpm(rpm, fan.Role);

                    ac.Points.Add(new AcousticPoint
                    {
                        CommandPercent = pct,
                        Rpm = Math.Round(rpm, 0),
                        RawDbfsA = Math.Round(avgDb, 2),
                        RelativeDba = Math.Round(deltaDba, 2),
                        PeakHz = Math.Round(peakHz, 1),
                        TonalityDb = Math.Round(tonality, 2),
                        IsResonant = false
                    });

                    settledSnap.AudioDbfsA = Math.Round(avgDb, 2);
                    settledSnap.AudioDeltaDba = Math.Round(deltaDba, 2);
                    settledSnap.AudioPeakHz = Math.Round(peakHz, 1);
                    settledSnap.AudioTonalityDb = Math.Round(tonality, 2);

                    _log.Info("Stage1", $"  [{fan.Name}] {pct:F0}% ({rpm:F0} RPM): {avgDb:F1} dBFS(A), +{deltaDba:F1} dBA, Peak={peakHz:F0}Hz");

                    Emit("阶段 3-1 声学扫频",
                        $"正在扫频 {fan.Name} {pct:F0}%",
                        stagePct, settledSnap, $"第 {sIdx + 1} 档 共 {sweepSteps.Length} 档");
                }

                if (detectedAsPump) continue;

                // Skip trailing 15s spindown wait on the very last fan (finally restores defaults immediately anyway!)
                bool hasMoreFans = fIdx < controllableFans.Count - 1;
                if (hasMoreFans)
                {
                    await SetAndWaitFansSettledAsync(
                        floorCommands, new List<FanControlChannel> { fan },
                        "阶段 3-1 声学扫频", $"{fan.Name} 降回底速",
                        15.0 + 82.0 * ((fIdx + 1.0) / Math.Max(1, controllableFans.Count)), ct,
                        stage1IdleCpuGuardC: (isWaterCooling && !_fastSimulationTiming) ? stage1IdleCpuGuardC : null);
                }

                // Finalize per-fan local quiet floor + gentle monotonic smoothing against transient clicks/coughs
                FinalizePerFanAcousticCurve(ac, fanLocalFloorDbfs, profile.UsedMicrophone && _hw.Mode != ControlBackendMode.Simulated);
                AnalyzeStartStopAndResonance(ac);

                double minRpm = ac.Points.Min(p => p.Rpm);
                double maxRpm = ac.Points.Max(p => p.Rpm);
                double maxDba = ac.Points.Max(p => p.RelativeDba);
                double minRawDb = ac.Points.Min(p => p.RawDbfsA);
                double maxRawDb = ac.Points.Max(p => p.RawDbfsA);
                ac.RpmSpan = Math.Round(maxRpm - minRpm, 0);
                ac.MaxDeltaDba = Math.Round(maxDba, 2);

                // Acoustic Fingerprint Auto-Lock Water Pump (only when Water Cooling mode is selected!)
                bool acousticPumpMatch = isWaterCooling &&
                                         profile.UsedMicrophone &&
                                         fan.Role != FanRole.GpuFan &&
                                         ac.RpmSpan >= 1000 &&
                                         ac.MaxDeltaDba < 2.5 &&
                                         (maxRawDb - minRawDb) < 5.5;
                if (acousticPumpMatch)
                {
                    ac.SuspectedPump = true;
                    ac.SuspectedPumpReason = $"声学识别：转速跨度 {ac.RpmSpan:F0} RPM 且增噪仅 +{ac.MaxDeltaDba:F1} dBA，已自动锁定为水泵";
                    ac.Role = FanRole.Pump;
                    ac.Placement = FanPlacement.Pump;
                    ac.IsLocked = true;
                    fan.Role = FanRole.Pump;
                    fan.Placement = FanPlacement.Pump;
                    fan.IsLocked = true;
                    fan.LockReason = ac.SuspectedPumpReason;
                    floorCommands[fan.Id] = 100f;
                    _log.Warn("PumpGuard", $"声学指纹自动锁定水泵 [{fan.Name}]: ΔRPM={ac.RpmSpan:F0}, MaxΔdBA=+{ac.MaxDeltaDba:F1} dBA");
                }

                _log.Info("Stage1", $"完成 [{fan.Name}]: Start={ac.StartPercent}%, RPM=[{minRpm:F0}..{maxRpm:F0}], MaxΔdBA=+{ac.MaxDeltaDba:F1}, Pump={ac.SuspectedPump}");
                profile.FanAcoustics.Add(ac);

                // Interactive Placement Gate: if user dragged this fan during sweep, continue seamlessly;
                // otherwise pause briefly and prompt user to drag it onto the chassis map before sweeping the next fan!
                bool needsPlacementWait = !_fastSimulationTiming &&
                                          _hw.Mode != ControlBackendMode.Simulated &&
                                          fan.Role != FanRole.GpuFan &&
                                          fan.Role != FanRole.Pump &&
                                          !ac.SuspectedPump &&
                                          fan.Placement == FanPlacement.Unassigned;
                if (needsPlacementWait)
                {
                    _waitingPlacementFanId = fan.Id;
                    _placementWaitTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    double donePct = 15.0 + 82.0 * ((fIdx + 1.0) / Math.Max(1, controllableFans.Count));
                    _log.Info("Placement", $"[{fan.Name}] 扫频结束时尚未拖入机箱，暂停等待用户定位...");
                    Emit("阶段 3-1 声学扫频", $"请将 {fan.Name} 拖入左侧机箱位置后继续", donePct, ReadAugmentedSnapshot(fanLocalFloorDbfs), "等待拖入定位");
                    PlacementPromptRequested?.Invoke(new FanPlacementPromptEvent
                    {
                        FanId = fan.Id,
                        FanName = fan.Name,
                        MaxRpm = Math.Round(maxRpm, 0),
                        MaxDeltaDba = ac.MaxDeltaDba
                    });

                    try
                    {
                        await _placementWaitTcs.Task.WaitAsync(ct);
                    }
                    finally
                    {
                        _waitingPlacementFanId = null;
                        _placementWaitTcs = null;
                    }

                    ac.Placement = fan.Placement;
                    ac.FanName = fan.Name;
                    ac.Role = fan.Role;
                    ac.IsLocked = fan.IsLocked;
                    if (fan.Placement == FanPlacement.Pump) floorCommands[fan.Id] = 100f;

                    // If user clicked "再吹一下" (100% continuous hold), immediately cancel 100% and settle back to floor before sweeping next fan!
                    if (_holdingFullSpeedForPlacement)
                    {
                        _holdingFullSpeedForPlacement = false;
                        _log.Info("Placement", $"[{fan.Name}] 已完成拖放定位，立即取消 100% 全速并恢复底速");
                        if (hasMoreFans)
                        {
                            await SetAndWaitFansSettledAsync(
                                floorCommands, new List<FanControlChannel> { fan },
                                "阶段 3-1 声学扫频", $"{fan.Name} 恢复底速", donePct, ct,
                                stage1IdleCpuGuardC: (isWaterCooling && !_fastSimulationTiming) ? stage1IdleCpuGuardC : null);
                        }
                    }
                }
            }

            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;
            profile.CompletedStage = 1;
            Emit("阶段 3-1 声学扫频", "阶段 3-1 完成，请确认风扇位置后进入下一步", 100, ReadAugmentedSnapshot(_ambientDbfsA), "等待确认");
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
        _cpuBenchRefScore = 0;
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
            bool isWaterCooling = !string.Equals(profile.CoolingType, "air", StringComparison.OrdinalIgnoreCase);

            double minDwell = _fastSimulationTiming ? 1.0 : (useFastExtrap ? 22.0 : 28.0);
            double maxDwell = _fastSimulationTiming ? 2.6 : (useFastExtrap ? 65.0 : 140.0);
            double steadyWindow = _fastSimulationTiming ? 0.8 : 18.0;

            // Longer initial CPU coolant soak (60s water / 30s air) so AIO loop stabilizes BEFORE measuring fan deltas!
            double cpuSoakMin = _fastSimulationTiming ? 1.1 : (isWaterCooling ? 58.0 : 30.0);
            double cpuSoakMax = _fastSimulationTiming ? 2.8 : (isWaterCooling ? 120.0 : 75.0);
            double reAnchorMin = _fastSimulationTiming ? 0.5 : (isWaterCooling ? 18.0 : 12.0);

            var midCmds = WithPumpPins(controllableFans.ToDictionary(f => f.Id, _ => 45f));
            var initWatch = controllableFans.Concat(pumpFans).ToList();
            if (midCmds.Count > 0)
                await SetAndWaitFansSettledAsync(midCmds, initWatch, "阶段 3-2 烤机散热", "风扇切至 45% 基准", 5, ct);

            // 2A. CPU Full-Power Burn + Power Gate + Coolant Thermal Soak + Real-Time Bench Score
            Emit("阶段 3-2 烤机散热", "启动 CPU 算力烤机并校验功耗", 8, conv: "校验功耗");
            StartLoad(cpu: 1.0f, gpu: 0f);
            await WaitForPowerGateAsync(isGpu: false, idlePowerW: profile.IdleCpuPowerW, minRiseW: 25.0, minAbsW: 50.0, progressPct: 10, ct);

            var cpuBase = await WaitAdaptiveThermalStepAsync(
                "CPU 满载热浸基准", "CPU", midCmds, controllableFans, trackGpu: false,
                useFastExtrap, cpuSoakMin, cpuSoakMax, steadyWindow, profile.AmbientDbfsA, 8, 17, ct);
            profile.BaseCpuBenchScore = cpuBase.AvgCpuBenchScore;
            _cpuBenchRefScore = cpuBase.AvgCpuBenchScore;
            cpuBase.CpuBenchNormalized = cpuBase.AvgCpuBenchScore > 10 ? 1.0 : 0.0;
            profile.ThermalSteps.Add(cpuBase);
            profile.BaseCpuLoadBaselineC = cpuBase.EquilibriumCpuTempC;
            profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, cpuBase.AvgCpuClockMhz);
            profile.PeakCpuBenchScore = Math.Max(profile.PeakCpuBenchScore, cpuBase.AvgCpuBenchScore);
            var cpuLoadBoardTemps = cpuBase.BoardTemps;

            // Identify CPU socket mirror sensors on motherboard (e.g. Temp #3 pinned near Tdie ~95C) so they never drown out real VRM/case sensors!
            var cpuMirrorBoardIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (sId, val) in cpuLoadBoardTemps)
            {
                double idleV = profile.IdleBoardTemps.TryGetValue(sId, out var iv) ? iv : 35.0;
                if (Math.Abs(val - cpuBase.EquilibriumCpuTempC) <= 4.5 && (val - idleV) >= 22.0)
                {
                    cpuMirrorBoardIds.Add(sId);
                    _log.Info("Sensors", $"识别为主板 CPU 插槽镜像温点（排除出机箱热区）: {sId} ({val:F1}°C)");
                }
            }

            var lowCmds = WithPumpPins(controllableFans.ToDictionary(f => f.Id, f => Math.Max(25f, (float)(profile.FanAcoustics.FirstOrDefault(a => a.FanId == f.Id)?.MinEffectivePercent ?? 25))));
            var cpuLow = await WaitAdaptiveThermalStepAsync(
                "CPU 低速性能拐点摸底", "CPU", lowCmds, controllableFans, trackGpu: false,
                useFastExtrap, minDwell * 0.9, maxDwell * 0.8, steadyWindow, profile.AmbientDbfsA, 17, 23, ct, isLowSpeedProbe: true);
            profile.ThermalSteps.Add(cpuLow);

            bool lowSpeedScoreDeclining = cpuLow.CpuBenchSlopePctPerSec <= -0.012 ||
                                          (cpuBase.AvgCpuBenchScore > 100 &&
                                           (cpuBase.AvgCpuBenchScore - cpuLow.AvgCpuBenchScore) / cpuBase.AvgCpuBenchScore >= 0.006);
            if (lowSpeedScoreDeclining)
            {
                _log.Info("Stage2", $"CPU 低速算力衰减检出: 基准=1.000x -> 低速={cpuLow.CpuBenchNormalized:F4}x (斜率 {cpuLow.CpuBenchSlopePctPerSec:F3}%/s)");
            }

            // Topology-aware CPU sensitivity pruning:
            //  - Skip GPU fan completely during CPU-only burn (saves ~45s of zero-value GPU noise)
            //  - If user placed a Top radiator fan in Stage 3-1, skip its redundant standalone 85% + re-anchor
            //    and derive its CPU cooling sensitivity directly from its 30% -> 50% -> 70% -> 90% knee sweep!
            var knownTopCpuFan = controllableFans.FirstOrDefault(f => f.Role != FanRole.GpuFan && f.Placement == FanPlacement.Top);
            var cpuSensFans = controllableFans
                .Where(f => f.Role != FanRole.GpuFan &&
                            (knownTopCpuFan == null || !f.Id.Equals(knownTopCpuFan.Id, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            var cpuPerFanDelta = new Dictionary<string, (double CpuEquivDegPer10, double BenchGainPctPer10, double BoardCoolPer10, string? BestBoardId, double Tau)>();
            if (cpuSensFans.Count > 0)
            {
                // Re-anchor at 45% right after low-speed soak so per-fan 85% perturbations compare against adjacent soaked state!
                var cpuRef = await WaitAdaptiveThermalStepAsync(
                    "CPU 回归 45% 紧邻基准", "CPU", midCmds, controllableFans, trackGpu: false,
                    true, reAnchorMin, reAnchorMin * 1.6, Math.Min(steadyWindow, 12.0), profile.AmbientDbfsA, 23, 25, ct);

                for (int i = 0; i < cpuSensFans.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var fan = cpuSensFans[i];
                    _currentlySweepingFanId = fan.Id;
                    _currentlySweepingFanName = fan.Name;
                    var perturb = new Dictionary<string, float>(midCmds) { [fan.Id] = 85f };
                    double pStart = 25 + 12.0 * i / Math.Max(1, cpuSensFans.Count);
                    double pEnd = 25 + 12.0 * (i + 1) / Math.Max(1, cpuSensFans.Count);
                    var rec = await WaitAdaptiveThermalStepAsync(
                        $"CPU 灵敏度 {fan.Name} 85%", "CPU", perturb, new List<FanControlChannel> { fan }, trackGpu: false,
                        useFastExtrap, minDwell * 0.85, maxDwell * 0.75, steadyWindow, profile.AmbientDbfsA, pStart, pEnd, ct);
                    profile.ThermalSteps.Add(rec);
                    profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, rec.AvgCpuClockMhz);
                    profile.PeakCpuBenchScore = Math.Max(profile.PeakCpuBenchScore, rec.AvgCpuBenchScore);

                    double benchGainPct = (cpuRef.AvgCpuBenchScore > 100 && rec.AvgCpuBenchScore > 100)
                        ? ((rec.AvgCpuBenchScore - cpuRef.AvgCpuBenchScore) / cpuRef.AvgCpuBenchScore) * 100.0
                        : 0.0;

                    double equivCoolPer10 = ComputePowerNormalizedCoolingPer10Pct(
                        baseTemp: cpuRef.EquilibriumCpuTempC, basePower: cpuRef.AvgCpuPowerW, baseClock: cpuRef.AvgCpuClockMhz,
                        testTemp: rec.EquilibriumCpuTempC, testPower: rec.AvgCpuPowerW, testClock: rec.AvgCpuClockMhz,
                        ambientRef: Math.Max(25.0, profile.BaseCpuIdleC - 8.0), stepPct: 40.0,
                        benchGainPct: benchGainPct);

                    var (boardDropPer10, bestBoardId) = ComputeBestBoardSensorCoolingPer10Pct(cpuRef.BoardTemps, rec.BoardTemps, cpuMirrorBoardIds, 40.0);
                    cpuPerFanDelta[fan.Id] = (equivCoolPer10, benchGainPct / 4.0, boardDropPer10, bestBoardId, rec.TimeConstantSec);
                    _log.Info("Stage2", $"CPU 灵敏度 [{fan.Name}]: ΔT={cpuRef.EquilibriumCpuTempC - rec.EquilibriumCpuTempC:F2}°C, 算力 {cpuRef.CpuBenchNormalized:F4}x→{rec.CpuBenchNormalized:F4}x ({benchGainPct:+0.00;-0.00}%), 功耗 {cpuRef.AvgCpuPowerW:F0}→{rec.AvgCpuPowerW:F0}W, 主板最优降温={boardDropPer10:F2}°C/10% => CPU等效={equivCoolPer10:F2}°C/10%");

                    if (i < cpuSensFans.Count - 1)
                    {
                        cpuRef = await WaitAdaptiveThermalStepAsync(
                            "CPU 回归 45% 紧邻基准", "CPU", midCmds, new List<FanControlChannel> { fan }, trackGpu: false,
                            true, reAnchorMin * 0.75, reAnchorMin * 1.3, Math.Min(steadyWindow, 10.0), profile.AmbientDbfsA, pEnd, pEnd, ct);
                    }
                }
            }
            else
            {
                _log.Info("Stage2", "拓扑剪枝：单烤 CPU 跳过显卡扇，顶置冷排直接合并至 30/50/70/90% 拐点阶梯同步测算灵敏度");
            }

            // 2A-2. Multi-step CPU Radiator Inflection Sweep (30% -> 50% -> 70% -> 90%) to find real performance-per-dBA knee!
            var cpuInflectionMap = new Dictionary<string, (List<CpuInflectionPoint> Curve, double KneePct)>(StringComparer.OrdinalIgnoreCase);
            var primaryCpuFan = knownTopCpuFan
                ?? controllableFans
                    .Where(f => f.Role != FanRole.GpuFan)
                    .OrderByDescending(f => cpuPerFanDelta.TryGetValue(f.Id, out var d) ? d.CpuEquivDegPer10 : 0.0)
                    .FirstOrDefault(f => cpuPerFanDelta.TryGetValue(f.Id, out var d) && d.CpuEquivDegPer10 >= 0.25);

            if (primaryCpuFan != null)
            {
                _currentlySweepingFanId = primaryCpuFan.Id;
                _currentlySweepingFanName = primaryCpuFan.Name;
                var fanAc = profile.FanAcoustics.FirstOrDefault(a => a.FanId.Equals(primaryCpuFan.Id, StringComparison.OrdinalIgnoreCase));
                float[] kneeSteps = { 30f, 50f, 70f, 90f };
                double kneeMin = _fastSimulationTiming ? 0.7 : (useFastExtrap ? 18.0 : (isWaterCooling ? 34.0 : 22.0));
                double kneeMax = _fastSimulationTiming ? 1.5 : (useFastExtrap ? 36.0 : (isWaterCooling ? 60.0 : 42.0));
                var curvePts = new List<CpuInflectionPoint>();
                var kneeRecords = new List<(float Pct, ThermalStepRecord Rec)>();

                _log.Info("Stage2", $"启动 CPU 散热拐点阶梯测算 [{primaryCpuFan.Name}]: 30% -> 50% -> 70% -> 90%");
                for (int k = 0; k < kneeSteps.Length; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    float pct = kneeSteps[k];
                    var kCmds = new Dictionary<string, float>(midCmds) { [primaryCpuFan.Id] = pct };
                    double pS = 37 + 11.0 * k / kneeSteps.Length;
                    double pE = 37 + 11.0 * (k + 1) / kneeSteps.Length;
                    var kRec = await WaitAdaptiveThermalStepAsync(
                        $"CPU 拐点阶梯 {primaryCpuFan.Name} {pct:F0}%", "CPU", kCmds, new List<FanControlChannel> { primaryCpuFan }, trackGpu: false,
                        true, kneeMin, kneeMax, Math.Min(steadyWindow, 14.0), profile.AmbientDbfsA, pS, pE, ct);
                    profile.ThermalSteps.Add(kRec);
                    profile.PeakCpuClockMhz = Math.Max(profile.PeakCpuClockMhz, kRec.AvgCpuClockMhz);
                    profile.PeakCpuBenchScore = Math.Max(profile.PeakCpuBenchScore, kRec.AvgCpuBenchScore);
                    kneeRecords.Add((pct, kRec));

                    double rpmEst = fanAc?.InterpolateRpm(pct) ?? 0;
                    double dbaEst = fanAc?.InterpolateDeltaDba(pct) ?? kRec.EquilibriumDeltaDba;
                    curvePts.Add(new CpuInflectionPoint
                    {
                        Percent = pct,
                        Rpm = Math.Round(rpmEst, 0),
                        BenchNormalized = kRec.CpuBenchNormalized > 0 ? kRec.CpuBenchNormalized : 1.0,
                        DeltaDba = Math.Round(dbaEst, 2),
                        CpuPowerW = kRec.AvgCpuPowerW,
                        CpuTempC = kRec.EquilibriumCpuTempC,
                        CpuClockMhz = kRec.AvgCpuClockMhz
                    });
                }

                // When Top radiator skipped its redundant standalone 85% probe, derive its exact CPU sensitivity from 30%/50% -> 90% knee records!
                if (!cpuPerFanDelta.ContainsKey(primaryCpuFan.Id) && kneeRecords.Count >= 4)
                {
                    var rec30 = kneeRecords[0].Rec;
                    var rec50 = kneeRecords[1].Rec;
                    var rec90 = kneeRecords[^1].Rec;
                    double ambRef = Math.Max(25.0, profile.BaseCpuIdleC - 8.0);

                    double bench30To90 = (rec30.AvgCpuBenchScore > 100 && rec90.AvgCpuBenchScore > 100)
                        ? ((rec90.AvgCpuBenchScore - rec30.AvgCpuBenchScore) / rec30.AvgCpuBenchScore) * 100.0
                        : 0.0;
                    double bench50To90 = (rec50.AvgCpuBenchScore > 100 && rec90.AvgCpuBenchScore > 100)
                        ? ((rec90.AvgCpuBenchScore - rec50.AvgCpuBenchScore) / rec50.AvgCpuBenchScore) * 100.0
                        : 0.0;

                    double cool30To90 = ComputePowerNormalizedCoolingPer10Pct(
                        rec30.EquilibriumCpuTempC, rec30.AvgCpuPowerW, rec30.AvgCpuClockMhz,
                        rec90.EquilibriumCpuTempC, rec90.AvgCpuPowerW, rec90.AvgCpuClockMhz,
                        ambRef, 60.0, bench30To90);
                    double cool50To90 = ComputePowerNormalizedCoolingPer10Pct(
                        rec50.EquilibriumCpuTempC, rec50.AvgCpuPowerW, rec50.AvgCpuClockMhz,
                        rec90.EquilibriumCpuTempC, rec90.AvgCpuPowerW, rec90.AvgCpuClockMhz,
                        ambRef, 40.0, bench50To90);

                    double equivCoolPer10 = Math.Max(cool30To90, cool50To90);
                    double bestBenchPer10 = Math.Max(bench30To90 / 6.0, bench50To90 / 4.0);
                    var (boardDropPer10, bestBoardId) = ComputeBestBoardSensorCoolingPer10Pct(rec30.BoardTemps, rec90.BoardTemps, cpuMirrorBoardIds, 60.0);
                    double avgTau = kneeRecords.Select(x => x.Rec.TimeConstantSec).Where(t => t > 0 && t < 200).DefaultIfEmpty(rec90.TimeConstantSec).Average();

                    cpuPerFanDelta[primaryCpuFan.Id] = (equivCoolPer10, bestBenchPer10, boardDropPer10, bestBoardId, avgTau);
                    _log.Info("Stage2", $"CPU 灵敏度（由拐点阶梯同步推导）[{primaryCpuFan.Name}]: 30%→90% ΔT={rec30.EquilibriumCpuTempC - rec90.EquilibriumCpuTempC:F2}°C, 功耗 {rec30.AvgCpuPowerW:F0}→{rec90.AvgCpuPowerW:F0}W, 算力 {bench30To90:+0.00;-0.00}% => CPU等效={equivCoolPer10:F2}°C/10%");
                }

                double kneePct = FindCpuInflectionKneePercent(curvePts);
                cpuInflectionMap[primaryCpuFan.Id] = (curvePts, kneePct);
                _log.Info("Stage2", $"CPU 拐点测算完成 [{primaryCpuFan.Name}]: 推荐效率拐点={kneePct:F0}%, 阶梯={string.Join(", ", curvePts.Select(x => $"{x.Percent:F0}%:{x.BenchNormalized:F4}x(+{x.DeltaDba:F1}dB)"))}");
            }

            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;

            StartLoad(cpu: 0f, gpu: 0f);
            await DelayScaledAsync(2000, ct);

            // 2B. GPU Full-Power Burn (FurMark 2 CLI) + Power Gate + Heat Soak
            Emit("阶段 3-2 烤机散热", "启动 GPU 满载烤机并校验功耗", 49, conv: "校验功耗");
            StartLoad(cpu: 0f, gpu: 1.0f);
            await WaitForPowerGateAsync(isGpu: true, idlePowerW: profile.IdleGpuPowerW, minRiseW: 50.0, minAbsW: 90.0, progressPct: 50, ct);

            // GPU sensors on many cards report 1°C integer steps; allow high-confidence exponential early-exit & slightly tighter 14s window
            double gpuBaseMin = _fastSimulationTiming ? 1.0 : (useFastExtrap ? 20.0 : 28.0);
            double gpuBaseMax = _fastSimulationTiming ? 2.4 : (useFastExtrap ? 55.0 : 75.0);
            double gpuSteadyWindow = _fastSimulationTiming ? 0.8 : 14.0;

            var gpuBase = await WaitAdaptiveThermalStepAsync(
                "GPU 满载基准", "GPU", midCmds, controllableFans, trackGpu: true,
                allowFastExtrapolation: true, gpuBaseMin, gpuBaseMax, gpuSteadyWindow, profile.AmbientDbfsA, 51, 57, ct);
            profile.ThermalSteps.Add(gpuBase);
            profile.BaseGpuLoadBaselineC = gpuBase.EquilibriumGpuTempC;
            profile.BaseGpuLoadHotspotC = gpuBase.EquilibriumGpuHotspotC;
            profile.PeakGpuClockMhz = Math.Max(profile.PeakGpuClockMhz, gpuBase.AvgGpuClockMhz);
            var gpuLoadBoardTemps = gpuBase.BoardTemps;

            var gpuLowCmds = WithPumpPins(controllableFans.ToDictionary(f => f.Id, f =>
            {
                float minEff = (float)(profile.FanAcoustics.FirstOrDefault(a => a.FanId == f.Id)?.MinEffectivePercent ?? 25);
                return f.Role == FanRole.GpuFan ? Math.Max(32f, minEff) : Math.Max(25f, minEff);
            }));
            var gpuLow = await WaitAdaptiveThermalStepAsync(
                "GPU 低速掉频摸底", "GPU", gpuLowCmds, controllableFans, trackGpu: true,
                allowFastExtrapolation: true, gpuBaseMin * 0.85, gpuBaseMax * 0.85, gpuSteadyWindow, profile.AmbientDbfsA, 57, 62, ct, isLowSpeedProbe: true);
            profile.ThermalSteps.Add(gpuLow);

            // Topology-aware GPU sensitivity pruning:
            //  - Always measure GPU fan & any unassigned fan
            //  - Skip explicitly placed Top radiator and Rear/Front/Bottom chassis fans (measured cleanly in 500W Dual-Load right next!)
            var gpuSensFans = controllableFans
                .Where(f => f.Role == FanRole.GpuFan || f.Placement == FanPlacement.Unassigned)
                .ToList();

            var gpuPerFanDelta = new Dictionary<string, (double GpuEquivDegPer10, double BoardCoolPer10, string? BestBoardId, double Tau)>();
            if (gpuSensFans.Count > 0)
            {
                var gpuRef = await WaitAdaptiveThermalStepAsync(
                    "GPU 回归 45% 紧邻基准", "GPU", midCmds, controllableFans, trackGpu: true,
                    true, reAnchorMin, reAnchorMin * 1.5, Math.Min(gpuSteadyWindow, 12.0), profile.AmbientDbfsA, 62, 64, ct);

                for (int i = 0; i < gpuSensFans.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var fan = gpuSensFans[i];
                    _currentlySweepingFanId = fan.Id;
                    _currentlySweepingFanName = fan.Name;
                    var perturb = new Dictionary<string, float>(midCmds) { [fan.Id] = 85f };
                    double pStart = 64 + 12.0 * i / Math.Max(1, gpuSensFans.Count);
                    double pEnd = 64 + 12.0 * (i + 1) / Math.Max(1, gpuSensFans.Count);
                    var rec = await WaitAdaptiveThermalStepAsync(
                        $"GPU 灵敏度 {fan.Name} 85%", "GPU", perturb, new List<FanControlChannel> { fan }, trackGpu: true,
                        allowFastExtrapolation: true, gpuBaseMin * 0.8, gpuBaseMax * 0.75, gpuSteadyWindow, profile.AmbientDbfsA, pStart, pEnd, ct);
                    profile.ThermalSteps.Add(rec);
                    profile.PeakGpuClockMhz = Math.Max(profile.PeakGpuClockMhz, rec.AvgGpuClockMhz);

                    double baseComposite = Math.Max(gpuRef.EquilibriumGpuTempC, gpuRef.EquilibriumGpuHotspotC - 14.0);
                    double testComposite = Math.Max(rec.EquilibriumGpuTempC, rec.EquilibriumGpuHotspotC - 14.0);
                    double gpuCoolPer10 = ComputePowerNormalizedCoolingPer10Pct(
                        baseTemp: baseComposite, basePower: gpuRef.AvgGpuPowerW, baseClock: gpuRef.AvgGpuClockMhz,
                        testTemp: testComposite, testPower: rec.AvgGpuPowerW, testClock: rec.AvgGpuClockMhz,
                        ambientRef: Math.Max(25.0, profile.BaseGpuIdleC - 8.0), stepPct: 40.0);

                    var (boardDropPer10, bestBoardId) = ComputeBestBoardSensorCoolingPer10Pct(gpuRef.BoardTemps, rec.BoardTemps, cpuMirrorBoardIds, 40.0);
                    gpuPerFanDelta[fan.Id] = (gpuCoolPer10, boardDropPer10, bestBoardId, rec.TimeConstantSec);
                    _log.Info("Stage2", $"GPU 灵敏度 [{fan.Name}]: Core {gpuRef.EquilibriumGpuTempC:F1}→{rec.EquilibriumGpuTempC:F1}°C, Hot {gpuRef.EquilibriumGpuHotspotC:F1}→{rec.EquilibriumGpuHotspotC:F1}°C, 主板最优降温={boardDropPer10:F2}°C/10% => GPU等效={gpuCoolPer10:F2}°C/10%");

                    if (i < gpuSensFans.Count - 1)
                    {
                        gpuRef = await WaitAdaptiveThermalStepAsync(
                            "GPU 回归 45% 紧邻基准", "GPU", midCmds, new List<FanControlChannel> { fan }, trackGpu: true,
                            true, reAnchorMin * 0.75, reAnchorMin * 1.3, Math.Min(gpuSteadyWindow, 10.0), profile.AmbientDbfsA, pEnd, pEnd, ct);
                    }
                }
            }
            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;

            // 2C. Thorough 100% CPU + 100% GPU Dual-Load Heat-Soak + Chassis Airflow Fan Calibration (FurMark 2 stays alive!)
            Emit("阶段 3-2 烤机散热", "启动 100% 双烤充分热浸冷却液与机箱", 77, conv: "双烤热浸");
            StartLoad(cpu: 1.0f, gpu: 1.0f);
            var dualCmds = WithPumpPins(controllableFans.ToDictionary(f => f.Id, _ => 55f));
            double dualSoakMin = _fastSimulationTiming ? 1.2 : (useFastExtrap ? (isWaterCooling ? 50.0 : 32.0) : (isWaterCooling ? 105.0 : 65.0));
            double dualSoakMax = _fastSimulationTiming ? 2.8 : (useFastExtrap ? (isWaterCooling ? 95.0 : 65.0) : (isWaterCooling ? 190.0 : 125.0));

            var dualStep = await WaitAdaptiveThermalStepAsync(
                "双烤满载热浸平衡", "Dual", dualCmds, controllableFans, trackGpu: false,
                useFastExtrap, dualSoakMin, dualSoakMax, steadyWindow, profile.AmbientDbfsA, 77, 87, ct);
            profile.ThermalSteps.Add(dualStep);
            var dualBoardTemps = dualStep.BoardTemps;

            profile.DualLoadCpuBenchRatio = dualStep.CpuBenchNormalized > 0 ? dualStep.CpuBenchNormalized : 1.0;
            profile.DualLoadCpuPenaltyC = ComputeDualLoadCpuPenaltyC(
                singleTempC: cpuBase.EquilibriumCpuTempC,
                singlePowerW: cpuBase.AvgCpuPowerW,
                singleClockMhz: cpuBase.AvgCpuClockMhz,
                dualTempC: dualStep.EquilibriumCpuTempC,
                dualPowerW: dualStep.AvgCpuPowerW,
                dualClockMhz: dualStep.AvgCpuClockMhz,
                dualBenchRatio: profile.DualLoadCpuBenchRatio,
                ambientRefC: Math.Max(25.0, profile.BaseCpuIdleC - 8.0));
            profile.DualLoadGpuPenaltyC = Math.Clamp(dualStep.EquilibriumGpuTempC - gpuBase.EquilibriumGpuTempC + 1.0, 0.5, 12.0);
            _log.Info("Stage2", $"双烤满载热浸完成 ({dualStep.DurationSec:F0}s): CPU={dualStep.EquilibriumCpuTempC:F1}°C ({cpuBase.AvgCpuPowerW:F0}W→{dualStep.AvgCpuPowerW:F0}W, {dualStep.AvgCpuClockMhz:F0}MHz, {dualStep.CpuBenchNormalized:F4}x), GPU={dualStep.EquilibriumGpuTempC:F1}°C/Hot={dualStep.EquilibriumGpuHotspotC:F1}°C ({dualStep.AvgGpuPowerW:F0}W), CPU等效积热惩罚={profile.DualLoadCpuPenaltyC:F2}°C");

            // Dual-Load Chassis Airflow Fan Sensitivity (Rear / Front / Bottom fans under real 500W heat dump!)
            var dualPerFanDelta = new Dictionary<string, (double BoardDropPer10, string? BestBoardId, double CpuBenchGainPer10, double GpuHotDropPer10, double CombinedScore)>(StringComparer.OrdinalIgnoreCase);
            var airflowFans = controllableFans
                .Where(f => f.Role != FanRole.GpuFan && f.Placement != FanPlacement.Top && f.Placement != FanPlacement.Pump)
                .ToList();

            double airflowMin = _fastSimulationTiming ? 0.8 : (useFastExtrap ? 22.0 : 38.0);
            double airflowMax = _fastSimulationTiming ? 1.8 : (useFastExtrap ? 45.0 : 75.0);

            for (int a = 0; a < airflowFans.Count; a++)
            {
                ct.ThrowIfCancellationRequested();
                var cf = airflowFans[a];
                _currentlySweepingFanId = cf.Id;
                _currentlySweepingFanName = cf.Name;

                double pS = 87 + 11.0 * a / Math.Max(1, airflowFans.Count);
                double pM = 87 + 11.0 * (a + 0.5) / Math.Max(1, airflowFans.Count);
                double pE = 87 + 11.0 * (a + 1.0) / Math.Max(1, airflowFans.Count);

                var lowAirCmds = new Dictionary<string, float>(dualCmds) { [cf.Id] = 35f };
                var lowAirRec = await WaitAdaptiveThermalStepAsync(
                    $"双烤风道低速 {cf.Name} 35%", "Dual", lowAirCmds, new List<FanControlChannel> { cf }, trackGpu: true,
                    true, airflowMin, airflowMax, Math.Min(steadyWindow, 15.0), profile.AmbientDbfsA, pS, pM, ct);
                profile.ThermalSteps.Add(lowAirRec);

                var highAirCmds = new Dictionary<string, float>(dualCmds) { [cf.Id] = 85f };
                var highAirRec = await WaitAdaptiveThermalStepAsync(
                    $"双烤风道高速 {cf.Name} 85%", "Dual", highAirCmds, new List<FanControlChannel> { cf }, trackGpu: true,
                    true, airflowMin, airflowMax, Math.Min(steadyWindow, 15.0), profile.AmbientDbfsA, pM, pE, ct);
                profile.ThermalSteps.Add(highAirRec);

                var (dBoardPer10, dBestBoardId) = ComputeBestBoardSensorCoolingPer10Pct(lowAirRec.BoardTemps, highAirRec.BoardTemps, cpuMirrorBoardIds, 50.0);
                double dBenchGainPct = (lowAirRec.AvgCpuBenchScore > 100 && highAirRec.AvgCpuBenchScore > 100)
                    ? ((highAirRec.AvgCpuBenchScore - lowAirRec.AvgCpuBenchScore) / lowAirRec.AvgCpuBenchScore) * 100.0
                    : 0.0;
                double dGpuHotPer10 = Math.Max(
                    lowAirRec.EquilibriumGpuTempC - highAirRec.EquilibriumGpuTempC,
                    (lowAirRec.EquilibriumGpuHotspotC - highAirRec.EquilibriumGpuHotspotC) * 0.7) / 5.0;
                double combinedDual = Math.Max(0, dBoardPer10) + Math.Max(0, dBenchGainPct / 5.0) * 1.4 + Math.Max(0, dGpuHotPer10) * 0.65;

                dualPerFanDelta[cf.Id] = (dBoardPer10, dBestBoardId, dBenchGainPct / 5.0, dGpuHotPer10, combinedDual);
                _log.Info("Stage2", $"双烤风道标定 [{cf.Name}] (35%→85%): 主板降温={dBoardPer10:F2}°C/10%, CPU算力={dBenchGainPct:+0.00;-0.00}%, GPU等效={dGpuHotPer10:F2}°C/10%, 综合分={combinedDual:F2}");
            }
            _currentlySweepingFanId = null;
            _currentlySweepingFanName = null;

            StartLoad(cpu: 0f, gpu: 0f);

            LogBoardSensorCorrelation(profile, profile.IdleBoardTemps, cpuLoadBoardTemps, gpuLoadBoardTemps, dualBoardTemps, cpuMirrorBoardIds);

            var allAnalyzedFans = controllableFans.Concat(readOnlyFans).ToList();
            BuildSensitivityAndThrottleModels(profile, allAnalyzedFans, cpuPerFanDelta, gpuPerFanDelta, dualPerFanDelta, cpuInflectionMap, lowSpeedScoreDeclining);

            profile.CompletedStage = 2;
            Emit("阶段 3-2 烤机散热", "阶段 3-2 完成，请查看散热报告后进入阶段 3-3", 100, ReadAugmentedSnapshot(_ambientDbfsA), "等待确认");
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

            Emit("阶段 3-3 波动与延时", "短脉冲波动测绘中", 25, conv: "瞬态测绘中");
            profile.DynamicProfile = await RunTransientPulseTestAsync(controllableFans, profile, ct);
            profile.CompletedStage = 3;

            _log.Info("Calibration", "全部三阶段标定圆满完成！");
            Emit("阶段 3-3 波动与延时", "阶段 3 完成，已生成最优曲线模型", 100, ReadAugmentedSnapshot(_ambientDbfsA), "已完成");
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
        float? stage1IdleCpuGuardC = null,
        bool forceInitialDropWait = false)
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

        bool hasLargeDrop = forceInitialDropWait || watchedFans.Any(f =>
        {
            float tp = commands.TryGetValue(f.Id, out var c) ? c : f.CurrentPercent;
            double sr = startRpms.GetValueOrDefault(f.Id, f.CurrentRpm);
            return (tp - prevCmds.GetValueOrDefault(f.Id, 50f) <= -35f) || (sr >= 850 && tp <= 25f);
        });
        int maxWaitMs = hasLargeDrop ? 16500 : 9500;
        int minInitialWaitMs = forceInitialDropWait ? 5200 : 0;

        var sw = Stopwatch.StartNew();
        var history = watchedFans.ToDictionary(f => f.Id, _ => new Queue<double>());
        TelemetrySnapshot snap = ReadAugmentedSnapshot(ambRef);

        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            ct.ThrowIfCancellationRequested();
            snap = ReadAugmentedSnapshot(ambRef);
            CheckWatchdogOrThrow(snap);

            // Early exit to Stage 1 pump rescue guard before CPU gets anywhere near watchdog!
            if (stage1IdleCpuGuardC.HasValue && snap.CpuTempC >= stage1IdleCpuGuardC.Value)
            {
                _log.Warn("PumpGuard", $"等待转速期间空载 CPU 升至 {snap.CpuTempC:F1}°C (≥ {stage1IdleCpuGuardC.Value:F0}°C)，立即中断等待交由水泵保护接管");
                break;
            }

            bool allSettled = sw.ElapsedMilliseconds >= minInitialWaitMs;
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
                // Detect large deceleration both by command delta AND by real high RPM commanded to low PWM!
                bool isLargeDrop = pctDelta <= -25 || (startRpm >= 850 && targetPct <= 25);
                if (isLargeDrop && startRpm > 800 && curRpm > startRpm * 0.85 && sw.ElapsedMilliseconds < 8500)
                    hasMovedOrFlat = false;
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

            Emit(stage, $"{statusPrefix} ({string.Join(" ", statusParts.Take(3))} RPM)", progressPct, snap,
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

            Emit("阶段 3-2 烤机散热",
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
    /// Computes power-normalized thermal cooling effectiveness (°C per +10% PWM) plus PBO/Boost throughput & frequency gain.
    /// Prevents AMD PBO / Intel TVB thermal-wall frequency scaling from masking a radiator or case fan's true cooling contribution.
    /// </summary>
    private static double ComputePowerNormalizedCoolingPer10Pct(
        double baseTemp, double basePower, double baseClock,
        double testTemp, double testPower, double testClock,
        double ambientRef, double stepPct,
        double benchGainPct = 0.0)
    {
        double rawDrop = baseTemp - testTemp;
        double normalizedDrop = rawDrop;

        if (basePower >= 35.0 && testPower >= 35.0 && baseTemp > ambientRef + 5.0 && testTemp > ambientRef + 5.0)
        {
            double rBase = (baseTemp - ambientRef) / basePower;
            double rTest = (testTemp - ambientRef) / testPower;
            double rDropEquiv = (rBase - rTest) * basePower;
            normalizedDrop = Math.Max(rawDrop, rDropEquiv);
        }

        // Under PBO thermal ceiling, higher fan speed preserves sustained multi-core benchmark throughput & clocks!
        double clockBonus = Math.Max(0, (testClock - baseClock) / 60.0) * 0.6;
        double benchBonus = Math.Max(0, benchGainPct) * 1.8;
        return (normalizedDrop + Math.Max(clockBonus, benchBonus)) / (stepPct / 10.0);
    }

    private Dictionary<string, double> CaptureBoardTempsById(TelemetrySnapshot snap)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _hw.GetTempSensors().Where(s => s.Category == TempSensorCategory.VrmOrBoard))
        {
            if (snap.Temperatures.TryGetValue(t.Id, out var v) && v >= 10 && v <= 120)
                map[t.Id] = Math.Round(v, 2);
        }
        return map;
    }

    private static (double BestDropPer10, string? BestSensorId) ComputeBestBoardSensorCoolingPer10Pct(
        Dictionary<string, double> prevBoard,
        Dictionary<string, double> testBoard,
        HashSet<string> excludedMirrorIds,
        double stepPct)
    {
        double bestDrop = 0.0;
        string? bestId = null;
        foreach (var (sId, prevVal) in prevBoard)
        {
            if (excludedMirrorIds.Contains(sId)) continue;
            if (!testBoard.TryGetValue(sId, out var testVal)) continue;
            double drop = prevVal - testVal;
            if (drop > bestDrop)
            {
                bestDrop = drop;
                bestId = sId;
            }
        }
        return (bestDrop / (stepPct / 10.0), bestId);
    }

    private void LogBoardSensorCorrelation(
        CalibrationProfile profile,
        Dictionary<string, double> idle,
        Dictionary<string, double> cpuLoad,
        Dictionary<string, double> gpuLoad,
        Dictionary<string, double> dualLoad,
        HashSet<string> cpuMirrorBoardIds)
    {
        var sensorById = _hw.GetTempSensors().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var (sId, idleV) in idle)
        {
            if (cpuMirrorBoardIds.Contains(sId)) continue;

            double cRise = cpuLoad.TryGetValue(sId, out var cv) ? cv - idleV : 0;
            double gRise = gpuLoad.TryGetValue(sId, out var gv) ? gv - idleV : 0;
            double dRise = dualLoad.TryGetValue(sId, out var dv) ? dv - idleV : 0;
            double maxRise = Math.Max(Math.Max(cRise, gRise), dRise);

            string friendly = sensorById.TryGetValue(sId, out var info) ? info.Name : sId;
            string role = maxRise < 1.2 ? "冷区测温点"
                : cRise >= gRise + 2.0 ? "主板 VRM 热区"
                : "机箱内部热区";

            if (maxRise >= 1.2)
                profile.BoardSensorRoles[friendly] = $"{role} (+{maxRise:F1}°C)";

            _log.Info("Sensors", $"主板测温归类 [{friendly} ({sId})]: 待机={idleV:F1}°C, CPU烤+{cRise:F1}°C, GPU烤+{gRise:F1}°C, 双烤+{dRise:F1}°C => {role}");
        }
    }

    /// <summary>
    /// Computes power-normalized thermal resistance increase under 100% CPU+GPU dual-load,
    /// accurately capturing AMD PBO thermal-wall power loss (e.g. 176W -> 160W at pinned ~94°C).
    /// </summary>
    public static double ComputeDualLoadCpuPenaltyC(
        double singleTempC, double singlePowerW, double singleClockMhz,
        double dualTempC, double dualPowerW, double dualClockMhz,
        double dualBenchRatio, double ambientRefC)
    {
        double rawTempRise = Math.Max(0, dualTempC - singleTempC);

        double resistanceEquivRise = 0;
        if (singlePowerW >= 40.0 && dualPowerW >= 40.0 &&
            singleTempC > ambientRefC + 8.0 && dualTempC > ambientRefC + 8.0)
        {
            double rSingle = (singleTempC - ambientRefC) / singlePowerW;
            double rDual = (dualTempC - ambientRefC) / dualPowerW;
            if (rDual > rSingle)
                resistanceEquivRise = (rDual - rSingle) * singlePowerW;
        }

        double benchEquivRise = Math.Max(0, (1.0 - dualBenchRatio) * 100.0) * 1.4;
        double clockEquivRise = (singleClockMhz >= 1500 && dualClockMhz > 0 && singleClockMhz > dualClockMhz)
            ? ((singleClockMhz - dualClockMhz) / 65.0) * 1.1
            : 0;

        double combined = Math.Max(
            Math.Max(rawTempRise, resistanceEquivRise),
            Math.Max(benchEquivRise, clockEquivRise));

        return Math.Round(Math.Clamp(combined, 0.5, 16.0), 2);
    }

    /// <summary>
    /// Re-anchors a single fan's acoustic points strictly to its own local quiet floor (immune to cross-fan OS AGC drift)
    /// and applies gentle monotonic upward-spike suppression against transient mouse clicks or coughs.
    /// </summary>
    public static void FinalizePerFanAcousticCurve(FanAcousticProfile ac, double preFanFloorDbfs, bool useLocalRawFloor)
    {
        if (ac.Points.Count == 0) return;

        var ordered = ac.Points.OrderBy(p => p.CommandPercent).ToList();

        if (useLocalRawFloor)
        {
            var lowRaw = ordered
                .Where(p => p.CommandPercent <= 25 && p.RawDbfsA > -105.0 && p.RawDbfsA < -10.0)
                .Select(p => p.RawDbfsA)
                .ToList();

            double localFloor = preFanFloorDbfs;
            if (lowRaw.Count > 0)
                localFloor = Math.Min(localFloor, lowRaw.Min());

            foreach (var pt in ordered)
                pt.RelativeDba = Math.Round(Math.Max(0, pt.RawDbfsA - localFloor), 2);
        }

        // Gentle backward monotonic envelope: eliminates non-physical upward spikes (e.g. a mouse click at 40%
        // or jitter at 0 RPM) without artificially inflating clean higher-RPM neighbors.
        var rel = ordered.Select(p => p.RelativeDba).ToArray();
        var clipped = new bool[rel.Length];
        for (int i = rel.Length - 2; i >= 0; i--)
        {
            if (rel[i] > rel[i + 1])
            {
                rel[i] = rel[i + 1];
                clipped[i] = true;
            }
        }

        // Smooth interior clipped spikes via linear interpolation between clean neighbors (keeps 0-RPM flat at 0.0)
        for (int i = 1; i < rel.Length - 1; i++)
        {
            if (clipped[i] && ordered[i].Rpm >= 150 && rel[i + 1] > rel[i - 1])
            {
                double span = Math.Max(1.0, ordered[i + 1].CommandPercent - ordered[i - 1].CommandPercent);
                double t = (ordered[i].CommandPercent - ordered[i - 1].CommandPercent) / span;
                rel[i] = rel[i - 1] + t * (rel[i + 1] - rel[i - 1]);
            }
        }

        for (int i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Rpm < 50 && ordered[i].CommandPercent <= 5)
                ordered[i].RelativeDba = 0.0;
            else
                ordered[i].RelativeDba = Math.Round(Math.Max(0, rel[i]), 2);
        }

        ac.MaxDeltaDba = Math.Round(ordered.Max(p => p.RelativeDba), 2);
    }

    /// <summary>
    /// Computes trimmed acoustic energy average (Leq in dB) after discarding transient impulse outliers.
    /// </summary>
    public static double ComputeTrimmedEnergyAverageDb(IReadOnlyList<double> dbSamples)
    {
        if (dbSamples.Count == 0) return -80.0;
        var sorted = dbSamples.Where(double.IsFinite).OrderBy(v => v).ToList();
        if (sorted.Count == 0) return -80.0;

        int trim = sorted.Count >= 6 ? Math.Max(1, sorted.Count / 5) : (sorted.Count >= 4 ? 1 : 0);
        int take = Math.Max(1, sorted.Count - 2 * trim);
        double sumPower = 0;
        for (int i = trim; i < trim + take; i++)
            sumPower += Math.Pow(10.0, sorted[i] / 10.0);

        return 10.0 * Math.Log10(Math.Max(1e-12, sumPower / take));
    }

    private async Task<double> SampleAudioOnlyDbfsAsync(int durationMs, string label, double pct, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? Math.Min(90, durationMs) : durationMs;
        int steps = Math.Max(5, scaled / (_fastSimulationTiming ? 20 : 180));
        var vals = new List<double>(steps);
        DateTime lastSampleUtc = DateTime.MinValue;

        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(scaled / steps, ct);
            var (db, _, _, ts) = await ReadFreshAudioMetricsAsync(lastSampleUtc, ct);
            lastSampleUtc = ts;
            vals.Add(db);

            if (!_fastSimulationTiming && i % 2 == 0)
                Emit("阶段 3-1 声学扫频", $"{label} 第 {i + 1} 次 {db:F1} dBFS(A)", pct, conv: "收音中");
        }

        return ComputeTrimmedEnergyAverageDb(vals);
    }

    private async Task<(double AvgDb, double PeakHz, double Tonality)> SampleAudioWindowOnlyAsync(int durationMs, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? 75 : durationMs;
        int steps = Math.Max(5, scaled / (_fastSimulationTiming ? 20 : 150));
        var dbs = new List<double>(steps);
        var validHz = new List<double>(steps);
        double bestTon = -1, bestHz = 0;
        DateTime lastSampleUtc = DateTime.MinValue;

        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(scaled / steps, ct);
            var (db, hz, ton, ts) = await ReadFreshAudioMetricsAsync(lastSampleUtc, ct);
            lastSampleUtc = ts;
            dbs.Add(db);
            if (hz > 0) validHz.Add(hz);
            if (hz > 0 && ton > bestTon) { bestTon = ton; bestHz = hz; }
        }

        if (bestHz <= 0 && validHz.Count > 0)
        {
            validHz.Sort();
            bestHz = validHz[validHz.Count / 2];
        }

        return (ComputeTrimmedEnergyAverageDb(dbs), bestHz, Math.Max(0, bestTon));
    }

    private async Task<double> SampleAudioHoldWithProgressAsync(int holdMs, string label, double pctStart, double pctEnd, CancellationToken ct)
    {
        int scaled = _fastSimulationTiming ? 120 : holdMs;
        int interval = _fastSimulationTiming ? 20 : 200;
        int steps = Math.Max(5, scaled / interval);
        var vals = new List<double>(steps);
        var sw = Stopwatch.StartNew();
        DateTime lastSampleUtc = DateTime.MinValue;

        for (int i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(interval, ct);
            var (db, _, _, ts) = await ReadFreshAudioMetricsAsync(lastSampleUtc, ct);
            lastSampleUtc = ts;
            vals.Add(db);

            double frac = (i + 1.0) / steps;
            double sec = Math.Min(holdMs / 1000.0, sw.Elapsed.TotalSeconds);
            Emit("收音校验", $"{label} 已持续 {sec:F1}s {db:F1} dBFS(A)",
                pctStart + (pctEnd - pctStart) * frac, conv: $"{label} {sec:F0}s");
        }

        return ComputeTrimmedEnergyAverageDb(vals);
    }

    /// <summary>
    /// Reads a verified fresh audio sample (age &lt; 1.5s, preferring distinct timestamps).
    /// NEVER silently injects a fake hardcoded -60.0 dBFS on disconnect: waits through brief Wi-Fi jitter
    /// and notifies user to wake mobile mic if interrupted before safely aborting.
    /// </summary>
    private async Task<(double DbfsA, double PeakHz, double Tonality, DateTime TimestampUtc)> ReadFreshAudioMetricsAsync(
        DateTime previousSampleUtc,
        CancellationToken ct)
    {
        if (_hw.Mode == ControlBackendMode.Simulated)
        {
            var s = _hw.SampleTelemetry();
            return (s.AudioDbfsA, s.AudioPeakHz, s.AudioTonalityDb, DateTime.UtcNow);
        }

        if (_audio == null)
            return (-80.0, 0.0, 0.0, DateTime.UtcNow);

        // Wait briefly for a genuinely fresh packet so we never average the exact same frozen frame repeatedly
        var waitSw = Stopwatch.StartNew();
        bool alertedUser = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var a = _audio.LatestSample;
            double ageSec = (DateTime.UtcNow - a.TimestampUtc).TotalSeconds;
            bool isFresh = _audio.IsConnected && ageSec >= -1.0 && ageSec < 1.5;
            bool isNewer = a.TimestampUtc > previousSampleUtc;

            if (isFresh && (isNewer || waitSw.ElapsedMilliseconds >= 260))
            {
                if (alertedUser)
                    _log.Info("Audio", $"麦克风信号已恢复 ({a.DbfsA:F1} dBFS)，继续采音");
                return (a.DbfsA, a.PeakFrequencyHz, a.TonalityProminenceDb, a.TimestampUtc);
            }

            if (!isFresh && waitSw.ElapsedMilliseconds >= 4500 && !alertedUser)
            {
                alertedUser = true;
                _log.Warn("Audio", $"麦克风已连续 {waitSw.Elapsed.TotalSeconds:F1}s 未收到新鲜样本 (Age={ageSec:F1}s)，暂停等待重连...");
                Emit("阶段 3-1 声学扫频", "收音信号中断，请点亮手机收音页等待自动重连...", _lastEmittedPercent, conv: "等待麦克风重连");
                AttentionRequested?.Invoke("收音信号中断", "手机麦克风已断流，请点亮手机屏幕保持收音页面在前台，系统正在等待自动重连。");
            }

            if (waitSw.ElapsedMilliseconds >= 30000)
            {
                throw new InvalidOperationException("麦克风信号中断超过 30 秒，已安全中止测算以防止写入失真噪音数据。请点亮手机收音页面确认已连接后重试。");
            }

            await Task.Delay(_fastSimulationTiming ? 15 : 100, ct);
        }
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
            await SetAndWaitFansSettledAsync(fanCommands, changedFans, "阶段 3-2 烤机散热", $"{phaseName} 调速到位中", progressStart, ct);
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
        var cpuScoreSeries = new List<(double TSec, double Score)>();
        var boardSamples = new Dictionary<string, List<double>>(StringComparer.OrdinalIgnoreCase);
        var boardSensorIds = _hw.GetTempSensors().Where(s => s.Category == TempSensorCategory.VrmOrBoard).Select(s => s.Id).ToList();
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
            if (snap.CpuBenchScore > 10) cpuScoreSeries.Add((tSec, snap.CpuBenchScore));

            foreach (var bId in boardSensorIds)
            {
                if (snap.Temperatures.TryGetValue(bId, out var bv) && bv >= 10 && bv <= 120)
                {
                    if (!boardSamples.TryGetValue(bId, out var bl))
                        boardSamples[bId] = bl = new List<double>();
                    bl.Add(bv);
                }
            }

            dbs.Add(snap.AudioDeltaDba);
            cpuThrottled |= snap.CpuThermalThrottle;
            gpuThrottled |= snap.GpuThermalThrottle;

            eval = ThermalConvergence.Evaluate(
                series,
                allowFastExtrapolation,
                minDwellSec: minDwellSec,
                maxDwellSec: maxDwellSec,
                steadyDriftThresholdC: _fastSimulationTiming ? 0.65 : (trackGpu ? 0.45 : 0.35),
                steadyWindowSec: steadyWindowSec);

            double frac = Math.Clamp(tSec / Math.Max(minDwellSec * 1.4, 1.0), 0, 0.95);
            Emit("阶段 3-2 烤机散热",
                $"{phaseName} 采样进行中",
                progressStart + (progressEnd - progressStart) * frac, snap, eval.StatusText);

            if (eval.IsDone) break;

            // In low-speed throttle probes, gracefully conclude once approaching thermal ceiling so we record
            // the throttle boundary safely without tripping the emergency 100°C/108°C watchdog abort!
            if (isLowSpeedProbe && (snap.CpuTempC >= 96f || snap.GpuTempC >= 89f || snap.GpuHotspotC >= 102f))
            {
                _log.Info("Stage2", $"{phaseName} 已触及高温安全边界 (CPU={snap.CpuTempC:F1}°C, GPU={snap.GpuTempC:F1}°C, Hot={snap.GpuHotspotC:F1}°C)，提前记录掉频摸底结果并切回安全转速。");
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
        double avgBench = TailAvg(cpuScoreSeries.Select(p => p.Score).ToList(), 6);
        double normBench = (_cpuBenchRefScore > 10 && avgBench > 10) ? Math.Round(avgBench / _cpuBenchRefScore, 4) : 0.0;
        double benchSlopePctPerSec = ComputeScoreSlopePctPerSec(cpuScoreSeries);

        var avgBoardTemps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (bId, list) in boardSamples)
            avgBoardTemps[bId] = Math.Round(TailAvg(list, 4), 2);

        _log.Info("Stage2", $"{phaseName} 完成 ({sw.Elapsed.TotalSeconds:F1}s): CPU={eqCpu:F1}°C ({avgCpuW:F0}W, {TailAvg(cpuClocks, 6):F0}MHz, Bench={(normBench > 0 ? $"{normBench:F4}x" : $"{avgBench:F0}pts")}, Slope={benchSlopePctPerSec:+0.00;-0.00}%/s), GPU={eqGpu:F1}°C (Hot={TailAvg(gpuHotTemps, 4):F1}°C, {avgGpuW:F0}W, {TailAvg(gpuClocks, 6):F0}MHz), τ={eval.TimeConstantSec:F0}s");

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
            AvgCpuBenchScore = Math.Round(avgBench, 1),
            CpuBenchNormalized = normBench,
            CpuBenchSlopePctPerSec = Math.Round(benchSlopePctPerSec, 3),
            BoardTemps = avgBoardTemps,
            CpuThrottled = cpuThrottled,
            GpuThrottled = gpuThrottled,
            EquilibriumDeltaDba = Math.Round(TailAvg(dbs, 5), 2),
            DurationSec = Math.Round(sw.Elapsed.TotalSeconds, 1)
        };
    }

    private static double ComputeScoreSlopePctPerSec(List<(double TSec, double Score)> series)
    {
        if (series.Count < 4) return 0.0;
        int start = series.Count / 3;
        int n = series.Count - start;
        if (n < 3) return 0.0;

        double sumT = 0, sumY = 0;
        for (int i = start; i < series.Count; i++)
        {
            sumT += series[i].TSec;
            sumY += series[i].Score;
        }
        double meanT = sumT / n;
        double meanY = sumY / n;
        if (meanY < 10.0) return 0.0;

        double num = 0, den = 0;
        for (int i = start; i < series.Count; i++)
        {
            double dt = series[i].TSec - meanT;
            num += dt * (series[i].Score - meanY);
            den += dt * dt;
        }
        if (den < 0.01) return 0.0;
        double slopePtsPerSec = num / den;
        return (slopePtsPerSec / meanY) * 100.0;
    }

    private async Task<DynamicTransientProfile> RunTransientPulseTestAsync(
        List<FanControlChannel> controllableFans,
        CalibrationProfile profile,
        CancellationToken ct)
    {
        var mid = controllableFans.ToDictionary(f => f.Id, _ => 40f);
        if (mid.Count > 0)
            await SetAndWaitFansSettledAsync(mid, controllableFans, "阶段 3-3 波动与延时", "稳定风扇至 40% 准备脉冲测绘", 40, ct);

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

            Emit("阶段 3-3 波动与延时", $"脉冲测绘 第 {p + 1} 次 CPU 瞬态温升 +{maxCpuSpike:F1}°C", 55 + p * 15, restSnap, $"第 {p + 1} 次脉冲");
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

    /// <summary>
    /// Finds the optimal efficiency knee (%) along the stepped CPU radiator inflection curve
    /// where marginal performance gain (normalized bench + power + thermal relief) per added dBA peaks before diminishing returns.
    /// </summary>
    private static double FindCpuInflectionKneePercent(List<CpuInflectionPoint> pts)
    {
        if (pts.Count < 2) return 65.0;
        var ordered = pts.OrderBy(p => p.Percent).ToList();

        double bestKnee = ordered[Math.Min(1, ordered.Count - 1)].Percent;
        double bestEfficiency = -1.0;

        for (int i = 1; i < ordered.Count; i++)
        {
            var prev = ordered[i - 1];
            var cur = ordered[i];
            double benchGainPct = (cur.BenchNormalized - prev.BenchNormalized) * 100.0;
            double tempReliefC = prev.CpuTempC - cur.CpuTempC;
            double powerGainPct = prev.CpuPowerW > 30 ? ((cur.CpuPowerW - prev.CpuPowerW) / prev.CpuPowerW) * 100.0 : 0.0;
            double totalBenefit = Math.Max(0, benchGainPct) * 2.5 + Math.Max(0, tempReliefC) * 0.6 + Math.Max(0, powerGainPct) * 0.4;
            double addedDba = Math.Max(0.4, cur.DeltaDba - prev.DeltaDba);
            double efficiency = totalBenefit / addedDba;

            if (totalBenefit >= 0.15 && efficiency >= bestEfficiency * 0.72)
            {
                bestEfficiency = Math.Max(bestEfficiency, efficiency);
                bestKnee = cur.Percent;
            }
        }

        return Math.Clamp(bestKnee, 45.0, 82.0);
    }

    private void BuildSensitivityAndThrottleModels(
        CalibrationProfile profile,
        List<FanControlChannel> analyzedFans,
        Dictionary<string, (double CpuEquivDegPer10, double BenchGainPctPer10, double BoardCoolPer10, string? BestBoardId, double Tau)> cpuDelta,
        Dictionary<string, (double GpuEquivDegPer10, double BoardCoolPer10, string? BestBoardId, double Tau)> gpuDelta,
        Dictionary<string, (double BoardDropPer10, string? BestBoardId, double CpuBenchGainPer10, double GpuHotDropPer10, double CombinedScore)> dualDelta,
        Dictionary<string, (List<CpuInflectionPoint> Curve, double KneePct)> cpuInflectionMap,
        bool lowSpeedScoreDeclining)
    {
        profile.FanSensitivities.Clear();
        var sensorMap = _hw.GetTempSensors().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var fan in analyzedFans)
        {
            (double CpuEquivDegPer10, double BenchGainPctPer10, double BoardCoolPer10, string? BestBoardId, double Tau) c =
                cpuDelta.TryGetValue(fan.Id, out var cv) ? cv : (0.0, 0.0, 0.0, null, 20.0);
            (double GpuEquivDegPer10, double BoardCoolPer10, string? BestBoardId, double Tau) g =
                gpuDelta.TryGetValue(fan.Id, out var gv) ? gv : (0.0, 0.0, null, 15.0);
            (double BoardDropPer10, string? BestBoardId, double CpuBenchGainPer10, double GpuHotDropPer10, double CombinedScore) d =
                dualDelta.TryGetValue(fan.Id, out var dv) ? dv : (0.0, null, 0.0, 0.0, 0.0);

            double cpuEff = Math.Max(0, c.CpuEquivDegPer10);
            double gpuEff = Math.Max(0, g.GpuEquivDegPer10);
            double boardEff = Math.Max(0, Math.Max(Math.Max(c.BoardCoolPer10, g.BoardCoolPer10), d.BoardDropPer10));

            // Merge 500W dual-load exhaust benefit for chassis airflow fans!
            if (d.CpuBenchGainPer10 > 0.05) cpuEff = Math.Max(cpuEff, d.CpuBenchGainPer10 * 1.6);
            if (d.GpuHotDropPer10 > 0.15) gpuEff = Math.Max(gpuEff, d.GpuHotDropPer10);

            string? bestBoardId = d.BoardDropPer10 >= Math.Max(c.BoardCoolPer10, g.BoardCoolPer10) && !string.IsNullOrEmpty(d.BestBoardId)
                ? d.BestBoardId
                : (c.BoardCoolPer10 >= g.BoardCoolPer10 ? c.BestBoardId : g.BestBoardId);
            TempSensorInfo? bestBoardSensor = (!string.IsNullOrEmpty(bestBoardId) && sensorMap.TryGetValue(bestBoardId, out var bs)) ? bs : null;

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
            else if (d.CombinedScore >= 0.35 && boardEff >= 0.30 && !string.IsNullOrEmpty(bestBoardSensor?.FanControlId) && cpuEff < 0.35 && gpuEff < 0.35)
                dom = DominantHeatSource.Board;
            else if (cpuEff < 0.25 && gpuEff < 0.25 && boardEff >= 0.30 && !string.IsNullOrEmpty(bestBoardSensor?.FanControlId))
                dom = DominantHeatSource.Board;
            else if (cpuEff < 0.25 && gpuEff < 0.25 && boardEff < 0.30 && d.CombinedScore < 0.35)
                dom = DominantHeatSource.LowImpact;
            else if (cpuW >= 0.72) dom = DominantHeatSource.Cpu;
            else if (gpuW >= 0.72) dom = DominantHeatSource.Gpu;
            else dom = DominantHeatSource.Mixed;

            bool cpuBenchDecayRelevant = lowSpeedScoreDeclining &&
                (fan.Placement == FanPlacement.Top || dom == DominantHeatSource.Cpu || dom == DominantHeatSource.Mixed);

            cpuInflectionMap.TryGetValue(fan.Id, out var infl);

            profile.FanSensitivities.Add(new FanThermalSensitivity
            {
                FanId = fan.Id,
                FanName = fan.Name,
                CpuCoolingDegPer10Pct = Math.Round(cpuEff, 2),
                GpuCoolingDegPer10Pct = Math.Round(fan.Role == FanRole.GpuFan ? gpuEff : gpuEff, 2),
                VrmCoolingDegPer10Pct = Math.Round(boardEff, 2),
                BoardCoolingDegPer10Pct = Math.Round(boardEff, 2),
                BenchGainPctPer10Pct = Math.Round(Math.Max(c.BenchGainPctPer10, d.CpuBenchGainPer10), 2),
                DualLoadCoolingScore = Math.Round(d.CombinedScore, 2),
                OptimalKneePercent = infl.Curve != null ? Math.Round(infl.KneePct, 1) : 0,
                CpuInflectionCurve = infl.Curve ?? new List<CpuInflectionPoint>(),
                BestBoardSensorId = bestBoardSensor?.Id,
                BestBoardSensorFanControlId = bestBoardSensor?.FanControlId,
                BestBoardSensorName = bestBoardSensor?.Name,
                LowSpeedScoreDeclining = cpuBenchDecayRelevant,
                AvgTimeConstantSec = Math.Round((c.Tau + g.Tau) / 2.0, 1),
                DominantSource = dom,
                CpuWeight = Math.Round(cpuW, 2),
                GpuWeight = Math.Round(gpuW, 2)
            });

            _log.Info("Stage2", $"热耦合归类 [{fan.Name}]: Dom={dom}, CPU={cpuEff:F2}°C/10%, Bench={Math.Max(c.BenchGainPctPer10, d.CpuBenchGainPer10):+0.00;-0.00}%/10%, GPU={gpuEff:F2}°C/10%, Board={boardEff:F2}°C/10% ({bestBoardSensor?.Name ?? "无"}), DualScore={d.CombinedScore:F2}, Knee={infl.KneePct:F0}%");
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

        // Resonance band detection intentionally removed in v4.0
        ac.ResonanceBands.Clear();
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
        snap.CpuBenchScore = _hw.Mode == ControlBackendMode.Simulated
            ? Math.Round(snap.CpuClockMhz * 1.85, 1)
            : Math.Round(_cpuStress.CurrentBenchScore, 1);
        snap.CpuBenchNormalized = (_cpuBenchRefScore > 10 && snap.CpuBenchScore > 10)
            ? Math.Round(snap.CpuBenchScore / _cpuBenchRefScore, 4)
            : 0.0;

        if (_hw.Mode != ControlBackendMode.Simulated && _audio != null && _audio.IsConnected)
        {
            var a = _audio.LatestSample;
            snap.AudioDbfsA = a.DbfsA;
            snap.AudioDeltaDba = double.IsNaN(ambientDbfs) ? 0.0 : Math.Max(0, a.DbfsA - ambientDbfs);
            snap.AudioPeakHz = a.PeakFrequencyHz;
            snap.AudioTonalityDb = 0;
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
        double clamped = Math.Round(Math.Clamp(pct, 0, 100), 1);
        _lastEmittedPercent = clamped;
        ProgressUpdated?.Invoke(new CalibrationProgressEvent
        {
            StageIndex = _currentStageIndex,
            Stage = stage,
            Message = msg,
            OverallPercent = clamped,
            ConvergenceStatus = conv ?? string.Empty,
            ActiveFanId = _currentlySweepingFanId,
            ActiveFanName = _currentlySweepingFanName,
            ActiveFanPercent = _currentlySweepingFanId != null ? _currentlySweepingPercent : null,
            Telemetry = snap
        });
    }
}
