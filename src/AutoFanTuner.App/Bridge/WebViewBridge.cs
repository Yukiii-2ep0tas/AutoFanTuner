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
using AutoFanTuner.Core.Logging;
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
    private readonly Action<string, string>? _onNotifyAttention;
    private readonly Action? _onClearAttention;
    private readonly AppLogger _log = AppLogger.Shared;

    private IHardwareBackend? _backend;
    private FanControlInstallation _fcInstall = new();
    private ParsedFanControlBaseConfig? _fcBaseConfig;

    private IAudioSource? _activeAudio;
    private readonly MobileRelayAudioSource _mobileAudio = new();
    private LocalHttpsServer? _localHttps;

    private readonly HybridCpuStressGenerator _cpuStress = new();
    private readonly FurMarkGpuStressGenerator _gpuStress = new();
    private readonly AcousticThermalSolver _solver = new();
    private readonly FanControlExporter _exporter = new();

    private CalibrationOrchestrator? _activeOrchestrator;
    private CancellationTokenSource? _calCts;
    private CancellationTokenSource? _pumpCts;
    private CalibrationProfile? _currentProfile;
    private string? _lastBackupPath;
    private bool _pausedFanControlForCalibration;
    private bool _pumpLocatorSessionActive;
    private bool _pausedFanControlForPumpSession;
    private readonly SemaphoreSlim _pumpSessionGate = new(1, 1);
    private bool _externalPumpConfirmed;

    private System.Threading.Timer? _livePollTimer;
    private int _pollingBusy;
    private volatile bool _isCalibrating;

    public WebViewBridge(
        CoreWebView2 webView,
        Dispatcher dispatcher,
        string wwwroot,
        Action<string, string>? onNotifyAttention = null,
        Action? onClearAttention = null)
    {
        _webView = webView;
        _dispatcher = dispatcher;
        _wwwroot = wwwroot;
        _onNotifyAttention = onNotifyAttention;
        _onClearAttention = onClearAttention;

        _log.EntryLogged += OnLogEntry;
        _log.Info("App", $"AutoFan Tuner 启动 (日志路径: {_log.CurrentLogFile})");

        _currentProfile = ProfileStorage.LoadLatestProfile();
        _mobileAudio.SampleReceived += OnAudioSample;

        // Non-reentrant 1500ms live telemetry poller (completely paused during calibration)
        _livePollTimer = new System.Threading.Timer(_ => PollLiveTelemetry(), null, 1800, 1500);
    }

    public void HandleWebMessage(string rawJson)
    {
        _ = Task.Run(async () =>
        {
            string? reqId = null;
            string action = "";
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                var root = doc.RootElement;
                reqId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                action = root.GetProperty("action").GetString() ?? "";
                var payload = root.TryGetProperty("payload", out var pEl) ? pEl : default;

                if (action != "pushMobileAudio" && action != "solveCurves")
                {
                    _log.Info("RPC", $"收到操作: {action}");
                }

                object? result = action switch
                {
                    "systemCheck" => await HandleSystemCheckAsync(),
                    "installFurMark" => await HandleInstallFurMarkAsync(),
                    "relaunchAsAdmin" => HandleRelaunchAsAdmin(),
                    "setFanLocked" => HandleSetFanLocked(payload),
                    "setFanPlacement" => HandleSetFanPlacement(payload),
                    "startPumpLocator" => await HandleStartPumpLocatorAsync(),
                    "stopPumpLocator" => HandleStopPumpLocator(),
                    "enterPumpLocatorSession" => await HandleEnterPumpLocatorSessionAsync(),
                    "leavePumpLocatorSession" => await HandleLeavePumpLocatorSessionAsync(),
                    "pulseFanChannel" => await HandlePulseFanChannelAsync(payload),
                    "holdFanFullSpeed" => await HandleHoldFanFullSpeedAsync(payload),
                    "confirmPumpChannel" => HandleConfirmPumpChannel(payload),
                    "selectAudio" => await HandleSelectAudioAsync(payload),
                    "pushMobileAudio" => HandlePushMobileAudio(payload),
                    "preflightAudio" => await HandlePreflightAudioAsync(),
                    "runStage1" => await HandleRunStageAsync(1, payload),
                    "runStage2" => await HandleRunStageAsync(2, payload),
                    "runStage3" => await HandleRunStageAsync(3, payload),
                    "startCalibration" => await HandleRunStageAsync(1, payload),
                    "stopCalibration" => HandleStopCalibration(),
                    "markAnnoyed" => HandleMarkAnnoyed(),
                    "getSavedProfile" => GetSavedProfileSummary(),
                    "solveCurves" => HandleSolveCurves(payload),
                    "exportFanControl" => HandleExportFanControl(payload),
                    "restoreBackup" => HandleRestoreBackup(),
                    "openFolder" => HandleOpenFolder(payload),
                    "getLogs" => HandleGetLogs(),
                    "clearLogs" => HandleClearLogs(),
                    "openLogFolder" => HandleOpenLogFolder(),
                    _ => throw new InvalidOperationException($"未知操作: {action}")
                };

                if (reqId != null)
                {
                    SendResponse(reqId, ok: true, data: result, error: null);
                }
            }
            catch (Exception ex)
            {
                _log.Error("RPC", $"操作 [{action}] 执行失败", ex);
                if (reqId != null)
                    SendResponse(reqId, ok: false, data: null, error: ex.Message);
                else
                    PushEvent("toast", new { type = "error", text = ex.Message });
            }
        });
    }

    private async Task<SystemCheckReport> HandleSystemCheckAsync()
    {
        bool isAdmin = FanControlDiscovery.IsAdministrator();
        var (pawnInstalled, pawnVer) = FanControlDiscovery.DetectPawnIo();
        _fcInstall = FanControlDiscovery.Discover();
        _fcBaseConfig = !string.IsNullOrEmpty(_fcInstall.ActiveConfigPath)
            ? FanControlDiscovery.ParseConfig(_fcInstall.ActiveConfigPath)
            : null;

        _log.Info("Check", $"环境体检: Admin={isAdmin}, PawnIO={pawnInstalled}({pawnVer}), FanControl={_fcInstall.Found}(v{_fcInstall.Version}, Running={_fcInstall.IsRunning}), ExistingConfig={_fcBaseConfig != null}");

        var warnings = new List<string>();
        if (!isAdmin)
            warnings.Add("当前未以管理员权限运行，请点击左下角「管理员重启」以解锁完整主板传感器读取与风扇调速。");
        if (!pawnInstalled)
            warnings.Add("未检测到 PawnIO 驱动，请先安装新版 FanControl 或 PawnIO。");

        var tools = ExternalStressDiscovery.Discover();
        _cpuStress.RefreshToolPath();
        _gpuStress.RefreshToolPath(tools.FurMarkExePath);
        _log.Info("Check", $"烤机引擎探测: CPU=[{tools.CpuEngineLabel}], GPU=[{tools.GpuEngineLabel}], FurMark={tools.FurMarkFound} ({tools.FurMarkExePath ?? "无"}), Winget={tools.WingetAvailable}");
        if (!tools.FurMarkFound)
            warnings.Add("未检测到 FurMark 2，建议点击右上角「安装 FurMark 2」以确保显卡满载 TDP 烤机。");

        // Always use direct LHM+PawnIO+ADLX hardware discovery (100% out-of-the-box even without any existing userConfig.json!).
        // Existing FanControl config is used strictly as optional naming/export template.
        if (_backend != null)
        {
            _backend.Dispose();
            _backend = null;
        }

        var lhmBackend = new LhmHardwareBackend(_fcBaseConfig, _log);
        _backend = lhmBackend;
        await _backend.InitializeAsync();
        _backend.SampleTelemetry();
        RestoreSavedFanPlacements(_backend.GetFans());

        return new SystemCheckReport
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
            RecommendedBackend = ControlBackendMode.DirectLhm,
            ActiveBackend = ControlBackendMode.DirectLhm,
            Fans = _backend.GetFans().ToList(),
            TempSensors = _backend.GetTempSensors().ToList(),
            AudioDevices = WasapiAudioSource.ListCaptureDevices(),
            Warnings = warnings,
            AdlxActive = lhmBackend.IsAdlxActive,
            FurMarkFound = tools.FurMarkFound,
            FurMarkPath = tools.FurMarkExePath,
            CpuStressEngine = tools.CpuEngineLabel,
            GpuStressEngine = tools.GpuEngineLabel,
            WingetAvailable = tools.WingetAvailable
        };
    }

    private void RestoreSavedFanPlacements(IReadOnlyList<FanControlChannel> fans)
    {
        var savedMap = _currentProfile?.FanAcoustics?
            .Where(a => a.Placement != FanPlacement.Unassigned)
            .ToDictionary(a => a.FanId, a => a.Placement, StringComparer.OrdinalIgnoreCase);

        foreach (var fan in fans)
        {
            if (fan.Role == FanRole.GpuFan) { fan.Placement = FanPlacement.Gpu; continue; }
            if (fan.Role == FanRole.Pump) { fan.Placement = FanPlacement.Pump; continue; }

            if (savedMap != null && savedMap.TryGetValue(fan.Id, out var savedPl))
            {
                fan.Placement = savedPl;
                continue;
            }

            if (fan.Placement == FanPlacement.Unassigned && !string.IsNullOrEmpty(fan.Name))
            {
                if (fan.Name.Contains("[顶部]") || fan.Name.Contains("顶部")) fan.Placement = FanPlacement.Top;
                else if (fan.Name.Contains("[背部]") || fan.Name.Contains("背部")) fan.Placement = FanPlacement.Rear;
                else if (fan.Name.Contains("[前部]") || fan.Name.Contains("前部")) fan.Placement = FanPlacement.Front;
                else if (fan.Name.Contains("[底部]") || fan.Name.Contains("底部")) fan.Placement = FanPlacement.Bottom;
            }
        }
    }

    private async Task<object> HandleInstallFurMarkAsync()
    {
        var (success, message, installedExe) = await ExternalStressDiscovery.InstallFurMarkViaWingetAsync(_log);
        _gpuStress.RefreshToolPath(installedExe);
        if (!success)
            throw new InvalidOperationException(message);
        return new { installed = true, path = installedExe, message };
    }

    private object HandleRelaunchAsAdmin()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) throw new InvalidOperationException("无法获取当前程序路径。");
        _log.Info("App", "正在以管理员权限重启...");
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
            if (locked && fan.Role == FanRole.Pump) fan.Placement = FanPlacement.Pump;
            _log.Info("Hardware", $"通道 [{fan.Name}] 锁定状态更新为: {locked}");
        }
        return new { fanId, isLocked = locked, name = fan?.Name ?? fanId };
    }

    private object HandleSetFanPlacement(JsonElement payload)
    {
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化。");
        var fanId = payload.GetProperty("fanId").GetString() ?? "";
        var placeStr = payload.GetProperty("placement").GetString() ?? "Unassigned";
        var placement = Enum.TryParse<FanPlacement>(placeStr, true, out var p) ? p : FanPlacement.Unassigned;

        CalibrationOrchestrator.ApplyUserPlacements(
            _backend,
            _currentProfile,
            new Dictionary<string, FanPlacement> { [fanId] = placement },
            _log);

        // If Stage 3-1 is paused waiting for this fan's placement, immediately resume sweeping the next fan!
        if (placement != FanPlacement.Unassigned)
        {
            _activeOrchestrator?.NotifyFanPlaced(fanId);
            _onClearAttention?.Invoke();
        }

        if (_currentProfile != null)
            ProfileStorage.SaveCheckpoint(_currentProfile);

        var updatedFan = _backend.GetFans().FirstOrDefault(f => f.Id.Equals(fanId, StringComparison.OrdinalIgnoreCase));
        return new
        {
            fanId,
            placement,
            fan = updatedFan,
            fans = _backend.GetFans(),
            profile = _currentProfile
        };
    }

    private async Task<object> HandleStartPumpLocatorAsync()
    {
        if (_isCalibrating) throw new InvalidOperationException("当前正在测算中，请先停止测算。");
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化。");
        if (!FanControlDiscovery.IsAdministrator())
            throw new InvalidOperationException("水泵自动轮测需要管理员权限，请先点击「管理员重启」。");

        _pumpCts?.Cancel();
        _pumpCts?.Dispose();
        _pumpCts = new CancellationTokenSource();
        var ct = _pumpCts.Token;

        bool pausedFc = await PauseFanControlIfRunningAsync();
        _isCalibrating = true;

        _ = Task.Run(async () =>
        {
            try
            {
                var orch = new CalibrationOrchestrator(_backend, _activeAudio, _cpuStress, _gpuStress, logger: _log);
                orch.PumpLocatorProgressUpdated += ev => PushEvent("pumpLocatorProgress", ev);
                var suspected = await orch.RunPumpLocatorGuideAsync(ct);
                PushEvent("pumpLocatorCompleted", new { cancelled = false, suspectedPumpIds = suspected, fans = _backend.GetFans() });
            }
            catch (OperationCanceledException)
            {
                PushEvent("pumpLocatorCompleted", new { cancelled = true, suspectedPumpIds = Array.Empty<string>(), fans = _backend.GetFans() });
            }
            catch (Exception ex)
            {
                _log.Error("PumpLocator", "水泵自动轮测异常", ex);
                PushEvent("pumpLocatorCompleted", new { cancelled = true, error = ex.Message, fans = _backend.GetFans() });
            }
            finally
            {
                _isCalibrating = false;
                if (pausedFc) ResumeFanControlIfPaused();
            }
        });

        return new { started = true };
    }

    private object HandleStopPumpLocator()
    {
        try { _pumpCts?.Cancel(); } catch { }
        return new { stopped = true };
    }

    private async Task<object> HandleEnterPumpLocatorSessionAsync()
    {
        if (_isCalibrating || _backend == null || !FanControlDiscovery.IsAdministrator())
            return new { active = false };

        await _pumpSessionGate.WaitAsync();
        try
        {
            if (!_pumpLocatorSessionActive)
            {
                _pausedFanControlForPumpSession = await PauseFanControlIfRunningAsync();
                var orch = new CalibrationOrchestrator(_backend, _activeAudio, _cpuStress, _gpuStress, logger: _log);
                await orch.PinQuietFloorForPumpLocatorAsync(CancellationToken.None);
                _pumpLocatorSessionActive = true;
            }
            return new { active = true, pausedFanControl = _pausedFanControlForPumpSession };
        }
        finally
        {
            _pumpSessionGate.Release();
        }
    }

    private async Task<object> HandleLeavePumpLocatorSessionAsync()
    {
        try { _pumpCts?.Cancel(); } catch { }
        await _pumpSessionGate.WaitAsync();
        try
        {
            if (!_pumpLocatorSessionActive) return new { active = false };
            _pumpLocatorSessionActive = false;
            if (!_isCalibrating && _backend != null)
            {
                try { await _backend.RestoreDefaultsAsync(); } catch { }
            }
            if (_pausedFanControlForPumpSession)
            {
                _pausedFanControlForPumpSession = false;
                ResumeFanControlIfPaused();
            }
            return new { active = false };
        }
        finally
        {
            _pumpSessionGate.Release();
        }
    }

    private async Task<object> HandlePulseFanChannelAsync(JsonElement payload)
    {
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化。");
        if (!FanControlDiscovery.IsAdministrator())
            throw new InvalidOperationException("吹风测试需要管理员权限，请先点击「管理员重启」。");

        var fanId = payload.GetProperty("fanId").GetString() ?? "";
        float highPct = payload.TryGetProperty("highPct", out var hEl) ? (float)hEl.GetDouble() : 100f;
        float lowPct = payload.TryGetProperty("lowPct", out var lEl) ? (float)lEl.GetDouble() : -1f;
        int holdMs = payload.TryGetProperty("holdMs", out var mEl) ? mEl.GetInt32() : 10000;
        bool duringStage1Pause = _activeOrchestrator != null;

        // Cancel any previously running pulse BEFORE waiting on the gate so clicks are crisp and strictly serialized!
        try { _pumpCts?.Cancel(); } catch { }

        await _pumpSessionGate.WaitAsync();
        bool pausedFcHere = false;
        bool prevCal = _isCalibrating;
        try
        {
            _pumpCts?.Dispose();
            _pumpCts = new CancellationTokenSource();
            var ct = _pumpCts.Token;

            // Guaranteed: if enterPumpLocatorSession was closing FanControl, it has ALREADY finished and pinned quiet floor!
            pausedFcHere = !duringStage1Pause && !_pumpLocatorSessionActive && await PauseFanControlIfRunningAsync();
            bool keepQuietAfter = duringStage1Pause || _pumpLocatorSessionActive;
            if (!duringStage1Pause) _isCalibrating = true;

            var orch = _activeOrchestrator ?? new CalibrationOrchestrator(_backend, _activeAudio, _cpuStress, _gpuStress, logger: _log);
            void OnProgress(PumpLocatorProgressEvent ev) => PushEvent("pumpLocatorProgress", ev);
            orch.PumpLocatorProgressUpdated += OnProgress;
            try
            {
                await orch.PulseSingleFanAsync(fanId, highPct, lowPct, holdMs, keepLowAfter: keepQuietAfter, ct);
            }
            finally
            {
                orch.PumpLocatorProgressUpdated -= OnProgress;
            }
            return new { ok = true, cancelled = false, fanId };
        }
        catch (OperationCanceledException)
        {
            return new { ok = false, cancelled = true, fanId };
        }
        finally
        {
            if (!duringStage1Pause)
            {
                _isCalibrating = prevCal;
                if (pausedFcHere) ResumeFanControlIfPaused();
            }
            _pumpSessionGate.Release();
        }
    }

    private async Task<object> HandleHoldFanFullSpeedAsync(JsonElement payload)
    {
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化。");
        if (!FanControlDiscovery.IsAdministrator())
            throw new InvalidOperationException("需要管理员权限才能控制风扇转速。");

        var fanId = payload.GetProperty("fanId").GetString() ?? "";
        var orch = _activeOrchestrator ?? new CalibrationOrchestrator(_backend, _activeAudio, _cpuStress, _gpuStress, logger: _log);
        await orch.HoldSingleFanAtFullSpeedAsync(fanId, CancellationToken.None);
        return new { holding = true, fanId };
    }

    private object HandleConfirmPumpChannel(JsonElement payload)
    {
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化。");
        try { _pumpCts?.Cancel(); } catch { }

        bool externalPump = payload.TryGetProperty("externalPump", out var extEl) && extEl.GetBoolean();
        if (externalPump)
        {
            _externalPumpConfirmed = true;
            _log.Info("PumpLocator", "用户确认水泵直连电源或非主板调速，已放行水泵安全门禁");
            return new { confirmed = true, externalPump = true, fans = _backend.GetFans() };
        }

        var fanId = payload.GetProperty("fanId").GetString() ?? "";
        var allFans = _backend.GetFans();
        var target = allFans.FirstOrDefault(f => f.Id.Equals(fanId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("未找到指定的风扇通道。");

        // Release any previously auto-marked pump if user picks a different channel
        foreach (var prev in allFans.Where(f => f.Role == FanRole.Pump && !f.Id.Equals(fanId, StringComparison.OrdinalIgnoreCase)))
        {
            prev.Role = FanRole.CaseOrRadiator;
            prev.Placement = FanPlacement.Unassigned;
            prev.IsLocked = false;
            prev.LockReason = null;
        }

        CalibrationOrchestrator.ApplyUserPlacements(
            _backend,
            _currentProfile,
            new Dictionary<string, FanPlacement> { [fanId] = FanPlacement.Pump },
            _log);

        _externalPumpConfirmed = false;
        _log.Info("PumpLocator", $"用户已确认并锁定水泵通道: [{target.Name}] (100% 恒速保护)");
        return new { confirmed = true, externalPump = false, fanId, name = target.Name, fans = _backend.GetFans() };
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
            _log.Info("Audio", $"已开启本机 WASAPI 麦克风: {src.SourceName}");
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
            _log.Info("Audio", $"本地局域网 HTTPS 服务已启动: {_localHttps.BaseUrl}");
            return new
            {
                mode,
                url = _localHttps.BaseUrl,
                certUrl = $"{_localHttps.BaseUrl}/cert.crt",
                qrSvg = LocalHttpsServer.GenerateQrSvg(_localHttps.BaseUrl),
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
                _log.Info("Audio", $"已生成手机扫码会话: Room={roomId}, Url={fullUrl}");
            }

            return new { mode, roomId, url = fullUrl, qrSvg };
        }

        _localHttps?.Stop();
        _log.Info("Audio", "已切换为无麦克风转速估算模式");
        return new { mode = "none", sourceName = "无麦克风估算", connected = false };
    }

    private object HandlePushMobileAudio(JsonElement payload)
    {
        if (payload.TryGetProperty("annoyed", out var ann) && ann.GetBoolean())
        {
            return new { ok = true };
        }

        double dbfsA = payload.TryGetProperty("dbfsA", out var a) ? a.GetDouble() : -70;
        double raw = payload.TryGetProperty("rawDbfs", out var r) ? r.GetDouble() : dbfsA;
        double peakHz = payload.TryGetProperty("peakHz", out var p) ? p.GetDouble() : 0;
        double tonality = payload.TryGetProperty("tonalityDb", out var t) ? t.GetDouble() : 0;
        string? transport = payload.TryGetProperty("transport", out var tr) ? tr.GetString() : "WebRTC";

        _mobileAudio.PushSample(dbfsA, raw, peakHz, tonality, $"手机 ({transport})");
        return new { ok = true };
    }

    private async Task<PreflightAudioResult> HandlePreflightAudioAsync()
    {
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化，请先在第 1 步完成扫描。");
        if (!FanControlDiscovery.IsAdministrator())
            throw new InvalidOperationException("请先点击左下角「管理员重启」，才能下发风扇转速执行收音校验。");

        bool pausedFc = await PauseFanControlIfRunningAsync();
        _isCalibrating = true;
        try
        {
            var orch = new CalibrationOrchestrator(_backend, _activeAudio, _cpuStress, _gpuStress, logger: _log);
            orch.ProgressUpdated += ev => PushEvent("preflightProgress", ev);
            return await orch.RunPreflightAudioCheckAsync(CancellationToken.None);
        }
        finally
        {
            _isCalibrating = false;
            if (pausedFc) ResumeFanControlIfPaused();
        }
    }

    private async Task<object> HandleRunStageAsync(int stageIndex, JsonElement payload)
    {
        if (_isCalibrating) throw new InvalidOperationException("当前正在执行测算阶段，请等待完成或点击急停。");
        if (_backend == null) throw new InvalidOperationException("硬件后端未初始化，请先在第 1 步完成扫描。");
        if (!FanControlDiscovery.IsAdministrator())
            throw new InvalidOperationException("真实硬件控速与测算需要管理员权限，请先点击左下角「管理员重启」。");

        if (stageIndex == 1 && (_activeAudio == null || !_activeAudio.IsConnected))
            throw new InvalidOperationException("当前未连接有效收音设备，请先在第 2 步连接手机或电脑麦克风。");

        if (stageIndex == 2 && (_currentProfile == null || _currentProfile.CompletedStage < 1))
            throw new InvalidOperationException("请先完成阶段 3-1（声学扫频与定位），再进入烤机散热测算。");

        if (stageIndex == 3 && (_currentProfile == null || _currentProfile.CompletedStage < 2))
            throw new InvalidOperationException("请先完成阶段 3-2（满载烤机与散热掉频），再进入瞬态波动测绘。");

        var speedStr = payload.TryGetProperty("speedMode", out var sEl) ? sEl.GetString() : "Standard";
        var speedMode = Enum.TryParse<CalibrationSpeedMode>(speedStr, true, out var parsed)
            ? parsed
            : (_currentProfile?.SpeedMode ?? CalibrationSpeedMode.Standard);

        var coolingType = payload.TryGetProperty("coolingType", out var ctEl) && !string.IsNullOrWhiteSpace(ctEl.GetString())
            ? ctEl.GetString()!
            : (_currentProfile?.CoolingType ?? "water");
        bool externalPump = _externalPumpConfirmed || (payload.TryGetProperty("externalPump", out var epEl) && epEl.GetBoolean());

        if (stageIndex == 1 && string.Equals(coolingType, "water", StringComparison.OrdinalIgnoreCase) && !externalPump)
        {
            bool hasPump = _backend.GetFans().Any(f => !f.IsHidden && (f.Role == FanRole.Pump || f.Placement == FanPlacement.Pump));
            if (!hasPump)
                throw new InvalidOperationException("水冷散热模式必须先定位并锁定水泵通道，避免扫频降速导致 CPU 过热。请点击「定位水泵」完成确认。");
        }

        // Apply any pending user drag-and-drop placements before Stage 2 or 3
        if (payload.TryGetProperty("placements", out var plEl) && plEl.ValueKind == JsonValueKind.Object)
        {
            var map = new Dictionary<string, FanPlacement>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in plEl.EnumerateObject())
            {
                if (Enum.TryParse<FanPlacement>(prop.Value.GetString(), true, out var pl))
                    map[prop.Name] = pl;
            }
            if (map.Count > 0)
                CalibrationOrchestrator.ApplyUserPlacements(_backend, _currentProfile, map, _log);
        }

        _gpuStress.RefreshToolPath();
        _cpuStress.RefreshToolPath();
        _log.Info("Calibration", $"准备启动阶段 3-{stageIndex} (模式={speedMode}): CPU引擎=[{_cpuStress.Name}], GPU引擎=[{_gpuStress.Name}], FurMark就绪={_gpuStress.UsingFurMark}");

        _pausedFanControlForCalibration = await PauseFanControlIfRunningAsync();

        _isCalibrating = true;
        _calCts = new CancellationTokenSource();
        var ct = _calCts.Token;

        _activeOrchestrator = new CalibrationOrchestrator(_backend, _activeAudio, _cpuStress, _gpuStress, logger: _log);
        _activeOrchestrator.ProgressUpdated += ev => PushEvent("calibrationProgress", ev);
        _activeOrchestrator.AttentionRequested += (title, body) => _onNotifyAttention?.Invoke(title, body);
        _activeOrchestrator.PlacementPromptRequested += ev =>
        {
            PushEvent("awaitFanPlacement", ev);
            _onNotifyAttention?.Invoke("请定位风扇", $"已完成 {ev.FanName} 扫频，请将其拖入左侧机箱对应位置以继续。");
        };

        _ = Task.Run(async () =>
        {
            try
            {
                if (stageIndex == 1)
                {
                    var profile = await _activeOrchestrator.RunStage1AcousticSweepAsync(speedMode, _fcInstall.ActiveConfigPath, ct, coolingType);
                    _currentProfile = profile;
                    ProfileStorage.SaveCheckpoint(profile);
                    PushEvent("stageCompleted", new
                    {
                        stage = 1,
                        profile,
                        fans = _backend.GetFans()
                    });
                }
                else if (stageIndex == 2)
                {
                    _currentProfile!.SpeedMode = speedMode;
                    _currentProfile.CoolingType = coolingType;
                    await _activeOrchestrator.RunStage2ThermalIdAsync(_currentProfile, ct);
                    ProfileStorage.SaveCheckpoint(_currentProfile);
                    PushEvent("stageCompleted", new
                    {
                        stage = 2,
                        profile = _currentProfile,
                        fans = _backend.GetFans()
                    });
                }
                else
                {
                    await _activeOrchestrator.RunStage3TransientAsync(_currentProfile!, ct);
                    ProfileStorage.SaveProfile(_currentProfile!);
                    var balanced = _solver.Solve(_currentProfile!, OptimizationPreferences.ForPreset(PresetMode.Balanced));
                    PushEvent("stageCompleted", new
                    {
                        stage = 3,
                        profile = _currentProfile,
                        fans = _backend.GetFans(),
                        defaultResult = balanced
                    });
                }
            }
            catch (OperationCanceledException)
            {
                _log.Warn("Calibration", $"用户中止了阶段 3-{stageIndex}");
                PushEvent("calibrationAborted", new { stage = stageIndex, reason = "已停止测算，负载已终止且风扇已恢复默认控制。" });
            }
            catch (Exception ex)
            {
                _log.Error("Calibration", $"阶段 3-{stageIndex} 异常终止", ex);
                PushEvent("calibrationAborted", new { stage = stageIndex, reason = $"阶段 3-{stageIndex} 中止：{ex.Message}" });
            }
            finally
            {
                _isCalibrating = false;
                _activeOrchestrator = null;
                _calCts?.Dispose();
                _calCts = null;

                if (_pausedFanControlForCalibration)
                {
                    ResumeFanControlIfPaused();
                    _pausedFanControlForCalibration = false;
                }
            }
        });

        return new { started = true, stage = stageIndex, pausedFanControl = _pausedFanControlForCalibration };
    }

    private async Task<bool> PauseFanControlIfRunningAsync()
    {
        bool running = Process.GetProcessesByName("FanControl").Length > 0;
        if (!running || !_fcInstall.Found || string.IsNullOrEmpty(_fcInstall.ExePath))
            return false;

        _log.Info("FanControl", "检测到 FanControl 正在运行，测算前先安全暂停以避免 PawnIO/SuperIO 总线冲突...");
        FanControlDiscovery.ExitFanControlCli(_fcInstall.ExePath, 3000);

        for (int i = 0; i < 15; i++)
        {
            if (Process.GetProcessesByName("FanControl").Length == 0)
            {
                _log.Info("FanControl", "FanControl 已安全退出，总线独占就绪。");
                await Task.Delay(350);
                return true;
            }
            await Task.Delay(200);
        }

        // Fallback: try gentle CloseMainWindow when CLI -e did not terminate it
        foreach (var p in Process.GetProcessesByName("FanControl"))
        {
            try { p.CloseMainWindow(); } catch { }
        }
        await Task.Delay(800);
        if (Process.GetProcessesByName("FanControl").Length == 0)
        {
            await Task.Delay(350);
            _log.Info("FanControl", "FanControl 已通过窗口关闭指令退出，总线独占就绪。");
            return true;
        }

        _log.Warn("FanControl", "FanControl 未在 4 秒内退出，将继续运行（如遇转速抢占请先手动托盘退出 FanControl）。");
        return false;
    }

    private void ResumeFanControlIfPaused()
    {
        if (!_fcInstall.Found || string.IsNullOrEmpty(_fcInstall.ExePath)) return;
        try
        {
            _log.Info("FanControl", "正在重新拉起 FanControl 恢复日常控速...");
            Process.Start(new ProcessStartInfo
            {
                FileName = _fcInstall.ExePath,
                Arguments = "-m",
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(_fcInstall.ExePath) ?? ""
            });
        }
        catch (Exception ex)
        {
            _log.Warn("FanControl", $"自动恢复 FanControl 失败: {ex.Message}");
        }
    }

    private object HandleStopCalibration()
    {
        _log.Warn("Calibration", "收到用户急停指令");
        RequestEmergencyStop();
        return new { stopped = true };
    }

    private object HandleMarkAnnoyed()
    {
        _activeOrchestrator?.RecordUserAnnoyanceMark();
        return new { ok = true };
    }

    private object GetSavedProfileSummary()
    {
        if (_currentProfile == null) return new { hasProfile = false };
        var balanced = _currentProfile.CompletedStage >= 3
            ? _solver.Solve(_currentProfile, OptimizationPreferences.ForPreset(PresetMode.Balanced))
            : null;
        return new
        {
            hasProfile = _currentProfile.CompletedStage >= 3,
            completedStage = _currentProfile.CompletedStage,
            profile = _currentProfile,
            defaultResult = balanced
        };
    }

    private OptimizationResult HandleSolveCurves(JsonElement payload)
    {
        if (_currentProfile == null)
            throw new InvalidOperationException("尚无标定档案，请先完成一次全自动测算。");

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

        string outDir = !string.IsNullOrEmpty(_fcInstall.ConfigDir)
            ? _fcInstall.ConfigDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoFanTuner_Exports");

        string? baseCfg = _currentProfile.FanControlBaseConfigPath ?? _fcInstall.ActiveConfigPath;

        ExportBundleResult res;
        try
        {
            res = _exporter.ExportPresetBundle(_currentProfile, bundle, outDir, baseCfg);
        }
        catch (UnauthorizedAccessException)
        {
            var fallbackDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AutoFanTuner_Exports");
            res = _exporter.ExportPresetBundle(_currentProfile, bundle, fallbackDir, baseCfg);
            res.Message = $"无管理员权限写入 Program Files，已导出至：{fallbackDir}";
            _log.Warn("Export", res.Message);
            return res;
        }

        _log.Info("Export", $"导出完成: Dir={res.OutputDirectory}, Files={string.Join(", ", res.ExportedFiles.Values.Select(Path.GetFileName))}");
        if (!string.IsNullOrEmpty(res.BackupPath))
            _lastBackupPath = res.BackupPath;

        if (!string.IsNullOrWhiteSpace(activatePreset) &&
            _fcInstall.Found &&
            !string.IsNullOrEmpty(_fcInstall.ExePath) &&
            res.ExportedFiles.TryGetValue(activatePreset, out var targetFile))
        {
            bool switched = FanControlDiscovery.SwitchConfigCli(_fcInstall.ExePath, Path.GetFileName(targetFile));
            _log.Info("Export", $"FanControl 切换配置 [{Path.GetFileName(targetFile)}] -> {switched}");
            res.Message = switched
                ? $"已导出 3 套预设到 {res.OutputDirectory}，并已切换启用 {Path.GetFileName(targetFile)}。"
                : $"已导出 3 套预设到 {res.OutputDirectory}，请在 FanControl 中加载 {Path.GetFileName(targetFile)}。";
        }

        return res;
    }

    private object HandleRestoreBackup()
    {
        if (string.IsNullOrEmpty(_lastBackupPath) || !File.Exists(_lastBackupPath))
            throw new InvalidOperationException("当前会话尚未生成可还原的备份文件。");

        if (!string.IsNullOrEmpty(_fcInstall.ActiveConfigPath))
        {
            File.Copy(_lastBackupPath, _fcInstall.ActiveConfigPath, overwrite: true);
            if (!string.IsNullOrEmpty(_fcInstall.ExePath))
                FanControlDiscovery.SwitchConfigCli(_fcInstall.ExePath, Path.GetFileName(_fcInstall.ActiveConfigPath));
        }

        _log.Info("Export", $"已还原备份: {_lastBackupPath}");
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

    private object HandleGetLogs() => new
    {
        logFile = _log.CurrentLogFile,
        logDir = _log.LogDirectory,
        entries = _log.GetRecentEntries()
    };

    private object HandleClearLogs()
    {
        _log.ClearRecent();
        return new { cleared = true };
    }

    private object HandleOpenLogFolder()
    {
        Directory.CreateDirectory(_log.LogDirectory);
        Process.Start(new ProcessStartInfo { FileName = _log.LogDirectory, UseShellExecute = true });
        return new { opened = true, path = _log.LogDirectory };
    }

    private void PollLiveTelemetry()
    {
        if (_isCalibrating || _backend == null || !_backend.IsInitialized) return;
        if (Interlocked.CompareExchange(ref _pollingBusy, 1, 0) != 0) return;
        try
        {
            var snap = _backend.SampleTelemetry();
            if (_activeAudio != null && _activeAudio.IsConnected)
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
                audioConnected = _activeAudio?.IsConnected == true,
                audioSource = _activeAudio?.SourceName ?? "未连接"
            });
        }
        catch (Exception ex)
        {
            _log.Warn("Telemetry", $"轮询异常: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _pollingBusy, 0);
        }
    }

    private void OnAudioSample(AudioSample sample) => PushEvent("audioMeter", sample);
    private void OnLogEntry(LogEntry entry) => PushEvent("logEntry", entry);

    public void RequestEmergencyStop()
    {
        _onClearAttention?.Invoke();
        try { _pumpCts?.Cancel(); } catch { }
        try { _calCts?.Cancel(); } catch { }
        _cpuStress.Stop();
        _gpuStress.Stop();
        try { _backend?.RestoreDefaultsAsync().GetAwaiter().GetResult(); } catch { }
    }

    public void EmergencyShutdown() => RequestEmergencyStop();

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
        _log.EntryLogged -= OnLogEntry;
        _livePollTimer?.Dispose();
        RequestEmergencyStop();
        _cpuStress.Dispose();
        _gpuStress.Dispose();
        _localHttps?.Dispose();
        if (_activeAudio is WasapiAudioSource w) w.Dispose();
        _backend?.Dispose();
        if (_pausedFanControlForCalibration || _pausedFanControlForPumpSession)
        {
            _pausedFanControlForCalibration = false;
            _pausedFanControlForPumpSession = false;
            ResumeFanControlIfPaused();
        }
    }
}
