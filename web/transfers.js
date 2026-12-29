import { fileName, hashBlob, idPattern, largeClipboard, maxMemory, needsConsent, packet, transferLimit, validOffer, windowBytes } from "./protocol.js";
import { receiveStore } from "./storage.js";
import { ClipboardLink, clipFrameSize } from "./clipboard-link.js";

const bytes = n => n < 1024 ? Math.round(n) + " B" : n < 1048576 ? (n/1024).toFixed(1)+" KiB"
  : n < 1073741824 ? (n/1048576).toFixed(1)+" MiB" : (n/1073741824).toFixed(2)+" GiB";
export { bytes };

export function duration(seconds) {
  if (!Number.isFinite(seconds) || seconds <= 0) return "";
  const value = Math.ceil(seconds);
  if (value < 60) return value + " 秒";
  if (value < 3600) return Math.ceil(value/60) + " 分钟";
  if (value < 86400) return Math.round(seconds/360)/10 + " 小时";
  return Math.round(seconds/8640)/10 + " 天";
}

let sequence = 0;

export class Transfers {
  constructor(update, ready, store = receiveStore, clipboard = null, commitFile = null, autoAccept = true) {
    this.update = update;
    this.ready = ready;
    this.store = store;
    this.clipboard = clipboard;
    this.commitFile = commitFile;
    this.autoAccept = autoAccept;
    this.session = crypto.randomUUID();
    this.rows = new Map();
    this.inbox = Promise.resolve();
    this.groups = new Map();
  }

  attach(channel, traceHandshake) {
    const link = { channel, traceHandshake };
    this.link = link;
    const hello = () => {
      if (this.link !== link || channel.readyState !== "open" || link.helloSent) return;
      link.guard = setTimeout(() => {
        traceHandshake?.("hello-timeout");
        channel.close();
      },8000);
      this.sendHello(link);
      link.helloSent = true;
      traceHandshake?.("hello-sent");
      if (link.peer) this.checkReady(link);
      else link.helloRetry = setInterval(() => {
        if (this.link === link && channel.readyState === "open") this.sendHello(link,true);
        else clearInterval(link.helloRetry);
      },750);
    };
    channel.addEventListener("close", () => {
      clearTimeout(link.guard);
      clearInterval(link.helloRetry);
      this.inbox = this.inbox.then(() => this.detach(link)).catch(console.error);
    });
    channel.addEventListener("message", event => {
      this.inbox = this.inbox.then(async () => {
        if (this.link === link) await this.message(link, event.data);
      }).catch(() => channel.close());
    });
    if (channel.readyState === "open") hello();
    else channel.addEventListener("open", hello, {once:true});
  }

  sendHello(link,retry = false) {
    this.send(link,{type:"hello",version:1,session:this.session,clipboard:this.clipboard ? 1 : 0,
      paths:!!this.commitFile,transferControl:1,...(retry ? {retry:true} : {})});
  }

  checkReady(link) {
    // A peer can deliver its hello before this side's open event. Preserve it,
    // but announce readiness only once our own hello has also been sent.
    if (this.link !== link || link.ready || !link.helloSent || !link.peer || link.channel.readyState !== "open") return;
    link.ready = true;
    clearTimeout(link.guard);
    clearInterval(link.helloRetry);
    this.ready();
    this.update();
    void this.pump();
  }

  async detach(link) {
    if (this.link === link) this.link = null;
    link.clipboard?.close();
    const row = link.out;
    if (row?.wait) row.wait.reject(new Error("连接已断开"));
    const incoming = link.in;
    if (incoming) {
      link.in = null;
      if (incoming.status === "done") return this.update();
      if (incoming.status === "receiving") {
        try { await incoming.store.seal(); this.set(incoming, "interrupted"); }
        catch { await this.discard(incoming); this.set(incoming, "interrupted", "已保存的断点无法读取，将从头开始。"); }
      } else this.set(incoming, "interrupted");
    }
    this.update();
  }

  send(link, message) {
    if (link !== this.link || link.channel.readyState !== "open") throw new Error("连接已断开。");
    link.channel.send(typeof message === "object" && !(message instanceof ArrayBuffer) ? JSON.stringify(message) : message);
  }

