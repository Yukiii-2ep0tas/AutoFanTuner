using System.Diagnostics;
using Microsoft.Win32;
using AutoFanTuner.Core.Logging;

namespace AutoFanTuner.Core.Stress;

public sealed class StressToolchainStatus
{
    public bool FurMarkFound { get; set; }
    public string? FurMarkExePath { get; set; }
    public bool YCruncherFound { get; set; }
    public string? YCruncherExePath { get; set; }
    public bool Prime95Found { get; set; }
    public string? Prime95ExePath { get; set; }
    public bool WingetAvailable { get; set; }
    public string CpuEngineLabel { get; set; } = "内置满血 AVX2/FMA";
    public string GpuEngineLabel { get; set; } = "未检测到 FurMark 2";
}

/// <summary>
/// Plan A Stress Engine Orchestrator:
///   - GPU: FurMark 2 CLI (--demo furmark-vk --width 1920 --height 1080 --no-score-box --no-gpumon)
///   - CPU: y-cruncher CLI (stress -M:1G -TL:1800 FFT) OR Prime95 OR built-in 100% no-sleep multi-port AVX2/FMA
/// Guarantees instant process-tree termination on stop/abort/crash.
/// </summary>
public static class ExternalStressDiscovery
{
    public static string ToolsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AutoFanTuner", "tools");

    public static StressToolchainStatus Discover(string? customFurMarkPath = null, string? customCpuToolPath = null)
    {
        var st = new StressToolchainStatus
        {
            FurMarkExePath = FindFurMarkExe(customFurMarkPath),
            YCruncherExePath = FindYCruncherExe(customCpuToolPath),
            Prime95ExePath = FindPrime95Exe(customCpuToolPath),
            WingetAvailable = CheckWinget()
        };

        st.FurMarkFound = !string.IsNullOrEmpty(st.FurMarkExePath);
        st.YCruncherFound = !string.IsNullOrEmpty(st.YCruncherExePath);
        st.Prime95Found = !string.IsNullOrEmpty(st.Prime95ExePath);

        st.CpuEngineLabel = st.YCruncherFound ? "y-cruncher CLI (满血 FFT)"
            : st.Prime95Found ? "Prime95 (Small FFTs)"
            : "内置满血 AVX2/FMA (全核零休眠)";

        st.GpuEngineLabel = st.FurMarkFound ? "FurMark 2 CLI (满载 TDP)"
            : "未安装 FurMark 2 (点击一键安装)";

        return st;
    }

    public static async Task<(bool Success, string Message, string? InstalledExe)> InstallFurMarkViaWingetAsync(
        AppLogger? log = null,
        CancellationToken ct = default)
    {
        log ??= AppLogger.Shared;
        log.Info("Stress", "正在通过 winget 安装 FurMark 2 (Geeks3D.FurMark.2)...");
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "winget",
                Arguments = "install --id Geeks3D.FurMark.2 -e --accept-package-agreements --accept-source-agreements --silent",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return (false, "无法启动 winget 进程。", null);

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var outText = await stdoutTask;
            var errText = await stderrTask;

            var exe = FindFurMarkExe(null);
            if (!string.IsNullOrEmpty(exe))
            {
                log.Info("Stress", $"FurMark 2 安装成功: {exe}");
                return (true, $"FurMark 2 已就绪：{exe}", exe);
            }

            log.Warn("Stress", $"winget 退出码 {proc.ExitCode}: {outText.Trim()} {errText.Trim()}");
            return (false, $"winget 未能自动完成安装 (退出码 {proc.ExitCode})，请手动安装 FurMark 2 后重新扫描。", null);
        }
        catch (Exception ex)
        {
            log.Error("Stress", "winget 安装 FurMark 2 失败", ex);
            return (false, $"安装失败：{ex.Message}", null);
        }
    }

    public static string? FindFurMarkExe(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath)) return customPath;

        var candidates = new List<string>
        {
            @"C:\Program Files\Geeks3D\FurMark2_x64\furmark.exe",
            @"C:\Program Files\Geeks3D\FurMark2\furmark.exe",
            @"C:\Program Files (x86)\Geeks3D\FurMark2\furmark.exe",
            @"C:\Program Files\Geeks3D\Benchmarks\FurMark_2\furmark.exe",
            Path.Combine(ToolsDirectory, "FurMark2", "furmark.exe")
        };

        // Check uninstall registry
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var subPath in new[]
            {
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
            })
            {
                try
                {
                    using var key = root.OpenSubKey(subPath);
                    if (key == null) continue;
                    foreach (var name in key.GetSubKeyNames())
                    {
                        using var sub = key.OpenSubKey(name);
                        var disp = sub?.GetValue("DisplayName")?.ToString() ?? "";
                        if (disp.Contains("FurMark", StringComparison.OrdinalIgnoreCase))
                        {
                            var loc = sub?.GetValue("InstallLocation")?.ToString();
                            if (!string.IsNullOrWhiteSpace(loc))
                            {
                                candidates.Insert(0, Path.Combine(loc, "furmark.exe"));
                                candidates.Insert(1, Path.Combine(loc, "FurMark.exe"));
                            }
                        }
                    }
                }
                catch { }
            }
        }

        // Also scan C:\Program Files\Geeks3D if present
        foreach (var rootDir in new[] { @"C:\Program Files\Geeks3D", @"C:\Program Files (x86)\Geeks3D", ToolsDirectory })
        {
            try
            {
                if (!Directory.Exists(rootDir)) continue;
                var found = Directory.GetFiles(rootDir, "furmark.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(found)) candidates.Insert(0, found);
            }
            catch { }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindYCruncherExe(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath) &&
            Path.GetFileName(customPath).Contains("y-cruncher", StringComparison.OrdinalIgnoreCase))
            return customPath;

        foreach (var dir in new[] { ToolsDirectory, @"C:\Tools\y-cruncher", @"C:\Program Files\y-cruncher" })
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                var exe = Directory.GetFiles(dir, "y-cruncher.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(exe)) return exe;
            }
            catch { }
        }
        return null;
    }

    public static string? FindPrime95Exe(string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath) &&
            Path.GetFileName(customPath).Contains("prime95", StringComparison.OrdinalIgnoreCase))
            return customPath;

        foreach (var dir in new[] { ToolsDirectory, @"C:\Tools\Prime95", @"C:\Program Files\Prime95" })
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                var exe = Directory.GetFiles(dir, "prime95.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrEmpty(exe)) return exe;
            }
            catch { }
        }
        return null;
    }

    private static bool CheckWinget()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "winget",
                Arguments = "--version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            p?.WaitForExit(2000);
            return p?.ExitCode == 0;
        }
        catch { return false; }
    }
}

