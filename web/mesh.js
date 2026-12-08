import { addressFamily, maxMemory } from "./protocol.js";
import { Transfers } from "./transfers.js";

const origin = ["localhost","127.0.0.1"].includes(location.hostname) ? location.origin :
  "https://campuslink-pairing.campuslink-pairing.workers.dev";

async function call(action, body, signal, keepalive = false) {
  const timeout = new AbortController();
  const stop = () => timeout.abort();
  signal?.addEventListener("abort",stop,{once:true});
  if (signal?.aborted) stop();
  const timer = setTimeout(stop,12000);
  try {
    const response = await fetch(origin+"/api/web/mesh"+action,{
      method:"POST",headers:{"Content-Type":"text/plain;charset=UTF-8"},body:JSON.stringify(body),
      signal:timeout.signal,keepalive,credentials:"omit",referrerPolicy:"no-referrer"
    });
    const result = await response.json().catch(() => null);
    if (!response.ok) throw Object.assign(new Error(result?.error || "房间服务暂不可用。"),{status:response.status});
    if (!result) throw new Error("房间服务暂不可用。");
    return result;
  } catch (e) {
    if (e.status || signal?.aborted) throw e;
    throw new Error("无法访问房间信令服务。请检查网络后重试。");
  } finally { clearTimeout(timer); signal?.removeEventListener("abort",stop); }
}

async function description(pc, type, signal) {
  await pc.setLocalDescription(await (type === "offer" ? pc.createOffer() : pc.createAnswer()));
  if (pc.iceGatheringState !== "complete" && !signal.aborted) await new Promise(resolve => {
    const done = () => {
      clearTimeout(timer);
      pc.removeEventListener("icegatheringstatechange",change);
      signal.removeEventListener("abort",done);
      resolve();
    };
    const change = () => { if (pc.iceGatheringState === "complete") done(); };
    const timer = setTimeout(done,5500);
    pc.addEventListener("icegatheringstatechange",change);
    signal.addEventListener("abort",done,{once:true});
  });
  const sdp = pc.localDescription?.sdp;
  if (!/^a=candidate:/m.test(sdp ?? "")) throw new Error("未找到可用的直连地址。");
  return sdp;
}

async function pathFor(pc) {
  try {
    const pair = pc.sctp?.transport?.iceTransport?.getSelectedCandidatePair?.();
    const family = addressFamily(pair?.local?.address,pair?.remote?.address);
    if (family) return family;
    const stats = await pc.getStats();
    const selected = stats.get([...stats.values()].find(s=>s.type==="transport" && s.selectedCandidatePairId)?.selectedCandidatePairId);
    const local = stats.get(selected?.localCandidateId), remote = stats.get(selected?.remoteCandidateId);
    return addressFamily(local?.address ?? local?.ip,remote?.address ?? remote?.ip);
  } catch { return ""; }
}

