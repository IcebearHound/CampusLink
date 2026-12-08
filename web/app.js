import qrcode from "qrcode-generator";
import { setupWebInstall } from "./install.js";
import { icon } from "./icons.js";
import { Pairing } from "./pairing.js";
import { cleanName, codePattern, packFolder, pairingTarget, parseInvite } from "./protocol.js";
import { bytes, Transfers } from "./transfers.js";
import { clipboardPanel } from "./clipboard-panel.js";

const $ = id => document.getElementById(id);
const hidden = (id, value) => { $(id).hidden = value; };
const text = (id, value) => { $(id).textContent = value; };
const desktop = window.chrome?.webview;
const tellDesktop = message => desktop?.postMessage("campuslink:" + message);
if (desktop) document.documentElement.dataset.embedded = "true";
else setupWebInstall();
let connected = false, ticketLink = "", folderBusy = false, clipboardPeer = "", transfers;
const status = (value, on = false) => { text("connection",value); $("connection").dataset.on = on; };
const error = message => {
  const id = $("pair-dialog").open ? "dialog-error" : "pair-error";
  text(id,message); hidden(id,!message);
};
const targetHint = message => { text("target-hint",message); hidden("target-hint",!message); };
const note = message => text("notice",message);
const clipboard = clipboardPanel(() => connected ? transfers?.link?.clipboard : null,() => clipboardPeer);
const workState = () => {
  $("choose-files").disabled = !connected;
  $("choose-folder").disabled = !connected || folderBusy || !("webkitdirectory" in $("folders"));
  clipboard.changed();
};
const dialog = $("pair-dialog");
let scene = "", ticketTimer, opener;
let offlineAttempt = false;
const dialogParts = ["join-form","ticket","ticket-link-field","approval","manual","disconnect-actions","failure-actions","pair-progress","dialog-foot","cloud-alternative"];
const feedback = message => text("pair-feedback",message);
function renderPair(next, title, message, icon, parts = []) {
  const changed = scene !== next;
  scene = next;
  for (const id of dialogParts) hidden(id,!parts.includes(id));
  if (next !== "ticket") {
    clearInterval(ticketTimer);
    $("qr").removeAttribute("src");
    $("ticket-link").value = "";
  }
  if (next !== "offline-host" && next !== "offline-guest") {
    $("manual-output").value = $("manual-input").value = "";
    hidden("manual-output",true);
  }
  hidden("pair-error",true);
  hidden("dialog-error",true);
  text("pair-title", title);
  text("pair-message", message);
  $("pair-icon").setAttribute("href","#i-" + icon);
  error("");
  if (changed) feedback("");
  if (!dialog.open) {
    opener = document.activeElement;
    dialog.showModal();
  }
  if (changed) (next === "join" ? $("code") : $("pair-title")).focus();
}
function closePair() {
  clearInterval(ticketTimer);
  scene = "";
  $("code").value = $("manual-output").value = $("manual-input").value = $("ticket-link").value = "";
  $("qr").removeAttribute("src");
  targetHint("");
  if (dialog.open) dialog.close();
  if (opener?.getClientRects().length) opener.focus();
  opener = undefined;
}
function pairLive(message,canSwitchOffline = false) {
  tellDesktop("active");
  status("配对中");
  const parts = ["pair-progress","dialog-foot"];
  if (canSwitchOffline) parts.push("cloud-alternative");
  renderPair("waiting","正在配对",message,"transfer",parts);
}
function openJoin(value = "", hint = "") {
  $("code").value = value;
  targetHint(hint);
  renderPair("join","加入配对","输入另一台设备上的配对码，或粘贴对方发来的链接。","enter",["join-form"]);
}
const pairing = new Pairing({
  live: pairLive,
  reset(message, wasConnected) {
    tellDesktop("idle");
    connected = false;
    clipboardPeer = "";
    status("未连接");
    hidden("pair-form",false);
    hidden("connected-pair",true);
    ticketLink = "";
    if (message && dialog.open && !wasConnected) {
      renderPair("failure","配对未完成",message,"alert",["failure-actions"]);
      hidden("try-offline",offlineAttempt);
    } else {
      closePair();
      error(message);
      if (wasConnected && !message) note("已断开。重新配对后可继续未完成的传输。");
    }
    workState();
    paint();
  },
  ticket(code, link, expires) {
    renderPair("ticket","邀请另一台设备","让对方用手机相机扫码，或在 CampusLink 中输入配对码。","qr",["ticket","dialog-foot"]);
    ticketLink = link;
    text("ticket-code",code);
    const qr = qrcode(0,"M");
    qr.addData(link); qr.make();
    $("qr").src = qr.createDataURL(4,16);
    const tick = () => {
      const left = Math.max(0,Math.ceil((expires-Date.now())/1000));
      text("ticket-time", left ? "剩余 " + Math.floor(left/60) + ":" + String(left%60).padStart(2,"0") : "已到期");
    };
    clearInterval(ticketTimer);
    tick();
    ticketTimer = setInterval(tick,1000);
  },
  approve(name) {
    if (scene === "approve") return;
    renderPair("approve","允许此设备连接？","「" + (name || "对方设备") + "」请求连接。只允许你认识的设备。","lock",["approval","dialog-foot"]);
  },
  manual(mode, link, name) {
    const host = mode === "manual-host";
    renderPair(host ? "offline-host" : "offline-guest",host ? "离线配对" : "发送离线应答",
      host ? "无需配对服务。交换邀请和应答即可直连，链接 5 分钟内有效。" : "来自「" + name + "」的邀请。保持此弹窗打开，等待直连。",
      "link",["manual","dialog-foot"]);
    $("manual-output").value = link;
    hidden("manual-output",true);
    hidden("manual-form",!host);
    text("manual-number",host ? "1" : "2");
    text("manual-output-label",host ? "把邀请发给对方" : "把应答发回对方");
    text("manual-output-help",host ? "请对方在 CampusLink 中打开邀请，并把应答发回来。" : "请对方把应答粘贴到原来的离线配对弹窗。");
    text("copy-manual-label",host ? "复制邀请链接" : "复制应答链接");
  },
  connected(name) {
    connected = true;
    clipboardPeer = name || "";
    status("已直连",true);
    hidden("pair-form",true);
    hidden("connected-pair",false);
    text("peer-name",name || "对方设备");
    ticketLink = "";
    closePair();
    $("stop").focus();
    workState();
    note("");
    paint();
  },
  path(family) {
    status(family ? family + " 直连" : "已直连", true);
  }
}, channel => transfers.attach(channel));