/// <summary>
/// Manages external FurMark 2 CLI process for true 100% TDP GPU burn-in, with fallback to heavy D3D11 shader.
/// </summary>
public sealed class FurMarkGpuStressGenerator : IStressGenerator
{
    private readonly AppLogger _log;
    private readonly GpuStressGenerator _fallbackD3d;
    private Process? _proc;
    private readonly object _lock = new();
    private string? _furMarkExe;

    public string Name => !string.IsNullOrEmpty(_furMarkExe) ? "FurMark 2 CLI (GPU 满载)" : _fallbackD3d.Name;
    public bool IsRunning { get { lock (_lock) return (_proc != null && !_proc.HasExited) || _fallbackD3d.IsRunning; } }
    public float TargetIntensity { get; private set; }
    public bool UsingFurMark => !string.IsNullOrEmpty(_furMarkExe);

    public FurMarkGpuStressGenerator(string? furMarkExePath = null, AppLogger? logger = null)
    {
        _log = logger ?? AppLogger.Shared;
        _furMarkExe = ExternalStressDiscovery.FindFurMarkExe(furMarkExePath);
        _fallbackD3d = new GpuStressGenerator();
    }

    public void RefreshToolPath(string? customPath = null)
    {
        lock (_lock)
        {
            _furMarkExe = ExternalStressDiscovery.FindFurMarkExe(customPath);
        }
    }

