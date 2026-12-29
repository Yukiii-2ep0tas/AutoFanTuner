# GitHub Copilot Instructions for AutoFan Tuner

Read and follow [AGENTS.md](../AGENTS.md) as the canonical engineering reference for this repository.

## Quick Rules Checklist
- **Verify every change** with:
  1. `dotnet build AutoFanTuner.sln -c Release`
  2. `dotnet test AutoFanTuner.sln -c Release --no-build`
  3. `pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/check-ui-redlines.ps1`
- **Hardware safety**: Never lower locked water pump (`FanRole.Pump` / `FanPlacement.Pump`) below `100%`; never disable `SafetyWatchdog`; never export `0%` graph curve points; preserve isolated single-fan blow commands and `_pumpSessionGate` serialization in `WebViewBridge.cs`.
- **Vendor isolation**: Never break `AmdAdlxController.cs` when adding Intel CPU or NVIDIA GPU support. Prefer clean vendor abstraction + unit tests + FanControl v262 identifier verification.
- **UI redlines (`src/AutoFanTuner.App/wwwroot/`)**: Strict Material 3 Light palette (White, Black/Grey, Google Blue only), zero emojis, never use `占空比` or `试转`, never concatenate multi-metric values with `·` or `/`.
