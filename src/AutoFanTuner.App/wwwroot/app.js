// AutoFan Tuner — Desktop WebView2 UI Controller & Native WebRTC PC Peer

const rpcPending = new Map();
let rpcSeq = 1;

function rpc(action, payload = {}) {
  return new Promise((resolve, reject) => {
    const id = String(rpcSeq++);
    rpcPending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, action, payload });
  });
}

const state = {
  step: 1,
  report: null,
  audioMode: "mobile-cloud",
  speedMode: "Standard",
  isCalibrating: false,
  profile: null,
  currentOpt: null,
  selectedFanId: null,
  activePreset: "Balanced",
  noiseTol: 0.48,
  tempTol: 0.60,
  ambientOffsetC: 0,
  rtcPeer: null,
  rtcPollTimer: null,
  wsRelay: null
};

const liveChart = new window.LiveTelemetryChart(document.getElementById("liveTelemetryCanvas"));
const curveChart = new window.FanCurveChart(document.getElementById("fanCurveCanvas"));

// ==================== Bridge Listener ====================
window.chrome.webview.addEventListener("message", ev => {
  const msg = ev.data;
  if (!msg) return;

  if (msg.type === "response") {
    const p = rpcPending.get(msg.id);
    if (!p) return;
    rpcPending.delete(msg.id);
    if (msg.ok) p.resolve(msg.data);
    else p.reject(new Error(msg.error || "操作失败"));
    return;
  }

  if (msg.type === "event") {
    handleBackendEvent(msg.name, msg.data);
  }
});

function handleBackendEvent(name, data) {
  if (name === "toast") {
    showToast(data.text, data.type || "info");
  } else if (name === "liveTelemetry") {
    updateLiveHardware(data);
  } else if (name === "audioMeter") {
    updateAudioMeter(data);
  } else if (name === "calibrationProgress") {
    updateCalibrationProgress(data);
  } else if (name === "calibrationCompleted") {
    state.isCalibrating = false;
    state.profile = data.profile;
    state.currentOpt = data.defaultResult;
    state.activePreset = "Balanced";
    setCalibratingUi(false);
    showToast("全自动标定完成！已生成最优三档曲线。", "ok");
    goStep(4);
    applyPresetUi("Balanced", false);
    renderOptimizationResult(state.currentOpt);
  } else if (name === "calibrationAborted") {
    state.isCalibrating = false;
    setCalibratingUi(false);
    document.getElementById("calStageBadge").textContent = "已中止";
    document.getElementById("calStatusMsg").textContent = data.reason;
    showToast(data.reason, "error");
  }
}

// ==================== Navigation ====================
function goStep(n) {
  state.step = n;
  document.querySelectorAll(".panel").forEach(p => p.classList.remove("active"));
  document.getElementById(`step-${n}`).classList.add("active");
  document.querySelectorAll(".step-item").forEach(btn => {
    const s = Number(btn.dataset.step);
    btn.classList.toggle("active", s === n);
    btn.classList.toggle("done", s < n);
  });
  if (n === 4 && state.currentOpt) {
    setTimeout(() => curveChart.render(getSelectedPlan()), 30);
  }
}

document.querySelectorAll(".step-item").forEach(btn => {
  btn.addEventListener("click", () => {
    const target = Number(btn.dataset.step);
    if (target === 4 && !state.profile) {
      showToast("请先完成一次标定（或用仿真模式跑一遍），再查看曲线结果。", "info");
      return;
    }
    goStep(target);
  });
});

