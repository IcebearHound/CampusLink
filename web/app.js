import qrcode from "qrcode-generator";
import { setupWebInstall } from "./install.js";
import { icon } from "./icons.js";
import { confirmAction } from "./confirm.js";
import { Pairing } from "./pairing.js";
import { pairingScanner } from "./qr-scanner.js";
import { pairCodeField } from "./pair-code.js";
import { cleanName, codePattern, confirmationBytes, inviteUrl, largeClipboard, maxFile, packFolder, pairingTarget, parseInvite } from "./protocol.js";
import { droppedFiles, listFiles, localPath, removeFile, saveFile } from "./workspace.js";
import { bytes, Transfers } from "./transfers.js";
import { clipboardPanel } from "./clipboard-panel.js";
import { Mesh } from "./mesh.js";
import { receiveStore } from "./storage.js";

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
const clipboard = clipboardPanel(() => connected ? transfers?.link?.clipboard : null,() => clipboardPeer,(kind,blob) => {
  transfers.queue([{kind:"clipboard-" + kind,blob,name:kind === "text" ? "剪贴板文本.txt" : "剪贴板图片.png"}]);
});
const workState = () => {
  $("choose-files").disabled = folderBusy;
  $("room-import-send").disabled = folderBusy;
  $("choose-folder").disabled = folderBusy || !("webkitdirectory" in $("folders"));
  clipboard.changed();
};
const dialog = $("pair-dialog");
const codeField = $("code");
const paintCode = pairCodeField(codeField,$("code-slots"));
function refreshCode() {
  paintCode();
  $("join").disabled = !codeField.value.trim();
}
let scene = "", ticketTimer, opener, manualLink = "";
let offlineAttempt = false;
const dialogParts = ["join-form","ticket","ticket-link-field","approval","manual","disconnect-actions","failure-actions","pair-progress","dialog-foot","cloud-alternative"];
const feedback = message => text("pair-feedback",message);
function renderPair(next, title, message, icon, parts = []) {
  const changed = scene !== next;
  scene = next;
  for (const id of dialogParts) hidden(id,!parts.includes(id));
  hidden("pair-debug",!["waiting","failure","offline-host","offline-guest"].includes(next));
  if (next !== "ticket") {
    clearInterval(ticketTimer);
    $("qr").removeAttribute("src");
    $("ticket-link").value = "";
  }
  if (next !== "offline-host" && next !== "offline-guest") {
    manualLink = "";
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
  manualLink = "";
  $("code").value = $("manual-output").value = $("manual-input").value = $("ticket-link").value = "";
  $("qr").removeAttribute("src");
  refreshCode();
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
function openJoin(value = "", hint = "", groupOnly = connected || mesh.rooms.size > 0) {
  $("code").value = value;
  $("code").setSelectionRange(value.length,value.length);
  refreshCode();
  targetHint(hint);
  renderPair("join",groupOnly ? "加入设备组" : "加入配对",
    groupOnly ? "输入设备组邀请码，或粘贴房主发来的链接。" : "输入对方屏幕上的 8 位配对码，或粘贴对方发来的邀请链接。",
    "enter",["join-form"]);
}
// iPad can identify as macOS; its touch capability still exposes the scanner.
const touch = navigator.maxTouchPoints > 0 || matchMedia("(any-pointer: coarse)").matches;
hidden("scan-open",Boolean(desktop) || !touch);
const closeScanner = pairingScanner({
  onFound(target) {
    if (target.room) fillRoomInvite(target.room);
    else if (target.code) openJoin(target.code,"已识别配对码。确认来源后加入。");
    else openJoin(target.link,"来自「" + target.invite.name + "」的离线邀请。确认来源后加入。");
  },
  onManual:() => openJoin()
});
const pairing = new Pairing({
  live: pairLive,
  diagnostics: () => hidden("last-pair-debug",false),
  reset(message, wasConnected) {
    tellDesktop("idle");
    connected = false;
    scheduleWorkspace();
    clipboardPeer = "";
    status("未连接");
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
    renderRoom();
  },
  ticket(code, link, expires) {
    renderPair("ticket","邀请另一台设备","让对方在手机网页点「扫码加入」，或在 CampusLink 中输入配对码。","qr",["ticket","dialog-foot"]);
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
    $("manual-output").value = manualLink = link;
    hidden("manual-output",true);
    hidden("manual-form",!host);
    text("manual-number",host ? "1" : "2");
    text("manual-output-label",host ? "把邀请发给对方" : "把应答发回对方");
    text("manual-output-help",host ? "请对方在 CampusLink 中打开邀请，并把应答发回来。" : "你只需把应答发回，由邀请方粘贴并连接。");
    text("copy-manual-label",host ? "复制邀请链接" : "复制应答链接");
  },
  connected(name) {
    connected = true;
    directStatus = "已直连";
    scheduleWorkspace();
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
    renderRoom();
  },
  path(family) {
    directStatus = family ? family + " 直连" : "已直连";
    if (!mesh.room) status(directStatus,true);
  }
}, (channel, traceHandshake) => transfers.attach(channel,traceHandshake));

const mesh = new Mesh(renderRoom,paint,async (row,blob) => {
  const file = await saveFile(row.relative ?? row.name,blob);
  workspace.set(file.pathKey,file);
  scheduleWorkspace();
},receiveStore);
let roomFiles = [], roomOpener, roomSendScope, recipientSnapshot, recipientSignature;
let directStatus = "已直连", paintedRoster, groupOptions, sendMode;
const usablePeers = () => [...(mesh.room?.peers.values() ?? [])].filter(p=>!p.ended && p.engine.link?.peer);
const roomDialog = $("room-send");
function renderRoom(message) {
  if (!mesh.room && !connected && mesh.rooms.size) { mesh.select([...mesh.rooms].at(-1)); return; }
  const room = mesh.room;
  const hasSessions = connected || mesh.rooms.size > 0;
  hidden("pair-form",hasSessions);
  hidden("connected-pair",!!room || !connected);
  hidden("group-join",!hasSessions);
  hidden("scan-group",!hasSessions || Boolean(desktop) || !touch);
  $("group-create").disabled = !!pairing.active && !connected || [...mesh.rooms].some(r=>r.state === "opening");
  const options = [...mesh.rooms].map(r=>[r.name,r.name+(r.pending.length ? " · "+r.pending.length+" 个加入请求" : "")]);
  if (connected) options.unshift(["","一对一直连 · "+(clipboardPeer || "对方设备")]);
  const optionSignature = JSON.stringify(options);
  if (optionSignature !== groupOptions) {
    groupOptions = optionSignature;
    $("group-select").replaceChildren(...options.map(([value,label])=>new Option(label,value)));
  }
  $("group-select").value = room?.name ?? "";
  hidden("group-switch",options.length < 2);
  hidden("room-active",!room);
  hidden("clipboard-tool",!!room);
  const mode = room ? room.name + ":" + (usablePeers().length > 0) : String(connected);
  if (mode !== sendMode) { sendMode = mode; scheduleWorkspace(); }
  $("workspace-tools").toggleAttribute("data-room",!!room);
  hidden("room-import-send",!room || !lastImported.length || !usablePeers().length);
  text("import-hint",room ? "添加只保存在本机；选择设备后再发送。" : "拖入文件或文件夹。已连接时共享；超过 100 MB 需对方确认。未连接时只存本机。");
  if (message !== undefined) error(message);
  if (roomDialog.open && room !== roomSendScope) roomDialog.close();
  if (!room) {
    if (connected || !pairing.active) status(connected ? directStatus : "未连接",connected);
    paint();
    return;
  }
  text("room-title",room.name);
  status(room.state === "active" ? "设备组 · "+usablePeers().length+" 台已直连" : "等待加入",usablePeers().length>0);
  text("room-status",room.message || (room.state === "opening" ? "正在连接房间服务…" :
    room.state === "pending" ? "等待房主允许…" :
    room.peers.size ? "可单发或发给全部已直连的设备。" : "等待其他设备加入。"));
  const canInvite = room.ticket?.owner && !room.signalingEnded && room.state === "active";
  const invite = canInvite && room.inviting && room.showInvite;
  hidden("room-add",!canInvite);
  $("room-add").disabled = Boolean(room.renewing);
  $("room-add").setAttribute("aria-expanded",String(Boolean(invite)));
  text("room-add",room.renewing ? "正在更新…" : !room.inviting ? "更新邀请" : invite ? "收起邀请" : "邀请设备");
  hidden("room-invite",!invite);
  $("room-renew").disabled = $("room-copy").disabled = Boolean(room.renewing);
  if (invite && $("room-code").textContent !== room.inviteCode) {
    const link = new URL("./",location.href);
    link.hash = "room="+room.inviteCode;
    text("room-code",room.inviteCode);
    $("room-link").hidden = true;
    $("room-link").value = link.href;
    const qr = qrcode(0,"M");
    qr.addData(link.href); qr.make();
    $("room-qr").src = qr.createDataURL(3,12);
  }
  // Do not rebuild focused approval controls on an unchanged poll.
  const signature = JSON.stringify([room.name,room.pending,[...room.peers.values()].map(p=>[p.id,p.state])]);
  if (signature !== paintedRoster) {
    paintedRoster = signature;
    $("room-roster").replaceChildren();
    for (const p of room.pending) {
      const li = document.createElement("li"), actions = document.createElement("div");
      li.textContent = p.name+" · 请求加入";
      actions.className = "actions";
      const decide = allow => mesh.decide(room,p.id,allow).catch(e=>error(e.message));
      addButton(actions,"允许加入",()=>decide(true),true);
      addButton(actions,"拒绝",()=>decide(false));
      li.append(actions); $("room-roster").append(li);
    }
    for (const p of room.peers.values()) {
      const li = document.createElement("li");
      li.textContent = p.name+" · "+p.state;
      $("room-roster").append(li);
    }
    if (roomDialog.open) renderRecipients();
  }
  paint();
}
function openRoomSend(files,opener) {
  const peers = usablePeers();
  if (!peers.length || !files.length) return;
  roomFiles = files; roomOpener = opener;
  roomSendScope = mesh.room;
  // A peer that joins while the picker is open is not part of this send.
  recipientSnapshot = new Set(peers.map(p=>p.id));
  recipientSignature = undefined;
  $("room-recipient-options").replaceChildren();
  text("room-send-count",roomSendScope.name+" · "+(files.length === 1 ? files[0].path : files.length+" 个文件"));
  renderRecipients();
  roomDialog.showModal();
  $("room-send-title").focus();
}
const eligibleRecipients = () => roomSendScope === mesh.room ? usablePeers().filter(p=>recipientSnapshot?.has(p.id)) : [];
const selectedRecipient = () => $("room-recipient-options").querySelector("input:checked")?.value;
function renderRecipients() {
  const list = $("room-recipient-options");
  const peers = eligibleRecipients();
  const signature = JSON.stringify(peers.map(p=>[p.id,p.name]));
  if (signature === recipientSignature) return;
  recipientSignature = signature;
  const old = selectedRecipient();
  const focused = list.contains(document.activeElement) ? document.activeElement.value : undefined;
  list.replaceChildren();
  function option(id,title,detail,all = false) {
    const row = document.createElement("label");
    row.className = "recipient-option";
    row.toggleAttribute("data-all",all);
    const tile = document.createElement("span"), copy = document.createElement("span");
    const name = document.createElement("strong"), hint = document.createElement("small");
    const radio = document.createElement("input");
    tile.className = "tile";
    tile.append(icon(all ? "transfer" : "monitor"));
    name.id = "recipient-name-" + list.children.length;
    name.textContent = title;
    hint.textContent = detail;
    copy.append(name,hint);
    radio.type = "radio";
    radio.name = "room-recipient";
    radio.value = id;
    radio.checked = old === id;
    radio.setAttribute("aria-labelledby",name.id);
    row.append(tile,copy,radio);
    list.append(row);
    if (focused === id) radio.focus();
  }
  for (const p of peers) option(p.id,p.name,"已直连");
  if (peers.length) option("all","发给全部已直连设备",peers.length+" 台设备",true);
  if (focused && !list.contains(document.activeElement)) $("room-send-title").focus();
  const lost = old && !selectedRecipient();
  text("room-recipient-status",peers.length ? (lost ? "所选设备已断开，请重新选择。" : "") : "没有可发送的直连设备。");
  hidden("room-recipient-status",peers.length>0 && !lost);
  $("room-send-confirm").disabled = !selectedRecipient();
}
roomDialog.addEventListener("close",()=>{
  roomOpener?.focus();
  roomFiles = [];
  roomSendScope = undefined;
  recipientSnapshot = undefined;
});
let lastImported = [];
const workspace = new Map();
const workspacePageSize = 60;
let renderQueued = false, shown = workspacePageSize, fileUrls = [], libraryPhase = "loading";
let folder = [], paintedFolder, focusLocation = false;
transfers = new Transfers(paint, () => pairing.markConnected(), undefined, clipboard, async (row, blob) => {
  const file = await saveFile(row.relative ?? row.name,blob);
  workspace.set(file.pathKey,file);
  scheduleWorkspace();
});
const rows = new Map();
const names = {
  queued:"排队中",hashing:"正在校验源文件",offered:"等待对方接收",waiting:"等待你接收",opening:"准备接收",
  sending:"发送中",receiving:"接收中",checking:"正在校验",paused:"已暂停",interrupted:"已中断",done:"已完成",canceled:"已取消",skipped:"已拒绝"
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
  const engines = [transfers,...mesh.history];
  const recent = engines.flatMap(engine=>[...engine.rows.values()].map(row=>({row,engine}))).reverse();
  const rowId = ({row,engine})=>engine.session+":"+row.id;
  const active = recent.filter(({row}) => !["queued","done","canceled","skipped"].includes(row.status));
  const displayed = new Set([...active,...recent.slice(0,100)].map(rowId));
  for (const [id, ui] of rows) {
    if (displayed.has(id)) continue;
    if (ui.url) URL.revokeObjectURL(ui.url);
    ui.li.remove();
    rows.delete(id);
  }
  for (const entry of recent) {
    const {row,engine}=entry, id=rowId(entry);
    if (!displayed.has(id)) continue;
    let ui = rows.get(id);
    if (!ui) {
      const li = document.createElement("li"), body = document.createElement("div"), title = document.createElement("strong"),
        sub = document.createElement("p"), actions = document.createElement("div"), progress = document.createElement("progress");
      li.className = "transfer"; actions.className = "actions";
      title.textContent = row.relative ?? row.name;
      progress.setAttribute("aria-label",row.name + " 的传输进度");
      const direction = document.createElement("span");
      direction.className = "tile";
      direction.append(icon(row.dir === "in" ? "download" : "upload"));
      body.append(title,sub); li.append(direction,body,actions,progress);
      $("transfers").prepend(li);
      rows.set(id,ui = {li,body,title,sub,actions,progress});
    }
    const folderOffer = row.dir === "in" && row.status === "waiting" && row.group;
    ui.title.textContent = folderOffer ? row.relative.split("/")[0] : row.relative ?? row.name;
    const time = row.started ? (performance.now()-row.started)/1000 : 0;
    const speed = time > .3 ? (row.count-row.startCount)/time : 0;
    const info = ["sending","receiving"].includes(row.status) && speed > 0 ?
      " · " + bytes(speed) + "/s · 约 " + Math.ceil((row.size-row.count)/speed) + " 秒" : "";
    ui.sub.textContent = (row.dir === "in" ? "接收" : "发送") + " · " + (engine.recipient ? engine.recipient + " · " : "") + names[row.status] + " · " +
      (folderOffer ? "整个文件夹 · " + bytes(row.group.size) : (row.count > 0 && row.count < row.size ? bytes(row.count) + " / " : "") + bytes(row.size))
      + info + (row.detail ? " · " + row.detail : "");
    ui.progress.max = Math.max(1,row.size);
    ui.progress.value = row.status === "done" ? ui.progress.max : row.count;
    ui.progress.hidden = !["sending","receiving","checking","paused","interrupted"].includes(row.status);
    const current = row.peer === engine.link?.peer && engine.link?.channel.readyState === "open";
    const canRetry = current && engine.canRetry(row);
    const canAbandon = row.dir === "out" && row.status === "canceled" && !!row.group && !!row.blob;
    const key = row.status + current + canRetry + canAbandon;
    if (ui.key === key) continue;
    ui.key = key;
    ui.actions.replaceChildren();
    if (row.dir === "in" && row.status === "waiting") {
      if (row.group) {
        const scope = document.createElement("span");
        scope.textContent = "首项：" + row.relative.split("/").slice(1).join("/");
        ui.actions.append(scope);
      }
      addButton(ui.actions,row.group ? "接收文件夹" : "接收",() => engine.act(() => engine.accept(row)),true,"download");
      addButton(ui.actions,"拒绝",() => engine.cancel(row,true));
    }
    if (canRetry)
      addButton(ui.actions,row.status === "paused" ? "继续" : "重试",() => engine.retry(row),true,"history");
    if (["queued","hashing","offered","sending","receiving"].includes(row.status))
      addButton(ui.actions,"暂停",() => engine.pause(row));
    if (["queued","hashing","offered","sending","receiving","paused","interrupted"].includes(row.status))
      addButton(ui.actions,"取消",() => engine.cancel(row),false,"close");
    if (canAbandon) addButton(ui.actions,"放弃文件夹",() => engine.abandonFolder(row));
    if (row.dir !== "in" || row.status !== "done") continue;
    if (row.kind === "text") {
      if (!ui.preview) {
        ui.preview = document.createElement("pre");
        ui.preview.tabIndex = 0;
        ui.preview.textContent = row.text;
        ui.body.append(ui.preview);
      }
      addButton(ui.actions,"复制文本",() => copy(row.text,ui.preview),false,"copy");
    } else if (row.kind === "image" || largeClipboard(row.kind)) {
      if (!ui.url) ui.url = URL.createObjectURL(row.blob); // Generic byte stream: no active content preview.
      row.url = ui.url;
      addLink(ui.actions,row);
      if (row.kind === "image" && navigator.clipboard?.write && window.ClipboardItem)
        addButton(ui.actions,"复制图片",() => copyImage(row.blob),false,"copy");
    }
  }
  hidden("empty",recent.length !== 0);
  const waiting = recent.filter(({row}) => row.status === "waiting");
  text("incoming-link",waiting.some(({row})=>row.kind==="file") ? "有文件等待接收" : "有剪贴板等待接收");
  hidden("incoming-link",!waiting.length);
  hidden("clear-history",!recent.some(({row}) => ["done","canceled","skipped"].includes(row.status)));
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
handle("create",() => {
  offlineAttempt = false;
  return pairing.cloud("host",deviceName());
});
handle("group-create",() => beginRoom());
handle("group-join",() => openJoin());
handle("group-select",e => mesh.select([...mesh.rooms].find(r=>r.name===e.target.value)),"change");
handle("join-open",() => openJoin());
handle("join-form",e => {
  e.preventDefault();
  const target = pairingTarget($("code").value,location.href);
  if (target.room) { closePair(); return beginRoom(target.room); }
  if (connected || mesh.rooms.size) {
    if (!target.code) throw new Error("请使用设备组邀请码或链接。");
    closePair();
    return beginRoom(target.code);
  }
  if (target.code) {
    offlineAttempt = false;
    return pairing.cloud("join",deviceName(),target.code,beginRoom);
  }
  if (target.invite.type === "answer") throw new Error("请把应答粘贴到发起方的离线配对弹窗。");
  offlineAttempt = true;
  return pairing.manual(deviceName(),target.invite);
},"submit");
codeField.addEventListener("input",() => { refreshCode(); targetHint(""); error(""); feedback(""); });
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

const diagnosticsDialog = $("diagnostics-dialog");
function fillDiagnostics() {
  const report = pairing.lastDiagnostics?.format(document.querySelector("footer .version").textContent.trim());
  $("diagnostics-report").value = report ?? "";
  return report;
}
function openDiagnostics() {
  if (!fillDiagnostics() || diagnosticsDialog.open) return;
  text("diagnostics-feedback","");
  diagnosticsDialog.showModal();
  $("diagnostics-title").focus();
}
handle("pair-debug",openDiagnostics);
handle("last-pair-debug",openDiagnostics);
handle("close-diagnostics",() => diagnosticsDialog.close());
handle("copy-diagnostics",async () => {
  const report = fillDiagnostics();
  if (!report) return;
  try {
    await navigator.clipboard.writeText(report);
    text("diagnostics-feedback","已复制。请把报告粘贴给支持人员。");
  } catch {
    const field = $("diagnostics-report");
    field.focus();
    field.setSelectionRange(0,field.value.length);
    text("diagnostics-feedback","Safari 若未自动复制，请长按报告文本，选择「全选」和「复制」。");
  }
});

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
  if (id === "code") { refreshCode(); targetHint(""); }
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
    } else field.hidden = false;
    field.value = value;
    field.focus(); field.select();
    feedback("浏览器未允许自动复制，请复制已选中的内容。");
  }
}
handle("paste-target",() => pasteInto("code"));
handle("paste-answer",() => pasteInto("manual-input"));
handle("copy-code",() => copyPair($("ticket-code").textContent,$("ticket-link"),"配对码"));
handle("copy-ticket",() => copyPair(ticketLink,$("ticket-link"),"配对链接"));
handle("copy-manual",() => copyPair(manualLink,$("manual-output"),scene === "offline-host" ? "邀请链接" : "应答链接"));
handle("copy-manual-compat",() => {
  const invite = parseInvite(manualLink);
  if (!invite) throw new Error("离线链接已过期，请重新创建。");
  return copyPair(inviteUrl(manualLink, invite, true),$("manual-output"),"兼容链接");
});

