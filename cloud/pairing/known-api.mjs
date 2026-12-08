const hexKey = s => typeof s === "string" && /^[0-9a-f]{64}$/.test(s);
const b64 = s => typeof s === "string" && s.length > 36 && s.length <= 27000 && /^[A-Za-z0-9+/]+={0,2}$/.test(s);
const json = (body,status=200) => Response.json(body,{status,headers:{"Cache-Control":"no-store"}});

async function mailbox(secret) {
  const bytes=Uint8Array.from(secret.match(/../g),part=>parseInt(part,16));
  return Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256",bytes)),b=>b.toString(16).padStart(2,"0")).join("");
}

export async function knownApi(req,env,readJson) {
  const path=new URL(req.url).pathname;
  if (path==="/api/known/protocol" && req.method==="GET") return json({protocol:1});
  if (path!=="/api/known/socket" && path!=="/api/known/send") return json({error:"未知接口。"},404);
  const secret=req.headers.get("Authorization")?.match(/^Bearer ([0-9a-f]{64})$/)?.[1];
  if (!secret) return json({error:"缺少设备凭据。"},401);
  const rate=await env.LOBBY.getByName("campuslink-known-rates-v1").fetch("https://lobby/api/internal/known-rate",{
    method:"POST",headers:{"X-Rate-Key":req.headers.get("CF-Connecting-IP") ?? "local"},body:"{}"
  });
  if (!rate.ok) return rate;
  const from=await mailbox(secret);
  if (path.endsWith("/socket")) {
    if (req.method!=="GET" || req.headers.get("Upgrade")?.toLowerCase()!=="websocket")
      return json({error:"需要 WebSocket 连接。"},426);
    return env.LOBBY.getByName("known:"+from).fetch("https://mailbox/api/internal/known-socket",{headers:{"Upgrade":"websocket"}});
  }
  if (req.method!=="POST") return json({error:"仅支持 POST。"},405);
  const data=await readJson(req,28000);
  if (!hexKey(data?.to) || data.to===from || !b64(data?.sealed)) return json({error:"无效的设备信令。"},400);
  return env.LOBBY.getByName("known:"+data.to).fetch("https://mailbox/api/internal/known-deliver",{
    method:"POST",body:JSON.stringify({from,sealed:data.sealed})
  });
}

export class KnownMailbox {
  #minute=0;
  #deliveries=0;
  constructor(ctx) { this.ctx=ctx; }
  async fetch(req) {
    if (new URL(req.url).pathname==="/api/internal/known-socket") {
      for (const old of this.ctx.getWebSockets())
        if (old.readyState===1) old.close(1000,"Replaced");
      const pair=new WebSocketPair();
      this.ctx.acceptWebSocket(pair[1]);
      return new Response(null,{status:101,webSocket:pair[0]});
    }
    const minute=Math.floor(Date.now()/60000);
    if (minute!==this.#minute) { this.#minute=minute; this.#deliveries=0; }
    if (++this.#deliveries>60) return json({error:"对方收到的连接请求过多。"},429);
    const body=await req.text();
    for (const subscriber of this.ctx.getWebSockets()) {
      if (subscriber.readyState!==1) continue;
      try { subscriber.send(body); return json({delivered:true}); }
      catch { /* A closing socket is no longer reachable. */ }
    }
    return json({error:"对方未在线。请确认对方的 CampusLink 正在运行。"},404);
  }

}