  current(link, row) {
    if (row.remoteError) throw row.remoteError;
    if (row.stopped || link.out !== row) throw new Error("传输已停止。");
    if (largeClipboard(row.kind) && row.binding !== link.clipboard?.local)
      throw new Error("剪贴板绑定已解除。");
    if (link !== this.link || link.channel.readyState !== "open") throw new Error("连接已断开。");
  }

  set(row, status, detail = "") {
    row.revision = (row.revision ?? 0) + 1;
    row.status = status;
    row.detail = detail;
    this.update(row);
  }

  queue(items) {
    const link = this.link;
    if (!link?.peer || link.channel.readyState !== "open") throw new Error("请先配对设备。");
    if (items.length + [...this.rows.values()].filter(r => r.dir === "out" && !["done","canceled","skipped"].includes(r.status)).length > 5000)
      throw new Error("发送队列最多 5000 个文件。");
    for (const {blob, kind = "file", group} of items) {
      const cap = transferLimit(kind);
      if (!cap || !Number.isSafeInteger(blob.size) || blob.size < 0 || blob.size > cap || (kind !== "file" && !blob.size))
        throw new Error("文件大小无效或剪贴板内容过大。");
      if (group && (!Number.isSafeInteger(group.size) || group.size < blob.size)) throw new Error("文件夹大小无效。");
      if (needsConsent({size:blob.size,group}) && !link.controls)
        throw new Error("对方版本不支持大内容接收确认，请先更新。");
      if (largeClipboard(kind) && !link.clipboard?.active) throw new Error("请先绑定剪贴板。");
    }
    for (const {blob, kind = "file", name, relative, group} of items) {
      const id = crypto.randomUUID();
      const row = {id, sequence:++sequence, dir:"out", peer:link.peer, recipient:this.recipient, kind, name:fileName(name ?? blob.name ?? "CampusLink"), size:blob.size,
        blob, relative, group, binding:largeClipboard(kind) ? link.clipboard.local : undefined, count:0};
      this.rows.set(id,row);
      this.set(row,"queued");
    }
    void this.pump();
  }

  async pump() {
    const link = this.link;
    if (!link?.peer || link.out || link.channel.readyState !== "open") return;
    const blocked = new Set();
    const row = [...this.rows.values()].find(r => {
      if (r.dir !== "out" || r.peer !== link.peer) return false;
      if (r.group && (["paused","interrupted"].includes(r.status) || r.status === "canceled" && r.blob)) blocked.add(r.group.id);
      return r.status === "queued" && !blocked.has(r.group?.id);
    });
    if (!row) return;
    link.out = row;
    row.stopped = false;
    row.remoteError = null;
    try {
      if (needsConsent(row) && !link.controls) throw new Error("对方版本不支持大内容接收确认，请先更新。");
      if (!row.hash) {
        this.set(row,"hashing");
        row.hash = await this.hash(row,row.blob,() => this.current(link,row));
      }
      this.current(link,row);
      this.set(row,"offered");
      const retry = row.attempted === true;
      row.attempted = true;
      let offset = await this.exchange(link, row, "ready", {type:"offer", id:row.id, kind:row.kind, name:row.name,
        size:row.size, hash:row.hash, retry, relative:link.paths ? row.relative : undefined, group:row.group, binding:row.binding});
      this.current(link,row);
      if (!Number.isSafeInteger(offset) || offset < 0 || offset > row.size) throw new Error("对方的续传偏移无效。");
      row.count = offset;
      row.started = performance.now();
      row.startCount = offset;
      this.set(row,"sending");
      while (offset < row.size) {
        const end = Math.min(row.size, offset + windowBytes);
        const block = await row.blob.slice(offset,end).arrayBuffer();
        if (block.byteLength !== end-offset) throw new Error("源文件读取不完整。");
        const start = offset;
        while (offset < end) {
          const data = block.slice(offset-start,offset-start+packet);
          this.current(link,row);
          this.send(link,data);
          offset += data.byteLength;
        }
        if (await this.exchange(link,row,"ack",{type:"checkpoint",id:row.id,count:end}) !== end) throw new Error("接收进度不一致。");
        this.current(link,row);
        row.count = end;
        this.update(row);
      }
      row.checked = null;
      this.set(row,"checking");
      await this.exchange(link,row,"done",{type:"finish",id:row.id});
      this.set(row,"done");
      row.blob = null;
      const finished = [...this.rows.values()].filter(r => r.dir === "out" && ["done","canceled","skipped"].includes(r.status));
      if (finished.length > 200) {
        const blocked = this.folderBlockers();
        const oldest = finished.find(r=>!blocked.has(r));
        if (oldest) { this.rows.delete(oldest.id); this.update(); }
      }
    } catch (e) {
      if (!row.stopped) {
        if (!e.remoteStatus) try { this.send(link,{type:"interrupt",id:row.id}); } catch {}
        const status = e.remoteStatus ?? "interrupted";
        if (status === "skipped") {
          row.blob = null;
          if (row.group) for (const next of this.rows.values()) {
            if (next.dir === "out" && next.group?.id === row.group.id && next.status === "queued") {
              next.blob = null;
              this.set(next,"skipped","对方拒绝了这个文件夹。");
            }
          }
        }
        if (status === "canceled") row.count = 0;
        this.set(row,status,e.message);
      }
    } finally {
      link.out = null;
      this.update();
      if (this.link === link) void this.pump();
    }
  }