function workspaceFeedback(id, kind, title, detail) {
  const panel = $(id);
  const icons = {loading:"clock", saved:"check", empty:"folder", error:"alert"};
  panel.dataset.kind = kind;
  panel.querySelector("use").setAttribute("href","#i-" + icons[kind]);
  panel.querySelector("strong").textContent = title;
  panel.querySelector("p").textContent = detail;
  panel.hidden = false;
}
function paintWorkspaceState() {
  if (libraryPhase === "ready" && workspace.size) { hidden("workspace-state",true); return; }
  const messages = {
    loading:["正在加载工作区","读取保存在本机的文件。"],
    ready:["工作区还没有文件","拖入文件或文件夹，也可在配对后接收对方的文件。"],
    error:["暂时无法读取工作区","检查浏览器的站点存储权限后重试。"]
  };
  workspaceFeedback("workspace-state",libraryPhase === "ready" ? "empty" : libraryPhase,...messages[libraryPhase]);
  hidden("workspace-loading",libraryPhase !== "loading");
  hidden("workspace-retry",libraryPhase !== "error");
}
async function loadWorkspace() {
  libraryPhase = "loading";
  paintWorkspaceState();
  try {
    for (const file of await listFiles()) if (!workspace.has(file.pathKey)) workspace.set(file.pathKey,file);
    libraryPhase = "ready";
  } catch { libraryPhase = "error"; }
  scheduleWorkspace();
}
handle("workspace-retry",loadWorkspace);
// The persisted paths are the source of truth; only folders with saved files exist in the browser.
function folderEntries(files) {
  const dirs = new Map(), leaves = [];
  for (const file of files) {
    const parts = file.path.split("/");
    if (parts.length <= folder.length ||
        !folder.every((name,index) => name.toLowerCase() === parts[index].toLowerCase())) continue;
    const name = parts[folder.length];
    if (parts.length === folder.length + 1) leaves.push({name,file});
    else if (!dirs.has(name.toLowerCase())) dirs.set(name.toLowerCase(),{name});
  }
  const byName = (a,b) => a.name.localeCompare(b.name,undefined,{numeric:true});
  return [...[...dirs.values()].sort(byName),...leaves.sort(byName)];
}
function enterFolder(path) {
  folder = path;
  shown = workspacePageSize;
  focusLocation = true;
  scheduleWorkspace();
}
function paintFolderLocation() {
  const path = $("workspace-path");
  if (paintedFolder !== folder) {
    paintedFolder = folder;
    path.replaceChildren();
    const names = ["根目录",...folder];
    for (const [index,name] of names.entries()) {
      const part = document.createElement("li");
      if (index < folder.length) {
        addButton(part,name,() => enterFolder(folder.slice(0,index)));
        part.firstChild.className = "flat";
      } else {
        const current = document.createElement("span");
        current.setAttribute("aria-current","location");
        current.tabIndex = -1;
        current.textContent = name;
        part.append(current);
      }
      path.append(part);
    }
  }
  if (focusLocation) (workspace.size ? path.querySelector("[aria-current]") : $("workspace-title")).focus({preventScroll:true});
  focusLocation = false;
}
function scheduleWorkspace() {
  if (renderQueued) return;
  renderQueued = true;
  requestAnimationFrame(() => {
    renderQueued = false;
    const files = [...workspace.values()];
    let entries = folderEntries(files);
    while (entries.length === 0 && folder.length) {
      folder = folder.slice(0,-1);
      shown = workspacePageSize;
      focusLocation = true;
      entries = folderEntries(files);
    }
    text("workspace-count",entries.length + " 项");
    hidden("workspace-count",entries.length === 0);
    hidden("workspace-location",files.length === 0);
    paintFolderLocation();
    paintWorkspaceState();
    hidden("workspace-more",shown >= entries.length);
    for (const url of fileUrls) URL.revokeObjectURL(url);
    fileUrls = [];
    $("workspace-files").replaceChildren(...entries.slice(0,shown).map(({name,file}) => {
      const li = document.createElement("li");
      if (!file) {
        li.className = "folder-row";
        addButton(li,name,() => enterFolder([...folder,name]),false,"folder");
        const button = li.firstChild;
        button.setAttribute("aria-label","打开文件夹 " + name);
        button.append(icon("chevron"));
        return li;
      }
      const label = document.createElement("strong");
      const body = document.createElement("div"), size = document.createElement("p"), actions = document.createElement("div");
      li.className = "transfer"; actions.className = "actions";
      const tile = document.createElement("span"); tile.className = "tile"; tile.append(icon("file"));
      label.textContent = name; size.textContent = bytes(file.blob.size);
      const url = URL.createObjectURL(file.blob);
      fileUrls.push(url);
      const download = document.createElement("a");
      download.className = "action-link"; download.textContent = "保存文件";
      download.href = url; download.download = name;
      actions.append(download);
      if (usablePeers().length) addButton(actions,"发送…",e=>openRoomSend([file],e.currentTarget));
      else if (connected && !mesh.room) {
        const link = transfers.link;
        addButton(actions,"发送",() => { if (!mesh.room) return sendWorkspace([file],link).catch(e => note(e.message)); });
      }
      addButton(actions,"移除",async () => {
        if (!await confirmAction("移除文件？", "从本机工作区移除「" + file.path + "」。", "移除")) return;
        try {
          await removeFile(file);
          workspace.delete(file.pathKey);
          lastImported = lastImported.filter(item=>item.pathKey!==file.pathKey);
          hidden("room-import-send",!lastImported.length || !usablePeers().length);
          focusLocation = true; scheduleWorkspace();
        }
        catch (e) { note(e.message); }
      });
      body.append(label,size); li.append(tile,body,actions); return li;
    }));
  });
}
handle("workspace-more",() => {
  const firstNew = shown;
  shown += workspacePageSize;
  scheduleWorkspace();
  requestAnimationFrame(() => $("workspace-files").children[firstNew]?.querySelector("button, a")?.focus());
});

