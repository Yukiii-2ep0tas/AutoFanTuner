// AutoFan Tuner v3.0 — Staged Calibration, Interactive Side-View Chassis SVG, Spinning RPM Rotors & Metric Card Grids

const rpcPending = new Map();
let rpcSeq = 1;

function rpc(action, payload = {}) {
  return new Promise((resolve, reject) => {
    const id = String(rpcSeq++);
    rpcPending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, action, payload });
  });
}

function renderIcons() {
  if (window.lucide && typeof window.lucide.createIcons === "function") {
    window.lucide.createIcons();
  }
}

async function runButtonAction(btn, asyncFn, opts = {}) {
  if (!btn || btn.classList.contains("is-busy")) return;
  const origHtml = btn.innerHTML;
  btn.classList.add("is-busy");
  btn.disabled = true;
  btn.innerHTML = `<i data-lucide="loader-2" class="spin"></i><span>${escapeHtml(opts.busyText || "执行中...")}</span>`;
  renderIcons();

  try {
    const result = await asyncFn();
    btn.classList.remove("is-busy");
    btn.disabled = false;
    btn.innerHTML = origHtml;
    renderIcons();

    if (opts.onSuccess) {
      const msg = typeof opts.onSuccess === "function" ? opts.onSuccess(result) : opts.onSuccess;
      if (msg) showResultDialog("ok", opts.successTitle || "执行成功", msg, false);
    }
    return result;
  } catch (err) {
    btn.classList.remove("is-busy");
    btn.disabled = false;
    btn.innerHTML = origHtml;
    renderIcons();

    showResultDialog("error", opts.errorTitle || "执行失败", err.message || "未知错误", true);
    throw err;
  }
}

function showResultDialog(kind, title, message, showLogBtn = false) {
  const modal = document.getElementById("resultModal");
  const iconWrap = document.getElementById("resultIconWrap");
  const iconName = kind === "ok" ? "check-circle-2" : kind === "warn" ? "alert-triangle" : "x-circle";
  iconWrap.className = `dialog-icon ${kind}`;
  iconWrap.innerHTML = `<i data-lucide="${iconName}"></i>`;
  document.getElementById("resultTitle").textContent = title;
  document.getElementById("resultMessage").textContent = message;
  document.getElementById("btnResultLogs").classList.toggle("hidden", !showLogBtn);
  modal.classList.remove("hidden");
  renderIcons();
}

const PLACEMENT_LABELS = {
  Unassigned: "待定位",
  Top: "顶部",
  Front: "前部",
  Rear: "背部",
  Bottom: "底部",
  Gpu: "显卡",
  Pump: "水泵"
};

const state = {
  step: 1,
  subStage: 1,         // 1 = Acoustic & Placement, 2 = Thermal Burn-In, 3 = Transient
  completedStage: 0,   // 0, 1, 2, 3
  report: null,
  fans: [],            // live fan channels array
  fanRpms: {},         // fanId -> live RPM
  fanDba: {},          // fanId -> latest measured ΔdBA
  placements: {},      // fanId -> FanPlacement string
  activeSweepingFanId: null,
  audioMode: "mobile-lan",
  audioConnected: false,
  audioSourceName: "",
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
  wsRelay: null,
  logs: [],
  errLogCount: 0
};

const liveChart = new window.LiveTelemetryChart(document.getElementById("liveTelemetryCanvas"));
const curveChart = new window.FanCurveChart(document.getElementById("fanCurveCanvas"));

// ==================== Spinning 5-Blade SVG Rotor Helper ====================
function rpmToSpinVars(rpm) {
  const r = Number(rpm || 0);
  if (r < 80) return { dur: "0s", play: "paused" };
  // Visual period scales cleanly from 2.2s (300 RPM) down to 0.22s (3200 RPM)
  const durSec = Math.max(0.20, Math.min(2.4, 720 / r));
  return { dur: `${durSec.toFixed(2)}s`, play: "running" };
}

function fanRotorHtml(fanId, rpm, isPump = false, isSmall = false) {
  const { dur, play } = rpmToSpinVars(rpm);
  return `
    <div class="rotor-wrap ${isPump ? "is-pump" : ""} ${isSmall ? "is-sm" : ""}" data-rotor-fan="${escapeHtml(fanId)}">
      <svg class="rotor-svg" style="--rpm-dur:${dur};--rpm-play:${play}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
        <circle cx="12" cy="12" r="2.2" fill="currentColor"/>
        <path d="M12 9.8C12 6.2 14.6 3.5 16.4 5.2C17.8 6.5 15.6 9.8 13.7 10.6"/>
        <path d="M14.2 12C17.8 12 20.5 14.6 18.8 16.4C17.5 17.8 14.2 15.6 13.4 13.7"/>
        <path d="M12 14.2C12 17.8 9.4 20.5 7.6 18.8C6.2 17.5 8.4 14.2 10.3 13.4"/>
        <path d="M9.8 12C6.2 12 3.5 9.4 5.2 7.6C6.5 6.2 9.8 8.4 10.6 10.3"/>
      </svg>
    </div>`;
}

function updateLiveRotors(rpmMap) {
  if (!rpmMap) return;
  for (const [fanId, rpm] of Object.entries(rpmMap)) {
    state.fanRpms[fanId] = Number(rpm || 0);
    const { dur, play } = rpmToSpinVars(rpm);
    document.querySelectorAll(`[data-rotor-fan="${CSS.escape(fanId)}"] .rotor-svg`).forEach(svg => {
      svg.style.setProperty("--rpm-dur", dur);
      svg.style.setProperty("--rpm-play", play);
    });
    document.querySelectorAll(`[data-rpm-text="${CSS.escape(fanId)}"]`).forEach(el => {
      el.innerHTML = `${Math.round(rpm || 0)} <small>RPM</small>`;
    });
    document.querySelectorAll(`[data-chip-rpm="${CSS.escape(fanId)}"]`).forEach(el => {
      el.textContent = `${Math.round(rpm || 0)}`;
    });
  }
}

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
  } else if (name === "logEntry") {
    appendLogEntry(data);
  } else if (name === "liveTelemetry") {
    updateLiveHardware(data);
  } else if (name === "audioMeter") {
    updateAudioMeter(data);
  } else if (name === "preflightProgress") {
    const badge = document.getElementById("preflightBadge");
    badge.className = "status-pill info";
    badge.innerHTML = `<i data-lucide="activity"></i><span>${escapeHtml(data.message || data.convergenceStatus || "校验中")}</span>`;
    badge.classList.remove("hidden");
    renderIcons();
  } else if (name === "calibrationProgress") {
    updateCalibrationProgress(data);
  } else if (name === "stageCompleted") {
    handleStageCompleted(data);
  } else if (name === "calibrationAborted") {
    state.isCalibrating = false;
    state.activeSweepingFanId = null;
    setCalibratingUi(false);
    document.getElementById("sweepPromptBanner").classList.add("hidden");
    setDot("dotStep3", "warn");
    document.getElementById("calStatusMsg").textContent = data.reason;
    renderChassisAndDock();
    showResultDialog("warn", "测算已中止", data.reason, true);
  }
}

