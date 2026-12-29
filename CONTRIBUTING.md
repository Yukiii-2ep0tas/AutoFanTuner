# 参与贡献（Contributing Guide）

欢迎参与 **AutoFan Tuner** 的开源协作。本项目目前已在 **AMD Ryzen CPU（含 PBO）+ AMD Radeon RX 9000（ADLX）+ 主板 SuperIO** 平台完成全流程实机验证，当前最欢迎社区贡献的方向是：

- **Intel CPU（12/13/14 代与 Core Ultra）实机适配与测试**
- **NVIDIA GeForce GPU（NVAPI 多扇通道与 Zero-RPM）实机适配与测试**
- **更多主板 SuperIO 芯片与传感器命名兼容性修复**
- **声学 DSP、热力学求解器与 FanControl v262 导出器改进**

> 如果你使用 AI 编程助手（Antigravity、Codex、Claude Code、Cursor、Copilot 等）协助开发，请先让它阅读仓库根目录的 [AGENTS.md](AGENTS.md)，其中包含面向 Agent 的完整架构地图、编译测试命令与工程红线。

---

## 1. 协作流程（Fork + Pull Request）

不熟悉 GitHub 协作也没关系，按以下 5 步即可完成一次标准贡献：

1. **先开 Issue 对齐方案**：准备适配新硬件或大改算法前，先在 [Issues](../../issues/new/choose) 中提交「硬件适配」或「问题反馈」，说明你的硬件型号与思路，避免重复开发。
2. **Fork 仓库到你的账号**：点击本仓库右上角 `Fork`。
3. **拉取代码并切出功能分支**（不要直接在 `main` 分支上开发）：
   ```powershell
   git clone https://github.com/<你的用户名>/AutoFanTuner.git
   cd AutoFanTuner
   git checkout -b feat/nvidia-nvapi-fan-control
   ```
4. **本地完成开发并通过全部自动化校验**（见第 3 节）。
5. **推送分支并提交 Pull Request（PR）**：
   ```powershell
   git push -u origin feat/nvidia-nvapi-fan-control
   ```
   回到 GitHub 页面点击 `Compare & pull request`，按 PR 模板如实填写实机环境与测试证据，等待 CI 自动通过与代码审核。

---

## 2. 本地开发环境

