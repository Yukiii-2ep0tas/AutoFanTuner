import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { WebSocketServer } from "ws";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const PORT = Number(process.env.PORT || 8080);
const STATIC_DIR = process.env.STATIC_DIR || path.join(__dirname, "public");

// Ephemeral in-memory WebRTC signaling mailbox (auto-purged after 5 minutes)
const signals = new Map();
// Active WSS fallback rooms: roomId -> { pc: Set<ws>, phone: Set<ws> }
const rooms = new Map();

setInterval(() => {
  const now = Date.now();
  for (const [k, v] of signals.entries()) {
    if (v.expiresAt < now) signals.delete(k);
  }
}, 60_000).unref();

const mime = {
  ".html": "text/html; charset=utf-8",
  ".js": "application/javascript; charset=utf-8",
  ".css": "text/css; charset=utf-8",
  ".json": "application/json; charset=utf-8"
};

const server = http.createServer((req, res) => {
  const url = new URL(req.url || "/", `http://${req.headers.host || "localhost"}`);
  res.setHeader("Access-Control-Allow-Origin", "*");
  res.setHeader("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
  res.setHeader("Access-Control-Allow-Headers", "Content-Type");

  if (req.method === "OPTIONS") {
    res.writeHead(204);
    res.end();
    return;
  }

  if (url.pathname === "/healthz") {
    res.writeHead(200, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ ok: true, rooms: rooms.size }));
    return;
  }

  // WebRTC SDP signaling mailbox
  if (url.pathname === "/api/signal") {
    const room = (url.searchParams.get("room") || "").toUpperCase().replace(/[^A-Z0-9]/g, "");
    const role = url.searchParams.get("role") === "phone" ? "phone" : "pc";
    if (!room || room.length > 16) {
      res.writeHead(400, { "Content-Type": "application/json" });
      res.end(JSON.stringify({ error: "invalid room" }));
      return;
    }
    const key = `${room}:${role}`;

    if (req.method === "POST") {
      let body = "";
      req.on("data", chunk => {
        body += chunk;
        if (body.length > 24_000) req.destroy();
      });
      req.on("end", () => {
        signals.set(key, { body, expiresAt: Date.now() + 300_000 });
        res.writeHead(200, { "Content-Type": "application/json" });
        res.end(JSON.stringify({ ok: true }));
      });
      return;
    }

    if (req.method === "GET") {
      const rec = signals.get(key);
      if (!rec || rec.expiresAt < Date.now()) {
        res.writeHead(404, { "Content-Type": "application/json" });
        res.end(JSON.stringify({ pending: true }));
        return;
      }
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(rec.body);
      return;
    }
  }

  // Serve static mobile-web files
  const relPath = url.pathname === "/" ? "/index.html" : url.pathname;
  const fullPath = path.normalize(path.join(STATIC_DIR, relPath));
  if (!fullPath.startsWith(path.normalize(STATIC_DIR)) || !fs.existsSync(fullPath)) {
    res.writeHead(404, { "Content-Type": "text/plain" });
    res.end("Not Found");
    return;
  }

  const ext = path.extname(fullPath);
  res.writeHead(200, { "Content-Type": mime[ext] || "application/octet-stream" });
  fs.createReadStream(fullPath).pipe(res);
});

// Ultra-light WSS metric relay fallback (forwards ~80-byte numeric JSON packets only)
const wss = new WebSocketServer({ server, path: "/ws", maxPayload: 4096 });
wss.on("connection", (ws, req) => {
  const url = new URL(req.url || "/", "http://localhost");
  const room = (url.searchParams.get("room") || "").toUpperCase().replace(/[^A-Z0-9]/g, "");
  const role = url.searchParams.get("role") === "phone" ? "phone" : "pc";
  if (!room) { ws.close(); return; }

  if (!rooms.has(room)) rooms.set(room, { pc: new Set(), phone: new Set() });
  const bucket = rooms.get(room);
  bucket[role].add(ws);

  ws.on("message", data => {
    const text = data.toString("utf8");
    const target = role === "phone" ? bucket.pc : bucket.phone;
    for (const peer of target) {
      if (peer.readyState === 1) peer.send(text);
    }
  });

  ws.on("close", () => {
    bucket[role].delete(ws);
    if (bucket.pc.size === 0 && bucket.phone.size === 0) rooms.delete(room);
  });
});

server.listen(PORT, "0.0.0.0", () => {
  console.log(`AutoFan Relay listening on :${PORT} (static: ${STATIC_DIR})`);
});