function setDot(id, cls) {
  const el = document.getElementById(id);
  if (el) el.className = "tl-dot " + (cls || "");
}

// ==================== Live Log Panel ====================
function appendLogEntry(entry) {
  state.logs.push(entry);
  if (state.logs.length > 600) state.logs.shift();
  if (entry.level === "ERROR") {
    state.errLogCount++;
    const badge = document.getElementById("logErrBadge");
    badge.textContent = state.errLogCount;
    badge.classList.remove("hidden");
  }
  const modal = document.getElementById("logModal");
  if (!modal.classList.contains("hidden")) renderLogLine(entry);
}

function renderAllLogs() {
  const body = document.getElementById("logListBody");
  body.innerHTML = "";
  state.logs.forEach(renderLogLine);
  body.scrollTop = body.scrollHeight;
}

function renderLogLine(e) {
  const body = document.getElementById("logListBody");
  const div = document.createElement("div");
  div.className = `log-line log-${e.level || "INFO"}`;
  const ts = e.timestamp ? new Date(e.timestamp).toTimeString().slice(0, 8) : "";
  div.textContent = e.formatted || `[${ts}] [${e.level}] [${e.category}] ${e.message}`;
  body.appendChild(div);
  body.scrollTop = body.scrollHeight;
}

async function openLogsModal() {
  try {
    const res = await rpc("getLogs");
    state.logs = res.entries || state.logs;
  } catch { }
  state.errLogCount = 0;
  document.getElementById("logErrBadge").classList.add("hidden");
  document.getElementById("logModal").classList.remove("hidden");
  renderAllLogs();
}

// ==================== Navigation ====================
function goStep(n) {
  state.step = n;
  document.querySelectorAll(".view").forEach(v => v.classList.remove("active"));
  document.getElementById(`step-${n}`).classList.add("active");
  document.querySelectorAll(".tl-step").forEach(btn => {
    const s = Number(btn.dataset.step);
    btn.classList.toggle("active", s === n);
    btn.classList.toggle("done", s < n);
  });
  if (n === 3) {
    renderChassisAndDock();
    setSubStage(state.subStage);
    setTimeout(() => liveChart.draw(), 30);
  }
  if (n === 4 && state.currentOpt) setTimeout(() => curveChart.render(getSelectedPlan()), 30);
}

document.querySelectorAll(".tl-step").forEach(btn => {
  btn.addEventListener("click", () => {
    const target = Number(btn.dataset.step);
    if (target === 4 && (!state.profile || state.completedStage < 3)) {
      showResultDialog("warn", "尚无完整曲线", "请先在第 3 步完成全部三个测算子阶段。", false);
      return;
    }
    goStep(target);
  });
});

// ==================== Step 1: Hardware ====================
async function runSystemCheck() {
  const report = await rpc("systemCheck", {});
  state.report = report;
  state.fans = (report.fans || []).filter(f => !f.isHidden);

  state.fans.forEach(f => {
    state.fanRpms[f.id] = f.currentRpm || 0;
    if (!state.placements[f.id]) {
      state.placements[f.id] = f.placement || (f.role === "GpuFan" ? "Gpu" : f.role === "Pump" ? "Pump" : "Unassigned");
    }
  });

  document.getElementById("btnAdmin").classList.toggle("hidden", report.isAdmin);
  document.getElementById("btnInstallFurMark").classList.toggle("hidden", !!report.furMarkFound);
  document.getElementById("stSensors").textContent = `${(report.tempSensors || []).length}`;
  setDot("dotStep1", report.isAdmin ? "ok" : "warn");

  renderFanList(state.fans);
  renderChassisAndDock();

  const sel = document.getElementById("wasapiSelect");
  sel.innerHTML = (report.audioDevices || []).length
    ? report.audioDevices.map(d => `<option value="${escapeHtml(d.id)}" ${d.isDefault ? "selected" : ""}>${escapeHtml(d.name)}</option>`).join("")
    : `<option value="">未检测到本机麦克风</option>`;

  return report;
}

function renderFanList(fans) {
  document.getElementById("fanCountText").textContent = `${fans.length}`;
  const host = document.getElementById("fanList");
  if (fans.length === 0) {
    host.innerHTML = `<div class="connect-box"><strong style="display:flex;align-items:center;gap:8px;"><i data-lucide="shield-alert"></i>未扫描到风扇，请点击左下角「管理员重启」</strong></div>`;
    renderIcons();
    return;
  }

  host.innerHTML = fans.map(f => {
    const isPump = f.role === "Pump" || state.placements[f.id] === "Pump";
    const roleLabel = isPump ? "水泵" : f.role === "GpuFan" ? "显卡" : "风扇";
    const roleCls = isPump ? "warn" : f.role === "GpuFan" ? "info" : "ok";
    const stateLabel = f.isLocked ? "锁定保护" : "参与调优";
    const stateIcon = f.isLocked ? "lock" : "check";

    return `
      <div class="fan-card ${f.isLocked ? "locked" : ""}" data-fan-id="${escapeHtml(f.id)}">
        <div class="fan-head">
          ${fanRotorHtml(f.id, f.currentRpm || 0, isPump, false)}
          <div class="fan-title" title="${escapeHtml(f.name)}">${escapeHtml(f.name)}</div>
          <span class="status-pill ${roleCls}">${roleLabel}</span>
        </div>
        <div class="fan-nums">
          <div class="mcard">
            <div class="mcard-label"><i data-lucide="gauge"></i><span>当前转速</span></div>
            <div class="mcard-val mono" data-rpm-text="${escapeHtml(f.id)}">${Math.round(f.currentRpm || 0)} <small>RPM</small></div>
          </div>
          <div class="mcard">
            <div class="mcard-label"><i data-lucide="percent"></i><span>占空比</span></div>
            <div class="mcard-val mono fan-pct">${Math.round(f.currentPercent || 0)} <small>%</small></div>
          </div>
        </div>
        <div class="fan-foot">
          <span class="status-pill ${f.isLocked ? "warn" : "ok"}">
            <i data-lucide="${stateIcon}"></i>
            <span>${stateLabel}</span>
          </span>
          <button class="btn btn-sm ${f.isLocked ? "btn-warn" : "btn-ghost"} btn-toggle-lock"
                  data-id="${escapeHtml(f.id)}" data-locked="${f.isLocked}">
            <i data-lucide="${f.isLocked ? "unlock" : "lock"}"></i>
            <span>${f.isLocked ? "解锁" : "锁定"}</span>
          </button>
        </div>
      </div>`;
  }).join("");

  renderIcons();

  host.querySelectorAll(".btn-toggle-lock").forEach(btn => {
    btn.addEventListener("click", () => {
      const id = btn.dataset.id;
      const nextLock = btn.dataset.locked !== "true";
      runButtonAction(btn, async () => {
        const res = await rpc("setFanLocked", { fanId: id, isLocked: nextLock });
        const fan = state.fans.find(x => x.id === id);
        if (fan) fan.isLocked = nextLock;
        renderFanList(state.fans);
        return res;
      }, {
        busyText: "更新中",
        successTitle: nextLock ? "已锁定保护" : "已解锁通道",
        onSuccess: res => `[${res.name}] ${nextLock ? "将保持锁定状态，不参与降速扫频。" : "已加入自动测算。"}`
      }).catch(() => {});
    });
  });
}