  hash(row,blob,check) {
    let last = -Infinity;
    return hashBlob(blob,n => {
      check?.();
      row.checked = n;
      const now = performance.now();
      if (now-last >= 100 || n === blob.size) { last = now; this.update(row); }
    });
  }

  async exchange(link,row,expected,message) {
    this.current(link,row);
    // A multi-GiB file may take minutes to read back and publish on the peer.
    const timeoutMs = expected === "ready" ? 120000 : expected === "done"
      ? Math.min(2147483647,120000 + row.size / 1024) : 25000;
    let timeout;
    try {
      return await new Promise((resolve,reject) => {
        row.wait = {expected,resolve,reject};
        if (!(expected === "ready" && link.controls))
          timeout = setTimeout(() => reject(new Error("等待对方响应超时。")),timeoutMs);
        this.send(link,message);
      });
    } finally { clearTimeout(timeout); row.wait = null; }
  }

  async message(link, data) {
    if (typeof data !== "string") {
      if (data instanceof ArrayBuffer && data.byteLength === clipFrameSize) { link.clipboard?.frame(data); return; }
      const row = link.in;
      if (!row || row.status !== "receiving") return;
      if (!(data instanceof ArrayBuffer) || data.byteLength === 0 || data.byteLength > packet ||
          row.count + data.byteLength > row.size || row.count + data.byteLength - row.checkpoint > windowBytes) {
        await this.failReceive(link,row,"收到无效的数据块。");
        return;
      }
      try {
        await row.store.write(data);
        row.count += data.byteLength;
      } catch { await this.failReceive(link,row,"浏览器无法写入接收文件。"); }
      return;
    }
    if (data.length > 8192) { link.channel.close(); return; }
    let m;
    try { m = JSON.parse(data); } catch { link.channel.close(); return; }
    if (!link.peer) {
      if (m?.type !== "hello" || m.version !== 1 || !idPattern.test(m.session) || m.session === this.session) {
        link.traceHandshake?.("hello-invalid");
        link.channel.close();
        return;
      }
      link.peer = m.session;
      link.paths = m.paths === true;
      link.controls = m.transferControl === 1;
      if (m.clipboard === 1 && this.clipboard)
        link.clipboard = new ClipboardLink(this.session,link.peer,value => this.send(link,value),() => {
          this.clipboard.changed();
          if (!link.clipboard.active) {
            for (const row of this.rows.values()) if (row.peer === link.peer && largeClipboard(row.kind)) {
              if (row.dir === "out" && !["done","skipped"].includes(row.status)) this.stopOutgoing(row,"canceled",true);
              if (row.dir === "in" && !["done","skipped","canceled"].includes(row.status)) this.cancel(row);
            }
          }
        }, row => this.clipboard.receive(link.clipboard,row));
      this.checkReady(link);
    }
    if (m?.type === "hello") {
      // Reply to an explicit probe even if this side already considers the
      // link ready. Plain hellos never request a reply, so duplicates stop.
      if (m.retry === true && m.version === 1 && m.session === link.peer && link.ready &&
          link.channel.readyState === "open") this.sendHello(link);
      return;
    }
    if (typeof m?.type === "string" && m.type.startsWith("clip-")) { link.clipboard?.control(m); return; }
    if (!m || !idPattern.test(m.id)) return;

    const out = link.out;
    if (m.id === out?.id) {
      if (m.type === out.wait?.expected) out.wait.resolve(m.count);
      if (["skip","interrupt","cancel","pause"].includes(m.type)) {
        const error = new Error(({skip:"对方拒绝了接收。",cancel:"对方取消了传输。",pause:"对方暂停了传输。",interrupt:"对方中断了接收。"})[m.type]);
        error.remoteStatus = ({skip:"skipped",cancel:"canceled",pause:"paused",interrupt:"interrupted"})[m.type];
        out.remoteError = error;
        out.wait?.reject(error);
      }
    }

    if (m.type === "cancel" && out?.id !== m.id) {
      const previous = this.rows.get(m.id);
      if (previous?.dir === "out" && previous.peer === link.peer && ["queued","paused","interrupted"].includes(previous.status)) {
        previous.count = 0;
        this.set(previous,"canceled","对方取消了传输。");
      }
    }
    if (m.type === "resume" && link.controls) {
      const row = this.rows.get(m.id);
      if (row?.dir === "out" && row.peer === link.peer) this.retry(row);
      return;
    }
    if (m.type === "offer") {
      const reject = () => this.send(link,{type:"skip",id:m.id});
      if (!validOffer(m) || link.in || largeClipboard(m.kind) && (!link.controls || !link.clipboard?.active ||
          m.binding !== link.clipboard.remote)) { reject(); return; }
      let row = this.rows.get(m.id);
      const group = m.group ?? undefined;
      if (row && (row.group?.id !== group?.id || row.group?.size !== group?.size ||
          row.binding !== (largeClipboard(m.kind) ? m.binding : undefined))) { reject(); return; }
      let approval;
      if (group) {
        const key = link.peer + "/" + group.id;
        const root = m.relative.split("/")[0];
        approval = this.groups.get(key);
        if (!approval) {
          if (this.groups.size >= 400) { reject(); return; }
          this.groups.set(key,approval = {size:group.size,root,seen:new Map(),total:0});
        }
        if (approval.declined || approval.size !== group.size || approval.root !== root ||
            (approval.seen.has(m.id) ? !row || approval.seen.get(m.id) !== m.size :
              approval.seen.size >= 5000 || m.size > group.size - approval.total)) {
          reject(); return;
        }
        if (!approval.seen.has(m.id)) { approval.seen.set(m.id,m.size); approval.total += m.size; }
      }
      if (row) {
        if (row.dir !== "in" || row.peer !== link.peer || row.name !== m.name || row.size !== m.size || row.hash !== m.hash || row.kind !== m.kind || row.relative !== (m.relative ?? undefined)) {
          this.send(link,{type:"skip",id:m.id}); return;
        }
        if (m.retry === true && row.status === "done") {
          link.in = row;
          this.send(link,{type:"ready",id:m.id,count:row.size});
          return;
        }
        if (m.retry !== true || !["paused","interrupted","canceled"].includes(row.status)) { reject(); return; }
      } else {
        const incoming = [...this.rows.values()].filter(r => r.dir === "in");
        if (incoming.length >= 400) {
          const finished = incoming.find(r => ["done","canceled","skipped"].includes(r.status));
          if (!finished) { this.send(link,{type:"skip",id:m.id}); return; }
          await this.discard(finished);
          this.rows.delete(finished.id);
        }
        row = {id:m.id, sequence:++sequence, dir:"in", peer:link.peer, recipient:this.recipient, name:m.name, size:m.size, hash:m.hash, kind:m.kind,
          relative:m.relative ?? undefined,group,approval,binding:largeClipboard(m.kind) ? m.binding : undefined,count:0};
        this.rows.set(row.id,row);
      }
      link.in = row;
      if (row.accepted || approval?.accepted || !needsConsent(row) && row.kind === "file" && this.commitFile && this.autoAccept) {
        row.status = "waiting";
        await this.accept(row);
      } else this.set(row,"waiting");
      return;
    }
    if (m.type === "cancel" || m.type === "interrupt" || m.type === "pause") {
      const row = this.rows.get(m.id);
      if (row?.dir !== "in" || row.peer !== link.peer || ["done","skipped","canceled"].includes(row.status)) return;
      if (link.in === row) link.in = null;
      else if (m.type !== "cancel") return;
      if (m.type === "cancel") {
        await this.discard(row);
        row.accepted = false;
        this.set(row,"canceled","对方取消了传输。");
      } else await this.hold(row,m.type === "pause" ? "paused" : "interrupted");
      return;
    }
    const row = link.in;
    if (row?.id !== m.id) return;
    if (m.type === "checkpoint" && row.status === "receiving") {
      if (m.count !== row.count || m.count <= row.checkpoint) { await this.failReceive(link,row,"接收进度不一致。"); return; }
      try { await row.store.flush?.(); }
      catch { await this.failReceive(link,row,"浏览器无法写入接收文件。"); return; }
      row.checkpoint = row.count;
      this.send(link,{type:"ack",id:row.id,count:row.count});
      this.update(row);
    }
    if (m.type === "finish" && row.status === "done") { link.in = null; this.send(link,{type:"done",id:row.id}); return; }
    if (m.type === "finish" && row.status === "receiving") {
      try {
        this.set(row,"checking");
        await row.store.seal();
        const blob = await row.store.blob();
        if (blob.size !== row.size || await this.hash(row,blob) !== row.hash) throw new Error("文件不完整或校验不符。");
        if (row.kind === "file" && this.commitFile) {
          await this.commitFile(row,blob);
          await row.store.clear();
          row.store = null;
        } else if (row.kind === "text") {
          row.text = await blob.text();
          await row.store.clear();
          row.store = null;
        } else {
          if (row.kind === "image") {
            const sig = new Uint8Array(await blob.slice(0,8).arrayBuffer());
            if (sig.length !== 8 || sig.some((byte,i) => byte !== [137,80,78,71,13,10,26,10][i])) throw new Error("只接收 PNG 剪贴板图片。");
          }
          // Retain the verified File/Blob for the save action.
          row.blob = blob;
        }
        link.in = null;
        this.set(row,"done");
        try { this.send(link,{type:"done",id:row.id}); } catch {}
      } catch (e) { await this.failReceive(link,row,e.message); }
    }
  }

