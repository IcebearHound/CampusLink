import { addressFamily, cleanName, codePattern, description, inviteUrl, parseInvite } from "./protocol.js";

const production = "https://campuslink-pairing.campuslink-pairing.workers.dev";
const origin = location.hostname === "localhost" || location.hostname === "127.0.0.1" ? location.origin : production;
const cloudNetworkHint = "在线配对需要访问 Cloudflare。请使用中国大陆以外的网络，或在中国大陆开启代理。仅配对阶段可能需要代理，设备直连和文件传输无需代理。没有代理时推荐离线配对。";
const cloudFailure = reason => reason + "请开启代理或切换到中国大陆以外的网络后重试。也可改用「离线配对」。";
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const pageUrl = () => new URL("./", location.href);

async function api(action, body, signal) {
  let response;
  try {
    response = await fetch(origin + "/api/web/" + action, {
      // JSON in a CORS-safelisted POST avoids an OPTIONS round trip on each route.
      method:"POST", headers:{"Content-Type":"text/plain;charset=UTF-8"}, body:JSON.stringify(body), signal,
      credentials:"omit", referrerPolicy:"no-referrer"
    });
  } catch { throw new Error(cloudFailure("无法访问 Cloudflare 配对服务。")); }
  const result = await response.json().catch(() => null);
  if (!response.ok || !result) throw new Error(result?.error || cloudFailure("Cloudflare 配对服务不可用。"));
  return result;
}

async function startDescription(pc, type) {
  await pc.setLocalDescription(await (type === "offer" ? pc.createOffer() : pc.createAnswer()));
}

const hasCandidate = sdp => /^a=candidate:/m.test(sdp ?? "");
async function gatheredDescription(pc, type, signal) {
  if (!signal.aborted && pc.iceGatheringState !== "complete") await new Promise(resolve => {
    const done = () => {
      clearTimeout(soft); clearTimeout(hard);
      pc.removeEventListener("icegatheringstatechange", change);
      signal.removeEventListener("abort", done);
      resolve();
    };
    const change = () => { if (pc.iceGatheringState === "complete") done(); };
    const soft = setTimeout(() => { if (hasCandidate(pc.localDescription?.sdp)) done(); }, 4000);
    const hard = setTimeout(done, 10000);
    pc.addEventListener("icegatheringstatechange", change);
    signal.addEventListener("abort", done, {once:true});
  });
  if (signal.aborted) throw new Error("配对已取消。");
  if (!hasCandidate(pc.localDescription?.sdp)) throw new Error("没有找到可用于直连的网络地址。请保持页面在前台，切换到同一个 Wi-Fi 后重试。");
  return description(type, pc.localDescription?.sdp);
}

