using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Optimization;

/// <summary>
/// White-box MIMO Acoustic-Thermal-Throughput Joint Optimizer (v4.0).
/// Given a saved CalibrationProfile and user preferences (Quiet/Balanced/Performance or custom sliders),
/// solves optimal per-fan curves, Mix/Board bindings, and Hysteresis/ResponseTime in <10ms.
/// </summary>
public sealed class AcousticThermalSolver
{
    public OptimizationResult Solve(CalibrationProfile profile, OptimizationPreferences prefs)
    {
        double noiseTol = Math.Clamp(prefs.NoiseTolerance, 0.0, 1.0);
        double perfTol = Math.Clamp(prefs.TempThrottleTolerance, 0.0, 1.0);
        double ambShift = Math.Clamp(prefs.AmbientTempOffsetC, -15.0, 20.0);

        // Target acoustic budget (relative dBA above ambient) and target full-load temperatures
        double maxTotalDeltaDba = 2.8 + noiseTol * 16.5; // Quiet ~5.8 dBA, Balanced ~10.7 dBA, Performance ~16.8 dBA
        double targetCpuLoadTemp = 87.5 - perfTol * 15.5; // Quiet ~84°C, Balanced ~78°C, Performance ~73°C
        double targetGpuLoadTemp = 82.0 - perfTol * 16.0; // Quiet ~78°C, Balanced ~72°C, Performance ~67°C

        var unlocked = profile.FanAcoustics.Where(f => !f.IsLocked).ToList();
        var sensMap = profile.FanSensitivities.ToDictionary(s => s.FanId, StringComparer.OrdinalIgnoreCase);

        // 1. Solve optimal full-load fan speed vector using marginal cooling-per-dB greedy coordinate ascent
        var loadSpeeds = OptimizeLoadVector(profile, unlocked, sensMap, prefs, noiseTol, maxTotalDeltaDba, targetCpuLoadTemp, targetGpuLoadTemp, perfTol);

        // 2. Solve quiet idle speeds with global anti-stall floor (never drop to 0 RPM)
        var idleSpeeds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var fan in unlocked)
        {
            double minSpinFloor = ComputeNonZeroFloorPercent(fan);
            double idlePct = noiseTol < 0.65
                ? minSpinFloor
                : Math.Max(minSpinFloor, fan.Role == FanRole.GpuFan ? 25.0 : 15.0);

            while (idlePct > minSpinFloor && fan.InterpolateDeltaDba(idlePct) > 1.5 + noiseTol * 1.5)
            {
                idlePct = Math.Max(minSpinFloor, idlePct - 5.0);
            }
            idleSpeeds[fan.FanId] = Math.Round(Math.Max(idlePct, minSpinFloor), 1);
        }

        // 3. Build individual FanOptimizationPlans (Graph / Mix / Board) with Dynamic Hysteresis
        var plans = new List<FanOptimizationPlan>();
        string presetTag = prefs.Preset.ToString();

