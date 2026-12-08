import qrcode from "qrcode-generator";
import { Pairing } from "./pairing.js";
import { cleanName, codePattern, packFolder, pairingTarget, parseInvite } from "./protocol.js";
import { bytes, Transfers } from "./transfers.js";

const $ = id => document.getElementById(id);
const hidden = (id, value) => { $(id).hidden = value; };
const text = (id, value) => { $(id).textContent = value; };
const desktop = window.chrome?.webview;
const tellDesktop = message => desktop?.postMessage("campuslink:" + message);
if (desktop) document.documentElement.dataset.embedded = "true";
let connected = false, ticketLink = "", clipboardFiles = [], folderBusy = false;
const status = (value, on = false) => { text("connection",value); $("connection").dataset.on = on; };
const error = message => { text("pair-error",message); hidden("pair-error",!message); };
const targetHint = message => { text("target-hint",message); hidden("target-hint",!message); };
const note = message => text("notice",message);
const clipboardState = () => {
  $("send-clip").disabled = !connected || !(clipboardFiles.length || $("clipboard").value.length);
  hidden("clipboard-stage", !clipboardFiles.length);
  hidden("clear-clip", !clipboardFiles.length && !$("clipboard").value.length);
  text("clipboard-stage", clipboardFiles.map(f => f.name || "剪贴板图片").join("、"));
};
const workState = () => {
  $("choose-files").disabled = !connected;
  $("choose-folder").disabled = !connected || folderBusy || !("webkitdirectory" in $("folders"));
  clipboardState();
};
const pairLive = message => {
  tellDesktop("active");
  error("");
  status("配对中");
  hidden("pair-form",true); hidden("pair-live",false);
  hidden("manual",true); hidden("ticket",true); hidden("ticket-link-field",true); hidden("approval",true);
  $("ticket-link").value = "";
  text("pair-message",message);
  text("stop","取消配对");
};

const pairing = new Pairing({
  live:pairLive,
  reset(message, wasConnected) {
    tellDesktop("idle");
    connected = false;
    status("未连接");
    hidden("pair-form",false); hidden("pair-live",true);
    $("manual-output").value = $("manual-input").value = "";
    $("ticket-link").value = "";
    ticketLink = "";
    error(message);
    if (wasConnected && !message) note("已断开。重新配对后可继续未完成的传输。");
    workState();
    paint();
  },
  ticket(code, link) {
    pairLive("配对码 5 分钟内有效。");
    ticketLink = link;
    $("ticket-link").value = link;
    text("ticket-code",code);
    const qr = qrcode(0,"M");
    qr.addData(link); qr.make();
    $("qr").src = qr.createDataURL(4,16);
    hidden("ticket",false);
  },
  approve(name) {
    pairLive("「" + name + "」请求连接。确认是你认识的设备后再允许。");
    hidden("approval",false);
  },
  manual(mode, link, name) {
    const host = mode === "manual-host";
    pairLive(host ? "把邀请链接发给对方，再在这里接收对方的应答。也可以直接粘贴对方的邀请。" : "已接收「" + name + "」的邀请。把应答链接发回对方。");
    $("manual-output").value = link;
    text("manual-output-label",host ? "本机的邀请链接" : "本机的应答链接");
    text("manual-input-label","对方的邀请或应答链接");
    hidden("manual",false); hidden("manual-form",!host);
    if (host) $("manual-input").focus();
  },
  connected(name) {
    connected = true;
    status("已直连",true);
    hidden("approval",true); hidden("ticket",true); hidden("ticket-link-field",true); hidden("manual",true);
    $("ticket-link").value = "";
    $("manual-output").value = $("manual-input").value = "";
    ticketLink = "";
    text("pair-message","已与「" + (name || "对方设备") + "」建立加密直连。");
    text("stop","断开连接");
    workState();
    note("");
    paint();
  },
  path(family) {
    status(family ? family + " 直连" : "已直连", true);
  }
}, channel => transfers.attach(channel));