function updateLiveHardware(data) {
  const s = data.snap;
  if (!s) return;
  document.getElementById("railCpuTemp").textContent = s.cpuTempC ? `${s.cpuTempC.toFixed(1)} °C` : "-- °C";
  document.getElementById("railGpuTemp").textContent = s.gpuTempC ? `${s.gpuTempC.toFixed(1)} °C` : "-- °C";

  if (!state.isCalibrating) {
    document.getElementById("kpiCpuTemp").innerHTML = s.cpuTempC ? `${s.cpuTempC.toFixed(1)} <small>°C</small>` : `-- <small>°C</small>`;
    document.getElementById("kpiCpuPower").innerHTML = s.cpuPowerW > 0 ? `${Math.round(s.cpuPowerW)} <small>W</small>` : `-- <small>W</small>`;
    document.getElementById("kpiGpuTemp").innerHTML = s.gpuTempC ? `${s.gpuTempC.toFixed(1)} <small>°C</small>` : `-- <small>°C</small>`;
    document.getElementById("kpiGpuPower").innerHTML = s.gpuPowerW > 0 ? `${Math.round(s.gpuPowerW)} <small>W</small>` : `-- <small>W</small>`;
  }

  const rpmMap = {};
  (data.fans || []).forEach(f => {
    rpmMap[f.id] = f.currentRpm || 0;
    const card = document.querySelector(`.fan-card[data-fan-id="${CSS.escape(f.id)}"]`);
    if (card) {
      const pctEl = card.querySelector(".fan-pct");
      if (pctEl) pctEl.innerHTML = `${Math.round(f.currentPercent || 0)} <small>%</small>`;
    }
  });
  updateLiveRotors(rpmMap);
}

// ==================== Step 2: Audio ====================
document.querySelectorAll(".source-card").forEach(btn => {
  btn.addEventListener("click", () => {
    document.querySelectorAll(".source-card").forEach(b => b.classList.remove("active"));
    document.querySelectorAll(".audio-pane").forEach(p => p.classList.remove("active"));
    btn.classList.add("active");
    state.audioMode = btn.dataset.audio;
    document.getElementById(`pane-${state.audioMode}`).classList.add("active");
  });
});

function setAudioPill(icon, text, cls) {
  const pill = document.getElementById("audioSourcePill");
  pill.className = "status-pill " + (cls || "");
  pill.innerHTML = `<i data-lucide="${icon}"></i><span>${escapeHtml(text)}</span>`;
  renderIcons();
}

document.getElementById("btnStartWasapi").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    stopWebRtcSession();
    const deviceId = document.getElementById("wasapiSelect").value;
    const res = await rpc("selectAudio", { mode: "wasapi", deviceId });
    setAudioPill("mic", res.sourceName, "ok");
    setDot("dotStep2", "ok");
    return res;
  }, {
    busyText: "开启中",
    successTitle: "麦克风已开启",
    errorTitle: "开启麦克风失败",
    onSuccess: res => `已连接：${res.sourceName}`
  }).catch(() => {});
});

document.getElementById("btnStartLan").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    stopWebRtcSession();
    const res = await rpc("selectAudio", { mode: "mobile-lan" });
    document.getElementById("lanQrContainer").innerHTML = res.qrSvg;
    document.getElementById("lanQrUrl").textContent = res.url;
    document.getElementById("lanCertText").textContent = res.certUrl;
    const certLink = document.getElementById("lanCertLink");
    certLink.href = res.certUrl;
    certLink.classList.remove("hidden");
    setAudioPill("wifi", "等待手机扫码", "info");
    return res;
  }, {
    busyText: "启动中",
    successTitle: "本地 HTTPS 已启动",
    errorTitle: "启动失败",
    onSuccess: res => `请使用手机扫描二维码访问：${res.url}`
  }).catch(() => {});
});

document.getElementById("btnConnectCloud").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    const relayUrl = document.getElementById("cloudRelayInput").value.trim().replace(/\/+$/, "");
    if (!relayUrl || !relayUrl.startsWith("https://")) {
      throw new Error("请输入有效的 https:// 服务地址。");
    }
    localStorage.setItem("autofan_relay_url", relayUrl);

    stopWebRtcSession();
    const res = await rpc("selectAudio", { mode: "mobile-cloud", relayUrl });
    document.getElementById("cloudQrContainer").innerHTML = res.qrSvg;
    document.getElementById("cloudRoomCode").textContent = res.roomId;
    document.getElementById("cloudQrUrl").textContent = res.url;
    await startPcWebRtcPeer(relayUrl, res.roomId);
    return res;
  }, {
    busyText: "生成中",
    successTitle: "扫码会话已就绪",
    errorTitle: "生成扫码失败",
    onSuccess: res => `房间号 ${res.roomId} 已建立，请用手机扫码并授权麦克风。`
  }).catch(() => {});
});

