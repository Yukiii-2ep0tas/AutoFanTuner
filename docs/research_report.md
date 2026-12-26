# PC 智能声学-热力学风扇曲线自动调优程序：技术方案调研报告

> [!NOTE]
> 本报告针对「结合手机收音噪音 + CPU/GPU 频率 + 各温度传感器数据及波动特征，自动拟合机箱内各风扇最优曲线（含温度采样点、调速时延、滞回），且极致轻量化、开箱即用、对接现有 FanControl」的目标，对 GitHub 现有方案与可复用开源基座进行了全面排查与可行性分析。

---

## 一、GitHub 上是否已有现成解决方案？

**结论先行：目前 GitHub 上还没有一款同时打通「手机/麦克风声学采集 + CPU/GPU 降频感知 + 多风扇热耦合解耦 + 自动拟合最优曲线 + 一键回写 FanControl」的开箱即用 Windows 工具。**

但有几个非常值得参考或直接复用的代表性项目：

| 项目名称 | 平台 / 语言 | 已具备的能力 | 缺失的核心能力（与你需求的差距） | 参考价值 |
| :--- | :--- | :--- | :--- | :--- |
| **[Rem0o/FanControl.Releases](https://github.com/Rem0o/FanControl.Releases)** | Windows / C# (.NET 8) | Windows 风扇控制事实标准；支持 PWM/RPM 标定、Graph/Mix/Auto 曲线、滞回/响应延时、**Avoid Points（共振避让点）**、JSON 配置及 CLI 热切换 | **不测噪音**、**不感知 CPU/GPU 降频**、不会自动找出多风扇最优组合，曲线全靠用户凭体感手搓 | ⭐⭐⭐⭐⭐ **强烈建议作为日常执行层直接对接** |
| **[kotovasia5120/adaptFanSound](https://github.com/kotovasia5120/adaptFanSound)** | 跨平台实验项目 | GitHub 上最贴近“声学优化”思路的项目：先用麦克风标定每把风扇不同转速的噪音，再结合温度控速 | 偏极客实验脚本，无手机网页采集、无频谱共振识别、无 CPU/GPU 频率权衡、无 FanControl 生态对接，维护度低 | ⭐⭐⭐ 借鉴其“单扇噪音预标定 → 离线建声学模型”的思路 |
| **[visiuun/hush](https://github.com/visiuun/hush)** | Windows / Rust | 极致轻量的原生 Rust 风扇控制工具；内置指数平滑滤波与前瞻算法防“拉风箱”，支持 CLI + JSON | 只有手动/规则曲线，无声学测量，无自动热力与降频辨识；且原生驱动覆盖面远不如 LHM | ⭐⭐⭐ 借鉴其轻量理念、防抖滤波算法与多模式预设设计 |
| **[lich426/FanCtrl](https://github.com/lich426/FanCtrl)** | Windows / C# | 开源轻量风扇控制软件，基于 LibreHardwareMonitor，界面直观 | 同样是纯手动曲线，无声学、无自动寻优 | ⭐⭐⭐ 极佳的 `LibreHardwareMonitorLib` 调速源码参考 |
| **[codifryed/coolercontrol](https://github.com/codifryed/coolercontrol)** | Linux / Rust + Web | Linux 端标杆；自带「自动硬件标定向导」与「一键生成基线配置向导」，支持 Mix/Overlay 曲线 | 仅限 Linux，无声学测试与降频建模 | ⭐⭐⭐ 借鉴其“傻瓜式向导 UX”设计 |
| **FanControl 社区讨论 (#2333 / #4291)** | 社区提案 | 社区用户强烈呼声希望做“基于标定数据的自动曲线生成器（如 Quiet/Balanced/Performance 一键生成）” | 仍停留在基于 RPM 百分比的经验模板，缺乏真实声学与散热实测闭环 | ⭐⭐⭐⭐ 印证这是一个真实存在且尚未被满足的强需求 |

---

## 二、核心架构决策：做“独立替代品”还是“FanControl 伴侣调优器”？

既然你目前日常就在使用 **FanControl**，这里有一个最关键的架构分岔口：

### 方案 A：独立离线调优器 + 一键生成/切换 FanControl 配置（强烈推荐）

* **工作方式**：平时日常用电脑时，**你的程序完全不启动、零内存占用、零后台驻留**，依然由成熟的 FanControl 负责日常静默控速。只有在新装机、换风扇、清灰或换季（冬转夏）时，打开你的程序跑一遍 8 分钟全自动标定，算出「极静 / 均衡 / 性能」三套曲线，直接生成 FanControl 的 `.json` 配置文件并通过命令行热切换生效。
* **为什么这条路最香？**
  1. **极致轻量化**：不用重写开机自启、系统托盘、休眠唤醒防丢配置、各种小众水冷/集线器插件兼容等 FanControl 打磨了 5 年的脏活累活。
  2. **零生态割裂**：FanControl 支持命令行热切配置（`FanControl.exe -c AutoFan_Quiet.json`）以及退出命令（`FanControl.exe -e`）。调优前自动安全退出 FanControl 避免抢控制权，调优完一键拉起新配置，体验无缝衔接。
  3. **传感器 ID 天然 1:1 对齐**：FanControl 底层用的是 `LibreHardwareMonitorLib`，如果我们也用同一个库，读出来的硬件通道 ID 与传感器 ID 完全一致，直接映射写回 JSON 毫无阻力。

### 方案 B：从零写一套常驻后台的风扇控制器（不推荐作为 V1.0）

* **缺点**：维护成本暴增 5 倍（睡眠唤醒后 SuperIO 寄存器重置、显卡驱动更新后 NVAPI 兼容、AIO 水冷控制器适配、系统服务保活等），会严重拖慢你把真正核心的「声学 + 热力学 + 频率智能拟合」做出来的进度。
* **演进策略**：V1.0 专注做 **“调优大脑 + FanControl 一键导出 + 通用参数表导出（给 BIOS/其他软件用）”**；如果未来给没装 FanControl 的朋友用，V2.0 再加一个极简托盘驻留模式也很轻松。

---

## 三、可复用的开源基座拆解

### 1. 硬件传感器与风扇控制基座（⚠️ 2025–2026 关键避坑）

> [!WARNING]
> **切勿再使用老旧的 `WinRing0` 驱动！**
> 自 2025 年起，Microsoft Defender 已将 `WinRing0.sys`（CVE-2020-14979）列入高危漏洞驱动直接拦截查杀。继续打包 WinRing0 会导致你的程序“开箱即报毒”。

* **推荐基座**：**[`LibreHardwareMonitorLib`](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)**（NuGet 包，MPL-2.0 开源协议）+ **[`PawnIO`](https://pawnio.eu/)**（由 `namazso` 开发的现代签名安全内核驱动）。
* **核心优势**：
  * **FanControl v240+ 已经全面迁移到了 `LibreHardwareMonitorLib + PawnIO`**！你电脑上如果装了新版 FanControl，**PawnIO 驱动大概率已经就绪**，无需重复折腾。
  * 通过 `SensorType.Control` 的 `IControl.SetSoftware(float %)` 可直接控制绝大多数主板 SuperIO（Nuvoton / ITE / 华硕 EC 等）PWM 风扇以及 NVIDIA / AMD / Intel 显卡风扇；结束后调用 `SetDefault()` 即可归还硬件控制权。
  * **频率与降频监测**：原生支持读取 CPU 各核频率、封装功耗、主板 VRM/SSD/芯片组温度、GPU 核心/热点/显存温度与核心频率，以及关键的 **CPU 热节流标志（PROCHOT / Thermal Throttling）** 与 **NVIDIA GPU 降频原因（PerfCap: Thermal / Power / VRel）**。

### 2. 手机局域网网页收音：三大工程深坑与破局方案

你设想的“手机访问电脑端局域网网页来采音”想法很自然，但在 2026 年的真实移动端浏览器上，有 **三个极其隐蔽的硬坑** 必须提前设计好方案：

#### 深坑 ①：手机浏览器禁止 `http://192.168.x.x` 调用麦克风
* **现实**：iOS Safari 和 Android Chrome 强制要求 `navigator.mediaDevices.getUserMedia()` 必须在 **安全上下文（`https://` 或 `localhost`）** 下运行。直接访问局域网 HTTP IP 会直接报错无法打开麦克风。
* **自签名 HTTPS 也不够用**：如果电脑端只生成自签名证书（`https://192.168.1.50:8443`），不仅会弹吓人的红色安全警告，而且在 **iOS Safari 上即使点击“继续访问”，`wss://` WebSocket 乃至 `getUserMedia` 也经常被系统直接拦死**，除非让用户去手机设置里手动安装并全局信任 Root CA 证书——这会彻底毁掉“开箱即用”。
* **破局方案（按“零折腾”优先级分层提供）**：
  1. **【主方案 · 真扫码即用】公网极简静态采音页 + 局域网/轻量中继回传**（或按需拉起一次性临时 HTTPS 隧道如 `cloudflared` quick tunnel）：
     * 手机扫二维码访问受信任的 HTTPS 域名（自带合法证书，iPhone/安卓零警告直接弹麦克风授权）。
     * **隐私绝对安全**：所有音频处理（A 计权滤波 + FFT 频谱分析）100% 在手机浏览器本地执行，**绝不上传任何原始录音**，每秒只把约 80 字节的纯数字指标（`dBFS(A)`、峰值频率、稳态方差）回传给电脑。
     * 优先通过 WebRTC DataChannel 走局域网直连（只借用极轻信令握手）；或者在标定这 8 分钟临时开启一次性的加密隧道，测完即毁。
  2. **【最省事直连方案】电脑本机麦克风（WASAPI 直采）**：
     * 很多台式机玩家桌面上本来就有 USB 麦 / 耳机麦 / 摄像头麦。把麦放到平时耳朵位置，通过 Windows 原生 `NAudio / WASAPI` 采集，**连手机都不用拿、零网络依赖**。
  3. **【纯离线局域网兜底方案】本地自签名 HTTPS + 一键证书安装引导**：
     * 针对彻底断网环境，电脑端内置 `mkcert` 风格本地 CA 生成器，扫码一步下载 `.crt` 并在手机信任后，即可 100% 纯局域网运行。

#### 深坑 ②：浏览器默认把“风扇声”当成“背景噪音”直接消掉！
* **现实**：浏览器调用麦克风默认开启语音通话三件套：`autoGainControl: true`（自动增益）、`noiseSuppression: true`（降噪）、`echoCancellation: true`（回声消除）。而风扇的稳态嗡嗡声，恰好是降噪算法最先干掉的目标，AGC 还会把轻声放大、把大声压小，导致测出来的声音曲线全废。
* **破局方案**：
  * 代码中强制声明 `{ echoCancellation: false, noiseSuppression: false, autoGainControl: false }`，并通过 `track.getSettings()` 二次核验。
  * **开测前增加 5 秒“采音有效性自检”**：先让最响的一把风扇在 20% 与 80% 之间切换，如果麦克风读数没有出现清晰的阶跃差（例如被某些国产安卓机底层音频 HAL 强行压平），立刻弹窗告警，绝不浪费 8 分钟测出一堆假数据。

#### 深坑 ③：手机浏览器只能测 `dBFS`，测不出绝对物理分贝 `dB SPL`
* **现实**：不同手机麦克风硬件灵敏度相差可达 ±10 dB，Web Audio API 无法获知手机的物理声压校准值。
* **破局方案（反而比绝对分贝更贴合实际体感！）**：
  * 曲线拟合**根本不需要绝对 dB SPL**！
  * 先在全风扇最低速/停转状态采 5 秒**房间环境底噪 $L_{\text{base}}$**，后续全部计算 **「相对环境底噪增量 $\Delta L$（经过 IEC 61672 A-计权，贴合人耳敏感频段）」**。
  * 同时对音频做 **FFT 窄带尖峰分析（Tonality）**：如果某把风扇在特定转速（比如 42%～46%）出现刺耳的轴承高频啸叫或机箱共振峰，自动标记为 **共振避让区间（Avoid Zone）**，直接写入 FanControl 跳过该转速！

### 3. 轻量内置负载生成基座（告别外挂 Prime95 / FurMark）

要做到「开箱即用 + 尽可能全自动」，不能让用户自己去下载 Prime95 和 FurMark 再手动点开关：
* **CPU 可控发热源**：几十行原生 C# 多线程 AVX2/FMA 紧密计算循环，支持通过占空比平滑控制发热档位（例如 50% 中载 / 100% 满载，以及模拟日常开网页的 2 秒短脉冲负载），零外部依赖。
* **GPU 可控发热源**：使用 **`ComputeSharp`** 或极简原生 **DirectX 11/12 Compute Shader**（约 30 行 HLSL 矩阵/FMA 运算，驻留显存不走 PCIe），支持 NVIDIA / AMD / Intel 全系显卡，体积极小且可按帧间隔精细控制负载强度，随时毫秒级急停。

---

## 四、整体技术栈与架构建议

为了兼顾 **极致轻量化（单包 <15MB，不绑 Electron）**、**直接复用 `LibreHardwareMonitorLib` + `PawnIO`** 与 **简洁现代 UI**，推荐架构如下：

```mermaid
flowchart TB
    subgraph PC["Windows 客户端 (.NET 8 / C# 单文件轻量版)"]
        UI["极简向导 UI (WPF / 系统自带 WebView2)"]
        Orch["全自动编排引擎 & 安全看门狗"]
        HW["硬件层: LibreHardwareMonitorLib + PawnIO"]
        Stress["内置可控发热源: CPU AVX2 + DX11 Compute Shader"]
        Opt["声学-热力学-频率联合拟合求解器"]
        FC["FanControl 适配器 (读取/备份/导出 JSON & CLI 热切)"]
        Web["内置轻量服务端 (Kestrel HTTPS / 隧道握手 / WASAPI 本机麦)"]
    end

    subgraph Phone["手机浏览器 (零安装 / 本地 Web Audio API)"]
        Mic["关闭 AGC/NS 原生采音"]
        DSP["浏览器端 A-计权响度 + FFT 共振峰检测"]
    end

    UI <--> Orch
    Orch --> HW
    Orch --> Stress
    Orch --> Opt
    Orch --> FC
    Mic --> DSP
    DSP -- "仅回传纯数值指标 (~80B/次)" --> Web
    Web --> Orch
    FC -- "FanControl.exe -c profile.json" --> FanApp["用户现有的 FanControl"]
```

### 技术栈横向对比为什么选 `C# (.NET 8)`？

| 备选方案 | 打包体积 / 内存 | 接入 LHM + PawnIO 难度 | 结论 |
| :--- | :--- | :--- | :--- |
| **C# (.NET 8) + WPF (或系统自带 WebView2)** | 安装包 ~5–15 MB（若依赖系统 .NET 8 仅 ~3 MB），运行内存 ~40–60 MB | **原生零胶水直接调用**，与 FanControl 同源同 ID | ✅ **最佳选择** |
| Python + PyInstaller | 80–150 MB，需 `pythonnet` 桥接双运行时 | 跨运行时调试痛苦、打包体积臃肿 | ❌ 违背极致轻量化 |
| Electron / Tauri | Electron 150MB+；Tauri 虽轻但底层仍需额外挂一个 C# 子进程跑 LHM | 进程通信多一层复杂性 | ⚠️ 次选（仅当极致追求前端炫酷动效时考虑 Tauri+C# Sidecar） |
| 纯 Rust | ~5 MB | 缺乏覆盖数百款主板 SuperIO 的开源驱动库，重造轮子成本极高 | ❌ 硬件兼容性风险过大 |

---

## 五、核心数学/物理建模思路（为什么几分钟就能算得又准又稳）

很多人误以为多风扇联合寻优需要几小时“暴力穷举”，其实用经典的**系统辨识（System Identification）**方法，**8 分钟内**就能建立高精度的物理白盒模型：

1. **声学模型（单扇扫频 → 非相干能量叠加）**：
   * 每次只动 1 把风扇，其余保持最低静默转速，测出每把风扇独立的相对声级函数 $L_i(u_i)$ 和共振点。
   * 多把风扇同时运行的总噪音可精确预测为：
     $$L_{\text{total}}(\mathbf{u}) = 10 \log_{10}\!\left(10^{L_{\text{base}}/10} + \sum_{i=1}^{K} 10^{L_i(u_i)/10}\right)$$
   * **核心推论（等噪性价比分配）**：如果 1 把吵闹的显卡风扇多转 10% 会增噪 +4 dB，而 2 把大尺寸机箱进风扇多转 20% 才增噪 +0.8 dB 却能给显卡降 4°C，求解器会自动优先拉高高性价比风扇，避免「一把狂吼、其余躺平」。

2. **热耦合 + 频率留存模型（分热源扰动辨识）**：
   * 分别施加 CPU 负载、GPU 负载与短时双烤，微调不同风扇通道并记录稳态温度变化与有效频率变化，得到：
     * **散热灵敏度矩阵 $S_{j,i}$**：第 $i$ 把风扇每提升 10% 转速，能让第 $j$ 个热源（CPU、GPU 核心/热点、VRM、SSD）降多少度 → **自动发现哪把机箱风扇该绑定 CPU、哪把该绑定 GPU、哪把该做 CPU+GPU 混合曲线（Mix Curve）！**
     * **温度–频率衰减曲线 $f(T)$**：测出你的 CPU/GPU 在不同温度下的实际 Boost 频率与降频拐点，从而真正量化“高温换静音到底损失了多少性能”。

3. **瞬态波动与防“拉风箱”模型（脉冲响应辨识）**：
   * 施加 30 秒短脉冲负载（模拟日常打开浏览器/切应用），统计各温度传感器的瞬态尖峰幅值与变化斜率，自动推导出每条曲线最优的 **滞回温度（Hysteresis）** 与 **升/降速响应时延（Response Time）**，彻底消除日常使用时的风扇忽快忽慢。

4. **一次采集，无限重算**：
   * 8 分钟采集完成后，整台电脑的声学与热力学“数字档案”即保存本地。用户事后拖动「噪音容忍度 / 温度容忍度」滑块时，**算法在 0.1 秒内重新解出新的帕累托最优曲线，不需要重新烤机！**
