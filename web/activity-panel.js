import { icon } from "./icons.js";
import { $, addButton, hidden, text } from "./ui.js";
import { largeClipboard } from "./protocol.js";
import { bytes } from "./transfers.js";

const names = {
  queued:"排队中",hashing:"正在校验源文件",offered:"等待对方接收",waiting:"等待你接收",opening:"准备接收",
  sending:"发送中",receiving:"接收中",checking:"正在校验",paused:"已暂停",interrupted:"已中断",done:"已完成",canceled:"已取消",skipped:"已拒绝"
};

const pageSize = 50;
function category(status) {
  if (["done","canceled","skipped"].includes(status)) return "ended";
  return ["waiting","paused","interrupted"].includes(status) ? "action" : "active";
}
function priority({row}) {
  if (row.status === "waiting") return 0;
  if (row.status === "queued") return 2;
  return category(row.status) === "ended" ? 3 : 1;
}
function addLink(parent,row,url) {
  const link = document.createElement("a");
  link.className = "action-link";
  link.append(icon("download"),"保存文件");
  link.href = url;
  link.download = row.name;
  parent.append(link);
}

export function activityPanel(engines,{copy,copyImage,reveal}) {
  const rows = new Map(), list = $("transfers");
  const filters = [...$("activity-filters").querySelectorAll("button")];
  let filter = "all", limit = pageSize, queued = false;

  function select(next) {
    filter = next;
    limit = pageSize;
    for (const button of filters) button.setAttribute("aria-pressed",String(button.dataset.filter === filter));
    schedule();
  }
  for (const button of filters) button.onclick = () => select(button.dataset.filter);
  $("activity-reset").onclick = () => { select("all"); filters[0].focus(); };
  $("activity-more").onclick = () => {
    const first = limit;
    limit += pageSize;
    schedule();
    requestAnimationFrame(()=>list.children[first]?.querySelector("button, a")?.focus());
  };
  $("incoming-link").onclick = () => {
    select("all");
    requestAnimationFrame(()=>$("activity-title").focus());
  };

  // A folder can enqueue thousands of files synchronously. Reconcile only the
  // visible page once per frame; the transport continues in background tabs.
  function schedule() {
    if (!queued) requestAnimationFrame(render);
    queued = true;
  }
  function render() {
    queued = false;
    const recent = engines().flatMap(engine=>[...engine.rows.values()].map(row=>({row,engine})));
    const counts = {all:recent.length,active:0,action:0,ended:0};
    for (const {row} of recent) counts[category(row.status)]++;
    if (!recent.length && filter !== "all") select("all");
    const entries = filter === "all" ? recent : recent.filter(({row})=>category(row.status) === filter);
    entries.sort((a,b)=>priority(a)-priority(b) || b.row.sequence-a.row.sequence);
    const visible = entries.slice(0,limit), displayed = new Set(visible.map(entry=>entry.row));
    for (const [row,ui] of rows) {
      if (displayed.has(row)) continue;
      if (ui.url) URL.revokeObjectURL(ui.url);
      ui.li.remove();
      rows.delete(row);
    }
    visible.forEach(paintRow);
    const waiting = recent.filter(({row})=>row.status === "waiting");
    text("incoming-link",waiting.some(({row})=>row.kind==="file") ? "有文件等待接收" : "有剪贴板等待接收");
    hidden("incoming-link",!waiting.length);
    const open = counts.active + counts.action;
    text("activity-badge",open > 99 ? "99+" : String(open));
    hidden("activity-badge",!open);
    hidden("empty",!!recent.length);
    hidden("activity-filters",!recent.length);
    hidden("activity-more",entries.length <= limit);
    hidden("activity-empty",!recent.length || !!entries.length);
    hidden("clear-history",!counts.ended);
    for (const button of filters) {
      const n = counts[button.dataset.filter];
      if (button.dataset.count !== String(n)) button.dataset.count = n;
    }
  }

  function paintRow({row,engine},index) {
    let ui = rows.get(row);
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
      rows.set(row,ui = {li,body,title,sub,actions,progress});
    }
    const at = list.children[index];
    if (at !== ui.li) list.insertBefore(ui.li,at ?? null);
    if (ui.li.dataset.status !== row.status) ui.li.dataset.status = row.status;
    const folderOffer = row.dir === "in" && row.status === "waiting" && row.group;
    const title = folderOffer ? row.relative.split("/")[0] : row.savedPath ?? row.relative ?? row.name;
    if (ui.title.textContent !== title) ui.title.textContent = title;
    const time = row.started ? (performance.now()-row.started)/1000 : 0;
    const speed = time > .3 ? (row.count-row.startCount)/time : 0;
    const info = ["sending","receiving"].includes(row.status) && speed > 0 ?
      " · " + bytes(speed) + "/s · 约 " + Math.ceil((row.size-row.count)/speed) + " 秒" : "";
    const details = (row.dir === "in" ? "接收" : "发送") + " · " + (row.recipient ? row.recipient + " · " : "") + names[row.status] + " · " +
      (folderOffer ? "整个文件夹 · " + bytes(row.group.size) : (row.count > 0 && row.count < row.size ? bytes(row.count) + " / " : "") + bytes(row.size))
      + info + (row.detail ? " · " + row.detail : "") + (row.savedPath && !row.savedFile ? " · 已从本机移除" : "");
    if (ui.sub.textContent !== details) ui.sub.textContent = details;
    ui.progress.max = Math.max(1,row.size);
    ui.progress.value = row.status === "done" ? ui.progress.max : row.count;
    ui.progress.hidden = !["sending","receiving","checking","paused","interrupted"].includes(row.status);
    const current = row.peer === engine.link?.peer && engine.link?.channel.readyState === "open";
    const canRetry = current && engine.canRetry(row);
    const canAbandon = row.dir === "out" && row.status === "canceled" && !!row.group && !!row.blob;
    const key = row.status + current + canRetry + canAbandon + !!row.savedFile;
    if (ui.key === key) return;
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
      addButton(ui.actions,row.status === "paused" ? "继续" : "重试",() => engine.retry(row),true,row.status === "paused" ? "play" : "refresh");
    if (["queued","hashing","offered","sending","receiving"].includes(row.status))
      addButton(ui.actions,"暂停",() => engine.pause(row),false,"pause");
    if (["queued","hashing","offered","sending","receiving","paused","interrupted"].includes(row.status))
      addButton(ui.actions,"取消",() => engine.cancel(row),false,"close");
    if (canAbandon) addButton(ui.actions,"放弃文件夹",() => engine.abandonFolder(row));
    if (row.dir !== "in" || row.status !== "done") return;
    if (row.kind === "file" && row.savedFile) {
      addButton(ui.actions,"定位文件",()=>reveal(row.savedFile),false,"folder");
    } else if (row.kind === "text") {
      if (!ui.preview) {
        ui.preview = document.createElement("pre");
        ui.preview.tabIndex = 0;
        ui.preview.textContent = row.text;
        ui.body.append(ui.preview);
      }
      addButton(ui.actions,"复制文本",() => copy(row.text,ui.preview),false,"copy");
    } else if (row.kind === "image" || largeClipboard(row.kind)) {
      if (!ui.url) ui.url = URL.createObjectURL(row.blob); // Generic byte stream: no active content preview.
      addLink(ui.actions,row,ui.url);
      if (row.kind === "image" && navigator.clipboard?.write && window.ClipboardItem)
        addButton(ui.actions,"复制图片",() => copyImage(row.blob),false,"copy");
    }
  }
  return schedule;
}