async function startPcWebRtcPeer(relayUrl, roomId) {
  const statusEl = document.getElementById("rtcStatusText");
  statusEl.textContent = "创建通道中";

  const pc = new RTCPeerConnection({
    iceServers: [{ urls: "stun:stun.qq.com:3478" }, { urls: "stun:stun.l.google.com:19302" }]
  });
  state.rtcPeer = pc;

  const dc = pc.createDataChannel("autofan-metrics", { ordered: false, maxRetransmits: 0 });
  dc.onopen = () => {
    statusEl.textContent = "WebRTC 直连";
    statusEl.style.color = "#34d399";
    setAudioPill("smartphone", "手机 P2P 直连", "ok");
    setDot("dotStep2", "ok");
    showToast("手机已通过 WebRTC 直连电脑", "ok");
  };
  dc.onmessage = ev => handleIncomingMobilePacket(ev.data, "WebRTC P2P");

  const offer = await pc.createOffer();
  await pc.setLocalDescription(offer);

  await new Promise(r => {
    if (pc.iceGatheringState === "complete") return r();
    const timer = setTimeout(r, 1500);
    pc.onicegatheringstatechange = () => {
      if (pc.iceGatheringState === "complete") { clearTimeout(timer); r(); }
    };
  });

  const postResp = await fetch(`${relayUrl}/api/signal?room=${encodeURIComponent(roomId)}&role=pc`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ sdp: pc.localDescription })
  });
  if (!postResp.ok) {
    statusEl.textContent = "信令不可达";
    throw new Error(`信令服务器返回 HTTP ${postResp.status}`);
  }
  statusEl.textContent = "等待扫码";

  try {
    const wsUrl = relayUrl.replace(/^https:/, "wss:") + `/ws?room=${encodeURIComponent(roomId)}&role=pc`;
    const ws = new WebSocket(wsUrl);
    state.wsRelay = ws;
    ws.onmessage = ev => {
      if (dc.readyState !== "open") handleIncomingMobilePacket(ev.data, "WSS 中继");
    };
  } catch { }

  state.rtcPollTimer = setInterval(async () => {
    if (!state.rtcPeer || state.rtcPeer.remoteDescription) return;
    try {
      const resp = await fetch(`${relayUrl}/api/signal?room=${encodeURIComponent(roomId)}&role=phone`);
      if (resp.ok) {
        const data = await resp.json();
        if (data && data.sdp) {
          await pc.setRemoteDescription(new RTCSessionDescription(data.sdp));
          clearInterval(state.rtcPollTimer);
          statusEl.textContent = "握手中";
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
  const hz = Math.round(sample.peakFrequencyHz || 0);
  const ton = Number(sample.tonalityProminenceDb || 0);

  document.getElementById("meterDbfs").innerHTML = `${db.toFixed(1)} <small>dBFS</small>`;
  document.getElementById("meterPeakHz").innerHTML = `${hz} <small>Hz</small>`;
  document.getElementById("meterTonality").innerHTML = `${ton.toFixed(1)} <small>dB</small>`;
  const pct = Math.max(3, Math.min(100, ((db + 70) / 60) * 100));
  document.getElementById("meterBarFill").style.width = `${pct}%`;

  if (sample.source) {
    state.audioConnected = true;
    state.audioSourceName = sample.source;
    setAudioPill("mic", sample.source, "ok");
    setDot("dotStep2", "ok");

    // Light up the prominent Connected Audio Device Metric Card Grid!
    const grid = document.getElementById("connectedAudioGrid");
    grid.classList.remove("hidden");
    document.getElementById("connAudioName").textContent = sample.source;
    document.getElementById("connAudioDb").innerHTML = `${db.toFixed(1)} <small>dBFS</small>`;
    document.getElementById("connAudioHz").innerHTML = `${hz} <small>Hz</small>`;
    document.getElementById("connAudioState").textContent = "正常接收";
  }
}

document.getElementById("btnPreflight").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    const res = await rpc("preflightAudio");
    const badge = document.getElementById("preflightBadge");
    badge.className = "status-pill " + (res.passed ? "ok" : "warn");
    badge.innerHTML = `<i data-lucide="${res.passed ? "check-circle-2" : "alert-triangle"}"></i><span>${res.passed ? `通过 +${res.stepDeltaDb} dBA` : `偏弱 +${res.stepDeltaDb} dBA`}</span>`;
    badge.classList.remove("hidden");
    renderIcons();
    if (!res.passed) {
      showResultDialog("warn", "收音校验变化偏弱", res.message, true);
      return null;
    }
    return res;
  }, {
    busyText: "校验中...",
    successTitle: "收音校验通过",
    errorTitle: "收音校验失败",
    onSuccess: res => res ? res.message : null
  }).catch(() => {});
});

// ==================== Step 3: Interactive Chassis SVG + Drag-Drop + 3 Sub-Stages ====================
function initChassisDropZones() {
  document.querySelectorAll(".drop-zone").forEach(zone => {
    zone.addEventListener("dragover", ev => {
      ev.preventDefault();
      zone.classList.add("drag-over");
    });
    zone.addEventListener("dragleave", () => {
      zone.classList.remove("drag-over");
    });
    zone.addEventListener("drop", async ev => {
      ev.preventDefault();
      zone.classList.remove("drag-over");
      const fanId = ev.dataTransfer.getData("text/plain");
      const targetZone = zone.dataset.zone;
      if (fanId && targetZone) {
        await assignFanPlacement(fanId, targetZone);
      }
    });
  });
}

async function assignFanPlacement(fanId, placement) {
  state.placements[fanId] = placement;
  try {
    const res = await rpc("setFanPlacement", { fanId, placement });
    if (res && res.fans) state.fans = res.fans.filter(f => !f.isHidden);
    if (res && res.profile) state.profile = res.profile;
    showToast(`已定位至「${PLACEMENT_LABELS[placement] || placement}」${placement === "Pump" ? "（锁定 100%）" : ""}`, "ok");
  } catch (err) {
    showToast("定位保存失败：" + err.message, "error");
  }
  renderFanList(state.fans);
  renderChassisAndDock();
  if (state.profile && state.completedStage >= 1) renderStage1Report(state.profile);
}

function renderChassisAndDock() {
  // 1. Render chips inside the 6 SVG chassis drop zones
  const zones = ["Top", "Rear", "Pump", "Front", "Gpu", "Bottom"];
  let placedCount = 0;

  zones.forEach(z => {
    const zoneEl = document.querySelector(`.drop-zone[data-zone="${z}"]`);
    const slotEl = document.querySelector(`[data-zone-slots="${z}"]`);
    if (!zoneEl || !slotEl) return;

    const placedFans = state.fans.filter(f => (state.placements[f.id] || "Unassigned") === z);
    placedCount += placedFans.length;
    zoneEl.classList.toggle("has-fan", placedFans.length > 0);

    slotEl.innerHTML = placedFans.map(f => {
      const rpm = state.fanRpms[f.id] ?? f.currentRpm ?? 0;
      const isSweep = state.activeSweepingFanId === f.id;
      const isPump = z === "Pump" || f.role === "Pump";
      return `
        <div class="zone-chip ${isSweep ? "is-sweeping" : ""}" draggable="true" data-drag-fan="${escapeHtml(f.id)}" title="${escapeHtml(f.name)}">
          ${fanRotorHtml(f.id, rpm, isPump, true)}
          <span class="zone-chip-rpm" data-chip-rpm="${escapeHtml(f.id)}">${Math.round(rpm)}</span>
        </div>`;
    }).join("");
  });

  const pill = document.getElementById("placementCountPill");
  if (pill) {
    const total = state.fans.length;
    pill.textContent = total > 0 && placedCount === total ? `已全部定位 ${placedCount}` : `已定位 ${placedCount}`;
    pill.className = "status-pill " + (total > 0 && placedCount === total ? "ok" : "info");
  }

  // 2. Render draggable fan dock in Stage 3-1 right pane
  const dock = document.getElementById("draggableFanDock");
  if (dock) {
    const acMap = {};
    (state.profile?.fanAcoustics || []).forEach(a => { acMap[a.fanId] = a; });

    dock.innerHTML = state.fans.map(f => {
      const ac = acMap[f.id];
      const pl = state.placements[f.id] || ac?.placement || "Unassigned";
      const isPump = pl === "Pump" || f.role === "Pump" || ac?.suspectedPump;
      const isSweep = state.activeSweepingFanId === f.id;
      const rpm = state.fanRpms[f.id] ?? f.currentRpm ?? 0;
      const dba = state.fanDba[f.id] ?? ac?.maxDeltaDba ?? 0;
      const badgeCls = isPump ? "warn" : pl !== "Unassigned" ? "ok" : "info";

      const optsHtml = Object.entries(PLACEMENT_LABELS).map(([k, lbl]) =>
        `<option value="${k}" ${pl === k ? "selected" : ""}>${lbl}</option>`
      ).join("");

      return `
        <div class="drag-fan-card ${isSweep ? "is-sweeping" : ""} ${isPump ? "is-pump" : ""}" draggable="true" data-drag-fan="${escapeHtml(f.id)}">
          <div class="drag-fan-top">
            ${fanRotorHtml(f.id, rpm, isPump, false)}
            <div class="drag-fan-name" title="${escapeHtml(f.name)}">${escapeHtml(f.name)}</div>
          </div>
          <div class="drag-fan-metrics">
            <div class="mcard">
              <div class="mcard-label"><span>实时转速</span></div>
              <div class="mcard-val mono" data-rpm-text="${escapeHtml(f.id)}">${Math.round(rpm)} <small>RPM</small></div>
            </div>
            <div class="mcard">
              <div class="mcard-label"><span>相对增噪</span></div>
              <div class="mcard-val mono">+${Number(dba || 0).toFixed(1)} <small>dBA</small></div>
            </div>
          </div>
          <div class="drag-fan-foot">
            <span class="status-pill ${badgeCls}">${ac?.suspectedPump ? "疑似水泵" : PLACEMENT_LABELS[pl]}</span>
            <select class="zone-quick-select" data-quick-fan="${escapeHtml(f.id)}">${optsHtml}</select>
          </div>
        </div>`;
    }).join("");

    // Bind dragstart & quick-select
    dock.querySelectorAll("[data-drag-fan]").forEach(el => {
      el.addEventListener("dragstart", ev => {
        ev.dataTransfer.setData("text/plain", el.dataset.dragFan);
      });
    });
    dock.querySelectorAll("[data-quick-fan]").forEach(sel => {
      sel.addEventListener("change", () => assignFanPlacement(sel.dataset.quickFan, sel.value));
    });
  }

  // Also allow re-dragging placed chips inside the chassis
  document.querySelectorAll(".zone-chip[data-drag-fan]").forEach(el => {
    el.addEventListener("dragstart", ev => {
      ev.dataTransfer.setData("text/plain", el.dataset.dragFan);
    });
  });

  renderIcons();
}

