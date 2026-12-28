// AutoFan Tuner v4.0 UI — Horizontal Fan Cards, Skippable Cooling Onboarding, Clean 5-Zone Chassis, Multi-Series Chart & Zero Slash/Dot Separators

const HAS_WEBVIEW = !!(window.chrome && window.chrome.webview);
const rpcPending = new Map();
let rpcSeq = 1;

function rpc(action, payload = {}) {
  if (!HAS_WEBVIEW) {
    return mockPreviewRpc(action, payload);
  }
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
  btn.innerHTML = `<i data-lucide="loader-2" class="spin"></i><span>${escapeHtml(opts.busyText || "执行中")}</span>`;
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
  Top: "顶",
  Front: "前",
  Rear: "后",
  Bottom: "底",
  Gpu: "显卡锁定",
  Pump: "水泵锁定"
};

const state = {
  step: 1,
  subStage: 1,
  completedStage: 0,
  coolingType: localStorage.getItem("autofan_cooling_type") || "water", // "water" | "air"
  externalPumpConfirmed: localStorage.getItem("autofan_external_pump") === "1",
  pumpLocatorRunning: false,
  pumpLocatorActiveFanId: null,
  pumpLocatorPhase: "",
  suspectedPumpIds: new Set(),
  awaitingPlacementFanId: null,
  report: null,
  fans: [],
  includedFans: {},     // fanId -> bool (加入测试勾选框)
  fanRpms: {},          // fanId -> live RPM
  fanDba: {},           // fanId -> latest ΔdBA
  placements: {},       // fanId -> Top | Rear | Bottom | Front | Pump | Gpu | Unassigned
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

// ==================== Spinning SVG Fan Rotor ====================
function rpmToSpinVars(rpm) {
  const r = Number(rpm || 0);
  if (r < 80) return { dur: "0s", play: "paused" };
  const durSec = Math.max(0.18, Math.min(2.4, 720 / r));
  return { dur: `${durSec.toFixed(2)}s`, play: "running" };
}

function fanRotorHtml(fanId, rpm, kind = "fan", size = "md") {
  const { dur, play } = rpmToSpinVars(rpm);
  const kindCls = kind === "pump" ? "is-pump" : kind === "gpu" ? "is-gpu" : "";
  const sizeCls = size === "lg" ? "is-lg" : size === "sm" ? "is-sm" : "";
  return `
    <div class="rotor-wrap ${kindCls} ${sizeCls}" data-rotor-fan="${escapeHtml(fanId)}">
      <svg class="rotor-svg" style="--rpm-dur:${dur};--rpm-play:${play}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
        <circle cx="12" cy="12" r="2.3" fill="currentColor"/>
        <path d="M12 9.7C12 5.8 14.8 3.2 16.7 5.0C18.1 6.3 15.8 9.8 13.8 10.6"/>
        <path d="M14.3 12C18.2 12 20.8 14.8 19.0 16.7C17.7 18.1 14.2 15.8 13.4 13.8"/>
        <path d="M12 14.3C12 18.2 9.2 20.8 7.3 19.0C5.9 17.7 8.2 14.2 10.2 13.4"/>
        <path d="M9.7 12C5.8 12 3.2 9.2 5.0 7.3C6.3 5.9 9.8 8.2 10.6 10.2"/>
      </svg>
    </div>`;
}

function shortFanName(rawName) {
  let s = String(rawName || "").trim();
  s = s.replace(/^\[(显卡|顶部|背部|前部|底部|水泵)\]\s*/g, "");
  s = s.replace(/\s*\([^)]*\)\s*/g, " ").trim();
  if (/radeon|geforce|rtx|rx\s*\d|gtx|arc/i.test(s)) {
    s = s.replace(/^AMD\s+Radeon\s+/i, "").replace(/^NVIDIA\s+GeForce\s+/i, "").replace(/\s*风扇\s*$/g, "").trim();
  }
  return s || rawName || "风扇";
}

function hasConfirmedPumpOrBypass() {
  if (state.coolingType === "air") return true;
  if (state.externalPumpConfirmed) return true;
  return state.fans.some(f => f.role === "Pump" || state.placements[f.id] === "Pump");
}

