// AutoFan Tuner Mobile Mic Collector (Zero Emoji, Lucide Icons, Exact IEC 61672-1 A-Weighting)

if (window.lucide && typeof window.lucide.createIcons === "function") {
  window.lucide.createIcons();
}

const params = new URLSearchParams(location.search);
const roomId = (params.get("room") || "").trim().toUpperCase();
document.getElementById("roomVal").textContent = roomId || "--";

let dataChannel = null;
let wsFallback = null;
let wakeLock = null;
let started = false;

const connPill = document.getElementById("connPill");
const modeVal = document.getElementById("modeVal");

function setConn(pillText, pillCls, modeText) {
  if (pillText) {
    connPill.textContent = pillText;
    connPill.className = "pill " + (pillCls || "");
  }
  if (modeText) modeVal.textContent = modeText;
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
    setConn("无房间号", "warn", "请重扫");
    return;
  }

  try {
    const wsUrl = location.origin.replace(/^http/, "ws") + `/ws?room=${encodeURIComponent(roomId)}&role=phone`;
    const ws = new WebSocket(wsUrl);
    ws.onopen = () => {
      wsFallback = ws;
      if (!dataChannel || dataChannel.readyState !== "open") {
        setConn("已连接", "ok", "WSS 中继");
      }
    };
  } catch { }

  try {
    const resp = await fetch(`/api/signal?room=${encodeURIComponent(roomId)}&role=pc`);
    if (!resp.ok) {
      if (!wsFallback) setConn("等待电脑", "warn", "未就绪");
      return;
    }
    const offerData = await resp.json();
    if (!offerData || !offerData.sdp) return;

    const pc = new RTCPeerConnection({
      iceServers: [{ urls: "stun:stun.qq.com:3478" }, { urls: "stun:stun.l.google.com:19302" }]
    });

    pc.ondatachannel = ev => {
      dataChannel = ev.channel;
      dataChannel.onopen = () => setConn("P2P 直连", "ok", "WebRTC");
      dataChannel.onclose = () => {
        if (!wsFallback || wsFallback.readyState !== WebSocket.OPEN) {
          setConn("已断开", "warn", "断开");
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
  } catch {
    if (!wsFallback) setConn("握手失败", "warn", "失败");
  }
}

document.getElementById("btnStart").addEventListener("click", async () => {
  if (started) return;
  try {
    const stream = await navigator.mediaDevices.getUserMedia({
      audio: { echoCancellation: false, noiseSuppression: false, autoGainControl: false },
      video: false
    });

    try { if (navigator.wakeLock) wakeLock = await navigator.wakeLock.request("screen"); } catch { }

    const audioCtx = new (window.AudioContext || window.webkitAudioContext)();
    if (audioCtx.state === "suspended") await audioCtx.resume();

    const source = audioCtx.createMediaStreamSource(stream);
    const hp1 = audioCtx.createBiquadFilter(); hp1.type = "highpass"; hp1.frequency.value = 20.6; hp1.Q.value = 0.5;
    const hp23 = audioCtx.createBiquadFilter(); hp23.type = "highpass"; hp23.frequency.value = 281.84; hp23.Q.value = 0.3333;
    const lp4 = audioCtx.createBiquadFilter(); lp4.type = "lowpass"; lp4.frequency.value = 12194.2; lp4.Q.value = 0.5;
    const analyser = audioCtx.createAnalyser();
    analyser.fftSize = 2048;
    analyser.smoothingTimeConstant = 0.35;

    source.connect(hp1); hp1.connect(hp23); hp23.connect(lp4); lp4.connect(analyser);

    started = true;
    document.getElementById("btnStart").disabled = true;
    document.getElementById("btnAnnoyed").disabled = false;
    setConn("连接中", "", "握手中");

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
  } catch {
    setConn("权限失败", "warn", "失败");
  }
});

document.getElementById("btnAnnoyed").addEventListener("click", () => {
  sendMetricPacket({ annoyed: true });
});
