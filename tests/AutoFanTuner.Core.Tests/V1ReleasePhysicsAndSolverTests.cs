using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoFanTuner.Core.Calibration;
using AutoFanTuner.Core.FanControl;
using AutoFanTuner.Core.Models;
using AutoFanTuner.Core.Optimization;
using AutoFanTuner.Core.Stress;
using Xunit;

namespace AutoFanTuner.Core.Tests;

public class V1ReleasePhysicsAndSolverTests
{
    [Fact]
    public async Task BuildIsolatedSingleFanCommands_PinsNonTargetFansQuietAndPreservesLockedPump()
    {
        using var sim = new AutoFanTuner.Core.Hardware.SimulatedHardwareBackend(timeScale: 15.0);
        await sim.InitializeAsync();
        using var cpu = new CpuStressGenerator(1);
        using var gpu = new GpuStressGenerator();
        var orch = new CalibrationOrchestrator(sim, null, cpu, gpu, fastSimulationTiming: true);

        // Blowing locked Pump (#4) must pin Top (#0) & Rear (#5) to quiet 20%, GPU to 0%, and Pump to 100%
        var pumpBlow = orch.BuildIsolatedSingleFanCommands("/lpc/it8689e/control/4", 100f);
        Assert.Equal(100f, pumpBlow["/lpc/it8689e/control/4"]);
        Assert.Equal(20f, pumpBlow["/lpc/it8689e/control/0"]);
        Assert.Equal(20f, pumpBlow["/lpc/it8689e/control/5"]);
        Assert.Equal(0f, pumpBlow["ADLX/AMD Radeon RX 9070 XT/768/control"]);

        // Blowing Top (#0) must keep locked Pump at 100%, Rear at 20%, GPU at 0%, Top at 100%
        var topBlow = orch.BuildIsolatedSingleFanCommands("/lpc/it8689e/control/0", 100f);
        Assert.Equal(100f, topBlow["/lpc/it8689e/control/0"]);
        Assert.Equal(100f, topBlow["/lpc/it8689e/control/4"]);
        Assert.Equal(20f, topBlow["/lpc/it8689e/control/5"]);
        Assert.Equal(0f, topBlow["ADLX/AMD Radeon RX 9070 XT/768/control"]);
    }

    [Fact]
    public void FinalizePerFanAcousticCurve_ImmuneToCrossFanDriftAndMouseClickSpike()
    {
        // Replays real RX 9070 XT raw dBFS data where earlier floor was -78.1..-79.45 dBFS
        // plus an injected transient mouse-click spike at 40% (-64.0 dBFS instead of -71.3 dBFS)
        var ac = new FanAcousticProfile
        {
            FanId = "ADLX/RX9070XT/control",
            FanName = "[显卡] RX 9070 XT",
            Role = FanRole.GpuFan,
            Placement = FanPlacement.Gpu,
            Points = new List<AcousticPoint>
            {
                new() { CommandPercent = 0, Rpm = 0, RawDbfsA = -78.09 },
                new() { CommandPercent = 20, Rpm = 1107, RawDbfsA = -79.45 },
                new() { CommandPercent = 30, Rpm = 1370, RawDbfsA = -77.28 },
                new() { CommandPercent = 40, Rpm = 1720, RawDbfsA = -64.00 }, // mouse click spike!
                new() { CommandPercent = 50, Rpm = 2001, RawDbfsA = -66.36 },
                new() { CommandPercent = 70, Rpm = 2496, RawDbfsA = -61.38 },
                new() { CommandPercent = 100, Rpm = 3170, RawDbfsA = -54.11 }
            }
        };

        CalibrationOrchestrator.FinalizePerFanAcousticCurve(ac, preFanFloorDbfs: -78.5, useLocalRawFloor: true);

        // 0% (0 RPM) MUST be 0.0 dBA (never +7.77 dBA from a later fan's -85.9 dBFS floor!)
        Assert.Equal(0.0, ac.Points[0].RelativeDba);
        Assert.Equal(0.0, ac.Points[1].RelativeDba);
        Assert.InRange(ac.MaxDeltaDba, 24.5, 26.0);

        // Strictly non-decreasing monotonic curve (spike at 40% smoothly suppressed between 30% and 50%)
        for (int i = 1; i < ac.Points.Count; i++)
            Assert.True(ac.Points[i].RelativeDba >= ac.Points[i - 1].RelativeDba,
                $"Expected monotonic RelativeDba at {ac.Points[i].CommandPercent}%");
        Assert.True(ac.Points[3].RelativeDba < ac.Points[4].RelativeDba,
            "Mouse-click spike at 40% should be interpolated cleanly below 50%");
    }