function updateHeroActiveRotor(rpm, activeName, activePct) {
  const { dur, play } = rpmToSpinVars(rpm);
  const svg = document.getElementById("heroActiveRotorSvg");
  if (svg) {
    svg.style.setProperty("--rpm-dur", dur);
    svg.style.setProperty("--rpm-play", play);
  }
  const rpmEl = document.getElementById("heroActiveRpm");
  if (rpmEl) rpmEl.innerHTML = `${Math.round(rpm || 0)} <small>RPM</small>`;
  const metaEl = document.getElementById("heroActiveMeta");
  if (metaEl && activeName) {
    metaEl.textContent = activePct !== null && activePct !== undefined
      ? `${shortFanName(activeName)}  ${Math.round(activePct)}% 转速`
      : shortFanName(activeName);
  }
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

// ==================== WebView2 Event Bridge ====================
if (HAS_WEBVIEW) {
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
    if (msg.type === "event") handleBackendEvent(msg.name, msg.data);
  });
}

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
    badge.innerHTML = `<i data-lucide="activity"></i><span>${escapeHtml(data.convergenceStatus || "校验中")}</span>`;
    badge.classList.remove("hidden");
    renderIcons();
  } else if (name === "calibrationProgress") {
    updateCalibrationProgress(data);
  } else if (name === "awaitFanPlacement") {
    handleAwaitFanPlacement(data);
  } else if (name === "pumpLocatorProgress") {
    handlePumpLocatorProgress(data);
  } else if (name === "pumpLocatorCompleted") {
    handlePumpLocatorCompleted(data);
  } else if (name === "stageCompleted") {
    handleStageCompleted(data);
  } else if (name === "calibrationAborted") {
    state.isCalibrating = false;
    state.activeSweepingFanId = null;
    state.awaitingPlacementFanId = null;
    document.getElementById("placementPromptBar")?.classList.add("hidden");
    setCalibratingUi(false);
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

// ==================== Onboarding Guide (Step 1: Cooling Type -> Step 2: Water Pump Locator) ====================
function applyCoolingTypeUi(type) {
  state.coolingType = type === "air" ? "air" : "water";
  localStorage.setItem("autofan_cooling_type", state.coolingType);

  document.getElementById("choiceWater")?.classList.toggle("active", state.coolingType === "water");
  document.getElementById("choiceAir")?.classList.toggle("active", state.coolingType === "air");

  const label = document.getElementById("coolingModeLabel");
  if (label) label.textContent = state.coolingType === "water" ? "水冷散热" : "风冷散热";

  const nextLabel = document.getElementById("guideNextLabel");
  if (nextLabel) nextLabel.textContent = state.coolingType === "water" ? "下一步 定位水泵" : "确认设置并进入";

  const pumpZone = document.getElementById("dropZonePump");
  if (pumpZone) pumpZone.classList.toggle("hidden", state.coolingType === "air");

  updatePumpGateUi();
}

function updatePumpGateUi() {
  const btnTop = document.getElementById("btnLocatePumpTop");
  if (!btnTop) return;
  const needPump = state.coolingType === "water" && !hasConfirmedPumpOrBypass();
  btnTop.classList.toggle("hidden", state.coolingType === "air");
  btnTop.className = `btn ${needPump ? "btn-primary" : "btn-warn"}`;
  btnTop.innerHTML = `<i data-lucide="droplets"></i><span>${needPump ? "必做 定位水泵" : "重设水泵"}</span>`;
  renderIcons();
}

function showOnboardingStep(stepNum) {
  document.getElementById("guideStep1")?.classList.toggle("hidden", stepNum !== 1);
  document.getElementById("guideStep2")?.classList.toggle("hidden", stepNum !== 2);
  if (stepNum === 2) renderPumpCandidates();
  renderIcons();
}

function openOnboardingModal(startStep = 1) {
  applyCoolingTypeUi(state.coolingType);
  showOnboardingStep(startStep);
  document.getElementById("onboardingModal").classList.remove("hidden");
  renderIcons();
}

function closeOnboardingModal() {
  if (state.pumpLocatorRunning) rpc("stopPumpLocator").catch(() => {});
  state.pumpLocatorRunning = false;
  localStorage.setItem("autofan_guide_seen", "1");
  document.getElementById("onboardingModal").classList.add("hidden");
  updatePumpGateUi();
  renderFanList(state.fans);
  renderChassisAndDock();
}

function renderPumpCandidates() {
  const host = document.getElementById("pumpCandidateList");
  const adminBanner = document.getElementById("pumpAdminGuard");
  if (!host) return;

  const isAdmin = state.report ? !!state.report.isAdmin : true;
  adminBanner?.classList.toggle("hidden", isAdmin);
  const autoBtn = document.getElementById("btnStartPumpAuto");
  if (autoBtn) autoBtn.disabled = !isAdmin || state.pumpLocatorRunning;

  const cands = state.fans.filter(f => f.role !== "GpuFan");
  if (cands.length === 0) {
    host.innerHTML = `<div class="mcard"><div class="mcard-label"><span>未检测到主板风扇通道，请先以管理员权限扫描硬件</span></div></div>`;
    return;
  }

  const confirmed = hasConfirmedPumpOrBypass();
  document.getElementById("btnFinishPumpStep")?.classList.toggle("hidden", !confirmed);

  host.innerHTML = cands.map(f => {
    const isPump = f.role === "Pump" || state.placements[f.id] === "Pump";
    const isPulsing = state.pumpLocatorActiveFanId === f.id;
    const isSusp = state.suspectedPumpIds.has(f.id);
    const rpm = state.fanRpms[f.id] ?? f.currentRpm ?? 0;
    const pct = Math.round(f.currentPercent || 0);
    const badgeHtml = isPump
      ? `<span class="status-pill ok">已锁定水泵</span>`
      : isPulsing
      ? `<span class="status-pill info">测试中 ${escapeHtml(state.pumpLocatorPhase)}</span>`
      : isSusp
      ? `<span class="status-pill warn">降速温升 疑似水泵</span>`
      : "";

    return `
      <div class="pump-cand-card ${isPulsing ? "is-pulsing" : ""} ${isPump ? "is-confirmed" : ""}">
        ${fanRotorHtml(f.id, rpm, isPump ? "pump" : "fan", "md")}
        <div class="pump-cand-info">
          <div class="pump-cand-name">${escapeHtml(shortFanName(f.name))}</div>
          <div class="pump-cand-meta">
            <span class="mono" data-rpm-text="${escapeHtml(f.id)}">${Math.round(rpm)} <small>RPM</small></span>
            <span class="mono">${pct}% 转速</span>
            ${badgeHtml}
          </div>
        </div>
        <div class="pump-cand-actions">
          <button class="btn btn-ghost btn-sm btn-pump-pulse" data-id="${escapeHtml(f.id)}" ${!isAdmin || state.pumpLocatorRunning ? "disabled" : ""}>
            <i data-lucide="volume-2"></i><span>试转</span>
          </button>
          <button class="btn ${isPump ? "btn-ok" : "btn-primary"} btn-sm btn-pump-pick" data-id="${escapeHtml(f.id)}">
            <i data-lucide="${isPump ? "check" : "droplets"}"></i><span>${isPump ? "已选为水泵" : "设为水泵"}</span>
          </button>
        </div>
      </div>`;
  }).join("");

  renderIcons();

  host.querySelectorAll(".btn-pump-pulse").forEach(btn => {
    btn.addEventListener("click", () => {
      const id = btn.dataset.id;
      runButtonAction(btn, () => rpc("pulseFanChannel", { fanId: id, highPct: 100, lowPct: 20, holdMs: 3500 }), {
        busyText: "试转中",
        errorTitle: "试转失败"
      }).catch(() => {});
    });
  });

  host.querySelectorAll(".btn-pump-pick").forEach(btn => {
    btn.addEventListener("click", () => {
      const id = btn.dataset.id;
      runButtonAction(btn, async () => {
        const res = await rpc("confirmPumpChannel", { fanId: id });
        state.externalPumpConfirmed = false;
        localStorage.removeItem("autofan_external_pump");
        if (res && res.fans) state.fans = res.fans.filter(x => !x.isHidden);
        state.fans.forEach(x => {
          if (x.role === "Pump") state.placements[x.id] = "Pump";
          else if (state.placements[x.id] === "Pump") state.placements[x.id] = "Unassigned";
        });
        state.pumpLocatorRunning = false;
        state.pumpLocatorActiveFanId = null;
        renderPumpCandidates();
        renderFanList(state.fans);
        renderChassisAndDock();
        updatePumpGateUi();
        showToast(`已锁定 [${shortFanName(res.name || id)}] 为 100% 恒速水泵`, "ok");
        return res;
      }, {
        busyText: "锁定中",
        errorTitle: "锁定水泵失败"
      }).catch(() => {});
    });
  });
}

function handlePumpLocatorProgress(ev) {
  state.pumpLocatorActiveFanId = ev.activeFanId || null;
  state.pumpLocatorPhase = ev.phase || "";
  if (Array.isArray(ev.suspectedPumpIds)) {
    ev.suspectedPumpIds.forEach(id => state.suspectedPumpIds.add(id));
  }
  const st = document.getElementById("pumpAutoStatusText");
  if (st && ev.message) st.textContent = ev.message;
  const fill = document.getElementById("pumpAutoProgFill");
  if (fill) fill.style.width = `${ev.overallPercent || 0}%`;
  if (ev.activeFanId && ev.currentRpm !== undefined) {
    updateLiveRotors({ [ev.activeFanId]: ev.currentRpm });
  }
  renderPumpCandidates();
}

function handlePumpLocatorCompleted(data) {
  state.pumpLocatorRunning = false;
  state.pumpLocatorActiveFanId = null;
  state.pumpLocatorPhase = "";
  if (Array.isArray(data.suspectedPumpIds)) {
    data.suspectedPumpIds.forEach(id => state.suspectedPumpIds.add(id));
  }
  document.getElementById("btnStartPumpAuto")?.classList.remove("hidden");
  document.getElementById("btnStopPumpAuto")?.classList.add("hidden");
  const st = document.getElementById("pumpAutoStatusText");
  if (st) st.textContent = data.cancelled ? "轮测已停止" : "轮测完成，请点击对应通道的「设为水泵」";
  renderPumpCandidates();
}

document.getElementById("choiceWater").addEventListener("click", () => applyCoolingTypeUi("water"));
document.getElementById("choiceAir").addEventListener("click", () => applyCoolingTypeUi("air"));
document.getElementById("btnSkipGuide").addEventListener("click", closeOnboardingModal);
document.getElementById("btnStartFromGuide").addEventListener("click", () => {
  if (state.coolingType === "water") {
    showOnboardingStep(2);
  } else {
    closeOnboardingModal();
  }
});
document.getElementById("btnGuideBack1").addEventListener("click", () => {
  if (state.pumpLocatorRunning) rpc("stopPumpLocator").catch(() => {});
  showOnboardingStep(1);
});
document.getElementById("btnFinishPumpStep").addEventListener("click", closeOnboardingModal);
document.getElementById("btnOpenGuide").addEventListener("click", () => openOnboardingModal(1));
document.getElementById("btnLocatePumpTop").addEventListener("click", () => openOnboardingModal(2));
document.getElementById("btnPumpRelaunchAdmin").addEventListener("click", e => {
  runButtonAction(e.currentTarget, () => rpc("relaunchAsAdmin"), { busyText: "重启中", errorTitle: "提权失败" }).catch(() => {});
});
document.getElementById("btnStartPumpAuto").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    state.pumpLocatorRunning = true;
    document.getElementById("btnStartPumpAuto").classList.add("hidden");
    document.getElementById("btnStopPumpAuto").classList.remove("hidden");
    document.getElementById("pumpAutoProgFill").style.width = "4%";
    return await rpc("startPumpLocator");
  }, {
    busyText: "启动中",
    errorTitle: "无法启动水泵轮测"
  }).catch(() => {
    state.pumpLocatorRunning = false;
    document.getElementById("btnStartPumpAuto").classList.remove("hidden");
    document.getElementById("btnStopPumpAuto").classList.add("hidden");
  });
});
document.getElementById("btnStopPumpAuto").addEventListener("click", () => {
  rpc("stopPumpLocator").catch(() => {});
});
document.getElementById("btnExternalPump").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    const res = await rpc("confirmPumpChannel", { externalPump: true });
    state.externalPumpConfirmed = true;
    localStorage.setItem("autofan_external_pump", "1");
    closeOnboardingModal();
    showToast("已确认水泵为外部直连供电", "ok");
    return res;
  }, { busyText: "保存中", errorTitle: "设置失败" }).catch(() => {});
});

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