  async accept(row) {
    const link = this.link;
    if (!link || link.in !== row || row.status !== "waiting") return;
    if (largeClipboard(row.kind) && (!link.clipboard?.active || row.binding !== link.clipboard.remote)) {
      this.cancel(row,true);
      return;
    }
    this.set(row,"opening");
    try {
      if (!row.store) {
        const used = [...this.rows.values()].reduce((sum,r) => sum + (r.store?.memory ? r.size : 0), 0);
        row.store = await this.store(row.id,row.size,Math.max(0,maxMemory-used),row.kind);
      }
      await row.store.open(row.count);
      row.checkpoint = row.count;
      row.started = performance.now();
      row.startCount = row.count;
      this.set(row,"receiving");
      this.send(link,{type:"ready",id:row.id,count:row.count});
      row.accepted = true;
      if (row.approval) row.approval.accepted = true;
    } catch (e) { await this.failReceive(link,row,e.message); }
  }

  async failReceive(link,row,reason) {
    link.in = null;
    await this.discard(row);
    this.set(row,"interrupted",reason);
    try { this.send(link,{type:"interrupt",id:row.id}); } catch {}
  }

  async discard(row) {
    row.blob = null;
    await row.store?.clear();
    row.store = null;
    row.count = 0;
  }

  act(fn) {
    this.inbox = this.inbox.then(fn).catch(console.error);
    return this.inbox;
  }