const transfers = new Transfers(paint, () => pairing.markConnected());
const rows = new Map();
const names = {
  queued:"排队中",hashing:"正在校验源文件",offered:"等待对方接收",waiting:"等待你接收",opening:"准备接收",
  sending:"发送中",receiving:"接收中",checking:"正在校验",interrupted:"已中断",done:"已完成",canceled:"已取消",skipped:"已跳过"
};

function addButton(parent,label,fn,primary = false) {
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = label;
  if (primary) button.className = "primary";
  button.addEventListener("click",fn);
  parent.append(button);
}
function addLink(parent,row) {
  const link = document.createElement("a");
  link.className = "action-link";
  link.textContent = "保存文件";
  link.href = row.url;
  link.download = row.name;
  parent.append(link);
  if (!desktop) {
    const help = document.createElement("a");
    help.className = "text-link save-help";
    help.textContent = "用桌面 App 接收";
    help.href = "#desktop-app";
    parent.append(help);
  }
}
function paint() {
  for (const [id, ui] of rows) {
    if (transfers.rows.has(id)) continue;
    if (ui.url) URL.revokeObjectURL(ui.url);
    ui.li.remove();
    rows.delete(id);
  }
  for (const row of [...transfers.rows.values()].reverse()) {
    let ui = rows.get(row.id);
    if (!ui) {
      const li = document.createElement("li"), body = document.createElement("div"), title = document.createElement("strong"),
        sub = document.createElement("p"), actions = document.createElement("div"), progress = document.createElement("progress");
      li.className = "transfer"; actions.className = "actions";
      title.textContent = row.name;
      progress.setAttribute("aria-label",row.name + " 的传输进度");
      body.append(title,sub); li.append(body,actions,progress);
      $("transfers").prepend(li);
      rows.set(row.id,ui = {li,body,sub,actions,progress});
    }
    const time = row.started ? (performance.now()-row.started)/1000 : 0;
    const speed = time > .3 ? (row.count-row.startCount)/time : 0;
    const info = ["sending","receiving"].includes(row.status) && speed > 0 ?
      " · " + bytes(speed) + "/s · 约 " + Math.ceil((row.size-row.count)/speed) + " 秒" : "";
    ui.sub.textContent = (row.dir === "in" ? "接收" : "发送") + " · " + names[row.status] + " · " +
      (row.count > 0 && row.count < row.size ? bytes(row.count) + " / " : "") + bytes(row.size) + info + (row.detail ? " · " + row.detail : "");
    ui.progress.max = Math.max(1,row.size);
    ui.progress.value = row.status === "done" ? ui.progress.max : row.count;
    ui.progress.hidden = !["sending","receiving","checking","interrupted"].includes(row.status);
    const current = connected && row.peer === transfers.link?.peer;
    const key = row.status + current;
    if (ui.key === key) continue;
    ui.key = key;
    ui.actions.replaceChildren();
    if (row.dir === "in" && row.status === "waiting") {
      addButton(ui.actions,"接收",() => transfers.act(() => transfers.accept(row)),true);
      addButton(ui.actions,"跳过",() => transfers.cancel(row,true));
    }
    if (row.dir === "out" && row.status === "interrupted" && current)
      addButton(ui.actions,"继续 / 重试",() => transfers.retry(row),true);
    if (["queued","hashing","offered","sending","receiving","interrupted"].includes(row.status))
      addButton(ui.actions,row.status === "interrupted" ? "放弃" : "取消",() => transfers.cancel(row));
    if (row.dir !== "in" || row.status !== "done") continue;
    if (row.kind === "text") {
      if (!ui.preview) {
        ui.preview = document.createElement("pre");
        ui.preview.tabIndex = 0;
        ui.preview.textContent = row.text;
        ui.body.append(ui.preview);
      }
      addButton(ui.actions,"复制文本",() => copy(row.text,ui.preview));
    } else {
      if (!ui.url) ui.url = URL.createObjectURL(row.blob); // Generic byte stream: no active content preview.
      row.url = ui.url;
      addLink(ui.actions,row);
      if (row.kind === "image" && navigator.clipboard?.write && window.ClipboardItem)
        addButton(ui.actions,"复制图片",() => copyImage(row.blob));
    }
  }
  hidden("empty",transfers.rows.size !== 0);
  hidden("incoming-link",![...transfers.rows.values()].some(r => r.status === "waiting"));
  hidden("clear-history",![...transfers.rows.values()].some(r => ["done","canceled","skipped"].includes(r.status)));
}

