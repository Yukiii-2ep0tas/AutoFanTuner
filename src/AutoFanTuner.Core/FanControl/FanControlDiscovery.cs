using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using AutoFanTuner.Core.Models;

namespace AutoFanTuner.Core.FanControl;

public sealed class FanControlInstallation
{
    public bool Found { get; set; }
    public string? ExePath { get; set; }
    public string? InstallDir { get; set; }
    public string? ConfigDir { get; set; }
    public string? ActiveConfigPath { get; set; }
    public string? Version { get; set; }
    public bool IsRunning { get; set; }
}

public sealed class ParsedFanControlBaseConfig
{
    public string SourcePath { get; set; } = string.Empty;
    public string Version { get; set; } = "262";
    public JsonNode RootNode { get; set; } = new JsonObject();
    public List<FanControlChannel> Controls { get; set; } = new();
    public List<TempSensorInfo> TempSensors { get; set; } = new();
    public Dictionary<string, double> FlatCurvePercents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public static class FanControlDiscovery
{
    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static (bool Installed, string? Version) DetectPawnIo()
    {
        string[] registryPaths =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var path in registryPaths)
            {
                try
                {
                    using var key = root.OpenSubKey(path);
                    if (key == null) continue;
                    foreach (var subName in key.GetSubKeyNames())
                    {
                        using var sub = key.OpenSubKey(subName);
                        var name = sub?.GetValue("DisplayName")?.ToString();
                        if (!string.IsNullOrEmpty(name) && name.Contains("PawnIO", StringComparison.OrdinalIgnoreCase))
                        {
                            return (true, sub?.GetValue("DisplayVersion")?.ToString());
                        }
                    }
                }
                catch { }
            }
        }

        if (Directory.Exists(@"C:\Program Files\PawnIO") || File.Exists(@"C:\Windows\System32\drivers\PawnIO.sys"))
        {
            return (true, "detected");
        }

