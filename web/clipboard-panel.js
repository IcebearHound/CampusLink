import { clipValid } from "./clipboard-link.js";
import { confirmationBytes, isPrivatePairingText, maxClipboard } from "./protocol.js";
import { icon } from "./icons.js";
import { confirmAction } from "./confirm.js";
import { toast } from "./ui.js";

const same = (a,b) => a === b || !!(a && b && a.kind === b.kind && a.bytes.length === b.bytes.length &&
  a.bytes.every((byte,i) => byte === b.bytes[i]));
const decoder = new TextDecoder("utf-8",{fatal:true});
const date = new Intl.DateTimeFormat("zh-CN",{year:"numeric",month:"2-digit",day:"2-digit",hour:"2-digit",minute:"2-digit",second:"2-digit"});
const element = (tag, value) => Object.assign(document.createElement(tag),{textContent:value});
const clipboardImage = bytes => new Blob([bytes],{type:"image/png"});

function validate(row) {
  if (!clipValid(row.kind,row.bytes.length)) return false;
  if (row.kind === "text") {
    try { return !isPrivatePairingText(decoder.decode(row.bytes)); } catch { return false; }
  }
  if (row.bytes.length < 24 || [137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82].some((v,i) => row.bytes[i] !== v)) return false;
  const view = new DataView(row.bytes.buffer,row.bytes.byteOffset,row.bytes.byteLength);
  const pixels = view.getUint32(16) * view.getUint32(20);
  return pixels > 0 && pixels <= 16_000_000;
}

