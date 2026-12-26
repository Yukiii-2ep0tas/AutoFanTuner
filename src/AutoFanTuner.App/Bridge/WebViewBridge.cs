using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using AutoFanTuner.Core.Audio;
using AutoFanTuner.Core.Calibration;
using AutoFanTuner.Core.FanControl;
using AutoFanTuner.Core.Hardware;
using AutoFanTuner.Core.Models;
using AutoFanTuner.Core.Optimization;
using AutoFanTuner.Core.Stress;

namespace AutoFanTuner.App.Bridge;

public sealed class WebViewBridge : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly CoreWebView2 _webView;
    private readonly Dispatcher _dispatcher;
    private readonly string _wwwroot;

    private IHardwareBackend? _backend;
    private FanControlInstallation _fcInstall = new();
    private ParsedFanControlBaseConfig? _fcBaseConfig;

    private IAudioSource? _activeAudio;
    private readonly MobileRelayAudioSource _mobileAudio = new();
    private LocalHttpsServer? _localHttps;

    private readonly CpuStressGenerator _cpuStress = new();
    private readonly GpuStressGenerator _gpuStress = new();
    private readonly AcousticThermalSolver _solver = new();
    private readonly FanControlExporter _exporter = new();

    private CalibrationOrchestrator? _activeOrchestrator;
    private CancellationTokenSource? _calCts;
    private CalibrationProfile? _currentProfile;
    private string? _lastBackupPath;

    private Timer? _livePollTimer;
    private bool _isCalibrating;
    private ControlBackendMode _selectedMode = ControlBackendMode.CoDriveFanControl;

    public WebViewBridge(CoreWebView2 webView, Dispatcher dispatcher, string wwwroot)
    {
        _webView = webView;
        _dispatcher = dispatcher;
        _wwwroot = wwwroot;

        _currentProfile = ProfileStorage.LoadLatestProfile();
        _mobileAudio.SampleReceived += OnAudioSample;
        _mobileAudio.UserAnnoyanceMarked += () =>
        {
            _activeOrchestrator?.RecordUserAnnoyanceMark();
            PushEvent("toast", new { type = "info", text = "已记录手机端主观噪音锚点（开始觉得吵的转速）" });
        };

        _livePollTimer = new Timer(_ => PollLiveTelemetry(), null, 1200, 900);
    }

    public void HandleWebMessage(string rawJson)
    {
        _ = Task.Run(async () =>
        {
            string? reqId = null;
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                reqId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var action = root.GetProperty("action").GetString() ?? "";
                var payload = root.TryGetProperty("payload", out var pEl) ? pEl : default;

                object? result = action switch
                {
                    "systemCheck" => await HandleSystemCheckAsync(payload),
                    "relaunchAsAdmin" => HandleRelaunchAsAdmin(),
                    "setFanLocked" => HandleSetFanLocked(payload),
                    "selectAudio" => await HandleSelectAudioAsync(payload),
                    "pushMobileAudio" => HandlePushMobileAudio(payload),
                    "preflightAudio" => await HandlePreflightAudioAsync(),
                    "startCalibration" => HandleStartCalibration(payload),
                    "stopCalibration" => HandleStopCalibration(),
                    "markAnnoyed" => HandleMarkAnnoyed(),
                    "getSavedProfile" => GetSavedProfileSummary(),
                    "solveCurves" => HandleSolveCurves(payload),
                    "exportFanControl" => HandleExportFanControl(payload),
                    "restoreBackup" => HandleRestoreBackup(),
                    "openFolder" => HandleOpenFolder(payload),
                    "generateQr" => HandleGenerateQr(payload),
                    _ => throw new InvalidOperationException($"Unknown action: {action}")
                };

                if (reqId != null)
                {
                    SendResponse(reqId, ok: true, data: result, error: null);
                }
            }
            catch (Exception ex)
            {
                if (reqId != null)
                    SendResponse(reqId, ok: false, data: null, error: ex.Message);
                else
                    PushEvent("toast", new { type = "error", text = ex.Message });
            }
        });
    }

    private async Task<SystemCheckReport> HandleSystemCheckAsync(JsonElement payload)
    {
        bool isAdmin = FanControlDiscovery.IsAdministrator();
        var (pawnInstalled, pawnVer) = FanControlDiscovery.DetectPawnIo();
        _fcInstall = FanControlDiscovery.Discover();
        _fcBaseConfig = !string.IsNullOrEmpty(_fcInstall.ActiveConfigPath)
            ? FanControlDiscovery.ParseConfig(_fcInstall.ActiveConfigPath)
            : null;

        ControlBackendMode? requestedMode = null;
        if (payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("mode", out var modeEl) &&
            Enum.TryParse<ControlBackendMode>(modeEl.GetString(), true, out var parsedMode))
        {
            requestedMode = parsedMode;
        }

        bool hasCoDriveOnlyFans = _fcBaseConfig?.Controls.Any(c => !c.IsHidden && c.RequiresCoDrive) == true;
        var recommended = (_fcInstall.Found && _fcBaseConfig != null && hasCoDriveOnlyFans)
            ? ControlBackendMode.CoDriveFanControl
            : (isAdmin ? ControlBackendMode.DirectLhm : ControlBackendMode.Simulated);

        if (requestedMode.HasValue)
            _selectedMode = requestedMode.Value;
        else
            _selectedMode = isAdmin ? recommended : (_fcInstall.Found && _fcBaseConfig != null ? ControlBackendMode.CoDriveFanControl : ControlBackendMode.Simulated);

        var warnings = new List<string>();
        if (!isAdmin && _selectedMode != ControlBackendMode.Simulated)
        {
            warnings.Add("当前未以管理员权限运行：读取主板/CPU 底层传感器或直驱风扇需要管理员权限，建议点击右上角「以管理员身份重启」；或者先切换「仿真体验模式」预览全部功能。");
        }
        if (!pawnInstalled && _selectedMode != ControlBackendMode.Simulated)
        {
            warnings.Add("未检测到 PawnIO 驱动：读取主板传感器和风扇转速需要 PawnIO（新版 FanControl 自带，也可通过 winget install namazso.PawnIO 安装）。");
        }
        if (hasCoDriveOnlyFans)
        {
            warnings.Add("检测到 FanControl 配置中含有 ADLX/NVAPI 独立显卡控制通道（如 AMD RX 9070 XT），已自动推荐「FanControl 协同驱动模式」以确保 100% 精准调速。");
        }

        // Probe D3D11 GPU heater
        bool gpuReady = _gpuStress.ProbeDevice(out var gpuMsg);
        if (!gpuReady && _selectedMode != ControlBackendMode.Simulated)
        {
            warnings.Add($"GPU 内置发热源提示：{gpuMsg}");
        }

        await InitializeBackendAsync(_selectedMode, warnings);

        var report = new SystemCheckReport
        {
            IsAdmin = isAdmin,
            PawnIoInstalled = pawnInstalled,
            PawnIoVersion = pawnVer,
            FanControlFound = _fcInstall.Found,
            FanControlExePath = _fcInstall.ExePath,
            FanControlConfigDir = _fcInstall.ConfigDir,
            FanControlConfigPath = _fcInstall.ActiveConfigPath,
            FanControlVersion = _fcInstall.Version,
            FanControlRunning = _fcInstall.IsRunning,
            RecommendedBackend = recommended,
            ActiveBackend = _backend?.Mode ?? ControlBackendMode.Simulated,
            Fans = _backend?.GetFans().ToList() ?? new List<FanControlChannel>(),
            TempSensors = _backend?.GetTempSensors().ToList() ?? new List<TempSensorInfo>(),
            AudioDevices = WasapiAudioSource.ListCaptureDevices(),
            Warnings = warnings
        };

        return report;
    }

    private async Task InitializeBackendAsync(ControlBackendMode mode, List<string> warnings)
    {
        if (_backend != null)
        {
            _backend.Dispose();
            _backend = null;
        }

        try
        {
            if (mode == ControlBackendMode.Simulated)
            {
                _backend = new SimulatedHardwareBackend(timeScale: 3.5);
            }
            else if (mode == ControlBackendMode.CoDriveFanControl && _fcInstall.Found && _fcBaseConfig != null)
            {
                _backend = new FanControlCoDriveBackend(_fcInstall, _fcBaseConfig);
            }
            else
            {
                _backend = new LhmHardwareBackend(_fcBaseConfig);
            }

            await _backend.InitializeAsync();
            // Do one initial telemetry read so live RPM/Temps populate immediately
            _backend.SampleTelemetry();
        }
        catch (Exception ex)
        {
            warnings.Add($"硬件后端 ({mode}) 初始化受限：{ex.Message}，已回退到仿真体验模式供预览。");
            _backend?.Dispose();
            _backend = new SimulatedHardwareBackend(timeScale: 3.5);
            await _backend.InitializeAsync();
            _backend.SampleTelemetry();
        }
    }

    private object HandleRelaunchAsAdmin()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) throw new InvalidOperationException("无法获取当前程序路径。");
        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = true,
            Verb = "runas"
        });
        _dispatcher.BeginInvoke(() => System.Windows.Application.Current.Shutdown());
        return new { launched = true };
    }

    private object HandleSetFanLocked(JsonElement payload)
    {
        var fanId = payload.GetProperty("fanId").GetString() ?? "";
        var locked = payload.GetProperty("isLocked").GetBoolean();
        var fan = _backend?.GetFans().FirstOrDefault(f => f.Id.Equals(fanId, StringComparison.OrdinalIgnoreCase));
        if (fan != null)
        {
            fan.IsLocked = locked;
            fan.LockReason = locked ? "用户手动锁定保护" : null;
        }
        return new { fanId, isLocked = locked };
    }

    private async Task<object> HandleSelectAudioAsync(JsonElement payload)
    {
        var mode = payload.GetProperty("mode").GetString() ?? "none";

        if (_activeAudio is WasapiAudioSource wasapi)
        {
            wasapi.SampleReceived -= OnAudioSample;
            await wasapi.StopAsync();
            wasapi.Dispose();
        }
        _activeAudio = null;

        if (mode == "wasapi")
        {
            _localHttps?.Stop();
            var deviceId = payload.TryGetProperty("deviceId", out var dEl) ? dEl.GetString() : null;
            var src = new WasapiAudioSource(deviceId);
            src.SampleReceived += OnAudioSample;
            await src.StartAsync();
            _activeAudio = src;
            return new { mode, sourceName = src.SourceName, connected = src.IsConnected };
        }

        if (mode == "mobile-lan")
        {
            if (_localHttps == null)
            {
                var mobileHtmlPath = Path.Combine(_wwwroot, "mobile.html");
                var html = File.Exists(mobileHtmlPath) ? File.ReadAllText(mobileHtmlPath) : "<h1>Missing mobile.html</h1>";
                _localHttps = new LocalHttpsServer(_mobileAudio, html);
            }
            _localHttps.Start(18443);
            _activeAudio = _mobileAudio;
            return new
            {
                mode,
                url = _localHttps.BaseUrl,
                certUrl = $"{_localHttps.BaseUrl}/cert.crt",
                qrSvg = LocalHttpsServer.GenerateQrSvg(_localHttps.BaseUrl),
                certQrSvg = LocalHttpsServer.GenerateQrSvg($"{_localHttps.BaseUrl}/cert.crt"),
                lanIp = _localHttps.LanIp
            };
        }

        if (mode == "mobile-cloud")
        {
            _localHttps?.Stop();
            _activeAudio = _mobileAudio;
            var relayUrl = payload.TryGetProperty("relayUrl", out var rEl) ? rEl.GetString()?.TrimEnd('/') : null;
            var roomId = payload.TryGetProperty("roomId", out var rmEl) ? rmEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(roomId))
                roomId = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

            string? qrSvg = null;
            string? fullUrl = null;
            if (!string.IsNullOrWhiteSpace(relayUrl))
            {
                fullUrl = $"{relayUrl}/?room={roomId}";
                qrSvg = LocalHttpsServer.GenerateQrSvg(fullUrl);
            }

            return new { mode, roomId, url = fullUrl, qrSvg };
        }

        _localHttps?.Stop();
        return new { mode = "none", sourceName = "无麦经验估算模式", connected = false };
    }

    private object HandlePushMobileAudio(JsonElement payload)
    {
        if (payload.TryGetProperty("annoyed", out var ann) && ann.GetBoolean())
        {
            _mobileAudio.NotifyAnnoyanceButtonPressed();
            return new { ok = true };
        }

        double dbfsA = payload.TryGetProperty("dbfsA", out var a) ? a.GetDouble() : -70;
        double raw = payload.TryGetProperty("rawDbfs", out var r) ? r.GetDouble() : dbfsA;
        double peakHz = payload.TryGetProperty("peakHz", out var p) ? p.GetDouble() : 0;
        double tonality = payload.TryGetProperty("tonalityDb", out var t) ? t.GetDouble() : 0;
        string? transport = payload.TryGetProperty("transport", out var tr) ? tr.GetString() : "WebRTC";

        _mobileAudio.PushSample(dbfsA, raw, peakHz, tonality, $"手机麦克风 ({transport})");
        return new { ok = true };
    }

    private async Task<PreflightAudioResult> HandlePreflightAudioAsync()
    {
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化。");
        bool fastSim = _backend.Mode == ControlBackendMode.Simulated;
        var orch = new CalibrationOrchestrator(_backend, _activeAudio, _cpuStress, _gpuStress, fastSimulationTiming: fastSim);
        return await orch.RunPreflightAudioCheckAsync(CancellationToken.None);
    }

    private object HandleStartCalibration(JsonElement payload)
    {
        if (_isCalibrating) throw new InvalidOperationException("当前正在进行标定，请先等待完成或点击急停。");
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化。");

        var speedStr = payload.TryGetProperty("speedMode", out var sEl) ? sEl.GetString() : "Standard";
        var speedMode = Enum.TryParse<CalibrationSpeedMode>(speedStr, true, out var parsed)
            ? parsed
            : CalibrationSpeedMode.Standard;

        // If using DirectLhm while FanControl is running, safely close FanControl first to avoid fighting over SuperIO PWM
        if (_backend.Mode == ControlBackendMode.DirectLhm && _fcInstall.Found && _fcInstall.IsRunning && !string.IsNullOrEmpty(_fcInstall.ExePath))
        {
            if (!string.IsNullOrEmpty(_fcInstall.ActiveConfigPath))
                _lastBackupPath = FanControlDiscovery.BackupConfig(_fcInstall.ActiveConfigPath);
            FanControlDiscovery.ExitFanControlCli(_fcInstall.ExePath);
            Thread.Sleep(800);
        }

        _isCalibrating = true;
        _calCts = new CancellationTokenSource();
        var ct = _calCts.Token;

        bool fastSim = _backend.Mode == ControlBackendMode.Simulated;
        _activeOrchestrator = new CalibrationOrchestrator(_backend, _activeAudio, _cpuStress, _gpuStress, fastSimulationTiming: fastSim);
        _activeOrchestrator.ProgressUpdated += ev => PushEvent("calibrationProgress", ev);

        _ = Task.Run(async () =>
        {
            try
            {
                var profile = await _activeOrchestrator.RunFullCalibrationAsync(speedMode, _fcInstall.ActiveConfigPath, ct);
                _currentProfile = profile;
                ProfileStorage.SaveProfile(profile);

                var balanced = _solver.Solve(profile, OptimizationPreferences.ForPreset(PresetMode.Balanced));
                PushEvent("calibrationCompleted", new
                {
                    profile,
                    defaultResult = balanced
                });
            }
            catch (OperationCanceledException)
            {
                PushEvent("calibrationAborted", new { reason = "已由用户紧急停止，所有负载已终止且风扇控制权已安全归还。" });
            }
            catch (Exception ex)
            {
                PushEvent("calibrationAborted", new { reason = ex.Message });
            }
            finally
            {
                _isCalibrating = false;
                _activeOrchestrator = null;
                _calCts?.Dispose();
                _calCts = null;
            }
        });

        return new { started = true };
    }

    private object HandleStopCalibration()
    {
        RequestEmergencyStop();
        return new { stopped = true };
    }

    private object HandleMarkAnnoyed()
    {
        _activeOrchestrator?.RecordUserAnnoyanceMark();
        return new { ok = true };
    }

    private object? GetSavedProfileSummary()
    {
        if (_currentProfile == null) return new { hasProfile = false };
        var balanced = _solver.Solve(_currentProfile, OptimizationPreferences.ForPreset(PresetMode.Balanced));
        return new
        {
            hasProfile = true,
            profile = _currentProfile,
            defaultResult = balanced
        };
    }

    private OptimizationResult HandleSolveCurves(JsonElement payload)
    {
        if (_currentProfile == null)
            throw new InvalidOperationException("尚无标定档案，请先完成一次全自动标定（或用仿真模式体验）。");

        var presetStr = payload.TryGetProperty("preset", out var pEl) ? pEl.GetString() : "Balanced";
        var preset = Enum.TryParse<PresetMode>(presetStr, true, out var parsed) ? parsed : PresetMode.Balanced;

        double noiseTol = payload.TryGetProperty("noiseTolerance", out var nEl) ? nEl.GetDouble() : 0.48;
        double tempTol = payload.TryGetProperty("tempThrottleTolerance", out var tEl) ? tEl.GetDouble() : 0.60;
        double ambShift = payload.TryGetProperty("ambientTempOffsetC", out var aEl) ? aEl.GetDouble() : 0.0;

        var prefs = preset == PresetMode.Custom
            ? new OptimizationPreferences
            {
                Preset = PresetMode.Custom,
                NoiseTolerance = noiseTol,
                TempThrottleTolerance = tempTol,
                AmbientTempOffsetC = ambShift
            }
            : OptimizationPreferences.ForPreset(preset, ambShift);

        if (payload.TryGetProperty("overrideSliders", out var ov) && ov.GetBoolean())
        {
            prefs.NoiseTolerance = noiseTol;
            prefs.TempThrottleTolerance = tempTol;
        }

        return _solver.Solve(_currentProfile, prefs);
    }

    private ExportBundleResult HandleExportFanControl(JsonElement payload)
    {
        if (_currentProfile == null)
            throw new InvalidOperationException("尚无标定档案可导出。");

        double ambShift = payload.TryGetProperty("ambientTempOffsetC", out var aEl) ? aEl.GetDouble() : 0.0;
        bool includeCustom = payload.TryGetProperty("includeCustom", out var cEl) && cEl.GetBoolean();
        string? activatePreset = payload.TryGetProperty("activatePreset", out var actEl) ? actEl.GetString() : null;
        string? customDir = payload.TryGetProperty("outputDir", out var dirEl) ? dirEl.GetString() : null;

        var bundle = new Dictionary<PresetMode, OptimizationResult>
        {
            [PresetMode.Quiet] = _solver.Solve(_currentProfile, OptimizationPreferences.ForPreset(PresetMode.Quiet, ambShift)),
            [PresetMode.Balanced] = _solver.Solve(_currentProfile, OptimizationPreferences.ForPreset(PresetMode.Balanced, ambShift)),
            [PresetMode.Performance] = _solver.Solve(_currentProfile, OptimizationPreferences.ForPreset(PresetMode.Performance, ambShift))
        };

        if (includeCustom &&
            payload.TryGetProperty("noiseTolerance", out var nEl) &&
            payload.TryGetProperty("tempThrottleTolerance", out var tEl))
        {
            bundle[PresetMode.Custom] = _solver.Solve(_currentProfile, new OptimizationPreferences
            {
                Preset = PresetMode.Custom,
                NoiseTolerance = nEl.GetDouble(),
                TempThrottleTolerance = tEl.GetDouble(),
                AmbientTempOffsetC = ambShift
            });
        }

        string outDir = !string.IsNullOrWhiteSpace(customDir)
            ? customDir
            : (!string.IsNullOrEmpty(_fcInstall.ConfigDir)
                ? _fcInstall.ConfigDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoFanTuner_Exports"));

        string? baseCfg = _currentProfile.FanControlBaseConfigPath ?? _fcInstall.ActiveConfigPath;

        ExportBundleResult res;
        try
        {
            res = _exporter.ExportPresetBundle(_currentProfile, bundle, outDir, baseCfg);
        }
        catch (UnauthorizedAccessException)
        {
            // Fallback to user Documents if FanControl lives under Program Files and app is non-elevated
            var fallbackDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoFanTuner_Exports");
            res = _exporter.ExportPresetBundle(_currentProfile, bundle, fallbackDir, baseCfg);
            res.Message = $"因当前未以管理员运行无法直接写入 Program Files，已导出至 {fallbackDir}；你可以复制到 FanControl\\Configurations 或以管理员身份重启后一键应用。";
            return res;
        }

        if (!string.IsNullOrEmpty(res.BackupPath))
            _lastBackupPath = res.BackupPath;

        if (!string.IsNullOrWhiteSpace(activatePreset) &&
            _fcInstall.Found &&
            !string.IsNullOrEmpty(_fcInstall.ExePath) &&
            res.ExportedFiles.TryGetValue(activatePreset, out var targetFile))
        {
            bool switched = FanControlDiscovery.SwitchConfigCli(_fcInstall.ExePath, Path.GetFileName(targetFile));
            res.Message += switched
                ? $" 并已通过 FanControl 热切换启用 [{Path.GetFileName(targetFile)}]！"
                : $" 请在 FanControl 中手动加载 [{Path.GetFileName(targetFile)}]。";
        }

        return res;
    }

    private object HandleRestoreBackup()
    {
        if (string.IsNullOrEmpty(_lastBackupPath) || !File.Exists(_lastBackupPath))
            throw new InvalidOperationException("未找到本次会话创建的备份文件。");

        if (!string.IsNullOrEmpty(_fcInstall.ActiveConfigPath))
        {
            File.Copy(_lastBackupPath, _fcInstall.ActiveConfigPath, overwrite: true);
            if (!string.IsNullOrEmpty(_fcInstall.ExePath))
                FanControlDiscovery.SwitchConfigCli(_fcInstall.ExePath, Path.GetFileName(_fcInstall.ActiveConfigPath));
        }

        return new { restored = true, backupPath = _lastBackupPath };
    }

    private object HandleOpenFolder(JsonElement payload)
    {
        var path = payload.TryGetProperty("path", out var pEl) ? pEl.GetString() : _fcInstall.ConfigDir;
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            return new { opened = true };
        }
        return new { opened = false };
    }

    private object HandleGenerateQr(JsonElement payload)
    {
        var text = payload.GetProperty("text").GetString() ?? "";
        return new { svg = LocalHttpsServer.GenerateQrSvg(text) };
    }

    private void PollLiveTelemetry()
    {
        if (_isCalibrating || _backend == null || !_backend.IsInitialized) return;
        try
        {
            var snap = _backend.SampleTelemetry();
            if (_backend.Mode != ControlBackendMode.Simulated && _activeAudio != null && _activeAudio.IsConnected)
            {
                var a = _activeAudio.LatestSample;
                snap.AudioDbfsA = a.DbfsA;
                snap.AudioPeakHz = a.PeakFrequencyHz;
                snap.AudioTonalityDb = a.TonalityProminenceDb;
            }
            PushEvent("liveTelemetry", new
            {
                snap,
                fans = _backend.GetFans(),
                audioConnected = _activeAudio?.IsConnected == true || _backend.Mode == ControlBackendMode.Simulated,
                audioSource = _activeAudio?.SourceName ?? (_backend.Mode == ControlBackendMode.Simulated ? "内置声学仿真" : "未连接")
            });
        }
        catch { }
    }

    private void OnAudioSample(AudioSample sample)
    {
        PushEvent("audioMeter", sample);
    }

    public void RequestEmergencyStop()
    {
        try { _calCts?.Cancel(); } catch { }
        _cpuStress.Stop();
        _gpuStress.Stop();
        try { _backend?.RestoreDefaultsAsync().GetAwaiter().GetResult(); } catch { }
    }

    public void EmergencyShutdown()
    {
        RequestEmergencyStop();
    }

    private void SendResponse(string id, bool ok, object? data, string? error)
    {
        var json = JsonSerializer.Serialize(new { type = "response", id, ok, data, error }, JsonOpts);
        PostToWebView(json);
    }

    private void PushEvent(string name, object data)
    {
        var json = JsonSerializer.Serialize(new { type = "event", name, data }, JsonOpts);
        PostToWebView(json);
    }

    private void PostToWebView(string json)
    {
        _dispatcher.BeginInvoke(() =>
        {
            try { _webView.PostWebMessageAsJson(json); } catch { }
        });
    }

    public void Dispose()
    {
        _livePollTimer?.Dispose();
        RequestEmergencyStop();
        _cpuStress.Dispose();
        _gpuStress.Dispose();
        _localHttps?.Dispose();
        if (_activeAudio is WasapiAudioSource w) w.Dispose();
        _backend?.Dispose();
    }
}