async function copy(value, field) {
  try { await navigator.clipboard.writeText(value); note("已复制。"); }
  catch {
    if (field?.select) {
      if (field.id === "ticket-link") hidden("ticket-link-field",false);
      field.focus(); field.select();
    }
    else if (field) {
      const selection = window.getSelection();
      if (selection) { const range = document.createRange(); range.selectNodeContents(field); selection.removeAllRanges(); selection.addRange(range); }
    }
    note("浏览器未允许自动复制。请选中文字后手动复制。");
  }
}
async function copyImage(blob) {
  try { await navigator.clipboard.write([new ClipboardItem({"image/png":new Blob([blob],{type:"image/png"})})]); note("已复制图片。"); }
  catch { note("浏览器未允许复制图片，可先保存文件。"); }
}

const handle = (id,fn,event = "click",postError = error) => $(id).addEventListener(event, async e => {
  try { await fn(e); } catch (err) { postError(err.message); }
});
let savedName;
try { savedName = localStorage.getItem("campuslink.name"); } catch {}
$("name").value = savedName || (navigator.userAgent.includes("Android") ? "Android 设备" :
  /iPhone|iPad/.test(navigator.userAgent) ? "Apple 移动设备" : "我的设备");

const deviceName = () => {
  const name = cleanName($("name").value) || "我的设备";
  try { localStorage.setItem("campuslink.name",name); } catch {}
  return name;
};
handle("create",() => pairing.cloud("host",deviceName()));
handle("join",() => {
  const target = pairingTarget($("code").value,location.href);
  if (target.code) return pairing.cloud("join",deviceName(),target.code);
  if (target.invite.type === "answer") throw new Error("请把此应答链接粘贴回创建邀请的工作台。");
  return pairing.manual(deviceName(),target.invite);
});
$("code").addEventListener("keydown",e => { if (e.key === "Enter") $("join").click(); });
$("code").addEventListener("input",() => targetHint(""));
handle("approve",() => pairing.decide(true));
handle("deny",() => pairing.decide(false));
handle("stop",() => pairing.stop());
handle("manual-open",() => pairing.manual(deviceName()));
handle("manual-form",e => { e.preventDefault(); return pairing.apply(deviceName(),$("manual-input").value); },"submit");
handle("copy-ticket",() => copy(ticketLink,$("ticket-link")), "click", note);
handle("copy-manual",() => copy($("manual-output").value,$("manual-output")), "click", note);