async function sendWorkspace(files, link, engine = transfers) {
  if (!link?.peer || link !== engine.link || link.channel.readyState !== "open") return false;
  let items = files.map(f => ({blob:f.blob,name:f.path.split("/").at(-1),relative:f.path}));
  const folders = new Map();
  for (const item of items) {
    if (!item.relative.includes("/")) continue;
    const root = item.relative.split("/")[0];
    if (!folders.has(root)) folders.set(root,[]);
    folders.get(root).push(item);
  }
  if (!link.paths) items = items.filter(item => !item.relative.includes("/"));
  for (const entries of folders.values()) {
    const size = entries.reduce((sum,item) => sum+item.blob.size,0);
    if (size > confirmationBytes) {
      if (!link.controls || !link.paths) throw new Error("对方版本不支持大文件夹接收确认，请先更新。");
      const group = {id:crypto.randomUUID(),size};
      for (const item of entries) item.group = group;
    }
    if (!link.paths) {
      // Older workspaces use a flat ZIP for folders within the legacy limit.
      const byBlob = new Map(entries.map(f => [f.blob,f.relative]));
      const archive = await packFolder([...byBlob.keys()],blob => byBlob.get(blob));
      items.push({blob:archive,name:archive.name});
    }
  }
  if (link !== engine.link || link.channel.readyState !== "open") return false;
  engine.queue(items);
  return true;
}