  async hold(row,status) {
    try { await row.store?.seal(); this.set(row,status); }
    catch { await this.discard(row); this.set(row,status,"断点无法读取，将从头开始。"); }
  }

  stopOutgoing(row,status,forget = false) {
    const link = this.link;
    row.stopped = true;
    row.wait?.reject(new Error("传输已停止。"));
    if (link?.peer === row.peer && row.attempted)
      try { this.send(link,{type:status === "paused" ? link.controls ? "pause" : "interrupt" : "cancel",id:row.id}); } catch {}
    if (forget) row.blob = null;
    if (status === "canceled") row.count = 0;
    this.set(row,status);
  }

  pause(row) {
    if (row.dir === "out") {
      if (["queued","hashing","offered","sending"].includes(row.status)) this.stopOutgoing(row,"paused");
      return;
    }
    this.act(async () => {
      const link = this.link;
      if (link?.in !== row || row.status !== "receiving") return;
      link.in = null;
      try { this.send(link,{type:link.controls ? "pause" : "interrupt",id:row.id}); } catch {}
      await this.hold(row,"paused");
    });
  }

  cancel(row, skip = false) {
    if (row.dir === "out") {
      if (["queued","hashing","offered","sending","paused","interrupted"].includes(row.status))
        this.stopOutgoing(row,"canceled");
      return;
    }
    this.act(async () => {
      if (!["waiting","receiving","paused","interrupted"].includes(row.status)) return;
      const link = this.link;
      if (link?.peer === row.peer) {
        if (link.in === row) link.in = null;
        try { this.send(link,{type:skip ? "skip" : "cancel",id:row.id}); } catch {}
      }
      if (skip && row.approval) row.approval.declined = true;
      await this.discard(row);
      row.accepted = false;
      this.set(row,skip ? "skipped" : "canceled");
    });
  }

