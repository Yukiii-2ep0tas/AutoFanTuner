## 变更摘要（Summary）
<!-- 简洁说明本次 PR 解决的问题、核心实现思路与影响范围 -->

## 关联 Issue（Linked Issue）
<!-- 例如：Closes #12 -->

## 实机测试环境（Hardware Environment）
<!-- 纯文档或纯算法 PR 可注明「不涉及实机硬件」 -->
- **CPU**：
- **GPU**：
- **主板 / SuperIO 芯片**：
- **散热方式**：（风冷 / 一体式水冷 / 分体水冷）
- **FanControl 版本**：（例如 v262）
- **操作系统**：（例如 Windows 11 24H2 x64）

## 自动化验证（Required Checks）
- [ ] `dotnet build AutoFanTuner.sln -c Release` 零报错、零警告通过
- [ ] `dotnet test AutoFanTuner.sln -c Release --no-build` 全部测试通过
- [ ] `pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/check-ui-redlines.ps1` 全部通过
- [ ] 已为新增核心逻辑或硬件标识符补充不依赖真实硬件的单元测试

## 硬件适配实测证据（Intel / NVIDIA / 主板 PR 必填）
<!-- 由于维护者本地为 AMD 平台，硬件适配类 PR 请附带完整跑测产物（请确认已移除个人敏感信息）： -->
- [ ] 已附上 `%LOCALAPPDATA%\AutoFanTuner\logs\autofan_*.log`（或关键日志片段）
- [ ] 已附上 `%LOCALAPPDATA%\AutoFanTuner\latest_profile.json`
- [ ] 已附上导出的 `AutoFan_Curves_Summary.csv`，并确认 FanControl v262 可正常导入且无传感器报错

## 工程与界面红线自检（Invariants Checklist）
- [ ] 水泵通道锁定 `100%` 逻辑未被破坏，未引入可降速水泵路径
- [ ] `SafetyWatchdog` 热保护急停与 `ESC` 全局急停均正常生效
- [ ] 非水泵导出曲线不含 `0%` 点，防停转底线完好
- [ ] 未改动既有 `AmdAdlxController.cs` 行为（或已明确说明原因并验证不回归）
- [ ] 桌面端界面严格遵守 Material 3 浅色（白 / 黑灰 / 蓝）、零 Emoji、无「占空比」/「试转」文案
