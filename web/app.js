import qrcode from "qrcode-generator";
import { setupWebInstall, setupWebUpdates } from "./install.js";
import { fileIcon, icon } from "./icons.js";
import { setupPreferences } from "./preferences.js";
import { setupFinder } from "./finder.js";
import { confirmAction } from "./confirm.js";
import { checkPairingService, Pairing } from "./pairing.js";
import { pairingScanner } from "./qr-scanner.js";
import { pairCodeField } from "./pair-code.js";
import { cleanName, codePattern, confirmationBytes, inviteUrl, packFolder, pairingTarget, parseInvite } from "./protocol.js";
import { droppedFiles, localPath, saveFile, saveFiles } from "./workspace.js";
import { workspaceFeedback, workspacePanel } from "./workspace-panel.js";
import { activityPanel } from "./activity-panel.js";
import { $, addButton, hidden, text, toast, trackNavigation } from "./ui.js";
import { bytes, Transfers } from "./transfers.js";
import { clipboardPanel } from "./clipboard-panel.js";
import { Mesh } from "./mesh.js";
import { receiveStore } from "./storage.js";

const desktop = window.chrome?.webview;
const tellDesktop = message => desktop?.postMessage("campuslink:" + message);
if (desktop) document.documentElement.dataset.embedded = "true";
else { setupWebInstall(); trackNavigation(); }
let ticketLink = "", folderBusy = false, pairing, primaryTransfers, mesh;
let cloudAvailable, cloudCheck;
function setCloudAvailability(available) {
  cloudAvailable = available;
  $("create").toggleAttribute("data-unavailable",!available);
  text("create-detail",available ? "分享二维码、配对码或链接" : "配对服务不可用 · 点击查看");
}
function refreshCloudAvailability() {
  cloudCheck ??= checkPairingService().then(available=>{
    setCloudAvailability(available);
    return available;
  }).finally(()=>{ cloudCheck=undefined; });
  return cloudCheck;
}
const status = (value, on = false) => { text("connection",value); $("connection").dataset.on = on; };
const error = message => {
  const id = $("pair-dialog").open ? "dialog-error" : "pair-error";
  text(id,message); hidden(id,!message);
};
const targetHint = message => { text("target-hint",message); hidden("target-hint",!message); };
const note = message => text("notice",message);
const clipboard = clipboardPanel(() => soloPeer()?.engine.link?.clipboard,() => soloPeer()?.name,(kind,blob) => {
  soloPeer()?.engine.queue([{kind:"clipboard-" + kind,blob,name:kind === "text" ? "剪贴板文本.txt" : "剪贴板图片.png"}]);
},()=>usablePeers().length);
const workState = () => {
  $("choose-files").disabled = folderBusy;
  hidden("dismiss-import",folderBusy);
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
let scene = "", sceneEpoch = 0, ticketTimer, opener, disconnectPeer, manualLink = "";
let offlineAttempt = false;
const dialogParts = ["join-form","ticket","ticket-link-field","approval","manual","disconnect-actions","failure-actions","pair-progress","dialog-foot","cloud-alternative","cloud-unavailable"];
const feedback = message => text("pair-feedback",message);
function renderPair(next, title, message, icon, parts = []) {
  const changed = scene !== next;
  if (changed) sceneEpoch++;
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
  sceneEpoch++;
  scene = "";
  disconnectPeer = undefined;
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
function openJoin(value = "", hint = "") {
  $("code").value = value;
  $("code").setSelectionRange(value.length,value.length);
  refreshCode();
  targetHint(hint);
  renderPair("join","加入配对","输入配对码，或粘贴在线或离线邀请链接。",
    "enter",["join-form"]);
}
// iPad can identify as macOS; its touch capability still exposes the scanner.
const touch = navigator.maxTouchPoints > 0 || matchMedia("(any-pointer: coarse)").matches;
hidden("scan-open",Boolean(desktop) || !touch);
if (touch) text("send-title","添加文件到工作区");
const closeScanner = pairingScanner({
  onFound(target) {
    if (target.room) fillRoomInvite(target.room);
    else if (target.code) openJoin(target.code,"已识别配对码。确认来源后加入。");
    else openJoin(target.link,"来自「" + target.invite.name + "」的离线邀请。确认来源后加入。");
  },
  onManual:() => openJoin()
});
function startDirect(mode, inviteOrCode, target) {
  if (pairing?.active && !pairing.active.connected) throw new Error("请先完成或取消正在进行的配对。");
  let peer;
  let session;
  const ready = () => session.markConnected();
  const usePrimary = primaryTransfers.link?.channel.readyState !== "open" && ![...mesh.rooms].some(r=>[...r.peers.values()].some(p=>p.engine === primaryTransfers));
  const engine = usePrimary ? primaryTransfers : directEngine(ready);
  if (usePrimary) engine.ready = ready;
  else mesh.history.add(engine);
  session = pairing = new Pairing({
    live: pairLive,
    availability: setCloudAvailability,
    diagnostics: () => hidden("last-pair-debug",false),
    reset(message, wasConnected) {
      if (peer) target.peers.delete(peer.id);
      if (!usePrimary && !engine.rows.size) mesh.history.delete(engine);
      if (pairing === session && !wasConnected) {
        tellDesktop("idle");
        ticketLink = "";
        if (message && dialog.open) {
          renderPair("failure","配对未完成",message,"alert",["failure-actions"]);
          hidden("try-offline",offlineAttempt);
        } else {
          closePair();
          error(message);
        }
      } else if (wasConnected && mesh.room === target) {
        tellDesktop("idle");
        note(message || "已断开。重新配对后可继续未完成的传输。");
      }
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
      if (!target) target = mesh.local();
      engine.recipient = name || "对方设备";
      peer = {id:crypto.randomUUID(),name:engine.recipient,state:"已直连",engine,
        local:true,stop:()=>session.stop()};
      if (!mesh.addLocal(target,peer)) { session.stop(); return; }
      ticketLink = "";
      closePair();
      $("stop")?.focus();
      workState();
      note("");
    },
    path(family) {
      if (!peer) return;
      peer.state = family ? family+" 直连" : "已直连";
      renderRoom();
    }
  }, (channel, traceHandshake) => engine.attach(channel,traceHandshake));
  if (mode === "manual") return session.manual(deviceName(),inviteOrCode);
  return session.cloud(mode,deviceName(),inviteOrCode,beginRoom);
}

async function commitFile(row,blob) {
  const file = await saveFile(row.relative ?? row.name,blob,{store:row.store});
  row.savedPath = file.path;
  row.savedFile = file;
  workspace.add(file);
}
let lastImported = [], lastImportShared = false;
const engines = () => [primaryTransfers,...mesh.history];
const workspace = workspacePanel({
  send:openRoomSend,
  inUse(batch) {
    const sources = new Set(batch.map(file=>file.blob).filter(Boolean));
    return engines().some(engine=>{
      const blocked = engine.folderBlockers();
      return [...engine.rows.values()].some(row=>row.dir === "out" && sources.has(row.blob) &&
        (!["canceled","skipped","done"].includes(row.status) || blocked.has(row)));
    });
  },
  onRemove(batch) {
    const removed = new Set(batch);
    const sources = new Set(batch.map(file=>file.blob).filter(Boolean));
    lastImported = lastImported.filter(file=>!removed.has(file));
    hidden("room-import-send",!lastImported.length || !usablePeers().length || lastImportShared);
    for (const engine of engines()) for (const row of engine.rows.values()) {
      if (removed.has(row.savedFile)) row.savedFile = undefined;
      if (row.dir === "out" && row.status === "canceled" && sources.has(row.blob)) {
        row.blob = null;
      }
    }
    paint();
  }
});
const paint = activityPanel(engines,{copy,copyImage,reveal:workspace.reveal,remove:workspace.remove,afterClear:pruneHistory});
mesh = new Mesh(renderRoom,paint,commitFile,receiveStore,clipboard);
primaryTransfers = directEngine(()=>{});
let roomFiles = [], roomOpener, roomSendScope, recipientSnapshot, recipientSignature;
let paintedRoster, groupOptions;
function usablePeers() { return [...(mesh?.room?.peers.values() ?? [])].filter(p=>!p.ended && p.engine.link?.peer); }
function soloPeer() { const peers=usablePeers(); return peers.length === 1 ? peers[0] : undefined; }
const roomDialog = $("room-send");
const confirmRecipient = () => $("confirm-recipient").checked;
function renderRoom(message) {
  const room = mesh.room, solo = soloPeer(), peers = usablePeers();
  $("create").disabled = !!pairing?.active && !pairing.active.connected || [...mesh.rooms].some(r=>r.state === "opening");
  const options = [...mesh.rooms].map(r=>[r.id,r.name+(r.pending.length ? " · "+r.pending.length+" 个加入请求" : "")]);
  const optionSignature = JSON.stringify(options);
  if (optionSignature !== groupOptions) {
    groupOptions = optionSignature;
    $("group-select").replaceChildren(...options.map(([value,label])=>new Option(label,value)));
  }
  $("group-select").value = room?.id ?? "";
  hidden("group-switch",options.length < 2);
  hidden("room-active",!room);
  clipboard.changed();
  const mode = peers.map(p=>p.id);
  workspace.setRecipients(mode);
  hidden("room-import-send",!lastImported.length || !peers.length || lastImportShared);
  text("import-hint",solo && confirmRecipient() ? "添加后先核对文件，确认后再发给「" + solo.name + "」。" :
    solo ? "添加后会直接发给「" + solo.name + "」。" +
    (solo.engine.autoAccept ? "超过 100 MB 需对方确认。" : "需对方确认接收。") :
    peers.length ? "当前组有 " + peers.length + " 台设备在线，添加后可选择接收方。" :
    "未连接时，文件只保存在本机浏览器。");
  if (message !== undefined) error(message);
  if (roomDialog.open && room !== roomSendScope) roomDialog.close();
  if (!room) {
    paintedRoster = undefined;
    if (!pairing?.active || pairing.active.connected) status("未连接");
    paint();
    return;
  }
  text("room-title",room.name);
  if (!pairing?.active || pairing.active.connected)
    status(solo ? solo.state : peers.length ? "设备组 · "+peers.length+" 台已直连" :
      room.state === "pending" ? "等待加入" : "未连接",peers.length>0);
  text("room-status",room.message || (room.state === "opening" ? "正在连接房间服务…" :
    room.state === "pending" ? "等待房主允许…" :
    solo ? "已建立加密直连。" : peers.length > 1 ? "可单发或发给全部已直连的设备。" : "等待其他设备加入。"));
  const canInvite = room.ticket?.owner && !room.signalingEnded && room.state === "active";
  const invite = canInvite && room.inviting && room.showInvite;
  hidden("room-add",Boolean(room.ticket) && !canInvite);
  $("room-add").disabled = Boolean(room.renewing || room.state === "opening" || pairing?.active && !pairing.active.connected);
  $("room-offline").disabled = Boolean(room.state === "opening" || room.state === "pending" || pairing?.active && !pairing.active.connected);
  $("room-add").setAttribute("aria-expanded",String(Boolean(invite)));
  text("room-add-label",!room.ticket ? "在线组邀请" : room.renewing ? "正在更新…" : !room.inviting ? "更新邀请" : invite ? "收起邀请" : "邀请设备");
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
  const signature = JSON.stringify([room.id,room.pending,[...room.peers.values()].map(p=>[p.id,p.state]),mode]);
  if (signature !== paintedRoster) {
    paintedRoster = signature;
    $("room-roster").replaceChildren();
    for (const p of room.pending) {
      const li = document.createElement("li"), actions = document.createElement("div");
      li.textContent = p.name+" · 请求加入";
      actions.className = "actions";
      const decide = allow => mesh.decide(room,p.id,allow).catch(e=>error(e.message));
      addButton(actions,"允许加入",()=>decide(true),true,"check");
      addButton(actions,"拒绝",()=>decide(false),false,"close");
      li.append(actions); $("room-roster").append(li);
    }
    for (const p of room.peers.values()) {
      const li = document.createElement("li");
      const name = document.createElement("span");
      name.textContent = p.name+" · "+p.state;
      li.append(name);
      if (peers.includes(p)) {
        const button = addButton(li,"断开连接",()=>{
          disconnectPeer = p;
          renderPair("disconnect","断开连接？","将断开与「"+p.name+"」的连接。已保存的文件会保留。","link",["disconnect-actions"]);
        },false,"close");
        if (p === solo) button.id = "stop";
      }
      $("room-roster").append(li);
    }
  }
  if (roomDialog.open) renderRecipients();
  paint();
}
async function openRoomSend(files,opener,review = confirmRecipient()) {
  const peers = usablePeers();
  if (!peers.length || !files.length) { note("当前没有可用的接收设备。"); return; }
  if (peers.length === 1 && !review) {
    const {engine} = peers[0];
    toast(await sendWorkspace(files,engine.link,engine) ? "已向「" + peers[0].name + "」发出文件邀请。" : "设备已断开。");
    return;
  }
  roomFiles = files; roomOpener = opener;
  roomSendScope = mesh.room;
  // The confirmation applies to these connections, never a newly joined or reconnected peer.
  recipientSnapshot = new Map(peers.map(p=>[p,p.engine.link]));
  recipientSignature = undefined;
  $("room-recipient-options").replaceChildren();
  text("room-send-title",peers.length === 1 ? "确认接收设备" : "选择接收设备");
  text("room-send-count",roomSendScope.name+" · "+files.length+" 个文件 · "+bytes(files.reduce((n,f)=>n+f.blob.size,0)));
  $("room-send-files").replaceChildren(...files.map(file=>{
    const li = document.createElement("li"), name = document.createElement("span"), size = document.createElement("small");
    name.textContent = file.path;
    size.textContent = bytes(file.blob.size);
    li.append(fileIcon(file.path),name,size);
    return li;
  }));
  renderRecipients();
  roomDialog.showModal();
  $("room-send-title").focus();
}
const eligibleRecipients = () => roomSendScope === mesh.room ? usablePeers().filter(p=>recipientSnapshot?.get(p) === p.engine.link) : [];
const selectedRecipients = () => [...$("room-recipient-options").querySelectorAll("input:checked")].map(i=>i.value);
function renderRecipients() {
  const list = $("room-recipient-options");
  const peers = eligibleRecipients();
  const signature = JSON.stringify(peers.map(p=>[p.id,p.name]));
  if (signature === recipientSignature) return;
  const single = recipientSignature === undefined && recipientSnapshot.size === 1;
  recipientSignature = signature;
  const old = selectedRecipients();
  const focused = list.contains(document.activeElement) ? document.activeElement.value : undefined;
  list.replaceChildren();
  function option(id,title,detail) {
    const row = document.createElement("label");
    row.className = "recipient-option";
    const tile = document.createElement("span"), copy = document.createElement("span");
    const name = document.createElement("strong"), hint = document.createElement("small");
    const radio = document.createElement("input");
    tile.className = "tile";
    tile.append(icon("monitor"));
    name.id = "recipient-name-" + list.children.length;
    name.textContent = title;
    hint.textContent = detail;
    copy.append(name,hint);
    radio.type = "checkbox";
    radio.name = "room-recipient";
    radio.value = id;
    radio.checked = single || old.includes(id);
    radio.setAttribute("aria-labelledby",name.id);
    row.append(tile,copy,radio);
    list.append(row);
    if (focused === id) radio.focus();
  }
  for (const p of peers) option(p.id,p.name,"已直连");
  if (focused && !list.contains(document.activeElement)) $("room-send-title").focus();
  const lost = old.length > selectedRecipients().length;
  hidden("room-send-all",peers.length <= 1);
  if (lost) for (const box of list.querySelectorAll("input")) box.checked = false;
  text("room-recipient-status",peers.length ? (lost ? "所选设备已断开，请重新选择。" : "") : "没有可发送的直连设备。");
  hidden("room-recipient-status",peers.length>0 && !lost);
  $("room-send-confirm").disabled = !selectedRecipients().length;
}
roomDialog.addEventListener("close",()=>{
  if (roomDialog.open) return;
  if (!document.querySelector("dialog[open]")) roomOpener?.focus({preventScroll:true});
  roomFiles = [];
  roomOpener = undefined;
  roomSendScope = undefined;
  recipientSnapshot = undefined;
  $("room-send-files").replaceChildren();
  $("room-recipient-options").replaceChildren();
});
function directEngine(ready) {
  const engine = new Transfers(paint, ready, (id,size,budget,kind)=>mesh.receiveStorage(engine.session+"-"+id,size,budget,kind),
    clipboard, commitFile);
  return engine;
}
async function copy(value, field) {
  try { await navigator.clipboard.writeText(value); toast("已复制。"); }
  catch {
    if (field?.select) {
      field.focus(); field.select();
    }
    else if (field) {
      const selection = window.getSelection();
      if (selection) { const range = document.createRange(); range.selectNodeContents(field); selection.removeAllRanges(); selection.addRange(range); }
    }
    toast("浏览器未允许自动复制。请选中文字后手动复制。");
  }
}
async function copyImage(blob) {
  try { await navigator.clipboard.write([new ClipboardItem({"image/png":new Blob([blob],{type:"image/png"})})]); toast("已复制图片。"); }
  catch { toast("浏览器未允许复制图片，可先保存文件。"); }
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
$("name").addEventListener("change",()=>{ $("name").value = deviceName(); });
$("name").addEventListener("keydown",e=>{
  if (e.key === "Enter" && !e.isComposing) {
    e.preventDefault();
    $("name").blur();
    toast("下次配对时显示为「"+$("name").value+"」。");
  }
});
function closeOrCancel() {
  if (pairing?.active && !pairing.active.connected) pairing.stop();
  else closePair();
}
dialog.addEventListener("cancel", e => { e.preventDefault(); closeOrCancel(); });
handle("close-pair",closeOrCancel);
handle("cancel-pair",closeOrCancel);
function createOnline() {
  offlineAttempt = false;
  return startDirect("host");
}
handle("create",() => {
  if (cloudAvailable !== false) return createOnline();
  renderPair("unavailable","暂时无法创建配对",
    "无法连接 Cloudflare 配对服务。检查网络后重试，也可以直接使用离线配对。","alert",["cloud-unavailable"]);
});
handle("retry-cloud",async e=>{
  const button=e.currentTarget, epoch=sceneEpoch;
  button.disabled=true;
  feedback("正在重新检测配对服务…");
  try {
    const available=await refreshCloudAvailability();
    if (sceneEpoch !== epoch || !dialog.open) return;
    if (available) await createOnline();
    else feedback("仍无法连接，可以改用离线配对。");
  } finally { button.disabled=false; }
});
handle("group-create",()=>mesh.local());
handle("group-select",e => mesh.select([...mesh.rooms].find(r=>r.id===e.target.value)),"change");
handle("join-open",() => openJoin());
handle("join-form",e => {
  e.preventDefault();
  const target = pairingTarget($("code").value,location.href);
  if (target.room) { closePair(); return beginRoom(target.room); }
  if (target.code) {
    offlineAttempt = false;
    return startDirect("join",target.code);
  }
  if (target.invite.type === "answer") throw new Error("请把应答粘贴到发起方的离线配对弹窗。");
  offlineAttempt = true;
  return startDirect("manual",target.invite);
},"submit");
codeField.addEventListener("input",() => { refreshCode(); targetHint(""); error(""); feedback(""); });
$("manual-input").addEventListener("input",() => { error(""); feedback(""); });
handle("approve",() => pairing.decide(true));
handle("deny",() => pairing.decide(false));
handle("keep-connected",closePair);
handle("disconnect",() => {
  const peer = disconnectPeer;
  closePair();
  if (peer && usablePeers().includes(peer)) mesh.finish(peer,"连接已断开");
});
const startOffline = () => { offlineAttempt = true; return startDirect("manual"); };
handle("manual-open",startOffline);
handle("room-offline",() => { offlineAttempt = true; return startDirect("manual",undefined,mesh.room); });
handle("unavailable-offline",startOffline);
handle("cloud-offline",() => { pairing.stop(); return startOffline(); });
handle("try-offline",startOffline);
handle("return-options",closePair);
handle("manual-form",e => { e.preventDefault(); return pairing.apply($("manual-input").value); },"submit");

const diagnosticsDialog = $("diagnostics-dialog");
function fillDiagnostics() {
  const report = pairing?.lastDiagnostics?.format(document.querySelector("footer .version").textContent.trim());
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
  const field = $(id), epoch = sceneEpoch;
  feedback(""); error("");
  field.focus();
  let value;
  try { value = (await navigator.clipboard.readText()).trim(); }
  catch { if (sceneEpoch === epoch) feedback("浏览器未允许读取剪贴板，请在输入框手动粘贴。"); return; }
  if (sceneEpoch !== epoch || !dialog.open) return;
  if (!value) { feedback("剪贴板里没有文字。"); return; }
  if (value.length > field.maxLength) { error("内容太长，请只粘贴一条配对链接。"); return; }
  field.value = value;
  if (id === "code") { refreshCode(); targetHint(""); }
}
async function copyPair(value, field, label) {
  const current = sceneEpoch;
  try {
    await navigator.clipboard.writeText(value);
    if (sceneEpoch === current) { hidden("ticket-link-field",true); hidden("manual-output",true); feedback("已复制" + label + "。"); }
  } catch {
    if (sceneEpoch !== current) return;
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

async function sendWorkspace(files, link, engine) {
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

let importing;
handle("cancel-import",()=>importing?.abort());
function captureTarget() {
  const peer = soloPeer();
  return {peer,link:peer?.engine.link,room:mesh.room,review:confirmRecipient()};
}
async function importFiles(read,target = captureTarget()) {
  if (folderBusy) return;
  const {peer,link,room,review} = target;
  folderBusy = true; workState();
  importing = new AbortController();
  const {signal} = importing;
  hidden("cancel-import",false);
  lastImported = [];
  lastImportShared = false;
  hidden("room-import-send",true);
  note("");
  const meter = $("import-progress");
  const files = [];
  workspaceFeedback("workspace-import","loading","正在存入工作区","正在读取文件和文件夹…");
  meter.removeAttribute("value"); meter.hidden = false;
  try {
    const entries = await read();
    if (!entries.length) { workspaceFeedback("workspace-import","empty","没有可添加的文件","空文件夹会跳过。"); return; }
    signal.throwIfAborted();
    if (entries.length > 5000) throw new Error("一次最多添加 5000 个文件。");
    const total = entries.reduce((n,f)=>n+f.blob.size,0);
    meter.max = total || entries.length;
    text("import-detail","共 " + entries.length + " 项，正在保存…");
    let saved = 0, last = -Infinity;
    const progress = n => {
      if (n && performance.now()-last < 80) return;
      last = performance.now();
      meter.value = total ? saved+n : files.length;
      text("import-detail",files.length + " / " + entries.length + " 项 · " + bytes(saved+n) + " / " + bytes(total));
    };
    for await (const file of saveFiles(entries,{signal,progress})) {
      files.push(file);
      saved += file.blob.size;
      progress(0);
    }
    signal.throwIfAborted();
    hidden("cancel-import",true);
    const sameTarget = !!link && peer === soloPeer() && link === peer.engine.link && room === mesh.room;
    const shouldReview = review || confirmRecipient();
    lastImportShared = sameTarget && !shouldReview && await sendWorkspace(files,link,peer.engine);
    const sharing = lastImportShared;
    workspaceFeedback("workspace-import","saved","已存入共享工作区",files.length + " 项 · " + (sharing ? "发送进度见传输记录" : "保留在本机"));
    meter.hidden = true;
    if (sameTarget && shouldReview && !document.querySelector("dialog[open]"))
      await openRoomSend(files,$("room-import-send"),true);
  } catch (e) {
    if (signal.aborted) workspaceFeedback("workspace-import","empty","已取消添加","已保存 " + files.length + " 项，未发给其他设备。");
    else workspaceFeedback("workspace-import","error","操作未完成",(files.length ? "已保存 " + files.length + " 项。" : "") + e.message);
  } finally {
    importing = null;
    hidden("cancel-import",true);
    for (const file of files) workspace.add(file);
    if (target.localOnly && files.length === 1) workspace.reveal(files[0]);
    lastImported = files;
    hidden("room-import-send",!files.length || !usablePeers().length || lastImportShared);
    meter.hidden = true;
    folderBusy = false;
    workState();
  }
}
handle("dismiss-import",()=>hidden("workspace-import",true));
const pickerTargets = new WeakMap();
for (const [button,input] of [["choose-files","files"],["choose-folder","folders"]]) {
  handle(button,()=>{
    pickerTargets.set($(input),captureTarget());
    $(input).click();
  });
  $(input).addEventListener("cancel",()=>pickerTargets.delete($(input)));
}
function pick(e) {
  const files = [...e.target.files];
  const target = pickerTargets.get(e.target);
  pickerTargets.delete(e.target);
  e.target.value = "";
  return importFiles(() => files.map(blob => ({blob,relative:localPath(blob.webkitRelativePath || blob.name)})),target);
}
handle("files",pick,"change",note);
handle("folders",pick,"change",note);
$("workspace").addEventListener("dragover",e => {
  if (!e.dataTransfer.types.includes("Files")) return;
  e.preventDefault(); e.dataTransfer.dropEffect = folderBusy ? "none" : "copy"; $("drop").dataset.over = !folderBusy;
});
$("workspace").addEventListener("dragleave",e => {
  if (!$("workspace").contains(e.relatedTarget)) $("drop").dataset.over = false;
});
handle("workspace",e => {
  if (!e.dataTransfer.types.includes("Files")) return;
  e.preventDefault(); $("drop").dataset.over = false;
  return importFiles(() => droppedFiles(e.dataTransfer));
},"drop",note);
window.addEventListener("dragover",e => { if (e.dataTransfer.types.includes("Files")) e.preventDefault(); });
window.addEventListener("drop",e => { if (e.dataTransfer.types.includes("Files")) e.preventDefault(); });
// Only a user-initiated paste supplies files here. Don't request clipboard read
// permission, consume text meant for an editor, or auto-send a pasted batch.
document.addEventListener("paste",e=>{
  if (e.defaultPrevented || !e.clipboardData?.files.length || document.querySelector("dialog[open]") ||
    !(e.target instanceof Element) || e.target.closest("input,textarea,select,[contenteditable],#clipboard-tool")) return;
  if (!$("workspace").contains(e.target) && e.target !== document.body) return;
  e.preventDefault();
  if (folderBusy) { toast("正在添加文件，请稍后再粘贴。"); return; }
  void importFiles(()=>droppedFiles(e.clipboardData),{localOnly:true});
  $("workspace-title").scrollIntoView({block:"start"});
});

function pruneHistory() {
  for (const engine of mesh.history)
    if (!engine.link && !engine.rows.size && ![...mesh.rooms].some(r=>[...r.peers.values()].some(p=>p.engine===engine))) mesh.history.delete(engine);
}
function beginRoom(code, target) {
  if (pairing?.active && !pairing.active.connected) throw new Error("请先完成或取消正在进行的配对。");
  error("");
  return mesh.start(deviceName(),code,target);
}
handle("room-copy",async ()=>{
  const input = $("room-link");
  try { await navigator.clipboard.writeText(input.value); toast("已复制设备组邀请链接。"); }
  catch { input.hidden = false; input.focus(); input.select(); }
});
const groupEditor = $("group-editor"), groupNameDialog = $("group-name-dialog");
let naming;
const selectedGroups = () => new Set([...$("group-options").querySelectorAll("input:checked")].map(i=>i.value));
function syncGroupActions() {
  const count = selectedGroups().size;
  $("group-rename-one").disabled = count !== 1;
  $("group-delete").disabled = !count;
}
function renderGroupEditor(selected = selectedGroups()) {
  const list = $("group-options");
  list.replaceChildren();
  hidden("group-empty",mesh.rooms.size !== 0);
  for (const room of mesh.rooms) {
    const row = document.createElement("label");
    row.className = "recipient-option";
    const tile = document.createElement("span"), title = document.createElement("strong"), check = document.createElement("input");
    tile.className = "tile"; tile.append(icon("devices"));
    title.textContent = room.name;
    const copy = document.createElement("span"), count = document.createElement("small");
    count.textContent = [...room.peers.values()].filter(p=>!p.ended && p.engine.link?.peer).length+" 台已连接设备";
    copy.append(title,count);
    title.id = "group-name-"+room.id;
    check.setAttribute("aria-labelledby",title.id);
    check.type = "checkbox"; check.value = room.id; check.checked = selected.has(room.id);
    row.append(tile,copy,check); list.append(row);
  }
  syncGroupActions();
}
async function deleteGroups(groups,opener) {
  groups = groups.filter(r=>mesh.rooms.has(r));
  if (!groups.length || !await confirmAction(groups.length === 1 ? "删除设备组？" : "删除所选的 "+groups.length+" 个设备组？",
    "所选组的连接和邀请会结束，已保存的文件不受影响。","删除",opener,groups)) return;
  for (const group of groups) mesh.stop(group);
  if (groupEditor.open) renderGroupEditor(new Set());
}
function renameGroup(room) {
  if (!room) return;
  naming = room;
  $("group-name").value = room.name;
  groupNameDialog.showModal();
  $("group-name").select();
}
handle("group-edit",()=>{
  renderGroupEditor(new Set(mesh.room ? [mesh.room.id] : []));
  groupEditor.showModal();
});
handle("group-options",syncGroupActions,"change");
handle("group-new",()=>{ const room=mesh.local(); renderGroupEditor(new Set([room.id])); });
handle("group-rename-one",()=>renameGroup([...mesh.rooms].find(r=>selectedGroups().has(r.id))));
handle("room-rename",()=>renameGroup(mesh.room));
handle("group-delete",e=>deleteGroups([...mesh.rooms].filter(r=>selectedGroups().has(r.id)),e.currentTarget));
handle("group-name-form",e=>{
  if (e.submitter?.formMethod === "dialog") return;
  e.preventDefault();
  const name = cleanName($("group-name").value);
  if (!name) { $("group-name").focus(); return; }
  if (mesh.rooms.has(naming)) naming.customName = name;
  groupNameDialog.close();
  if (groupEditor.open) renderGroupEditor();
  renderRoom();
},"submit");
groupNameDialog.addEventListener("close",()=>{ naming = undefined; });
handle("room-leave",e=>deleteGroups([mesh.room],e.currentTarget));
handle("room-add",async ()=>{
  const room=mesh.room;
  if (room?.ticket) await mesh.invite(room);
  else if (room) await beginRoom(undefined,room);
});
handle("room-renew",async e=>{
  const room = mesh.room;
  if (await confirmAction("换新邀请码？","原链接和二维码将失效，已连接的设备不受影响。","换新邀请码",e.currentTarget))
    await mesh.invite(room,true);
});
handle("room-import-send",e=>openRoomSend(lastImported,e.currentTarget));
handle("room-send-peers",()=>{
  $("room-send-confirm").disabled = !selectedRecipients().length;
  hidden("room-recipient-status",true);
},"change");
handle("room-send-all",()=>{
  for (const checkbox of $("room-recipient-options").querySelectorAll("input")) checkbox.checked = true;
  $("room-send-confirm").disabled = !selectedRecipients().length;
  hidden("room-recipient-status",true);
});
handle("room-send-confirm",async ()=>{
  const selected = selectedRecipients();
  const targets = eligibleRecipients().filter(p=>selected.includes(p.id));
  if (!targets.length || targets.length !== selected.length) { renderRecipients(); return; }
  const files = roomFiles;
  roomDialog.close();
  const sent = await sendTo(files,targets);
  if (sent && files === lastImported && targets.length === 1 && usablePeers().length === 1) {
    lastImportShared = true;
    hidden("room-import-send",true);
    text("import-detail",files.length+" 项 · 发送进度见传输记录");
  }
});
async function sendTo(files,targets) {
  const errors = [];
  await Promise.all(targets.map(async p => {
    try {
      if (!await sendWorkspace(files,p.engine.link,p.engine)) throw new Error("设备已断开。");
    } catch (e) { errors.push(p.name+"："+e.message); }
  }));
  if (errors.length) note(errors.join("；"));
  else toast("已向 "+targets.length+" 台设备发出文件邀请。");
  return errors.length === 0;
}

window.addEventListener("pagehide",()=>mesh.stopAll());

function fillRoomInvite(code) {
  if (pairing?.active && !pairing.active.connected) { error("请先完成或取消正在进行的配对。"); return; }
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
  const invite = hash.startsWith("invite=") ? parseInvite(url.href) : null;
  if (invite?.type === "answer" && pairing?.active?.mode === "manual-host" && pairing.active.id === invite.id) {
    $("manual-input").value = url.href;
    error("");
    $("manual-apply").focus();
    return;
  }
  if (pairing?.active && !pairing.active.connected) { error("请先完成或取消当前配对。"); return; }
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
const openSettings = setupPreferences({clipboard,workspace,refresh:()=>renderRoom()});
setupFinder(workspace,openSettings);
readFragment();
workState();
tellDesktop("ready");
void refreshCloudAvailability();
window.addEventListener("online",()=>void refreshCloudAvailability());
window.addEventListener("offline",()=>void refreshCloudAvailability());
document.addEventListener("visibilitychange",()=>{
  if (!document.hidden) void refreshCloudAvailability();
});
setInterval(()=>{ if (!document.hidden) void refreshCloudAvailability(); },25_000);
if ("serviceWorker" in navigator) void setupWebUpdates();