export class Mesh {
  constructor(changed, updateTransfers, commitFile, store) {
    this.changed = changed;
    this.updateTransfers = updateTransfers;
    this.commitFile = commitFile;
    this.store = store;
    this.history = new Set();
    this.memoryUsed = 0;
    this.storageQueue = Promise.resolve();
  }
  receiveStorage(id,size,budget) {
    // Mobile browsers can fall back to RAM, so the limit is shared by all
    // room links rather than multiplied by the number of recipients.
    const next = this.storageQueue.then(async ()=>{
      const store = await this.store(id,size,Math.min(budget,maxMemory-this.memoryUsed));
      if (!store.memory) return store;
      this.memoryUsed += size;
      let counted = true;
      return {...store,clear:async ()=>{
        await store.clear();
        if (counted) { counted = false; this.memoryUsed -= size; }
      }};
    });
    this.storageQueue = next.catch(()=>{});
    return next;
  }
  async start(name, code) {
    if (this.room) return;
    if (!window.RTCPeerConnection) throw new Error("请使用支持 WebRTC 的新版浏览器。");
    const room = this.room = { controller:new AbortController(), peers:new Map(), state:"opening", pending:[], message:"" };
    this.changed();
    try {
      room.ticket = await call(code ? "join" : "create",code ? {name,code} : {name},room.controller.signal);
      if (this.room !== room) { this.release(room); return; }
      await this.poll(room);
    } catch (e) {
      if (this.room === room) this.stop(e.message);
    }
  }
  request(room, action, data = {}) {
    const {code,id,key} = room.ticket;
    return call(action,{code,id,key,...data},room.controller.signal);
  }
  async poll(room) {
    let revision = -1;
    while (this.room === room) {
      let snapshot;
      try { snapshot = await this.request(room,"status",{after:revision}); }
      catch (e) {
        if (room.controller.signal.aborted) return;
        if (e.status === 404) {
          if (room.state !== "active") { this.stop("房主拒绝了请求，或邀请已失效。"); return; }
          room.pending = [];
          room.inviting = false;
          room.message = "邀请服务已结束，已建立的直连仍可传输。";
          this.changed();
          return;
        }
        room.message = "暂时无法更新房间，仍可使用已建立的直连。";
        this.changed();
        await new Promise(resolve=>setTimeout(resolve,2000));
        continue;
      }
      if (this.room !== room) return;
      revision = snapshot.revision;
      Object.assign(room,{state:snapshot.state,inviting:snapshot.inviting,pending:snapshot.pending,message:""});
      const ids = new Set(snapshot.peers.map(p=>p.id));
      for (const [id,p] of room.peers) if (!ids.has(id)) { room.peers.delete(id); this.finish(p,"已离开"); }
      for (const member of snapshot.peers) {
        let p = room.peers.get(member.id);
        if (!p) {
          p = {id:member.id,name:member.name,state:"正在直连",dial:room.ticket.id<member.id,controller:new AbortController()};
          p.engine = new Transfers(this.updateTransfers,() => {
            if (!p.ended) {
              p.state = "已直连";
              clearTimeout(p.timer);
              this.changed();
              void pathFor(p.pc).then(family=>{ if (!p.ended && family) { p.state = family+" 直连"; this.changed(); } });
            }
          },(id,size,budget)=>this.receiveStorage(p.engine.session+"-"+id,size,budget),null,this.commitFile,false);
          p.engine.recipient = p.name;
          room.peers.set(p.id,p);
          this.history.add(p.engine);
        }
        if (!p.started && (p.dial || member.offer)) {
          p.started = true;
          void this.connect(room,p,member.offer).catch(e => this.finish(p,e.status === 404 ? "已离开" : "无法直连"));
        } else if (p.dial && p.pc && member.answer && !p.remoteSet && !p.ended) {
          p.remoteSet = true;
          void p.pc.setRemoteDescription({type:"answer",sdp:member.answer}).catch(()=>this.finish(p,"无法直连"));
        }
      }
      this.changed();
    }
  }
  async connect(room,p,offer) {
    const pc = p.pc = new RTCPeerConnection({iceServers:[{urls:["stun:stun.cloudflare.com:3478","stun:stun.l.google.com:19302"]}]});
    p.timer = setTimeout(()=>this.finish(p,"无法直连"),38000);
    pc.onconnectionstatechange = () => { if (["failed","closed"].includes(pc.connectionState)) this.finish(p,"连接已断开"); };
    const attach = channel => {
      if (p.ended || channel.label !== "campuslink.v1" || p.channel) { channel.close(); return; }
      p.channel = channel;
      channel.binaryType = "arraybuffer";
      channel.addEventListener("close",()=>this.finish(p,"连接已断开"));
      p.engine.attach(channel);
    };
    if (p.dial) attach(pc.createDataChannel("campuslink.v1"));
    else {
      pc.ondatachannel = e=>attach(e.channel);
      await pc.setRemoteDescription({type:"offer",sdp:offer});
    }
    const type = p.dial ? "offer" : "answer";
    const sdp = await description(pc,type,p.controller.signal);
    if (!p.ended) await this.request(room,"signal",{peer:p.id,type,sdp});
  }
  finish(p,message) {
    if (p.ended) return;
    p.state = message;
    p.ended = true;
    clearTimeout(p.timer);
    p.controller.abort();
    p.channel?.close();
    p.pc?.close();
    if (!p.engine.rows.size) this.history.delete(p.engine);
    this.changed();
    this.updateTransfers();
  }
  async decide(peer,allow) {
    const room = this.room;
    if (room?.ticket) await this.request(room,"decide",{peer,allow});
  }
  release(room) {
    if (!room.ticket) return;
    const {code,id,key} = room.ticket;
    void call("leave",{code,id,key},undefined,true).catch(()=>{});
  }
  stop(message = "") {
    const room = this.room;
    if (!room) return;
    this.room = null;
    room.controller.abort();
    for (const p of room.peers.values()) this.finish(p,"已离开");
    this.release(room);
    this.changed(message);
  }
}