    [Fact]
    public void ComputeTrimmedEnergyAverageDb_RejectsTransientOutlierSpike()
    {
        var samples = new[] { -80.1, -79.8, -80.2, -79.9, -80.0, -35.0, -80.1, -79.7 };
        double avg = CalibrationOrchestrator.ComputeTrimmedEnergyAverageDb(samples);
        Assert.InRange(avg, -80.5, -79.4);
    }

    [Fact]
    public void ComputeDualLoadCpuPenaltyC_CapturesPboPowerDropViaThermalResistance()
    {
        // Replays real Ryzen PBO run: single 93.64°C @ 176.1W (4793 MHz) -> dual 93.69°C @ 161.4W (4701 MHz)
        double penalty = CalibrationOrchestrator.ComputeDualLoadCpuPenaltyC(
            singleTempC: 93.64,
            singlePowerW: 176.1,
            singleClockMhz: 4793,
            dualTempC: 93.69,
            dualPowerW: 161.4,
            dualClockMhz: 4701,
            dualBenchRatio: 1.0, // even if bench ratio were flat, power resistance alone MUST catch it!
            ambientRefC: 32.8);

        Assert.InRange(penalty, 5.2, 6.8);
    }

    [Fact]
    public async Task CpuStressGenerator_BoundedFmaRemainsStableWithoutDrift()
    {
        using var cpu = new CpuStressGenerator(threadCount: Math.Min(2, Environment.ProcessorCount));
        cpu.Start(1.0f);
        await Task.Delay(550);
        double early = cpu.CurrentBenchScore;
        await Task.Delay(750);
        double late = cpu.CurrentBenchScore;
        cpu.Stop();

        Assert.True(double.IsFinite(early) && early > 50, $"Expected positive early score, got {early}");
        Assert.True(double.IsFinite(late) && late > 50, $"Expected positive late score, got {late}");
        double ratio = late / early;
        Assert.InRange(ratio, 0.70, 1.35);
    }

