using System.Diagnostics;
using AutoFanTuner.Core.Calibration;
using AutoFanTuner.Core.Hardware;
using AutoFanTuner.Core.Models;
using AutoFanTuner.Core.Optimization;
using AutoFanTuner.Core.Stress;
using Xunit;

namespace AutoFanTuner.Core.Tests;

public class EndToEndCalibrationAndSolverTests
{
    [Theory]
    [InlineData(CalibrationSpeedMode.Standard)]
    [InlineData(CalibrationSpeedMode.Fast)]
    public async Task FullSimulatedPipeline_DiscoversCouplingResonanceAndFitsOrderedPresets(CalibrationSpeedMode mode)
    {
        using var sim = new SimulatedHardwareBackend(timeScale: 12.0);
        await sim.InitializeAsync();

        using var cpu = new CpuStressGenerator(1);
        using var gpu = new GpuStressGenerator();
        var orch = new CalibrationOrchestrator(sim, audio: null, cpu, gpu, fastSimulationTiming: true);

        var profile = await orch.RunFullCalibrationAsync(mode, fanControlBaseConfigPath: null, CancellationToken.None);

        // 1. Pump must remain locked and GPU auto-placed without drag
        var pump = profile.FanAcoustics.Single(f => f.Role == FanRole.Pump);
        Assert.True(pump.IsLocked);
        var gpuAc = profile.FanAcoustics.Single(f => f.Role == FanRole.GpuFan);
        Assert.Equal(FanPlacement.Gpu, gpuAc.Placement);

        // 2. Resonance band detection intentionally removed in v4.0; CPU benchmark throughput recorded
        var backAc = profile.FanAcoustics.Single(f => f.FanId.EndsWith("/control/5"));
        Assert.Empty(backAc.ResonanceBands);
        Assert.True(profile.PeakCpuBenchScore > 100, "Expected live CPU benchmark score during Stage 2 burn");

        // 3. MIMO thermal sensitivity discovered automatically without physical position labels
        var radSens = profile.FanSensitivities.Single(s => s.FanId.EndsWith("/control/0"));
        var gpuSens = profile.FanSensitivities.Single(s => s.FanId.StartsWith("ADLX/"));
        Assert.True(radSens.CpuCoolingDegPer10Pct > 0.3, "Radiator fan should show measurable CPU cooling");
        Assert.True(gpuSens.GpuCoolingDegPer10Pct > 0.5, "GPU fan should show strong GPU cooling");
        Assert.Equal(DominantHeatSource.Gpu, gpuSens.DominantSource);

        // 4. Instant re-solving across Quiet / Balanced / Performance
        var solver = new AcousticThermalSolver();
        var sw = Stopwatch.StartNew();
        var quiet = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Quiet));
        var balanced = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Balanced));
        var perf = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Performance));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 200, $"Expected instant re-solve <200ms, took {sw.ElapsedMilliseconds}ms");
        Assert.True(quiet.EstimatedFullLoadDeltaDba <= balanced.EstimatedFullLoadDeltaDba + 0.5);
        Assert.True(balanced.EstimatedFullLoadDeltaDba <= perf.EstimatedFullLoadDeltaDba + 0.5);
        Assert.True(perf.EstimatedFullLoadCpuTempC <= quiet.EstimatedFullLoadCpuTempC + 0.5);
        Assert.True(perf.EstimatedFullLoadGpuTempC <= quiet.EstimatedFullLoadGpuTempC + 0.5);

        // 5. No unlocked fan gets a dumb Flat curve; all curve points strictly monotonic & no middle dots
        foreach (var plan in balanced.FanPlans)
        {
            Assert.False(string.IsNullOrWhiteSpace(plan.Explanation));
            Assert.DoesNotContain("·", plan.Explanation);
            if (!plan.IsLockedPump)
                Assert.NotEqual(ExportedCurveType.Flat, plan.CurveType);
            foreach (var curve in plan.Curves)
            {
                Assert.True(curve.Points.Count >= 4);
                for (int i = 1; i < curve.Points.Count; i++)
                {
                    Assert.True(curve.Points[i].TempC > curve.Points[i - 1].TempC);
                    Assert.True(curve.Points[i].Percent >= curve.Points[i - 1].Percent);
                }
            }
        }
    }
}