        return (false, null);
    }

    public static FanControlInstallation Discover(string? customInstallDir = null)
    {
        var result = new FanControlInstallation
        {
            IsRunning = Process.GetProcessesByName("FanControl").Length > 0
        };

        var candidateDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(customInstallDir))
        {
            candidateDirs.Add(customInstallDir);
        }

        // Check uninstall registry first
        string[] registryPaths =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var path in registryPaths)
            {
                try
                {
                    using var key = root.OpenSubKey(path);
                    if (key == null) continue;
                    foreach (var subName in key.GetSubKeyNames())
                    {
                        using var sub = key.OpenSubKey(subName);
                        var name = sub?.GetValue("DisplayName")?.ToString();
                        if (!string.IsNullOrEmpty(name) && name.Equals("FanControl", StringComparison.OrdinalIgnoreCase))
                        {
                            var loc = sub?.GetValue("InstallLocation")?.ToString();
                            if (!string.IsNullOrWhiteSpace(loc)) candidateDirs.Add(loc);
                            result.Version ??= sub?.GetValue("DisplayVersion")?.ToString();
                        }
                    }
                }
                catch { }
            }
        }

        candidateDirs.AddRange(new[]
        {
            @"C:\Program Files (x86)\FanControl",
            @"C:\Program Files\FanControl",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanControl"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FanControl")
        });

        foreach (var dir in candidateDirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var exe = Path.Combine(dir, "FanControl.exe");
            if (File.Exists(exe))
            {
                result.Found = true;
                result.InstallDir = dir.TrimEnd('\\');
                result.ExePath = exe;
                var cfgDir = Path.Combine(dir, "Configurations");
                if (Directory.Exists(cfgDir))
                {
                    result.ConfigDir = cfgDir;
                    var userCfg = Path.Combine(cfgDir, "userConfig.json");
                    if (File.Exists(userCfg))
                    {
                        result.ActiveConfigPath = userCfg;
                    }
                    else
                    {
                        result.ActiveConfigPath = Directory.GetFiles(cfgDir, "*.json").FirstOrDefault();
                    }
                }
                break;
            }
        }

        return result;
    }

    public static ParsedFanControlBaseConfig? ParseConfig(string configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath))
            return null;

        var jsonText = File.ReadAllText(configPath);
        var root = JsonNode.Parse(jsonText);
        if (root == null) return null;

        var parsed = new ParsedFanControlBaseConfig
        {
            SourcePath = configPath,
            Version = root["__VERSION__"]?.GetValue<string>() ?? "262",
            RootNode = root
        };

        var fcNode = root["FanControl"];
        if (fcNode == null) return parsed;

        // Parse flat curves first so we know if a channel is pinned at 100% (often water pump)
        if (fcNode["FanCurves"] is JsonArray curvesArr)
        {
            foreach (var c in curvesArr)
            {
                if (c is not JsonObject curveObj) continue;
                var name = curveObj["Name"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(name) && curveObj["Percent"] != null && curveObj["Points"] == null)
                {
                    parsed.FlatCurvePercents[name] = curveObj["Percent"]!.GetValue<double>();
                }
            }
        }

        if (fcNode["Controls"] is JsonArray controlsArr)
        {
            foreach (var node in controlsArr)
            {
                if (node is not JsonObject obj) continue;
                var id = obj["Identifier"]?.GetValue<string>() ?? string.Empty;
                var nick = obj["NickName"]?.GetValue<string>() ?? id;
                var isHidden = obj["IsHidden"]?.GetValue<bool>() ?? false;
                var enabled = obj["Enable"]?.GetValue<bool>() ?? false;
                var pairedRpm = obj["PairedFanSensor"]?["Identifier"]?.GetValue<string>();
                var curveName = obj["SelectedFanCurve"]?["Name"]?.GetValue<string>();
                var forceApply = obj["ForceApply"]?.GetValue<bool>() ?? false;

                var role = FanRole.CaseOrRadiator;
                if (id.StartsWith("ADLX/", StringComparison.OrdinalIgnoreCase) ||
                    id.StartsWith("NVAPI/", StringComparison.OrdinalIgnoreCase) ||
                    id.Contains("/gpu", StringComparison.OrdinalIgnoreCase) ||
                    nick.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
                    nick.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                    nick.Contains("GPU", StringComparison.OrdinalIgnoreCase))
                {
                    role = FanRole.GpuFan;
                }

                var channel = new FanControlChannel
                {
                    Id = id,
                    FanControlId = id,
                    PairedRpmSensorId = pairedRpm,
                    FanControlPairedRpmId = pairedRpm,
                    Name = nick,
                    HardwareName = id.StartsWith("ADLX/", StringComparison.OrdinalIgnoreCase) ? "AMD ADLX GPU" :
                                   id.StartsWith("NVAPI/", StringComparison.OrdinalIgnoreCase) ? "NVIDIA NVAPI GPU" : "Motherboard / Controller",
                    Role = role,
                    IsHidden = isHidden,
                    IsAvailable = !isHidden && (enabled || !string.IsNullOrEmpty(pairedRpm)),
                    ForceApply = forceApply,
                    RequiresCoDrive = id.StartsWith("ADLX/", StringComparison.OrdinalIgnoreCase) ||
                                      id.StartsWith("NVAPI/", StringComparison.OrdinalIgnoreCase),
                    ExistingCurveName = curveName
                };

                if (obj["Calibration"] is JsonArray calArr)
                {
                    foreach (var pair in calArr)
                    {
                        if (pair is JsonArray arr && arr.Count >= 2)
                        {
                            channel.ExistingCalibration.Add(new[]
                            {
                                arr[0]?.GetValue<double>() ?? 0,
                                arr[1]?.GetValue<double>() ?? 0
                            });
                        }
                    }
                }

                parsed.Controls.Add(channel);
            }
        }

        if (fcNode["TemperatureSensors"] is JsonArray tempArr)
        {
            foreach (var node in tempArr)
            {
                if (node is not JsonObject obj) continue;
                var id = obj["Identifier"]?.GetValue<string>() ?? string.Empty;
                var nick = obj["NickName"]?.GetValue<string>() ?? id;
                parsed.TempSensors.Add(new TempSensorInfo
                {
                    Id = id,
                    FanControlId = id,
                    Name = nick,
                    Category = ClassifyTempSensor(id, nick)
                });
            }
        }

        return parsed;
    }

    public static TempSensorCategory ClassifyTempSensor(string id, string name)
    {
        var lowerId = id.ToLowerInvariant();
        var lowerName = name.ToLowerInvariant();

        if (lowerId.Contains("/amdcpu/") || lowerId.Contains("/intelcpu/"))
            return TempSensorCategory.Cpu;

        if (lowerId.Contains("/temp/hotspot") || lowerName.Contains("hotspot") && (lowerId.Contains("gpu") || lowerId.Contains("adlx") || lowerId.Contains("nvapi")))
            return TempSensorCategory.GpuHotspot;

        if (lowerId.Contains("/temp/memory") || (lowerName.Contains("memory") && (lowerId.Contains("gpu") || lowerId.Contains("adlx") || lowerId.Contains("nvapi"))))
            return TempSensorCategory.GpuMemory;

        if (lowerId.Contains("adlx/") || lowerId.Contains("nvapi/") || lowerId.Contains("/gpu-"))
            return TempSensorCategory.GpuCore;

        if (lowerId.Contains("/nvme/") || lowerId.Contains("/hdd/"))
            return TempSensorCategory.Storage;

        if (lowerId.Contains("/lpc/") || lowerName.Contains("vrm") || lowerName.Contains("mos") || lowerName.Contains("system"))
            return TempSensorCategory.VrmOrBoard;

        return TempSensorCategory.Other;
    }

    public static string? BackupConfig(string configPath, string? backupFolder = null)
    {
        if (!File.Exists(configPath)) return null;
        var dir = backupFolder ?? Path.Combine(Path.GetDirectoryName(configPath)!, "Backups");
        Directory.CreateDirectory(dir);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var fileName = $"autofan_backup_{stamp}_{Path.GetFileName(configPath)}";
        var dest = Path.Combine(dir, fileName);
        File.Copy(configPath, dest, overwrite: true);
        return dest;
    }

    public static bool SwitchConfigCli(string fanControlExePath, string configFileNameOrPath, int timeoutMs = 4000)
    {
        if (string.IsNullOrWhiteSpace(fanControlExePath) || !File.Exists(fanControlExePath))
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fanControlExePath,
                Arguments = $"-c \"{configFileNameOrPath}\" -m",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(fanControlExePath) ?? ""
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(timeoutMs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ExitFanControlCli(string fanControlExePath, int timeoutMs = 4000)
    {
        if (string.IsNullOrWhiteSpace(fanControlExePath) || !File.Exists(fanControlExePath))
            return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fanControlExePath,
                Arguments = "-e",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(fanControlExePath) ?? ""
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(timeoutMs);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