    [Fact]
    public void Solver_UpgradesTopRadiatorToMixWhenDualLoadCpuPenaltyHigh_AndExportsValidFanControlJson()
    {
        var profile = BuildRealisticPbo500WProfile(dualCpuPenaltyC: 5.9, micScale: 1.0);
        var solver = new AcousticThermalSolver();

        var quiet = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Quiet));
        var balanced = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Balanced));
        var perf = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Performance));

        // 1. Top radiator upgrades to Mix(CPU, GPU) when DualLoadCpuPenaltyC >= 3.5°C
        var radBal = balanced.FanPlans.Single(p => p.FanId == "rad");
        Assert.Equal(ExportedCurveType.Mix, radBal.CurveType);
        Assert.Equal(2, radBal.Curves.Count);
        Assert.Equal(0, radBal.MixFunction);
        Assert.Contains("混合 Max", radBal.Explanation);
        Assert.DoesNotContain("·", radBal.Explanation);

        // PBO 95°C CPU curve must NOT place panicT at 92°C below normal operating temp!
        var cpuSub = radBal.Curves[0];
        Assert.True(cpuSub.Points[^1].TempC >= 95.0, $"Expected PBO panicT >= 95°C, got {cpuSub.Points[^1].TempC}");

        // 2. GPU curve must NOT be crushed to 30%/30%/42% — clean separation across presets & reachable loadT!
        var gpuQ = quiet.FanPlans.Single(p => p.FanId == "gpu");
        var gpuB = balanced.FanPlans.Single(p => p.FanId == "gpu");
        var gpuP = perf.FanPlans.Single(p => p.FanId == "gpu");
        Assert.True(gpuB.TargetLoadPercent > gpuQ.TargetLoadPercent + 4.0,
            $"Expected Balanced GPU ({gpuB.TargetLoadPercent}%) > Quiet ({gpuQ.TargetLoadPercent}%)");
        Assert.True(gpuP.TargetLoadPercent > gpuB.TargetLoadPercent + 4.0,
            $"Expected Perf GPU ({gpuP.TargetLoadPercent}%) > Balanced ({gpuB.TargetLoadPercent}%)");
        Assert.True(gpuB.Curves[0].Points[3].TempC <= 60.0,
            $"Cool-core GPU load point should track real 54°C operating range, got {gpuB.Curves[0].Points[3].TempC}°C");

        // 3. When DualLoadCpuPenaltyC is small (< 3.5°C), Top radiator remains a single CPU Graph curve
        var lowDualProfile = BuildRealisticPbo500WProfile(dualCpuPenaltyC: 1.5, micScale: 1.0);
        var lowDualBal = solver.Solve(lowDualProfile, OptimizationPreferences.ForPreset(PresetMode.Balanced));
        Assert.Equal(ExportedCurveType.Graph, lowDualBal.FanPlans.Single(p => p.FanId == "rad").CurveType);

        // 4. Verify exported FanControl v262 JSON contains the MixFanCurve cleanly
        var tmpDir = Path.Combine(Path.GetTempPath(), "AutoFanTuner_V1Test_" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            var exporter = new FanControlExporter();
            var bundleMap = new Dictionary<PresetMode, OptimizationResult>
            {
                [PresetMode.Quiet] = quiet,
                [PresetMode.Balanced] = balanced,
                [PresetMode.Performance] = perf
            };
            var bundle = exporter.ExportPresetBundle(profile, bundleMap, tmpDir, baseConfigPath: null);
            Assert.True(bundle.Success, bundle.Message);
            var balJson = File.ReadAllText(bundle.ExportedFiles["Balanced"]);
            var root = JsonNode.Parse(balJson)!;
            var curves = root["FanControl"]!["FanCurves"]!.AsArray();
            var mixNode = curves.FirstOrDefault(c => c?["Name"]?.GetValue<string>() == radBal.PrimaryCurveName);
            Assert.NotNull(mixNode);
            Assert.Equal(2, mixNode!["SelectedFanCurves"]!.AsArray().Count);
            Assert.Equal(0, mixNode["SelectedMixFunction"]!.GetValue<int>());
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public void Solver_AdaptsAcrossFourPcArchetypes_Cool65W_ItxHotbox_Pbo500W_AndFarVsCloseMic()
    {
        var solver = new AcousticThermalSolver();

        // Archetype 1: 65W Cool Office PC (62°C CPU, 58°C GPU, quiet fans ~11 dBA)
        var cool65W = BuildArchetypeProfile(
            cpuIdle: 34, cpuBase: 62, gpuIdle: 32, gpuBase: 58, gpuHot: 72,
            dualCpuPen: 1.2, dualGpuPen: 1.0, maxFanDba: 11.0, coolingType: "air");
        var cQ = solver.Solve(cool65W, OptimizationPreferences.ForPreset(PresetMode.Quiet));
        var cB = solver.Solve(cool65W, OptimizationPreferences.ForPreset(PresetMode.Balanced));
        var cP = solver.Solve(cool65W, OptimizationPreferences.ForPreset(PresetMode.Performance));
        Assert.True(cB.FanPlans.Single(f => f.FanId == "rad").TargetLoadPercent > cQ.FanPlans.Single(f => f.FanId == "rad").TargetLoadPercent,
            "65W cool CPU should still separate Quiet vs Balanced instead of collapsing flat");
        Assert.True(cP.EstimatedFullLoadDeltaDba >= cB.EstimatedFullLoadDeltaDba);

        // Archetype 2: ITX Hotbox (86°C CPU, 79°C GPU, 96°C Hotspot, loud 27 dBA fans)
        var itxHot = BuildArchetypeProfile(
            cpuIdle: 44, cpuBase: 86, gpuIdle: 42, gpuBase: 79, gpuHot: 96,
            dualCpuPen: 4.5, dualGpuPen: 5.0, maxFanDba: 27.0, coolingType: "air");
        var iQ = solver.Solve(itxHot, OptimizationPreferences.ForPreset(PresetMode.Quiet));
        var iP = solver.Solve(itxHot, OptimizationPreferences.ForPreset(PresetMode.Performance));
        Assert.True(iP.EstimatedFullLoadCpuTempC <= iQ.EstimatedFullLoadCpuTempC);
        Assert.True(iP.EstimatedFullLoadGpuTempC <= iQ.EstimatedFullLoadGpuTempC);
        Assert.True(iP.FanPlans.Single(f => f.FanId == "gpu").TargetLoadPercent >= 65.0);

        // Archetype 3 & 4: Close Mic (26 dBA span) vs Far Mic (11 dBA span) on identical thermal rig
        var closeMic = BuildRealisticPbo500WProfile(dualCpuPenaltyC: 5.9, micScale: 1.0);
        var farMic = BuildRealisticPbo500WProfile(dualCpuPenaltyC: 5.9, micScale: 0.42);
        var closeBal = solver.Solve(closeMic, OptimizationPreferences.ForPreset(PresetMode.Balanced));
        var farBal = solver.Solve(farMic, OptimizationPreferences.ForPreset(PresetMode.Balanced));

        double closeGpuPct = closeBal.FanPlans.Single(f => f.FanId == "gpu").TargetLoadPercent;
        double farGpuPct = farBal.FanPlans.Single(f => f.FanId == "gpu").TargetLoadPercent;
        Assert.True(Math.Abs(closeGpuPct - farGpuPct) <= 18.0,
            $"Adaptive budget should keep Close-mic ({closeGpuPct}%) and Far-mic ({farGpuPct}%) balanced GPU speeds reasonably consistent");
    }

    private static CalibrationProfile BuildRealisticPbo500WProfile(double dualCpuPenaltyC, double micScale)
    {
        return new CalibrationProfile
        {
            CoolingType = "water",
            BaseCpuIdleC = 41,
            BaseGpuIdleC = 36,
            BaseCpuLoadBaselineC = 93.6,
            BaseGpuLoadBaselineC = 54,
            BaseGpuLoadHotspotC = 80,
            DualLoadCpuPenaltyC = dualCpuPenaltyC,
            DualLoadGpuPenaltyC = 4.0,
            PrimaryCpuTempFanControlId = "/amdcpu/0/temperature/10",
            PrimaryCpuTempSensorName = "CCDs Average (Tdie)",
            PrimaryGpuTempFanControlId = "ADLX/RX9070XT/temp/GPU",
            PrimaryGpuTempSensorName = "GPU Core",
            FanAcoustics = new List<FanAcousticProfile>
            {
                new() { FanId = "pump", FanControlId = "/lpc/4", FanName = "[水泵] 主板风扇 #5", Role = FanRole.Pump, Placement = FanPlacement.Pump, IsLocked = true },
                BuildFan("gpu", "ADLX/control", "[显卡] RX 9070 XT", FanRole.GpuFan, FanPlacement.Gpu, 25.3 * micScale, zeroRpm: true),
                BuildFan("rad", "/lpc/0", "[顶部] 主板风扇 #1", FanRole.CaseOrRadiator, FanPlacement.Top, 25.0 * micScale, zeroRpm: false),
                BuildFan("rear", "/lpc/5", "[背部] 主板风扇 #6", FanRole.CaseOrRadiator, FanPlacement.Rear, 23.8 * micScale, zeroRpm: true)
            },
            FanSensitivities = new List<FanThermalSensitivity>
            {
                new() { FanId = "gpu", FanName = "[显卡] RX 9070 XT", CpuCoolingDegPer10Pct = 0.0, GpuCoolingDegPer10Pct = 1.8, DominantSource = DominantHeatSource.Gpu, GpuWeight = 1 },
                new() { FanId = "rad", FanName = "[顶部] 主板风扇 #1", CpuCoolingDegPer10Pct = 0.55, GpuCoolingDegPer10Pct = 0.0, BenchGainPctPer10Pct = 0.25, OptimalKneePercent = 78, LowSpeedScoreDeclining = true, DominantSource = DominantHeatSource.Cpu, CpuWeight = 1 },
                new() { FanId = "rear", FanName = "[背部] 主板风扇 #6", CpuCoolingDegPer10Pct = 0.05, GpuCoolingDegPer10Pct = 0.15, BoardCoolingDegPer10Pct = 0.20, DualLoadCoolingScore = 0.20, DominantSource = DominantHeatSource.LowImpact }
            }
        };
    }

    private static CalibrationProfile BuildArchetypeProfile(
        double cpuIdle, double cpuBase, double gpuIdle, double gpuBase, double gpuHot,
        double dualCpuPen, double dualGpuPen, double maxFanDba, string coolingType)
    {
        return new CalibrationProfile
        {
            CoolingType = coolingType,
            BaseCpuIdleC = cpuIdle,
            BaseGpuIdleC = gpuIdle,
            BaseCpuLoadBaselineC = cpuBase,
            BaseGpuLoadBaselineC = gpuBase,
            BaseGpuLoadHotspotC = gpuHot,
            DualLoadCpuPenaltyC = dualCpuPen,
            DualLoadGpuPenaltyC = dualGpuPen,
            PrimaryCpuTempFanControlId = "/cpu/temp",
            PrimaryCpuTempSensorName = "CPU Package",
            PrimaryGpuTempFanControlId = "/gpu/temp",
            PrimaryGpuTempSensorName = "GPU Core",
            FanAcoustics = new List<FanAcousticProfile>
            {
                BuildFan("rad", "/lpc/0", "[顶部] CPU风扇", FanRole.CaseOrRadiator, FanPlacement.Top, maxFanDba, zeroRpm: false),
                BuildFan("gpu", "/gpu/ctrl", "[显卡] GPU风扇", FanRole.GpuFan, FanPlacement.Gpu, maxFanDba * 1.05, zeroRpm: true),
                BuildFan("rear", "/lpc/5", "[背部] 排风扇", FanRole.CaseOrRadiator, FanPlacement.Rear, maxFanDba * 0.9, zeroRpm: false)
            },
            FanSensitivities = new List<FanThermalSensitivity>
            {
                new() { FanId = "rad", FanName = "[顶部] CPU风扇", CpuCoolingDegPer10Pct = 1.6, GpuCoolingDegPer10Pct = 0.1, DominantSource = DominantHeatSource.Cpu, CpuWeight = 0.94, GpuWeight = 0.06 },
                new() { FanId = "gpu", FanName = "[显卡] GPU风扇", CpuCoolingDegPer10Pct = 0.0, GpuCoolingDegPer10Pct = 2.0, DominantSource = DominantHeatSource.Gpu, GpuWeight = 1.0 },
                new() { FanId = "rear", FanName = "[背部] 排风扇", CpuCoolingDegPer10Pct = 0.1, GpuCoolingDegPer10Pct = 0.15, DominantSource = DominantHeatSource.LowImpact }
            }
        };
    }

    private static FanAcousticProfile BuildFan(string id, string fcId, string name, FanRole role, FanPlacement placement, double maxDba, bool zeroRpm)
    {
        var pts = new List<AcousticPoint>();
        for (int p = 0; p <= 100; p += 10)
        {
            double rpm = (zeroRpm && p == 0) ? 0 : 500 + p * 20;
            double frac = Math.Pow(Math.Max(0, (p - 20) / 80.0), 1.35);
            pts.Add(new AcousticPoint
            {
                CommandPercent = p,
                Rpm = rpm,
                RelativeDba = Math.Round(maxDba * frac, 2)
            });
        }
        return new FanAcousticProfile
        {
            FanId = id,
            FanControlId = fcId,
            FanName = name,
            Role = role,
            Placement = placement,
            ZeroRpmCapable = zeroRpm,
            StartPercent = zeroRpm ? 10 : 0,
            MinEffectivePercent = role == FanRole.GpuFan ? 25 : 15,
            MaxDeltaDba = Math.Round(maxDba, 2),
            Points = pts
        };
    }
}
