import { DurableObject } from "cloudflare:workers";
import { webApi, handleWebRoom } from "./web-api.mjs";

const ttl = 120_000;
const codeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
const hex = n => Array.from(crypto.getRandomValues(new Uint8Array(n)), b => b.toString(16).padStart(2, "0")).join("");
const makeCode = () => Array.from(crypto.getRandomValues(new Uint8Array(8)), n => codeAlphabet[n & 31]).join("");
const isHex = (s, len) => typeof s === "string" && s.length === len && /^[0-9a-f]+$/i.test(s);
const json = (body, status = 200) => Response.json(body, { status, headers: {
  "Cache-Control": "no-store", "Referrer-Policy": "no-referrer", "X-Content-Type-Options": "nosniff"
} });
const error = (status, message) => json({ error: message }, status);
const bad = () => error(400, "请求格式无效。");
const expired = () => error(404, "配对已过期、取消或不存在。");
const role = r => r === "host" || r === "join";
const publicPeer = r => ({ name: r.name, pin: r.pin });

function readIdentity(value) {
  if (!value || !role(value.role) || typeof value.name !== "string" || value.name.length < 1 ||
      value.name.length > 64 || /[\p{Cc}\p{Cf}]/u.test(value.name) || !isHex(value.pin, 64)) return null;
  const result = { role: value.role, name: value.name, pin: value.pin.toUpperCase() };
  if (value.role === "host") {
    if (typeof value.address !== "string" || !/^[\da-f:]{2,39}$/i.test(value.address) ||
        !Number.isInteger(value.port) || value.port < 1 || value.port > 65535) return null;
    let address;
    try { address = new URL("http://[" + value.address + "]/").hostname.slice(1, -1); }
    catch { return null; }
    // Bind addresses are chosen on the host. Loopback, link-local scope, mapped
    // IPv4 and multicast endpoints are not usable by remote peers.
    if (!/^(?:[23][0-9a-f]{3}|f[cd][0-9a-f]{2}):/i.test(address)) return null;
    result.address = address;
    result.port = value.port;
  }
  return result;
}

async function limitedJson(req, maxBytes = 4096) {
  if (!req.body || !/^application\/json(?:\s*;|$)/i.test(req.headers.get("Content-Type") ?? "")) return null;
  const reader = req.body.getReader();
  const codec = new TextDecoder("utf-8", { fatal: true });
  let text = "", bytes = 0;
  try {
    while (true) {
      const r = await reader.read();
      if (r.done) break;
      bytes += r.value.length;
      if (bytes > maxBytes) { await reader.cancel(); return null; }
      text += codec.decode(r.value, { stream: true });
    }
    return JSON.parse(text + codec.decode());
  } catch { return null; }
  finally { reader.releaseLock(); }
}

export default {
  async fetch(req, env) {
    const path = new URL(req.url).pathname;
    if (path.startsWith("/api/web/")) return webApi(req, env, limitedJson);
    if (path === "/api/health" && req.method === "GET") return json({ product: "CampusLink", protocol: 1 });
    if (!/^\/api\/(?:create|join|status|approve|cancel|qr-preview|qr-match)$/.test(path)) return error(404, "未知接口。");
    if (req.method !== "POST") return error(405, "仅支持 POST。");
    const body = await limitedJson(req);
    if (!body || typeof body !== "object" || Array.isArray(body)) return bad();
    const ip = req.headers.get("CF-Connecting-IP") ?? "local";
    return env.LOBBY.getByName("campuslink-v1").fetch("https://lobby" + path, {
      method: "POST", headers: { "X-Rate-Key": ip, "Content-Type": "application/json" }, body: JSON.stringify(body)
    });
  }
};

