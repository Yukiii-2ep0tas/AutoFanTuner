using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using AutoFanTuner.Core.Models;
using AutoFanTuner.Core.Optimization;

namespace AutoFanTuner.Core.FanControl;

/// <summary>
/// Exports optimized fan curves into exact FanControl v262 JSON format
/// (preserving all original sensors, UI preferences, hidden controls, and locked pump settings).
/// </summary>
public sealed class FanControlExporter
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public string BuildFanControlJson(
        CalibrationProfile profile,
        OptimizationResult optimization,
        string? baseConfigJsonText = null)
    {
        JsonNode root = !string.IsNullOrWhiteSpace(baseConfigJsonText)
            ? JsonNode.Parse(baseConfigJsonText) ?? CreateMinimalRoot()
            : CreateMinimalRoot();

        var fcNode = root["FanControl"] as JsonObject;
        if (fcNode == null)
        {
            fcNode = new JsonObject();
            root["FanControl"] = fcNode;
        }

        var controlsArray = fcNode["Controls"] as JsonArray ?? new JsonArray();
        fcNode["Controls"] = controlsArray;

        var curvesArray = fcNode["FanCurves"] as JsonArray ?? new JsonArray();
        fcNode["FanCurves"] = curvesArray;

        // Remove previously exported AutoFan_* curves to keep the JSON clean on repeated runs
        for (int i = curvesArray.Count - 1; i >= 0; i--)
        {
            var name = curvesArray[i]?["Name"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(name) && name.StartsWith("AutoFan_", StringComparison.OrdinalIgnoreCase))
            {
                curvesArray.RemoveAt(i);
            }
        }

        var acousticById = profile.FanAcoustics
            .GroupBy(f => f.FanId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var acousticByFcId = profile.FanAcoustics
            .Where(f => !string.IsNullOrWhiteSpace(f.FanControlId))
            .GroupBy(f => f.FanControlId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Add newly generated curves (with belt-and-suspenders anti-stall non-zero floor)
        foreach (var plan in optimization.FanPlans)
        {
            if (plan.IsLockedPump)
            {
                // Preserve existing pump curve when a base config exists; in out-of-box mode create & bind a 100% flat curve!
                bool hasCurveInBase = curvesArray.Any(c =>
                    string.Equals(c?["Name"]?.GetValue<string>(), plan.PrimaryCurveName, StringComparison.OrdinalIgnoreCase));
                if (!hasCurveInBase)
                {
                    curvesArray.Add(BuildFlatCurveNode(plan.PrimaryCurveName, plan.FlatPercent));
                }
                EnsureControlUpdated(controlsArray, plan, updateCurveBinding: !hasCurveInBase, minPercentFloor: 0);
                continue;
            }

            FanAcousticProfile? fanAc = null;
            if (!acousticById.TryGetValue(plan.FanId, out fanAc) && !string.IsNullOrWhiteSpace(plan.FanControlId))
                acousticByFcId.TryGetValue(plan.FanControlId, out fanAc);

            double minFloor = ResolveAntiStallFloor(plan, fanAc);

            if (plan.CurveType == ExportedCurveType.Flat)
            {
                curvesArray.Add(BuildFlatCurveNode(plan.PrimaryCurveName, Math.Max(plan.FlatPercent, minFloor)));
            }
            else if (plan.CurveType == ExportedCurveType.Graph && plan.Curves.Count > 0)
            {
                curvesArray.Add(BuildGraphCurveNode(plan.Curves[0], minFloor));
            }
            else if (plan.CurveType == ExportedCurveType.Mix && plan.Curves.Count >= 2)
            {
                var mixRefs = new JsonArray();
                foreach (var sub in plan.Curves)
                {
                    curvesArray.Add(BuildGraphCurveNode(sub, minFloor));
                    mixRefs.Add(new JsonObject { ["Name"] = sub.CurveName });
                }

                curvesArray.Add(new JsonObject
                {
                    ["Name"] = plan.PrimaryCurveName,
                    ["IsHidden"] = false,
                    ["CommandMode"] = 0,
                    ["SelectedFanCurves"] = mixRefs,
                    ["SelectedMixFunction"] = plan.MixFunction
                });
            }

            EnsureControlUpdated(controlsArray, plan, updateCurveBinding: true, minPercentFloor: minFloor);
        }

        // Ensure temperature sensors & fan sensors exist (including any motherboard sensors bound by v4.0 Board curves)
        var tempSensors = fcNode["TemperatureSensors"] as JsonArray ?? new JsonArray();
        fcNode["TemperatureSensors"] = tempSensors;
        EnsureTempSensorsPopulated(tempSensors, profile, optimization);

        if (fcNode["FanSensors"] is not JsonArray fArr || fArr.Count == 0)
        {
            var fanSensors = new JsonArray();
            foreach (var plan in optimization.FanPlans)
            {
                var rpmId = DeriveFanSensorId(plan.FanControlId);
                fanSensors.Add(new JsonObject
                {
                    ["Identifier"] = rpmId,
                    ["IsHidden"] = false,
                    ["NickName"] = plan.FanName
                });
            }
            fcNode["FanSensors"] = fanSensors;
        }

        return root.ToJsonString(PrettyJson);
    }

    public ExportBundleResult ExportPresetBundle(
        CalibrationProfile profile,
        IReadOnlyDictionary<PresetMode, OptimizationResult> presets,
        string outputDirectory,
        string? baseConfigPath = null,
        string? backupDirectory = null)
    {
        Directory.CreateDirectory(outputDirectory);
        var result = new ExportBundleResult
        {
            OutputDirectory = outputDirectory
        };

        string? baseJson = null;
        if (!string.IsNullOrWhiteSpace(baseConfigPath) && File.Exists(baseConfigPath))
        {
            result.BackupPath = FanControlDiscovery.BackupConfig(baseConfigPath, backupDirectory);
            baseJson = File.ReadAllText(baseConfigPath);
        }

        foreach (var (preset, opt) in presets)
        {
            var fileName = preset switch
            {
                PresetMode.Quiet => "AutoFan_Quiet.json",
                PresetMode.Balanced => "AutoFan_Balanced.json",
                PresetMode.Performance => "AutoFan_Performance.json",
                _ => "AutoFan_Custom.json"
            };

            var fullPath = Path.Combine(outputDirectory, fileName);
            var json = BuildFanControlJson(profile, opt, baseJson);
            File.WriteAllText(fullPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            result.ExportedFiles[preset.ToString()] = fullPath;
        }

        // Export universal human-readable CSV summary (for BIOS / third-party reference)
        var csvPath = Path.Combine(outputDirectory, "AutoFan_Curves_Summary.csv");
        File.WriteAllText(csvPath, BuildCsvSummary(presets), Encoding.UTF8);
        result.CsvSummaryPath = csvPath;

        result.Success = true;
        result.Message = $"已成功导出 {result.ExportedFiles.Count} 套 FanControl 预设配置与通用参数表。";
        return result;
    }

    /// <summary>
    /// Writes a temporary FanControl JSON that sets exact manual percentages for Co-Drive calibration mode.
    /// </summary>
    public string BuildCoDriveManualStepJson(
        string baseConfigJsonText,
        IReadOnlyDictionary<string, float> manualCommands,
        IReadOnlySet<string> lockedFanControlIds)
    {
        var root = JsonNode.Parse(baseConfigJsonText) ?? CreateMinimalRoot();
        var controls = root["FanControl"]?["Controls"] as JsonArray;
        if (controls != null)
        {
            foreach (var node in controls)
            {
                if (node is not JsonObject ctrl) continue;
                var id = ctrl["Identifier"]?.GetValue<string>() ?? string.Empty;
                if (lockedFanControlIds.Contains(id))
                    continue;

                if (manualCommands.TryGetValue(id, out var pct))
                {
                    ctrl["Enable"] = true;
                    ctrl["ManualControl"] = true;
                    ctrl["ManualControlValue"] = Math.Round(Math.Clamp(pct, 0f, 100f), 1);
                    ctrl["ForceApply"] = true;
                }
            }
        }

        return root.ToJsonString(PrettyJson);
    }

    public string BuildCsvSummary(IReadOnlyDictionary<PresetMode, OptimizationResult> presets)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Preset,FanName,FanControlId,CurveType,CurveName,TempSensor,Points(TempC:Pct),RespUpSec,RespDownSec,HystUpC,HystDownC,AvoidBands,Notes");

        foreach (var (preset, opt) in presets)
        {
            foreach (var plan in opt.FanPlans)
            {
                var avoidStr = plan.AvoidBands.Count == 0
                    ? "None"
                    : string.Join(" | ", plan.AvoidBands.Select(b => $"{b.StartPercent:F0}%-{b.EndPercent:F0}%({b.PeakHz:F0}Hz)"));

                if (plan.Curves.Count == 0)
                {
                    sb.AppendLine(CsvRow(
                        preset.ToString(),
                        plan.FanName,
                        plan.FanControlId,
                        plan.CurveType.ToString(),
                        plan.PrimaryCurveName,
                        "-",
                        plan.IsLockedPump ? "Locked(Pump)" : $"Flat:{plan.FlatPercent:F0}%",
                        "-", "-", "-", "-",
                        avoidStr,
                        plan.Explanation));
                }
                else
                {
                    foreach (var c in plan.Curves)
                    {
                        var pts = string.Join(" ; ", c.Points.Select(p => $"{p.TempC:F1}C:{p.Percent:F0}%"));
                        sb.AppendLine(CsvRow(
                            preset.ToString(),
                            plan.FanName,
                            plan.FanControlId,
                            plan.CurveType.ToString(),
                            c.CurveName,
                            c.TempSensorName,
                            pts,
                            c.ResponseTimeUpSec.ToString(CultureInfo.InvariantCulture),
                            c.ResponseTimeDownSec.ToString(CultureInfo.InvariantCulture),
                            c.HysteresisUpC.ToString("F1", CultureInfo.InvariantCulture),
                            c.HysteresisDownC.ToString("F1", CultureInfo.InvariantCulture),
                            avoidStr,
                            plan.Explanation));
                    }
                }
            }
        }

        return sb.ToString();
    }

    private static string CsvRow(params string[] cols) =>
        string.Join(",", cols.Select(c => $"\"{(c ?? string.Empty).Replace("\"", "\"\"")}\""));

    private static JsonObject BuildFlatCurveNode(string name, double percent) => new()
    {
        ["Name"] = name,
        ["IsHidden"] = false,
        ["CommandMode"] = 0,
        ["Percent"] = Math.Round(Math.Clamp(percent, 0, 100), 1)
    };

    private static double ResolveAntiStallFloor(FanOptimizationPlan plan, FanAcousticProfile? fanAc)
    {
        double hardMin = plan.Role == FanRole.GpuFan ? 25.0 : 10.0;
        double floor = fanAc != null
            ? AcousticThermalSolver.ComputeNonZeroFloorPercent(fanAc)
            : Math.Max(hardMin, plan.StartPercent > 0 ? plan.StartPercent + 5.0 : hardMin);

        if (plan.TargetIdlePercent > 0)
            floor = Math.Max(floor, plan.TargetIdlePercent);

        return Math.Round(Math.Clamp(floor, hardMin, 45.0), 1);
    }

    private static JsonObject BuildGraphCurveNode(FittedCurveSpec curve, double minPercentFloor)
    {
        var pointsArray = new JsonArray();
        double prevPct = minPercentFloor;
        foreach (var pt in curve.Points.OrderBy(p => p.TempC))
        {
            double pct = Math.Clamp(Math.Max(pt.Percent, prevPct), minPercentFloor, 100.0);
            prevPct = pct;
            var str = string.Format(
                CultureInfo.InvariantCulture,
                "{0:0.##},{1:0.##}",
                pt.TempC,
                Math.Round(pct, 1));
            pointsArray.Add(str);
        }

        return new JsonObject
        {
            ["Name"] = curve.CurveName,
            ["IsHidden"] = false,
            ["CommandMode"] = 0,
            ["SelectedTempSource"] = string.IsNullOrWhiteSpace(curve.TempSensorFanControlId)
                ? null
                : new JsonObject { ["Identifier"] = curve.TempSensorFanControlId },
            ["Points"] = pointsArray,
            ["MaximumTemperature"] = curve.MaxTempC,
            ["MinimumTemperature"] = curve.MinTempC,
            ["MaximumCommand"] = 100,
            ["HysteresisConfig"] = new JsonObject
            {
                ["ResponseTimeUp"] = Math.Clamp(curve.ResponseTimeUpSec, 0, 30),
                ["ResponseTimeDown"] = Math.Clamp(curve.ResponseTimeDownSec, 0, 30),
                ["HysteresisValueUp"] = Math.Round(Math.Clamp(curve.HysteresisUpC, 0, 15), 1),
                ["HysteresisValueDown"] = Math.Round(Math.Clamp(curve.HysteresisDownC, 0, 15), 1),
                ["IgnoreHysteresisAtLimits"] = curve.IgnoreHysteresisAtLimits
            }
        };
    }

    private static void EnsureControlUpdated(
        JsonArray controlsArray,
        FanOptimizationPlan plan,
        bool updateCurveBinding,
        double minPercentFloor)
    {
        JsonObject? existing = null;
        foreach (var item in controlsArray)
        {
            if (item is JsonObject obj &&
                string.Equals(obj["Identifier"]?.GetValue<string>(), plan.FanControlId, StringComparison.OrdinalIgnoreCase))
            {
                existing = obj;
                break;
            }
        }

        int minFloorInt = plan.IsLockedPump ? 0 : (int)Math.Clamp(Math.Ceiling(minPercentFloor), 10, 45);

        if (existing == null)
        {
            existing = new JsonObject
            {
                ["NickName"] = plan.FanName,
                ["Identifier"] = plan.FanControlId,
                ["IsHidden"] = false,
                ["Enable"] = true,
                ["SelectedFanCurve"] = null,
                ["SelectedOffset"] = 0,
                ["PairedFanSensor"] = new JsonObject { ["Identifier"] = DeriveFanSensorId(plan.FanControlId) },
                ["SelectedStart"] = Math.Round(plan.StartPercent),
                ["SelectedStop"] = Math.Round(plan.StopPercent),
                ["MinimumPercent"] = minFloorInt,
                ["SelectedCommandStepUp"] = 8,
                ["SelectedCommandStepDown"] = 8,
                ["ManualControlValue"] = 50,
                ["ManualControl"] = false,
                ["ForceApply"] = plan.ForceApply,
                ["Calibration"] = new JsonArray()
            };
            controlsArray.Add(existing);
        }

        if (!updateCurveBinding) return;

        existing["Enable"] = true;
        existing["IsHidden"] = false;
        existing["ManualControl"] = false;
        existing["SelectedFanCurve"] = new JsonObject { ["Name"] = plan.PrimaryCurveName };

        if (!plan.IsLockedPump)
        {
            // Anti-stall hardware floor: enforce MinimumPercent in FanControl and keep Start/Stop strictly below it
            existing["MinimumPercent"] = minFloorInt;
            int safeStart = plan.StartPercent > 0
                ? Math.Min((int)Math.Round(plan.StartPercent), Math.Max(0, minFloorInt - 1))
                : 0;
            int safeStop = plan.StopPercent > 0
                ? Math.Min((int)Math.Round(plan.StopPercent), Math.Max(0, safeStart > 0 ? safeStart - 1 : minFloorInt - 2))
                : 0;
            existing["SelectedStart"] = safeStart;
            existing["SelectedStop"] = safeStop;
        }
        else
        {
            if (plan.StartPercent > 0)
                existing["SelectedStart"] = (int)Math.Round(plan.StartPercent);
            if (plan.StopPercent > 0)
                existing["SelectedStop"] = (int)Math.Round(plan.StopPercent);
        }

        if (plan.CalibrationPairs.Count > 0)
        {
            var calArr = new JsonArray();
            foreach (var pair in plan.CalibrationPairs.OrderBy(p => p[0]))
            {
                calArr.Add(new JsonArray((int)Math.Round(pair[0]), (int)Math.Round(pair[1])));
            }
            existing["Calibration"] = calArr;
        }
    }

    private static string DeriveFanSensorId(string controlId)
    {
        if (string.IsNullOrWhiteSpace(controlId)) return controlId;
        if (controlId.EndsWith("/control", StringComparison.OrdinalIgnoreCase))
            return controlId[..^"/control".Length] + "/fan";
        return controlId.Replace("/control/", "/fan/", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonNode CreateMinimalRoot() => new JsonObject
    {
        ["__VERSION__"] = "262",
        ["FanControl"] = new JsonObject
        {
            ["Controls"] = new JsonArray(),
            ["CustomSensors"] = new JsonArray(),
            ["FanCurves"] = new JsonArray(),
            ["FanSensors"] = new JsonArray(),
            ["TemperatureSensors"] = new JsonArray()
        },
        ["Sensors"] = new JsonObject
        {
            ["AdlxWrapperSettings"] = new JsonObject { ["Enabled"] = true },
            ["DisabledPlugins"] = new JsonArray(),
            ["DisableStorageSensors"] = true,
            ["LibreHardwareMonitorSettings"] = new JsonObject
            {
                ["Controller"] = false,
                ["CPU"] = true,
                ["EmbeddedEC"] = true,
                ["GPU"] = true,
                ["Memory"] = false,
                ["Motherboard"] = true,
                ["PowerMonitor"] = false,
                ["PSU"] = false,
                ["Storage"] = false,
                ["StorageUpdateInterval"] = "00:01:00",
                ["ZeroRPMOverride"] = false
            },
            ["NvAPIWrapperSettings"] = new JsonObject
            {
                ["Enabled"] = true,
                ["ZeroRPMOverride"] = false
            }
        },
        ["MainWindow"] = new JsonObject
        {
            ["Fahrenheit"] = false,
            ["HideCalibration"] = false,
            ["HideFanSpeedCards"] = false,
            ["HorizontalUIOrientation"] = false,
            ["SyncThemeWithWindows"] = true,
            ["SyncTrayIconColorWithWindows"] = true
        }
    };

    private static void EnsureTempSensorsPopulated(
        JsonArray arr,
        CalibrationProfile profile,
        OptimizationResult optimization)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in arr)
        {
            var id = node?["Identifier"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(id)) existing.Add(id);
        }

        void AddIfMissing(string? id, string? nickName)
        {
            if (string.IsNullOrWhiteSpace(id) || existing.Contains(id)) return;
            existing.Add(id);
            arr.Add(new JsonObject
            {
                ["Identifier"] = id,
                ["IsHidden"] = false,
                ["NickName"] = string.IsNullOrWhiteSpace(nickName) ? id : nickName
            });
        }

        AddIfMissing(profile.PrimaryCpuTempFanControlId, profile.PrimaryCpuTempSensorName);
        AddIfMissing(profile.PrimaryGpuTempFanControlId, profile.PrimaryGpuTempSensorName);

        foreach (var plan in optimization.FanPlans)
        {
            foreach (var curve in plan.Curves)
            {
                AddIfMissing(curve.TempSensorFanControlId, curve.TempSensorName);
            }
        }
    }
}
