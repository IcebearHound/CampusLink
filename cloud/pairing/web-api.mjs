import { handleMesh } from "./mesh-api.mjs";

const ttl = 5 * 60_000;
const alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
const hex = n => Array.from(crypto.getRandomValues(new Uint8Array(n)), b => b.toString(16).padStart(2, "0")).join("");
const shortCode = () => Array.from(crypto.getRandomValues(new Uint8Array(8)), n => alphabet[n & 31]).join("");
const keyOk = s => typeof s === "string" && /^[0-9a-f]{32}$/.test(s);
const codeOk = s => typeof s === "string" && /^[0-9A-HJKMNP-TV-Z]{8}$/.test(s);
const nameOk = s => typeof s === "string" && s.trim() === s && s.length > 0 && s.length <= 48 && !/[\p{Cc}\p{Cf}]/u.test(s);
const sdpOk = s => typeof s === "string" && s.length <= 12000 && /^v=0\r?\n/.test(s) && s.includes("m=application ") && !/^m=(?!application )/m.test(s);
export const webOrigin = "https://icebearhound.github.io";
const browserRoutes = /^\/api\/web\/(?:create|join|status|decide|answer|candidates|cancel|mesh(?:create|join|status|decide|signal|leave))$/;
const candidateOk = c => c && typeof c.candidate === "string" && c.candidate.length <= 512 &&
  /^candidate:[ -~]+$/.test(c.candidate) &&
  (typeof c.sdpMid === "string" ? /^[\w-]{1,32}$/.test(c.sdpMid) : c.sdpMLineIndex === 0);
const maxCandidates = 64;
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

export async function handleWebRoom(lobby, path, data, now) {
  if (path.startsWith("/api/web/mesh")) return handleMesh(lobby,path.slice(9),data,now,
    {response,fail,hex,shortCode,codeOk,keyOk,nameOk,sdpOk});
  const sql = lobby.sql;
  const read = () => codeOk(data.code) ? lobby.get(data.code, "code") : null;
  const bad = () => fail(400, "请求格式无效。");
  const expired = () => fail(404, "配对码已过期、取消或不存在。");
  const conflict = () => fail(409, "此配对码已有配对请求，请创建新码。");
  const ticket = (r, key) => response({ code: r.code, key, expires: r.expires, revision: r.revision ?? 0 });
  if (path === "/api/web/create") {
    if (!nameOk(data.name) || (data.sdp !== undefined && !sdpOk(data.sdp))) return bad();
    lobby.cleanup(now);
    if (sql.exec("SELECT COUNT(*) AS n FROM rooms").one().n >= 1000) return fail(503, "配对服务繁忙。可手动交换邀请。");
    let code = shortCode();
    while (lobby.get(code, "code")) code = shortCode();
    const room = { id: hex(12), code, expires: now + ttl, phase: "waiting",
      host: { name: data.name, key: hex(16), sdp: data.sdp, trickle: data.trickle === true } };
    sql.exec("INSERT INTO rooms VALUES(?,?,?,?)", room.id, room.code, room.expires, JSON.stringify(room));
    return lobby.ensureCleanup(room.expires).then(() => ticket(room, room.host.key));
  }
  const room = read();
  if (!room || room.mesh) return expired();
  if (path === "/api/web/join") {
    if (!nameOk(data.name)) return bad();
    if (room.phase !== "waiting") return conflict();
    room.join = { name: data.name, key: hex(16), trickle: data.trickle === true };
    room.phase = "requested";
    lobby.save(room);
    return ticket(room, room.join.key);
  }
  if (!keyOk(data.key)) return expired();
  const host = data.key === room.host.key;
  if (!host && data.key !== room.join?.key) return expired();
  const trickle = room.host.trickle && room.join?.trickle;
  if (path === "/api/web/status") {
    const revisions = Number.isSafeInteger(data.after);
    if (!revisions || data.after !== (room.revision ?? 0)) return status(room, host, revisions);
    await lobby.waitForChange(room, host);
    const fresh = read();
    return fresh?.id === room.id ? status(fresh, host, true) : expired();
  }
  if (path === "/api/web/cancel") {
    lobby.remove(room);
    return response({ phase: "canceled" });
  }
  if (path === "/api/web/decide" && host && room.phase === "requested" && typeof data.allow === "boolean") {
    if (data.allow) {
      if (data.sdp !== undefined && !sdpOk(data.sdp)) return bad();
      room.host.sdp = data.sdp ?? room.host.sdp;
      if (!room.host.sdp) return bad();
    }
    room.phase = data.allow ? "approved" : "denied";
  } else if (path === "/api/web/answer" && !host && room.phase === "approved" && sdpOk(data.sdp)) {
    room.join.sdp = data.sdp;
    room.phase = "answered";
  } else if (path === "/api/web/candidates" && trickle &&
      (room.phase === "answered" || host && room.phase === "approved")) {
    const batch = data.candidates;
    if (!Array.isArray(batch) || !batch.length || batch.length > 12 || !batch.every(candidateOk)) return bad();
    const side = host ? room.host : room.join;
    if ((side.candidates?.length ?? 0) + batch.length > maxCandidates) return bad();
    (side.candidates ??= []).push(...batch.map(({candidate,sdpMid}) =>
      typeof sdpMid === "string" ? {candidate,sdpMid} : {candidate,sdpMLineIndex:0}));
  } else return conflict();
  lobby.save(room);
  return response({ phase: room.phase });
}

function status(room, host, revisions) {
  const peer = host ? room.join : room.host;
  const result = { phase: room.phase, name: peer?.name };
  if (revisions) {
    result.revision = room.revision ?? 0;
    if (room.host.trickle && room.join?.trickle) result.trickle = true;
  }
  if ((room.phase === "approved" && !host) || room.phase === "answered") {
    result.sdp = peer.sdp;
    if (result.trickle && peer.candidates) result.candidates = peer.candidates;
  }
  return response(result);
}
