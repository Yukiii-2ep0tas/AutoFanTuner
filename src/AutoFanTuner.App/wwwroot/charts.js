// High-DPI Canvas Charts: Multi-Series Telemetry (Temp, RPM, Power, Noise) & Clean Fan Curve (Zero Resonance Bands)

class LiveTelemetryChart {
  constructor(canvas) {
    this.canvas = canvas;
    this.ctx = canvas.getContext("2d");
    this.points = [];
    this.maxPoints = 90;
  }

  reset() {
    this.points = [];
    this.draw();
  }

  push(cpuC, gpuC, deltaDba, activeRpm = 0, totalPowerW = 0) {
    this.points.push({
      cpuC: Number(cpuC || 0),
      gpuC: Number(gpuC || 0),
      deltaDba: Number(deltaDba || 0),
      rpm: Number(activeRpm || 0),
      powerW: Number(totalPowerW || 0)
    });
    if (this.points.length > this.maxPoints) this.points.shift();
    this.draw();
  }

  draw() {
    const dpr = window.devicePixelRatio || 1;
    const rect = this.canvas.getBoundingClientRect();
    const w = Math.max(300, rect.width || 620);
    const h = Math.max(175, Math.min(260, (rect.height || 215)));
    this.canvas.width = w * dpr;
    this.canvas.height = h * dpr;
    const ctx = this.ctx;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

    const pad = { l: 42, r: 44, t: 14, b: 22 };
    const pw = w - pad.l - pad.r;
    const ph = h - pad.t - pad.b;

    ctx.clearRect(0, 0, w, h);

    // Grid: Left axis = Temperature (20..100°C), Right axis = ΔdBA (0..24 dBA)
    ctx.strokeStyle = "rgba(148,163,184,0.12)";
    ctx.lineWidth = 1;
    ctx.font = "11px Segoe UI, sans-serif";
    for (let i = 0; i <= 4; i++) {
      const y = pad.t + (ph * i) / 4;
      ctx.beginPath();
      ctx.moveTo(pad.l, y);
      ctx.lineTo(w - pad.r, y);
      ctx.stroke();

      const tempVal = 100 - i * 20;
      const dbVal = 24 - i * 6;
      ctx.fillStyle = "#94a3b8";
      ctx.textAlign = "right";
      ctx.fillText(`${tempVal}°C`, pad.l - 6, y + 4);
      ctx.textAlign = "left";
      ctx.fillStyle = "#34d399";
      ctx.fillText(`+${dbVal}dB`, w - pad.r + 6, y + 4);
    }

    if (this.points.length < 2) return;

    const plotLine = (selector, minV, maxV, color, dashed = false, width = 2) => {
      ctx.save();
      ctx.strokeStyle = color;
      ctx.lineWidth = width;
      if (dashed) ctx.setLineDash([5, 4]);
      ctx.beginPath();
      this.points.forEach((pt, idx) => {
        const x = pad.l + (pw * idx) / Math.max(1, this.points.length - 1);
        const norm = Math.max(0, Math.min(1, (selector(pt) - minV) / (maxV - minV)));
        const y = pad.t + ph * (1 - norm);
        if (idx === 0) ctx.moveTo(x, y);
        else ctx.lineTo(x, y);
      });
      ctx.stroke();
      ctx.restore();
    };

    // Normalized scales: Temp [20..100°C], RPM [0..3400], Total Power [0..520W], Noise [0..24 dBA]
    plotLine(p => p.powerW, 0, 520, "#fb7185", false, 1.6);
    plotLine(p => p.rpm, 0, 3400, "#a78bfa", true, 1.6);
    plotLine(p => p.cpuC, 20, 100, "#38bdf8", false, 2.2);
    plotLine(p => p.gpuC, 20, 100, "#fbbf24", false, 2.2);
    plotLine(p => p.deltaDba, 0, 24, "#34d399", true, 2.0);
  }
}

class FanCurveChart {
  constructor(canvas) {
    this.canvas = canvas;
    this.ctx = canvas.getContext("2d");
    this.plan = null;
  }

  render(plan) {
    this.plan = plan;
    const dpr = window.devicePixelRatio || 1;
    const rect = this.canvas.getBoundingClientRect();
    const w = Math.max(360, rect.width || 620);
    const h = 265;
    this.canvas.width = w * dpr;
    this.canvas.height = h * dpr;
    const ctx = this.ctx;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);

    const pad = { l: 46, r: 22, t: 24, b: 34 };
    const pw = w - pad.l - pad.r;
    const ph = h - pad.t - pad.b;