async function importFiles(read) {
  if (folderBusy) return;
  const link = connected && !mesh.room ? transfers.link : null;
  folderBusy = true; workState();
  const meter = $("import-progress");
  const files = [];
  workspaceFeedback("workspace-import","loading","正在存入工作区","正在读取文件和文件夹…");
  meter.removeAttribute("value"); meter.hidden = false;
  try {
    const entries = await read();
    if (!entries.length) { workspaceFeedback("workspace-import","empty","没有可添加的文件","空文件夹会跳过。"); return; }
    if (entries.length > 5000 || entries.some(f => f.blob.size > maxFile))
      throw new Error("一次最多添加 5000 个文件，单个文件最多 1 GiB。");
    meter.max = entries.length;
    for (const {blob,relative} of entries) {
      const file = await saveFile(relative,blob);
      workspace.set(file.pathKey,file);
      files.push(file);
      meter.value = files.length;
      text("import-detail",files.length + " / " + entries.length + " 项");
    }
    lastImported = files;
    hidden("room-import-send",!usablePeers().length);
    const sharing = !!link && !mesh.room && link === transfers.link;
    workspaceFeedback("workspace-import","saved","已存入共享工作区",files.length + " 项 · " + (sharing ? "发送进度见传输记录" : "保留在本机"));
    meter.hidden = true;
    if (sharing) await sendWorkspace(files,link);
  } catch (e) {
    workspaceFeedback("workspace-import","error","操作未完成",(files.length ? "已保存 " + files.length + " 项。" : "") + e.message);
  } finally { meter.hidden = true; folderBusy = false; workState(); scheduleWorkspace(); }
}
handle("choose-files",() => $("files").click());
handle("choose-folder",() => $("folders").click());
function pick(e) {
  const files = [...e.target.files];
  e.target.value = "";
  return importFiles(() => files.map(blob => ({blob,relative:localPath(blob.webkitRelativePath || blob.name)})));
}
handle("files",pick,"change",note);
handle("folders",pick,"change",note);
$("drop").addEventListener("dragover",e => {
  if (!e.dataTransfer.types.includes("Files")) return;
  e.preventDefault(); e.dataTransfer.dropEffect = folderBusy ? "none" : "copy"; $("drop").dataset.over = !folderBusy;
});
$("drop").addEventListener("dragleave",() => { $("drop").dataset.over = false; });
handle("drop",e => {
  if (!e.dataTransfer.types.includes("Files")) return;
  e.preventDefault(); $("drop").dataset.over = false;
  return importFiles(() => droppedFiles(e.dataTransfer));
},"drop",note);
window.addEventListener("dragover",e => { if (e.dataTransfer.types.includes("Files")) e.preventDefault(); });
window.addEventListener("drop",e => { if (e.dataTransfer.types.includes("Files")) e.preventDefault(); });