function setSubStage(idx) {
  state.subStage = idx;
  [1, 2, 3].forEach(i => {
    const el = document.getElementById(`pipe${i}`);
    el.classList.toggle("active", i === idx);
    el.classList.toggle("done", state.completedStage >= i && i !== idx);
  });

  document.getElementById("stage1Pane").classList.toggle("active", idx === 1);
  document.getElementById("stageThermalPane").classList.toggle("active", idx >= 2);
  document.getElementById("stage2ReportHost").classList.toggle("hidden", idx !== 2 || state.completedStage < 2);
  document.getElementById("stage3ReportHost").classList.toggle("hidden", idx !== 3 || state.completedStage < 3);

  updateStageButtons();
  if (idx >= 2) setTimeout(() => liveChart.draw(), 30);
}

function updateStageButtons() {
  const runBtn = document.getElementById("btnRunSubstage");
  const confirmBtn = document.getElementById("btnConfirmNextSubstage");
  const rerunBtn = document.getElementById("btnRerunSubstage");

  const done = state.completedStage >= state.subStage;
  const labels = {
    1: "开始 3-1 声学扫频",
    2: "开始 3-2 满载烤机",
    3: "开始 3-3 波动测绘"
  };
  const nextLabels = {
    1: "确认定位，进入 3-2 烤机",
    2: "确认结果，进入 3-3 波动",
    3: "查看最终拟合曲线"
  };

  runBtn.classList.toggle("hidden", state.isCalibrating || done);
  runBtn.innerHTML = `<i data-lucide="play"></i><span>${labels[state.subStage]}</span>`;
  confirmBtn.classList.toggle("hidden", state.isCalibrating || !done);
  confirmBtn.innerHTML = `<i data-lucide="check-circle-2"></i><span>${nextLabels[state.subStage]}</span>`;
  rerunBtn.classList.toggle("hidden", state.isCalibrating || !done);
  renderIcons();
}

function setCalibratingUi(running) {
  document.getElementById("btnEmergencyStop").classList.toggle("hidden", !running);
  document.getElementById("btnMarkAnnoyed").disabled = !running;
  document.getElementById("btnBackTo2").disabled = running;
  updateStageButtons();
}

document.querySelectorAll(".pipe-node").forEach(btn => {
  btn.addEventListener("click", () => {
    if (state.isCalibrating) return;
    const target = Number(btn.dataset.substage);
    if (target > state.completedStage + 1) {
      showToast(`请先完成阶段 3-${state.completedStage + 1}`, "error");
      return;
    }
    setSubStage(target);
  });
});

document.querySelectorAll("#speedSegment .seg-btn").forEach(btn => {
  btn.addEventListener("click", () => {
    if (state.isCalibrating) return;
    document.querySelectorAll("#speedSegment .seg-btn").forEach(b => b.classList.remove("active"));
    btn.classList.add("active");
    state.speedMode = btn.dataset.speed;
  });
});

async function launchCurrentSubstage(btn) {
  const s = state.subStage;
  await runButtonAction(btn, async () => {
    if (s >= 2) liveChart.reset();
    const action = s === 1 ? "runStage1" : s === 2 ? "runStage2" : "runStage3";
    const res = await rpc(action, { speedMode: state.speedMode, placements: state.placements });
    state.isCalibrating = true;
    setCalibratingUi(true);
    setDot("dotStep3", "active");
    return res;
  }, {
    busyText: "启动中...",
    errorTitle: `无法启动阶段 3-${s}`
  }).catch(() => {});
}

document.getElementById("btnRunSubstage").addEventListener("click", e => launchCurrentSubstage(e.currentTarget));
document.getElementById("btnRerunSubstage").addEventListener("click", e => launchCurrentSubstage(e.currentTarget));

document.getElementById("btnConfirmNextSubstage").addEventListener("click", () => {
  if (state.subStage === 1) {
    setSubStage(2);
  } else if (state.subStage === 2) {
    setSubStage(3);
  } else {
    goStep(4);
    applyPresetUi("Balanced", false);
    if (state.currentOpt) renderOptimizationResult(state.currentOpt);
  }
});

document.getElementById("btnEmergencyStop").addEventListener("click", e => {
  runButtonAction(e.currentTarget, () => rpc("stopCalibration"), {
    busyText: "停止中...",
    errorTitle: "急停失败"
  }).catch(() => {});
});

document.getElementById("btnMarkAnnoyed").addEventListener("click", e => {
  runButtonAction(e.currentTarget, () => rpc("markAnnoyed"), {
    busyText: "记录中",
    successTitle: "已记录听感拐点",
    onSuccess: "算法将优先避免该风扇超过当前转速区间。"
  }).catch(() => {});
});

window.addEventListener("keydown", ev => {
  if (ev.key === "Escape" && state.isCalibrating) {
    rpc("stopCalibration").catch(() => {});
  }
});