// ==================== Step 1: Hardware Check ====================
async function runSystemCheck(modeOverride = null) {
  try {
    const report = await rpc("systemCheck", modeOverride ? { mode: modeOverride } : {});
    state.report = report;

    document.getElementById("backendSelect").value = report.activeBackend;
    const pill = document.getElementById("backendPill");
    const modeLabel = {
      CoDriveFanControl: "FanControl 协同驱动",
      DirectLhm: "LHM + PawnIO 直驱",
      Simulated: "内置物理仿真模式"
    }[report.activeBackend] || report.activeBackend;
    pill.textContent = modeLabel;
    pill.className = "pill " + (report.activeBackend === "Simulated" ? "pill-warn" : "pill-ok");

    document.getElementById("stAdmin").textContent = report.isAdmin ? "✅ 管理员" : "⚠️ 标准用户";
    document.getElementById("btnAdmin").classList.toggle("hidden", report.isAdmin);
    document.getElementById("stPawn").textContent = report.pawnIoInstalled ? `✅ 已安装 (${report.pawnIoVersion || "OK"})` : "⚠️ 未检测到";
    document.getElementById("stFc").textContent = report.fanControlFound
      ? `✅ v${report.fanControlVersion || "?"} (${report.fanControlRunning ? "运行中" : "未运行"})`
      : "未检测到安装";

    const warnBox = document.getElementById("warningsBox");
    if (report.warnings && report.warnings.length > 0) {
      warnBox.innerHTML = report.warnings.map(w => `<div>• ${escapeHtml(w)}</div>`).join("");
      warnBox.classList.remove("hidden");
    } else {
      warnBox.classList.add("hidden");
    }

    renderFanList(report.fans || []);
    document.getElementById("sensorSummaryText").textContent =
      `已发现 ${(report.tempSensors || []).length} 个温度传感器 · ${(report.audioDevices || []).length} 个本机麦克风`;

    // Populate WASAPI dropdown
    const sel = document.getElementById("wasapiSelect");
    sel.innerHTML = (report.audioDevices || []).length
      ? report.audioDevices.map(d => `<option value="${escapeHtml(d.id)}" ${d.isDefault ? "selected" : ""}>${escapeHtml(d.name)}</option>`).join("")
      : `<option value="">未检测到本机麦克风</option>`;
  } catch (err) {
    showToast("硬件体检失败: " + err.message, "error");
  }
}

function renderFanList(fans) {
  const visible = fans.filter(f => !f.isHidden);
  document.getElementById("fanCountBadge").textContent = `${visible.length} 组`;
  const host = document.getElementById("fanList");
  if (visible.length === 0) {
    host.innerHTML = `<div class="card muted">未发现可用风扇通道。请尝试以管理员身份重启，或切换至「内置物理仿真体验」预览流程。</div>`;
    return;
  }

  host.innerHTML = visible.map(f => {
    const roleTag = f.role === "Pump"
      ? `<span class="pill pill-warn">💧 水泵保护</span>`
      : f.role === "GpuFan"
        ? `<span class="pill pill-info">🎮 显卡风扇</span>`
        : `<span class="pill pill-ok">🌀 机箱/冷排</span>`;

    return `
      <div class="fan-card ${f.isLocked ? "locked" : ""}" data-fan-id="${escapeHtml(f.id)}">
        <div class="fan-card-top">
          <div>
            <div class="fan-name">${escapeHtml(f.name)}</div>
            <div class="fan-id mono">${escapeHtml(f.fanControlId)}</div>
          </div>
          ${roleTag}
        </div>
        <div class="fan-metrics">
          <span>转速：<strong class="fan-rpm">${Math.round(f.currentRpm || 0)}</strong> RPM</span>
          <span>当前：<strong class="fan-pct">${Math.round(f.currentPercent || 0)}</strong>%</span>
        </div>
        <div class="fan-lock-row">
          <span class="small muted">${escapeHtml(f.lockReason || (f.isLocked ? "已锁定保护" : "参与全自动拟合"))}</span>
          <button class="btn btn-sm ${f.isLocked ? "btn-warn" : "btn-ghost"} btn-toggle-lock" data-id="${escapeHtml(f.id)}" data-locked="${f.isLocked}">
            ${f.isLocked ? "🔒 解锁" : "🔓 锁定"}
          </button>
        </div>
      </div>`;
  }).join("");

  host.querySelectorAll(".btn-toggle-lock").forEach(btn => {
    btn.addEventListener("click", async () => {
      const id = btn.dataset.id;
      const nextLock = btn.dataset.locked !== "true";
      await rpc("setFanLocked", { fanId: id, isLocked: nextLock });
      const fan = state.report.fans.find(x => x.id === id);
      if (fan) {
        fan.isLocked = nextLock;
        fan.lockReason = nextLock ? "用户手动锁定保护" : null;
      }
      renderFanList(state.report.fans);
    });
  });
}