handle("clear-history",async () => {
  await Promise.all([transfers,...mesh.history].map(engine=>engine.clear()));
  for (const engine of mesh.history)
    if (!engine.link && !engine.rows.size && ![...mesh.rooms].some(r=>[...r.peers.values()].some(p=>p.engine===engine))) mesh.history.delete(engine);
});
function beginRoom(code) {
  if (pairing.active && !connected) throw new Error("请先完成或取消正在进行的配对。");
  error("");
  return mesh.start(deviceName(),code);
}
handle("room-copy",async ()=>{
  const input = $("room-link");
  try { await navigator.clipboard.writeText(input.value); note("已复制设备组邀请链接。"); }
  catch { input.hidden = false; input.focus(); input.select(); }
});
handle("room-leave",()=>mesh.stop(mesh.room));
handle("room-add",()=>mesh.invite(mesh.room));
handle("room-renew",async ()=>{
  const room = mesh.room;
  if (await confirmAction("换新邀请码？","原链接和二维码将失效，已连接的设备不受影响。","换新邀请码"))
    await mesh.invite(room,true);
});
handle("room-import-send",e=>openRoomSend(lastImported,e.currentTarget));
handle("room-send-peers",()=>{
  $("room-send-confirm").disabled = !selectedRecipient();
  hidden("room-recipient-status",true);
},"change");
handle("room-send-confirm",async ()=>{
  const selected = selectedRecipient();
  const targets = eligibleRecipients().filter(p=>selected==="all" || p.id===selected);
  if (!targets.length) { renderRecipients(); return; }
  const files = roomFiles;
  roomDialog.close();
  const errors = [];
  await Promise.all(targets.map(async p => {
    try {
      if (!await sendWorkspace(files,p.engine.link,p.engine)) throw new Error("设备已断开。");
    } catch (e) { errors.push(p.name+"："+e.message); }
  }));
  note(errors.length ? errors.join("；") : "已向 "+targets.length+" 台设备发出文件邀请。");
});
window.addEventListener("pagehide",()=>mesh.stopAll());