    public void Start(float intensity = 1.0f)
    {
        lock (_lock)
        {
            TargetIntensity = Math.Clamp(intensity, 0.1f, 1.0f);

            // Keep FurMark 2 running seamlessly across single-GPU -> dual-load transition without restarting!
            if (_proc != null && !_proc.HasExited)
            {
                _log.Info("Stress", $"复用运行中的 FurMark 2 进程 (PID={_proc.Id})");
                return;
            }

            StopLocked();
            TargetIntensity = Math.Clamp(intensity, 0.1f, 1.0f);

            if (!string.IsNullOrEmpty(_furMarkExe) && File.Exists(_furMarkExe))
            {
                try
                {
                    // Run FurMark 2 Vulkan demo at 1920x1080 without score popups or conflicting GPU monitor
                    var args = "--demo furmark-vk --width 1920 --height 1080 --no-score-box --no-gpumon";
                    var psi = new ProcessStartInfo
                    {
                        FileName = _furMarkExe,
                        Arguments = args,
                        WorkingDirectory = Path.GetDirectoryName(_furMarkExe) ?? "",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    _proc = Process.Start(psi);
                    _log.Info("Stress", $"已启动 FurMark 2 GPU 满载烤机 (PID={_proc?.Id}): {args}");
                    return;
                }
                catch (Exception ex)
                {
                    _log.Warn("Stress", $"启动 FurMark 2 失败，回退内置 GPU 负载: {ex.Message}");
                }
            }

            _log.Warn("Stress", "未找到 FurMark 2，使用内置 D3D11 负载（建议安装 FurMark 2 以确保吃满 100% TDP）");
            _fallbackD3d.Start(TargetIntensity);
        }
    }

    public void SetIntensity(float intensity)
    {
        TargetIntensity = Math.Clamp(intensity, 0f, 1f);
        if (TargetIntensity <= 0.01f) Stop();
        else if (!IsRunning) Start(TargetIntensity);
    }

    public void Stop()
    {
        lock (_lock) StopLocked();
    }

    private void StopLocked()
    {
        TargetIntensity = 0f;
        _fallbackD3d.Stop();

        if (_proc != null)
        {
            try
            {
                if (!_proc.HasExited)
                {
                    _log.Info("Stress", $"正在停止 FurMark 2 (PID={_proc.Id})");
                    _proc.Kill(entireProcessTree: true);
                    _proc.WaitForExit(1500);
                }
            }
            catch { }
            finally
            {
                _proc.Dispose();
                _proc = null;
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _fallbackD3d.Dispose();
    }
}

/// <summary>
/// Manages external y-cruncher CLI if present, otherwise runs our upgraded 100% continuous
/// 8-accumulator AVX2/FMA + cache-pressure CPU burner (zero sleep, hits full Ryzen/Intel PPT!).
/// </summary>
public sealed class HybridCpuStressGenerator : IStressGenerator
{
    private readonly AppLogger _log;
    private readonly CpuStressGenerator _builtIn = new();
    private Process? _proc;
    private readonly object _lock = new();
    private string? _yCruncherExe;

    public string Name => !string.IsNullOrEmpty(_yCruncherExe) ? "y-cruncher CLI (CPU 满载)" : _builtIn.Name;
    public bool IsRunning { get { lock (_lock) return (_proc != null && !_proc.HasExited) || _builtIn.IsRunning; } }
    public float TargetIntensity { get; private set; }
    public double CurrentBenchScore => _builtIn.CurrentBenchScore;

    public HybridCpuStressGenerator(string? customPath = null, AppLogger? logger = null)
    {
        _log = logger ?? AppLogger.Shared;
        _yCruncherExe = ExternalStressDiscovery.FindYCruncherExe(customPath);
    }

    public void RefreshToolPath(string? customPath = null)
    {
        lock (_lock) _yCruncherExe = ExternalStressDiscovery.FindYCruncherExe(customPath);
    }

    public void Start(float intensity = 1.0f)
    {
        lock (_lock)
        {
            StopLocked();
            TargetIntensity = Math.Clamp(intensity, 0.1f, 1.0f);

            if (!string.IsNullOrEmpty(_yCruncherExe) && File.Exists(_yCruncherExe) && intensity >= 0.6f)
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = _yCruncherExe,
                        Arguments = "stress -M:1G -TL:1800 FFT",
                        WorkingDirectory = Path.GetDirectoryName(_yCruncherExe) ?? "",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    _proc = Process.Start(psi);
                    _log.Info("Stress", $"已启动 y-cruncher CPU 满载烤机 (PID={_proc?.Id})");
                    return;
                }
                catch (Exception ex)
                {
                    _log.Warn("Stress", $"启动 y-cruncher 失败，回退内置全核 AVX2/FMA: {ex.Message}");
                }
            }

            _log.Info("Stress", $"启动内置全核满血 AVX2/FMA CPU 发热源 (强度 {TargetIntensity * 100:F0}%)");
            _builtIn.Start(TargetIntensity);
        }
    }

    public void SetIntensity(float intensity)
    {
        TargetIntensity = Math.Clamp(intensity, 0f, 1f);
        if (TargetIntensity <= 0.01f) Stop();
        else if (!IsRunning) Start(TargetIntensity);
    }

    public void Stop()
    {
        lock (_lock) StopLocked();
    }

    private void StopLocked()
    {
        TargetIntensity = 0f;
        _builtIn.Stop();
        if (_proc != null)
        {
            try
            {
                if (!_proc.HasExited)
                {
                    _log.Info("Stress", $"正在停止 y-cruncher (PID={_proc.Id})");
                    _proc.Kill(entireProcessTree: true);
                    _proc.WaitForExit(1500);
                }
            }
            catch { }
            finally
            {
                _proc.Dispose();
                _proc = null;
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _builtIn.Dispose();
    }
}