function updateLiveHardware(data) {
  const s = data.snap;
  if (!s) return;
  document.getElementById("stLiveTemp").textContent =
    `CPU ${s.cpuTempC ? s.cpuTempC.toFixed(1) : "-"}°C · GPU ${s.gpuTempC ? s.gpuTempC.toFixed(1) : "-"}°C`;

  (data.fans || []).forEach(f => {
    const card = document.querySelector(`.fan-card[data-fan-id="${CSS.escape(f.id)}"]`);
    if (card) {
      const rpmEl = card.querySelector(".fan-rpm");
      const pctEl = card.querySelector(".fan-pct");
      if (rpmEl) rpmEl.textContent = Math.round(f.currentRpm || 0);
      if (pctEl) pctEl.textContent = Math.round(f.currentPercent || 0);
    }
  });

  if (state.report?.activeBackend === "Simulated") {
    updateAudioMeter({
      dbfsA: s.audioDbfsA,
      peakFrequencyHz: s.audioPeakHz,
      tonalityProminenceDb: s.audioTonalityDb,
      source: "内置声学仿真源"
    });
  }
}

// ==================== Step 2: Audio Setup & Native WebRTC PC Peer ====================
document.querySelectorAll(".tab-btn").forEach(btn => {
  btn.addEventListener("click", async () => {
    document.querySelectorAll(".tab-btn").forEach(b => b.classList.remove("active"));
    document.querySelectorAll(".audio-pane").forEach(p => p.classList.remove("active"));
    btn.classList.add("active");
    const mode = btn.dataset.audio;
    state.audioMode = mode;
    document.getElementById(`pane-${mode}`).classList.add("active");

    if (mode === "none") {
      stopWebRtcSession();
      await rpc("selectAudio", { mode: "none" });
      document.getElementById("audioSourcePill").textContent = "无麦经验估算";
    }
  });
});

document.getElementById("btnStartWasapi").addEventListener("click", async () => {
  try {
    stopWebRtcSession();
    const deviceId = document.getElementById("wasapiSelect").value;
    const res = await rpc("selectAudio", { mode: "wasapi", deviceId });
    document.getElementById("audioSourcePill").textContent = res.sourceName;
    document.getElementById("audioSourcePill").className = "pill pill-ok";
    showToast("已开启电脑本机麦克风收音！", "ok");
  } catch (err) {
    showToast("开启本机麦克风失败: " + err.message, "error");
  }
});

document.getElementById("btnStartLan").addEventListener("click", async () => {
  try {
    stopWebRtcSession();
    const res = await rpc("selectAudio", { mode: "mobile-lan" });
    document.getElementById("lanQrContainer").innerHTML = res.qrSvg;
    document.getElementById("lanQrUrl").textContent = res.url;
    document.getElementById("lanInfoText").innerHTML =
      `已监听局域网 <code>${escapeHtml(res.url)}</code> · iOS 证书下载：<code>${escapeHtml(res.certUrl)}</code>`;
    const certLink = document.getElementById("lanCertLink");
    certLink.href = res.certUrl;
    certLink.classList.remove("hidden");
    showToast("本地局域网 HTTPS 服务已启动，请手机扫码。", "ok");
  } catch (err) {
    showToast("启动本地 HTTPS 服务失败: " + err.message, "error");
  }
});

// Native WebView2 Chromium WebRTC PC Peer + WSS fallback for EdgeOne Pages / Tencent Cloud Docker
document.getElementById("btnConnectCloud").addEventListener("click", async () => {
  const relayUrl = document.getElementById("cloudRelayInput").value.trim().replace(/\/+$/, "");
  if (!relayUrl || !relayUrl.startsWith("https://")) {
    showToast("请先输入有效的 https:// 采音页地址（如 EdgeOne Pages 或自建腾讯云 HTTPS 域名）。", "error");
    return;
  }
  localStorage.setItem("autofan_relay_url", relayUrl);

  try {
    stopWebRtcSession();
    const res = await rpc("selectAudio", { mode: "mobile-cloud", relayUrl });
    document.getElementById("cloudQrContainer").innerHTML = res.qrSvg;
    document.getElementById("cloudQrUrl").textContent = res.url;
    document.getElementById("cloudRoomInfo").textContent = `房间号：${res.roomId} · 等待手机扫码握手...`;
    await startPcWebRtcPeer(relayUrl, res.roomId);
  } catch (err) {
    showToast("初始化扫码会话失败: " + err.message, "error");
  }
});

