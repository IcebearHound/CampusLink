import { confirmAction } from "./confirm.js";
import { fileIcon, icon } from "./icons.js";
import { bytes } from "./transfers.js";
import { $, addButton, hidden, text } from "./ui.js";
import { listFiles, removeFiles } from "./workspace.js";

const pageSize = 60;
const collator = new Intl.Collator(undefined,{numeric:true,sensitivity:"base"});
const byName = (a,b) => collator.compare(a.name,b.name);
const bySize = (a,b) => (a.file.blob?.size ?? -1) - (b.file.blob?.size ?? -1);

function folderEntries(files,folder,sort) {
  const dirs = new Map(), leaves = [];
  const prefix = folder.map(name=>name.toLowerCase());
  for (const file of files) {
    const parts = file.path.split("/");
    if (parts.length <= prefix.length ||
        !prefix.every((name,index)=>name === parts[index].toLowerCase())) continue;
    const name = parts[prefix.length], key = name.toLowerCase();
    if (parts.length === prefix.length + 1) leaves.push({name,file});
    else if (!dirs.has(key)) dirs.set(key,{name});
  }
  const compare = sort === "reverse" ? (a,b)=>byName(b,a) : byName;
  const order = sort === "smallest" ? bySize : sort === "largest" ? (a,b)=>bySize(b,a) : null;
  return [...[...dirs.values()].sort(compare),...leaves.sort(order ? (a,b)=>order(a,b) || byName(a,b) : compare)];
}

export function workspaceFeedback(id, kind, title, detail) {
  const panel = $(id);
  const icons = {loading:"clock", saved:"check", empty:"folder", error:"alert"};
  panel.dataset.kind = kind;
  panel.querySelector("use").setAttribute("href","#i-" + icons[kind]);
  panel.querySelector("strong").textContent = title;
  panel.querySelector("p").textContent = detail;
  panel.hidden = false;
}

