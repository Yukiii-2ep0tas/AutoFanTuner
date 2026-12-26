# 免费云端手机采音页部署指南（腾讯云 EdgeOne Pages 免费版）

本目录 (`mobile-web/`) 包含：
- 纯静态手机采音页 (`index.html` + `mic.js`)：所有 A-计权分贝与 FFT 共振计算均在手机浏览器本地完成，**绝不上传任何音频**。
- 极简 WebRTC 信令边缘函数 (`functions/api/signal.js`)：仅用于电脑与手机交换 1.5KB 握手信息，握手后双方直接走**局域网 P2P 直连**。

## 3 分钟免费激活步骤（等你方便时再做）

1. 登录腾讯云控制台 → 开通 **EdgeOne Pages（免费版）**（国内节点低延迟，自带免费 HTTPS 证书）。
2. 将本仓库推送到 GitHub/Gitee，在 EdgeOne Pages 中选择新建项目并指向目录 `mobile-web/`。
3. 在项目设置中新建一个免费 **Edge KV 命名空间**，变量名绑定为 `SIGNAL_KV`（保证多边缘节点间信令一致）。
4. 部署完成后复制分配的 `https://xxx.edgeone.app`（或绑定的自定义域名），粘贴进 **AutoFan Tuner 桌面端 → 第 2 步 → 手机扫码采音** 即可永久零证书扫码即用！

> 若你的路由器开启了 AP 隔离导致局域网 P2P 无法直连，可使用仓库内的 `relay-docker/` 一键部署到自己的腾讯云服务器，支持自动降级为 WSS 转发。
