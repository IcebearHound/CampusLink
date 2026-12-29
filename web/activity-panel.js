import { icon } from "./icons.js";
import { confirmAction } from "./confirm.js";
import { $, addButton, hidden, text, toast } from "./ui.js";
import { largeClipboard } from "./protocol.js";
import { bytes, duration } from "./transfers.js";

const names = {
  queued:"排队中",hashing:"正在校验源文件",offered:"等待对方接收",waiting:"等待你接收",opening:"准备接收",
  sending:"发送中",receiving:"接收中",checking:"正在校验",paused:"已暂停",interrupted:"已中断",done:"已完成",canceled:"已取消",skipped:"已拒绝"
};

const pageSize = 50;
function category(status,blocked) {
  if (blocked) return "action";
  if (["done","canceled","skipped"].includes(status)) return "ended";
  return ["waiting","paused","interrupted"].includes(status) ? "action" : "active";
}
function priority({row,group}) {
  if (row.status === "waiting") return 0;
  if (row.status === "queued") return 2;
  return group === "ended" ? 3 : 1;
}
function addLink(parent,row,url) {
  const link = document.createElement("a");
  link.className = "action-link";
  link.append(icon("download"),"保存文件");
  link.href = url;
  link.download = row.name;
  parent.append(link);
}

function progressOf(row) {
  const checking = row.status === "hashing" || row.status === "checking";
  const count = checking ? row.checked : row.count;
  const direction = row.dir === "out" ? "上传" : "下载";
  const stage = checking || row.status === "offered" ? (row.status === "checking" && row.dir === "out"
    ? "等待对方校验" : names[row.status]) : direction;
  const percent = count != null && row.size > 0 ? Math.floor(count / row.size * 100) + "%" : "";
  const size = (count != null ? bytes(count) + " / " : "") + bytes(row.size);
  const time = row.started ? (performance.now()-row.started)/1000 : 0;
  const speed = ["sending","receiving"].includes(row.status) && time > .3 ? (row.count-row.startCount)/time : 0;
  return {stage,percent,size,count,speed:speed > 0 ? bytes(speed) + "/s" : "",
    remaining:speed > 0 && time >= 1.5 ? duration((row.size-row.count)/speed) : ""};
}

function meter(node,row,count) {
  node.max = Math.max(1,row.size);
  if (count == null) node.removeAttribute("value");
  else node.value = count;
}

