import { DurableObject } from "cloudflare:workers";
import { webApi, handleWebRoom, webOrigin } from "./web-api.mjs";
import { knownApi, KnownMailbox } from "./known-api.mjs";


const json = (body, status = 200) => Response.json(body, { status, headers: {
  "Cache-Control": "no-store", "Referrer-Policy": "no-referrer", "X-Content-Type-Options": "nosniff"
} });
const error = (status, message) => json({ error: message }, status);

async function limitedJson(req, maxBytes) {
  const mime = (req.headers.get("Content-Type") ?? "").split(";", 1)[0].trim().toLowerCase();
  if (!req.body || (mime !== "application/json" && mime !== "text/plain")) return null;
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
    if (path.startsWith("/api/known/")) return knownApi(req, env, limitedJson);
    if (path.startsWith("/api/web/")) return webApi(req, env, limitedJson);
    if (path === "/api/health" && req.method === "GET") {
      const health = json({ product: "CampusLink", protocol: 1 });
      const origin = req.headers.get("Origin");
      health.headers.set("Vary","Origin");
      if (origin === webOrigin) health.headers.set("Access-Control-Allow-Origin",origin);
      return health;
    }
    return error(404, "未知接口。");
  }
};

export class Lobby extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    this.sql = ctx.storage.sql;
    this.mailbox=new KnownMailbox(ctx);
    this.rates = new Map();
    this.waiters = new Map();
  }

  ensureRooms() {
    if (this.roomsReady) return;
    this.sql.exec("CREATE TABLE IF NOT EXISTS rooms(id TEXT PRIMARY KEY, code TEXT UNIQUE, expires INTEGER NOT NULL, data TEXT NOT NULL)");
    this.sql.exec("CREATE INDEX IF NOT EXISTS by_expiry ON rooms(expires)");
    this.sql.exec("CREATE UNIQUE INDEX IF NOT EXISTS by_mesh_invite ON rooms(json_extract(data,'$.inviteCode'))");
    this.roomsReady=true;
  }

  cleanup(now) { this.sql.exec("DELETE FROM rooms WHERE expires <= ?", now); }
  async alarm() {
    this.ensureRooms();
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
  getByInvite(code, now) {
    const row = this.sql.exec("SELECT data FROM rooms WHERE json_extract(data,'$.inviteCode')=? AND expires>?",code,now).toArray()[0];
    return row ? JSON.parse(row.data) : null;
  }
  allocateCode(generate) {
    let code;
    do { code = generate(); }
    while (this.sql.exec("SELECT 1 FROM rooms WHERE code=? OR json_extract(data,'$.inviteCode')=? LIMIT 1",code,code).toArray().length);
    return code;
  }
  save(room) {
    room.revision = (room.revision ?? 0) + 1;
    this.sql.exec("UPDATE rooms SET data=? WHERE id=?", JSON.stringify(room), room.id);
    this.wake(room.id);
  }
  remove(room) {
    this.sql.exec("DELETE FROM rooms WHERE id=?", room.id);
    this.wake(room.id);
  }
  wake(id) {
    for (const resume of this.waiters.get(id)?.values() ?? []) resume();
  }
  waitForChange(room, host) {
    return this.waitForSlot(room,host ? "host" : "join");
  }
  waitForSlot(room,slot) {
    this.waiters.get(room.id)?.get(slot)?.();
    if (!this.waiters.has(room.id)) this.waiters.set(room.id,new Map());
    const slots = this.waiters.get(room.id);
    return new Promise(resolve => {
      const done = () => {
        clearTimeout(timer);
        slots.delete(slot);
        if (!slots.size) this.waiters.delete(room.id);
        resolve();
      };
      const timer = setTimeout(done, Math.max(0, Math.min(7000, room.expires - Date.now())));
      slots.set(slot,done);
    });
  }
  async ensureCleanup(expires) {
    const alarm = await this.ctx.storage.getAlarm();
    if (alarm === null || alarm > expires) await this.ctx.storage.setAlarm(expires);
  }
  rate(path, ip, now) {
    const bucket = Math.floor(now / 60_000);
    if (this.bucket !== bucket) { this.bucket = bucket; this.rates.clear(); }
    const polling = ["/api/web/status","/api/web/candidates","/api/web/meshstatus","/api/web/meshsignal"].includes(path);
    const key = (polling ? "status:" : "change:") + ip;
    if (this.rates.size >= 3000 && !this.rates.has(key)) return false;
    const next = (this.rates.get(key) ?? 0) + 1;
    this.rates.set(key, next);
    return next <= (polling ? 480 : 45);
  }

  async fetch(req) {
    const path = new URL(req.url).pathname;
    if (path==="/api/internal/known-socket" || path==="/api/internal/known-deliver") return this.mailbox.fetch(req);
    const data = await req.json();
    const now = Date.now();
    if (!this.rate(path, req.headers.get("X-Rate-Key") ?? "local", now)) return error(429, "请求过多，请稍后重试。");
    if (path==="/api/internal/known-rate") return json({allowed:true});
    this.ensureRooms();
    return handleWebRoom(this, path, data, now);
  }

  webSocketMessage(ws) { ws.close(1003,"Receive only"); }
}