// ==================== Step Navigation ====================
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
    if (target >= 2 && state.coolingType === "water" && !hasConfirmedPumpOrBypass()) {
      showToast("水冷散热请先定位并锁定水泵通道", "error");
      openOnboardingModal(2);
      return;
    }
    if (target === 4 && (!state.profile || state.completedStage < 3)) {
      showResultDialog("warn", "尚无完整曲线", "请先在第 3 步完成全部三个测算阶段。", false);
      return;
    }
    goStep(target);
  });
});

// ==================== Step 1: Hardware (Horizontal Left-Right Fan Cards) ====================
async function runSystemCheck() {
  const report = await rpc("systemCheck", {});
  state.report = report;
  state.fans = (report.fans || []).filter(f => !f.isHidden);

  state.fans.forEach(f => {
    state.fanRpms[f.id] = f.currentRpm || 0;
    if (state.includedFans[f.id] === undefined) state.includedFans[f.id] = !f.isLocked;
    if (!state.placements[f.id]) {
      // GPU is ALWAYS locked to Gpu position automatically (no manual sound-locating needed!)
      if (f.role === "GpuFan") state.placements[f.id] = "Gpu";
      else if (f.role === "Pump") state.placements[f.id] = "Pump";
      else state.placements[f.id] = f.placement || "Unassigned";
    }
  });

  document.getElementById("btnAdmin").classList.toggle("hidden", report.isAdmin);
  document.getElementById("btnInstallFurMark").classList.toggle("hidden", !!report.furMarkFound);
  document.getElementById("stSensors").textContent = `${(report.tempSensors || []).length}`;
  setDot("dotStep1", report.isAdmin ? "ok" : "warn");

  renderFanList(state.fans);
  renderChassisAndDock();
  updatePumpGateUi();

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
    const pl = state.placements[f.id] || "Unassigned";
    const isPump = f.role === "Pump" || pl === "Pump";
    const isGpu = f.role === "GpuFan" || pl === "Gpu";
    const rotorKind = isPump ? "pump" : isGpu ? "gpu" : "fan";
    const roleLabel = isPump ? "水泵" : isGpu ? "显卡" : (pl !== "Unassigned" ? PLACEMENT_LABELS[pl] : "风扇");
    const roleCls = isPump ? "warn" : isGpu ? "info" : "ok";
    const joined = state.includedFans[f.id] !== false && !f.isLocked;

    return `
      <div class="fan-card-h ${f.isLocked ? "locked" : ""} ${!joined && !f.isLocked ? "excluded" : ""}" data-fan-id="${escapeHtml(f.id)}">
        <div class="fan-left-col">
          ${fanRotorHtml(f.id, f.currentRpm || 0, rotorKind, "lg")}
          <span class="status-pill ${roleCls}">${escapeHtml(roleLabel)}</span>
        </div>

        <div class="fan-right-col">
          <div class="fan-name-row">
            <div class="fan-title" title="${escapeHtml(f.name)}">${escapeHtml(f.name)}</div>
          </div>

          <div class="fan-metrics-row">
            <div class="mcard">
              <div class="mcard-label"><i data-lucide="gauge"></i><span>实时转速</span></div>
              <div class="mcard-val mono" data-rpm-text="${escapeHtml(f.id)}">${Math.round(f.currentRpm || 0)} <small>RPM</small></div>
            </div>
            <div class="mcard">
              <div class="mcard-label"><i data-lucide="percent"></i><span>转速比例</span></div>
              <div class="mcard-val mono fan-pct">${Math.round(f.currentPercent || 0)} <small>%</small></div>
            </div>
          </div>

          <div class="fan-controls-row">
            <label class="join-check">
              <input type="checkbox" class="chk-join-test" data-id="${escapeHtml(f.id)}" ${joined ? "checked" : ""} ${f.isLocked ? "disabled" : ""} />
              <span>加入测试</span>
            </label>

            <button class="btn btn-sm ${f.isLocked ? "btn-warn" : "btn-ghost"} btn-toggle-lock"
                    data-id="${escapeHtml(f.id)}" data-locked="${f.isLocked}">
              <i data-lucide="${f.isLocked ? "unlock" : "lock"}"></i>
              <span>${f.isLocked ? "已锁定" : "锁定"}</span>
            </button>
          </div>
        </div>
      </div>`;
  }).join("");

  renderIcons();

  host.querySelectorAll(".chk-join-test").forEach(chk => {
    chk.addEventListener("change", async () => {
      const id = chk.dataset.id;
      const checked = chk.checked;
      state.includedFans[id] = checked;
      try {
        await rpc("setFanLocked", { fanId: id, isLocked: !checked });
        const fan = state.fans.find(x => x.id === id);
        if (fan) fan.isLocked = !checked;
      } catch { }
      renderFanList(state.fans);
      renderChassisAndDock();
    });
  });

  host.querySelectorAll(".btn-toggle-lock").forEach(btn => {
    btn.addEventListener("click", () => {
      const id = btn.dataset.id;
      const nextLock = btn.dataset.locked !== "true";
      runButtonAction(btn, async () => {
        const res = await rpc("setFanLocked", { fanId: id, isLocked: nextLock });
        const fan = state.fans.find(x => x.id === id);
        if (fan) fan.isLocked = nextLock;
        state.includedFans[id] = !nextLock;
        renderFanList(state.fans);
        renderChassisAndDock();
        return res;
      }, {
        busyText: "更新中",
        successTitle: nextLock ? "已锁定保护" : "已解锁通道",
        onSuccess: res => `[${res.name}] ${nextLock ? "已锁定保护，不参与调速扫频。" : "已恢复参与测算。"}`
      }).catch(() => {});
    });
  });
}