export function activityPanel(engines,{copy,copyImage,reveal,remove,afterClear}) {
  const rows = new Map(), list = $("transfers");
  const live = new Map(), strip = $("live-transfers");
  const search = $("activity-search"), direction = $("activity-direction");
  const filters = [...$("activity-filters").querySelectorAll("button")];
  let filter = "all", limit = pageSize, queued = false;

  function select(next) {
    filter = next;
    limit = pageSize;
    for (const button of filters) button.setAttribute("aria-pressed",String(button.dataset.filter === filter));
    schedule();
  }
  function reset() {
    direction.value = search.value = "";
    select("all");
  }
  function query() {
    const term = search.value.trim().toLowerCase();
    const counts = {all:0,active:0,action:0,ended:0}, entries = [], current = [];
    let total = 0, open = 0, waiting = false, waitingFile = false;
    for (const engine of engines()) {
      const blocked = engine.folderBlockers();
      for (const row of engine.rows.values()) {
        total++;
        if (row.status === "waiting") {
          waiting = true;
          if (row.kind === "file") waitingFile = true;
        }
        const held = blocked.has(row), group = category(row.status,held);
        if (group !== "ended") open++;
        if (row.kind === "file" && group === "active" && !["queued","opening"].includes(row.status))
          current.push({engine,row});
        if (direction.value && row.dir !== direction.value) continue;
        if (term && ![row.recipient,row.name,row.relative,row.savedPath].some(s=>s?.toLowerCase().includes(term))) continue;
        counts.all++;
        counts[group]++;
        if (filter !== "all" && filter !== group) continue;
        entries.push({row,engine,group,held});
      }
    }
    const ended = filter === "all" || filter === "ended" ? counts.ended : 0;
    return {counts,entries,total,open,waiting,waitingFile,ended,current};
  }
  search.oninput = direction.onchange = () => select(filter);
  for (const button of filters) button.onclick = () => select(button.dataset.filter);
  $("activity-reset").onclick = () => { reset(); search.focus(); };
  $("activity-more").onclick = () => {
    const first = limit;
    limit += pageSize;
    schedule();
    requestAnimationFrame(()=>list.children[first]?.querySelector("button, a")?.focus());
  };
  $("incoming-link").onclick = () => {
    reset();
    requestAnimationFrame(()=>$("activity-title").focus());
  };
  $("clear-history").onclick = async e => {
    const {entries,ended} = query();
    if (!ended) return;
    const selected = new Map();
    let clipboard = false;
    for (const {row,engine,group} of entries) {
      if (group !== "ended") continue;
      if (row.dir === "in" && row.kind !== "file" && row.status === "done") clipboard = true;
      if (!selected.has(engine)) selected.set(engine,new Map());
      selected.get(engine).set(row,row.revision);
    }
    if (!await confirmAction("清除 " + ended + " 条已结束记录？",
      "只清除当前筛选范围内的记录，工作区文件会保留。清除后不能从记录重试。" +
      (clipboard ? "请先保存需要的剪贴板内容。" : ""),"清除记录",e.currentTarget)) return;
    const results = await Promise.all([...selected].map(([engine,snapshot])=>engine.clear(snapshot)));
    afterClear();
    requestAnimationFrame(()=>$("activity-title").focus({preventScroll:true}));
    const cleared = results.reduce((n,value)=>n + (value ?? 0),0);
    toast("已清除 " + cleared + " 条记录。" + (cleared < ended ? "已跳过状态变化的项目。" : ""));
  };

  // A folder can enqueue thousands of files synchronously. Reconcile only the
  // visible page once per frame; the transport continues in background tabs.
  function schedule() {
    if (!queued) requestAnimationFrame(render);
    queued = true;
  }
  function render() {
    queued = false;
    const {counts,entries,total,open,waiting,waitingFile,ended,current} = query();
    paintLive(current);
    if (!total && (filter !== "all" || search.value || direction.value)) reset();
    entries.sort((a,b)=>priority(a)-priority(b) || b.row.sequence-a.row.sequence);
    const visible = entries.slice(0,limit), displayed = new Set(visible.map(entry=>entry.row));
    for (const [row,ui] of rows) {
      if (displayed.has(row)) continue;
      if (ui.url) URL.revokeObjectURL(ui.url);
      ui.li.remove();
      rows.delete(row);
    }
    visible.forEach(paintRow);
    text("incoming-link",waitingFile ? "有文件等待接收" : "有剪贴板等待接收");
    hidden("incoming-link",!waiting);
    text("activity-badge",open > 99 ? "99+" : String(open));
    hidden("activity-badge",!open);
    hidden("empty",!!total);
    hidden("activity-tools",!total);
    hidden("activity-more",entries.length <= limit);
    hidden("activity-empty",!total || !!entries.length);
    hidden("clear-history",!ended);
    for (const button of filters) {
      const n = counts[button.dataset.filter];
      if (button.dataset.count !== String(n)) button.dataset.count = n;
    }
  }

  // Keep the current files next to the drop zone, independent of history filters.
  function paintLive(current) {
    strip.hidden = current.length === 0;
    for (const [row,ui] of live) if (!current.some(x=>x.row === row)) {
      ui.li.remove();
      live.delete(row);
    }
    for (const {engine,row} of current) {
      let ui = live.get(row);
      if (!ui) {
        const li = document.createElement("li"), body = document.createElement("div"),
          title = document.createElement("strong"), detail = document.createElement("p"),
          progress = document.createElement("progress"), label = document.createElement("span");
        li.className = "workspace-state";
        li.append(icon(row.dir === "out" ? "upload" : "download"));
        body.append(title,detail);
        title.append(label,document.createTextNode(row.name));
        title.title = row.relative ?? row.name;
        li.append(body,progress);
        const cancel = addButton(li,"取消",()=>engine.cancel(row));
        cancel.setAttribute("aria-label",(row.dir === "out" ? "取消上传 " : "取消下载 ") + row.name);
        progress.setAttribute("aria-label",(row.dir === "out" ? "上传 " : "下载 ") + row.name);
        strip.append(li);
        live.set(row,ui={li,detail,progress,label,cancel});
      }
      const {stage,percent,count,size,speed,remaining} = progressOf(row);
      const offered = row.status === "offered";
      ui.label.textContent = stage + (offered ? "" : " " + percent);
      ui.detail.textContent = [row.recipient,offered ? bytes(row.group?.size ?? row.size) : size,speed,
        remaining && "还需约 " + remaining].filter(Boolean).join(" · ");
      ui.cancel.hidden = row.status === "checking";
      ui.progress.hidden = offered;
      meter(ui.progress,row,count);
    }
  }

  function paintRow({row,engine,held},index) {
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
    const active = ["hashing","sending","receiving","checking","paused","interrupted"].includes(row.status);
    const progress = progressOf(row);
    const info = (progress.speed ? " · " + progress.speed : "") + (progress.remaining ? " · 还需约 " + progress.remaining : "");
    const details = (row.dir === "in" ? "接收" : "发送") + " · " + (row.recipient ? row.recipient + " · " : "") +
      (row.status === "checking" ? progress.stage : names[row.status]) + (active && progress.percent ? " " + progress.percent : "") + " · " +
      (folderOffer ? "整个文件夹 · " + bytes(row.group.size) : active ? progress.size : bytes(row.size))
      + info + (row.detail ? " · " + row.detail : "") + (held ? " · 文件夹后续项目等待处理" : "")
      + (row.savedPath && !row.savedFile ? " · 已从本机移除" : "");
    if (ui.sub.textContent !== details) ui.sub.textContent = details;
    meter(ui.progress,row,progress.count);
    ui.progress.hidden = !active;
    const current = row.peer === engine.link?.peer && engine.link?.channel.readyState === "open";
    const canRetry = current && engine.canRetry(row);
    const key = row.status + current + canRetry + held + !!row.savedFile;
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
    if (held) addButton(ui.actions,"放弃文件夹",async e => {
      const revision = row.revision;
      if (await confirmAction("放弃文件夹发送？","不再发送这个文件夹后续排队的文件。已发送的文件不受影响。","放弃发送",e.currentTarget)
          && row.revision === revision) engine.abandonFolder(row);
    });
    if (!held && row.kind === "file" && ["done","canceled","skipped"].includes(row.status)) {
      const button = addButton(ui.actions,"删除记录",async e=>{
        const snapshot = new Map([[row,row.revision]]);
        if (!await confirmAction("删除这条传输记录？","只删除「" + row.name + "」的记录，不删除文件。删除后不能从这条记录重试。","删除记录",e.currentTarget)) return;
        const cleared = await engine.clear(snapshot);
        afterClear();
        toast(cleared ? "已删除记录，文件已保留。" : "传输状态已变化，未删除。");
      });
      button.className = "flat";
    }
    if (row.dir !== "in" || row.status !== "done") return;
    if (row.kind === "file" && row.savedFile) {
      addButton(ui.actions,"定位文件",()=>reveal(row.savedFile),false,"folder");
      addButton(ui.actions,"移除文件",e=>remove(row.savedFile,e.currentTarget),false,"trash");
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