- **操作系统**：Windows 10 / 11 (x64)
- **必需工具**：
  - [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
  - [Node.js 20+](https://nodejs.org/)（用于前端与中继脚本语法检查）
  - PowerShell 7 (`pwsh`) 或 Windows PowerShell
- **实机验证建议安装**：
  - [FanControl v262+](https://github.com/Rem0o/FanControl.Releases)
  - FurMark 2（可由程序界面一键通过 `winget` 安装）
  - 注意：真实硬件读取与风扇调速需要以**管理员权限**运行 `AutoFanTuner.exe`；运行纯单元测试无需管理员权限。

---

## 3. 提交前必须通过的本地校验

所有 PR 在合并前都会自动触发 GitHub Actions CI。提交前请在仓库根目录运行以下三条命令，确保全部零警告、零报错通过：

```powershell
# 1. 编译整个解决方案
dotnet build AutoFanTuner.sln -c Release

# 2. 运行全部 xUnit 单元测试
dotnet test AutoFanTuner.sln -c Release --no-build

# 3. 运行前端 JS 语法与 UI 红线检查（配色 / 禁用词 / 零 Emoji）
pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/check-ui-redlines.ps1
```

---

## 4. Intel CPU / NVIDIA GPU 硬件适配指南

如果你正在为 Intel 或 NVIDIA 平台添加支持，请重点关注以下模块与边界：

### 4.1 架构隔离原则
- **不要改动 `AmdAdlxController.cs` 的既有逻辑**：AMD RDNA3/4 的 ADLX 原生控速已实机跑通，新增厂商控制时请保持完全解耦。
- **优先抽象厂商接口**：在引入 NVAPI 或 Intel IGCL 原生控速前，建议先抽象轻量的 GPU 控制接口（如 `IGpuFanController`），由 `src/AutoFanTuner.Core/Hardware/LhmHardwareBackend.cs` 按硬件厂商分发，避免单文件堆叠条件分支。

### 4.2 NVIDIA GPU 重点检查项
- **多通道独立风扇**：不少 RTX 显卡存在 2~3 路独立 PWM 控制器（`GPU Fan #1` / `#2`），确认每个 `/control/N` 都精准配对了对应的 `/fan/N` 转速传感器且不会丢失通道。
- **30% 硬件起转底线与 Zero-RPM**：验证阶段 3-1 能正确识别真实起转转速（`StartPercent`）与最低有效转速（`MinEffectivePercent`），导出时保留防启停抖动底线。
- **FanControl v262 标识符一致**：确保导出的 JSON 中 `Controls[].Identifier`、`PairedFanSensor.Identifier` 和 `TemperatureSensors[].Identifier` 与 FanControl v262 实机识别路径完全一致（例如 `/gpu-nvidia/0/control/0`），导入后不报传感器缺失。

### 4.3 Intel CPU 重点检查项
- **TJMax 与热保护看门狗**：13/14 代酷睿与 Core Ultra 满载可能触及 `100°C`~`105°C`，调整 `src/AutoFanTuner.Core/Stress/SafetyWatchdog.cs` 时请按平台或 TJMax 动态适配，不要放宽 AMD 平台的默认 `100°C` 红线。
- **大小核（P-Core / E-Core）频率统计**：确认 `LhmHardwareBackend.cs` 聚合 CPU 频率时不被能效核拉低误判降频，同时验证 `CpuBenchNormalized` 算力倍率在热衰减时单调反映性能变化。
- **PL2 → PL1 功耗回落**：确认阶段 3-2 烤机判稳避开短时睿频 Tau 窗口，真实测出稳态功耗下的散热热阻。
- **主温度传感器映射**：确认正确选用 `CPU Package`（或核心最高温）并准确映射到 FanControl v262 温度节点。

### 4.4 硬件类 PR 必须附带的证据
由于维护者本地为 AMD 平台，**无法直接复现 Intel / NVIDIA 实机行为**，硬件适配 PR 请务必同时提供：
1. **自动化单元测试**：在 `tests/AutoFanTuner.Core.Tests/` 中补充不依赖真实硬件的测试用例（验证标识符映射、看门狗阈值与 FanControl JSON 导出）。
2. **完整实机跑测日志与导出摘要**（请先检查日志不含隐私信息）：
   - `%LOCALAPPDATA%\AutoFanTuner\logs\autofan_YYYYMMDD.log`
   - `%LOCALAPPDATA%\AutoFanTuner\latest_profile.json`
   - 导出目录中的 `AutoFan_Curves_Summary.csv`

---

## 5. 不可突破的工程与界面红线

| 类别 | 红线要求 |
| :--- | :--- |
| 水冷安全 | 标注为水泵的通道必须全程锁定 `100%`，任何扫频、吹一下、导出路径均不得降速 |
| 热保护 | `SafetyWatchdog` 温控急停与 `ESC` 全局急停必须在所有烤机阶段生效 |
| 防停转底线 | 非水泵导出曲线不得出现 `0%` 曲线点，且必须满足 `MinimumPercent > SelectedStart > SelectedStop` |
| 独立吹一下 | 单扇定位吹一下必须锁定目标风扇 `100%`、其余未锁定主板扇 `20%`、显卡扇 `0%`，且 RPC 串行防并发覆盖 |
| 界面配色 | 桌面端仅允许 Material 3 浅色白底、黑灰字与蓝色强调色，禁止引入红绿黄紫或暗色主题 |
| 界面文案 | 严禁使用 Emoji；禁止出现「占空比」（统一用「转速」）、禁止出现「试转」（统一用「吹一下」）；禁止用 `·` 或 `/` 把多项动态指标挤在同一行文本中 |

---

## 6. Commit 规范

建议使用简洁的 Conventional Commits 前缀，方便自动梳理变更记录：

- `feat(hardware): add NVIDIA NVAPI multi-fan controller support`
- `fix(watchdog): support Intel 105C TJMax threshold without changing AMD limit`
- `test(solver): add Intel/NVIDIA FanControl v262 export regression tests`
- `docs(readme): update hardware compatibility matrix`

禁止将 `release/`、`profiles/`、`*.log`、`*.pfx` 等本地构建或运行产物提交至仓库。
