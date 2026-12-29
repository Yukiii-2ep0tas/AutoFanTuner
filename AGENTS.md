# AGENTS.md — AI Coding Agent Guide for AutoFan Tuner

This file is the canonical technical reference for AI coding agents (Antigravity, Codex, Claude Code, Cursor, GitHub Copilot, etc.) working on **AutoFan Tuner**. Read this before editing any code, UI, test, or workflow.

---

## 1. Project Overview

**AutoFan Tuner** is a lightweight Windows 10/11 x64 desktop utility (`.NET 8` + `WPF` + system `Edge WebView2`) that measures a PC's real acoustic, thermal, power, and CPU throughput behavior via a smartphone or PC microphone, then solves and exports **FanControl v262** JSON configurations (`AutoFan_Quiet.json`, `AutoFan_Balanced.json`, `AutoFan_Performance.json`) plus `AutoFan_Curves_Summary.csv`.

- Target runtime: `net8.0-windows` (x64, framework-dependent publish `< 15 MB`)
- Primary user language: Simplified Chinese (`zh-CN`) for UI copy and user-facing docs; English or concise Chinese for code comments and tests.
- Current hardware verification status:
  - Verified on real hardware: **AMD Ryzen CPU (PBO)**, **AMD Radeon RX 9000 (native `amdadlx64.dll` ADLX)**, **Motherboard SuperIO (IT86xx / NCT67xx via LibreHardwareMonitor + PawnIO)**.
  - Community adaptation open: **Intel Core CPU (12th–14th Gen / Core Ultra)** and **NVIDIA GeForce GPU (NVAPI)**.

---

## 2. Repository Map

```text
auto_fan/
├── AutoFanTuner.sln
├── AGENTS.md                         # Canonical AI-agent instructions (this file)
├── CONTRIBUTING.md                   # Human contributor guide & hardware PR rules
├── README.md                         # Project overview & hardware support matrix
├── scripts/
│   └── check-ui-redlines.ps1         # Automated JS syntax + UI palette/copy/emoji guardrail
├── .github/
│   ├── copilot-instructions.md       # Short pointer to AGENTS.md for GitHub Copilot
│   ├── pull_request_template.md      # PR checklist (including hardware log/CSV evidence)
│   ├── ISSUE_TEMPLATE/               # Structured forms: hardware-support.yml, bug-report.yml
│   └── workflows/ci.yml              # Windows CI: build, test, JS & UI redline checks
├── src/
│   ├── AutoFanTuner.Core/
│   │   ├── Hardware/
│   │   │   ├── IHardwareBackend.cs         # Core hardware interface
│   │   │   ├── LhmHardwareBackend.cs       # LHM 0.9.6 + PawnIO + ADLX + Zero-RPM wake probe
│   │   │   ├── AmdAdlxController.cs        # Native C ABI P/Invoke bridge to amdadlx64.dll (AMD only)
│   │   │   ├── PumpDetector.cs             # Water pump heuristic & safety lock detection
│   │   │   └── SimulatedHardwareBackend.cs # Deterministic physics mock for tests & CI
│   │   ├── Audio/
│   │   │   ├── AudioDsp.cs                 # IEC 61672-1 A-weighting filter + Leq + BPF tonal peak
│   │   │   ├── LocalHttpsServer.cs         # LAN HTTPS + HTTP/1.1 Keep-Alive + mobile.html host
│   │   │   ├── WasapiAudioSource.cs        # Local PC microphone fallback
│   │   │   └── MobileRelayAudioSource.cs   # Optional cloud/Docker WebRTC/WSS relay receiver
│   │   ├── Stress/
│   │   │   ├── CpuStressGenerator.cs       # Bounded contractive AVX2/FMA heater + live bench score
│   │   │   ├── GpuStressGenerator.cs       # Built-in D3D11 Compute Shader heater (fallback to FurMark 2)
│   │   │   ├── ExternalStressTools.cs      # FurMark 2 CLI discovery & winget installer
│   │   │   └── SafetyWatchdog.cs           # Hard thermal cutoffs (CPU/GPU/Hotspot/VRM)
│   │   ├── Calibration/
│   │   │   ├── CalibrationOrchestrator.cs  # Stages 3-1/3-2/3-3, isolated blow test, local quiet floor
│   │   │   ├── ThermalConvergence.cs       # Exponential asymptote steady-state detector
│   │   │   └── ProfileStorage.cs           # Local profile persistence under %LOCALAPPDATA%\AutoFanTuner
│   │   ├── Optimization/
│   │   │   └── AcousticThermalSolver.cs    # White-box MIMO solver, Mix(CPU,GPU) radiator upgrade, anti-stall floor
│   │   ├── FanControl/
│   │   │   ├── FanControlDiscovery.cs      # Detects FanControl install/config, process pause/resume
│   │   │   └── FanControlExporter.cs       # Exact FanControl v262 JSON + CSV exporter + backup
│   │   ├── Logging/AppLogger.cs            # Daily file logger + ring buffer
│   │   └── Models/                         # HardwareModels.cs, CalibrationModels.cs, OptimizationModels.cs
│   └── AutoFanTuner.App/
│       ├── Bridge/WebViewBridge.cs         # JS <-> C# RPC bridge (owns _pumpSessionGate semaphore)
│       ├── MainWindow.xaml(.cs)            # WPF WebView2 host + ESC stop + taskbar flash + toast
│       └── wwwroot/                        # Material 3 Light UI (index.html, styles.css, app.js, charts.js, mobile.html)
├── tests/AutoFanTuner.Core.Tests/          # xUnit test suite (runs on headless windows-latest CI)
├── mobile-web/                             # Optional static edge phone mic page
└── relay-docker/                           # Optional Docker relay server
```

