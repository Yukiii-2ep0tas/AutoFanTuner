// AutoFan Tuner — Visual-Flow UI with Tactile Busy Buttons, Result Dialogs & Live Logs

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

/**
 * Tactile async button runner:
 * Visually depresses button + shows spinner while backend executes,
 * releases cleanly when finished, and pops a clear Success / Error dialog.
 */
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
  wsRelay: null,
  logs: [],
  errLogCount: 0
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
  } else if (name === "calibrationCompleted") {
    state.isCalibrating = false;
    state.profile = data.profile;
    state.currentOpt = data.defaultResult;
    state.activePreset = "Balanced";
    setCalibratingUi(false);
    setPipelineStage(4);
    setDot("dotStep3", "ok");
    setDot("dotStep4", "ok");
    document.getElementById("btnGoResults").classList.remove("hidden");
    goStep(4);
    applyPresetUi("Balanced", false);
    renderOptimizationResult(state.currentOpt);
    showResultDialog("ok", "测算完成", "已完成声学、散热与波动三阶段标定，并生成安静 / 均衡 / 性能三档最优曲线。", false);
  } else if (name === "calibrationAborted") {
    state.isCalibrating = false;
    setCalibratingUi(false);
    setDot("dotStep3", "warn");
    document.getElementById("calStatusMsg").textContent = data.reason;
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
  if (!modal.classList.contains("hidden")) {
    renderLogLine(entry);
  }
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
  if (n === 3) setTimeout(() => liveChart.draw(), 30);
  if (n === 4 && state.currentOpt) setTimeout(() => curveChart.render(getSelectedPlan()), 30);
}

document.querySelectorAll(".tl-step").forEach(btn => {
  btn.addEventListener("click", () => {
    const target = Number(btn.dataset.step);
    if (target === 4 && !state.profile) {
      showResultDialog("warn", "尚无曲线数据", "请先在第 3 步完成一次全自动测算。", false);
      return;
    }
    goStep(target);
  });
});

// ==================== Step 1: Hardware ====================
async function runSystemCheck() {
  const report = await rpc("systemCheck", {});
  state.report = report;

  const chipAdmin = document.getElementById("chipAdmin");
  document.getElementById("stAdmin").textContent = report.isAdmin ? "管理员" : "标准用户";
  chipAdmin.className = "env-chip " + (report.isAdmin ? "ok" : "warn");
  document.getElementById("btnAdmin").classList.toggle("hidden", report.isAdmin);

  const chipPawn = document.getElementById("chipPawn");
  document.getElementById("stPawn").textContent = report.pawnIoInstalled ? (report.pawnIoVersion || "已就绪") : "未安装";
  chipPawn.className = "env-chip " + (report.pawnIoInstalled ? "ok" : "warn");

  const chipFc = document.getElementById("chipFc");
  document.getElementById("stFc").textContent = report.fanControlFound ? `v${report.fanControlVersion || "OK"}` : "未安装";
  chipFc.className = "env-chip " + (report.fanControlFound ? "ok" : "warn");

  const chipAdlx = document.getElementById("chipAdlx");
  document.getElementById("stAdlx").textContent = report.adlxActive ? "ADLX" : "LHM";
  chipAdlx.className = "env-chip " + (report.adlxActive ? "ok" : "");

  const chipStress = document.getElementById("chipStress");
  document.getElementById("stStress").textContent = report.furMarkFound ? "FurMark 2" : "待安装";
  chipStress.className = "env-chip " + (report.furMarkFound ? "ok" : "warn");
  document.getElementById("btnInstallFurMark").classList.toggle("hidden", !!report.furMarkFound);

  document.getElementById("stSensors").textContent = `${(report.tempSensors || []).length} 个温度点`;
  setDot("dotStep1", report.isAdmin ? "ok" : "warn");

  renderFanList(report.fans || []);

  const sel = document.getElementById("wasapiSelect");
  sel.innerHTML = (report.audioDevices || []).length
    ? report.audioDevices.map(d => `<option value="${escapeHtml(d.id)}" ${d.isDefault ? "selected" : ""}>${escapeHtml(d.name)}</option>`).join("")
    : `<option value="">未检测到本机麦克风</option>`;

  return report;
}