function fillRoomInvite(code) {
  if (pairing.active && !connected) { error("请先完成或取消正在进行的配对。"); return; }
  const invite = new URL("./",location.href);
  invite.hash="room="+code;
  openJoin(invite.href,"已识别邀请。确认来源后加入。");
}
function receiveInvite(url) {
  if ($("scan-dialog").open) closeScanner();
  const hash = url.hash.slice(1);
  if (hash.startsWith("room=") && codePattern.test(hash.slice(5))) {
    fillRoomInvite(hash.slice(5));
    return;
  }
  if (mesh.rooms.size) { error("请先离开设备组，再使用一对一配对邀请。"); return; }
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
  if (!/^#(?:code|invite|room)=/.test(location.hash)) return;
  receiveInvite(new URL(location.href));
  history.replaceState(null,"",location.pathname + location.search);
}
desktop?.addEventListener("message", event => {
  const data = event.data;
  if (data?.type !== "campuslink:invite" || typeof data.url !== "string" || data.url.length > 46000) return;
  try {
    const url = new URL(data.url);
    if (url.origin === "https://icebearhound.github.io" && url.pathname === "/CampusLink/" &&
        !url.search && /^#(?:code|invite|room)=/.test(url.hash)) receiveInvite(url);
  } catch { error("请粘贴完整的 CampusLink 网页配对链接。"); }
});
window.addEventListener("hashchange",readFragment);
void loadWorkspace();
readFragment();
workState();
tellDesktop("ready");
if ("serviceWorker" in navigator) void navigator.serviceWorker.register("./sw.js").catch(() => {});