function updateLiveHardware(data) {
  const s = data.snap;
  if (!s) return;
  document.getElementById("railCpuTemp").textContent = s.cpuTempC ? `${s.cpuTempC.toFixed(1)} °C` : "-- °C";
  document.getElementById("railGpuTemp").textContent = s.gpuTempC ? `${s.gpuTempC.toFixed(1)} °C` : "-- °C";

  const rpmMap = {};
  let maxRpm = 0;
  (data.fans || []).forEach(f => {
    const r = Number(f.currentRpm || 0);
    rpmMap[f.id] = r;
    if (r > maxRpm) maxRpm = r;
    const card = document.querySelector(`.fan-card-h[data-fan-id="${CSS.escape(f.id)}"]`);
    if (card) {
      const pctEl = card.querySelector(".fan-pct");
      if (pctEl) pctEl.innerHTML = `${Math.round(f.currentPercent || 0)} <small>%</small>`;
    }
  });
  updateLiveRotors(rpmMap);

  if (!state.isCalibrating) {
    document.getElementById("kpiCpuTemp").innerHTML = s.cpuTempC ? `${s.cpuTempC.toFixed(1)} <small>°C</small>` : `-- <small>°C</small>`;
    document.getElementById("kpiCpuPower").innerHTML = s.cpuPowerW > 0 ? `${Math.round(s.cpuPowerW)} <small>W</small>` : `-- <small>W</small>`;
    document.getElementById("kpiGpuTemp").innerHTML = s.gpuTempC ? `${s.gpuTempC.toFixed(1)} <small>°C</small>` : `-- <small>°C</small>`;
    document.getElementById("kpiGpuPower").innerHTML = s.gpuPowerW > 0 ? `${Math.round(s.gpuPowerW)} <small>W</small>` : `-- <small>W</small>`;
    document.getElementById("kpiBoardTemp").innerHTML = s.vrmOrBoardTempC > 0 ? `${s.vrmOrBoardTempC.toFixed(0)} <small>°C</small>` : `-- <small>°C</small>`;
    document.getElementById("kpiActiveRpm").innerHTML = `${Math.round(maxRpm)} <small>RPM</small>`;
    updateHeroActiveRotor(maxRpm, null, null);
  }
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
    onSuccess: res => `已连接 ${res.sourceName}`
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
    onSuccess: res => `请使用手机扫码访问 ${res.url}`
  }).catch(() => {});
});

document.getElementById("btnConnectCloud").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    const relayUrl = document.getElementById("cloudRelayInput").value.trim().replace(/\/+$/, "");
    if (!relayUrl || !relayUrl.startsWith("https://")) throw new Error("请输入有效的 https 服务地址。");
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
    onSuccess: res => `房间号 ${res.roomId} 已建立，请用手机扫码。`
  }).catch(() => {});
});

async function startPcWebRtcPeer(relayUrl, roomId) {
  const statusEl = document.getElementById("rtcStatusText");
  statusEl.textContent = "创建通道";
  const pc = new RTCPeerConnection({
    iceServers: [{ urls: "stun:stun.qq.com:3478" }, { urls: "stun:stun.l.google.com:19302" }]
  });
  state.rtcPeer = pc;
  const dc = pc.createDataChannel("autofan-metrics", { ordered: false, maxRetransmits: 0 });
  dc.onopen = () => {
    statusEl.textContent = "直连成功";
    statusEl.style.color = "#1a73e8";
    setAudioPill("smartphone", "手机直连", "ok");
    setDot("dotStep2", "ok");
  };
  dc.onmessage = ev => handleIncomingMobilePacket(ev.data, "WebRTC");

  const offer = await pc.createOffer();
  await pc.setLocalDescription(offer);
  await new Promise(r => {
    if (pc.iceGatheringState === "complete") return r();
    const timer = setTimeout(r, 1500);
    pc.onicegatheringstatechange = () => { if (pc.iceGatheringState === "complete") { clearTimeout(timer); r(); } };
  });

  const postResp = await fetch(`${relayUrl}/api/signal?room=${encodeURIComponent(roomId)}&role=pc`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ sdp: pc.localDescription })
  });
  if (!postResp.ok) throw new Error(`信令服务返回 ${postResp.status}`);
  statusEl.textContent = "等待扫码";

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

  document.getElementById("meterDbfs").innerHTML = `${db.toFixed(1)} <small>dBFS</small>`;
  document.getElementById("meterPeakHz").innerHTML = `${hz} <small>Hz</small>`;
  const pct = Math.max(3, Math.min(100, ((db + 70) / 60) * 100));
  document.getElementById("meterBarFill").style.width = `${pct}%`;

  if (sample.source) {
    state.audioConnected = true;
    state.audioSourceName = sample.source;
    setAudioPill("mic", sample.source, "ok");
    setDot("dotStep2", "ok");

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
    busyText: "校验中",
    successTitle: "收音校验通过",
    errorTitle: "收音校验失败",
    onSuccess: res => res ? res.message : null
  }).catch(() => {});
});

// ==================== Step 3: 5-Zone Chassis Map + Multi-Series Chart ====================
function initChassisDropZones() {
  document.querySelectorAll(".drop-zone").forEach(zone => {
    zone.addEventListener("dragover", ev => {
      ev.preventDefault();
      zone.classList.add("drag-over");
    });
    zone.addEventListener("dragleave", () => zone.classList.remove("drag-over"));
    zone.addEventListener("drop", async ev => {
      ev.preventDefault();
      zone.classList.remove("drag-over");
      const fanId = ev.dataTransfer.getData("text/plain");
      const targetZone = zone.dataset.zone;
      if (fanId && targetZone) await assignFanPlacement(fanId, targetZone);
    });
  });
}

async function assignFanPlacement(fanId, placement) {
  const fan = state.fans.find(f => f.id === fanId);
  // GPU fan is always locked to GPU automatically
  if (fan && fan.role === "GpuFan") return;

  state.placements[fanId] = placement;
  try {
    const res = await rpc("setFanPlacement", { fanId, placement });
    if (res && res.fans) state.fans = res.fans.filter(f => !f.isHidden);
    if (res && res.profile) state.profile = res.profile;
    showToast(`已定位至 ${PLACEMENT_LABELS[placement] || placement}`, "ok");
  } catch (err) {
    showToast("定位保存失败 " + err.message, "error");
  }

  // Dismiss Stage 3-1 placement pause prompt automatically when user finishes dragging!
  if (state.awaitingPlacementFanId && state.awaitingPlacementFanId === fanId && placement !== "Unassigned") {
    state.awaitingPlacementFanId = null;
    document.getElementById("placementPromptBar")?.classList.add("hidden");
  }

  renderFanList(state.fans);
  renderChassisAndDock();
  updatePumpGateUi();
  if (state.profile && state.completedStage >= 1 && state.subStage === 1) renderStageReport(1, state.profile);
}

function handleAwaitFanPlacement(ev) {
  if (!ev || !ev.fanId) return;
  state.awaitingPlacementFanId = ev.fanId;
  const bar = document.getElementById("placementPromptBar");
  const msg = document.getElementById("placementPromptMsg");
  if (msg) msg.textContent = `已完成 ${shortFanName(ev.fanName)} 扫频，请拖入机箱对应位置以继续`;
  if (bar) bar.classList.remove("hidden");
  renderChassisAndDock();
  renderIcons();
}

document.getElementById("btnRelistenFan").addEventListener("click", e => {
  const targetId = state.awaitingPlacementFanId || state.activeSweepingFanId;
  if (!targetId) return;
  runButtonAction(e.currentTarget, () => rpc("pulseFanChannel", {
    fanId: targetId,
    highPct: 80,
    lowPct: -1,
    holdMs: 4000
  }), {
    busyText: "吹风中",
    errorTitle: "试吹失败"
  }).catch(() => {});
});

