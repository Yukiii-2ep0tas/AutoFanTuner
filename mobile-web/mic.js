// AutoFan Tuner Mobile Mic Collector
// Local Web Audio API (AGC/NS/EC forced OFF) + IEC A-Weighting + FFT Resonance Detection
// Transport: Primary WebRTC LAN P2P DataChannel, automatic WSS Relay fallback (for AP-isolated Wi-Fi)

const params = new URLSearchParams(location.search);
const roomId = (params.get("room") || "").trim().toUpperCase();
document.getElementById("roomVal").textContent = roomId || "未指定";

let dataChannel = null;
let wsFallback = null;
let wakeLock = null;
let started = false;

const connPill = document.getElementById("connPill");
const modeVal = document.getElementById("modeVal");
const statusLog = document.getElementById("statusLog");

function setStatus(text, pillText, pillCls) {
  statusLog.textContent = text;
  if (pillText) {
    connPill.textContent = pillText;
    connPill.className = "pill " + (pillCls || "");
  }
}

function sendMetricPacket(obj) {
  const payload = JSON.stringify(obj);
  if (dataChannel && dataChannel.readyState === "open") {
    dataChannel.send(payload);
    return true;
  }
  if (wsFallback && wsFallback.readyState === WebSocket.OPEN) {
    wsFallback.send(payload);
    return true;
  }
  return false;
}

async function connectToPc() {
  if (!roomId) {
    setStatus("⚠️ 缺少房间号参数 (?room=XXXX)，请重新扫描电脑端二维码。", "无房间号", "warn");
    return;
  }

  // 1. Open optional WSS fallback (available when hosted on relay-docker)
  try {
    const wsUrl = location.origin.replace(/^http/, "ws") + `/ws?room=${encodeURIComponent(roomId)}&role=phone`;
    const ws = new WebSocket(wsUrl);
    ws.onopen = () => {
      wsFallback = ws;
      if (!dataChannel || dataChannel.readyState !== "open") {
        modeVal.textContent = "WSS 加密中继";
        setStatus("已连接中继通道，同时尝试升级局域网 WebRTC 直连...", "已连接", "ok");
      }
    };
  } catch { }

  // 2. Fetch PC WebRTC Offer and answer it (since getUserMedia is granted, iOS Safari exposes local host ICE!)
  try {
    const resp = await fetch(`/api/signal?room=${encodeURIComponent(roomId)}&role=pc`);
    if (!resp.ok) {
      if (!wsFallback) setStatus("等待电脑端发布信令... 请确认电脑端已点击「生成扫码」。", "等待电脑", "warn");
      return;
    }
    const offerData = await resp.json();
    if (!offerData || !offerData.sdp) return;

    const pc = new RTCPeerConnection({
      iceServers: [{ urls: "stun:stun.qq.com:3478" }, { urls: "stun:stun.l.google.com:19302" }]
    });

    pc.ondatachannel = ev => {
      dataChannel = ev.channel;
      dataChannel.onopen = () => {
        modeVal.textContent = "WebRTC 局域网直连";
        setStatus("✅ 已与电脑建立局域网加密 P2P 直连！可放平手机开始标定。", "P2P 直连", "ok");
      };
      dataChannel.onclose = () => {
        if (!wsFallback || wsFallback.readyState !== WebSocket.OPEN) {
          setStatus("WebRTC 通道已断开", "已断开", "warn");
        }
      };
    };

    await pc.setRemoteDescription(new RTCSessionDescription(offerData.sdp));
    const answer = await pc.createAnswer();
    await pc.setLocalDescription(answer);

    await new Promise(resolve => {
      if (pc.iceGatheringState === "complete") return resolve();
      const timer = setTimeout(resolve, 1500);
      pc.onicegatheringstatechange = () => {
        if (pc.iceGatheringState === "complete") { clearTimeout(timer); resolve(); }
      };
    });

    await fetch(`/api/signal?room=${encodeURIComponent(roomId)}&role=phone`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ sdp: pc.localDescription })
    });
  } catch (err) {
    if (!wsFallback) {
      setStatus("信令握手失败：" + err.message, "握手失败", "warn");
    }
  }
}