export class Lobby extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this.sql = ctx.storage.sql;
    this.sql.exec("CREATE TABLE IF NOT EXISTS rooms(id TEXT PRIMARY KEY, code TEXT UNIQUE, expires INTEGER NOT NULL, data TEXT NOT NULL)");
    this.sql.exec("CREATE INDEX IF NOT EXISTS by_expiry ON rooms(expires)");
    this.rates = new Map();
  }

  cleanup(now) { this.sql.exec("DELETE FROM rooms WHERE expires <= ?", now); }
  async alarm() {
    this.cleanup(Date.now());
    const row = this.sql.exec("SELECT MIN(expires) AS soonest FROM rooms").one();
    if (row.soonest !== null) await this.ctx.storage.setAlarm(row.soonest);
  }
  get(value, column = "id") {
    const row = this.sql.exec(column === "code"
      ? "SELECT data FROM rooms WHERE code=? AND expires>?"
      : "SELECT data FROM rooms WHERE id=? AND expires>?", value, Date.now()).toArray()[0];
    return row ? JSON.parse(row.data) : null;
  }
  save(r) { this.sql.exec("UPDATE rooms SET data=? WHERE id=?", JSON.stringify(r), r.id); }
  async ensureCleanup(expires) {
    const alarm = await this.ctx.storage.getAlarm();
    if (alarm === null || alarm > expires) await this.ctx.storage.setAlarm(expires);
  }
  create(identity, useCode, now) {
    this.cleanup(now);
    if (this.sql.exec("SELECT COUNT(*) AS n FROM rooms").one().n >= 3000) return null;
    let code = useCode ? makeCode() : null;
    while (code !== null && this.get(code, "code")) code = makeCode();
    const r = { ...identity, id: hex(12), key: hex(16), qr: hex(16),
      code, expires: now + ttl, phase: "waiting", peer: null };
    this.sql.exec("INSERT INTO rooms VALUES(?,?,?,?)", r.id, code, r.expires, JSON.stringify(r));
    return r;
  }
  owner(body) {
    if (!isHex(body.id, 24) || !isHex(body.key, 32)) return null;
    const room = this.get(body.id);
    return room?.key === body.key ? room : null;
  }
  qr(value) {
    if (typeof value !== "string" || !/^[0-9a-f]{24}\.[0-9a-f]{32}$/.test(value)) return null;
    const [id, qr] = value.split(".");
    const room = this.get(id);
    return room?.qr === qr && room.phase === "waiting" ? room : null;
  }
  claim(host, join) {
    if (host.phase !== "waiting" || join.phase !== "waiting" || host.pin === join.pin) return false;
    host.peer = join.id;
    join.peer = host.id;
    host.phase = join.phase = "requested";
    this.ctx.storage.transactionSync(() => { this.save(host); this.save(join); });
    return true;
  }
  ticket(r) { return { id: r.id, key: r.key, qr: r.id + "." + r.qr, code: r.code, expires: r.expires }; }
  rate(path, ip, now) {
    const bucket = Math.floor(now / 60_000);
    if (this.bucket !== bucket) { this.bucket = bucket; this.rates.clear(); }
    const polling = path === "/api/status" || path === "/api/web/status";
    const key = (polling ? "status:" : "change:") + ip;
    if (this.rates.size >= 3000 && !this.rates.has(key)) return false;
    const next = (this.rates.get(key) ?? 0) + 1;
    this.rates.set(key, next);
    return next <= (polling ? 480 : 45);
  }

  async fetch(req) {
    const path = new URL(req.url).pathname;
    const data = await req.json();
    const now = Date.now();
    if (!this.rate(path, req.headers.get("X-Rate-Key") ?? "local", now)) return error(429, "请求过多，请稍后重试。");
    if (path.startsWith("/api/web/")) return handleWebRoom(this, path, data, now);
    if (path === "/api/create") {
      const identity = readIdentity(data);
      if (!identity) return bad();
      const room = this.create(identity, identity.role === "host", now);
      if (!room) return error(503, "配对服务繁忙。可使用离线链接。");
      await this.ensureCleanup(room.expires);
      return json(this.ticket(room));
    }
    if (path === "/api/join") {
      const join = readIdentity(data);
      if (join?.role !== "join" || typeof data.code !== "string" || !/^[0-9A-HJKMNP-TV-Z]{8}$/.test(data.code)) return bad();
      const host = this.get(data.code, "code");
      if (!host || host.phase !== "waiting") return expired();
      if (host.pin === join.pin) return error(409, "不能与本机配对。");
      const room = this.create(join, false, now);
      if (!room) return error(503, "配对服务繁忙。");
      if (!this.claim(host, room)) return error(409, "该邀请已被使用。");
      await this.ensureCleanup(room.expires);
      return json(this.ticket(room));
    }
    if (path === "/api/qr-preview" || path === "/api/qr-match") {
      const a = this.qr(data.first), b = this.qr(data.second);
      if (!a || !b) return expired();
      if (a.id === b.id || a.role === b.role || a.pin === b.pin) return error(409, "请扫描不同电脑，分别选择监听端和加入端。");
      const [host, join] = a.role === "host" ? [a, b] : [b, a];
      if (path === "/api/qr-match" && !this.claim(host, join)) return error(409, "二维码已被使用。");
      return json({ host: host.name, join: join.name });
    }
    const room = this.owner(data);
    if (!room) return expired();
    const peer = room.peer ? this.get(room.peer) : null;
    if (path === "/api/status") {
      if (!peer && room.peer && room.phase !== "approved") return json({ phase: "denied" });
      const result = { phase: room.phase };
      if (room.role === "host" && room.phase === "requested" && peer) result.peer = publicPeer(peer);
      if (room.role === "join" && room.phase === "approved" && peer) result.peer = {
        ...publicPeer(peer), address: peer.address, port: peer.port
      };
      if (room.role === "join" && room.phase === "approved" && !peer) return json({ phase: "denied" });
      return json(result);
    }
    if (path === "/api/approve") {
      if (room.role !== "host" || room.phase !== "requested" || !peer || peer.phase !== "requested" ||
          data.pin !== peer.pin || typeof data.allow !== "boolean") return error(409, "配对请求已变更。");
      room.phase = peer.phase = data.allow ? "approved" : "denied";
      this.ctx.storage.transactionSync(() => { this.save(room); this.save(peer); });
      return json({ phase: room.phase });
    }
    if (path === "/api/cancel") {
      this.ctx.storage.transactionSync(() => {
        if (peer && room.phase !== "approved") { peer.phase = "denied"; this.save(peer); }
        this.sql.exec("DELETE FROM rooms WHERE id=?", room.id);
      });
      return json({ phase: "canceled" });
    }
    return bad();
  }
}
