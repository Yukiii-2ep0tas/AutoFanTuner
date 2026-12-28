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
let audioCtx = null;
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

async function acquireWakeLock() {
  try {
    if ("wakeLock" in navigator && !wakeLock) {
      wakeLock = await navigator.wakeLock.request("screen");
      wakeLock.addEventListener("release", () => { wakeLock = null; });
    }
  } catch { }
}

document.addEventListener("visibilitychange", async () => {
  if (document.visibilityState === "visible" && started) {
    await acquireWakeLock();
    try {
      if (audioCtx && audioCtx.state === "suspended") await audioCtx.resume();
    } catch { }
  }
});

function buildIecAWeightingChain(ctx) {
  // W3C Web Audio BiquadFilterNode uses Q in dB for highpass/lowpass: Q_dB = 20 * log10(Q_linear)
  const qDoublePoleDb = 20 * Math.log10(0.5);       // -6.0206 dB (linear Q = 0.5)
  const qPairedPoleDb = 20 * Math.log10(0.3333333); // -9.5424 dB (linear Q = 0.33333)

  const hp1 = ctx.createBiquadFilter();
  hp1.type = "highpass";
  hp1.frequency.value = 20.598997;
  hp1.Q.value = qDoublePoleDb;

  const hp23 = ctx.createBiquadFilter();
  hp23.type = "highpass";
  hp23.frequency.value = 281.838;
  hp23.Q.value = qPairedPoleDb;

  const lp4 = ctx.createBiquadFilter();
  lp4.type = "lowpass";
  lp4.frequency.value = 12194.217;
  lp4.Q.value = qDoublePoleDb;

  const normGain = ctx.createGain();
  let g1k = 0.7943;
  try {
    const f1k = new Float32Array([1000]);
    const m1 = new Float32Array(1), m2 = new Float32Array(1), m3 = new Float32Array(1), ph = new Float32Array(1);
    hp1.getFrequencyResponse(f1k, m1, ph);
    hp23.getFrequencyResponse(f1k, m2, ph);
    lp4.getFrequencyResponse(f1k, m3, ph);
    const prod = m1[0] * m2[0] * m3[0];
    if (Number.isFinite(prod) && prod > 1e-4) g1k = prod;
  } catch { }
  normGain.gain.value = 1.0 / g1k;

  hp1.connect(hp23);
  hp23.connect(lp4);
  lp4.connect(normGain);
  return { input: hp1, output: normGain };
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

    await acquireWakeLock();

    audioCtx = new (window.AudioContext || window.webkitAudioContext)();
    if (audioCtx.state === "suspended") await audioCtx.resume();

    const source = audioCtx.createMediaStreamSource(stream);
    const aChain = buildIecAWeightingChain(audioCtx);

    const rawAnalyser = audioCtx.createAnalyser();
    rawAnalyser.fftSize = 4096;
    const analyser = audioCtx.createAnalyser();
    analyser.fftSize = 4096;
    analyser.smoothingTimeConstant = 0.25;

    source.connect(rawAnalyser);
    source.connect(aChain.input);
    aChain.output.connect(analyser);

    started = true;
    document.getElementById("btnStart").disabled = true;
    setConn("连接中", "", "握手中");

    await connectToPc();

    const timeBuf = new Float32Array(analyser.fftSize);
    const rawTimeBuf = new Float32Array(rawAnalyser.fftSize);
    const freqBuf = new Float32Array(analyser.frequencyBinCount);

    // Continuous energy integration (Leq) at 42ms stride (~100% coverage of audio timeline)
    let accASq = 0;
    let accRawSq = 0;
    let accFrames = 0;

    setInterval(() => {
      if (audioCtx && audioCtx.state === "suspended") {
        audioCtx.resume().catch(() => { });
        return;
      }
      analyser.getFloatTimeDomainData(timeBuf);
      rawAnalyser.getFloatTimeDomainData(rawTimeBuf);
      let sA = 0, sR = 0;
      for (let i = 0; i < timeBuf.length; i++) {
        sA += timeBuf[i] * timeBuf[i];
        sR += rawTimeBuf[i] * rawTimeBuf[i];
      }
      accASq += sA / timeBuf.length;
      accRawSq += sR / rawTimeBuf.length;
      accFrames++;
    }, 42);

    setInterval(() => {
      if (accFrames === 0) return;
      const rmsA = Math.sqrt(accASq / accFrames);
      const rmsRaw = Math.sqrt(accRawSq / accFrames);
      accASq = 0;
      accRawSq = 0;
      accFrames = 0;

      const dbfsA = Math.max(-96, 20 * Math.log10(Math.max(rmsA, 1e-6)));
      const rawDbfs = Math.max(-96, 20 * Math.log10(Math.max(rmsRaw, 1e-6)));

      analyser.getFloatFrequencyData(freqBuf);
      const binHz = audioCtx.sampleRate / analyser.fftSize;
      const minBin = Math.max(4, Math.floor(80 / binHz));
      const maxBin = Math.min(freqBuf.length - 6, Math.floor(6000 / binHz));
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
      const pct = Math.max(3, Math.min(100, ((dbfsA + 85) / 65) * 100));
      document.getElementById("barFill").style.width = `${pct}%`;

      sendMetricPacket({
        dbfsA: Number(dbfsA.toFixed(2)),
        rawDbfs: Number(rawDbfs.toFixed(2)),
        peakHz: Number(bestHz.toFixed(1)),
        tonalityDb: Number(Math.max(0, bestProm).toFixed(2))
      });
    }, 150);
  } catch {
    setConn("权限失败", "warn", "失败");
  }
});
