import { addressFamily, cleanName, codePattern, description, inviteUrl, parseInvite } from "./protocol.js";

const production = "https://campuslink-pairing.campuslink-pairing.workers.dev";
const origin = location.hostname === "localhost" || location.hostname === "127.0.0.1" ? location.origin : production;
const cloudNetworkHint = "在线配对需要访问 Cloudflare。请使用中国大陆以外的网络，或在中国大陆开启代理。仅配对阶段可能需要代理，设备直连和文件传输无需代理。没有代理时推荐离线配对。";
const cloudFailure = reason => reason + "请开启代理或切换到中国大陆以外的网络后重试。没有代理时推荐「离线配对（复制链接）」。";
const wait = ms => new Promise(resolve => setTimeout(resolve, ms));
const pageUrl = () => new URL("./", location.href);

async function api(action, body, signal) {
  let response;
  try {
    response = await fetch(origin + "/api/web/" + action, {
      method:"POST", headers:{"Content-Type":"application/json"}, body:JSON.stringify(body), signal,
      credentials:"omit", referrerPolicy:"no-referrer"
    });
  } catch { throw new Error(cloudFailure("无法访问 Cloudflare 配对服务。")); }
  const result = await response.json().catch(() => null);
  if (!response.ok || !result) throw new Error(result?.error || cloudFailure("Cloudflare 配对服务不可用。"));
  return result;
}

async function gather(pc, type) {
  await pc.setLocalDescription(await (type === "offer" ? pc.createOffer() : pc.createAnswer()));
  if (pc.iceGatheringState !== "complete") await new Promise(resolve => {
    const done = () => { clearTimeout(timeout); pc.removeEventListener("icegatheringstatechange", change); resolve(); };
    const change = () => { if (pc.iceGatheringState === "complete" || pc.signalingState === "closed") done(); };
    const timeout = setTimeout(done, 4000);
    pc.addEventListener("icegatheringstatechange", change);
  });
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
    const pc = p.pc = new RTCPeerConnection({iceServers:[{ urls:"stun:stun.l.google.com:19302" }]});
    const attach = channel => {
      if (channel.label !== "campuslink.v1" || p.channel) { channel.close(); return; }
      p.channel = channel;
      channel.binaryType = "arraybuffer";
      channel.onopen = () => {
        if (this.active !== p) return;
        clearTimeout(p.timeout);
        this.onChannel(channel, p.peerName);
      };
      channel.onclose = () => this.finish(p, "连接已断开。重新配对后可继续未完成的传输。", p.connected);
    };
    if (host) attach(pc.createDataChannel("campuslink.v1"));
    else pc.ondatachannel = event => attach(event.channel);
    pc.onconnectionstatechange = () => {
      if (pc.connectionState === "failed") this.finish(p, "无法直连，请让两台设备接入同一个 Wi‑Fi 后重试。", p.connected);
    };
    pc.oniceconnectionstatechange = () => {
      if (p.connected) void this.reportPath(p);
    };
    return pc;
  }
  markConnected() {
    const p = this.active;
    if (!p || p.channel?.readyState !== "open") return;
    p.connected = true;
    clearTimeout(p.timeout);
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
    this.ui.live("正在建立加密直连…");
    p.timeout = setTimeout(() => this.finish(p, "连接超时，请检查网络，再创建配对码。"), 30000);
  }
  async request(p, route, fields) {
    const timeout = setTimeout(() => this.finish(p, cloudFailure("Cloudflare 配对服务响应超时。")), 12000);
    try { return await api(route, { ...p.ticket, ...fields }, p.controller.signal); }
    finally { clearTimeout(timeout); }
  }
  async cloud(mode, name, code) {
    if (mode === "join" && !codePattern.test(code)) throw new Error("请输入 8 位配对码。");
    const p = this.begin(mode, name, true);
    try {
      const local = mode === "host" ? await gather(this.setup(p, true), "offer") : null;
      if (this.active !== p) return;
      const result = await this.request(p, mode === "host" ? "create" : "join", {name:p.name, ...(local ? {sdp:local.sdp} : {code})});
      p.ticket = {code:result.code, key:result.key};
      if (this.active !== p) { this.clearTicket(p); return; }
      if (mode === "host") {
        const link = pageUrl();
        link.hash = "code=" + result.code;
        this.ui.ticket(result.code, link.href);
      } else this.ui.live("等待对方允许连接…");
      while (this.active === p && !p.connected) {
        const status = await this.request(p, "status");
        if (this.active !== p || p.connected) return;
        p.peerName = status.name;
        if (status.phase === "denied") { this.finish(p, "对方拒绝了配对。"); return; }
        if (mode === "host" && status.phase === "requested" && !p.deciding) this.ui.approve(p.peerName);
        if (mode === "join" && status.phase === "approved") {
          this.connecting(p);
          const pc = this.setup(p, false);
          await pc.setRemoteDescription(description("offer",status.sdp));
          const answer = await gather(pc, "answer");
          if (this.active !== p) return;
          await this.request(p, "answer", {sdp:answer.sdp});
          return;
        }
        if (mode === "host" && status.phase === "answered") {
          this.connecting(p);
          await p.pc.setRemoteDescription(description("answer",status.sdp));
          return;
        }
        await wait(1650);
      }
    } catch (e) { this.finish(p, e.message); }
  }
  async decide(allow) {
    const p = this.active;
    if (!p || p.mode !== "host" || p.deciding) return;
    p.deciding = true;
    this.ui.live(allow ? "已允许连接，等待对方应答…" : "正在拒绝…");
    try {
      await this.request(p, "decide", {allow});
      if (!allow && this.active === p) { p.ticket = null; this.finish(p, "已拒绝配对。"); }
    } catch (e) { this.finish(p, e.message); }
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
      const local = await gather(pc, input ? "answer" : "offer");
      if (this.active !== p) return;
      p.timeout = setTimeout(() => this.finish(p, "手动邀请已过期，请重新创建。"), Math.max(0,p.expires-Date.now()));
      this.ui.manual(p.mode, inviteUrl(pageUrl(), { ...local, v:1, id:p.id, name:p.name, expires:p.expires }), p.peerName);
    } catch(e) { this.finish(p,e.message); }
  }
  async apply(name, value) {
    const invite = parseInvite(value);
    if (!invite) throw new Error("邀请无效或已过期，请复制完整链接。");
    const p = this.active;
    if (invite.type === "offer") {
      if (p?.mode === "manual-host") this.finish(p);
      return this.manual(name, invite);
    }
    if (p?.mode !== "manual-host" || invite.id !== p.id) throw new Error("此应答不属于当前邀请。");
    p.peerName = invite.name;
    clearTimeout(p.timeout);
    this.connecting(p);
    try { await p.pc.setRemoteDescription(description("answer", invite.sdp)); }
    catch (e) { this.finish(p,e.message); }
  }
}