  canRetry(row) {
    const link = this.link;
    return this.rows.get(row.id) === row && link?.peer === row.peer && ["paused","interrupted","canceled"].includes(row.status) &&
      (row.status !== "canceled" || link.controls) &&
      (row.dir === "out" ? !!row.blob && link.out !== row : link.controls) &&
      (!largeClipboard(row.kind) || link.clipboard?.active && row.binding === link.clipboard[row.dir === "out" ? "local" : "remote"]);
  }

  retry(row) {
    if (!this.canRetry(row)) return;
    if (row.dir === "in") {
      try { this.send(this.link,{type:"resume",id:row.id}); } catch {}
      return;
    }
    this.set(row,"queued");
    void this.pump();
  }

  // A canceled file can still hold the rest of a folder in the queue. Never
  // remove that decision point through history cleanup or the automatic cap.
  folderBlockers() {
    const pending = new Set(), blocked = new Set();
    for (const row of [...this.rows.values()].reverse()) {
      if (row.dir !== "out" || !row.group) continue;
      if (row.status === "queued") pending.add(row.group.id);
      if (row.status === "canceled" && row.blob && pending.has(row.group.id)) blocked.add(row);
    }
    return blocked;
  }

  abandonFolder(row) {
    if (!this.folderBlockers().has(row)) return;
    for (const next of this.rows.values()) if (next.dir === "out" && next.group?.id === row.group.id &&
        next.sequence > row.sequence && next.status === "queued") {
      next.blob = null;
      this.set(next,"skipped","文件夹发送已取消。");
    }
    row.blob = null;
    this.update();
  }

  clear(snapshot = new Map([...this.rows.values()].map(row=>[row,row.revision]))) {
    return this.act(async () => {
      const blocked = this.folderBlockers(), removed = [];
      for (const [row,revision] of snapshot) {
        if (this.rows.get(row.id) !== row || row.revision !== revision || blocked.has(row) ||
            row === this.link?.in || row === this.link?.out || !["done","canceled","skipped"].includes(row.status)) continue;
        this.rows.delete(row.id);
        removed.push(row);
      }
      this.update();
      for (const row of removed) await this.discard(row);
      return removed.length;
    });
  }
}