async function startPcWebRtcPeer(relayUrl, roomId) {
  const statusEl = document.getElementById("rtcStatusText");
  statusEl.textContent = "正在创建 WebRTC 局域网通道...";

  const pc = new RTCPeerConnection({
    iceServers: [{ urls: "stun:stun.qq.com:3478" }, { urls: "stun:stun.l.google.com:19302" }]
  });
  state.rtcPeer = pc;

  const dc = pc.createDataChannel("autofan-metrics", { ordered: false, maxRetransmits: 0 });
  dc.onopen = () => {
    statusEl.textContent = "✅ 已直连（WebRTC 局域网 P2P）";
    statusEl.style.color = "#34d399";
    showToast("手机已通过 WebRTC P2P 直连电脑！", "ok");
  };
  dc.onmessage = ev => handleIncomingMobilePacket(ev.data, "WebRTC P2P");

  const offer = await pc.createOffer();
  await pc.setLocalDescription(offer);

  // Wait briefly for local host ICE candidates to gather
  await new Promise(r => {
    if (pc.iceGatheringState === "complete") return r();
    const timer = setTimeout(r, 1500);
    pc.onicegatheringstatechange = () => {
      if (pc.iceGatheringState === "complete") { clearTimeout(timer); r(); }
    };
  });

  // Post Offer to signaling endpoint (supported by both EdgeOne Pages Function & relay-docker)
  try {
    await fetch(`${relayUrl}/api/signal?room=${encodeURIComponent(roomId)}&role=pc`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ sdp: pc.localDescription })
    });
    statusEl.textContent = "等待手机扫码授权麦克风...";
  } catch (e) {
    statusEl.textContent = "⚠️ 无法访问信令地址（请检查 HTTPS 域名是否已部署）";
    return;
  }

  // Also open optional WSS fallback if self-hosted Docker relay supports /ws
  try {
    const wsUrl = relayUrl.replace(/^https:/, "wss:") + `/ws?room=${encodeURIComponent(roomId)}&role=pc`;
    const ws = new WebSocket(wsUrl);
    state.wsRelay = ws;
    ws.onmessage = ev => {
      if (dc.readyState !== "open") handleIncomingMobilePacket(ev.data, "WSS 中继");
    };
  } catch { }

  // Poll for phone Answer
  state.rtcPollTimer = setInterval(async () => {
    if (!state.rtcPeer || state.rtcPeer.remoteDescription) return;
    try {
      const resp = await fetch(`${relayUrl}/api/signal?room=${encodeURIComponent(roomId)}&role=phone`);
      if (resp.ok) {
        const data = await resp.json();
        if (data && data.sdp) {
          await pc.setRemoteDescription(new RTCSessionDescription(data.sdp));
          clearInterval(state.rtcPollTimer);
          statusEl.textContent = "握手完成，建立数据通道中...";
        }
      }
    } catch { }
  }, 1200);
}

function handleIncomingMobilePacket(raw, transport) {
  try {
    const pkt = typeof raw === "string" ? JSON.parse(raw) : raw;
    rpc("pushMobileAudio", { ...pkt, transport });
  } catch { }
}

function stopWebRtcSession() {
  if (state.rtcPollTimer) { clearInterval(state.rtcPollTimer); state.rtcPollTimer = null; }
  if (state.rtcPeer) { try { state.rtcPeer.close(); } catch { } state.rtcPeer = null; }
  if (state.wsRelay) { try { state.wsRelay.close(); } catch { } state.wsRelay = null; }
}

function updateAudioMeter(sample) {
  const db = Number(sample.dbfsA ?? -70);
  document.getElementById("meterDbfs").textContent = db.toFixed(1);
  document.getElementById("meterPeakHz").textContent = Math.round(sample.peakFrequencyHz || 0);
  document.getElementById("meterTonality").textContent = Number(sample.tonalityProminenceDb || 0).toFixed(1);
  const pct = Math.max(2, Math.min(100, ((db + 70) / 60) * 100));
  document.getElementById("meterBarFill").style.width = `${pct}%`;

  const pill = document.getElementById("audioSourcePill");
  if (sample.source) {
    pill.textContent = sample.source;
    pill.className = "pill pill-ok";
  }
}

