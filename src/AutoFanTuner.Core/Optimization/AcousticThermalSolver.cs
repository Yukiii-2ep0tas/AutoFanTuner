using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.Optimization;

/// <summary>
/// White-box MIMO Acoustic-Thermal-Frequency Joint Optimizer.
/// Given a saved CalibrationProfile and user preferences (Quiet/Balanced/Performance or custom sliders),
/// solves optimal per-fan curves, Mix bindings, Hysteresis/ResponseTime, and Resonance Avoid steps in <10ms.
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

        // 1. Solve optimal full-load fan speed vector using marginal cooling-per-dB greedy coordinate ascent!
        var loadSpeeds = OptimizeLoadVector(profile, unlocked, sensMap, maxTotalDeltaDba, targetCpuLoadTemp, targetGpuLoadTemp, perfTol);

        // 2. Solve quiet idle speeds (respecting hardware Start/Stop & user annoyance marks)
        var idleSpeeds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var fan in unlocked)
        {
            double idlePct = fan.ZeroRpmCapable && noiseTol < 0.65
                ? 0.0
                : Math.Max(fan.MinEffectivePercent, fan.Role == FanRole.GpuFan ? 25.0 : 20.0);

            // Don't start louder than +1.5 dBA at idle
            while (idlePct > 0 && fan.InterpolateDeltaDba(idlePct) > 1.5 + noiseTol * 1.5)
            {
                idlePct = Math.Max(0, idlePct - 5);
                if (idlePct < fan.StartPercent && fan.ZeroRpmCapable) { idlePct = 0; break; }
                if (idlePct <= fan.MinEffectivePercent) break;
            }
            idleSpeeds[fan.FanId] = AvoidResonance(idlePct, fan.ResonanceBands, pushHigher: false);
        }

        // 3. Build individual FanOptimizationPlans (Graph / Mix / Flat) with Avoid-Zone steps and Dynamic Hysteresis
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
                    Explanation = "已锁定为水泵保护通道，保留原恒定转速配置以确保冷液循环与轴承寿命。"
                });
                continue;
            }

            sensMap.TryGetValue(fan.FanId, out var sens);
            var dom = sens?.DominantSource ?? (fan.Role == FanRole.GpuFan ? DominantHeatSource.Gpu : DominantHeatSource.Cpu);
            double idlePct = idleSpeeds.TryGetValue(fan.FanId, out var ip) ? ip : 20;
            double loadPct = loadSpeeds.TryGetValue(fan.FanId, out var lp) ? lp : 60;
            double panicPct = Math.Min(100, Math.Max(loadPct + 15, perfTol > 0.7 ? 100 : 88));

            // Dynamic hysteresis & response time tuned by preset + Stage 3 measured transient profile
            var dyn = profile.DynamicProfile;
            double quietBonus = (1.0 - noiseTol);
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

            if (dom == DominantHeatSource.LowImpact)
            {
                double flatPct = Math.Round(AvoidResonance(Math.Max(idlePct, Math.Min(loadPct, 35)), fan.ResonanceBands, pushHigher: false));
                plans.Add(new FanOptimizationPlan
                {
                    FanId = fan.FanId,
                    FanControlId = fan.FanControlId,
                    FanName = fan.FanName,
                    Role = fan.Role,
                    ForceApply = fan.ForceApply,
                    CurveType = ExportedCurveType.Flat,
                    PrimaryCurveName = $"AutoFan_{presetTag}_{safeFanName}",
                    FlatPercent = flatPct,
                    TargetIdlePercent = flatPct,
                    TargetLoadPercent = flatPct,
                    StartPercent = fan.StartPercent,
                    StopPercent = fan.StopPercent,
                    AvoidBands = fan.ResonanceBands,
                    CalibrationPairs = calPairs,
                    Explanation = $"实测该风扇对 CPU/GPU 降温贡献极微（<0.25°C/10%），拉高纯属白增噪音；已锁定在静音低速 {flatPct:F0}% 维持基础换气。"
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
                    AvoidBands = fan.ResonanceBands,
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
                    AvoidBands = fan.ResonanceBands,
                    CalibrationPairs = calPairs,
                    Explanation = BuildExplanation(fan, sens, dom, idlePct, loadPct, rUp, hyst)
                });
            }
        }

        // 4. Compute holistic predicted metrics at full load
        var (estCpuT, estGpuT, estDba, estCpuRet, estGpuRet) = PredictSystemOutcome(profile, loadSpeeds, ambShift);

        string summary = prefs.Preset switch
        {
            PresetMode.Quiet => $"安静模式：把满载总增噪压在约 +{estDba:F1} dBA，允许核心偏高但安全运行，日常基本听不见风扇变化。",
            PresetMode.Balanced => $"均衡甜点模式：在噪音 (+{estDba:F1} dBA) 与性能留存 (CPU {estCpuRet:F0}% / GPU {estGpuRet:F0}%) 之间找到最佳拐点。",
            PresetMode.Performance => $"性能满血模式：优先保住 Boost 频率 (CPU {estCpuRet:F0}% / GPU {estGpuRet:F0}%)，同时克制低效风扇不盲目全速干吼。",
            _ => $"自定义方案：预计满载 CPU {estCpuT:F0}°C / GPU {estGpuT:F0}°C，相对环境底噪 +{estDba:F1} dBA。"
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
    /// Greedy marginal cooling-per-dB optimizer over incoherent acoustic power sum:
    /// repeatedly nudges whichever fan delivers the best thermal relief per unit of added total sound pressure.
    /// </summary>
    private static Dictionary<string, double> OptimizeLoadVector(
        CalibrationProfile profile,
        List<FanAcousticProfile> unlocked,
        Dictionary<string, FanThermalSensitivity> sensMap,
        double maxTotalDeltaDba,
        double targetCpuTemp,
        double targetGpuTemp,
        double perfTol)
    {
        var speeds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in unlocked)
        {
            double startFloor = Math.Max(f.MinEffectivePercent, f.Role == FanRole.GpuFan ? 30.0 : 25.0);
            speeds[f.FanId] = startFloor;
        }

        const double step = 2.5;
        for (int iter = 0; iter < 140; iter++)
        {
            var (curCpu, curGpu, curDba, _, _) = PredictSystemOutcome(profile, speeds, 0);
            double cpuDeficit = Math.Max(0, curCpu - targetCpuTemp);
            double gpuDeficit = Math.Max(0, curGpu - targetGpuTemp);

            // Stop when both thermal targets are satisfied OR we hit the noise ceiling (unless high-perf override)
            if (cpuDeficit <= 0.3 && gpuDeficit <= 0.3) break;
            if (curDba >= maxTotalDeltaDba && perfTol < 0.85) break;
            if (curDba >= maxTotalDeltaDba + 3.5) break;

            string? bestFanId = null;
            double bestScore = 0;

            foreach (var f in unlocked)
            {
                double curU = speeds[f.FanId];
                double maxAllowed = f.UserAnnoyancePercent.HasValue && perfTol < 0.7
                    ? Math.Min(100, f.UserAnnoyancePercent.Value + 10)
                    : 100.0;
                if (curU + step > maxAllowed) continue;

                sensMap.TryGetValue(f.FanId, out var s);
                double cpuGain = Math.Max(0, s?.CpuCoolingDegPer10Pct ?? 0) * (step / 10.0);
                double gpuGain = Math.Max(0, s?.GpuCoolingDegPer10Pct ?? 0) * (step / 10.0);

                // Weighted thermal benefit based on what is actually hotter than target right now
                double weightedCooling = cpuGain * (cpuDeficit > 0 ? 1.0 + cpuDeficit * 0.25 : 0.08)
                                       + gpuGain * (gpuDeficit > 0 ? 1.0 + gpuDeficit * 0.25 : 0.08);
                if (weightedCooling <= 0.01) continue;

                double trialU = curU + step;
                speeds[f.FanId] = trialU;
                double nextDba = PredictTotalDeltaDba(profile, speeds);
                speeds[f.FanId] = curU;

                double addedDba = Math.Max(0.08, nextDba - curDba);
                // Penalize stepping directly into a known resonance band
                bool inResonance = f.ResonanceBands.Any(b => trialU >= b.StartPercent && trialU <= b.EndPercent);
                double resonancePenalty = inResonance ? 0.65 : 1.0;

                double score = (weightedCooling / addedDba) * resonancePenalty;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestFanId = f.FanId;
                }
            }

            if (bestFanId == null) break;
            speeds[bestFanId] += step;
        }

        // Snap final load points cleanly outside resonance bands
        foreach (var f in unlocked)
        {
            speeds[f.FanId] = Math.Round(AvoidResonance(speeds[f.FanId], f.ResonanceBands, pushHigher: perfTol > 0.5), 1);
        }

        return speeds;
    }

    public static double PredictTotalDeltaDba(CalibrationProfile profile, IReadOnlyDictionary<string, double> speeds)
    {
        // Convert each fan's ΔdBA above ambient into acoustic power ratio P_i / P_ambient = 10^(Δ/10) - 1
        double totalPowerRatio = 1.0; // ambient = 1.0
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
        var sensMap = profile.FanSensitivities.ToDictionary(s => s.FanId, StringComparer.OrdinalIgnoreCase);

        // Baseline in Stage 2 was measured at 45% across all unlocked fans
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
        double estDba = PredictTotalDeltaDba(profile, speeds);

        double cpuRet = EstimateClockRetention(profile.CpuThrottleCurve, estCpu, throttleStartC: 76.0, slopePctPerDeg: 0.55);
        double gpuRet = EstimateClockRetention(profile.GpuThrottleCurve, estGpu, throttleStartC: 66.0, slopePctPerDeg: 0.40);

        return (estCpu, estGpu, estDba, cpuRet, gpuRet);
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
        double t0 = Math.Clamp(idleTemp - 3, 25, 48);
        double t1 = Math.Clamp(idleTemp + 8, t0 + 6, 60);
        double t2 = Math.Clamp((t1 + loadTemp) * 0.5, t1 + 5, loadTemp - 4);
        double t3 = Math.Clamp(loadTemp, t2 + 5, panicTemp - 5);
        double t4 = Math.Clamp(panicTemp, t3 + 4, 98);

        double p0 = idlePct;
        double p1 = Math.Max(idlePct, idlePct + (loadPct - idlePct) * 0.18);
        double p2 = idlePct + (loadPct - idlePct) * 0.55;
        double p3 = loadPct;
        double p4 = Math.Max(loadPct, panicPct);

        // Enforce hardware Start% dead-zone cleanly if spinning up from Zero-RPM
        if (fan.ZeroRpmCapable && p0 == 0 && p1 > 0 && p1 < fan.StartPercent)
            p1 = fan.StartPercent;

        var rawPts = new List<CurvePoint>
        {
            new(t0, AvoidResonance(p0, fan.ResonanceBands, false)),
            new(t1, AvoidResonance(p1, fan.ResonanceBands, false)),
            new(t2, AvoidResonance(p2, fan.ResonanceBands, true)),
            new(t3, AvoidResonance(p3, fan.ResonanceBands, true)),
            new(t4, p4)
        };

        // Inject crisp jump-step pairs across any resonance band that the monotonic curve crosses!
        var finalPts = InjectResonanceAvoidSteps(rawPts, fan.ResonanceBands);

        // Ensure strict monotonic non-decreasing temperature and speed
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

    private static List<CurvePoint> InjectResonanceAvoidSteps(List<CurvePoint> pts, List<ResonanceBand> bands)
    {
        if (bands.Count == 0) return pts;

        var result = new List<CurvePoint> { pts[0] };
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];

            foreach (var band in bands.OrderBy(x => x.StartPercent))
            {
                if (a.Percent < band.StartPercent && b.Percent > band.EndPercent)
                {
                    double midPct = (band.StartPercent + band.EndPercent) / 2.0;
                    double frac = (midPct - a.Percent) / Math.Max(0.1, b.Percent - a.Percent);
                    double crossT = a.TempC + frac * (b.TempC - a.TempC);

                    // Create a crisp 0.4°C step jump cleanly over [StartPercent..EndPercent]
                    if (crossT - 0.3 > result[^1].TempC && crossT + 0.3 < b.TempC)
                    {
                        result.Add(new CurvePoint(crossT - 0.2, Math.Max(0, band.StartPercent - 1)));
                        result.Add(new CurvePoint(crossT + 0.2, Math.Min(100, band.EndPercent + 1)));
                    }
                }
            }

            result.Add(b);
        }

        return result;
    }

    private static double AvoidResonance(double pct, List<ResonanceBand> bands, bool pushHigher)
    {
        foreach (var b in bands)
        {
            if (pct >= b.StartPercent && pct <= b.EndPercent)
            {
                return pushHigher ? Math.Min(100, b.EndPercent + 1.5) : Math.Max(0, b.StartPercent - 1.5);
            }
        }
        return pct;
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
            DominantHeatSource.Cpu => $"实测主要为 CPU 降温（每 +10% 约降 {sens?.CpuCoolingDegPer10Pct:F1}°C），自动绑定 CPU 温度曲线",
            DominantHeatSource.Gpu => $"实测主要为 GPU 降温（每 +10% 约降 {sens?.GpuCoolingDegPer10Pct:F1}°C），自动绑定 GPU 温度曲线",
            DominantHeatSource.Mixed => $"实测同时帮助 CPU（{sens?.CpuCoolingDegPer10Pct:F1}°C/10%）与 GPU（{sens?.GpuCoolingDegPer10Pct:F1}°C/10%）降温，自动生成 CPU+GPU 混合 Max 曲线",
            _ => "已按综合热响应自动绑定主温控曲线"
        });

        parts.Add($"待机 {idlePct:F0}% → 满载 {loadPct:F0}%，滞回 {hyst:F1}°C / 延时 {respUp}s 防拉风箱");

        if (fan.ResonanceBands.Count > 0)
        {
            var bandStr = string.Join("、", fan.ResonanceBands.Select(b => $"{b.StartPercent:F0}%–{b.EndPercent:F0}%({b.PeakHz:F0}Hz)"));
            parts.Add($"已自动跃过共振异响区 {bandStr}");
        }

        return string.Join("；", parts) + "。";
    }

    private static string SanitizeCurveName(string raw)
    {
        var cleaned = new string(raw.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' || (c >= 0x4E00 && c <= 0x9FFF)).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "Fan" : cleaned[..Math.Min(cleaned.Length, 24)];
    }
}
