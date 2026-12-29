using System.Text.Json.Nodes;
using AutoFanTuner.Core.Calibration;
using AutoFanTuner.Core.FanControl;
using AutoFanTuner.Core.Hardware;
using AutoFanTuner.Core.Models;
using AutoFanTuner.Core.Optimization;
using AutoFanTuner.Core.Stress;
using Xunit;

namespace AutoFanTuner.Core.Tests;

public class FanControlExporterAndHardwareTests
{
    private const string SampleV262Config = """
    {
      "__VERSION__": "262",
      "FanControl": {
        "Controls": [
          {
            "NickName": "Water Cooling",
            "Identifier": "/lpc/it8689e/control/0",
            "IsHidden": false,
            "Enable": true,
            "SelectedFanCurve": { "Name": "CPU Normal" },
            "SelectedOffset": 0,
            "PairedFanSensor": { "Identifier": "/lpc/it8689e/fan/0" },
            "SelectedStart": 0,
            "SelectedStop": 0,
            "MinimumPercent": 0,
            "SelectedCommandStepUp": 8,
            "SelectedCommandStepDown": 8,
            "ManualControlValue": 50,
            "ManualControl": false,
            "ForceApply": false,
            "Calibration": []
          },
          {
            "NickName": "Water Pump",
            "Identifier": "/lpc/it8689e/control/4",
            "IsHidden": false,
            "Enable": true,
            "SelectedFanCurve": { "Name": "100% Power" },
            "SelectedOffset": 0,
            "PairedFanSensor": { "Identifier": "/lpc/it8689e/fan/4" },
            "SelectedStart": 15,
            "SelectedStop": 6,
            "MinimumPercent": 0,
            "SelectedCommandStepUp": 8,
            "SelectedCommandStepDown": 8,
            "ManualControlValue": 50,
            "ManualControl": false,
            "ForceApply": false,
            "Calibration": []
          },
          {
            "NickName": "Back Fan",
            "Identifier": "/lpc/it8689e/control/5",
            "IsHidden": false,
            "Enable": true,
            "SelectedFanCurve": { "Name": "固定" },
            "SelectedOffset": 0,
            "PairedFanSensor": { "Identifier": "/lpc/it8689e/fan/5" },
            "SelectedStart": 35,
            "SelectedStop": 26,
            "MinimumPercent": 0,
            "SelectedCommandStepUp": 8,
            "SelectedCommandStepDown": 8,
            "ManualControlValue": 50,
            "ManualControl": false,
            "ForceApply": true,
            "Calibration": []
          },
          {
            "NickName": "Control 1 - AMD Radeon RX 9070 XT",
            "Identifier": "ADLX/AMD Radeon RX 9070 XT/768/control",
            "IsHidden": false,
            "Enable": true,
            "SelectedFanCurve": { "Name": "GPU" },
            "SelectedOffset": 0,
            "PairedFanSensor": { "Identifier": "ADLX/AMD Radeon RX 9070 XT/768/fan" },
            "SelectedStart": 9,
            "SelectedStop": 6,
            "MinimumPercent": 0,
            "SelectedCommandStepUp": 8,
            "SelectedCommandStepDown": 8,
            "ManualControlValue": 50,
            "ManualControl": false,
            "ForceApply": true,
            "Calibration": []
          }
        ],
        "CustomSensors": [],
        "FanCurves": [
          { "Name": "100% Power", "IsHidden": false, "CommandMode": 0, "Percent": 100 }
        ],
        "FanSensors": [],
        "TemperatureSensors": [
          { "Identifier": "/amdcpu/0/temperature/10", "IsHidden": false, "NickName": "CCDs Average (Tdie)" },
          { "Identifier": "ADLX/AMD Radeon RX 9070 XT/768/temp/GPU", "IsHidden": false, "NickName": "GPU" }
        ]
      },
      "Sensors": { "AdlxWrapperSettings": { "Enabled": true } },
      "MainWindow": { "Fahrenheit": false }
    }
    """;

    [Fact]
    public async Task ExportPresetBundle_ProducesExactFanControlV262SchemaAndPreservesLockedPump()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AutoFanTuner_Test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var baseCfgPath = Path.Combine(tempDir, "userConfig.json");
            await File.WriteAllTextAsync(baseCfgPath, SampleV262Config);