function renderFanList(fans) {
  const visible = fans.filter(f => !f.isHidden);
  document.getElementById("fanCountText").textContent = `${visible.length} 组通道`;
  const host = document.getElementById("fanList");
  if (visible.length === 0) {
    host.innerHTML = `<div class="connect-box empty-state"><i data-lucide="shield-alert"></i><strong>未扫描到风扇，请点击左下角「管理员重启」</strong></div>`;
    renderIcons();
    return;
  }

  host.innerHTML = visible.map(f => {
    const iconName = f.role === "Pump" ? "droplets" : f.role === "GpuFan" ? "monitor" : "fan";
    const roleLabel = f.role === "Pump" ? "水泵" : f.role === "GpuFan" ? "显卡" : "风扇";
    const roleCls = f.role === "Pump" ? "warn" : f.role === "GpuFan" ? "info" : "ok";
    const stateLabel = f.isLocked ? "锁定保护" : (f.isReadOnlyObservation ? "只读观测" : "参与调优");
    const stateIcon = f.isLocked ? "lock" : (f.isReadOnlyObservation ? "eye" : "check");

    return `
      <div class="fan-card ${f.isLocked ? "locked" : ""}" data-fan-id="${escapeHtml(f.id)}">
        <div class="fan-head">
          <div class="fan-icon"><i data-lucide="${iconName}"></i></div>
          <div class="fan-title" title="${escapeHtml(f.name)}">${escapeHtml(f.name)}</div>
          <span class="status-pill ${roleCls}">${roleLabel}</span>
        </div>
        <div class="fan-nums">
          <div class="fan-num-col">
            <span>转速</span>
            <strong class="fan-rpm">${Math.round(f.currentRpm || 0)}</strong>
          </div>
          <div class="fan-num-col">
            <span>占空比</span>
            <strong class="fan-pct">${Math.round(f.currentPercent || 0)}%</strong>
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
        const fan = state.report.fans.find(x => x.id === id);
        if (fan) fan.isLocked = nextLock;
        renderFanList(state.report.fans);
        return res;
      }, {
        busyText: "更新中",
        successTitle: nextLock ? "已锁定保护" : "已解锁通道",
        onSuccess: res => `[${res.name}] ${nextLock ? "将保持原状态，不参与调速扫频。" : "已加入全自动调优。"}`
      }).catch(() => {});
    });
  });
}

function updateLiveHardware(data) {
  const s = data.snap;
  if (!s) return;
  document.getElementById("railCpuTemp").textContent = s.cpuTempC ? `${s.cpuTempC.toFixed(1)}°C` : "--°C";
  document.getElementById("railGpuTemp").textContent = s.gpuTempC ? `${s.gpuTempC.toFixed(1)}°C` : "--°C";

  (data.fans || []).forEach(f => {
    const card = document.querySelector(`.fan-card[data-fan-id="${CSS.escape(f.id)}"]`);
    if (card) {
      const rpmEl = card.querySelector(".fan-rpm");
      const pctEl = card.querySelector(".fan-pct");
      if (rpmEl) rpmEl.textContent = Math.round(f.currentRpm || 0);
      if (pctEl) pctEl.textContent = `${Math.round(f.currentPercent || 0)}%`;
    }
  });
}

// ==================== Step 2: Audio & WebRTC PC Peer ====================
document.querySelectorAll(".source-card").forEach(btn => {
  btn.addEventListener("click", async () => {
    document.querySelectorAll(".source-card").forEach(b => b.classList.remove("active"));
    document.querySelectorAll(".audio-pane").forEach(p => p.classList.remove("active"));
    btn.classList.add("active");
    const mode = btn.dataset.audio;
    state.audioMode = mode;
    document.getElementById(`pane-${mode}`).classList.add("active");

    if (mode === "none") {
      stopWebRtcSession();
      await rpc("selectAudio", { mode: "none" });
      setAudioPill("volume-x", "转速估算", "info");
      setDot("dotStep2", "ok");
    }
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
    setAudioPill("wifi", "等待扫码", "info");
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
  document.getElementById("meterDbfs").innerHTML = `${db.toFixed(1)} <small>dBFS(A)</small>`;
  document.getElementById("meterPeakHz").innerHTML = `${Math.round(sample.peakFrequencyHz || 0)} <small>Hz</small>`;
  document.getElementById("meterTonality").innerHTML = `${Number(sample.tonalityProminenceDb || 0).toFixed(1)} <small>dB</small>`;
  const pct = Math.max(3, Math.min(100, ((db + 70) / 60) * 100));
  document.getElementById("meterBarFill").style.width = `${pct}%`;

  if (sample.source) {
    setAudioPill("mic", sample.source, "ok");
    setDot("dotStep2", "ok");
  }
}

document.getElementById("btnPreflight").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    const res = await rpc("preflightAudio");
    const badge = document.getElementById("preflightBadge");
    badge.className = "status-pill " + (res.passed ? "ok" : "warn");
    badge.innerHTML = `<i data-lucide="${res.passed ? "check-circle-2" : "alert-triangle"}"></i><span>${res.passed ? `通过 (+${res.stepDeltaDb} dBA)` : `偏弱 (+${res.stepDeltaDb} dBA)`}</span>`;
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

// ==================== Step 3: Calibration ====================
document.querySelectorAll("#speedSegment .seg-btn").forEach(btn => {
  btn.addEventListener("click", () => {
    document.querySelectorAll("#speedSegment .seg-btn").forEach(b => b.classList.remove("active"));
    btn.classList.add("active");
    state.speedMode = btn.dataset.speed;
  });
});

document.getElementById("btnStartCal").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    liveChart.reset();
    const res = await rpc("startCalibration", { speedMode: state.speedMode });
    state.isCalibrating = true;
    setCalibratingUi(true);
    setPipelineStage(1);
    setDot("dotStep3", "active");
    return res;
  }, {
    busyText: "启动中...",
    errorTitle: "无法开始测算"
  }).catch(() => {});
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

function setCalibratingUi(running) {
  document.getElementById("btnStartCal").classList.toggle("hidden", running);
  document.getElementById("btnEmergencyStop").classList.toggle("hidden", !running);
  document.getElementById("btnMarkAnnoyed").disabled = !running;
  document.getElementById("btnBackTo2").disabled = running;
}

function setPipelineStage(stageNum) {
  [1, 2, 3].forEach(i => {
    const el = document.getElementById(`pipe${i}`);
    el.classList.toggle("active", i === stageNum);
    el.classList.toggle("done", i < stageNum);
  });
}

function updateCalibrationProgress(ev) {
  const st = ev.stage || "";
  if (st.includes("1/3")) setPipelineStage(1);
  else if (st.includes("2/3")) setPipelineStage(2);
  else if (st.includes("3/3")) setPipelineStage(3);

  document.getElementById("calStatusMsg").textContent = ev.message || "";
  document.getElementById("calPercentText").textContent = `${Math.round(ev.overallPercent || 0)}%`;
  document.getElementById("calProgressFill").style.width = `${ev.overallPercent || 0}%`;

  if (ev.convergenceStatus) {
    const conv = document.getElementById("calConvBadge");
    conv.className = "status-pill ok";
    conv.innerHTML = `<i data-lucide="activity"></i><span>${escapeHtml(ev.convergenceStatus)}</span>`;
    renderIcons();
  }

  const s = ev.telemetry;
  if (s) {
    const cpuW = s.cpuPowerW > 0 ? `${Math.round(s.cpuPowerW)}W` : "--W";
    const gpuW = s.gpuPowerW > 0 ? `${Math.round(s.gpuPowerW)}W` : "--W";
    const gpuHot = s.gpuHotspotC > 1 ? `(${s.gpuHotspotC.toFixed(0)}°)` : "";
    const rawDbStr = (s.audioDbfsA && s.audioDbfsA > -69.5) ? ` · ${s.audioDbfsA.toFixed(1)} dBFS` : "";

    document.getElementById("kpiCpu").textContent = `${s.cpuTempC.toFixed(1)}°C / ${Math.round(s.cpuClockMhz)} MHz / ${cpuW}`;
    document.getElementById("kpiGpu").textContent = `${s.gpuTempC.toFixed(1)}°C${gpuHot} / ${Math.round(s.gpuClockMhz)} MHz / ${gpuW}`;
    document.getElementById("kpiNoise").textContent = s.audioTonalityDb >= 8
      ? `+${s.audioDeltaDba.toFixed(1)} dBA · 共振 ${Math.round(s.audioPeakHz)}Hz`
      : `+${s.audioDeltaDba.toFixed(1)} dBA${rawDbStr}`;
    document.getElementById("railCpuTemp").textContent = `${s.cpuTempC.toFixed(1)}°C`;
    document.getElementById("railGpuTemp").textContent = `${s.gpuTempC.toFixed(1)}°C`;
    liveChart.push(s.cpuTempC, s.gpuTempC, s.audioDeltaDba);
  }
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
  document.getElementById("outTemp").textContent =
    `${opt.estimatedFullLoadCpuTempC.toFixed(0)}°C / ${opt.estimatedFullLoadGpuTempC.toFixed(0)}°C`;
  document.getElementById("outNoise").textContent = `+${opt.estimatedFullLoadDeltaDba.toFixed(1)} dBA`;
  document.getElementById("outClock").textContent =
    `${opt.estimatedCpuClockRetentionPct.toFixed(0)}% / ${opt.estimatedGpuClockRetentionPct.toFixed(0)}%`;

  const plans = opt.fanPlans || [];
  if (!state.selectedFanId || !plans.some(p => p.fanId === state.selectedFanId)) {
    const firstActive = plans.find(p => !p.isLockedPump) || plans[0];
    state.selectedFanId = firstActive?.fanId || null;
  }

  const listEl = document.getElementById("fanPlanList");
  listEl.innerHTML = plans.map(p => {
    const iconName = p.isLockedPump ? "droplets" : p.role === "GpuFan" ? "monitor" : "fan";
    const sub = p.isLockedPump
      ? "锁定 100%"
      : `${Math.round(p.targetIdlePercent)}% → ${Math.round(p.targetLoadPercent)}% · ${p.curveType}`;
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
    chips.push(`<span class="status-pill"><i data-lucide="timer"></i><span>延时 ${c0.responseTimeUpSec}s / ${c0.responseTimeDownSec}s</span></span>`);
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
    const pts = c ? c.points.map(x => `${x.tempC}°C→${x.percent}%`).join(" / ") : `${Math.round(p.flatPercent)}%`;
    const dyn = c ? `±${c.hysteresisUpC}°C · ${c.responseTimeUpSec}s/${c.responseTimeDownSec}s` : "-";
    return `<tr>
      <td><strong>${escapeHtml(p.fanName)}</strong></td>
      <td>${escapeHtml(p.curveType)}</td>
      <td class="mono">${escapeHtml(pts)}</td>
      <td class="mono">${escapeHtml(dyn)}</td>
    </tr>`;
  }).join("");

  document.getElementById("tableModalBody").innerHTML = `
    <table class="param-table">
      <thead><tr><th>通道</th><th>类型</th><th>温度 → 转速点</th><th>滞回 / 延时</th></tr></thead>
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
    onSuccess: r => `发现 ${r.fans.filter(f => !f.isHidden).length} 组可用风扇通道、${r.tempSensors.length} 个有效温度点${r.adlxActive ? "，AMD ADLX 已激活" : ""}。`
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
document.getElementById("btnNextTo3").addEventListener("click", () => goStep(3));
document.getElementById("btnBackTo2").addEventListener("click", () => goStep(2));
document.getElementById("btnBackTo3").addEventListener("click", () => goStep(3));
document.getElementById("btnGoResults").addEventListener("click", () => goStep(4));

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
  if (state.step === 3) liveChart.draw();
});

(async function init() {
  renderIcons();
  const savedRelay = localStorage.getItem("autofan_relay_url");
  if (savedRelay) document.getElementById("cloudRelayInput").value = savedRelay;

  try {
    await runSystemCheck();
  } catch (err) {
    showResultDialog("error", "初始化扫描失败", err.message, true);
  }

  try {
    const saved = await rpc("getSavedProfile");
    if (saved && saved.hasProfile) {
      state.profile = saved.profile;
      state.currentOpt = saved.defaultResult;
      setDot("dotStep4", "ok");
      document.getElementById("btnLoadSaved").classList.remove("hidden");
      document.getElementById("btnGoResults").classList.remove("hidden");
    }
  } catch { }
})();