---

## 3. Exact Build, Test, and Lint Commands

Run all three checks before committing or opening a PR:

```powershell
# 1. Build entire solution (must have 0 warnings and 0 errors)
dotnet build AutoFanTuner.sln -c Release

# 2. Run full xUnit suite (runs ~1-2 min due to simulated E2E pipelines)
dotnet test AutoFanTuner.sln -c Release --no-build

# 3. Run JS syntax + UI redline lint (palette, emojis, forbidden copy)
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/check-ui-redlines.ps1
```

Publish release build (do not commit `release/`):

```powershell
dotnet publish src/AutoFanTuner.App/AutoFanTuner.App.csproj -c Release -r win-x64 --no-self-contained -o release/AutoFanTuner
```

---

## 4. Non-Negotiable Engineering Invariants

Violating any item below is a hard merge blocker.

### 4.1 Hardware & Thermal Safety
1. **Water Pump Lock**: Any channel identified as `FanRole.Pump` or `FanPlacement.Pump` MUST stay locked at `100%` during sweeps, isolated blow tests, stress runs, and FanControl JSON export. Never ramp a locked pump down.
2. **Watchdog Active**: `SafetyWatchdog` (`src/AutoFanTuner.Core/Stress/SafetyWatchdog.cs`) must remain active in every thermal stress loop. `ESC` / Stop must immediately cancel all stress generators, kill child processes (e.g. FurMark), and call `RestoreDefaultsAsync()`.
3. **Anti-Stall Floor**: All non-pump exported FanControl curves MUST enforce a non-zero anti-stall floor (`ResolveAntiStallFloor` in `FanControlExporter.cs`), with `MinimumPercent > SelectedStart > SelectedStop`, and zero `0%` graph points.
4. **Isolated Single-Fan Blow Test**: `CalibrationOrchestrator.BuildIsolatedSingleFanCommands` MUST drive the target fan to `100%`, pin unlocked non-target motherboard fans to `20%`, pin GPU fans to `0%`, and keep locked pumps at `100%`. In `WebViewBridge.cs`, all Pump Locator session and blow RPCs MUST remain serialized by `_pumpSessionGate` so session initialization never overwrites an active `100%` blow command.
5. **FanControl Co-Existence**: Pause running `FanControl.exe` before hardware probing/calibration to avoid SuperIO/PawnIO bus contention, resume on completion/crash, and always back up existing configs before writing JSON.

### 4.2 Desktop UI & Copy Redlines (`src/AutoFanTuner.App/wwwroot/`)
1. **Material 3 Light Palette ONLY**: Allowed colors are strictly White / Cool-White surfaces, Near-Black / Neutral Grey ink, and Google M3 Blue accent (`#0b57d0`, `#1a73e8`, `#0842a0`, `#041e49`, `#8ab4f8`, `#c2d7fb`, `#d3e3fd`, `#e8f0fe`, `#edf2fc`). Do NOT add green, red, yellow, orange, purple, or dark themes.
2. **Zero Emojis**: Never insert Unicode emojis in UI files, `README.md`, `CONTRIBUTING.md`, `AGENTS.md`, or GitHub templates. Use Lucide SVG icons (`wwwroot/vendor/lucide.min.js`) in UI.
3. **Forbidden UI Copy**:
   - Never use `占空比` in UI (use `转速` or `%`).
   - Never use `试转` in UI (use `吹一下`).
   - Do not re-introduce certificate (`证书`) instructions or cloud relay tabs on desktop Step 2.
4. **No Multi-Metric Concatenation**: Do not cram multiple live metrics into a single line separated by `·` or `/`; display distinct metrics in separate KPI cards or cells. Keep `AcousticThermalSolver` `Explanation` strings free of `·` and `/`.

