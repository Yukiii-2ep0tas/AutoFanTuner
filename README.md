# AutoFan Tuner

> **极简轻量 · 开箱即用 · 基于声学、热力学与算力吞吐联合建模的 Windows 风扇曲线自动调优器**  
> 直接输出 **[FanControl](https://github.com/Rem0o/FanControl.Releases)** 可用的三档预设 JSON（安静 / 均衡 / 性能）与通用参数表，日常零后台驻留。

---

## 为什么做 AutoFan Tuner？

手动调机箱风扇曲线有三个天然痛点：
1. **不知道哪把扇子吵**：风扇转速和人耳响度是非线性的，多把风扇同时运转遵循声能叠加而非简单相加；
2. **不知道提速值不值**：尤其在 AMD PBO 95°C 温度墙下，温度看似不变，实际功耗与算力会因冷却液/机箱积热悄悄下滑；
3. **容易“拉风箱”或停转抖动**：缺少针对本机瞬态蹿温特性的滞回（Hysteresis）和加减速响应延时标定。

**AutoFan Tuner** 用手机（或电脑麦克风）在人耳位收音，结合真实满载功耗、频率、多核算力吞吐与主板各温点，**约 11~13 分钟全自动测完一整套声学-散热体检报告**，再在 10ms 内为你白盒求解出安静、均衡、性能三档最优 FanControl 曲线。

---

## 核心特性

### 1. 开箱即用，零前置 FanControl 配置要求
- 基于 `LibreHardwareMonitorLib + PawnIO + AMD ADLX` 自动发现主板风扇（含零转停转风扇唤醒探测）、AMD/NVIDIA 显卡风扇及全部温度传感器，即便本地从未配置过 FanControl 也能从零开始。
- **水冷安全引导门禁**：首次打开选择水冷散热时，强制引导走完「100% → 20% 逐通道轮测定位水泵」流程（内置空载温升急停保护），确认锁定水泵 100% 后才允许进入全自动调速，杜绝水泵降速过热风险。

### 2. 精准的人耳位收音链路
- **手机扫码即用（本地局域网 HTTPS + Keep-Alive 长连接）**：自动生成本机局域网二维码，支持屏幕常亮锁（WakeLock）与前台自动恢复；同时预留免费云端 WebRTC（EdgeOne Pages）和自建 Docker 中继方案，也原生支持**电脑本机麦克风（WASAPI）**。
- **IEC 61672-1 标准 A-计权 DSP**：手机端与电脑端采用一致的 A-计权滤波与 1 kHz 增益归一化，搭配连续能量积分等效声级（$L_{\text{eq}}$）。
- **抗手机系统 AGC 漂移与偶发杂音**：每把风扇采用**独立局部静音底噪**计算相对增噪（`+dBA`），彻底隔离跨分钟系统降噪漂移；内置样本时间戳新鲜度校验（绝不注入断连假数据）与轻度单调保序平滑（抑制扫频拖放时的鼠标点击或咳嗽干扰）。

### 3. 三阶段物理实测 + 拓扑剪枝加速（约 11~13 分钟）
- **阶段 3-1（闭环 RPM 判稳声学扫频）**：严格等待每把风扇真实 RPM 稳定后再采音，测绘完整 `转速 → RPM → 相对增噪` 与起停转特性；扫频同时支持拖拽风扇卡片归位至机箱侧视图（顶 / 前 / 后 / 底 / 水泵），未归位时弹窗 + 任务栏闪烁 + 系统通知提醒，支持「再吹一下」100% 持续定位。
- **阶段 3-2（满载功耗烤机 & 双烤积热标定）**：
  - 全核满血有界收敛 AVX2/FMA 算力烤机（带实时多核基准倍率）+ FurMark 2 满载 GPU 烤机，均通过**真实功耗门控校验**；
  - 基于已标定的机箱拓扑自动剪枝冗余测试步；
  - 测绘顶置冷排 `30% → 50% → 70% → 90%` 性能-噪音效率拐点；
  - 充分热浸 **100% CPU + 100% GPU 双烤**，用**功率归一化热阻增量** $(R_{\text{dual}} - R_{\text{single}}) \cdot P_{\text{single}}$ 精准捕捉 PBO 温度墙下的双烤功耗衰退，同步标定机箱风道扇与主板/VRM 测温区。
- **阶段 3-3（短脉冲瞬态蹿温测绘）**：通过短时脉冲负载测得 CPU/GPU 瞬态温升斜率与系统热时间常数 $\tau$，自动给出最稳重的滞回温差与加减速响应延时（减速比加速慢 1 秒，消除拉风箱）。

### 4. 白盒 MIMO 联合求解器（跨配置自适应，10ms 实时重算）
- **声功率叠加贪心性价比分配**：在每轮加点中优先提升「单位全机增噪换取最多加权降温」的风扇，克制吵且低效的通道。
- **自适应噪音预算与温度目标**：噪音总预算按本机实测声学动态范围自适应归一化（带舒适上下限护栏），温度目标锚定本机实测基准温与 PBO 撞墙检测，从 65W 静音主机、ITX 闷罐到 500W 顶配水冷皆可拉出清晰三档梯度。
- **双烤冷排自动升级 `Mix(CPU, GPU)`**：当实测双烤导致 CPU 等效积热 $\ge 3.5^\circ\text{C}$ 时，顶置冷排自动输出 CPU 与 GPU 混合 `Max` 曲线——单载跟 CPU 控温，游戏/双烤显卡满载排热时联动抽风，稳住水冷液与 CPU 持续功耗。
- **全局防停转底线 + 五点缓起曲线**：所有风扇自动保留防启停抖动安全底线，日常低载平缓、满载精准命中甜点、高温红线兜底保护。

---

## 快速开始

### 方式一：直接下载 Release 运行（Windows 10 / 11 x64）
1. 确保系统已安装 [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows 10/11 默认自带 Edge WebView2 Runtime）以及 [FanControl](https://github.com/Rem0o/FanControl.Releases)。
2. 从 GitHub Releases 下载并解压 `AutoFanTuner-v1.0.0-win-x64.zip`，运行 `AutoFanTuner.exe`。
3. 如需完整传感器读取与硬件控速，点击界面「管理员重启」授予管理员权限（若未安装 FurMark 2，可在界面一键通过 `winget` 安装）。
4. 按界面 4 步向导完成测算，一键导出至 FanControl 配置目录，生成：
   - `AutoFan_Quiet.json`（安静模式）
   - `AutoFan_Balanced.json`（均衡模式）
   - `AutoFan_Performance.json`（性能模式）
   - `AutoFan_Curves_Summary.csv`（通用 BIOS / 第三方软件参考参数表）

### 方式二：从源码编译与运行测试
```powershell
# 运行全部单元测试
dotnet test AutoFanTuner.sln -c Release

# 发布轻量桌面端（依赖系统 .NET 8 Runtime 与 WebView2，体积 < 15 MB）
dotnet publish src/AutoFanTuner.App/AutoFanTuner.App.csproj -c Release -r win-x64 --no-self-contained -o release/AutoFanTuner
```

---

## 安全保护机制

- **随时急停**：窗口内随时按 `ESC` 或点击急停按钮，立即终止所有烤机线程与外部进程，恢复风扇默认控制。
- **硬件看门狗**：全流程实时监控温度，触及安全红线（CPU 100°C / GPU 核心 93°C / GPU 热点 108°C）自动断载并拉满全部风扇散热。
- **总线独占与配置保护**：测算前自动安全暂停正在运行的 FanControl 避免 SuperIO/PawnIO 总线冲突，测算结束或异常退出时自动拉起恢复；覆盖导出前自动备份原有 FanControl 配置文件。

---

## 可选：云端免证书手机收音部署

无需任何服务器即可直接使用「局域网 HTTPS」或「电脑本机麦克风」。如需部署免证书扫码页，仓库内已附带两套轻量方案：
- **静态边缘托管（推荐）**：见 [mobile-web/README.md](mobile-web/README.md)（支持 EdgeOne Pages 等静态 + 边缘函数平台，握手后走局域网 WebRTC 直连）。
- **Docker 轻量中继**：见 [relay-docker/README.md](relay-docker/README.md)（单条 `docker compose up -d` 启动，含 WSS 兜底）。

---

## 硬件支持矩阵

| 硬件平台 | 支持状态 | 说明 |
| :--- | :--- | :--- |
| AMD Ryzen CPU（含 PBO 温度墙） | 已实机完整验证 | 温度、功耗、算力倍率与双烤热阻模型均已实机跑通 |
| AMD Radeon RX 7000 / 9000 GPU | 已实机完整验证 | 通过原生 `amdadlx64.dll` (ADLX) 实现精确控速与热功率读取 |
| 主板 SuperIO 风扇（IT86xx / NCT67xx 等） | 已实机完整验证 | 基于 `LibreHardwareMonitorLib + PawnIO`，支持零转速停转唤醒探测 |
| Intel Core CPU（12/13/14 代 / Core Ultra） | 社区适配中（欢迎 PR） | 基础传感已通过 LHM 接入；欢迎实机验证 TJMax 看门狗、大小核频率与 PL2-PL1 热平衡 |
| NVIDIA GeForce GPU（RTX / GTX） | 社区适配中（欢迎 PR） | 基础传感已通过 LHM 接入；欢迎实机验证 NVAPI 多扇通道、30% 起转底线与 FanControl v262 路径 |

---

## 项目结构

```text
auto_fan/
├── AGENTS.md               # 面向 AI 编程助手的仓库架构、验证命令与工程红线规范
├── CONTRIBUTING.md         # 面向贡献者的开发协作指南与 Intel / NVIDIA 硬件适配说明
├── .github/                # GitHub Actions CI（编译 / 单测 / UI 红线）与 Issue / PR 模板
├── scripts/                # 本地与 CI 复用的前端语法与 UI 红线自动校验脚本
├── docs/                   # 方案调研报告与产品需求文档
├── src/
│   ├── AutoFanTuner.Core/  # 硬件层(LHM/PawnIO/ADLX)、声学DSP、烤机引擎、自适应标定、白盒求解器、FanControl导出器
│   └── AutoFanTuner.App/   # 轻量 WPF + 系统 Edge WebView2 桌面端（Material 3 浅色界面）
├── mobile-web/             # 可选云端手机采音页与 WebRTC 信令函数
├── relay-docker/           # 可选 Docker 轻量中继服务
└── tests/                  # xUnit 单元测试（A-计权DSP、指数判稳、局部底噪、热阻建模、4类主机求解器与JSON导出）
```

---

## 参与贡献

非常欢迎提交 Issue 或 Pull Request，特别是 **Intel CPU** 与 **NVIDIA GPU** 平台的实机日志回报与适配代码：

- 人类贡献者请阅读 [CONTRIBUTING.md](CONTRIBUTING.md)（包含 Fork/PR 流程、硬件适配清单与必附日志说明）。
- 使用 AI 编程助手（Antigravity、Codex、Claude Code、Cursor、Copilot 等）协助开发时，请先让其阅读 [AGENTS.md](AGENTS.md)。

---

## 开源许可

本项目采用 [MIT License](LICENSE) 开源许可。