function updateCalibrationProgress(ev) {
  document.getElementById("calStatusMsg").textContent = ev.message || "";
  document.getElementById("calPercentText").textContent = `${Math.round(ev.overallPercent || 0)}%`;
  document.getElementById("calProgressFill").style.width = `${ev.overallPercent || 0}%`;

  if (ev.convergenceStatus) {
    const conv = document.getElementById("calConvBadge");
    conv.className = "status-pill ok";
    conv.innerHTML = `<i data-lucide="activity"></i><span>${escapeHtml(ev.convergenceStatus)}</span>`;
    renderIcons();
  }

  const prevSweep = state.activeSweepingFanId;
  state.activeSweepingFanId = ev.activeFanId || null;

  const s = ev.telemetry;
  if (s) {
    document.getElementById("kpiCpuTemp").innerHTML = `${s.cpuTempC.toFixed(1)} <small>°C</small>`;
    document.getElementById("kpiCpuPower").innerHTML = s.cpuPowerW > 0 ? `${Math.round(s.cpuPowerW)} <small>W</small>` : `-- <small>W</small>`;
    document.getElementById("kpiGpuTemp").innerHTML = `${s.gpuTempC.toFixed(1)} <small>°C</small>`;
    document.getElementById("kpiGpuPower").innerHTML = s.gpuPowerW > 0 ? `${Math.round(s.gpuPowerW)} <small>W</small>` : `-- <small>W</small>`;
    document.getElementById("kpiNoise").innerHTML = `+${(s.audioDeltaDba || 0).toFixed(1)} <small>dBA</small>`;

    document.getElementById("railCpuTemp").textContent = `${s.cpuTempC.toFixed(1)} °C`;
    document.getElementById("railGpuTemp").textContent = `${s.gpuTempC.toFixed(1)} °C`;

    if (s.fanRpms) updateLiveRotors(s.fanRpms);
    if (ev.activeFanId) state.fanDba[ev.activeFanId] = s.audioDeltaDba || 0;

    if (state.subStage >= 2) liveChart.push(s.cpuTempC, s.gpuTempC, s.audioDeltaDba || 0);
  }

  // Show live drag-and-drop prompt banner during Stage 3-1 sweeping
  const banner = document.getElementById("sweepPromptBanner");
  if (ev.stageIndex === 1 && ev.activeFanId) {
    const curRpm = s?.fanRpms?.[ev.activeFanId] ?? state.fanRpms[ev.activeFanId] ?? 0;
    const curDb = s?.audioDeltaDba ?? 0;
    document.getElementById("sweepPromptTitle").textContent =
      `正在扫频 ${ev.activeFanName || ""}（${Math.round(ev.activeFanPercent || 0)}%）— 听声辨位后请直接拖入左侧机箱对应位置`;
    document.getElementById("sweepPromptRpm").textContent = `${Math.round(curRpm)} RPM`;
    document.getElementById("sweepPromptDb").textContent = `+${curDb.toFixed(1)} dBA`;
    banner.classList.remove("hidden");
  } else {
    banner.classList.add("hidden");
  }

  if (prevSweep !== state.activeSweepingFanId) {
    renderChassisAndDock();
  }
}

function handleStageCompleted(data) {
  state.isCalibrating = false;
  state.activeSweepingFanId = null;
  document.getElementById("sweepPromptBanner").classList.add("hidden");

  if (data.fans) state.fans = data.fans.filter(f => !f.isHidden);
  if (data.profile) {
    state.profile = data.profile;
    state.completedStage = Math.max(state.completedStage, data.stage || data.profile.completedStage || 0);
    // Sync placements from backend (including auto-detected Pump!)
    (data.profile.fanAcoustics || []).forEach(ac => {
      if (ac.placement && ac.placement !== "Unassigned") state.placements[ac.fanId] = ac.placement;
      state.fanDba[ac.fanId] = ac.maxDeltaDba || 0;
    });
  }

  setCalibratingUi(false);
  renderFanList(state.fans);
  renderChassisAndDock();

  if (data.stage === 1) {
    document.getElementById("stage1StatusBadge").className = "status-pill ok";
    document.getElementById("stage1StatusBadge").textContent = "已保存";
    renderStage1Report(state.profile);
    const pumps = (state.profile.fanAcoustics || []).filter(a => a.suspectedPump || a.placement === "Pump");
    const pumpHint = pumps.length > 0
      ? `系统已通过声学/热特征自动识别水泵「${pumps.map(p => p.fanName).join("、")}」并锁定 100%。`
      : "请核对各风扇在机箱图中的位置，并将水泵拖入「水泵」区锁定 100%。";
    showResultDialog("ok", "阶段 3-1 声学扫频完成", `${pumpHint} 确认无误后点击右下角按钮进入烤机散热测试。`, false);
  } else if (data.stage === 2) {
    renderStage2Report(state.profile);
    showResultDialog("ok", "阶段 3-2 烤机散热完成", "已保存全部风扇散热效率与满载功耗掉频模型，请审阅指标卡后进入阶段 3-3。", false);
  } else if (data.stage === 3) {
    state.currentOpt = data.defaultResult;
    setDot("dotStep3", "ok");
    setDot("dotStep4", "ok");
    renderStage3Report(state.profile);
    showResultDialog("ok", "全部测算完成", "三阶段标定已完整保存并生成安静、均衡、性能三档曲线，点击右下角进入曲线页。", false);
  }

  setSubStage(data.stage);
}

function renderStage1Report(profile) {
  const host = document.getElementById("stage1ReportHost");
  if (!profile || !profile.fanAcoustics?.length) { host.classList.add("hidden"); return; }

  const cards = profile.fanAcoustics.map(ac => {
    const isPump = ac.suspectedPump || ac.placement === "Pump" || ac.isLocked;
    const maxRpm = ac.points?.length ? Math.max(...ac.points.map(p => p.rpm)) : 0;
    return `
      <div class="mcard ${isPump ? "mcard-warn" : "mcard-ok"}">
        <div class="mcard-label"><i data-lucide="${isPump ? "droplets" : "fan"}"></i><span class="trunc">${escapeHtml(ac.fanName)}</span></div>
        <div class="mcard-val mono">${isPump ? "水泵锁定" : `+${(ac.maxDeltaDba || 0).toFixed(1)}`} <small>${isPump ? "100%" : "dBA"}</small></div>
        <div class="mcard-label"><span>最高 ${Math.round(maxRpm)} RPM</span></div>
      </div>`;
  }).join("");

  host.innerHTML = `
    <div class="report-title"><i data-lucide="check-circle-2"></i><span>阶段 3-1 声学分析结果（已自动保存）</span></div>
    <div class="report-grid">
      <div class="mcard">
        <div class="mcard-label"><i data-lucide="volume-1"></i><span>环境底噪</span></div>
        <div class="mcard-val mono">${(profile.ambientDbfsA || 0).toFixed(1)} <small>dBFS</small></div>
      </div>
      ${cards}
    </div>`;
  host.classList.remove("hidden");
  renderIcons();
}