function sendFiles(files) {
  if (files.length) { transfers.queue(files.map(blob => ({blob}))); note(""); }
}
handle("choose-files",() => $("files").click());
handle("choose-folder",() => $("folders").click());
handle("files",e => { const files = [...e.target.files]; e.target.value = ""; sendFiles(files); },"change",note);
handle("folders",async e => {
  const files = [...e.target.files];
  e.target.value = "";
  if (!files.length) return;
  const peer = transfers.link?.peer;
  folderBusy = true; workState(); note("正在打包文件夹…");
  try {
    const zip = await packFolder(files);
    if (!connected || transfers.link.peer !== peer) throw new Error("配对已改变，文件夹未发送。");
    sendFiles([zip]);
  } finally { folderBusy = false; workState(); }
},"change",note);
$("drop").addEventListener("dragover",e => {
  if (!e.dataTransfer.types.includes("Files")) return;
  e.preventDefault(); e.dataTransfer.dropEffect = connected ? "copy" : "none"; $("drop").dataset.over = connected;
});
$("drop").addEventListener("dragleave",() => { $("drop").dataset.over = false; });
handle("drop",e => {
  if (!e.dataTransfer.types.includes("Files")) return;
  e.preventDefault(); $("drop").dataset.over = false;
  if ([...e.dataTransfer.items].some(item => item.webkitGetAsEntry?.()?.isDirectory)) throw new Error("请选择「选择文件夹」发送目录。");
  sendFiles([...e.dataTransfer.files]);
},"drop",note);
window.addEventListener("dragover",e => { if (e.dataTransfer.types.includes("Files")) e.preventDefault(); });
window.addEventListener("drop",e => { if (e.dataTransfer.types.includes("Files")) e.preventDefault(); });

$("clipboard").addEventListener("paste",e => {
  const files = [...(e.clipboardData?.files ?? [])];
  if (!files.length) return;
  e.preventDefault();
  clipboardFiles = files;
  $("clipboard").value = "";
  clipboardState();
});
$("clipboard").addEventListener("input",() => { clipboardFiles = []; clipboardState(); });
const clearClip = () => { clipboardFiles = []; $("clipboard").value = ""; clipboardState(); };
handle("clear-clip",clearClip);
handle("clipboard-form",e => {
  e.preventDefault();
  if (clipboardFiles.length) {
    transfers.queue(clipboardFiles.map(blob => ({
      blob, kind:blob.type === "image/png" ? "image" : "file", name:blob.name || "剪贴板.png"
    })));
  } else if ($("clipboard").value) transfers.queue([{blob:new Blob([$("clipboard").value]),name:"剪贴板文本",kind:"text"}]);
  clearClip();
  note("");
},"submit",note);
handle("clear-history",() => transfers.clear());

function receiveInvite(url) {
  const hash = url.hash.slice(1);
  const invite = hash.startsWith("invite=") ? parseInvite(url.href) : null;
  if (invite?.type === "answer" && pairing.active?.mode === "manual-host" && pairing.active.id === invite.id) {
    $("manual-input").value = url.href;
    error("");
    $("manual-apply").focus();
    return;
  }
  if (pairing.active) { error("请先结束当前配对或连接，再使用新的邀请。"); return; }
  if (hash.startsWith("code=") && codePattern.test(hash.slice(5))) {
    targetHint("");
    $("code").value = hash.slice(5);
    error("");
    $("join").focus();
  } else if (invite?.type === "offer") {
    $("code").value = url.href;
    targetHint("收到「" + invite.name + "」的邀请。确认来源后点击加入。");
    error("");
    $("join").focus();
  } else error(invite?.type === "answer" ? "请把此应答链接粘贴回创建邀请的工作台。" : "邀请无效或已过期。");
}
function readFragment() {
  if (!/^#(?:code|invite)=/.test(location.hash)) return;
  receiveInvite(new URL(location.href));
  history.replaceState(null,"",location.pathname + location.search);
}
desktop?.addEventListener("message", event => {
  const data = event.data;
  if (data?.type !== "campuslink:invite" || typeof data.url !== "string" || data.url.length > 46000) return;
  try {
    const url = new URL(data.url);
    if (url.origin === "https://icebearhound.github.io" && url.pathname === "/CampusLink/" &&
        !url.search && /^#(?:code|invite)=/.test(url.hash)) receiveInvite(url);
  } catch { error("请粘贴完整的 CampusLink 网页配对链接。"); }
});
window.addEventListener("hashchange",readFragment);
readFragment();
workState();
tellDesktop("ready");
if ("serviceWorker" in navigator) void navigator.serviceWorker.register("./sw.js").catch(() => {});
