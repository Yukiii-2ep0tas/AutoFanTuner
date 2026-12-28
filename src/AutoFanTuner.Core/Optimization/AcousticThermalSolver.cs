using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Optimization;

/// <summary>
/// White-box MIMO Acoustic-Thermal-Throughput Joint Optimizer (v5.0 / v1.0.0 Release).
/// Adapts dynamically across any PC topology (65W cool CPU, ITX hotbox, AMD PBO 95°C water-cooled 500W rig,
/// close or distant microphone placement) and solves optimal per-fan Graph / Mix / Board curves + Hysteresis in &lt;10ms.
/// </summary>
public sealed class AcousticThermalSolver
{
    private const double EvalStandardDualWeight = 0.55;

    public OptimizationResult Solve(CalibrationProfile profile, OptimizationPreferences prefs)
    {
        double noiseTol = Math.Clamp(prefs.NoiseTolerance, 0.0, 1.0);
        double perfTol = Math.Clamp(prefs.TempThrottleTolerance, 0.0, 1.0);
        double ambShift = Math.Clamp(prefs.AmbientTempOffsetC, -15.0, 20.0);

        var unlocked = profile.FanAcoustics.Where(f => !f.IsLocked).ToList();
        var sensMap = profile.FanSensitivities.ToDictionary(s => s.FanId, StringComparer.OrdinalIgnoreCase);

        // Adaptive acoustic budget normalized to this PC's measured acoustic dynamic range (with guardrails)
        double maxTotalDeltaDba = ComputeAdaptiveAcousticBudget(profile, unlocked, noiseTol);

        // Adaptive CPU / GPU / Hotspot targets anchored to measured 45% baselines & PBO wall-pin detection
        bool cpuPinnedAtWall = IsCpuPinnedAtThermalWall(profile);
        double targetCpuLoadTemp = ComputeAdaptiveCpuTargetTemp(profile, perfTol, cpuPinnedAtWall);
        var (targetGpuLoadTemp, targetGpuHotspot) = ComputeAdaptiveGpuTargetTemps(profile, perfTol);

        // Preset-dependent dual-load design weight (Quiet favors daily single-load quietness; Performance protects 500W dual-load)
        double designDualWeight = prefs.Preset switch
        {
            PresetMode.Quiet => 0.30,
            PresetMode.Balanced => 0.55,
            PresetMode.Performance => 0.85,
            _ => 0.25 + perfTol * 0.65
        };

        // Exported curve panic anchors (respects PBO 95°C ceiling and cool-core GPUs like 54°C RX 9070 XT)
        double cpuPanicTemp = cpuPinnedAtWall
            ? Math.Clamp(Math.Max(95.0, profile.BaseCpuLoadBaselineC + 2.5), 95.0, 98.0)
            : Math.Clamp(Math.Max(targetCpuLoadTemp + 10.0, 88.0), 86.0, 93.0);
        double cpuCurveLoadTemp = Math.Min(targetCpuLoadTemp, cpuPanicTemp - 3.5);

        double gpuPanicTemp = Math.Clamp(Math.Max(targetGpuLoadTemp + 14.0, 76.0), 72.0, 88.0);
        double gpuCurveLoadTemp = Math.Min(targetGpuLoadTemp, gpuPanicTemp - 4.0);

        // 1. Solve optimal full-load fan speed vector using marginal cooling-per-dB greedy coordinate ascent
        var loadSpeeds = OptimizeLoadVector(
            profile, unlocked, sensMap, prefs, noiseTol, maxTotalDeltaDba,
            targetCpuLoadTemp, targetGpuLoadTemp, targetGpuHotspot, perfTol, designDualWeight);

        // 2. Solve quiet idle speeds with global anti-stall floor (never drop to 0 RPM)
        var idleSpeeds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        double idleQuietCap = Math.Clamp(maxTotalDeltaDba * 0.22, 1.4, 3.2);
        foreach (var fan in unlocked)
        {
            double minSpinFloor = ComputeNonZeroFloorPercent(fan);
            double idlePct = noiseTol < 0.65
                ? minSpinFloor
                : Math.Max(minSpinFloor, fan.Role == FanRole.GpuFan ? 25.0 : 15.0);

            while (idlePct > minSpinFloor && fan.InterpolateDeltaDba(idlePct) > idleQuietCap)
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

            // Motherboard / VRM / Case heat-zone controlled fan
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

            // Low-impact chassis airflow fan: anchor to adaptive comfort loudness (never a flat 25% line)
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
                        cpuCurveLoadTemp,
                        cpuPanicTemp,
                        idlePct, fallbackLoadPct, fallbackPanicPct,
                        fan, cpuRespUp, cpuRespDown, cpuHyst);

                    var gpuSub = BuildSmoothGraphCurve(
                        $"AutoFan_{presetTag}_{safeFanName}_GPU",
                        profile.PrimaryGpuTempFanControlId,
                        profile.PrimaryGpuTempSensorName,
                        profile.BaseGpuIdleC + ambShift,
                        gpuCurveLoadTemp,
                        gpuPanicTemp,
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
                        Explanation = $"实测热降幅度偏小，已按自适应舒适响度锚定满载转速 {fallbackLoadPct:F0}%，生成 CPU 与 GPU 混合渐进曲线维持风道换气，待机 {idlePct:F0}% 至 满载 {fallbackLoadPct:F0}%，滞回 {cpuHyst:F1}°C，延时 {cpuRespUp}s。"
                    });
                }
                else
                {
                    bool useGpu = preferGpu && !string.IsNullOrEmpty(profile.PrimaryGpuTempFanControlId);
                    string tId = useGpu ? profile.PrimaryGpuTempFanControlId : profile.PrimaryCpuTempFanControlId;
                    string tName = useGpu ? profile.PrimaryGpuTempSensorName : profile.PrimaryCpuTempSensorName;
                    double iT = (useGpu ? profile.BaseGpuIdleC : profile.BaseCpuIdleC) + ambShift;
                    double lT = useGpu ? gpuCurveLoadTemp : cpuCurveLoadTemp;
                    double pT = useGpu ? gpuPanicTemp : cpuPanicTemp;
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
                        Explanation = $"实测热降幅度偏小，已按自适应舒适响度锚定满载转速 {fallbackLoadPct:F0}%，绑定 {tName} 生成平滑渐进曲线，待机 {idlePct:F0}% 至 满载 {fallbackLoadPct:F0}%，滞回 {hy:F1}°C，延时 {rUp}s。"
                    });
                }
                continue;
            }

            // Dual-Load Radiator Mix Upgrade: when GPU exhaust significantly reduces CPU thermal headroom/power
            // (e.g. AMD PBO holding 94°C while losing 15-17W during 340W GPU load), upgrade the CPU radiator fan
            // to Mix(CPU, GPU) so GPU full-load heat proactively ramps top-exhaust airflow to protect coolant & CPU power!
            bool upgradeRadiatorToDualMix =
                dom == DominantHeatSource.Cpu &&
                fan.Role != FanRole.GpuFan &&
                profile.DualLoadCpuPenaltyC >= 3.5 &&
                !string.IsNullOrEmpty(profile.PrimaryCpuTempFanControlId) &&
                !string.IsNullOrEmpty(profile.PrimaryGpuTempFanControlId);

            if (upgradeRadiatorToDualMix)
            {
                double penaltyExtra = Math.Clamp((profile.DualLoadCpuPenaltyC - 3.0) * (0.9 + perfTol * 0.9), 3.0, 10.0);
                double gpuAuxMaxCap = prefs.Preset == PresetMode.Quiet ? 78.0 : 94.0;
                double gpuAuxLoadPct = Math.Round(Math.Clamp(loadPct + penaltyExtra, loadPct, gpuAuxMaxCap), 1);
                double gpuAuxPanicPct = Math.Min(100, Math.Max(gpuAuxLoadPct + 12, panicPct));

                var cpuSub = BuildSmoothGraphCurve(
                    $"AutoFan_{presetTag}_{safeFanName}_CPU",
                    profile.PrimaryCpuTempFanControlId,
                    profile.PrimaryCpuTempSensorName,
                    profile.BaseCpuIdleC + ambShift,
                    cpuCurveLoadTemp,
                    cpuPanicTemp,
                    idlePct, loadPct, panicPct,
                    fan, cpuRespUp, cpuRespDown, cpuHyst);

                // Start GPU-assisted ramp only once GPU gets genuinely warm so desktop GPU spikes never rev the radiator
                double gpuAuxIdleT = Math.Max(profile.BaseGpuIdleC + 7.0, 42.0) + ambShift;
                double gpuAuxLoadT = Math.Max(gpuAuxIdleT + 10.0, Math.Min(profile.BaseGpuLoadBaselineC + 2.0 + ambShift, gpuPanicTemp - 4.0));
                int gpuAuxRespUp = Math.Clamp(gpuRespUp + 1, 2, 7);
                int gpuAuxRespDown = Math.Clamp(gpuAuxRespUp + 2, 3, 9);

                var gpuSub = BuildSmoothGraphCurve(
                    $"AutoFan_{presetTag}_{safeFanName}_GPU",
                    profile.PrimaryGpuTempFanControlId,
                    profile.PrimaryGpuTempSensorName,
                    gpuAuxIdleT,
                    gpuAuxLoadT,
                    gpuPanicTemp,
                    idlePct, gpuAuxLoadPct, gpuAuxPanicPct,
                    fan, gpuAuxRespUp, gpuAuxRespDown, Math.Max(gpuHyst, 2.0));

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
                    TargetLoadPercent = gpuAuxLoadPct,
                    StartPercent = fan.StartPercent,
                    StopPercent = fan.StopPercent,
                    AvoidBands = new List<ResonanceBand>(),
                    CalibrationPairs = calPairs,
                    Explanation = $"实测双烤时显卡排热带来 +{profile.DualLoadCpuPenaltyC:F1}°C CPU 等效积热，已自动升级为 CPU 与 GPU 混合 Max 曲线：单载紧跟 CPU 控温至 {loadPct:F0}%，双烤显卡高热时联动拉升至 {gpuAuxLoadPct:F0}% 抽走热风保住 CPU 功耗；待机 {idlePct:F0}%，滞回 {cpuHyst:F1}°C，延时 {cpuRespUp}s。"
                });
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
                    cpuCurveLoadTemp,
                    cpuPanicTemp,
                    idlePct, loadPct, panicPct,
                    fan, cpuRespUp, cpuRespDown, cpuHyst);

                var gpuSub = BuildSmoothGraphCurve(
                    $"AutoFan_{presetTag}_{safeFanName}_GPU",
                    profile.PrimaryGpuTempFanControlId,
                    profile.PrimaryGpuTempSensorName,
                    profile.BaseGpuIdleC + ambShift,
                    gpuCurveLoadTemp,
                    gpuPanicTemp,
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
                double loadT = isGpu ? gpuCurveLoadTemp : cpuCurveLoadTemp;
                double panicT = isGpu ? gpuPanicTemp : cpuPanicTemp;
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

        // 4. Compute holistic predicted metrics under a unified standard full-load yardstick for clean preset comparison
        var (estCpuT, estGpuT, estDba, estCpuRet, estGpuRet) = PredictSystemOutcome(profile, loadSpeeds, ambShift, EvalStandardDualWeight);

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
    /// Computes adaptive full-system noise budget from measured acoustic dynamic range (all unlocked fans at 90%),
    /// guarded by physical comfort floors/ceilings so close mics, far mics, and ultra-quiet fans all behave sensibly.
    /// </summary>
    public static double ComputeAdaptiveAcousticBudget(
        CalibrationProfile profile,
        IReadOnlyList<FanAcousticProfile> unlocked,
        double noiseTol)
    {
        var at90 = unlocked.ToDictionary(f => f.FanId, _ => 90.0, StringComparer.OrdinalIgnoreCase);
        double rawSystemMax = PredictTotalDeltaDba(profile, at90);
        double systemMaxDba = rawSystemMax >= 3.0
            ? Math.Clamp(rawSystemMax, 8.0, 28.0)
            : 18.0;

        double fraction = 0.14 + noiseTol * 0.74; // Quiet ~27%, Balanced ~50%, Performance ~77%
        double minGuard = 3.5 + noiseTol * 3.5;   // Quiet >= 4.1, Balanced >= 5.2, Perf >= 6.5
        double maxGuard = 9.0 + noiseTol * 16.0;  // Quiet <= 11.9, Balanced <= 16.7, Perf <= 22.6
        return Math.Round(Math.Clamp(systemMaxDba * fraction, minGuard, maxGuard), 2);
    }

    private static bool IsCpuPinnedAtThermalWall(CalibrationProfile profile)
    {
        return profile.BaseCpuLoadBaselineC >= 89.0 ||
               profile.ThermalSteps.Any(s => s.ActiveLoad == "CPU" && s.CpuThrottled && s.EquilibriumCpuTempC >= 88.0);
    }

    public static double ComputeAdaptiveCpuTargetTemp(CalibrationProfile profile, double perfTol, bool cpuPinnedAtWall)
    {
        if (cpuPinnedAtWall)
        {
            // Anchor target inside a fair competitive band just below the PBO/TjMax wall so CPU doesn't starve GPU budget
            return Math.Round(Math.Clamp(profile.BaseCpuLoadBaselineC - (1.0 + perfTol * 4.5), 76.0, 92.0), 1);
        }

        // Unpinned CPU: anchor around real measured 45% load baseline so 65W cool CPUs & hot ITX CPUs both separate cleanly
        double shift = 7.5 - perfTol * 15.0; // Quiet +4.2°C, Balanced -1.5°C, Performance -6.6°C
        double safetyCap = 87.5 - perfTol * 10.0;
        double floor = Math.Min(safetyCap - 2.0, profile.BaseCpuIdleC + 10.0);
        return Math.Round(Math.Clamp(profile.BaseCpuLoadBaselineC + shift, floor, safetyCap), 1);
    }

    public static (double CoreTargetC, double HotspotTargetC) ComputeAdaptiveGpuTargetTemps(CalibrationProfile profile, double perfTol)
    {
        double coreShift = 6.5 - perfTol * 13.5; // Quiet +3.5°C, Balanced -1.6°C, Performance -6.2°C
        double coreCap = 82.0 - perfTol * 12.0;  // Quiet <= 79.4, Balanced <= 74.8, Perf <= 70.7
        double coreFloor = Math.Min(coreCap - 2.0, profile.BaseGpuIdleC + 10.0);
        double targetCore = Math.Clamp(profile.BaseGpuLoadBaselineC + coreShift, coreFloor, coreCap);

        double baseHot = profile.BaseGpuLoadHotspotC > profile.BaseGpuLoadBaselineC
            ? profile.BaseGpuLoadHotspotC
            : profile.BaseGpuLoadBaselineC + 18.0;
        double hotShift = 7.5 - perfTol * 15.0;
        double hotCap = 94.0 - perfTol * 13.0;
        double targetHot = Math.Clamp(baseHot + hotShift, targetCore + 10.0, hotCap);

        return (Math.Round(targetCore, 1), Math.Round(targetHot, 1));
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
    /// Finds a comfortable Balanced-preset loudness anchor PWM% adapted to this fan's measured dynamic range
    /// (~22% of MaxDeltaDba, clamped to [2.5, 7.5] dBA) and scales smoothly for Quiet / Balanced / Performance.
    /// </summary>
    private static double ComputeBalancedLoudnessTarget(
        FanAcousticProfile fan,
        OptimizationPreferences prefs,
        double noiseTol,
        double idlePct)
    {
        double balancedAnchor = 55.0;
        double fanMaxDba = Math.Max(fan.MaxDeltaDba, fan.Points.Count > 0 ? fan.Points.Max(p => p.RelativeDba) : 0);
        if (fan.Points.Count >= 3 && fanMaxDba >= 1.5)
        {
            double targetDelta = Math.Clamp(fanMaxDba * 0.22, 2.5, 7.5);
            double bestPct = 42.0;
            for (double p = 32.0; p <= 82.0; p += 2.0)
            {
                if (fan.InterpolateDeltaDba(p) <= targetDelta)
                    bestPct = p;
                else
                    break;
            }
            balancedAnchor = Math.Clamp(bestPct, 42.0, 78.0);
        }

        double scale = prefs.Preset switch
        {
            PresetMode.Quiet => 0.74,
            PresetMode.Balanced => 1.00,
            PresetMode.Performance => 1.18,
            _ => 0.70 + noiseTol * 0.56
        };

        double minLoad = Math.Max(idlePct + 14.0, 34.0);
        return Math.Round(Math.Clamp(balancedAnchor * scale, minLoad, 90.0), 1);
    }

    /// <summary>
    /// Greedy marginal cooling-per-dB optimizer over incoherent acoustic power sum:
    /// incorporates CPU radiator inflection knee, GPU core + Hotspot ceilings, and power-normalized dual-load penalty.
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
        double targetGpuHotspot,
        double perfTol,
        double designDualWeight)
    {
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
            var (curCpu, curGpu, curGpuHot, curDba, _, _) = PredictSystemOutcomeWithHotspot(profile, speeds, 0, designDualWeight);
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

                double weightedCooling = cpuGain * (cpuDeficit > 0 ? 1.0 + Math.Min(cpuDeficit, 14.0) * 0.25 : 0.08)
                                       + gpuGain * (gpuDeficit > 0 ? 1.0 + Math.Min(gpuDeficit, 14.0) * 0.25 : 0.05)
                                       + boardGain * 0.48
                                       + dualGain * (0.25 + designDualWeight * 0.35);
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
        PredictSystemOutcome(CalibrationProfile profile, IReadOnlyDictionary<string, double> speeds, double ambShift, double dualWeight)
    {
        var (cpuT, gpuT, _, dba, cpuRet, gpuRet) = PredictSystemOutcomeWithHotspot(profile, speeds, ambShift, dualWeight);
        return (cpuT, gpuT, dba, cpuRet, gpuRet);
    }

    private static (double CpuT, double GpuT, double GpuHotT, double TotalDeltaDba, double CpuRetentionPct, double GpuRetentionPct)
        PredictSystemOutcomeWithHotspot(CalibrationProfile profile, IReadOnlyDictionary<string, double> speeds, double ambShift, double dualWeight)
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

        double estCpu = Math.Clamp(profile.BaseCpuLoadBaselineC + cpuDelta + profile.DualLoadCpuPenaltyC * dualWeight + ambShift, 38, 98);
        double estGpu = Math.Clamp(profile.BaseGpuLoadBaselineC + gpuDelta + profile.DualLoadGpuPenaltyC * dualWeight + ambShift, 35, 92);
        double baseHot = profile.BaseGpuLoadHotspotC > profile.BaseGpuLoadBaselineC ? profile.BaseGpuLoadHotspotC : profile.BaseGpuLoadBaselineC + 18.0;
        double estGpuHot = Math.Clamp(baseHot + gpuDelta * 1.15 + profile.DualLoadGpuPenaltyC * Math.Min(1.0, dualWeight + 0.10) + ambShift, estGpu + 6.0, 108);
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
        double t0 = Math.Clamp(idleTemp - 3.0, 20.0, 58.0);
        double t3 = Math.Max(t0 + 9.0, Math.Clamp(loadTemp, 35.0, 94.0));
        double t4 = Math.Max(t3 + 3.5, Math.Clamp(panicTemp, 45.0, 98.0));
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