document.getElementById("btnPreflight").addEventListener("click", async () => {
  const msgEl = document.getElementById("preflightMsg");
  msgEl.textContent = "正在切换测试风扇转速并监测麦克风阶跃响应（约 5 秒）...";
  try {
    const res = await rpc("preflightAudio");
    msgEl.textContent = res.message;
    msgEl.style.color = res.passed ? "#34d399" : "#fbbf24";
    showToast(res.message, res.passed ? "ok" : "error");
  } catch (err) {
    msgEl.textContent = "质检失败: " + err.message;
    showToast(err.message, "error");
  }
});

// ==================== Step 3: Adaptive Calibration ====================
document.querySelectorAll(".speed-card").forEach(card => {
  card.addEventListener("click", () => {
    document.querySelectorAll(".speed-card").forEach(c => c.classList.remove("active"));
    card.classList.add("active");
    state.speedMode = card.dataset.speed;
  });
});

document.getElementById("btnStartCal").addEventListener("click", async () => {
  try {
    liveChart.reset();
    state.isCalibrating = true;
    setCalibratingUi(true);
    await rpc("startCalibration", { speedMode: state.speedMode });
  } catch (err) {
    state.isCalibrating = false;
    setCalibratingUi(false);
    showToast("无法启动标定: " + err.message, "error");
  }
});

document.getElementById("btnEmergencyStop").addEventListener("click", () => {
  rpc("stopCalibration");
});

document.getElementById("btnMarkAnnoyed").addEventListener("click", () => {
  rpc("markAnnoyed");
  showToast("已记录当前风扇主观听感拐点！", "ok");
});

function setCalibratingUi(running) {
  document.getElementById("btnEmergencyStop").classList.toggle("hidden", !running);
  document.getElementById("btnStartCal").disabled = running;
  document.getElementById("btnMarkAnnoyed").disabled = !running;
  document.getElementById("btnBackTo2").disabled = running;
}

function updateCalibrationProgress(ev) {
  document.getElementById("calStageBadge").textContent = ev.stage || "运行中";
  document.getElementById("calStatusMsg").textContent = ev.message || "";
  document.getElementById("calPercentText").textContent = `${Math.round(ev.overallPercent || 0)}%`;
  document.getElementById("calProgressFill").style.width = `${ev.overallPercent || 0}%`;

  const conv = document.getElementById("calConvBadge");
  if (ev.convergenceStatus) {
    conv.textContent = ev.convergenceStatus;
    conv.className = "pill pill-ok";
  }

  const s = ev.telemetry;
  if (s) {
    document.getElementById("kpiCpu").textContent = `${s.cpuTempC.toFixed(1)}°C / ${Math.round(s.cpuClockMhz)} MHz`;
    document.getElementById("kpiGpu").textContent = `${s.gpuTempC.toFixed(1)}°C / ${Math.round(s.gpuClockMhz)} MHz`;
    document.getElementById("kpiNoise").textContent = `+${s.audioDeltaDba.toFixed(1)} dBA` +
      (s.audioTonalityDb >= 8 ? ` ⚠️ 共振 ${Math.round(s.audioPeakHz)}Hz` : "");
    liveChart.push(s.cpuTempC, s.gpuTempC, s.audioDeltaDba);
  }
}

// ==================== Step 4: Optimization & Export ====================
const presetDefaults = {
  Quiet: { noise: 18, temp: 22 },
  Balanced: { noise: 48, temp: 60 },
  Performance: { noise: 85, temp: 94 }
};

document.querySelectorAll(".preset-card").forEach(card => {
  card.addEventListener("click", () => applyPresetUi(card.dataset.preset, true));
});

function applyPresetUi(preset, triggerSolve) {
  state.activePreset = preset;
  document.querySelectorAll(".preset-card").forEach(c => c.classList.toggle("active", c.dataset.preset === preset));
  const def = presetDefaults[preset];
  if (def) {
    state.noiseTol = def.noise / 100;
    state.tempTol = def.temp / 100;
    document.getElementById("slNoiseTol").value = def.noise;
    document.getElementById("slTempTol").value = def.temp;
    document.getElementById("lblNoiseTol").textContent = `${def.noise}%`;
    document.getElementById("lblTempTol").textContent = `${def.temp}%`;
  }
  if (triggerSolve) solveNow(false);
}