export function workspacePanel({send,inUse,onRemove}) {
  const files = new Map(), selected = new Set();
  const search = $("file-search"), list = $("workspace-files"), all = $("select-all-files");
  let urls = [], available = [], folder = [], paintedFolder, shown = pageSize, phase = "loading";
  let selecting = false, focusLocation = false, queued = false, removing = false, reveal;
  let recipients = "";
  const note = message => text("notice",message);

  async function load() {
    phase = "loading";
    paintState();
    try {
      const existing = new Set(files.keys());
      const loaded = await listFiles();
      // Replace inaccessible placeholders, but don't lose live selections
      // or restore a file the user removed while a retry was in progress.
      for (const [key,file] of files) if (file.unavailable) {
        files.delete(key);
        existing.delete(key);
      }
      for (const file of loaded) {
        if (!existing.has(file.pathKey) && !files.has(file.pathKey)) files.set(file.pathKey,file);
      }
      phase = [...files.values()].some(file=>file.unavailable) ? "partial" : "ready";
    } catch { phase = "error"; }
    schedule();
  }
  function paintState(readable = 0) {
    if (phase === "ready" && files.size) { hidden("workspace-state",true); return; }
    const messages = {
      loading:["loading","正在加载工作区","读取保存在本机的文件。"],
      ready:["empty","工作区还没有文件","添加或收到的文件会显示在这里，刷新后仍可下载。"],
      partial:["error","有文件暂时无法读取",(readable ? "可先下载其他文件。" : "") + "检查站点存储权限后重试。"],
      error:["error","暂时无法读取工作区","检查浏览器的站点存储权限后重试。"]
    };
    workspaceFeedback("workspace-state",...messages[phase]);
    hidden("workspace-loading",phase !== "loading");
    hidden("workspace-retry",phase !== "error" && phase !== "partial");
  }
  function enter(path) {
    folder = path;
    shown = pageSize;
    focusLocation = true;
    search.value = "";
    selecting = false;
    selected.clear();
    note("");
    schedule();
  }
  function paintLocation() {
    const path = $("workspace-path");
    if (paintedFolder !== folder) {
      paintedFolder = folder;
      path.replaceChildren();
      for (const [index,name] of ["根目录",...folder].entries()) {
        const part = document.createElement("li");
        if (index < folder.length) {
          addButton(part,name,()=>enter(folder.slice(0,index))).className = "flat";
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
    if (focusLocation) (files.size ? path.querySelector("[aria-current]") : $("workspace-title")).focus({preventScroll:true});
    focusLocation = false;
  }

  function paintSelection() {
    const hasFiles = selected.size > 0;
    $("file-select").setAttribute("aria-pressed",String(selecting));
    $("file-select").querySelector("span").textContent = selecting ? "完成" : "多选";
    $("file-select").disabled = !selecting && !available.length;
    hidden("file-batch",!selecting);
    if (!selecting) return;
    all.checked = hasFiles && selected.size === available.length;
    all.indeterminate = hasFiles && !all.checked;
    all.disabled = !available.length;
    text("selection-count","已选 " + selected.size + " 个" +
      (hasFiles ? " · " + bytes([...selected].reduce((n,f)=>n + f.blob.size,0)) : ""));
    $("remove-selected").disabled = !hasFiles || removing;
    hidden("send-selected",!recipients);
    $("send-selected").disabled = !hasFiles || removing;
  }

  async function requestRemoval(batch,opener) {
    if (removing || !batch.length) return;
    const single = batch.length === 1;
    const items = batch.map(f=>({name:f.path,detail:f.blob ? bytes(f.blob.size) : "已丢失"}));
    if (!await confirmAction(single ? "移除文件？" : "移除 " + batch.length + " 个文件？",
      single && !batch[0].blob ? "本机文件已丢失，只会移除这条记录。" :
        "从此浏览器移除后无法恢复。不会删除对方保存的副本。","移除",opener,items)) return;
    if (inUse(batch)) { note("所选文件正在传输或等待续传，请先完成或取消传输。"); return; }
    removing = true;
    paintSelection();
    try {
      await removeFiles(batch);
      for (const file of batch) files.delete(file.pathKey);
      onRemove(batch);
      selected.clear();
      selecting = false;
      focusLocation = true;
      if (!files.size) search.value = "";
      note("已移除 " + batch.length + " 个文件。");
      schedule();
    } catch (error) { note(error.message); }
    finally { removing = false; paintSelection(); }
  }

  function fileRow({name,file},index) {
    const li = document.createElement("li");
    if (!file) {
      li.className = "folder-row";
      const button = addButton(li,name,()=>enter([...folder,name]),false,"folder");
      button.setAttribute("aria-label","打开文件夹 " + name);
      button.append(icon("chevron"));
      return li;
    }
    li.className = "transfer";
    const body = document.createElement(selecting && file.blob ? "label" : "div");
    if (selecting && file.blob) {
      const check = document.createElement("input"), label = document.createElement("label");
      label.className = "file-check";
      check.type = "checkbox";
      body.htmlFor = check.id = "workspace-check-" + index;
      check.checked = selected.has(file);
      check.setAttribute("aria-label","选择 " + name);
      check.onchange = () => {
        if (check.checked) selected.add(file); else selected.delete(file);
        paintSelection();
      };
      label.append(check);
      li.append(label);
    } else {
      const tile = document.createElement("span");
      tile.className = "tile";
      tile.append(file.blob ? fileIcon(name) : icon("alert"));
      li.append(tile);
    }
    const title = document.createElement("strong"), size = document.createElement("span"), actions = document.createElement("div");
    size.className = "file-size";
    actions.className = "actions";
    title.textContent = name;
    size.textContent = file.blob ? bytes(file.blob.size) :
      file.unavailable ? "暂时无法读取" : "本机文件已丢失，可移除此记录。";
    if (file.blob) {
      const download = document.createElement("a");
      download.className = "action-link";
      download.append(icon("download"),"保存文件");
      download.href = URL.createObjectURL(file.blob);
      urls.push(download.href);
      download.download = name;
      actions.append(download);
      if (recipients && !selecting) addButton(actions,recipients.includes(",") ? "发送…" : "发送",
        e=>sendBatch([file],e.currentTarget),false,"send");
    }
    if (!file.unavailable && (!selecting || !file.blob)) {
      const remove = addButton(actions,"",e=>requestRemoval([file],e.currentTarget),false,"trash");
      remove.title = "移除 " + name;
      remove.setAttribute("aria-label",remove.title);
      remove.className = "flat remove-file";
    }
    body.append(title,size);
    li.append(body,actions);
    return li;
  }

  async function sendBatch(batch,opener) {
    if (removing || !batch.length) return;
    try { await send(batch,opener); }
    catch (error) { note(error.message); }
  }

  function schedule() {
    if (queued) return;
    queued = true;
    requestAnimationFrame(render);
  }
  function render() {
    queued = false;
    const library = [...files.values()];
    const sort = $("file-sort").value;
    let entries = folderEntries(library,folder,sort);
    while (!entries.length && folder.length) {
      folder = folder.slice(0,-1);
      shown = pageSize;
      focusLocation = true;
      search.value = "";
      entries = folderEntries(library,folder,sort);
    }
    const query = search.value.trim().toLowerCase();
    if (query) entries = entries.filter(entry=>entry.name.toLowerCase().includes(query));
    const target = reveal ? entries.findIndex(entry=>entry.file === reveal) : -1;
    if (target >= 0) shown = Math.max(shown,target + 1);
    available = entries.filter(entry=>entry.file?.blob).map(entry=>entry.file);
    const count = library.filter(f=>f.blob).length;
    const total = bytes(library.reduce((n,f)=>n + (f.blob?.size ?? 0),0));
    text("workspace-total",count + (count < library.length ? " 个可用文件 · " : " 个文件 · ") + total);
    hidden("workspace-total",!count);
    hidden("file-finder",!count);
    text("workspace-count",entries.length + " 项");
    hidden("workspace-toolbar",!files.size);
    hidden("file-empty",!!entries.length);
    paintLocation();
    paintState(count);
    paintSelection();
    hidden("workspace-more",shown >= entries.length);
    for (const url of urls) URL.revokeObjectURL(url);
    urls = [];
    list.replaceChildren(...entries.slice(0,shown).map(fileRow));
    if (target >= 0) {
      const row = list.children[target];
      row.querySelector("a")?.focus({preventScroll:true});
      row.scrollIntoView({block:"center"});
      row.classList.add("revealed");
      setTimeout(()=>row.classList.remove("revealed"),2000);
    }
    reveal = undefined;
  }

  $("workspace-more").onclick = () => {
    const first = shown;
    shown += pageSize;
    schedule();
    requestAnimationFrame(()=>list.children[first]?.querySelector("input, button, a")?.focus());
  };
  function filter() {
    selected.clear();
    shown = pageSize;
    note("");
    schedule();
  }
  search.oninput = filter;
  $("clear-search").onclick = () => { search.value = ""; filter(); search.focus(); };
  $("file-select").onclick = () => {
    selecting = !selecting;
    selected.clear();
    schedule();
  };
  all.onchange = () => {
    selected.clear();
    if (all.checked) for (const file of available) selected.add(file);
    schedule();
  };
  $("remove-selected").onclick = e => requestRemoval(available.filter(file=>selected.has(file)),e.currentTarget);
  $("send-selected").onclick = e => sendBatch([...selected],e.currentTarget);
  $("workspace-retry").onclick = load;
  $("workspace").addEventListener("keydown",e=>{
    if (e.isComposing || e.defaultPrevented || e.repeat || e.target.closest("input:not([type=checkbox]),select,textarea")) return;
    if (e.key === "Escape" && selecting) {
      $("file-select").click();
      requestAnimationFrame(()=>(available.length ? $("file-select") : search).focus({preventScroll:true}));
    }
    else if (e.altKey && e.key === "ArrowUp" && folder.length) enter(folder.slice(0,-1));
    else if ((e.ctrlKey || e.metaKey) && e.key === "a" && available.length) {
      selecting = true;
      for (const file of available) selected.add(file);
      schedule();
      requestAnimationFrame(()=>all.focus());
    } else if (e.key === "Delete" && selecting && !$("remove-selected").disabled) $("remove-selected").click();
    else if (e.key === "Enter" && (e.ctrlKey || e.metaKey) && selecting && recipients && !$("send-selected").disabled)
      $("send-selected").click();
    else return;
    e.preventDefault();
  });
  void load();
  return {
    usage() {
      const available = [...files.values()].filter(f=>f.blob);
      return {size:available.reduce((n,f)=>n+f.blob.size,0),count:available.length,
        loading:phase==="loading",partial:phase!=="ready" || available.length<files.size};
    },
    resort() { shown = pageSize; schedule(); },
    readableFiles() { return [...files.values()].filter(f=>f.blob); },
    has(file) { return files.get(file.pathKey) === file; },
    add(file) { files.set(file.pathKey,file); schedule(); },
    remove(file,opener) { return requestRemoval([file],opener); },
    reveal(file) {
      if (!files.has(file.pathKey)) return;
      reveal = file;
      enter(file.path.split("/").slice(0,-1));
    },
    setRecipients(ids) {
      const next = ids.join(",");
      if (recipients === next) return;
      recipients = next;
      selected.clear();
      schedule();
    }
  };
}
