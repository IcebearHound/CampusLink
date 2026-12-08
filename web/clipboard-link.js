import { idPattern, maxImage, maxText, packet } from "./protocol.js";

const batch = 8 * packet;
const marker = 0xc1;
export const clipFrameSize = packet + 1;
export const clipValid = (kind, length) => Number.isInteger(length) && length > 0 &&
  length <= (kind === "text" ? maxText : kind === "image" ? maxImage : 0);

export class ClipboardLink {
  constructor(session, peer, send, changed, receive) {
    this.tie = session > peer;
    Object.assign(this, {send, changed, receive, clock:0, local:null, remote:null, declined:false});
    this.reset();
  }
  get enabled() { return !!this.local; }
  get active() { return !!(this.local && this.remote); }
  get incomingRequest() { return this.local ? null : this.remote; }
  canApply(rev) { return this.active && this.fromPeer && this.latest === rev; }
  reset() { Object.assign(this,{out:null, queued:null, incoming:null, latest:0, fromPeer:false}); }
  close() { this.local = this.remote = null; this.reset(); this.changed(); }
  enable(value) {
    if (this.enabled === value) return;
    this.bind(this.remote,value);
  }
  respond(request, allow) {
    if (!request || this.incomingRequest !== request) return;
    this.bind(request,allow);
  }
  bind(reply, allow) {
    this.declined = false;
    this.local = allow ? crypto.randomUUID() : null;
    if (!allow) this.remote = null;
    this.reset();
    this.send({type:"clip-bind", token:this.local, ...(reply ? {reply} : {})});
    this.changed();
  }
  publish(kind, bytes) {
    if (!this.active || !clipValid(kind,bytes.length) || this.clock >= 2147483646) return;
    this.latest = ++this.clock;
    this.fromPeer = false;
    this.queued = {rev:this.latest, kind, bytes, offset:0};
    this.pump();
  }
  control(m) {
    if (m.type === "clip-bind") {
      if (m.token !== null && (typeof m.token !== "string" || !idPattern.test(m.token))) return;
      if ("reply" in m && (!this.local || m.reply !== this.local)) return;
      if (m.token === null) {
        if (!this.remote && !("reply" in m)) return;
        this.declined = !!this.local && !this.remote;
        this.local = this.remote = null;
      } else {
        if (this.remote === m.token) return;
        this.declined = false;
        this.remote = m.token;
      }
      this.reset();
      this.changed();
      return;
    }
    if (!this.active || m.token !== this.local || !Number.isInteger(m.rev) || m.rev <= 0 || m.rev >= 2147483647) return;
    if (m.type === "clip-start" && !this.incoming && m.sender === this.remote && clipValid(m.kind,m.size)) {
      this.clock = Math.max(this.clock,m.rev);
      this.incoming = {rev:m.rev,kind:m.kind,bytes:new Uint8Array(m.size),offset:0};
    } else if (m.type === "clip-credit" && this.out?.rev === m.rev && this.out.offset === m.count) {
      if (this.out.offset === this.out.bytes.length) { this.out = null; this.pump(); }
      else this.sendBatch(this.out);
    }
  }
  frame(buffer) {
    const row = this.incoming;
    if (!this.active || !row || buffer.byteLength !== clipFrameSize) return;
    const frame = new Uint8Array(buffer);
    if (frame[0] !== marker) return;
    const count = Math.min(packet,row.bytes.length-row.offset);
    row.bytes.set(frame.subarray(1,1+count),row.offset);
    row.offset += count;
    if (row.offset === row.bytes.length) {
      this.incoming = null;
      if (row.rev > this.latest || row.rev === this.latest && !this.fromPeer && !this.tie) {
        this.latest = row.rev;
        this.fromPeer = true;
        if (this.queued?.rev <= this.latest) this.queued = null;
        this.receive(row);
      }
    }
    if (!this.incoming || row.offset % batch === 0)
      this.send({type:"clip-credit",token:this.remote,rev:row.rev,count:row.offset});
  }
  pump() {
    if (this.out || !this.queued) return;
    this.out = this.queued;
    this.queued = null;
    const {rev,kind,bytes} = this.out;
    this.send({type:"clip-start",token:this.remote,sender:this.local,rev,kind,size:bytes.length});
    this.sendBatch(this.out);
  }
  sendBatch(row) {
    const end = Math.min(row.offset+batch,row.bytes.length);
    while (row.offset < end) {
      const count = Math.min(packet,end-row.offset);
      const frame = new Uint8Array(clipFrameSize);
      frame[0] = marker;
      frame.set(row.bytes.subarray(row.offset,row.offset+count),1);
      this.send(frame.buffer);
      row.offset += count;
    }
  }
}