document.getElementById("btnStart").addEventListener("click", async () => {
  if (started) return;
  try {
    // Must be called directly inside user gesture for iOS Safari
    const stream = await navigator.mediaDevices.getUserMedia({
      audio: {
        echoCancellation: false,
        noiseSuppression: false,
        autoGainControl: false
      },
      video: false
    });

    // Keep mobile screen awake during calibration if supported
    try { if (navigator.wakeLock) wakeLock = await navigator.wakeLock.request("screen"); } catch { }

    const track = stream.getAudioTracks()[0];
    const settings = track.getSettings ? track.getSettings() : {};
    const audioCtx = new (window.AudioContext || window.webkitAudioContext)();
    if (audioCtx.state === "suspended") await audioCtx.resume();

    const source = audioCtx.createMediaStreamSource(stream);

    // IEC 61672 A-weighting biquad chain
    const hp1 = audioCtx.createBiquadFilter(); hp1.type = "highpass"; hp1.frequency.value = 20.6;
    const hp2 = audioCtx.createBiquadFilter(); hp2.type = "highpass"; hp2.frequency.value = 107.7;
    const hp3 = audioCtx.createBiquadFilter(); hp3.type = "highpass"; hp3.frequency.value = 737.9; hp3.Q.value = 0.55;
    const lp1 = audioCtx.createBiquadFilter(); lp1.type = "lowpass"; lp1.frequency.value = 12194;
    const analyser = audioCtx.createAnalyser();
    analyser.fftSize = 2048;
    analyser.smoothingTimeConstant = 0.35;

    source.connect(hp1); hp1.connect(hp2); hp2.connect(hp3); hp3.connect(lp1); lp1.connect(analyser);

    started = true;
    document.getElementById("btnStart").disabled = true;
    document.getElementById("btnAnnoyed").disabled = false;
    setStatus(
      `麦克风就绪 (AGC:${settings.autoGainControl ?? "off"} / NS:${settings.noiseSuppression ?? "off"})，正在连接电脑...`,
      "连接中", ""
    );

    await connectToPc();

    const timeBuf = new Float32Array(analyser.fftSize);
    const freqBuf = new Float32Array(analyser.frequencyBinCount);

    setInterval(() => {
      analyser.getFloatTimeDomainData(timeBuf);
      analyser.getFloatFrequencyData(freqBuf);

      let sumSq = 0;
      for (let i = 0; i < timeBuf.length; i++) sumSq += timeBuf[i] * timeBuf[i];
      const rms = Math.sqrt(sumSq / timeBuf.length);
      const dbfsA = 20 * Math.log10(Math.max(rms, 1e-6)) + 2.0;

      // Narrowband resonance / whine prominence over 80..6000 Hz
      const binHz = audioCtx.sampleRate / analyser.fftSize;
      const minBin = Math.max(2, Math.floor(80 / binHz));
      const maxBin = Math.min(freqBuf.length - 4, Math.floor(6000 / binHz));
      let bestProm = 0, bestHz = 0;
      for (let i = minBin + 4; i <= maxBin - 4; i++) {
        let localSum = 0, cnt = 0;
        for (let k = i - 6; k <= i + 6; k++) {
          if (Math.abs(k - i) <= 1) continue;
          localSum += freqBuf[k]; cnt++;
        }
        const prom = freqBuf[i] - (localSum / cnt);
        if (prom > bestProm) { bestProm = prom; bestHz = i * binHz; }
      }

      document.getElementById("dbVal").textContent = dbfsA.toFixed(1);
      document.getElementById("hzVal").textContent = Math.round(bestHz);
      document.getElementById("tonVal").textContent = bestProm.toFixed(1);
      const pct = Math.max(3, Math.min(100, ((dbfsA + 70) / 60) * 100));
      document.getElementById("barFill").style.width = `${pct}%`;

      sendMetricPacket({
        dbfsA: Number(dbfsA.toFixed(2)),
        rawDbfs: Number(dbfsA.toFixed(2)),
        peakHz: Number(bestHz.toFixed(1)),
        tonalityDb: Number(bestProm.toFixed(2))
      });
    }, 150);
  } catch (err) {
    setStatus("❌ 无法打开麦克风（请确认使用 HTTPS 且已允许麦克风权限）：" + err.message, "权限失败", "warn");
  }
});

document.getElementById("btnAnnoyed").addEventListener("click", () => {
  sendMetricPacket({ annoyed: true });
  setStatus("👂 已向电脑端发送「开始觉得吵了」听感锚点！", null, null);
});
