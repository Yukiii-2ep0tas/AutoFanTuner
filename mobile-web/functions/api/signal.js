// EdgeOne Pages / Cloudflare Pages compatible minimal WebRTC signaling mailbox
// Stores ephemeral 1.5KB SDP Offer/Answer per room for 5 minutes (no audio ever touches this function!)

const memoryRooms = new Map();

function corsHeaders() {
  return {
    "Access-Control-Allow-Origin": "*",
    "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type",
    "Content-Type": "application/json; charset=utf-8"
  };
}

export async function onRequest(context) {
  const { request, env } = context;
  if (request.method === "OPTIONS") {
    return new Response(null, { status: 204, headers: corsHeaders() });
  }

  const url = new URL(request.url);
  const room = (url.searchParams.get("room") || "").toUpperCase().replace(/[^A-Z0-9]/g, "");
  const role = url.searchParams.get("role") === "phone" ? "phone" : "pc";
  if (!room || room.length > 16) {
    return new Response(JSON.stringify({ error: "invalid room" }), { status: 400, headers: corsHeaders() });
  }

  const key = `autofan:${room}:${role}`;
  const kv = env && env.SIGNAL_KV;

  if (request.method === "POST") {
    const body = await request.text();
    if (body.length > 24000) {
      return new Response(JSON.stringify({ error: "payload too large" }), { status: 413, headers: corsHeaders() });
    }
    if (kv) {
      await kv.put(key, body, { expirationTtl: 300 });
    } else {
      memoryRooms.set(key, { body, expiresAt: Date.now() + 300_000 });
    }
    return new Response(JSON.stringify({ ok: true }), { status: 200, headers: corsHeaders() });
  }

  if (request.method === "GET") {
    let val = null;
    if (kv) {
      val = await kv.get(key);
    } else {
      const rec = memoryRooms.get(key);
      if (rec && rec.expiresAt > Date.now()) val = rec.body;
    }
    if (!val) {
      return new Response(JSON.stringify({ pending: true }), { status: 404, headers: corsHeaders() });
    }
    return new Response(val, { status: 200, headers: corsHeaders() });
  }

  return new Response(JSON.stringify({ error: "method not allowed" }), { status: 405, headers: corsHeaders() });
}