        foreach (var fan in profile.FanAcoustics)
        {
            if (fan.IsLocked)
            {
                plans.Add(new FanOptimizationPlan
                {
                    FanId = fan.FanId,
                    FanControlId = fan.FanControlId,
                    FanName = fan.FanName,
                    Role = fan.Role,
                    IsLockedPump = true,
                    CurveType = ExportedCurveType.Flat,
                    PrimaryCurveName = fan.ExistingCurveName ?? "100% Power",
                    FlatPercent = 100,
                    TargetIdlePercent = 100,
                    TargetLoadPercent = 100,
                    AvoidBands = new List<ResonanceBand>(),
                    Explanation = "已锁定为水泵保护通道，恒定满速运行以保障冷液循环与轴承寿命。"
                });
                continue;
            }

            sensMap.TryGetValue(fan.FanId, out var sens);
            var dom = sens?.DominantSource ?? (fan.Role == FanRole.GpuFan ? DominantHeatSource.Gpu : DominantHeatSource.Cpu);
            double minSpinFloor = ComputeNonZeroFloorPercent(fan);
            double idlePct = Math.Max(minSpinFloor, idleSpeeds.TryGetValue(fan.FanId, out var ip) ? ip : minSpinFloor);
            double loadPct = Math.Max(minSpinFloor, loadSpeeds.TryGetValue(fan.FanId, out var lp) ? lp : 60);
            double panicPct = Math.Min(100, Math.Max(loadPct + 15, perfTol > 0.7 ? 100 : 88));

            // Dynamic hysteresis & response time tuned by preset + Stage 3 measured transient profile
            var dyn = profile.DynamicProfile;
            double quietBonus = 1.0 - noiseTol;
            int cpuRespUp = Math.Clamp((int)Math.Round(dyn.RecommendedCpuResponseUpSec + quietBonus * 2.0), 1, 8);
            int cpuRespDown = Math.Clamp(cpuRespUp + 1, 2, 10);
            double cpuHyst = Math.Round(Math.Clamp(dyn.RecommendedCpuHysteresisC + quietBonus * 1.2, 1.5, 6.0), 1);

            int gpuRespUp = Math.Clamp((int)Math.Round(dyn.RecommendedGpuResponseUpSec + quietBonus * 1.5), 1, 6);
            int gpuRespDown = Math.Clamp(gpuRespUp + 1, 1, 8);
            double gpuHyst = Math.Round(Math.Clamp(dyn.RecommendedGpuHysteresisC + quietBonus * 0.8, 1.0, 5.0), 1);

            var calPairs = fan.Points
                .OrderBy(p => p.CommandPercent)
                .Select(p => new[] { p.CommandPercent, p.Rpm })
                .ToList();

            string safeFanName = SanitizeCurveName(fan.FanName);

            // Req #10: Motherboard / VRM / Case heat-zone controlled fan
            if (dom == DominantHeatSource.Board && !string.IsNullOrEmpty(sens?.BestBoardSensorFanControlId))
            {
                double boardAnchor = ComputeBalancedLoudnessTarget(fan, prefs, noiseTol, idlePct);
                double boardLoadPct = Math.Round(Math.Max(loadPct, boardAnchor), 1);
                double boardPanicPct = Math.Min(100, Math.Max(boardLoadPct + 15, 85));
                loadSpeeds[fan.FanId] = boardLoadPct;

                double boardIdleT = (!string.IsNullOrEmpty(sens.BestBoardSensorId) &&
                                     profile.IdleBoardTemps.TryGetValue(sens.BestBoardSensorId, out var bi))
                    ? bi + ambShift
                    : 36.0 + ambShift;
                double boardLoadT = Math.Clamp(boardIdleT + 13.0 - perfTol * 3.5, boardIdleT + 8.0, 70.0);
                double boardPanicT = Math.Clamp(boardLoadT + 11.0, boardLoadT + 6.0, 84.0);

                var boardCurve = BuildSmoothGraphCurve(
                    $"AutoFan_{presetTag}_{safeFanName}_Board",
                    sens.BestBoardSensorFanControlId,
                    sens.BestBoardSensorName ?? "主板热区",
                    boardIdleT, boardLoadT, boardPanicT,
                    idlePct, boardLoadPct, boardPanicPct,
                    fan, cpuRespUp, cpuRespDown, cpuHyst);

                plans.Add(new FanOptimizationPlan
                {
                    FanId = fan.FanId,
                    FanControlId = fan.FanControlId,
                    FanName = fan.FanName,
                    Role = fan.Role,
                    ForceApply = fan.ForceApply,
                    CurveType = ExportedCurveType.Graph,
                    PrimaryCurveName = boardCurve.CurveName,
                    Curves = new List<FittedCurveSpec> { boardCurve },
                    TargetIdlePercent = idlePct,
                    TargetLoadPercent = boardLoadPct,
                    StartPercent = fan.StartPercent,
                    StopPercent = fan.StopPercent,
                    AvoidBands = new List<ResonanceBand>(),
                    CalibrationPairs = calPairs,
                    Explanation = BuildExplanation(fan, sens, dom, idlePct, boardLoadPct, cpuRespUp, cpuHyst)
                });
                continue;
            }

            // Req #11: Never output a dumb 25% flat curve for low-impact fans — anchor to Balanced comfort loudness!
            if (dom == DominantHeatSource.LowImpact)
            {
                double fallbackLoadPct = ComputeBalancedLoudnessTarget(fan, prefs, noiseTol, idlePct);
                double fallbackPanicPct = Math.Min(100, Math.Max(fallbackLoadPct + 14, 85));
                loadSpeeds[fan.FanId] = fallbackLoadPct;

                bool preferCpu = fan.Placement == FanPlacement.Top;
                bool preferGpu = fan.Placement == FanPlacement.Gpu;
                bool hasBoth = !string.IsNullOrEmpty(profile.PrimaryCpuTempFanControlId) &&
                               !string.IsNullOrEmpty(profile.PrimaryGpuTempFanControlId);

                if (!preferCpu && !preferGpu && hasBoth)
                {
                    var cpuSub = BuildSmoothGraphCurve(
                        $"AutoFan_{presetTag}_{safeFanName}_CPU",
                        profile.PrimaryCpuTempFanControlId,
                        profile.PrimaryCpuTempSensorName,
                        profile.BaseCpuIdleC + ambShift,
                        targetCpuLoadTemp,
                        92.0,
                        idlePct, fallbackLoadPct, fallbackPanicPct,
                        fan, cpuRespUp, cpuRespDown, cpuHyst);

                    var gpuSub = BuildSmoothGraphCurve(
                        $"AutoFan_{presetTag}_{safeFanName}_GPU",
                        profile.PrimaryGpuTempFanControlId,
                        profile.PrimaryGpuTempSensorName,
                        profile.BaseGpuIdleC + ambShift,
                        targetGpuLoadTemp,
                        87.0,
                        idlePct, fallbackLoadPct, fallbackPanicPct,
                        fan, gpuRespUp, gpuRespDown, gpuHyst);

                    plans.Add(new FanOptimizationPlan
                    {
                        FanId = fan.FanId,
                        FanControlId = fan.FanControlId,
                        FanName = fan.FanName,
                        Role = fan.Role,
                        ForceApply = fan.ForceApply,
                        CurveType = ExportedCurveType.Mix,
                        PrimaryCurveName = $"AutoFan_{presetTag}_{safeFanName}_Mix",
                        Curves = new List<FittedCurveSpec> { cpuSub, gpuSub },
                        MixFunction = 0,
                        TargetIdlePercent = idlePct,
                        TargetLoadPercent = fallbackLoadPct,
                        StartPercent = fan.StartPercent,
                        StopPercent = fan.StopPercent,
                        AvoidBands = new List<ResonanceBand>(),
                        CalibrationPairs = calPairs,
                        Explanation = $"实测热降幅度偏小，已按均衡舒适响度锚定满载转速 {fallbackLoadPct:F0}%，生成 CPU 与 GPU 混合渐进曲线维持风道换气，待机 {idlePct:F0}% 至 满载 {fallbackLoadPct:F0}%，滞回 {cpuHyst:F1}°C，延时 {cpuRespUp}s。"
                    });
                }
                else
                {
                    bool useGpu = preferGpu && !string.IsNullOrEmpty(profile.PrimaryGpuTempFanControlId);
                    string tId = useGpu ? profile.PrimaryGpuTempFanControlId : profile.PrimaryCpuTempFanControlId;
                    string tName = useGpu ? profile.PrimaryGpuTempSensorName : profile.PrimaryCpuTempSensorName;
                    double iT = (useGpu ? profile.BaseGpuIdleC : profile.BaseCpuIdleC) + ambShift;
                    double lT = useGpu ? targetGpuLoadTemp : targetCpuLoadTemp;
                    double pT = useGpu ? 88.0 : 92.0;
                    int rUp = useGpu ? gpuRespUp : cpuRespUp;
                    int rDn = useGpu ? gpuRespDown : cpuRespDown;
                    double hy = useGpu ? gpuHyst : cpuHyst;

                    var curve = BuildSmoothGraphCurve(
                        $"AutoFan_{presetTag}_{safeFanName}",
                        tId, tName, iT, lT, pT,
                        idlePct, fallbackLoadPct, fallbackPanicPct,
                        fan, rUp, rDn, hy);

                    plans.Add(new FanOptimizationPlan
                    {
                        FanId = fan.FanId,
                        FanControlId = fan.FanControlId,
                        FanName = fan.FanName,
                        Role = fan.Role,
                        ForceApply = fan.ForceApply,
                        CurveType = ExportedCurveType.Graph,
                        PrimaryCurveName = curve.CurveName,
                        Curves = new List<FittedCurveSpec> { curve },
                        TargetIdlePercent = idlePct,
                        TargetLoadPercent = fallbackLoadPct,
                        StartPercent = fan.StartPercent,
                        StopPercent = fan.StopPercent,
                        AvoidBands = new List<ResonanceBand>(),
                        CalibrationPairs = calPairs,
                        Explanation = $"实测热降幅度偏小，已按均衡舒适响度锚定满载转速 {fallbackLoadPct:F0}%，绑定 {tName} 生成平滑渐进曲线，待机 {idlePct:F0}% 至 满载 {fallbackLoadPct:F0}%，滞回 {hy:F1}°C，延时 {rUp}s。"
                    });
                }
                continue;
            }

            if (dom == DominantHeatSource.Mixed &&
                !string.IsNullOrEmpty(profile.PrimaryCpuTempFanControlId) &&
                !string.IsNullOrEmpty(profile.PrimaryGpuTempFanControlId))
            {
                var cpuSub = BuildSmoothGraphCurve(
                    $"AutoFan_{presetTag}_{safeFanName}_CPU",
                    profile.PrimaryCpuTempFanControlId,
                    profile.PrimaryCpuTempSensorName,
                    profile.BaseCpuIdleC + ambShift,
                    targetCpuLoadTemp,
                    92.0,
                    idlePct, loadPct, panicPct,
                    fan, cpuRespUp, cpuRespDown, cpuHyst);

                var gpuSub = BuildSmoothGraphCurve(
                    $"AutoFan_{presetTag}_{safeFanName}_GPU",
                    profile.PrimaryGpuTempFanControlId,
                    profile.PrimaryGpuTempSensorName,
                    profile.BaseGpuIdleC + ambShift,
                    targetGpuLoadTemp,
                    87.0,
                    idlePct, loadPct, panicPct,
                    fan, gpuRespUp, gpuRespDown, gpuHyst);

                plans.Add(new FanOptimizationPlan
                {
                    FanId = fan.FanId,
                    FanControlId = fan.FanControlId,
                    FanName = fan.FanName,
                    Role = fan.Role,
                    ForceApply = fan.ForceApply,
                    CurveType = ExportedCurveType.Mix,
                    PrimaryCurveName = $"AutoFan_{presetTag}_{safeFanName}_Mix",
                    Curves = new List<FittedCurveSpec> { cpuSub, gpuSub },
                    MixFunction = 0, // Max
                    TargetIdlePercent = idlePct,
                    TargetLoadPercent = loadPct,
                    StartPercent = fan.StartPercent,
                    StopPercent = fan.StopPercent,
                    AvoidBands = new List<ResonanceBand>(),
                    CalibrationPairs = calPairs,
                    Explanation = BuildExplanation(fan, sens, dom, idlePct, loadPct, cpuRespUp, cpuHyst)
                });
            }
            else
            {
                bool isGpu = dom == DominantHeatSource.Gpu;
                string tempId = isGpu ? profile.PrimaryGpuTempFanControlId : profile.PrimaryCpuTempFanControlId;
                string tempName = isGpu ? profile.PrimaryGpuTempSensorName : profile.PrimaryCpuTempSensorName;
                double idleT = (isGpu ? profile.BaseGpuIdleC : profile.BaseCpuIdleC) + ambShift;
                double loadT = isGpu ? targetGpuLoadTemp : targetCpuLoadTemp;
                double panicT = isGpu ? 88.0 : 92.0;
                int rUp = isGpu ? gpuRespUp : cpuRespUp;
                int rDn = isGpu ? gpuRespDown : cpuRespDown;
                double hyst = isGpu ? gpuHyst : cpuHyst;

                var curve = BuildSmoothGraphCurve(
                    $"AutoFan_{presetTag}_{safeFanName}",
                    tempId, tempName,
                    idleT, loadT, panicT,
                    idlePct, loadPct, panicPct,
                    fan, rUp, rDn, hyst);

                plans.Add(new FanOptimizationPlan
                {
                    FanId = fan.FanId,
                    FanControlId = fan.FanControlId,
                    FanName = fan.FanName,
                    Role = fan.Role,
                    ForceApply = fan.ForceApply,
                    CurveType = ExportedCurveType.Graph,
                    PrimaryCurveName = curve.CurveName,
                    Curves = new List<FittedCurveSpec> { curve },
                    TargetIdlePercent = idlePct,
                    TargetLoadPercent = loadPct,
                    StartPercent = fan.StartPercent,
                    StopPercent = fan.StopPercent,
                    AvoidBands = new List<ResonanceBand>(),
                    CalibrationPairs = calPairs,
                    Explanation = BuildExplanation(fan, sens, dom, idlePct, loadPct, rUp, hyst)
                });
            }
        }

