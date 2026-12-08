import { fileName, hashBlob, idPattern, maxFile, maxImage, maxMemory, maxText, packet, validOffer, windowBytes } from "./protocol.js";
import { receiveStore } from "./storage.js";
import { ClipboardLink, clipFrameSize } from "./clipboard-link.js";

const bytes = n => n < 1024 ? n + " B" : n < 1048576 ? (n/1024).toFixed(1)+" KiB" : (n/1048576).toFixed(1)+" MiB";
export { bytes };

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
  }

  attach(channel, traceHandshake) {
    const link = { channel, traceHandshake };
    this.link = link;
    let guard;
    const hello = () => {
      if (this.link !== link || channel.readyState !== "open") return;
      guard = setTimeout(() => {
        traceHandshake?.("hello-timeout");
        channel.close();
      },8000);
      this.send(link, {type:"hello", version:1, session:this.session, clipboard:this.clipboard ? 1 : 0, paths:!!this.commitFile});
      traceHandshake?.("hello-sent");
    };
    channel.addEventListener("close", () => {
      clearTimeout(guard);
      this.inbox = this.inbox.then(() => this.detach(link)).catch(console.error);
    });
    channel.addEventListener("message", event => {
      this.inbox = this.inbox.then(async () => {
        if (this.link === link) await this.message(link, event.data, guard);
      }).catch(() => channel.close());
    });
    if (channel.readyState === "open") hello();
    else channel.addEventListener("open", hello, {once:true});
  }

  async detach(link) {
    if (this.link === link) this.link = null;
    link.clipboard?.close();
    const row = link.out;
    if (row?.wait) row.wait.reject(new Error("连接已断开"));
    const incoming = link.in;
    if (incoming) {
      link.in = null;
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
    if (row.stopped || link.out !== row) throw new Error("已取消。");
    if (link !== this.link || link.channel.readyState !== "open") throw new Error("连接已断开。");
  }

  set(row, status, detail = "") {
    row.status = status;
    row.detail = detail;
    this.update(row);
  }

  queue(items) {
    const link = this.link;
    if (!link?.peer || link.channel.readyState !== "open") throw new Error("请先配对设备。");
    if (items.length + [...this.rows.values()].filter(r => r.dir === "out" && !["done","canceled","skipped"].includes(r.status)).length > 5000)
      throw new Error("发送队列最多 5000 个文件。");
    for (const {blob, kind = "file"} of items) {
      const cap = kind === "text" ? maxText : kind === "image" ? maxImage : maxFile;
      if (blob.size > cap || (kind !== "file" && !blob.size)) throw new Error("超出单项限制：文件 1 GiB、文本 1 MiB、图片 12 MiB。");
    }
    for (const {blob, kind = "file", name, relative} of items) {
      const id = crypto.randomUUID();
      const row = {id, dir:"out", peer:link.peer, kind, name:fileName(name ?? blob.name ?? "CampusLink"), size:blob.size, blob, relative, count:0};
      this.rows.set(id,row);
      this.set(row,"queued");
    }
    void this.pump();
  }

  async pump() {
    const link = this.link;
    if (!link?.peer || link.out || link.channel.readyState !== "open") return;
    const row = [...this.rows.values()].find(r => r.dir === "out" && r.peer === link.peer && r.status === "queued");
    if (!row) return;
    link.out = row;
    row.stopped = false;
    row.remoteError = null;
    try {
      if (!row.hash) {
        this.set(row,"hashing");
        row.hash = await hashBlob(row.blob, () => this.current(link,row));
      }
      this.current(link,row);
      this.set(row,"offered");
      let offset = await this.exchange(link, row, "ready", {type:"offer", id:row.id, kind:row.kind, name:row.name, size:row.size, hash:row.hash, retry:row.attempted === true, relative:link.paths ? row.relative : undefined});
      row.attempted = true;
      if (!Number.isSafeInteger(offset) || offset < 0 || offset > row.size) throw new Error("对方的续传偏移无效。");
      row.count = offset;
      row.started = performance.now();
      row.startCount = offset;
      this.set(row,"sending");
      while (offset < row.size) {
        const end = Math.min(row.size, offset + windowBytes);
        while (offset < end) {
          const data = await row.blob.slice(offset, Math.min(end,offset+packet)).arrayBuffer();
          this.current(link,row);
          this.send(link,data);
          offset += data.byteLength;
        }
        if (await this.exchange(link,row,"ack",{type:"checkpoint",id:row.id,count:end}) !== end) throw new Error("接收进度不一致。");
        row.count = end;
        this.update(row);
      }
      await this.exchange(link,row,"done",{type:"finish",id:row.id});
      this.set(row,"done");
      row.blob = null;
      const finished = [...this.rows.values()].filter(r => r.dir === "out" && ["done","canceled","skipped"].includes(r.status));
      if (finished.length > 200) { this.rows.delete(finished[0].id); this.update(); }
    } catch (e) {
      if (!row.stopped) {
        try { this.send(link,{type:"interrupt",id:row.id}); } catch {}
        if (e.remoteStatus === "skip") { this.set(row,"skipped",e.message); row.blob = null; }
        else {
          // The offer may have reached the receiver even if the first acknowledgement was lost.
          row.attempted = true;
          this.set(row,"interrupted",e.message);
        }
      }
    } finally {
      link.out = null;
      if (this.link === link) void this.pump();
    }
  }

  async exchange(link,row,expected,message) {
    this.current(link,row);
    const timeoutMs = expected === "ready" ? 120000 : expected === "done" ? 120000 : 25000;
    let timeout;
    try {
      return await new Promise((resolve,reject) => {
        row.wait = {expected,resolve,reject};
        timeout = setTimeout(() => reject(new Error("等待对方响应超时。")),timeoutMs);
        this.send(link,message);
      });
    } finally { clearTimeout(timeout); row.wait = null; }
  }

  async message(link, data, guard) {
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
      if (m.clipboard === 1 && this.clipboard)
        link.clipboard = new ClipboardLink(this.session,link.peer,value => this.send(link,value),this.clipboard.changed,
          row => this.clipboard.receive(link.clipboard,row));
      clearTimeout(guard);
      this.ready();
      this.update();
      void this.pump();
      return;
    }
    if (typeof m?.type === "string" && m.type.startsWith("clip-")) { link.clipboard?.control(m); return; }
    if (!m || !idPattern.test(m.id)) return;

    const out = link.out;
    if (m.id === out?.id) {
      if (m.type === out.wait?.expected) out.wait.resolve(m.count);
      if (["skip","interrupt","cancel"].includes(m.type)) {
        const error = new Error(m.type === "skip" ? "对方跳过了接收。" : m.type === "cancel" ? "对方取消了传输。" : "对方中断了接收。");
        error.remoteStatus = m.type === "interrupt" ? "retry" : "skip";
        out.remoteError = error;
        out.wait?.reject(error);
      }
    }

    if (m.type === "offer") {
      if (!validOffer(m) || link.in) { this.send(link,{type:"skip",id:m.id}); return; }
      let row = this.rows.get(m.id);
      if (row) {
        if (row.dir !== "in" || row.peer !== link.peer || row.name !== m.name || row.size !== m.size || row.hash !== m.hash || row.kind !== m.kind || row.relative !== (m.relative ?? undefined)) {
          this.send(link,{type:"skip",id:m.id}); return;
        }
        if (m.retry === true && row.status === "done") {
          link.in = row;
          this.send(link,{type:"ready",id:m.id,count:row.size});
          return;
        }
        if (m.retry !== true || row.status !== "interrupted") { this.send(link,{type:"skip",id:m.id}); return; }
      } else {
        const incoming = [...this.rows.values()].filter(r => r.dir === "in");
        if (incoming.length >= 400) {
          const finished = incoming.find(r => ["done","canceled","skipped"].includes(r.status));
          if (!finished) { this.send(link,{type:"skip",id:m.id}); return; }
          await this.discard(finished);
          this.rows.delete(finished.id);
        }
        row = {id:m.id, dir:"in", peer:link.peer, name:m.name, size:m.size, hash:m.hash, kind:m.kind,
          relative:m.relative ?? undefined,count:0};
        this.rows.set(row.id,row);
      }
      link.in = row;
      if (row.store || row.kind === "file" && this.commitFile && this.autoAccept) {
        row.status = "waiting";
        await this.accept(row);
      } else this.set(row,"waiting");
      return;
    }
    const row = link.in;
    if (row?.id !== m.id) return;
    if (m.type === "cancel" || m.type === "interrupt") {
      link.in = null;
      if (row.status === "done") return;
      if (m.type === "cancel") { await this.discard(row); this.set(row,"canceled","对方取消了传输。"); }
      else {
        try { await row.store?.seal(); } catch { await this.discard(row); }
        this.set(row,"interrupted");
      }
    }
    if (m.type === "checkpoint" && row.status === "receiving") {
      if (m.count !== row.count || m.count <= row.checkpoint) { await this.failReceive(link,row,"接收进度不一致。"); return; }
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
        if (blob.size !== row.size || await hashBlob(blob) !== row.hash) throw new Error("文件不完整或校验不符。");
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
    if (!link || link.in !== row || !["waiting","interrupted"].includes(row.status)) return;
    this.set(row,"opening");
    try {
      if (!row.store) {
        const used = [...this.rows.values()].reduce((sum,r) => sum + (r.store?.memory ? r.size : 0), 0);
        row.store = await this.store(row.id,row.size,Math.max(0,maxMemory-used));
      }
      await row.store.open(row.count);
      row.checkpoint = row.count;
      row.started = performance.now();
      row.startCount = row.count;
      this.set(row,"receiving");
      this.send(link,{type:"ready",id:row.id,count:row.count});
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

  act(fn) { this.inbox = this.inbox.then(fn).catch(console.error); }

  cancel(row, skip = false) {
    if (row.dir === "out") {
      if (!["queued","hashing","offered","sending","interrupted"].includes(row.status)) return;
      row.stopped = true;
      row.wait?.reject(new Error("已取消。"));
      if (this.link?.peer === row.peer) {
        try { this.send(this.link,{type:"cancel",id:row.id}); } catch {}
      }
      this.set(row,"canceled");
      return;
    }
    this.act(async () => {
      if (!["waiting","receiving","interrupted"].includes(row.status)) return;
      const link = this.link;
      if (link?.in === row || this.link?.peer === row.peer) {
        if (link.in === row) link.in = null;
        try { this.send(link,{type:skip ? "skip" : "cancel",id:row.id}); } catch {}
      }
      await this.discard(row);
      this.set(row,skip ? "skipped" : "canceled");
    });
  }

  retry(row) {
    if (row.dir !== "out" || row.status !== "interrupted" || row.peer !== this.link?.peer) return;
    this.set(row,"queued");
    void this.pump();
  }

  clear() {
    this.act(async () => {
      for (const [id,r] of this.rows) {
        if (!["done","canceled","skipped"].includes(r.status)) continue;
        await this.discard(r);
        this.rows.delete(id);
      }
      this.update();
    });
  }
}
