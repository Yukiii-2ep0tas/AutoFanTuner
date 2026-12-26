# 腾讯云服务器自建 Docker 中继部署指南（可选兜底方案）

当你想彻底自主可控、或者 Wi-Fi 开启了 AP 隔离导致局域网 P2P 不通时，可以把这个极简镜像部署到你自己的腾讯云服务器上（内存占用 < 30MB，完整跑完一次 10 分钟标定总流量 < 500KB）。

## 一键部署步骤

1. 将仓库拉取到腾讯云服务器：
   ```bash
   cd relay-docker
   docker compose up -d --build
   ```
2. 用你服务器上现有的 **Nginx / Caddy / 宝塔** 给 `127.0.0.1:18080` 套一个 HTTPS 域名（需支持 WebSocket 转发，参考 `Caddyfile.example`）。
   - Nginx 关键配置：
     ```nginx
     location / {
         proxy_pass http://127.0.0.1:18080;
         proxy_http_version 1.1;
         proxy_set_header Upgrade $http_upgrade;
         proxy_set_header Connection "upgrade";
         proxy_set_header Host $host;
     }
     ```
3. 把 `https://你的域名` 填进 AutoFan Tuner 第 2 步的采音地址栏，点「生成扫码」即可使用！
   - 正常局域网下仍会优先建立 **WebRTC P2P 直连**；
   - 若 P2P 被路由器拦住，会自动无缝切换为 **WSS 加密中继**（只转发几十字节的分贝数值）。