    const minT = 20, maxT = 100;
    const xOf = t => pad.l + ((Math.max(minT, Math.min(maxT, t)) - minT) / (maxT - minT)) * pw;
    const yOf = p => pad.t + (1 - Math.max(0, Math.min(100, p)) / 100) * ph;

    ctx.clearRect(0, 0, w, h);

    ctx.strokeStyle = "rgba(148,163,184,0.12)";
    ctx.lineWidth = 1;
    ctx.font = "11px Segoe UI, sans-serif";
    for (let pct = 0; pct <= 100; pct += 20) {
      const y = yOf(pct);
      ctx.beginPath();
      ctx.moveTo(pad.l, y);
      ctx.lineTo(w - pad.r, y);
      ctx.stroke();
      ctx.fillStyle = "#94a3b8";
      ctx.textAlign = "right";
      ctx.fillText(`${pct}%`, pad.l - 7, y + 4);
    }
    for (let temp = 20; temp <= 100; temp += 10) {
      const x = xOf(temp);
      ctx.beginPath();
      ctx.moveTo(x, pad.t);
      ctx.lineTo(x, h - pad.b);
      ctx.stroke();
      ctx.fillStyle = "#94a3b8";
      ctx.textAlign = "center";
      ctx.fillText(`${temp}°C`, x, h - pad.b + 16);
    }

    if (!plan) return;

    if (plan.curveType === "Flat" || !plan.curves || plan.curves.length === 0) {
      const y = yOf(plan.flatPercent ?? 100);
      ctx.strokeStyle = plan.isLockedPump ? "#fbbf24" : "#38bdf8";
      ctx.lineWidth = 2.6;
      ctx.beginPath();
      ctx.moveTo(pad.l, y);
      ctx.lineTo(w - pad.r, y);
      ctx.stroke();
      ctx.fillStyle = "#f8fafc";
      ctx.textAlign = "left";
      ctx.fillText(`恒定转速 ${Math.round(plan.flatPercent ?? 100)}%`, pad.l + 10, Math.max(pad.t + 14, y - 8));
      return;
    }

    const palette = ["#38bdf8", "#fbbf24", "#34d399"];
    plan.curves.forEach((curve, idx) => {
      const color = palette[idx % palette.length];
      const pts = [...(curve.points || [])].sort((a, b) => a.tempC - b.tempC);
      if (pts.length === 0) return;

      if (idx === 0) {
        const grad = ctx.createLinearGradient(0, pad.t, 0, h - pad.b);
        grad.addColorStop(0, "rgba(56, 189, 248, 0.24)");
        grad.addColorStop(1, "rgba(56, 189, 248, 0.01)");
        ctx.fillStyle = grad;
        ctx.beginPath();
        ctx.moveTo(xOf(minT), yOf(pts[0].percent));
        pts.forEach(p => ctx.lineTo(xOf(p.tempC), yOf(p.percent)));
        ctx.lineTo(xOf(maxT), yOf(pts[pts.length - 1].percent));
        ctx.lineTo(xOf(maxT), yOf(0));
        ctx.lineTo(xOf(minT), yOf(0));
        ctx.closePath();
        ctx.fill();
      }

      ctx.strokeStyle = color;
      ctx.lineWidth = 2.5;
      ctx.beginPath();
      ctx.moveTo(xOf(minT), yOf(pts[0].percent));
      pts.forEach(p => ctx.lineTo(xOf(p.tempC), yOf(p.percent)));
      ctx.lineTo(xOf(maxT), yOf(pts[pts.length - 1].percent));
      ctx.stroke();

      pts.forEach(p => {
        const cx = xOf(p.tempC), cy = yOf(p.percent);
        ctx.fillStyle = "#0b1120";
        ctx.strokeStyle = color;
        ctx.lineWidth = 2.2;
        ctx.beginPath();
        ctx.arc(cx, cy, 4.2, 0, Math.PI * 2);
        ctx.fill();
        ctx.stroke();

        ctx.fillStyle = "#e2e8f0";
        ctx.textAlign = "center";
        ctx.fillText(`${Math.round(p.percent)}%`, cx, Math.max(pad.t + 12, cy - 9));
      });

      ctx.fillStyle = color;
      ctx.fillRect(pad.l + idx * 170, 7, 10, 4);
      ctx.fillStyle = "#cbd5e1";
      ctx.textAlign = "left";
      ctx.fillText(`${curve.tempSensorName || curve.curveName}`, pad.l + idx * 170 + 14, 12);
    });
  }
}

window.LiveTelemetryChart = LiveTelemetryChart;
window.FanCurveChart = FanCurveChart;
