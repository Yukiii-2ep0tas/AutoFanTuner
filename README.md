# AutoFan Tuner

> **极简轻量 · 开箱即用 · 声学 + 热力学 + 频率联合拟合的 Windows 风扇曲线自动调优器**  
> 直接输出 **FanControl** 的三档预设 JSON（安静 / 均衡 / 性能），日常零后台驻留。

---

## 核心特性

- **无需手动标注机箱风扇位置**：通过 MIMO 散热灵敏度实测自动识别每把风扇对 CPU / GPU / VRM 的真实降温效率，自动绑定单热源 `Graph` 曲线、双热源 `Mix (Max)` 混合曲线，或将无效/抢风的低效风扇压在静音低速。
- **自动水泵保护 & 继承已有 FanControl 配置**：自动发现已安装的 FanControl（含 `ADLX` 显卡如 AMD RX 9070 XT、NVAPI 与插件通道），自动识别水泵并默认锁定防停转，测前自动备份原配置。
- **双驱动后端**：
  - **FanControl 协同驱动（推荐）**：通过 `LibreHardwareMonitorLib + PawnIO` 采集全传感器数据，通过 FanControl 官方 CLI (`-c`) 精准控速，100% 兼容 AMD ADLX / NVIDIA / 第三方插件风扇。
  - **LHM + PawnIO 直驱**：脱离 FanControl 独立控速，测前自动安全退出 FanControl 避免抢权。
  - **内置物理仿真体验模式**：免烤机、免管理员权限即可体验完整 4 步流程、实时曲线拟合与 FanControl JSON 导出。
- **自适应热平衡测温引擎（告别死板倒计时）**：
  - **🎯 标准模式**：监控滑动窗口温变斜率 $|\Delta T / \Delta t|$，达到热平衡自动推进，自动适配 ITX 风冷与 360 水冷的不同热容量。
  - **⚡ 快速模式**：拟合牛顿冷却一阶指数热曲线 $T(t) = T_\infty - (T_\infty - T_0)e^{-t/\tau}$，数学外推稳态温度 $T_\infty$ 与热时间常数 $\tau$，耗时减半。
- **全通道声学采集与防踩坑质检**：
  - 优先支持 **手机扫码采音（腾讯云 EdgeOne Pages 免费静态页 + WebView2 原生 WebRTC 局域网 P2P 直连）**，附带 **腾讯云自建 Docker 中继** 与 **本地局域网自签名 HTTPS**，同时原生支持 **电脑本机麦克风（WASAPI）** 与 **无麦估算模式**。
  - 强制关闭浏览器 `AGC / 降噪 / 回声消除`，内置 **5 秒阶跃质检** 与 **IEC 61672 A-计权 + FFT 共振峰检测**，自动避开风扇啸叫共振转速区。
- **一次测算，无限毫秒级重算**：测完即存本地档案，切换安静 / 均衡 / 性能三档预设或拖动噪音/温度/冬夏室温补偿滑块，10ms 内实时重算并一键热切 FanControl 生效。

---

## 快速开始

### 直接使用（Windows 10 / 11 x64）
1. 确保已安装 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows 自带 Edge WebView2）。
2. 进入 `release/AutoFanTuner/` 双击 `AutoFanTuner.exe`（真实硬件测算时点击界面右上角「🛡️ 以管理员重启」即可）。
3. 跟着 4 步向导操作，导出后会在 FanControl 的 `Configurations/` 目录生成：
   - `AutoFan_Quiet.json`（安静模式）
   - `AutoFan_Balanced.json`（均衡模式）
   - `AutoFan_Performance.json`（性能模式）
   - `AutoFan_Curves_Summary.csv`（通用 BIOS/软件参考参数表）

### 从源码编译与测试
```powershell
dotnet test AutoFanTuner.sln -c Release
dotnet publish src/AutoFanTuner.App/AutoFanTuner.App.csproj -c Release -r win-x64 --no-self-contained -o release/AutoFanTuner
```

---

## 手机端云服务部署（留待后续按需激活）

在暂未配置云端地址前，你**立刻**就可以用「🎙️ 电脑本机麦克风」或「🏠 本地局域网 HTTPS」跑完完整流程。后续想让 iPhone / 安卓彻底免证书扫码即用，二选一即可：

- **免费方案（推荐）**：见 [`mobile-web/README.md`](mobile-web/README.md)（3 分钟部署到腾讯云 **EdgeOne Pages 免费版**，握手后全走局域网 WebRTC 直连）。
- **自建方案（腾讯云服务器）**：见 [`relay-docker/README.md`](relay-docker/README.md)（1 条 `docker compose up -d` 启动，含 WSS 转发兜底防路由器 AP 隔离）。

---

## 项目结构

```text
auto_fan/
├── docs/                   # 技术方案调研报告与人话版 PRD
├── src/
│   ├── AutoFanTuner.Core/  # 硬件层(LHM/PawnIO/CoDrive)、音频DSP、内置CPU/GPU发热源、自适应标定、MIMO求解器、FanControl v262导出器
│   └── AutoFanTuner.App/   # 轻量 WPF + 系统 Edge WebView2 桌面端与交互图表
├── mobile-web/             # 免费 EdgeOne Pages 手机采音静态页 + WebRTC 信令边缘函数
├── relay-docker/           # 可选腾讯云自建 Docker 轻量中继镜像 (<15MB)
└── tests/                  # xUnit 单元测试（声学A计权、FFT共振、指数判稳、端到端仿真、v262 JSON导出、D3D11探针）
```