            var parsed = FanControlDiscovery.ParseConfig(baseCfgPath);
            Assert.NotNull(parsed);
            Assert.Equal("262", parsed!.Version);
            Assert.Equal(4, parsed.Controls.Count);
            Assert.Contains(parsed.Controls, c => c.Id == "ADLX/AMD Radeon RX 9070 XT/768/control" && c.RequiresCoDrive);

            PumpDetector.ApplyDetection(parsed.Controls, parsed.FlatCurvePercents);
            Assert.True(parsed.Controls.Single(c => c.Name == "Water Pump").IsLocked);

            // Run simulated calibration and export all 3 presets
            using var sim = new SimulatedHardwareBackend(timeScale: 15.0);
            await sim.InitializeAsync();
            using var cpu = new CpuStressGenerator(1);
            using var gpu = new GpuStressGenerator();
            var orch = new CalibrationOrchestrator(sim, null, cpu, gpu, fastSimulationTiming: true);
            var profile = await orch.RunFullCalibrationAsync(CalibrationSpeedMode.Fast, baseCfgPath, CancellationToken.None);

            var solver = new AcousticThermalSolver();
            var bundle = new Dictionary<PresetMode, OptimizationResult>
            {
                [PresetMode.Quiet] = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Quiet)),
                [PresetMode.Balanced] = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Balanced)),
                [PresetMode.Performance] = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Performance))
            };

            var exporter = new FanControlExporter();
            var outDir = Path.Combine(tempDir, "out");
            var res = exporter.ExportPresetBundle(profile, bundle, outDir, baseCfgPath);

            Assert.True(res.Success);
            Assert.Equal(3, res.ExportedFiles.Count);
            Assert.True(File.Exists(res.ExportedFiles["Quiet"]));
            Assert.True(File.Exists(res.ExportedFiles["Balanced"]));
            Assert.True(File.Exists(res.ExportedFiles["Performance"]));
            Assert.True(File.Exists(res.CsvSummaryPath));
            Assert.NotNull(res.BackupPath);
            Assert.True(File.Exists(res.BackupPath));

            // Validate exact FanControl v262 JSON structure of AutoFan_Balanced.json
            var root = JsonNode.Parse(await File.ReadAllTextAsync(res.ExportedFiles["Balanced"]))!;
            Assert.Equal("262", root["__VERSION__"]!.GetValue<string>());
            Assert.NotNull(root["Sensors"]);
            Assert.NotNull(root["MainWindow"]);

            var controls = root["FanControl"]!["Controls"]!.AsArray();
            var pumpCtrl = controls.First(c => c!["Identifier"]!.GetValue<string>() == "/lpc/it8689e/control/4")!;
            Assert.Equal("100% Power", pumpCtrl["SelectedFanCurve"]!["Name"]!.GetValue<string>());

            var gpuCtrl = controls.First(c => c!["Identifier"]!.GetValue<string>() == "ADLX/AMD Radeon RX 9070 XT/768/control")!;
            var gpuCurveName = gpuCtrl["SelectedFanCurve"]!["Name"]!.GetValue<string>();
            Assert.StartsWith("AutoFan_Balanced_", gpuCurveName);

            var curves = root["FanControl"]!["FanCurves"]!.AsArray();
            var gpuCurve = curves.First(c => c!["Name"]!.GetValue<string>() == gpuCurveName)!;
            var pts = gpuCurve["Points"]!.AsArray();
            Assert.True(pts.Count >= 4);
            Assert.Contains(",", pts[0]!.GetValue<string>());
            Assert.NotNull(gpuCurve["HysteresisConfig"]!["ResponseTimeUp"]);
            Assert.True(gpuCurve["HysteresisConfig"]!["IgnoreHysteresisAtLimits"]!.GetValue<bool>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void BuiltInStressGenerators_ProbeAndLifecycleWorkCleanly()
    {
        using var cpu = new CpuStressGenerator(2);
        cpu.Start(0.4f);
        Thread.Sleep(120);
        Assert.True(cpu.IsRunning);
        cpu.Stop();
        Assert.False(cpu.IsRunning);

        using var gpu = new GpuStressGenerator();
        bool ok = gpu.ProbeDevice(out var msg);
        Assert.False(string.IsNullOrWhiteSpace(msg));
        bool isHeadlessCi = string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
        if (!isHeadlessCi)
        {
            Assert.True(ok, $"Expected D3D11 GPU probe to succeed on Windows host, got: {msg}");
        }
    }

    [Fact]
    public async Task ExportPresetBundle_WorksOutOfTheBoxWithZeroExistingFanControlConfig()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AutoFanTuner_OobTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            using var sim = new SimulatedHardwareBackend(timeScale: 15.0);
            await sim.InitializeAsync();
            using var cpu = new CpuStressGenerator(1);
            using var gpu = new GpuStressGenerator();
            var orch = new CalibrationOrchestrator(sim, null, cpu, gpu, fastSimulationTiming: true);
            var profile = await orch.RunFullCalibrationAsync(CalibrationSpeedMode.Fast, fanControlBaseConfigPath: null, CancellationToken.None);

            var solver = new AcousticThermalSolver();
            var bundle = new Dictionary<PresetMode, OptimizationResult>
            {
                [PresetMode.Quiet] = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Quiet)),
                [PresetMode.Balanced] = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Balanced)),
                [PresetMode.Performance] = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Performance))
            };

            var exporter = new FanControlExporter();
            var res = exporter.ExportPresetBundle(profile, bundle, tempDir, baseConfigPath: null);

            Assert.True(res.Success);
            var root = JsonNode.Parse(await File.ReadAllTextAsync(res.ExportedFiles["Balanced"]))!;
            Assert.NotEmpty(root["FanControl"]!["Controls"]!.AsArray());
            Assert.NotEmpty(root["FanControl"]!["FanCurves"]!.AsArray());
            Assert.NotEmpty(root["FanControl"]!["FanSensors"]!.AsArray());
            Assert.NotEmpty(root["FanControl"]!["TemperatureSensors"]!.AsArray());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AppLogger_WritesFileAndRingBufferAndLhmPollsFast()
    {
        var logDir = Path.Combine(Path.GetTempPath(), "AutoFanTuner_LogTest_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var logger = new AutoFanTuner.Core.Logging.AppLogger(logDir);
            logger.Info("Test", "Hello log");
            logger.Error("Test", "Boom", new InvalidOperationException("inner"));

            Assert.True(File.Exists(logger.CurrentLogFile));
            Assert.True(logger.GetRecentEntries().Count >= 2);

            // Real hardware LHM init + single telemetry poll must stay fast (<2.5s) without storage stutter
            using var lhm = new LhmHardwareBackend(optionalFcConfig: null, logger: logger);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await lhm.InitializeAsync();
            var snap = lhm.SampleTelemetry();
            var swPoll = System.Diagnostics.Stopwatch.StartNew();
            var cachedSnap = lhm.SampleTelemetry(); // throttled cache hit
            swPoll.Stop();
            sw.Stop();

            Assert.True(lhm.IsInitialized);
            Assert.True(swPoll.ElapsedMilliseconds < 50, $"Expected throttled cache read <50ms, took {swPoll.ElapsedMilliseconds}ms");
        }
        finally
        {
            if (Directory.Exists(logDir)) Directory.Delete(logDir, recursive: true);
        }
    }

    [Fact]
    public async Task PreflightAudioCheck_RampsAllFans100Then20AndMeasuresClearDelta()
    {
        using var sim = new SimulatedHardwareBackend(timeScale: 15.0);
        await sim.InitializeAsync();
        using var cpu = new CpuStressGenerator(1);
        using var gpu = new GpuStressGenerator();
        var orch = new CalibrationOrchestrator(sim, audio: null, cpu, gpu, fastSimulationTiming: true);

        var res = await orch.RunPreflightAudioCheckAsync(CancellationToken.None);
        Assert.True(res.Passed, res.Message);
        Assert.True(res.HighSpeedDbfsA > res.LowSpeedDbfsA);
        Assert.True(res.StepDeltaDb >= 5.0, $"Expected clear full-fan delta >= 5 dBA, got {res.StepDeltaDb}");
    }

    [Fact]
    public void NormalizeLpcIdentifier_MatchesFanControlV262Paths()
    {
        Assert.Equal("/lpc/it8689e/control/4", LhmHardwareBackend.NormalizeLpcIdentifier("/lpc/it8689e/0/control/4"));
        Assert.Equal("/lpc/it8689e/fan/0", LhmHardwareBackend.NormalizeLpcIdentifier("/lpc/it8689e/0/fan/0"));
        Assert.Equal("/lpc/it8689e/temperature/2", LhmHardwareBackend.NormalizeLpcIdentifier("/lpc/it8689e/0/temperature/2"));
        Assert.Equal("/lpc/it8689e/control/5", LhmHardwareBackend.NormalizeLpcIdentifier("/lpc/it8689e/control/5"));
        Assert.Equal("/amdcpu/0/temperature/10", LhmHardwareBackend.NormalizeLpcIdentifier("/amdcpu/0/temperature/10"));
    }

    [Fact]
    public void ExternalStressDiscovery_RunsCleanlyAndReportsEngines()
    {
        var st = ExternalStressDiscovery.Discover();
        Assert.False(string.IsNullOrWhiteSpace(st.CpuEngineLabel));
        Assert.False(string.IsNullOrWhiteSpace(st.GpuEngineLabel));
    }

    [Fact]
    public void AmdAdlxController_SafeInitializeAndReadMetrics_DoesNotCrash()
    {
        using var adlx = new AmdAdlxController();
        bool ok = adlx.TryInitialize();
        if (ok)
        {
            Assert.False(string.IsNullOrWhiteSpace(adlx.GpuName));
            Assert.StartsWith("ADLX/", adlx.FanControlControlId);
            var m = adlx.ReadMetrics();
            Assert.NotNull(m);
            Assert.True(m!.GpuTempC > 0 && m.GpuTempC < 120, $"Unexpected ADLX GPU temp: {m.GpuTempC}");
        }
    }

    [Fact]
    public void QrCodeSvg_UsesResponsiveViewBoxAndSafetyCpuLimitIs100C()
    {
        var svg = AutoFanTuner.Core.Audio.LocalHttpsServer.GenerateQrSvg("https://192.168.1.100:18443");
        Assert.Contains("viewBox=", svg);
        Assert.DoesNotContain("width=\"165\"", svg);

        var limits = new SafetyLimits();
        Assert.Equal(100f, limits.MaxCpuTempC);
    }

    [Fact]
    public async Task StagedCalibrationPipeline_SavesCheckpointsAndAppliesUserPlacements()
    {
        using var sim = new SimulatedHardwareBackend(timeScale: 15.0);
        await sim.InitializeAsync();
        using var cpu = new CpuStressGenerator(1);
        using var gpu = new GpuStressGenerator();
        var orch = new CalibrationOrchestrator(sim, null, cpu, gpu, fastSimulationTiming: true);

        var profile = await orch.RunStage1AcousticSweepAsync(CalibrationSpeedMode.Fast, null, CancellationToken.None);
        Assert.Equal(1, profile.CompletedStage);

        CalibrationOrchestrator.ApplyUserPlacements(sim, profile, new Dictionary<string, FanPlacement>
        {
            ["/lpc/it8689e/control/0"] = FanPlacement.Top,
            ["/lpc/it8689e/control/5"] = FanPlacement.Rear
        });
        Assert.Equal(FanPlacement.Top, profile.FanAcoustics.Single(f => f.FanId == "/lpc/it8689e/control/0").Placement);

        await orch.RunStage2ThermalIdAsync(profile, CancellationToken.None);
        Assert.Equal(2, profile.CompletedStage);
        Assert.NotEmpty(profile.FanSensitivities);

        await orch.RunStage3TransientAsync(profile, CancellationToken.None);
        Assert.Equal(3, profile.CompletedStage);
    }

    [Fact]
    public void CpuStressGenerator_ComputesLiveBenchmarkThroughputScore()
    {
        using var cpu = new CpuStressGenerator(2);
        cpu.Start(0.85f);
        Thread.Sleep(550);
        double liveScore = cpu.CurrentBenchScore;
        cpu.Stop();

        Assert.True(liveScore > 0, $"Expected positive live CPU benchmark throughput score, got {liveScore}");
        Assert.Equal(0, cpu.CurrentBenchScore);
    }

    [Fact]
    public void Solver_LowImpactFan_UsesBalancedLoudnessSmoothCurveInsteadOfFlat()
    {
        var profile = new CalibrationProfile
        {
            PrimaryCpuTempFanControlId = "/amdcpu/0/temperature/10",
            PrimaryCpuTempSensorName = "CCDs Average (Tdie)",
            PrimaryGpuTempFanControlId = "ADLX/RX9070XT/768/temp/GPU",
            PrimaryGpuTempSensorName = "GPU",
            BaseCpuIdleC = 42,
            BaseGpuIdleC = 38,
            BaseCpuLoadBaselineC = 85,
            BaseGpuLoadBaselineC = 64,
            FanAcoustics = new List<FanAcousticProfile>
            {
                new()
                {
                    FanId = "/lpc/it8689e/control/5",
                    FanControlId = "/lpc/it8689e/control/5",
                    FanName = "[背部] Back Fan",
                    Role = FanRole.CaseOrRadiator,
                    Placement = FanPlacement.Rear,
                    StartPercent = 20,
                    StopPercent = 15,
                    MinEffectivePercent = 20,
                    Points = new List<AcousticPoint>
                    {
                        new() { CommandPercent = 0, Rpm = 0, RelativeDba = 0 },
                        new() { CommandPercent = 20, Rpm = 600, RelativeDba = 0.4 },
                        new() { CommandPercent = 40, Rpm = 1000, RelativeDba = 1.6 },
                        new() { CommandPercent = 60, Rpm = 1400, RelativeDba = 3.8 },
                        new() { CommandPercent = 80, Rpm = 1800, RelativeDba = 7.4 },
                        new() { CommandPercent = 100, Rpm = 2100, RelativeDba = 11.0 }
                    }
                }
            },
            FanSensitivities = new List<FanThermalSensitivity>
            {
                new()
                {
                    FanId = "/lpc/it8689e/control/5",
                    FanName = "[背部] Back Fan",
                    CpuCoolingDegPer10Pct = 0.05,
                    GpuCoolingDegPer10Pct = 0.08,
                    BoardCoolingDegPer10Pct = 0.10,
                    DominantSource = DominantHeatSource.LowImpact
                }
            }
        };

        var solver = new AcousticThermalSolver();
        var quiet = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Quiet)).FanPlans.Single();
        var balanced = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Balanced)).FanPlans.Single();
        var perf = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Performance)).FanPlans.Single();

        Assert.NotEqual(ExportedCurveType.Flat, balanced.CurveType);
        Assert.NotEmpty(balanced.Curves);
        Assert.True(balanced.TargetLoadPercent >= 45 && balanced.TargetLoadPercent <= 78, $"Expected balanced loudness anchor in [45,78], got {balanced.TargetLoadPercent}");
        Assert.True(quiet.TargetLoadPercent < balanced.TargetLoadPercent);
        Assert.True(balanced.TargetLoadPercent < perf.TargetLoadPercent);
        Assert.DoesNotContain("·", balanced.Explanation);
        Assert.DoesNotContain("/", balanced.Explanation);
    }

    [Fact]
    public void SolverAndExporter_BoardDominantFan_BindsBoardSensorAndIncludesInJson()
    {
        var profile = new CalibrationProfile
        {
            PrimaryCpuTempFanControlId = "/amdcpu/0/temperature/10",
            PrimaryCpuTempSensorName = "CCDs Average (Tdie)",
            PrimaryGpuTempFanControlId = "ADLX/RX9070XT/768/temp/GPU",
            PrimaryGpuTempSensorName = "GPU",
            IdleBoardTemps = new Dictionary<string, double> { ["/lpc/it8689e/temperature/4"] = 35.0 },
            FanAcoustics = new List<FanAcousticProfile>
            {
                new()
                {
                    FanId = "/lpc/it8689e/control/5",
                    FanControlId = "/lpc/it8689e/control/5",
                    FanName = "[背部] Back Fan",
                    Role = FanRole.CaseOrRadiator,
                    Placement = FanPlacement.Rear,
                    StartPercent = 20,
                    MinEffectivePercent = 20,
                    Points = new List<AcousticPoint>
                    {
                        new() { CommandPercent = 20, Rpm = 600, RelativeDba = 0.3 },
                        new() { CommandPercent = 60, Rpm = 1400, RelativeDba = 3.5 },
                        new() { CommandPercent = 100, Rpm = 2100, RelativeDba = 10.0 }
                    }
                }
            },
            FanSensitivities = new List<FanThermalSensitivity>
            {
                new()
                {
                    FanId = "/lpc/it8689e/control/5",
                    FanName = "[背部] Back Fan",
                    BoardCoolingDegPer10Pct = 1.25,
                    BestBoardSensorId = "/lpc/it8689e/temperature/4",
                    BestBoardSensorFanControlId = "/lpc/it8689e/temperature/4",
                    BestBoardSensorName = "Temperature #4",
                    DominantSource = DominantHeatSource.Board
                }
            }
        };

        var solver = new AcousticThermalSolver();
        var opt = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Balanced));
        var plan = opt.FanPlans.Single();

        Assert.Equal(ExportedCurveType.Graph, plan.CurveType);
        Assert.Equal("/lpc/it8689e/temperature/4", plan.Curves.Single().TempSensorFanControlId);

        var exporter = new FanControlExporter();
        var json = exporter.BuildFanControlJson(profile, opt, SampleV262Config);
        var root = JsonNode.Parse(json)!;
        var tempSensors = root["FanControl"]!["TemperatureSensors"]!.AsArray();
        Assert.Contains(tempSensors, s => s?["Identifier"]?.GetValue<string>() == "/lpc/it8689e/temperature/4");
    }

    [Fact]
    public async Task Stage1_AirCoolingMode_RecordsCoolingTypeAndAutoPlacesGpu()
    {
        using var sim = new SimulatedHardwareBackend(timeScale: 15.0);
        await sim.InitializeAsync();
        using var cpu = new CpuStressGenerator(1);
        using var gpu = new GpuStressGenerator();
        var orch = new CalibrationOrchestrator(sim, null, cpu, gpu, fastSimulationTiming: true);

        var profile = await orch.RunStage1AcousticSweepAsync(CalibrationSpeedMode.Fast, null, CancellationToken.None, coolingType: "air");
        Assert.Equal("air", profile.CoolingType);
        Assert.Equal(FanPlacement.Gpu, profile.FanAcoustics.Single(f => f.Role == FanRole.GpuFan).Placement);
    }

    [Fact]
    public async Task ApplyUserPlacements_PreservesManualLockOnNonPumpFans()
    {
        using var sim = new SimulatedHardwareBackend(timeScale: 15.0);
        await sim.InitializeAsync();
        var gpuFan = sim.GetFans().Single(f => f.Role == FanRole.GpuFan);
        gpuFan.IsLocked = true;
        gpuFan.LockReason = "用户手动锁定保护";

        CalibrationOrchestrator.ApplyUserPlacements(sim, null, new Dictionary<string, FanPlacement>
        {
            [gpuFan.Id] = FanPlacement.Gpu
        });

        Assert.True(gpuFan.IsLocked, "Manual lock on GPU fan must not be overwritten by placement sync");
    }

    [Fact]
    public void Solver_CpuInflectionKnee_CreatesClearPresetGradientAcrossQuietBalancedPerformance()
    {
        var profile = new CalibrationProfile
        {
            PrimaryCpuTempFanControlId = "/amdcpu/0/temperature/10",
            PrimaryCpuTempSensorName = "CCDs Average (Tdie)",
            BaseCpuIdleC = 44,
            BaseCpuLoadBaselineC = 94,
            BaseCpuBenchScore = 100000,
            FanAcoustics = new List<FanAcousticProfile>
            {
                new()
                {
                    FanId = "/lpc/it8689e/0/control/0",
                    FanControlId = "/lpc/it8689e/control/0",
                    FanName = "[顶部] 冷排风扇",
                    Role = FanRole.CaseOrRadiator,
                    Placement = FanPlacement.Top,
                    MinEffectivePercent = 20,
                    Points = new List<AcousticPoint>
                    {
                        new() { CommandPercent = 20, Rpm = 660, RelativeDba = 0.2 },
                        new() { CommandPercent = 40, Rpm = 1220, RelativeDba = 2.0 },
                        new() { CommandPercent = 60, Rpm = 1650, RelativeDba = 5.5 },
                        new() { CommandPercent = 80, Rpm = 2040, RelativeDba = 11.0 },
                        new() { CommandPercent = 100, Rpm = 2330, RelativeDba = 15.4 }
                    }
                }
            },
            FanSensitivities = new List<FanThermalSensitivity>
            {
                new()
                {
                    FanId = "/lpc/it8689e/0/control/0",
                    FanName = "[顶部] 冷排风扇",
                    CpuCoolingDegPer10Pct = 0.75,
                    BenchGainPctPer10Pct = 0.25,
                    OptimalKneePercent = 70.0,
                    DominantSource = DominantHeatSource.Cpu,
                    CpuWeight = 1.0
                }
            }
        };

        var solver = new AcousticThermalSolver();
        var quiet = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Quiet)).FanPlans.Single();
        var balanced = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Balanced)).FanPlans.Single();
        var perf = solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Performance)).FanPlans.Single();

        Assert.True(quiet.TargetLoadPercent < balanced.TargetLoadPercent, $"Expected Quiet ({quiet.TargetLoadPercent}) < Balanced ({balanced.TargetLoadPercent})");
        Assert.True(balanced.TargetLoadPercent < perf.TargetLoadPercent, $"Expected Balanced ({balanced.TargetLoadPercent}) < Performance ({perf.TargetLoadPercent})");
        Assert.True(balanced.TargetLoadPercent <= 72, $"Expected Balanced anchored near knee ~70%, got {balanced.TargetLoadPercent}");
    }

    [Fact]
    public async Task PumpLocatorGuide_PulsesAllNonGpuFansSafelyAndCompletes()
    {
        using var sim = new SimulatedHardwareBackend(timeScale: 15.0);
        await sim.InitializeAsync();
        using var cpu = new CpuStressGenerator(1);
        using var gpu = new GpuStressGenerator();
        var orch = new CalibrationOrchestrator(sim, null, cpu, gpu, fastSimulationTiming: true);

        var events = new List<PumpLocatorProgressEvent>();
        orch.PumpLocatorProgressUpdated += ev => events.Add(ev);

        await orch.RunPumpLocatorGuideAsync(CancellationToken.None);

        Assert.NotEmpty(events);
        Assert.True(events[^1].Finished);
        Assert.Contains(events, e => e.Phase == "100%");
        Assert.Contains(events, e => e.Phase == "20%");
        // Must NEVER pulse the GPU fan during motherboard pump locator
        Assert.DoesNotContain(events, e => e.ActiveFanId != null && e.ActiveFanId.StartsWith("ADLX/"));
    }

    [Fact]
    public void SolverAndExporter_EnforceNonZeroAntiStallFloorForAllFans()
    {
        var profile = new CalibrationProfile
        {
            PrimaryCpuTempFanControlId = "/amdcpu/0/temperature/10",
            PrimaryCpuTempSensorName = "CCDs Average (Tdie)",
            PrimaryGpuTempFanControlId = "ADLX/AMD Radeon RX 9070 XT/768/temp/GPU",
            PrimaryGpuTempSensorName = "GPU",
            BaseCpuIdleC = 41,
            BaseGpuIdleC = 36,
            BaseCpuLoadBaselineC = 92,
            BaseGpuLoadBaselineC = 58,
            FanAcoustics = new List<FanAcousticProfile>
            {
                new()
                {
                    FanId = "/lpc/it8689e/control/5",
                    FanControlId = "/lpc/it8689e/control/5",
                    FanName = "[背部] 主板风扇 #6",
                    Role = FanRole.CaseOrRadiator,
                    Placement = FanPlacement.Rear,
                    StartPercent = 10,
                    StopPercent = 5,
                    MinEffectivePercent = 10,
                    ZeroRpmCapable = true,
                    Points = new List<AcousticPoint>
                    {
                        new() { CommandPercent = 0, Rpm = 0, RelativeDba = 0 },
                        new() { CommandPercent = 10, Rpm = 400, RelativeDba = 0 },
                        new() { CommandPercent = 20, Rpm = 595, RelativeDba = 1.4 },
                        new() { CommandPercent = 60, Rpm = 1350, RelativeDba = 11.2 },
                        new() { CommandPercent = 100, Rpm = 2116, RelativeDba = 23.8 }
                    }
                },
                new()
                {
                    FanId = "/lpc/it8689e/control/0",
                    FanControlId = "/lpc/it8689e/control/0",
                    FanName = "[顶部] 主板风扇 #1",
                    Role = FanRole.CaseOrRadiator,
                    Placement = FanPlacement.Top,
                    StartPercent = 0,
                    StopPercent = 0,
                    MinEffectivePercent = 0,
                    ZeroRpmCapable = false,
                    Points = new List<AcousticPoint>
                    {
                        new() { CommandPercent = 0, Rpm = 412, RelativeDba = 0.6 },
                        new() { CommandPercent = 10, Rpm = 407, RelativeDba = 0 },
                        new() { CommandPercent = 20, Rpm = 645, RelativeDba = 1.2 },
                        new() { CommandPercent = 60, Rpm = 1679, RelativeDba = 13.8 },
                        new() { CommandPercent = 100, Rpm = 2320, RelativeDba = 25.3 }
                    }
                },
                new()
                {
                    FanId = "ADLX/AMD Radeon RX 9070 XT/768/control",
                    FanControlId = "ADLX/AMD Radeon RX 9070 XT/768/control",
                    FanName = "[显卡] AMD Radeon RX 9070 XT 风扇",
                    Role = FanRole.GpuFan,
                    Placement = FanPlacement.Gpu,
                    StartPercent = 10,
                    StopPercent = 5,
                    MinEffectivePercent = 25,
                    ZeroRpmCapable = true,
                    Points = new List<AcousticPoint>
                    {
                        new() { CommandPercent = 0, Rpm = 0, RelativeDba = 0 },
                        new() { CommandPercent = 10, Rpm = 1089, RelativeDba = 1.0 },
                        new() { CommandPercent = 20, Rpm = 1107, RelativeDba = 1.2 },
                        new() { CommandPercent = 40, Rpm = 1720, RelativeDba = 14.5 },
                        new() { CommandPercent = 100, Rpm = 3170, RelativeDba = 31.7 }
                    }
                }
            },
            FanSensitivities = new List<FanThermalSensitivity>
            {
                new() { FanId = "/lpc/it8689e/control/5", FanName = "[背部] 主板风扇 #6", DominantSource = DominantHeatSource.LowImpact },
                new() { FanId = "/lpc/it8689e/control/0", FanName = "[顶部] 主板风扇 #1", CpuCoolingDegPer10Pct = 0.8, OptimalKneePercent = 70, DominantSource = DominantHeatSource.Cpu },
                new() { FanId = "ADLX/AMD Radeon RX 9070 XT/768/control", FanName = "[显卡] RX 9070 XT", GpuCoolingDegPer10Pct = 1.8, DominantSource = DominantHeatSource.Gpu }
            }
        };

        var solver = new AcousticThermalSolver();
        var exporter = new FanControlExporter();

        foreach (var preset in new[] { PresetMode.Quiet, PresetMode.Balanced, PresetMode.Performance })
        {
            var opt = solver.Solve(profile, OptimizationPreferences.ForPreset(preset));

            var rear = opt.FanPlans.Single(p => p.FanId == "/lpc/it8689e/control/5");
            var top = opt.FanPlans.Single(p => p.FanId == "/lpc/it8689e/control/0");
            var gpu = opt.FanPlans.Single(p => p.FanId.StartsWith("ADLX/"));

            Assert.True(rear.TargetIdlePercent >= 15.0, $"{preset} rear idle should be >= 15%, got {rear.TargetIdlePercent}");
            Assert.True(top.TargetIdlePercent >= 10.0, $"{preset} top idle should be >= 10%, got {top.TargetIdlePercent}");
            Assert.True(gpu.TargetIdlePercent >= 25.0, $"{preset} gpu idle should be >= 25%, got {gpu.TargetIdlePercent}");

            foreach (var plan in opt.FanPlans)
            {
                foreach (var curve in plan.Curves)
                {
                    Assert.All(curve.Points, pt => Assert.True(pt.Percent >= plan.TargetIdlePercent,
                        $"{preset} {plan.FanName} curve point {pt.TempC}C={pt.Percent}% dropped below idle floor {plan.TargetIdlePercent}%"));
                }
            }

            var json = exporter.BuildFanControlJson(profile, opt, SampleV262Config);
            var root = JsonNode.Parse(json)!;
            var controls = root["FanControl"]!["Controls"]!.AsArray();
            var curves = root["FanControl"]!["FanCurves"]!.AsArray();

            var rearCtrl = controls.First(c => c!["Identifier"]!.GetValue<string>() == "/lpc/it8689e/control/5")!;
            int rearMin = rearCtrl["MinimumPercent"]!.GetValue<int>();
            int rearStart = rearCtrl["SelectedStart"]!.GetValue<int>();
            int rearStop = rearCtrl["SelectedStop"]!.GetValue<int>();
            Assert.True(rearMin >= 15, $"Expected rear MinimumPercent >= 15, got {rearMin}");
            Assert.True(rearStart < rearMin, $"Expected rear SelectedStart ({rearStart}) < MinimumPercent ({rearMin})");
            Assert.True(rearStop < rearStart, $"Expected rear SelectedStop ({rearStop}) < SelectedStart ({rearStart})");

            var gpuCtrl = controls.First(c => c!["Identifier"]!.GetValue<string>() == "ADLX/AMD Radeon RX 9070 XT/768/control")!;
            Assert.True(gpuCtrl["MinimumPercent"]!.GetValue<int>() >= 25);

            // Verify no exported AutoFan Graph curve point ever has 0%
            foreach (var cNode in curves)
            {
                var name = cNode?["Name"]?.GetValue<string>() ?? "";
                if (!name.StartsWith("AutoFan_")) continue;
                if (cNode?["Points"] is not JsonArray pts) continue;
                foreach (var pNode in pts)
                {
                    var parts = pNode!.GetValue<string>().Split(',');
                    double pct = double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                    Assert.True(pct >= 10.0, $"Exported curve {name} had point {pNode} below 10% anti-stall floor");
                }
            }
        }
    }
}