export function clipboardPanel(link, peerName, sendLarge, peerCount) {
  const $ = id => document.getElementById(id);
  let active, last, pending, largeReady = false, initialized = false, canRead = false, reading = false, writing = false;
  let warning = "", generation = 0, writeVersion = 0, offer;
  const consentDialog = $("clip-consent");
  const rows = [], urls = new Set();
  const masking = () => $("hide-previews").checked;
  const recording = () => $("keep-clipboard").checked;
  const focused = () => document.visibilityState === "visible" && document.hasFocus();

  const update = () => {
    const live = link();
    if (active !== (live?.active ? live : null)) {
      active = live?.active ? live : null;
      generation++;
      pending = last = null;
      largeReady = initialized = false;
      warning = "";
    }
    $("clip-toggle").disabled = !live;
    $("clip-toggle-label").textContent = live?.enabled ? (active ? "解除绑定" : "取消请求") : "请求绑定";
    $("clip-toggle").querySelector("use").setAttribute("href", live?.enabled ? "#i-close" : "#i-link");
    const unavailable = peerCount() > 1 ? "当前组有多台设备在线。仅连接一台设备时可绑定。"
      : peerCount() ? "对方的版本不支持绑定剪贴板。" : "配对后，经双方同意可同步新复制的文本和图片。";
    const status = warning || (!live ? unavailable
      : live.declined ? "对方拒绝了绑定请求。"
      : !live.enabled ? "与「" + peerName() + "」未绑定，暂不读取剪贴板。"
      : !active ? "等待对方同意。暂未共享剪贴板。"
      : canRead && initialized ? "已绑定 · 页面在前台时自动同步"
      : canRead ? "已绑定 · 正在准备浏览器剪贴板"
      : "已绑定 · 浏览器未开放自动读取，可在下面粘贴新内容。");
    if ($("clip-status").textContent !== status) $("clip-status").textContent = status;
    $("clip-input").hidden = !active || canRead;
    $("clip-send-large").hidden = !active || !largeReady;
    $("clip-apply").hidden = !pending || !active?.canApply(pending.rev);
    const request = live?.incomingRequest;
    if (!request) {
      offer = null;
      if (consentDialog.open) consentDialog.close();
    } else if (offer?.live !== live || offer.request !== request) {
      offer = {live,request};
      $("clip-consent-message").textContent =
        "「" + (peerName() || "对方设备") + "」请求绑定剪贴板。同意后，两端新复制的文本和图片会自动同步，任一方都可解除。";
      if (!consentDialog.open) consentDialog.showModal();
    }
  };

  function filterRecords() {
    const term = $("clip-search").value.trim().toLowerCase();
    let visible = 0;
    for (const entry of $("clip-records").children) {
      entry.hidden = !!term && !entry.querySelector(".clip-meta").textContent.toLowerCase().includes(term) &&
        (masking() || !entry.querySelector("details").textContent.toLowerCase().includes(term));
      if (!entry.hidden) visible++;
    }
    $("clip-empty").hidden = visible > 0 || (!rows.length && !recording());
    $("clip-empty").textContent = rows.length ? "没有匹配的剪贴板记录。" : "还没有记录。";
  }
  $("clip-search").addEventListener("input",filterRecords);
  function preview(row,details) {
    const masked = masking();
    const summary = element("summary",masked ? "预览已隐藏 · 点击查看" :
      row.kind === "text" ? decoder.decode(row.bytes).slice(0,160) : "PNG 图片");
    details.append(summary);
    let url;
    function show() {
      if (row.kind === "text") details.append(element("pre",decoder.decode(row.bytes)));
      else {
        const img = document.createElement("img");
        img.src = url = URL.createObjectURL(clipboardImage(row.bytes));
        urls.add(url);
        img.alt = "剪贴板图片";
        img.loading = "lazy";
        details.append(img);
      }
    }
    if (!masked) { show(); return; }
    // A closed masked item has neither searchable content nor an image URL.
    details.ontoggle = ()=>{
      if (!details.isConnected) return;
      details.replaceChildren(summary);
      if (url) { URL.revokeObjectURL(url); urls.delete(url); url = null; }
      summary.textContent = details.open ? "收起预览" : "预览已隐藏 · 点击查看";
      if (details.open) show();
    };
  }
  const paint = () => {
    const list = $("clip-records");
    list.replaceChildren();
    for (const url of urls) URL.revokeObjectURL(url);
    urls.clear();
    $("clip-clear").disabled = rows.length === 0;
    $("clip-search-field").hidden = !rows.length;
    if (!rows.length) $("clip-search").value = "";
    for (const row of rows) {
      const entry = document.createElement("li"), details = document.createElement("details");
      const time = element("time",date.format(row.at));
      time.dateTime = new Date(row.at).toISOString();
      const meta = element("p",(row.kind === "text" ? "文本" : "图片") + " · " + row.source + " · ");
      meta.append(time);
      meta.className = "clip-meta";
      const copy = element("button","复制"), remove = element("button","删除");
      copy.prepend(icon("copy"));
      remove.prepend(icon("trash"));
      copy.className = remove.className = "flat";
      copy.onclick = () => void apply(row);
      remove.onclick = () => { rows.splice(rows.indexOf(row),1); paint(); };
      const actions = document.createElement("div");
      actions.className = "actions";
      actions.append(copy,remove);
      preview(row,details);
      entry.append(meta,details,actions);
      list.append(entry);
    }
    filterRecords();
  };
  function privacy() {
    const action = (id,active,title,glyph)=>{
      $(id).dataset.active = String(active);
      $(id).querySelector("span").textContent = title;
      $(id).querySelector("use").setAttribute("href","#i-"+glyph);
    };
    action("clip-privacy",masking(),masking() ? "显示预览" : "隐藏预览",masking() ? "eye" : "eye-off");
    action("clip-pause",!recording(),recording() ? "暂停记录" : "恢复记录",recording() ? "pause" : "play");
    $("clip-privacy-note").textContent = recording() ? "记录只在本页保留，刷新或关闭后清空。" : "已暂停记录，不影响同步。恢复后只记录新内容。";
    $("clip-search").placeholder = masking() ? "搜索类型、时间或来源" : "搜索文本或来源";
    $("clip-search").value = "";
    paint();
  }
  function record(row, source) {
    if (!recording()) return;
    if (rows[0]?.source === source && same(rows[0],row)) rows.shift();
    rows.unshift({...row,at:Date.now(),source});
    let bytes = rows.reduce((sum,r) => sum+r.bytes.length,0);
    while (rows.length > 30 || bytes > 32 * 1024 * 1024) bytes -= rows.pop().bytes.length;
    paint();
  }

  async function clipboardRow(kind,blob) {
    if (!clipValid(kind,blob.size)) return blob.size > confirmationBytes ? {kind,blob} : null;
    return {kind,bytes:new Uint8Array(await blob.arrayBuffer())};
  }
  async function sample() {
    if (!navigator.clipboard.read)
      return clipboardRow("text", new Blob([await navigator.clipboard.readText()]));

    const items = await navigator.clipboard.read();
    for (const kind of ["text","image"]) {
      const type = kind === "text" ? "text/plain" : "image/png";
      const item = items.find(i => i.types.includes(type));
      if (!item) continue;
      const blob = await item.getType(type);
      return clipboardRow(kind,blob);
    }
    return null;
  }

  function publish(row,manual = false) {
    if (!active) return;
    if (!validate(row)) {
      if (manual) {
        warning = row.kind === "text" ? "配对码和邀请链接不会通过剪贴板同步。" : "无法同步此图片，请改用文件传输。";
        update();
      }
      return;
    }
    active.publish(row.kind,row.bytes);
    if (pending && !active.canApply(pending.rev)) pending = null;
    warning = "";
    record(row,"本机 · 浏览器");
    update();
  }

  async function apply(row, remote = false) {
    if (writing || remote && !active?.canApply(row.rev)) return;
    const version = generation;
    writing = true;
    writeVersion++;
    try {
      if (row.kind === "text") await navigator.clipboard.writeText(decoder.decode(row.bytes));
      else await navigator.clipboard.write([new ClipboardItem({"image/png":clipboardImage(row.bytes)})]);
      if (version !== generation) return;
      last = row;
      initialized = true;
      if (remote && pending === row) pending = null;
      // Browsers can re-encode PNG on clipboard write; use its canonical readback as the echo baseline.
      if (canRead && row.kind === "image") {
        try {
          const written = await sample();
          if (generation === version && written?.kind === "image") last = written;
        } catch {}
      }
      if (version === generation) {
        warning = "";
        if (!remote) toast("已复制到系统剪贴板。");
      }
    } catch {
      if (version === generation) warning = remote ? "浏览器阻止了自动写入，请点击「复制最新内容」。" : "浏览器未允许复制。";
    } finally { writing = false; update(); }
  }
  async function poll() {
    if (!active || !focused() || reading || writing) return;
    if (pending && active.canApply(pending.rev) && !warning) { await apply(pending,true); return; }
    if (!canRead) return;
    const version = generation;
    const write = writeVersion;
    reading = true;
    try {
      const row = await sample();
      if (version !== generation || write !== writeVersion || !focused()) return;
      const previous = last;
      last = row;
      largeReady = !!row?.blob;
      if (initialized && row?.bytes && (!previous?.bytes || !same(previous,row))) publish(row);
      initialized = true;
    } catch {
      if (version === generation && focused()) canRead = false;
    } finally { reading = false; update(); }
  }

  async function enableRead(live) {
    const token = live.local;
    let granted = false;
    try {
      const permission = await navigator.permissions.query({name:"clipboard-read"});
      if (permission.state !== "denied" && navigator.clipboard && link() === live && live.local === token) {
        // This read obtains browser permission; the first active poll establishes the baseline.
        await sample();
        granted = true;
      }
    } catch {}
    if (link() !== live || live.local !== token) return;
    canRead = granted;
    update();
    void poll();
  }
  $("clip-toggle").onclick = () => {
    const live = link();
    if (!live) return;
    if (live.enabled) { live.enable(false); return; }
    canRead = false;
    live.enable(true);
    void enableRead(live);
  };
  function respond(allow) {
    if (!offer || offer.live !== link() || offer.live.incomingRequest !== offer.request) return;
    const {live,request} = offer;
    canRead = false;
    live.respond(request,allow);
    if (allow) void enableRead(live);
  }
  $("clip-accept").onclick = () => respond(true);
  $("clip-decline").onclick = () => respond(false);
  consentDialog.addEventListener("cancel", e => { e.preventDefault(); respond(false); });
  async function offerLarge(row, version) {
    if (row.blob.size > maxClipboard) { warning = "大剪贴板单项最多 256 MiB，未发送。"; update(); return; }
    if (row.kind === "text" && isPrivatePairingText(await row.blob.text())) {
      if (version === generation) { warning = "配对邀请不会通过剪贴板发送。"; update(); }
      return;
    }
    if (version !== generation || !active) return;
    try { sendLarge(row.kind,row.blob); warning = "接收请求已加入传输记录。"; }
    catch (e) { warning = e.message; }
    update();
  }
  $("clip-send-large").onclick = async () => {
    const version = generation;
    try {
      const row = await sample();
      if (row?.blob && version === generation) await offerLarge(row,version);
    } catch { warning = "未能读取剪贴板，请重试。"; update(); }
  };
  $("clip-input").addEventListener("paste",async e => {
    if (!active || !e.clipboardData) return;
    e.preventDefault();
    const version = generation;
    const files = [...e.clipboardData.files];
    const image = files.find(f => f.type === "image/png");
    const row = image ? await clipboardRow("image",image)
      : files.length ? null : await clipboardRow("text",new Blob([e.clipboardData.getData("text/plain")]));
    if (version !== generation) return;
    if (!row) {
      warning = "此内容无法直接同步。请粘贴 1 MiB 以内的文本、12 MiB 以内的 PNG，或改用文件传输。";
      update();
      return;
    }
    if (row.blob) await offerLarge(row,version);
    else publish(row,true);
  });
  $("clip-apply").onclick = () => { if (pending) void apply(pending,true); };
  $("clip-clear").onclick = async e => {
    const confirmed = new Set(rows);
    if (!await confirmAction("清空剪贴板记录？", "清空当前页面的剪贴板记录。系统剪贴板不受影响。", "清空记录",e.currentTarget)) return;
    for (let i=rows.length-1;i>=0;i--) if (confirmed.has(rows[i])) rows.splice(i,1);
    paint();
  };
  window.addEventListener("focus",() => { warning = ""; void poll(); });
  document.addEventListener("visibilitychange",() => {
    if (document.hidden && masking()) paint();
    void poll();
  });
  setInterval(() => void poll(),700);
  privacy();
  update();
  return {
    privacy,
    changed() { update(); void poll(); },
    receive(live,row) {
      if (live !== active || !live.canApply(row.rev) || !validate(row)) return;
      pending = row;
      warning = "";
      record(row,"对方 · " + (peerName() || "连接设备"));
      update();
      void poll();
    }
  };
}