transfers = new Transfers(paint, () => pairing.markConnected(), undefined, clipboard);
const rows = new Map();
const names = {
  queued:"排队中",hashing:"正在校验源文件",offered:"等待对方接收",waiting:"等待你接收",opening:"准备接收",
  sending:"发送中",receiving:"接收中",checking:"正在校验",interrupted:"已中断",done:"已完成",canceled:"已取消",skipped:"已跳过"
};

function addButton(parent,label,fn,primary = false,glyph) {
  const button = document.createElement("button");
  button.type = "button";
  if (glyph) button.append(icon(glyph));
  button.append(label);
  if (primary) button.className = "primary";
  button.addEventListener("click",fn);
  parent.append(button);
}
function addLink(parent,row) {
  const link = document.createElement("a");
  link.className = "action-link";
  link.append(icon("download"),"保存文件");
  link.href = row.url;
  link.download = row.name;
  parent.append(link);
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
      const direction = document.createElement("span");
      direction.className = "tile";
      direction.append(icon(row.dir === "in" ? "download" : "upload"));
      body.append(title,sub); li.append(direction,body,actions,progress);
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
      addButton(ui.actions,"接收",() => transfers.act(() => transfers.accept(row)),true,"download");
      addButton(ui.actions,"跳过",() => transfers.cancel(row,true));
    }
    if (row.dir === "out" && row.status === "interrupted" && current)
      addButton(ui.actions,"继续 / 重试",() => transfers.retry(row),true,"history");
    if (["queued","hashing","offered","sending","receiving","interrupted"].includes(row.status))
      addButton(ui.actions,row.status === "interrupted" ? "放弃" : "取消",() => transfers.cancel(row),false,"close");
    if (row.dir !== "in" || row.status !== "done") continue;
    if (row.kind === "text") {
      if (!ui.preview) {
        ui.preview = document.createElement("pre");
        ui.preview.tabIndex = 0;
        ui.preview.textContent = row.text;
        ui.body.append(ui.preview);
      }
      addButton(ui.actions,"复制文本",() => copy(row.text,ui.preview),false,"copy");
    } else {
      if (!ui.url) ui.url = URL.createObjectURL(row.blob); // Generic byte stream: no active content preview.
      row.url = ui.url;
      addLink(ui.actions,row);
      if (row.kind === "image" && navigator.clipboard?.write && window.ClipboardItem)
        addButton(ui.actions,"复制图片",() => copyImage(row.blob),false,"copy");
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
function closeOrCancel() {
  if (pairing.active && !connected) pairing.stop();
  else closePair();
}
dialog.addEventListener("cancel", e => { e.preventDefault(); closeOrCancel(); });
handle("close-pair",closeOrCancel);
handle("cancel-pair",closeOrCancel);
handle("create",() => { offlineAttempt = false; return pairing.cloud("host",deviceName()); });
handle("join-open",() => openJoin());
handle("join-form",e => {
  e.preventDefault();
  const target = pairingTarget($("code").value,location.href);
  if (target.code) { offlineAttempt = false; return pairing.cloud("join",deviceName(),target.code); }
  if (target.invite.type === "answer") throw new Error("请把应答粘贴到发起方的离线配对弹窗。");
  offlineAttempt = true;
  return pairing.manual(deviceName(),target.invite);
},"submit");
$("code").addEventListener("input",() => { targetHint(""); error(""); feedback(""); });
$("manual-input").addEventListener("input",() => { error(""); feedback(""); });
handle("approve",() => pairing.decide(true));
handle("deny",() => pairing.decide(false));
handle("stop",() => renderPair("disconnect","断开连接？","正在进行的传输会暂停。保留双方工作台，重新配对后可继续。","link",["disconnect-actions"]));
handle("keep-connected",closePair);
handle("disconnect",() => pairing.stop());
const startOffline = () => { offlineAttempt = true; return pairing.manual(deviceName()); };
handle("manual-open",startOffline);
handle("cloud-offline",() => { pairing.stop(); return startOffline(); });
handle("try-offline",startOffline);
handle("return-options",closePair);
handle("manual-form",e => { e.preventDefault(); return pairing.apply($("manual-input").value); },"submit");

async function pasteInto(id) {
  const field = $(id);
  feedback(""); error("");
  field.focus();
  let value;
  try { value = (await navigator.clipboard.readText()).trim(); }
  catch { feedback("浏览器未允许读取剪贴板，请在输入框手动粘贴。"); return; }
  if (!value) { feedback("剪贴板里没有文字。"); return; }
  if (value.length > field.maxLength) { error("内容太长，请只粘贴一条配对链接。"); return; }
  field.value = value;
  if (id === "code") targetHint("");
}
async function copyPair(value, field, label) {
  const current = scene;
  try {
    await navigator.clipboard.writeText(value);
    if (scene === current) { hidden("ticket-link-field",true); hidden("manual-output",true); feedback("已复制" + label + "。"); }
  } catch {
    if (scene !== current) return;
    if (field.id === "ticket-link") {
      text("copy-label","手动复制" + label);
      hidden("ticket-link-field",false);
      field.value = value;
    } else field.hidden = false;
    field.focus(); field.select();
    feedback("浏览器未允许自动复制，请复制已选中的内容。");
  }
}
handle("paste-target",() => pasteInto("code"));
handle("paste-answer",() => pasteInto("manual-input"));
handle("copy-code",() => copyPair($("ticket-code").textContent,$("ticket-link"),"配对码"));
handle("copy-ticket",() => copyPair(ticketLink,$("ticket-link"),"配对链接"));
handle("copy-manual",() => copyPair($("manual-output").value,$("manual-output"),scene === "offline-host" ? "邀请链接" : "应答链接"));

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
    openJoin(hash.slice(5),"已填入邀请中的配对码。确认来源后加入。");
  } else if (invite?.type === "offer") {
    openJoin(url.href,"来自「" + invite.name + "」的离线邀请。确认来源后加入。");
  } else error(invite?.type === "answer" ? "请把应答粘贴到发起方的离线配对弹窗。" : "邀请无效或已过期。");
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