        // 4. Compute holistic predicted metrics at full load
        var (estCpuT, estGpuT, estDba, estCpuRet, estGpuRet) = PredictSystemOutcome(profile, loadSpeeds, ambShift);

        string summary = prefs.Preset switch
        {
            PresetMode.Quiet => $"安静模式：将满载增噪控制在约 +{estDba:F1} dBA，核心温度略高但在安全区间内，日常几乎无感知。",
            PresetMode.Balanced => $"均衡模式：在增噪 +{estDba:F1} dBA 与性能留存（CPU {estCpuRet:F0}%，GPU {estGpuRet:F0}%）之间取得最优甜点。",
            PresetMode.Performance => $"性能模式：优先保障 Boost 性能留存（CPU {estCpuRet:F0}%，GPU {estGpuRet:F0}%），同时克制低效通道盲目满转。",
            _ => $"自定义方案：预计满载 CPU {estCpuT:F0}°C，GPU {estGpuT:F0}°C，相对环境底噪 +{estDba:F1} dBA。"
        };

        return new OptimizationResult
        {
            Preferences = prefs,
            EstimatedFullLoadCpuTempC = Math.Round(estCpuT, 1),
            EstimatedFullLoadGpuTempC = Math.Round(estGpuT, 1),
            EstimatedFullLoadDeltaDba = Math.Round(estDba, 1),
            EstimatedCpuClockRetentionPct = Math.Round(estCpuRet, 1),
            EstimatedGpuClockRetentionPct = Math.Round(estGpuRet, 1),
            SummaryText = summary,
            FanPlans = plans
        };
    }

    /// <summary>
    /// Computes the lowest stable non-zero-RPM command percent for a fan to prevent 0 RPM stall and start/stop cycling.
    /// Fans that can stop at low duty receive a +5% anti-stall safety margin above their measured spin-up point.
    /// </summary>
    public static double ComputeNonZeroFloorPercent(FanAcousticProfile fan)
    {
        double hardMin = fan.Role == FanRole.GpuFan ? 25.0 : 10.0;
        double floor = hardMin;

        var ordered = fan.Points.OrderBy(p => p.CommandPercent).ToList();
        bool canStall = fan.ZeroRpmCapable || ordered.Any(p => p.Rpm < 100);
        double antiStallMargin = canStall ? 5.0 : 0.0;

        if (ordered.Count > 0)
        {
            var firstSpin = ordered.FirstOrDefault(p => p.Rpm >= 200)
                            ?? ordered.FirstOrDefault(p => p.Rpm > 0);
            if (firstSpin != null)
            {
                floor = Math.Max(floor, firstSpin.CommandPercent + antiStallMargin);
            }
        }
        else if (fan.Role != FanRole.GpuFan)
        {
            floor = Math.Max(floor, 15.0);
        }

        if (fan.StartPercent > 0)
            floor = Math.Max(floor, fan.StartPercent + antiStallMargin);

        if (fan.MinEffectivePercent > 0)
            floor = Math.Max(floor, fan.MinEffectivePercent);

        return Math.Round(Math.Clamp(floor, hardMin, 45.0), 1);
    }

    /// <summary>
    /// Finds a comfortable Balanced-preset loudness anchor PWM% (where fan adds ~4.0 dBA above ambient)
    /// and scales it smoothly for Quiet / Balanced / Performance / Custom presets.
    /// </summary>
    private static double ComputeBalancedLoudnessTarget(
        FanAcousticProfile fan,
        OptimizationPreferences prefs,
        double noiseTol,
        double idlePct)
    {
        double balancedAnchor = 55.0;
        if (fan.Points.Count >= 3 && fan.Points.Max(p => p.RelativeDba) >= 1.5)
        {
            double targetDelta = 4.0;
            double bestPct = 45.0;
            for (double p = 35.0; p <= 82.0; p += 2.0)
            {
                if (fan.InterpolateDeltaDba(p) <= targetDelta)
                    bestPct = p;
                else
                    break;
            }
            balancedAnchor = Math.Clamp(bestPct, 45.0, 78.0);
        }

        double scale = prefs.Preset switch
        {
            PresetMode.Quiet => 0.74,
            PresetMode.Balanced => 1.00,
            PresetMode.Performance => 1.18,
            _ => 0.70 + noiseTol * 0.56
        };

        double minLoad = Math.Max(idlePct + 14.0, 36.0);
        return Math.Round(Math.Clamp(balancedAnchor * scale, minLoad, 90.0), 1);
    }

    /// <summary>
    /// Greedy marginal cooling-per-dB optimizer over incoherent acoustic power sum:
    /// incorporates CPU radiator inflection knee, GPU Hotspot + clock-retention ceiling, and 500W dual-load airflow score.
    /// </summary>
    private static Dictionary<string, double> OptimizeLoadVector(
        CalibrationProfile profile,
        List<FanAcousticProfile> unlocked,
        Dictionary<string, FanThermalSensitivity> sensMap,
        OptimizationPreferences prefs,
        double noiseTol,
        double maxTotalDeltaDba,
        double targetCpuTemp,
        double targetGpuTemp,
        double perfTol)
    {
        double targetGpuHotspot = 92.5 - perfTol * 12.5; // Quiet ~90°C, Balanced ~85°C, Performance ~81°C
        var speeds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var kneeCaps = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in unlocked)
        {
            sensMap.TryGetValue(f.FanId, out var s);
            double nonZeroFloor = ComputeNonZeroFloorPercent(f);
            double startFloor = Math.Max(nonZeroFloor, Math.Max(f.MinEffectivePercent, f.Role == FanRole.GpuFan ? 30.0 : 25.0));

            if (s?.LowSpeedScoreDeclining == true)
            {
                double decayFloor = perfTol >= 0.5 ? 44.0 : 35.0;
                startFloor = Math.Max(startFloor, decayFloor);
            }

            // If we measured a real multi-step CPU performance-per-dBA inflection knee, honor preset gradient around that knee!
            if (s != null && s.OptimalKneePercent >= 40)
            {
                double kneeScale = prefs.Preset switch
                {
                    PresetMode.Quiet => 0.78,
                    PresetMode.Balanced => 1.00,
                    PresetMode.Performance => 1.24,
                    _ => 0.72 + noiseTol * 0.56
                };
                double kneeTarget = Math.Clamp(s.OptimalKneePercent * kneeScale, startFloor + 10.0, 96.0);
                kneeCaps[f.FanId] = Math.Round(kneeTarget, 1);
            }

            speeds[f.FanId] = startFloor;
        }

        const double step = 2.5;
        for (int iter = 0; iter < 140; iter++)
        {
            var (curCpu, curGpu, curGpuHot, curDba, _, _) = PredictSystemOutcomeWithHotspot(profile, speeds, 0);
            double cpuDeficit = Math.Max(0, curCpu - targetCpuTemp);
            double gpuDeficit = Math.Max(
                Math.Max(0, curGpu - targetGpuTemp),
                Math.Max(0, curGpuHot - targetGpuHotspot) * 0.85);

            if (cpuDeficit <= 0.3 && gpuDeficit <= 0.3) break;
            if (curDba >= maxTotalDeltaDba && perfTol < 0.85) break;
            if (curDba >= maxTotalDeltaDba + 3.5) break;

            string? bestFanId = null;
            double bestScore = 0;

            foreach (var f in unlocked)
            {
                double curU = speeds[f.FanId];
                double maxAllowed = kneeCaps.TryGetValue(f.FanId, out var kCap) ? kCap : 100.0;
                if (curU + step > maxAllowed) continue;

                sensMap.TryGetValue(f.FanId, out var s);
                double cpuGain = Math.Max(0, s?.CpuCoolingDegPer10Pct ?? 0) * (step / 10.0);
                double gpuGain = Math.Max(0, s?.GpuCoolingDegPer10Pct ?? 0) * (step / 10.0);
                double boardGain = Math.Max(0, s?.BoardCoolingDegPer10Pct ?? 0) * (step / 10.0);
                double dualGain = Math.Max(0, s?.DualLoadCoolingScore ?? 0) * (step / 10.0);

                double weightedCooling = cpuGain * (cpuDeficit > 0 ? 1.0 + cpuDeficit * 0.25 : 0.08)
                                       + gpuGain * (gpuDeficit > 0 ? 1.0 + gpuDeficit * 0.25 : 0.05)
                                       + boardGain * 0.48
                                       + dualGain * 0.35;
                if (weightedCooling <= 0.01) continue;

                double trialU = curU + step;
                speeds[f.FanId] = trialU;
                double nextDba = PredictTotalDeltaDba(profile, speeds);
                speeds[f.FanId] = curU;

                double addedDba = Math.Max(0.08, nextDba - curDba);
                double score = weightedCooling / addedDba;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestFanId = f.FanId;
                }
            }

            if (bestFanId == null) break;
            speeds[bestFanId] += step;
        }

        foreach (var f in unlocked)
        {
            speeds[f.FanId] = Math.Round(speeds[f.FanId], 1);
        }

        return speeds;
    }

    public static double PredictTotalDeltaDba(CalibrationProfile profile, IReadOnlyDictionary<string, double> speeds)
    {
        double totalPowerRatio = 1.0;
        foreach (var fan in profile.FanAcoustics)
        {
            if (fan.IsLocked) continue;
            if (!speeds.TryGetValue(fan.FanId, out var u)) continue;
            double fanDelta = Math.Max(0, fan.InterpolateDeltaDba(u));
            double fanPower = Math.Max(0, Math.Pow(10.0, fanDelta / 10.0) - 1.0);
            totalPowerRatio += fanPower;
        }
        return 10.0 * Math.Log10(Math.Max(1.0, totalPowerRatio));
    }

    private static (double CpuT, double GpuT, double TotalDeltaDba, double CpuRetentionPct, double GpuRetentionPct)
        PredictSystemOutcome(CalibrationProfile profile, IReadOnlyDictionary<string, double> speeds, double ambShift)
    {
        var (cpuT, gpuT, _, dba, cpuRet, gpuRet) = PredictSystemOutcomeWithHotspot(profile, speeds, ambShift);
        return (cpuT, gpuT, dba, cpuRet, gpuRet);
    }

    private static (double CpuT, double GpuT, double GpuHotT, double TotalDeltaDba, double CpuRetentionPct, double GpuRetentionPct)
        PredictSystemOutcomeWithHotspot(CalibrationProfile profile, IReadOnlyDictionary<string, double> speeds, double ambShift)
    {
        var sensMap = profile.FanSensitivities.ToDictionary(s => s.FanId, StringComparer.OrdinalIgnoreCase);

        double cpuDelta = 0;
        double gpuDelta = 0;
        foreach (var (fanId, u) in speeds)
        {
            if (!sensMap.TryGetValue(fanId, out var s)) continue;
            double diff10 = (u - 45.0) / 10.0;
            cpuDelta -= s.CpuCoolingDegPer10Pct * diff10;
            gpuDelta -= s.GpuCoolingDegPer10Pct * diff10;
        }

        double estCpu = Math.Clamp(profile.BaseCpuLoadBaselineC + cpuDelta + profile.DualLoadCpuPenaltyC * 0.45 + ambShift, 38, 96);
        double estGpu = Math.Clamp(profile.BaseGpuLoadBaselineC + gpuDelta + profile.DualLoadGpuPenaltyC * 0.45 + ambShift, 35, 92);
        double baseHot = profile.BaseGpuLoadHotspotC > profile.BaseGpuLoadBaselineC ? profile.BaseGpuLoadHotspotC : profile.BaseGpuLoadBaselineC + 18.0;
        double estGpuHot = Math.Clamp(baseHot + gpuDelta * 1.15 + profile.DualLoadGpuPenaltyC * 0.55 + ambShift, estGpu + 6.0, 108);
        double estDba = PredictTotalDeltaDba(profile, speeds);

        double cpuRet = EstimateClockRetention(profile.CpuThrottleCurve, estCpu, throttleStartC: 76.0, slopePctPerDeg: 0.55);
        double gpuRet = EstimateClockRetention(profile.GpuThrottleCurve, estGpu, throttleStartC: 66.0, slopePctPerDeg: 0.40);

        return (estCpu, estGpu, estGpuHot, estDba, cpuRet, gpuRet);
    }

    private static double EstimateClockRetention(
        List<ThrottleCurvePoint> measured,
        double tempC,
        double throttleStartC,
        double slopePctPerDeg)
    {
        if (measured.Count >= 2)
        {
            var ordered = measured.OrderBy(p => p.TempC).ToList();
            if (tempC <= ordered[0].TempC) return Math.Clamp(ordered[0].RetentionRatio * 100.0, 75, 100);
            if (tempC >= ordered[^1].TempC)
            {
                double extra = tempC - ordered[^1].TempC;
                return Math.Clamp(ordered[^1].RetentionRatio * 100.0 - extra * slopePctPerDeg, 70, 100);
            }
            for (int i = 0; i < ordered.Count - 1; i++)
            {
                var a = ordered[i];
                var b = ordered[i + 1];
                if (tempC >= a.TempC && tempC <= b.TempC && b.TempC - a.TempC > 0.2)
                {
                    double t = (tempC - a.TempC) / (b.TempC - a.TempC);
                    return Math.Clamp((a.RetentionRatio + t * (b.RetentionRatio - a.RetentionRatio)) * 100.0, 70, 100);
                }
            }
        }

        return Math.Clamp(100.0 - Math.Max(0, tempC - throttleStartC) * slopePctPerDeg, 75, 100);
    }

    private static FittedCurveSpec BuildSmoothGraphCurve(
        string curveName,
        string tempSensorFcId,
        string tempSensorName,
        double idleTemp,
        double loadTemp,
        double panicTemp,
        double idlePct,
        double loadPct,
        double panicPct,
        FanAcousticProfile fan,
        int respUp,
        int respDown,
        double hyst)
    {
        double t0 = Math.Clamp(idleTemp - 3.0, 20.0, 55.0);
        double t3 = Math.Max(t0 + 9.0, Math.Clamp(loadTemp, 35.0, 92.0));
        double t4 = Math.Max(t3 + 4.0, Math.Clamp(panicTemp, 45.0, 98.0));
        double span = t3 - t0;
        double t1 = Math.Round(t0 + span * 0.30, 1);
        double t2 = Math.Round(t0 + span * 0.65, 1);
        t0 = Math.Round(t0, 1);
        t3 = Math.Round(t3, 1);
        t4 = Math.Round(t4, 1);

        double safeFloor = ComputeNonZeroFloorPercent(fan);
        double p0 = Math.Max(safeFloor, idlePct);
        double p1 = Math.Max(p0, p0 + (Math.Max(p0, loadPct) - p0) * 0.18);
        double p2 = Math.Max(p1, p0 + (Math.Max(p0, loadPct) - p0) * 0.55);
        double p3 = Math.Max(p2, loadPct);
        double p4 = Math.Max(p3, panicPct);

        var finalPts = new List<CurvePoint>
        {
            new(t0, Math.Round(p0, 1)),
            new(t1, Math.Round(p1, 1)),
            new(t2, Math.Round(p2, 1)),
            new(t3, Math.Round(p3, 1)),
            new(t4, Math.Round(p4, 1))
        };

        for (int i = 1; i < finalPts.Count; i++)
        {
            if (finalPts[i].TempC <= finalPts[i - 1].TempC)
                finalPts[i].TempC = Math.Round(finalPts[i - 1].TempC + 0.5, 1);
            if (finalPts[i].Percent < finalPts[i - 1].Percent)
                finalPts[i].Percent = finalPts[i - 1].Percent;
        }

        return new FittedCurveSpec
        {
            CurveName = curveName,
            TempSensorFanControlId = tempSensorFcId,
            TempSensorName = tempSensorName,
            Points = finalPts,
            ResponseTimeUpSec = respUp,
            ResponseTimeDownSec = respDown,
            HysteresisUpC = hyst,
            HysteresisDownC = hyst,
            IgnoreHysteresisAtLimits = true,
            MinTempC = 20,
            MaxTempC = 120
        };
    }

    private static string BuildExplanation(
        FanAcousticProfile fan,
        FanThermalSensitivity? sens,
        DominantHeatSource dom,
        double idlePct,
        double loadPct,
        int respUp,
        double hyst)
    {
        var parts = new List<string>();
        parts.Add(dom switch
        {
            DominantHeatSource.Cpu => sens != null && sens.BenchGainPctPer10Pct >= 0.2
                ? $"实测显著提升 CPU 散热与持续算力（每提速 10% 等效降 {sens.CpuCoolingDegPer10Pct:F1}°C，基准分 +{sens.BenchGainPctPer10Pct:F1}%），自动绑定 CPU 温度曲线"
                : $"实测主要为 CPU 降温（每提速 10% 约降 {sens?.CpuCoolingDegPer10Pct:F1}°C），自动绑定 CPU 温度曲线",
            DominantHeatSource.Gpu => $"实测主要为 GPU 降温（每提速 10% 约降 {sens?.GpuCoolingDegPer10Pct:F1}°C），自动绑定 GPU 温度曲线",
            DominantHeatSource.Board => $"实测对主板热区（{sens?.BestBoardSensorName ?? "主板传感器"}）降温有效（每提速 10% 约降 {sens?.BoardCoolingDegPer10Pct:F1}°C），自动绑定该主板温点曲线",
            DominantHeatSource.Mixed => $"实测同时辅助 CPU（每提速 10% 降 {sens?.CpuCoolingDegPer10Pct:F1}°C）与 GPU（降 {sens?.GpuCoolingDegPer10Pct:F1}°C）散热，自动生成双源混合 Max 曲线",
            _ => "已按综合热响应自动绑定主温控曲线"
        });

        parts.Add($"待机 {idlePct:F0}% 至 满载 {loadPct:F0}%，滞回 {hyst:F1}°C，延时 {respUp}s 防拉风箱");

        return string.Join("；", parts) + "。";
    }

    private static string SanitizeCurveName(string raw)
    {
        var cleaned = new string(raw.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' || (c >= 0x4E00 && c <= 0x9FFF)).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "Fan" : cleaned[..Math.Min(cleaned.Length, 24)];
    }
}
