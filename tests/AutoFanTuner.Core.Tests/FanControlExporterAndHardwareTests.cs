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
        Assert.True(ok, $"Expected D3D11 GPU probe to succeed on Windows host, got: {msg}");
    }
}