["slNoiseTol", "slTempTol", "slAmbOffset"].forEach(id => {
  document.getElementById(id).addEventListener("input", () => {
    const n = Number(document.getElementById("slNoiseTol").value);
    const t = Number(document.getElementById("slTempTol").value);
    const a = Number(document.getElementById("slAmbOffset").value);
    state.noiseTol = n / 100;
    state.tempTol = t / 100;
    state.ambientOffsetC = a;
    document.getElementById("lblNoiseTol").textContent = `${n}%`;
    document.getElementById("lblTempTol").textContent = `${t}%`;
    document.getElementById("lblAmbOffset").textContent = `${a >= 0 ? "+" : ""}${a}°C`;

    if (id !== "slAmbOffset") {
      state.activePreset = "Custom";
      document.querySelectorAll(".preset-card").forEach(c => c.classList.remove("active"));
    }
    solveNow(true);
  });
});

async function solveNow(overrideSliders) {
  if (!state.profile) return;
  try {
    const opt = await rpc("solveCurves", {
      preset: state.activePreset,
      noiseTolerance: state.noiseTol,
      tempThrottleTolerance: state.tempTol,
      ambientTempOffsetC: state.ambientOffsetC,
      overrideSliders
    });
    state.currentOpt = opt;
    renderOptimizationResult(opt);
  } catch (err) {
    showToast("重新拟合失败: " + err.message, "error");
  }
}

function renderOptimizationResult(opt) {
  if (!opt) return;
  document.getElementById("outTemp").textContent =
    `CPU ${opt.estimatedFullLoadCpuTempC.toFixed(1)}°C / GPU ${opt.estimatedFullLoadGpuTempC.toFixed(1)}°C`;
  document.getElementById("outNoise").textContent = `+${opt.estimatedFullLoadDeltaDba.toFixed(1)} dBA`;
  document.getElementById("outClock").textContent =
    `CPU ${opt.estimatedCpuClockRetentionPct.toFixed(0)}% / GPU ${opt.estimatedGpuClockRetentionPct.toFixed(0)}%`;
  document.getElementById("summaryBanner").textContent = opt.summaryText;

  const plans = opt.fanPlans || [];
  if (!state.selectedFanId || !plans.some(p => p.fanId === state.selectedFanId)) {
    const firstActive = plans.find(p => !p.isLockedPump) || plans[0];
    state.selectedFanId = firstActive?.fanId || null;
  }

  const listEl = document.getElementById("fanPlanList");
  listEl.innerHTML = plans.map(p => {
    const typeLabel = p.isLockedPump ? "水泵锁定" :
      p.curveType === "Mix" ? "Mix 混合" :
        p.curveType === "Flat" ? "恒定静音" : "Graph 曲线";
    const pillCls = p.isLockedPump ? "pill-warn" : p.curveType === "Mix" ? "pill-ok" : "pill-info";
    return `
      <div class="plan-item ${p.fanId === state.selectedFanId ? "active" : ""}" data-id="${escapeHtml(p.fanId)}">
        <div class="plan-item-head">
          <strong>${escapeHtml(p.fanName)}</strong>
          <span class="pill ${pillCls}">${typeLabel}</span>
        </div>
        <div class="small muted">
          ${p.isLockedPump ? "保留原 100% 恒定配置" : `待机 ${Math.round(p.targetIdlePercent)}% → 满载 ${Math.round(p.targetLoadPercent)}%`}
          ${(p.avoidBands || []).length > 0 ? " · ⚠️含共振避让" : ""}
        </div>
      </div>`;
  }).join("");

  listEl.querySelectorAll(".plan-item").forEach(el => {
    el.addEventListener("click", () => {
      state.selectedFanId = el.dataset.id;
      renderOptimizationResult(state.currentOpt);
    });
  });

  renderSelectedPlanDetail(getSelectedPlan());
}

function getSelectedPlan() {
  return state.currentOpt?.fanPlans?.find(p => p.fanId === state.selectedFanId) || null;
}

function renderSelectedPlanDetail(plan) {
  if (!plan) return;
  document.getElementById("selectedFanTitle").textContent = plan.fanName;
  const c0 = plan.curves && plan.curves[0];
  document.getElementById("selectedFanMeta").textContent = c0
    ? `曲线名：${plan.primaryCurveName} · 滞回 ±${c0.hysteresisUpC}°C · 升速延时 ${c0.responseTimeUpSec}s / 降速 ${c0.responseTimeDownSec}s`
    : `曲线名：${plan.primaryCurveName}`;
  document.getElementById("selectedFanCurveType").textContent =
    plan.isLockedPump ? "水泵锁定" : `${plan.curveType} 曲线`;
  document.getElementById("selectedFanRationale").textContent = "💡 拟合解读：" + plan.explanation;
  curveChart.render(plan);
}

