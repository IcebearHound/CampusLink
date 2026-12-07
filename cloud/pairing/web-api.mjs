const ttl = 5 * 60_000;
const alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
const hex = n => Array.from(crypto.getRandomValues(new Uint8Array(n)), b => b.toString(16).padStart(2, "0")).join("");
const shortCode = () => Array.from(crypto.getRandomValues(new Uint8Array(8)), n => alphabet[n & 31]).join("");
const keyOk = s => typeof s === "string" && /^[0-9a-f]{32}$/.test(s);
const codeOk = s => typeof s === "string" && /^[0-9A-HJKMNP-TV-Z]{8}$/.test(s);
const nameOk = s => typeof s === "string" && s.trim() === s && s.length > 0 && s.length <= 48 && !/[\p{Cc}\p{Cf}]/u.test(s);
const sdpOk = s => typeof s === "string" && s.length <= 12000 && /^v=0\r?\n/.test(s) && s.includes("m=application ") && !/^m=(?!application )/m.test(s);
export const webOrigin = "https://icebearhound.github.io";
const browserRoutes = /^\/api\/web\/(?:create|join|status|decide|answer|cancel)$/;
const response = (body, status = 200) => Response.json(body, { status, headers: {
  "Cache-Control": "no-store", "Referrer-Policy": "no-referrer", "X-Content-Type-Options": "nosniff"
}});
const fail = (status, error) => response({ error }, status);

export async function webApi(req, env, readJson) {
  const path = new URL(req.url).pathname;
  const origin = req.headers.get("Origin");
  if (origin && origin !== webOrigin && origin !== new URL(req.url).origin)
    return fail(403, "此来源不能使用官方配对服务。");
  if (!browserRoutes.test(path)) return fail(404, "未知接口。");
  const cors = { "Vary": "Origin" };
  if (origin) Object.assign(cors, {
    "Access-Control-Allow-Origin": origin, "Access-Control-Allow-Methods": "POST, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type", "Access-Control-Max-Age": "600"
  });
  if (req.method === "OPTIONS") return new Response(null, { status: 204, headers: cors });
  let result;
  if (req.method !== "POST") result = fail(405, "仅支持 POST。");
  else {
    const body = await readJson(req, 20000);
    result = body && typeof body === "object" && !Array.isArray(body)
      ? await env.LOBBY.getByName("campuslink-web-v1").fetch("https://lobby" + path, {
        method: "POST", headers: { "X-Rate-Key": req.headers.get("CF-Connecting-IP") ?? "local" }, body: JSON.stringify(body)
      })
      : fail(400, "请求格式无效。");
  }
  return new Response(result.body, { status: result.status, headers: { ...Object.fromEntries(result.headers), ...cors } });
}

export function handleWebRoom(lobby, path, data, now) {
  const sql = lobby.sql;
  const read = () => codeOk(data.code) ? lobby.get(data.code, "code") : null;
  const bad = () => fail(400, "请求格式无效。");
  const expired = () => fail(404, "配对码已过期、取消或不存在。");
  const conflict = () => fail(409, "此配对码已有配对请求，请创建新码。");
  const ticket = (r, key) => response({ code: r.code, key, expires: r.expires });
  if (path === "/api/web/create") {
    if (!nameOk(data.name) || !sdpOk(data.sdp)) return bad();
    lobby.cleanup(now);
    if (sql.exec("SELECT COUNT(*) AS n FROM rooms").one().n >= 1000) return fail(503, "配对服务繁忙。可手动交换邀请。");
    let code = shortCode();
    while (lobby.get(code, "code")) code = shortCode();
    const room = { id: hex(12), code, expires: now + ttl, phase: "waiting", host: { name: data.name, key: hex(16), sdp: data.sdp } };
    sql.exec("INSERT INTO rooms VALUES(?,?,?,?)", room.id, room.code, room.expires, JSON.stringify(room));
    return lobby.ensureCleanup(room.expires).then(() => ticket(room, room.host.key));
  }
  const room = read();
  if (!room) return expired();
  if (path === "/api/web/join") {
    if (!nameOk(data.name)) return bad();
    if (room.phase !== "waiting") return conflict();
    room.join = { name: data.name, key: hex(16) };
    room.phase = "requested";
    lobby.save(room);
    return ticket(room, room.join.key);
  }
  if (!keyOk(data.key)) return expired();
  const host = data.key === room.host.key;
  if (!host && data.key !== room.join?.key) return expired();
  const peer = host ? room.join : room.host;
  if (path === "/api/web/status") {
    const result = { phase: room.phase, name: peer?.name };
    if (room.phase === "approved" && !host) result.sdp = room.host.sdp;
    if (room.phase === "answered") result.sdp = peer.sdp;
    return response(result);
  }
  if (path === "/api/web/cancel") {
    sql.exec("DELETE FROM rooms WHERE id=?", room.id);
    return response({ phase: "canceled" });
  }
  if (path === "/api/web/decide" && host && room.phase === "requested" && typeof data.allow === "boolean") {
    room.phase = data.allow ? "approved" : "denied";
  } else if (path === "/api/web/answer" && !host && room.phase === "approved" && sdpOk(data.sdp)) {
    room.join.sdp = data.sdp;
    room.phase = "answered";
  } else return conflict();
  lobby.save(room);
  return response({ phase: room.phase });
}