export class Pairing {
  constructor(views, onChannel) { this.ui = views; this.onChannel = onChannel; }
  begin(mode, name, cloud = false) {
    if (this.active) throw new Error("请先结束当前连接。");
    if (!window.RTCPeerConnection || !crypto.randomUUID) throw new Error("请使用支持 WebRTC 的新版浏览器打开 HTTPS 页面。");
    const p = { mode, name: cleanName(name) || "我的设备", controller: new AbortController() };
    this.active = p;
    this.ui.live(cloud ? cloudNetworkHint : "准备连接…", cloud);
    return p;
  }
  finish(p, message = "", connected = false) {
    if (this.active !== p) return;
    this.active = null;
    clearTimeout(p.timeout);
    p.controller.abort();
    p.pc?.close();
    if (p.ticket) this.clearTicket(p);
    this.ui.reset(message, connected);
  }
  clearTicket(p) {
    const ticket = p.ticket;
    if (!ticket) return;
    p.ticket = null;
    const ctrl = new AbortController();
    const t = setTimeout(() => ctrl.abort(), 5000);
    void api("cancel", ticket, ctrl.signal).catch(() => {}).finally(() => clearTimeout(t));
  }
  stop() { if (this.active) this.finish(this.active, "", this.active.connected); }
  setup(p, host) {
    if (this.active !== p) throw new Error("配对已取消。");
    // STUN supplies public ICE candidates; no TURN server and no media tracks.
    const pc = p.pc = new RTCPeerConnection({iceServers:[{urls:[
      "stun:stun.cloudflare.com:3478", "stun:stun.l.google.com:19302"
    ]}]});
    if (p.mode === "host" || p.mode === "join") {
      p.localCandidates = [];
      pc.onicecandidate = ({candidate:c}) => {
        if (!c?.candidate || p.localCandidates.length === 64 || (c.sdpMid == null && c.sdpMLineIndex !== 0)) return;
        p.localCandidates.push(c.sdpMid == null ? {candidate:c.candidate, sdpMLineIndex:0} : {candidate:c.candidate, sdpMid:c.sdpMid});
        this.sendCandidates(p);
      };
    }
    const attach = channel => {
      if (channel.label !== "campuslink.v1" || p.channel) { channel.close(); return; }
      p.channel = channel;
      channel.binaryType = "arraybuffer";
      channel.onclose = () => this.finish(p, "连接已断开。重新配对后可继续未完成的传输。", p.connected);
      // Register the protocol's message handler as soon as the channel exists;
      // the remote channel may already be open when WebKit delivers datachannel.
      this.onChannel(channel, p.peerName);
    };
    if (host) attach(pc.createDataChannel("campuslink.v1"));
    else pc.ondatachannel = event => attach(event.channel);
    pc.onconnectionstatechange = () => {
      if (pc.connectionState === "failed") this.finish(p, "无法直连，请让两台设备接入同一个 Wi‑Fi 后重试。", p.connected);
    };
    pc.oniceconnectionstatechange = () => {
      if (pc.iceConnectionState === "failed")
        this.finish(p, "无法直连，请让两台设备接入同一个 Wi‑Fi 后重试。", p.connected);
      if (p.connected) void this.reportPath(p);
    };
    return pc;
  }
  markConnected() {
    const p = this.active;
    if (!p || p.channel?.readyState !== "open") return;
    p.connected = true;
    clearTimeout(p.timeout);
    p.controller.abort();
    if (p.mode === "host") this.clearTicket(p);
    else p.ticket = null;
    this.ui.connected(p.peerName);
    void this.reportPath(p);
  }
  async reportPath(p) {
    let family = "";
    try {
      const pair = p.pc.sctp?.transport?.iceTransport?.getSelectedCandidatePair?.();
      family = addressFamily(pair?.local.address,pair?.remote.address);
      if (!family) {
        const stats = await p.pc.getStats();
        const transport = [...stats.values()].find(r => r.type === "transport" && r.selectedCandidatePairId);
        const chosen = stats.get(transport?.selectedCandidatePairId);
        const local = stats.get(chosen?.localCandidateId);
        const remote = stats.get(chosen?.remoteCandidateId);
        family = addressFamily(local?.address ?? local?.ip,remote?.address ?? remote?.ip);
      }
    } catch { /* Safari and private browsing may hide candidate addresses. */ }
    if (this.active === p && p.connected) this.ui.path(family);
  }
  connecting(p) {
    if (p.connecting) return;
    p.connecting = true;
    this.ui.live("正在建立加密直连…");
    p.timeout = setTimeout(() => this.finish(p, "连接超时，请检查网络，再创建配对码。"), 30000);
  }
  async request(p, route, fields) {
    const timeout = setTimeout(() => {
      if (!p.connected) this.finish(p, cloudFailure("Cloudflare 配对服务响应超时。"));
    }, 12000);
    try { return await api(route, { ...p.ticket, ...fields }, p.controller.signal); }
    finally { clearTimeout(timeout); }
  }
  async cloud(mode, name, code) {
    if (mode === "join" && !codePattern.test(code)) throw new Error("请输入 8 位配对码。");
    const p = this.begin(mode, name, true);
    try {
      const host = mode === "host";
      if (host) {
        p.offer = startDescription(this.setup(p, true), "offer");
        void p.offer.catch(e => this.finish(p, e.message));
      }
      const result = await this.request(p, host ? "create" : "join", {name:p.name, trickle:true, ...(host ? {} : {code})});
      p.ticket = {code:result.code, key:result.key};
      if (this.active !== p) { this.clearTicket(p); return; }
      if (host) {
        const link = pageUrl();
        link.hash = "code=" + result.code;
        this.ui.ticket(result.code, link.href, result.expires);
      } else this.ui.live("等待对方允许连接…");
      let after = result.revision ?? -1;
      while (this.active === p && !p.connected) {
        const status = await this.request(p, "status", {after});
        if (this.active !== p || p.connected) return;
        p.peerName = status.name;
        if (status.phase === "denied") { this.finish(p, "对方拒绝了配对。"); return; }
        if (host && status.phase === "requested" && !p.deciding) {
          p.trickle = !!status.trickle;
          this.ui.approve(p.peerName);
        }
        if (!host && status.phase === "approved" && !p.remoteSet) {
          p.trickle = !!status.trickle;
          this.connecting(p);
          const pc = this.setup(p, false);
          await pc.setRemoteDescription(description("offer",status.sdp));
          p.remoteSet = true;
          await this.applyCandidates(p, status);
          await startDescription(pc, "answer");
          const sdp = await this.signalingSdp(p, "answer");
          if (this.active !== p) return;
          await this.request(p, "answer", {sdp});
          if (!p.trickle) return;
          this.publishCandidates(p);
        }
        if (host && status.phase === "answered" && !p.remoteSet) {
          this.connecting(p);
          await p.pc.setRemoteDescription(description("answer",status.sdp));
          p.remoteSet = true;
          if (!p.trickle) return;
        }
        if (p.remoteSet) await this.applyCandidates(p, status);
        // The old Worker still answers immediately and omits the revision.
        if (Number.isSafeInteger(status.revision)) after = status.revision;
        else await wait(1400);
      }
    } catch (e) { if (!p.connected) this.finish(p, e.message); }
  }
  async decide(allow) {
    const p = this.active;
    if (!p || p.mode !== "host" || p.deciding) return;
    p.deciding = true;
    if (allow) this.connecting(p);
    else this.ui.live("正在拒绝…");
    try {
      let sdp;
      if (allow) {
        await p.offer;
        sdp = await this.signalingSdp(p, "offer");
      }
      if (this.active !== p) return;
      await this.request(p, "decide", {allow,sdp});
      if (allow && p.trickle) this.publishCandidates(p);
      if (!allow && this.active === p) { p.ticket = null; this.finish(p, "已拒绝配对。"); }
    } catch (e) { if (!p.connected) this.finish(p, e.message); }
  }
  async signalingSdp(p, type) {
    if (!p.trickle) return (await gatheredDescription(p.pc, type, p.controller.signal)).sdp;
    const sdp = description(type, p.pc.localDescription?.sdp).sdp.replace(/^a=end-of-candidates\r?\n/gm, "");
    // Carry any ready candidates in the first SDP, without sending them twice.
    p.inDescription = new Set(sdp.split(/\r?\n/).filter(l => l.startsWith("a=candidate:")).map(l => l.slice(2)));
    return sdp;
  }
  publishCandidates(p) {
    p.published = true;
    this.sendCandidates(p);
  }
  async sendCandidates(p) {
    if (!p.published || p.sending || this.active !== p || p.connected) return;
    p.sending = true;
    try {
      while (this.active === p && !p.connected && p.localCandidates.length) {
        const candidates = p.localCandidates.splice(0,12).filter(c => !p.inDescription.has(c.candidate));
        if (candidates.length) await this.request(p, "candidates", {candidates});
      }
    } catch (e) { if (!p.connected) this.finish(p, e.message); }
    finally { p.sending = false; }
  }
  async applyCandidates(p, status) {
    const candidates = status.candidates ?? [];
    for (let i = p.remoteCount ?? 0; i < candidates.length && this.active === p && !p.connected; i++) {
      // A browser can reject an individual candidate (e.g. unsupported address
      // family). Other candidates may still provide a valid path.
      try { await p.pc.addIceCandidate(candidates[i]); } catch (e) {
        if (e.name !== "OperationError") throw e;
      }
      p.remoteCount = i + 1;
    }
  }
  async manual(name, input = null) {
    const p = this.begin(input ? "manual-join" : "manual-host", name);
    p.id = input?.id ?? crypto.randomUUID();
    p.expires = input?.expires ?? Date.now()+5*60_000;
    try {
      const pc = this.setup(p, !input);
      if (input) {
        p.peerName = input.name;
        await pc.setRemoteDescription(description("offer",input.sdp));
      }
      const type = input ? "answer" : "offer";
      await startDescription(pc, type);
      const local = await gatheredDescription(pc, type, p.controller.signal);
      if (this.active !== p) return;
      p.timeout = setTimeout(() => this.finish(p, "手动邀请已过期，请重新创建。"), Math.max(0,p.expires-Date.now()));
      this.ui.manual(p.mode, inviteUrl(pageUrl(), { ...local, v:1, id:p.id, name:p.name, expires:p.expires }), p.peerName);
    } catch(e) { this.finish(p,e.message); }
  }
  async apply(value) {
    const invite = parseInvite(value);
    if (!invite) throw new Error("邀请无效或已过期，请复制完整链接。");
    const p = this.active;
    if (invite.type !== "answer") throw new Error("这里需要对方发回的应答链接。");
    if (p?.mode !== "manual-host" || invite.id !== p.id) throw new Error("此应答不属于当前邀请。");
    p.peerName = invite.name;
    clearTimeout(p.timeout);
    this.connecting(p);
    try { await p.pc.setRemoteDescription(description("answer", invite.sdp)); }
    catch (e) { this.finish(p,e.message); }
  }
}