document.getElementById("btnExportFc").addEventListener("click", async () => {
  try {
    const activatePreset = document.getElementById("activatePresetSelect").value;
    const res = await rpc("exportFanControl", {
      ambientTempOffsetC: state.ambientOffsetC,
      includeCustom: state.activePreset === "Custom",
      noiseTolerance: state.noiseTol,
      tempThrottleTolerance: state.tempTol,
      activatePreset
    });
    showToast(res.message, "ok");
  } catch (err) {
    showToast("导出失败: " + err.message, "error");
  }
});

document.getElementById("btnRestoreBackup").addEventListener("click", async () => {
  try {
    const res = await rpc("restoreBackup");
    showToast(`已成功还原备份：${res.backupPath}`, "ok");
  } catch (err) {
    showToast(err.message, "error");
  }
});

document.getElementById("btnOpenCsvModal").addEventListener("click", () => {
  if (!state.currentOpt) return;
  const rows = state.currentOpt.fanPlans.map(p => {
    const c = p.curves && p.curves[0];
    const pts = c ? c.points.map(x => `${x.tempC}°C→${x.percent}%`).join(" / ") : `恒定 ${Math.round(p.flatPercent)}%`;
    const dyn = c ? `滞回 ${c.hysteresisUpC}°C · 延时 ${c.responseTimeUpSec}s/${c.responseTimeDownSec}s` : "-";
    return `<tr>
      <td><strong>${escapeHtml(p.fanName)}</strong></td>
      <td>${escapeHtml(p.curveType)}</td>
      <td class="mono">${escapeHtml(pts)}</td>
      <td>${escapeHtml(dyn)}</td>
      <td>${escapeHtml(p.explanation)}</td>
    </tr>`;
  }).join("");

  document.getElementById("tableModalBody").innerHTML = `
    <table class="param-table">
      <thead><tr><th>风扇</th><th>类型</th><th>温度 → 转速采样点</th><th>防抖参数</th><th>算法说明</th></tr></thead>
      <tbody>${rows}</tbody>
    </table>`;
  document.getElementById("tableModal").classList.remove("hidden");
});

document.getElementById("btnCloseModal").addEventListener("click", () => {
  document.getElementById("tableModal").classList.add("hidden");
});

// ==================== Wire Buttons & Init ====================
document.getElementById("btnAdmin").addEventListener("click", () => rpc("relaunchAsAdmin"));
document.getElementById("btnRescan").addEventListener("click", () => runSystemCheck(document.getElementById("backendSelect").value));
document.getElementById("backendSelect").addEventListener("change", e => runSystemCheck(e.target.value));
document.getElementById("btnNextTo2").addEventListener("click", () => goStep(2));
document.getElementById("btnBackTo1").addEventListener("click", () => goStep(1));
document.getElementById("btnNextTo3").addEventListener("click", () => goStep(3));
document.getElementById("btnBackTo2").addEventListener("click", () => goStep(2));

document.getElementById("btnLoadSaved").addEventListener("click", () => {
  if (state.profile && state.currentOpt) {
    goStep(4);
    renderOptimizationResult(state.currentOpt);
  }
});

function showToast(text, type = "info") {
  const host = document.getElementById("toastHost");
  const el = document.createElement("div");
  el.className = `toast ${type}`;
  el.textContent = text;
  host.appendChild(el);
  setTimeout(() => el.remove(), 4600);
}

function escapeHtml(s) {
  return String(s ?? "").replace(/[&<>"']/g, m => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;" }[m]));
}

window.addEventListener("resize", () => {
  if (state.step === 4 && state.currentOpt) curveChart.render(getSelectedPlan());
  if (state.step === 3) liveChart.draw();
});

// Boot
(async function init() {
  const savedRelay = localStorage.getItem("autofan_relay_url");
  if (savedRelay) document.getElementById("cloudRelayInput").value = savedRelay;

  await runSystemCheck();
  try {
    const saved = await rpc("getSavedProfile");
    if (saved && saved.hasProfile) {
      state.profile = saved.profile;
      state.currentOpt = saved.defaultResult;
      document.getElementById("btnLoadSaved").classList.remove("hidden");
    }
  } catch { }
})();
