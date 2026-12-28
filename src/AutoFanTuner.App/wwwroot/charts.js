// High-DPI Responsive Material 3 Light Canvas Charts
// Measures exact container dimensions on every render -> ZERO stretching, ZERO overflow!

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
    const parent = this.canvas.parentElement;
    if (!parent) return;
    const rect = parent.getBoundingClientRect();
    if (rect.width < 40 || rect.height < 40) return;

    const dpr = window.devicePixelRatio || 1;
    const w = Math.floor(rect.width);
    const h = Math.floor(rect.height);
    this.canvas.width = w * dpr;
    this.canvas.height = h * dpr;

    const ctx = this.ctx;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const pad = { l: 42, r: 44, t: 10, b: 18 };
    const pw = w - pad.l - pad.r;
    const ph = h - pad.t - pad.b;

    ctx.strokeStyle = "#eef2f6";
    ctx.lineWidth = 1;
    ctx.font = "11px 'Segoe UI Variable', 'Segoe UI', sans-serif";

    for (let i = 0; i <= 4; i++) {
      const y = pad.t + (ph * i) / 4;
      ctx.beginPath();
      ctx.moveTo(pad.l, y);
      ctx.lineTo(w - pad.r, y);
      ctx.stroke();

      const tempVal = 100 - i * 20;
      const dbVal = 24 - i * 6;
      ctx.fillStyle = "#747775";
      ctx.textAlign = "right";
      ctx.fillText(`${tempVal}°C`, pad.l - 7, y + 4);
      ctx.textAlign = "left";
      ctx.fillStyle = "#0b57d0";
      ctx.fillText(`+${dbVal}dB`, w - pad.r + 7, y + 4);
    }

    if (this.points.length < 2) return;

    const plotLine = (selector, minV, maxV, color, dashed = false, width = 2) => {
      ctx.save();
      ctx.strokeStyle = color;
      ctx.lineWidth = width;
      ctx.lineJoin = "round";
      ctx.lineCap = "round";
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

    plotLine(p => p.powerW, 0, 560, "#8ab4f8", false, 1.8);
    plotLine(p => p.rpm, 0, 3400, "#5f6368", true, 1.6);
    plotLine(p => p.gpuC, 20, 100, "#1f1f1f", false, 2.2);
    plotLine(p => p.cpuC, 20, 100, "#0b57d0", false, 2.5);
    plotLine(p => p.deltaDba, 0, 24, "#0b57d0", true, 1.9);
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
    const parent = this.canvas.parentElement;
    if (!parent) return;
    const rect = parent.getBoundingClientRect();
    if (rect.width < 60 || rect.height < 60) return;

    const dpr = window.devicePixelRatio || 1;
    const w = Math.floor(rect.width);
    const h = Math.floor(rect.height);
    this.canvas.width = w * dpr;
    this.canvas.height = h * dpr;

    const ctx = this.ctx;
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.clearRect(0, 0, w, h);

    const pad = { l: 46, r: 22, t: 26, b: 30 };
    const pw = w - pad.l - pad.r;
    const ph = h - pad.t - pad.b;

    const minT = 20, maxT = 100;
    const xOf = t => pad.l + ((Math.max(minT, Math.min(maxT, t)) - minT) / (maxT - minT)) * pw;
    const yOf = p => pad.t + (1 - Math.max(0, Math.min(100, p)) / 100) * ph;

    ctx.strokeStyle = "#eef2f6";
    ctx.lineWidth = 1;
    ctx.font = "11px 'Segoe UI Variable', 'Segoe UI', sans-serif";

    for (let pct = 0; pct <= 100; pct += 20) {
      const y = yOf(pct);
      ctx.beginPath();
      ctx.moveTo(pad.l, y);
      ctx.lineTo(w - pad.r, y);
      ctx.stroke();
      ctx.fillStyle = "#747775";
      ctx.textAlign = "right";
      ctx.fillText(`${pct}%`, pad.l - 8, y + 4);
    }

    for (let temp = 20; temp <= 100; temp += 10) {
      const x = xOf(temp);
      ctx.beginPath();
      ctx.moveTo(x, pad.t);
      ctx.lineTo(x, h - pad.b);
      ctx.stroke();
      ctx.fillStyle = "#747775";
      ctx.textAlign = "center";
      ctx.fillText(`${temp}°C`, x, h - pad.b + 17);
    }

    if (!plan) return;

    if (plan.curveType === "Flat" || !plan.curves || plan.curves.length === 0) {
      const pct = plan.flatPercent ?? 100;
      const y = yOf(pct);
      ctx.strokeStyle = plan.isLockedPump ? "#1f1f1f" : "#0b57d0";
      ctx.lineWidth = 2.6;
      ctx.beginPath();
      ctx.moveTo(pad.l, y);
      ctx.lineTo(w - pad.r, y);
      ctx.stroke();

      ctx.fillStyle = "#1f1f1f";
      ctx.textAlign = "left";
      ctx.font = "600 12px 'Segoe UI Variable', 'Segoe UI', sans-serif";
      ctx.fillText(`恒定转速 ${Math.round(pct)}%`, pad.l + 12, Math.max(pad.t + 16, y - 10));
      return;
    }

    const palette = ["#0b57d0", "#1f1f1f", "#5f6368"];
    plan.curves.forEach((curve, idx) => {
      const color = palette[idx % palette.length];
      const pts = [...(curve.points || [])].sort((a, b) => a.tempC - b.tempC);
      if (!pts.length) return;

      if (idx === 0) {
        const grad = ctx.createLinearGradient(0, pad.t, 0, h - pad.b);
        grad.addColorStop(0, "rgba(11, 87, 208, 0.14)");
        grad.addColorStop(1, "rgba(11, 87, 208, 0.01)");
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

      ctx.save();
      ctx.strokeStyle = color;
      ctx.lineWidth = idx === 0 ? 2.6 : 2.1;
      ctx.lineJoin = "round";
      if (idx > 0) ctx.setLineDash([6, 4]);
      ctx.beginPath();
      ctx.moveTo(xOf(minT), yOf(pts[0].percent));
      pts.forEach(p => ctx.lineTo(xOf(p.tempC), yOf(p.percent)));
      ctx.lineTo(xOf(maxT), yOf(pts[pts.length - 1].percent));
      ctx.stroke();
      ctx.restore();

      pts.forEach(p => {
        const cx = xOf(p.tempC), cy = yOf(p.percent);
        ctx.fillStyle = "#ffffff";
        ctx.strokeStyle = color;
        ctx.lineWidth = 2.4;
        ctx.beginPath();
        ctx.arc(cx, cy, 4.5, 0, Math.PI * 2);
        ctx.fill();
        ctx.stroke();

        ctx.fillStyle = "#1f1f1f";
        ctx.textAlign = "center";
        ctx.font = "600 11px 'Segoe UI Variable', 'Segoe UI', sans-serif";
        ctx.fillText(`${Math.round(p.percent)}%`, cx, Math.max(pad.t + 12, cy - 10));
      });

      ctx.fillStyle = color;
      ctx.fillRect(pad.l + idx * 170, 8, 12, 3);
      ctx.fillStyle = "#444746";
      ctx.textAlign = "left";
      ctx.font = "500 11.5px 'Segoe UI Variable', 'Segoe UI', sans-serif";
      ctx.fillText(`${curve.tempSensorName || curve.curveName}`, pad.l + idx * 170 + 18, 13);
    });
  }
}

window.LiveTelemetryChart = LiveTelemetryChart;
window.FanCurveChart = FanCurveChart;