function renderStage2Report(profile) {
  const host = document.getElementById("stage2ReportHost");
  if (!profile || !profile.fanSensitivities?.length) { host.classList.add("hidden"); return; }

  const sensCards = profile.fanSensitivities.map(s => `
    <div class="mcard mcard-ok">
      <div class="mcard-label"><i data-lucide="wind"></i><span class="trunc">${escapeHtml(s.fanName)}</span></div>
      <div class="mcard-val mono">-${Math.max(s.cpuCoolingDegPer10Pct, s.gpuCoolingDegPer10Pct).toFixed(2)} <small>°C/10%</small></div>
      <div class="mcard-label"><span>主导：${s.dominantSource}</span></div>
    </div>`).join("");

  host.innerHTML = `
    <div class="report-title"><i data-lucide="check-circle-2"></i><span>阶段 3-2 满载散热报告（已自动保存）</span></div>
    <div class="report-grid">
      <div class="mcard">
        <div class="mcard-label"><i data-lucide="cpu"></i><span>CPU 基准满载</span></div>
        <div class="mcard-val mono">${(profile.baseCpuLoadBaselineC || 0).toFixed(1)} <small>°C</small></div>
      </div>
      <div class="mcard">
        <div class="mcard-label"><i data-lucide="monitor"></i><span>GPU 基准满载</span></div>
        <div class="mcard-val mono">${(profile.baseGpuLoadBaselineC || 0).toFixed(1)} <small>°C</small></div>
      </div>
      <div class="mcard">
        <div class="mcard-label"><i data-lucide="gauge"></i><span>CPU 峰值频率</span></div>
        <div class="mcard-val mono">${Math.round(profile.peakCpuClockMhz || 0)} <small>MHz</small></div>
      </div>
      <div class="mcard">
        <div class="mcard-label"><i data-lucide="gauge"></i><span>GPU 峰值频率</span></div>
        <div class="mcard-val mono">${Math.round(profile.peakGpuClockMhz || 0)} <small>MHz</small></div>
      </div>
      ${sensCards}
    </div>`;
  host.classList.remove("hidden");
  renderIcons();
}

function renderStage3Report(profile) {
  const host = document.getElementById("stage3ReportHost");
  const d = profile?.dynamicProfile;
  if (!d) { host.classList.add("hidden"); return; }

  host.innerHTML = `
    <div class="report-title"><i data-lucide="check-circle-2"></i><span>阶段 3-3 动态滞回与延时参数（已保存档案）</span></div>
    <div class="report-grid">
      <div class="mcard mcard-ok">
        <div class="mcard-label"><i data-lucide="cpu"></i><span>CPU 瞬态振幅</span></div>
        <div class="mcard-val mono">${d.cpuSpikeAmplitudeC.toFixed(1)} <small>°C</small></div>
      </div>
      <div class="mcard mcard-ok">
        <div class="mcard-label"><i data-lucide="waves"></i><span>CPU 推荐滞回</span></div>
        <div class="mcard-val mono">±${d.recommendedCpuHysteresisC.toFixed(1)} <small>°C</small></div>
      </div>
      <div class="mcard mcard-ok">
        <div class="mcard-label"><i data-lucide="timer"></i><span>CPU 升速延时</span></div>
        <div class="mcard-val mono">${d.recommendedCpuResponseUpSec} <small>秒</small></div>
      </div>
      <div class="mcard mcard-ok">
        <div class="mcard-label"><i data-lucide="timer"></i><span>GPU 升速延时</span></div>
        <div class="mcard-val mono">${d.recommendedGpuResponseUpSec} <small>秒</small></div>
      </div>
    </div>`;
  host.classList.remove("hidden");
  renderIcons();
}

// ==================== Step 4: Curves & Export ====================
const presetDefaults = {
  Quiet: { noise: 18, temp: 22 },
  Balanced: { noise: 48, temp: 60 },
  Performance: { noise: 85, temp: 94 }
};

document.querySelectorAll("#presetSegment .seg-btn").forEach(btn => {
  btn.addEventListener("click", () => applyPresetUi(btn.dataset.preset, true));
});

function applyPresetUi(preset, triggerSolve) {
  state.activePreset = preset;
  document.querySelectorAll("#presetSegment .seg-btn").forEach(b => {
    b.classList.toggle("active", b.dataset.preset === preset);
  });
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
      document.querySelectorAll("#presetSegment .seg-btn").forEach(b => b.classList.remove("active"));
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
    showToast("拟合失败：" + err.message, "error");
  }
}

function renderOptimizationResult(opt) {
  if (!opt) return;
  document.getElementById("outCpuTemp").innerHTML = `${opt.estimatedFullLoadCpuTempC.toFixed(0)} <small>°C</small>`;
  document.getElementById("outGpuTemp").innerHTML = `${opt.estimatedFullLoadGpuTempC.toFixed(0)} <small>°C</small>`;
  document.getElementById("outNoise").innerHTML = `+${opt.estimatedFullLoadDeltaDba.toFixed(1)} <small>dBA</small>`;
  const avgClockRet = (opt.estimatedCpuClockRetentionPct + opt.estimatedGpuClockRetentionPct) / 2;
  document.getElementById("outClock").innerHTML = `${avgClockRet.toFixed(0)} <small>%</small>`;

  const plans = opt.fanPlans || [];
  if (!state.selectedFanId || !plans.some(p => p.fanId === state.selectedFanId)) {
    const firstActive = plans.find(p => !p.isLockedPump) || plans[0];
    state.selectedFanId = firstActive?.fanId || null;
  }

  const listEl = document.getElementById("fanPlanList");
  listEl.innerHTML = plans.map(p => {
    const iconName = p.isLockedPump ? "droplets" : p.role === "GpuFan" ? "monitor" : "fan";
    const sub = p.isLockedPump ? "锁定 100%" : `${Math.round(p.targetIdlePercent)}% → ${Math.round(p.targetLoadPercent)}%`;
    const hasAvoid = (p.avoidBands || []).length > 0;

    return `
      <div class="plan-item ${p.fanId === state.selectedFanId ? "active" : ""}" data-id="${escapeHtml(p.fanId)}">
        <i data-lucide="${iconName}"></i>
        <div class="plan-item-info">
          <div class="plan-item-name">${escapeHtml(p.fanName)}</div>
          <div class="plan-item-sub">${escapeHtml(sub)}</div>
        </div>
        ${hasAvoid ? `<span class="avoid-dot" title="共振避让"></span>` : ""}
      </div>`;
  }).join("");

  renderIcons();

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
  const typePill = document.getElementById("selectedFanCurveType");
  typePill.className = "status-pill " + (plan.isLockedPump ? "warn" : plan.curveType === "Mix" ? "ok" : "info");
  typePill.textContent = plan.isLockedPump ? "水泵锁定" : plan.curveType;

  const chips = [];
  const c0 = plan.curves && plan.curves[0];
  if (c0) {
    chips.push(`<span class="status-pill"><i data-lucide="thermometer"></i><span>${escapeHtml(c0.tempSensorName || "主热源")}</span></span>`);
    chips.push(`<span class="status-pill"><i data-lucide="waves"></i><span>滞回 ±${c0.hysteresisUpC}°C</span></span>`);
    chips.push(`<span class="status-pill"><i data-lucide="timer"></i><span>升速 ${c0.responseTimeUpSec}s</span></span>`);
    chips.push(`<span class="status-pill"><i data-lucide="timer-reset"></i><span>降速 ${c0.responseTimeDownSec}s</span></span>`);
  }
  if ((plan.avoidBands || []).length > 0) {
    const band = plan.avoidBands[0];
    chips.push(`<span class="status-pill danger"><i data-lucide="shield-ban"></i><span>避让 ${Math.round(band.startPercent)}-${Math.round(band.endPercent)}%</span></span>`);
  }
  document.getElementById("selectedFanChips").innerHTML = chips.join("");
  renderIcons();

  curveChart.render(plan);
}