### 4.3 Audio & Calibration Physics
- Preserve IEC 61672-1 A-weighting (`Q_dB = 20 * log10(Q_linear)` in Web Audio BiquadFilterNode + 1 kHz gain normalization) and continuous `4096`-sample $L_{\text{eq}}$ integration across `mobile.html`, `mobile-web/mic.js`, and `AudioDsp.cs`.
- Never replace per-fan independent local quiet floors with a single global quiet floor (smartphone OS AGC drifts across minutes).
- Never feed stale/disconnected audio timestamps into acoustic points; keep freshness checks and monotonic smoothing intact.

---

## 5. Guide for Intel CPU & NVIDIA GPU Adaptation PRs

When adding Intel or NVIDIA hardware support, follow these exact boundaries:

### 5.1 Isolation Rule
- **Do NOT modify `AmdAdlxController.cs`** when implementing NVIDIA or Intel features.
- Before adding vendor-specific GPU control (e.g., NVAPI or Intel IGCL), extract a minimal vendor interface (e.g., `IGpuFanController`) so `LhmHardwareBackend.cs` dispatches cleanly per GPU vendor without coupling AMD and NVIDIA code paths.

### 5.2 NVIDIA GPU Checklist
- **Multi-fan channels**: RTX cards commonly expose 2–3 independent fan controllers (`GPU Fan #1`, `#2`, `#3`). Ensure `LhmHardwareBackend.cs` discovers and pairs each `/control/N` with its exact `/fan/N` sensor without dropping secondary channels or mis-mapping `FanControlId`.
- **Hardware minimum & Zero-RPM**: Most NVIDIA VBIOSes clamp manual PWM below `30%` or enter Zero-RPM hysteresis. Verify `StartPercent`, `StopPercent`, and `MinEffectivePercent` detection during Stage 3-1 and anti-stall floor handling in `FanControlExporter.cs`.
- **FanControl v262 identifiers**: Confirm exported `Identifier` and `PairedFanSensor.Identifier` match FanControl v262's real NVIDIA paths (e.g., `/gpu-nvidia/0/control/0`, `/gpu-nvidia/0/fan/0`, `/gpu-nvidia/0/temperature/0`) so FanControl loads the JSON without missing-sensor warnings.
- **Telemetry**: Verify `GpuTempC`, `GpuHotspotC`, `GpuPowerW`, `GpuClockMhz`, and `PerfCap` thermal throttle flags read accurately under FurMark 2 / D3D11 stress.

### 5.3 Intel CPU Checklist
- **TJMax & Watchdog**: Intel 13th/14th-gen and Core Ultra CPUs routinely operate up to `100°C`–`105°C` TJMax under AVX2 stress. Make `SafetyLimits.MaxCpuTempC` TJMax-aware or vendor-configurable without raising AMD Ryzen's `100°C` default guard.
- **Hybrid P-Core / E-Core Clocks**: `_cpuClockSensors` in `LhmHardwareBackend.cs` aggregates CPU clocks; ensure E-Cores do not dilute P-Core boost throttle detection, and verify `CpuBenchNormalized` still reflects real thermal throughput loss.
- **PL2 -> PL1 Power Decay**: Intel CPUs drop from short-term PL2 to sustained PL1 after Tau (typically 28–56s). Ensure Stage 3-2 single-CPU and dual-load soak windows measure steady-state PL1 (or normalize via thermal resistance $R = \Delta T / P$) rather than comparing PL2 against PL1.
- **Primary CPU Sensor**: Verify `LhmHardwareBackend` selects `CPU Package` (or `Core Max`) and maps its `FanControlId` cleanly to FanControl v262 (`/intelcpu/0/temperature/...`).

### 5.4 Required Evidence for Hardware PRs
1. Add deterministic unit tests in `tests/AutoFanTuner.Core.Tests/` (using `SimulatedHardwareBackend` or synthetic `CalibrationProfile` fixtures) covering the new vendor identifiers, watchdog thresholds, and FanControl v262 JSON export.
2. Attach sanitized real-machine logs from `%LOCALAPPDATA%\AutoFanTuner\logs\autofan_*.log`, `latest_profile.json`, and exported `AutoFan_Curves_Summary.csv` in the PR description.

---

## 6. Git & Release Hygiene

- Use Conventional Commits: `feat(scope): ...`, `fix(scope): ...`, `test(scope): ...`, `docs(scope): ...`, `ci(scope): ...`.
- Never commit `release/`, `profiles/`, `*.log`, `*.pfx`, `*.crt`, `*.key`, or local non-code assets (such as `marketing/`).
- Never run `git push --tags`; push specific branches and release tags explicitly (e.g., `git push origin main` and `git push origin v1.0.0`).