function renderChassisAndDock() {
  const zones = state.coolingType === "water"
    ? ["Top", "Rear", "Pump", "Front", "Bottom"]
    : ["Top", "Rear", "Front", "Bottom"];

  ["Top", "Rear", "Pump", "Front", "Bottom"].forEach(z => {
    const zoneEl = document.querySelector(`.drop-zone[data-zone="${z}"]`);
    const slotEl = document.querySelector(`[data-zone-slots="${z}"]`);
    if (!zoneEl || !slotEl) return;
    if (!zones.includes(z)) { zoneEl.classList.add("hidden"); return; }
    zoneEl.classList.remove("hidden");

    const placedFans = state.fans.filter(f => (state.placements[f.id] || "Unassigned") === z);
    zoneEl.classList.toggle("has-fan", placedFans.length > 0);

    slotEl.innerHTML = placedFans.map(f => {
      const rpm = state.fanRpms[f.id] ?? f.currentRpm ?? 0;
      const isSweep = state.activeSweepingFanId === f.id;
      const isPump = z === "Pump" || f.role === "Pump";
      return `
        <div class="zone-chip ${isSweep ? "is-sweeping" : ""} ${isPump ? "is-fixed" : ""}"
             draggable="${!isPump}" data-drag-fan="${escapeHtml(f.id)}" title="${escapeHtml(f.name)}">
          ${fanRotorHtml(f.id, rpm, isPump ? "pump" : "fan", "sm")}
          <span class="zone-chip-rpm" data-chip-rpm="${escapeHtml(f.id)}">${Math.round(rpm)}</span>
        </div>`;
    }).join("");
  });

  // Render 2-Column Square Live Spinning Fan Cards (concise short names, zero overflow)
  const strip = document.getElementById("chassisFanStrip");
  if (strip) {
    const acMap = {};
    (state.profile?.fanAcoustics || []).forEach(a => { acMap[a.fanId] = a; });

    strip.innerHTML = state.fans.map(f => {
      const ac = acMap[f.id];
      const isGpu = f.role === "GpuFan";
      const isPump = f.role === "Pump" || ac?.suspectedPump || state.placements[f.id] === "Pump";
      const pl = isGpu ? "Gpu" : isPump ? "Pump" : (state.placements[f.id] || "Unassigned");
      const isFixed = isGpu || isPump;
      const isSweep = state.activeSweepingFanId === f.id;
      const isWaiting = state.awaitingPlacementFanId === f.id;
      const rpm = state.fanRpms[f.id] ?? f.currentRpm ?? 0;
      const kind = isPump ? "pump" : isGpu ? "gpu" : "fan";
      const pillCls = isPump ? "warn" : isGpu ? "info" : pl !== "Unassigned" ? "ok" : "";
      const pillText = isWaiting ? "请拖入机箱" : PLACEMENT_LABELS[pl];

      return `
        <div class="fan-token-sq ${isSweep ? "is-sweeping" : ""} ${isWaiting ? "is-waiting" : ""} ${isGpu ? "is-locked-pos" : ""} ${isPump ? "is-pump" : ""}"
             draggable="${!isFixed}" data-drag-fan="${escapeHtml(f.id)}" title="${escapeHtml(f.name)}">
          ${fanRotorHtml(f.id, rpm, kind, "md")}
          <div class="fan-token-sq-name">${escapeHtml(shortFanName(f.name))}</div>
          <div class="fan-token-sq-rpm" data-rpm-text="${escapeHtml(f.id)}">${Math.round(rpm)} <small>RPM</small></div>
          <span class="status-pill ${isWaiting ? "info" : pillCls}">${escapeHtml(pillText)}</span>
        </div>`;
    }).join("");

    strip.querySelectorAll("[data-drag-fan][draggable='true']").forEach(el => {
      el.addEventListener("dragstart", ev => ev.dataTransfer.setData("text/plain", el.dataset.dragFan));
    });
  }

  document.querySelectorAll(".zone-chip[draggable='true']").forEach(el => {
    el.addEventListener("dragstart", ev => ev.dataTransfer.setData("text/plain", el.dataset.dragFan));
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

  // Stage 3-1 shows ONLY 1x2 Active RPM + 1x2 Relative Noise; Stage 3-2 / 3-3 shows full 8-card burn-in grid!
  document.getElementById("kpiGridStage1")?.classList.toggle("hidden", idx !== 1);
  document.getElementById("kpiGridBurn")?.classList.toggle("hidden", idx === 1);

  if (state.profile && state.completedStage >= idx) {
    renderStageReport(idx, state.profile);
  } else {
    document.getElementById("stageReportHost").classList.add("hidden");
  }

  updateStageButtons();
  setTimeout(() => liveChart.draw(), 30);
}

function updateStageButtons() {
  const runBtn = document.getElementById("btnRunSubstage");
  const confirmBtn = document.getElementById("btnConfirmNextSubstage");
  const rerunBtn = document.getElementById("btnRerunSubstage");

  const done = state.completedStage >= state.subStage;
  const labels = {
    1: "开始 3-1 声学扫频",
    2: "开始 3-2 烤机散热",
    3: "开始 3-3 波动测绘"
  };
  const nextLabels = {
    1: "确认结果 进入 3-2",
    2: "确认结果 进入 3-3",
    3: "查看拟合曲线"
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
  if (s === 1 && state.coolingType === "water" && !hasConfirmedPumpOrBypass()) {
    showToast("水冷模式请先定位并锁定水泵通道", "error");
    openOnboardingModal(2);
    return;
  }

  await runButtonAction(btn, async () => {
    liveChart.reset();
    state.awaitingPlacementFanId = null;
    document.getElementById("placementPromptBar")?.classList.add("hidden");
    const action = s === 1 ? "runStage1" : s === 2 ? "runStage2" : "runStage3";
    const res = await rpc(action, {
      speedMode: state.speedMode,
      placements: state.placements,
      coolingType: state.coolingType,
      externalPump: state.externalPumpConfirmed
    });
    state.isCalibrating = true;
    setCalibratingUi(true);
    setDot("dotStep3", "active");
    return res;
  }, {
    busyText: "启动中",
    errorTitle: `无法启动阶段 3-${s}`
  }).catch(() => {});
}

document.getElementById("btnRunSubstage").addEventListener("click", e => launchCurrentSubstage(e.currentTarget));
document.getElementById("btnRerunSubstage").addEventListener("click", e => launchCurrentSubstage(e.currentTarget));

document.getElementById("btnConfirmNextSubstage").addEventListener("click", () => {
  if (state.subStage === 1) setSubStage(2);
  else if (state.subStage === 2) setSubStage(3);
  else {
    goStep(4);
    applyPresetUi("Balanced", false);
    if (state.currentOpt) renderOptimizationResult(state.currentOpt);
  }
});

document.getElementById("btnEmergencyStop").addEventListener("click", e => {
  runButtonAction(e.currentTarget, () => rpc("stopCalibration"), {
    busyText: "停止中",
    errorTitle: "急停失败"
  }).catch(() => {});
});

window.addEventListener("keydown", ev => {
  if (ev.key === "Escape" && state.isCalibrating) rpc("stopCalibration").catch(() => {});
});

function updateCalibrationProgress(ev) {
  document.getElementById("calStatusMsg").textContent = (ev.message || "实时监测曲线").replace(/[·/]/g, " ");
  document.getElementById("calPercentText").textContent = `${Math.round(ev.overallPercent || 0)}%`;
  document.getElementById("calProgressFill").style.width = `${ev.overallPercent || 0}%`;
  if (ev.convergenceStatus) {
    document.getElementById("calStageState").textContent = ev.convergenceStatus.replace(/[·/]/g, " ");
  }

  const prevSweep = state.activeSweepingFanId;
  state.activeSweepingFanId = ev.activeFanId || null;

  const s = ev.telemetry;
  if (s) {
    const activeRpm = (ev.activeFanId && s.fanRpms?.[ev.activeFanId])
      ? s.fanRpms[ev.activeFanId]
      : Math.max(0, ...Object.values(s.fanRpms || { _: 0 }));
    const totalW = (s.cpuPowerW || 0) + (s.gpuPowerW || 0);
    const dba = Number(s.audioDeltaDba || 0);

    // Update Stage 3-1 1x2 Hero Cards
    updateHeroActiveRotor(activeRpm, ev.activeFanName || "监测中", ev.activeFanPercent);
    const heroNoiseEl = document.getElementById("heroNoiseVal");
    if (heroNoiseEl) heroNoiseEl.innerHTML = `+${dba.toFixed(1)} <small>dBA</small>`;
    const heroNoiseFill = document.getElementById("heroNoiseFill");
    if (heroNoiseFill) heroNoiseFill.style.width = `${Math.max(4, Math.min(100, (dba / 22) * 100))}%`;

    // Update Stage 3-2 / 3-3 Burn-in Cards
    document.getElementById("kpiCpuTemp").innerHTML = `${s.cpuTempC.toFixed(1)} <small>°C</small>`;
    document.getElementById("kpiCpuPower").innerHTML = s.cpuPowerW > 0 ? `${Math.round(s.cpuPowerW)} <small>W</small>` : `-- <small>W</small>`;
    if (s.cpuBenchNormalized > 0) {
      document.getElementById("kpiCpuScore").innerHTML = `${s.cpuBenchNormalized.toFixed(3)} <small>x</small>`;
    } else if (s.cpuBenchScore > 0) {
      document.getElementById("kpiCpuScore").innerHTML = `1.000 <small>x</small>`;
    }
    document.getElementById("kpiBoardTemp").innerHTML = s.vrmOrBoardTempC > 0 ? `${s.vrmOrBoardTempC.toFixed(0)} <small>°C</small>` : `-- <small>°C</small>`;
    document.getElementById("kpiGpuTemp").innerHTML = `${s.gpuTempC.toFixed(1)} <small>°C</small>`;
    document.getElementById("kpiGpuPower").innerHTML = s.gpuPowerW > 0 ? `${Math.round(s.gpuPowerW)} <small>W</small>` : `-- <small>W</small>`;
    document.getElementById("kpiActiveRpm").innerHTML = `${Math.round(activeRpm)} <small>RPM</small>`;
    document.getElementById("kpiNoise").innerHTML = `+${dba.toFixed(1)} <small>dBA</small>`;

    document.getElementById("railCpuTemp").textContent = `${s.cpuTempC.toFixed(1)} °C`;
    document.getElementById("railGpuTemp").textContent = `${s.gpuTempC.toFixed(1)} °C`;

    if (s.fanRpms) updateLiveRotors(s.fanRpms);
    if (ev.activeFanId) state.fanDba[ev.activeFanId] = dba;

    liveChart.push(s.cpuTempC, s.gpuTempC, dba, activeRpm, totalW);
  }

  if (prevSweep !== state.activeSweepingFanId) renderChassisAndDock();
}

function handleStageCompleted(data) {
  state.isCalibrating = false;
  state.activeSweepingFanId = null;
  state.awaitingPlacementFanId = null;
  document.getElementById("placementPromptBar")?.classList.add("hidden");

  if (data.fans) state.fans = data.fans.filter(f => !f.isHidden);
  if (data.profile) {
    state.profile = data.profile;
    // Reset completedStage cleanly on fresh Stage 1 / Stage 2 runs so Stage 3-3 is never skipped!
    state.completedStage = data.stage || data.profile.completedStage || 0;
    if (state.completedStage < 3) setDot("dotStep4", "");
    (data.profile.fanAcoustics || []).forEach(ac => {
      if (ac.role === "GpuFan") state.placements[ac.fanId] = "Gpu";
      else if (ac.suspectedPump || ac.placement === "Pump") state.placements[ac.fanId] = "Pump";
      else if (ac.placement && ac.placement !== "Unassigned") state.placements[ac.fanId] = ac.placement;
      state.fanDba[ac.fanId] = ac.maxDeltaDba || 0;
    });
  }

  setCalibratingUi(false);
  renderFanList(state.fans);
  renderChassisAndDock();
  updatePumpGateUi();
  renderStageReport(data.stage, state.profile);

  if (data.stage === 1) {
    showResultDialog("ok", "阶段 3-1 完成", "声学扫频数据已保存，显卡与水泵已自动锁定，确认其余风扇位置后进入烤机测试。", false);
  } else if (data.stage === 2) {
    showResultDialog("ok", "阶段 3-2 完成", "烤机散热、CPU 基准性能拐点与主板测温数据已保存，确认后进入波动测绘。", false);
  } else if (data.stage === 3) {
    state.currentOpt = data.defaultResult;
    setDot("dotStep3", "ok");
    setDot("dotStep4", "ok");
    showResultDialog("ok", "全部测算完成", "三阶段标定已完整保存并生成三档预设曲线。", false);
  }

  setSubStage(data.stage);
}

function renderStageReport(stageIdx, profile) {
  const host = document.getElementById("stageReportHost");
  if (!profile) { host.classList.add("hidden"); return; }

  if (stageIdx === 1 && profile.fanAcoustics?.length) {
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
      <div class="report-title"><i data-lucide="check-circle-2"></i><span>阶段 3-1 声学结果</span></div>
      <div class="report-grid">
        <div class="mcard">
          <div class="mcard-label"><i data-lucide="volume-1"></i><span>环境底噪</span></div>
          <div class="mcard-val mono">${(profile.ambientDbfsA || 0).toFixed(1)} <small>dBFS</small></div>
        </div>
        ${cards}
      </div>`;
    host.classList.remove("hidden");
  } else if (stageIdx === 2 && profile.fanSensitivities?.length) {
    const cards = profile.fanSensitivities.map(s => `
      <div class="mcard mcard-ok">
        <div class="mcard-label"><i data-lucide="wind"></i><span class="trunc">${escapeHtml(s.fanName)}</span></div>
        <div class="mcard-val mono">-${Math.max(s.cpuCoolingDegPer10Pct, s.gpuCoolingDegPer10Pct, s.vrmCoolingDegPer10Pct || 0).toFixed(2)} <small>°C</small></div>
        <div class="mcard-label"><span>主导 ${escapeHtml(s.dominantSource)}</span></div>
      </div>`).join("");
    host.innerHTML = `
      <div class="report-title"><i data-lucide="check-circle-2"></i><span>阶段 3-2 散热报告</span></div>
      <div class="report-grid">
        <div class="mcard"><div class="mcard-label"><i data-lucide="cpu"></i><span>CPU 满载</span></div><div class="mcard-val mono">${(profile.baseCpuLoadBaselineC || 0).toFixed(1)} <small>°C</small></div></div>
        <div class="mcard"><div class="mcard-label"><i data-lucide="monitor"></i><span>GPU 满载</span></div><div class="mcard-val mono">${(profile.baseGpuLoadBaselineC || 0).toFixed(1)} <small>°C</small></div></div>
        ${cards}
      </div>`;
    host.classList.remove("hidden");
  } else if (stageIdx === 3 && profile.dynamicProfile) {
    const d = profile.dynamicProfile;
    host.innerHTML = `
      <div class="report-title"><i data-lucide="check-circle-2"></i><span>阶段 3-3 动态延时参数</span></div>
      <div class="report-grid">
        <div class="mcard mcard-ok"><div class="mcard-label"><i data-lucide="cpu"></i><span>CPU 滞回</span></div><div class="mcard-val mono">±${d.recommendedCpuHysteresisC.toFixed(1)} <small>°C</small></div></div>
        <div class="mcard mcard-ok"><div class="mcard-label"><i data-lucide="timer"></i><span>CPU 升速延时</span></div><div class="mcard-val mono">${d.recommendedCpuResponseUpSec} <small>秒</small></div></div>
        <div class="mcard mcard-ok"><div class="mcard-label"><i data-lucide="monitor"></i><span>GPU 滞回</span></div><div class="mcard-val mono">±${d.recommendedGpuHysteresisC.toFixed(1)} <small>°C</small></div></div>
        <div class="mcard mcard-ok"><div class="mcard-label"><i data-lucide="timer"></i><span>GPU 升速延时</span></div><div class="mcard-val mono">${d.recommendedGpuResponseUpSec} <small>秒</small></div></div>
      </div>`;
    host.classList.remove("hidden");
  } else {
    host.classList.add("hidden");
  }
  renderIcons();
}

// ==================== Step 4: Curves & Export (Zero Resonance Badges, Zero Slashes/Dots) ====================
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
  document.querySelectorAll("#presetSegment .seg-btn").forEach(b => b.classList.toggle("active", b.dataset.preset === preset));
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

let solveDebounceTimer = null;
function scheduleSolve(overrideSliders) {
  if (solveDebounceTimer) clearTimeout(solveDebounceTimer);
  solveDebounceTimer = setTimeout(() => {
    solveDebounceTimer = null;
    solveNow(overrideSliders);
  }, 60);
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
    scheduleSolve(true);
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
    showToast("拟合失败 " + err.message, "error");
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
    const sub = p.isLockedPump ? "恒速 100%" : `${Math.round(p.targetIdlePercent)}% 至 ${Math.round(p.targetLoadPercent)}%`;
    return `
      <div class="plan-item ${p.fanId === state.selectedFanId ? "active" : ""}" data-id="${escapeHtml(p.fanId)}">
        <i data-lucide="${iconName}"></i>
        <div class="plan-item-info">
          <div class="plan-item-name">${escapeHtml(p.fanName)}</div>
          <div class="plan-item-sub">${escapeHtml(sub)}</div>
        </div>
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
    chips.push(`<span class="status-pill"><i data-lucide="timer"></i><span>升速 ${c0.responseTimeUpSec}秒</span></span>`);
    chips.push(`<span class="status-pill"><i data-lucide="timer-reset"></i><span>降速 ${c0.responseTimeDownSec}秒</span></span>`);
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
    busyText: "导出中",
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
    onSuccess: res => `已恢复配置文件 ${res.backupPath}`
  }).catch(() => {});
});

document.getElementById("btnOpenTable").addEventListener("click", () => {
  if (!state.currentOpt) return;
  const rows = state.currentOpt.fanPlans.map(p => {
    const c = p.curves && p.curves[0];
    const pts = c ? c.points.map(x => `${x.tempC}°C 至 ${x.percent}%`).join("，") : `${Math.round(p.flatPercent)}%`;
    return `<tr>
      <td><strong>${escapeHtml(p.fanName)}</strong></td>
      <td>${escapeHtml(p.curveType)}</td>
      <td class="mono">${escapeHtml(pts)}</td>
      <td class="mono">${c ? `±${c.hysteresisUpC}°C` : "-"}</td>
      <td class="mono">${c ? `${c.responseTimeUpSec}秒` : "-"}</td>
      <td class="mono">${c ? `${c.responseTimeDownSec}秒` : "-"}</td>
    </tr>`;
  }).join("");

  document.getElementById("tableModalBody").innerHTML = `
    <table class="param-table">
      <thead><tr><th>通道</th><th>类型</th><th>温度与转速节点</th><th>滞回</th><th>升速延时</th><th>降速延时</th></tr></thead>
      <tbody>${rows}</tbody>
    </table>`;
  document.getElementById("tableModal").classList.remove("hidden");
});

// ==================== Buttons & Modals ====================
document.getElementById("btnInstallFurMark").addEventListener("click", e => {
  runButtonAction(e.currentTarget, async () => {
    const res = await rpc("installFurMark");
    await runSystemCheck();
    return res;
  }, {
    busyText: "安装中",
    successTitle: "FurMark 2 已安装",
    errorTitle: "安装失败",
    onSuccess: res => res.message
  }).catch(() => {});
});

document.getElementById("btnRescan").addEventListener("click", e => {
  runButtonAction(e.currentTarget, runSystemCheck, {
    busyText: "扫描中",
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
document.getElementById("btnClearLogs").addEventListener("click", async () => { await rpc("clearLogs"); state.logs = []; renderAllLogs(); });
document.getElementById("btnOpenLogDir").addEventListener("click", () => rpc("openLogFolder"));
document.getElementById("btnCopyLogs").addEventListener("click", async () => {
  const txt = state.logs.map(l => l.formatted || `[${l.level}] ${l.message}`).join("\n");
  await navigator.clipboard.writeText(txt);
  showToast("日志已复制", "ok");
});

document.getElementById("btnResultOk").addEventListener("click", () => document.getElementById("resultModal").classList.add("hidden"));
document.getElementById("btnResultLogs").addEventListener("click", () => {
  document.getElementById("resultModal").classList.add("hidden");
  openLogsModal();
});
document.getElementById("btnCloseModal").addEventListener("click", () => document.getElementById("tableModal").classList.add("hidden"));

document.getElementById("btnNextTo2").addEventListener("click", () => {
  if (state.coolingType === "water" && !hasConfirmedPumpOrBypass()) {
    showToast("水冷散热请先定位并锁定水泵通道", "error");
    openOnboardingModal(2);
    return;
  }
  goStep(2);
});
document.getElementById("btnBackTo1").addEventListener("click", () => goStep(1));
document.getElementById("btnNextTo3").addEventListener("click", () => {
  if (state.coolingType === "water" && !hasConfirmedPumpOrBypass()) {
    showToast("水冷散热请先定位并锁定水泵通道", "error");
    openOnboardingModal(2);
    return;
  }
  if (!state.audioConnected && HAS_WEBVIEW) {
    showResultDialog("warn", "尚未连接收音设备", "请先连接手机或电脑麦克风，确认顶部「已连接收音设备」亮蓝后再进入测算。", false);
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
  setTimeout(() => el.remove(), 3800);
}

function escapeHtml(s) {
  return String(s ?? "").replace(/[&<>"']/g, m => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;" }[m]));
}

window.addEventListener("resize", () => {
  if (state.step === 4 && state.currentOpt) curveChart.render(getSelectedPlan());
  if (state.step === 3) liveChart.draw();
});

// ==================== Standalone Browser Preview Mode (when opened directly as index.html) ====================
async function mockPreviewRpc(action, payload) {
  const mockFans = [
    { id: "ADLX/AMD Radeon RX 9070 XT/768/control", name: "AMD Radeon RX 9070 XT", role: "GpuFan", placement: "Gpu", isLocked: false, currentRpm: 1110, currentPercent: 40 },
    { id: "/lpc/it8689e/0/control/0", name: "顶部冷排风扇 #1", role: "CaseOrRadiator", placement: "Top", isLocked: false, currentRpm: 1440, currentPercent: 50 },
    { id: "/lpc/it8689e/0/control/4", name: "水冷泵 #5", role: "Pump", placement: "Pump", isLocked: true, currentRpm: 2370, currentPercent: 100 },
    { id: "/lpc/it8689e/0/control/5", name: "背部排风扇 #6", role: "CaseOrRadiator", placement: "Rear", isLocked: false, currentRpm: 960, currentPercent: 40 }
  ];

  if (action === "systemCheck") {
    return { isAdmin: true, furMarkFound: true, fans: mockFans, tempSensors: new Array(18).fill({}), audioDevices: [{ id: "m1", name: "默认麦克风", isDefault: true }] };
  }
  if (action === "getSavedProfile") {
    const sampleOpt = {
      estimatedFullLoadCpuTempC: 79, estimatedFullLoadGpuTempC: 61, estimatedFullLoadDeltaDba: 8.6,
      estimatedCpuClockRetentionPct: 97, estimatedGpuClockRetentionPct: 98,
      fanPlans: [
        { fanId: mockFans[0].id, fanName: mockFans[0].name, role: "GpuFan", isLockedPump: false, curveType: "Graph", targetIdlePercent: 0, targetLoadPercent: 62, curves: [{ tempSensorName: "GPU Core", hysteresisUpC: 2, responseTimeUpSec: 2, responseTimeDownSec: 4, points: [{ tempC: 35, percent: 0 }, { tempC: 50, percent: 32 }, { tempC: 65, percent: 62 }, { tempC: 80, percent: 88 }] }] },
        { fanId: mockFans[1].id, fanName: mockFans[1].name, role: "CaseOrRadiator", isLockedPump: false, curveType: "Graph", targetIdlePercent: 25, targetLoadPercent: 72, curves: [{ tempSensorName: "CPU Tdie", hysteresisUpC: 3.5, responseTimeUpSec: 4, responseTimeDownSec: 5, points: [{ tempC: 40, percent: 25 }, { tempC: 62, percent: 48 }, { tempC: 80, percent: 72 }, { tempC: 92, percent: 95 }] }] },
        { fanId: mockFans[2].id, fanName: mockFans[2].name, role: "Pump", isLockedPump: true, curveType: "Flat", flatPercent: 100, targetIdlePercent: 100, targetLoadPercent: 100, curves: [] },
        { fanId: mockFans[3].id, fanName: mockFans[3].name, role: "CaseOrRadiator", isLockedPump: false, curveType: "Mix", targetIdlePercent: 25, targetLoadPercent: 58, curves: [{ tempSensorName: "主板热区", hysteresisUpC: 2.5, responseTimeUpSec: 3, responseTimeDownSec: 5, points: [{ tempC: 35, percent: 25 }, { tempC: 48, percent: 45 }, { tempC: 60, percent: 62 }, { tempC: 72, percent: 82 }] }] }
      ]
    };
    return {
      hasProfile: true, completedStage: 3, defaultResult: sampleOpt,
      profile: {
        completedStage: 3, ambientDbfsA: -71.2, baseCpuLoadBaselineC: 82.4, baseGpuLoadBaselineC: 56.0,
        fanAcoustics: mockFans.map((f, i) => ({ fanId: f.id, fanName: f.name, role: f.role, placement: f.placement, isLocked: f.isLocked, suspectedPump: f.role === "Pump", maxDeltaDba: [17.7, 12.9, 0.8, 9.3][i], points: [{ rpm: [3164, 2328, 2377, 2090][i] }] })),
        fanSensitivities: [
          { fanId: mockFans[0].id, fanName: mockFans[0].name, cpuCoolingDegPer10Pct: 0, gpuCoolingDegPer10Pct: 2.1, vrmCoolingDegPer10Pct: 0.2, dominantSource: "GPU" },
          { fanId: mockFans[1].id, fanName: mockFans[1].name, cpuCoolingDegPer10Pct: 1.4, gpuCoolingDegPer10Pct: 0.3, vrmCoolingDegPer10Pct: 0.6, dominantSource: "CPU" },
          { fanId: mockFans[3].id, fanName: mockFans[3].name, cpuCoolingDegPer10Pct: 0.3, gpuCoolingDegPer10Pct: 0.8, vrmCoolingDegPer10Pct: 1.1, dominantSource: "主板热区" }
        ],
        dynamicProfile: { recommendedCpuHysteresisC: 3.5, recommendedCpuResponseUpSec: 4, recommendedGpuHysteresisC: 2.0, recommendedGpuResponseUpSec: 2 }
      }
    };
  }
  if (action === "setFanPlacement") {
    return { fanId: payload.fanId, placement: payload.placement };
  }
  if (action === "setFanLocked") {
    return { fanId: payload.fanId, isLocked: payload.isLocked, name: payload.fanId };
  }
  if (action === "selectAudio") {
    setTimeout(() => updateAudioMeter({ dbfsA: -54.2, peakFrequencyHz: 258, source: "手机局域网 HTTPS 预览" }), 200);
    return { url: "https://192.168.31.96:18443", certUrl: "https://192.168.31.96:18443/cert.crt", qrSvg: `<svg viewBox="0 0 100 100" xmlns="http://www.w3.org/2000/svg"><rect width="100" height="100" fill="#fff"/><rect x="10" y="10" width="26" height="26" fill="#0f172a"/><rect x="15" y="15" width="16" height="16" fill="#fff"/><rect x="19" y="19" width="8" height="8" fill="#0f172a"/><rect x="64" y="10" width="26" height="26" fill="#0f172a"/><rect x="69" y="15" width="16" height="16" fill="#fff"/><rect x="73" y="19" width="8" height="8" fill="#0f172a"/><rect x="10" y="64" width="26" height="26" fill="#0f172a"/><rect x="15" y="69" width="16" height="16" fill="#fff"/><rect x="19" y="73" width="8" height="8" fill="#0f172a"/><rect x="44" y="44" width="12" height="12" fill="#0f172a"/><rect x="64" y="64" width="12" height="12" fill="#0f172a"/><rect x="78" y="78" width="12" height="12" fill="#0f172a"/></svg>` };
  }
  if (action === "confirmPumpChannel") {
    return { confirmed: true, fanId: payload.fanId, name: payload.fanId, fans: mockFans };
  }
  if (action === "solveCurves") {
    const saved = await mockPreviewRpc("getSavedProfile");
    return saved.defaultResult;
  }
  return { ok: true, message: "预览模式演示完成" };
}

(async function init() {
  renderIcons();
  initChassisDropZones();
  applyCoolingTypeUi(state.coolingType);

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
        if (ac.role === "GpuFan") state.placements[ac.fanId] = "Gpu";
        else if (ac.suspectedPump || ac.placement === "Pump") state.placements[ac.fanId] = "Pump";
        else if (ac.placement && ac.placement !== "Unassigned") state.placements[ac.fanId] = ac.placement;
      });
      if (state.completedStage >= 3) {
        state.currentOpt = saved.defaultResult;
        setDot("dotStep4", "ok");
        document.getElementById("btnLoadSaved").classList.remove("hidden");
      }
      renderChassisAndDock();
      updateStageButtons();
    }
  } catch { }

  // Show onboarding guide on first launch (or always in standalone browser preview!)
  if (!HAS_WEBVIEW || !localStorage.getItem("autofan_guide_seen")) {
    openOnboardingModal(1);
  }

  // In standalone browser preview, populate live chart & KPI cards so the user immediately sees the full effect!
  if (!HAS_WEBVIEW) {
    updateAudioMeter({ dbfsA: -58.4, peakFrequencyHz: 258, source: "手机局域网 HTTPS 预览" });
    document.getElementById("railCpuTemp").textContent = "68.5 °C";
    document.getElementById("railGpuTemp").textContent = "56.0 °C";
    updateHeroActiveRotor(2120, "顶部冷排风扇 #1", 80);
    document.getElementById("heroNoiseVal").innerHTML = `+8.4 <small>dBA</small>`;
    document.getElementById("heroNoiseFill").style.width = "42%";
    document.getElementById("kpiCpuTemp").innerHTML = `68.5 <small>°C</small>`;
    document.getElementById("kpiCpuPower").innerHTML = `174 <small>W</small>`;
    document.getElementById("kpiCpuScore").innerHTML = `1.007 <small>x</small>`;
    document.getElementById("kpiBoardTemp").innerHTML = `44 <small>°C</small>`;
    document.getElementById("kpiGpuTemp").innerHTML = `56.0 <small>°C</small>`;
    document.getElementById("kpiGpuPower").innerHTML = `339 <small>W</small>`;
    document.getElementById("kpiActiveRpm").innerHTML = `2120 <small>RPM</small>`;
    document.getElementById("kpiNoise").innerHTML = `+8.4 <small>dBA</small>`;
    for (let i = 0; i < 28; i++) {
      liveChart.push(
        42 + Math.min(44, i * 1.9 + Math.sin(i * 0.4) * 1.5),
        36 + Math.min(26, i * 1.1),
        1.2 + Math.min(11, i * 0.38),
        900 + Math.min(1500, i * 58),
        90 + Math.min(360, i * 14)
      );
    }
  }
})();