document.getElementById("btnExportFc").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    const activatePreset = document.getElementById("activatePresetSelect").value;
    return await rpc("exportFanControl", {
      ambientTempOffsetC: state.ambientOffsetC,
      includeCustom: state.activePreset === "Custom",
      noiseTolerance: state.noiseTol,
      tempThrottleTolerance: state.tempTol,
      activatePreset
    });
  }, {
    busyText: "导出中...",
    successTitle: "导出成功",
    errorTitle: "导出失败",
    onSuccess: res => res.message
  }).catch(() => {});
});

document.getElementById("btnRestoreBackup").addEventListener("click", e => {
  runButtonAction(e.currentTarget, () => rpc("restoreBackup"), {
    busyText: "还原中",
    successTitle: "备份已还原",
    errorTitle: "还原失败",
    onSuccess: res => `已恢复配置文件：${res.backupPath}`
  }).catch(() => {});
});

document.getElementById("btnOpenTable").addEventListener("click", () => {
  if (!state.currentOpt) return;
  const rows = state.currentOpt.fanPlans.map(p => {
    const c = p.curves && p.curves[0];
    const pts = c ? c.points.map(x => `${x.tempC}°C → ${x.percent}%`).join("，") : `${Math.round(p.flatPercent)}%`;
    const dyn = c ? `±${c.hysteresisUpC}°C，升${c.responseTimeUpSec}s 降${c.responseTimeDownSec}s` : "-";
    return `<tr>
      <td><strong>${escapeHtml(p.fanName)}</strong></td>
      <td>${escapeHtml(p.curveType)}</td>
      <td class="mono">${escapeHtml(pts)}</td>
      <td class="mono">${escapeHtml(dyn)}</td>
    </tr>`;
  }).join("");

  document.getElementById("tableModalBody").innerHTML = `
    <table class="param-table">
      <thead><tr><th>通道</th><th>类型</th><th>温度转速点</th><th>滞回延时</th></tr></thead>
      <tbody>${rows}</tbody>
    </table>`;
  document.getElementById("tableModal").classList.remove("hidden");
});

// ==================== Wire Buttons & Modals ====================
document.getElementById("btnInstallFurMark").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    const res = await rpc("installFurMark");
    await runSystemCheck();
    return res;
  }, {
    busyText: "安装中...",
    successTitle: "FurMark 2 已安装",
    errorTitle: "FurMark 2 安装失败",
    onSuccess: res => res.message
  }).catch(() => {});
});

document.getElementById("btnRescan").addEventListener("click", e => {
  runButtonAction(e.currentTarget, runSystemCheck, {
    busyText: "扫描中...",
    successTitle: "硬件扫描完成",
    errorTitle: "扫描失败",
    onSuccess: r => `发现 ${r.fans.filter(f => !f.isHidden).length} 组可用风扇通道，${r.tempSensors.length} 个有效温度点。`
  }).catch(() => {});
});

document.getElementById("btnAdmin").addEventListener("click", e => {
  runButtonAction(e.currentTarget, () => rpc("relaunchAsAdmin"), {
    busyText: "重启中",
    errorTitle: "提权失败"
  }).catch(() => {});
});

document.getElementById("btnOpenLogs").addEventListener("click", openLogsModal);
document.getElementById("btnCloseLogs").addEventListener("click", () => document.getElementById("logModal").classList.add("hidden"));
document.getElementById("btnClearLogs").addEventListener("click", async () => {
  await rpc("clearLogs");
  state.logs = [];
  renderAllLogs();
});
document.getElementById("btnOpenLogDir").addEventListener("click", () => rpc("openLogFolder"));
document.getElementById("btnCopyLogs").addEventListener("click", async () => {
  const txt = state.logs.map(l => l.formatted || `[${l.level}] ${l.message}`).join("\n");
  await navigator.clipboard.writeText(txt);
  showToast("日志已复制到剪贴板", "ok");
});

document.getElementById("btnResultOk").addEventListener("click", () => document.getElementById("resultModal").classList.add("hidden"));
document.getElementById("btnResultLogs").addEventListener("click", () => {
  document.getElementById("resultModal").classList.add("hidden");
  openLogsModal();
});
document.getElementById("btnCloseModal").addEventListener("click", () => document.getElementById("tableModal").classList.add("hidden"));

document.getElementById("btnNextTo2").addEventListener("click", () => goStep(2));
document.getElementById("btnBackTo1").addEventListener("click", () => goStep(1));
document.getElementById("btnNextTo3").addEventListener("click", () => {
  if (!state.audioConnected) {
    showResultDialog("warn", "尚未连接收音设备", "请先连接手机或电脑麦克风，确认顶部「已连接收音设备」亮绿后再进入测算。", false);
    return;
  }
  goStep(3);
});
document.getElementById("btnBackTo2").addEventListener("click", () => goStep(2));
document.getElementById("btnBackTo3").addEventListener("click", () => goStep(3));

document.getElementById("btnLoadSaved").addEventListener("click", () => {
  if (state.profile && state.currentOpt) {
    goStep(4);
    renderOptimizationResult(state.currentOpt);
  }
});

function showToast(text, type = "info") {
  const host = document.getElementById("toastHost");
  const icon = type === "ok" ? "check-circle-2" : type === "error" ? "alert-circle" : "info";
  const el = document.createElement("div");
  el.className = `toast ${type}`;
  el.innerHTML = `<i data-lucide="${icon}"></i><span>${escapeHtml(text)}</span>`;
  host.appendChild(el);
  renderIcons();
  setTimeout(() => el.remove(), 4000);
}

function escapeHtml(s) {
  return String(s ?? "").replace(/[&<>"']/g, m => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;" }[m]));
}

window.addEventListener("resize", () => {
  if (state.step === 4 && state.currentOpt) curveChart.render(getSelectedPlan());
  if (state.step === 3 && state.subStage >= 2) liveChart.draw();
});

(async function init() {
  renderIcons();
  initChassisDropZones();

  const savedRelay = localStorage.getItem("autofan_relay_url");
  if (savedRelay) document.getElementById("cloudRelayInput").value = savedRelay;

  try {
    await runSystemCheck();
  } catch (err) {
    showResultDialog("error", "初始化扫描失败", err.message, true);
  }

  try {
    const saved = await rpc("getSavedProfile");
    if (saved && saved.profile) {
      state.profile = saved.profile;
      state.completedStage = saved.completedStage || saved.profile.completedStage || 0;
      (saved.profile.fanAcoustics || []).forEach(ac => {
        if (ac.placement && ac.placement !== "Unassigned") state.placements[ac.fanId] = ac.placement;
      });
      if (state.completedStage >= 1) renderStage1Report(state.profile);
      if (state.completedStage >= 2) renderStage2Report(state.profile);
      if (state.completedStage >= 3) {
        state.currentOpt = saved.defaultResult;
        renderStage3Report(state.profile);
        setDot("dotStep4", "ok");
        document.getElementById("btnLoadSaved").classList.remove("hidden");
      }
      renderChassisAndDock();
      updateStageButtons();
    }
  } catch { }
})();
