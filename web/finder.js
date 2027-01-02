import { icon, fileIcon } from "./icons.js";
import { $, hidden, text, toast } from "./ui.js";
import { bytes } from "./transfers.js";

// The index is built locally on demand, never from clipboard history or pairing secrets.
export function setupFinder(workspace, openSettings) {
  const dialog = $("finder"), input = $("finder-query"), results = $("finder-results");
  const batch = 40;
  let entries = [], matches = [], selected = -1;
  function jump(id) {
    const node = $(id);
    node.focus({preventScroll:true});
    node.scrollIntoView({block:"start"});
  }
  function actions() {
    const items = [
      ["加入配对","输入配对码或链接","enter",()=>$("join-open").click()],
      ["本机名称","修改下次配对时显示的名称","monitor",()=>{ jump("name"); $("name").select(); }],
      ["共享工作区","添加或管理文件","folder",()=>jump("workspace-title")],
      ["传输记录","查看进度、暂停和继续","history",()=>jump("activity-title")],
      ["绑定剪贴板","管理同步与本页记录","clipboard",()=>jump("clipboard-tool")],
      ["设置","管理此浏览器中的偏好","settings",openSettings],
      ["下载与安装","网页应用与 Windows 客户端","download",()=>jump("desktop-app")]
    ];
    if (!$("create").disabled) items.unshift(["创建配对","分享二维码、配对码或链接","qr",()=>$("create").click()]);
    return items.map(([title,hint,glyph,run])=>({title,hint,glyph,run}));
  }
  // Keep the empty finder short. Match preference labels, never user content.
  const preferences = [
    ["外观主题","跟随系统、浅色、深色","sun",'[name="theme-choice"]:checked'],
    ["强调色","海蓝、青松、紫藤、石墨","palette",'[name="accent-choice"]:checked'],
    ["紧凑布局","工作区间距","workspace","#compact"],
    ["发送前确认接收设备","接收确认","send","#confirm-recipient"],
    ["保留剪贴板记录","剪贴板隐私 · 暂停记录","history","#keep-clipboard"],
    ["隐藏剪贴板预览","剪贴板隐私 · 文字与图片","eye-off","#hide-previews"],
    ["本机存储","工作区用量、站点配额与持久存储","drive","#storage-title"]
  ].map(([title,hint,glyph,selector])=>({title,hint:"设置 / "+hint,glyph,run:()=>openSettings(selector),preference:true}));
  function change(index) {
    results.children[selected]?.setAttribute("aria-selected","false");
    selected = index;
    const option = results.children[index];
    if (!option) { input.removeAttribute("aria-activedescendant"); return; }
    option.setAttribute("aria-selected","true");
    input.setAttribute("aria-activedescendant",option.id);
    const bounds = results.getBoundingClientRect(), item = option.getBoundingClientRect();
    if (item.bottom > bounds.bottom) results.scrollTop += item.bottom - bounds.bottom;
    else if (item.top < bounds.top) results.scrollTop -= bounds.top - item.top;
  }
  function choose(index) {
    const item = matches[index];
    if (!item) return;
    dialog.close();
    if (item.file) {
      if (workspace.has(item.file)) workspace.reveal(item.file);
      else toast("文件列表已变化，请重新搜索。");
    } else item.run();
  }
  function more() {
    const first = results.childElementCount;
    for (const item of matches.slice(first,first+batch)) {
      const option = document.createElement("li"), label = document.createElement("div");
      const title = document.createElement("strong"), hint = document.createElement("small");
      const index = results.childElementCount;
      option.id = "result-" + index;
      option.setAttribute("role","option");
      option.setAttribute("aria-selected","false");
      title.textContent = item.title;
      hint.textContent = item.hint;
      label.append(title,hint);
      option.append(item.file ? fileIcon(item.title) : icon(item.glyph),label);
      option.onclick = ()=>choose(index);
      results.append(option);
    }
    hidden("finder-more",results.childElementCount >= matches.length);
    return first;
  }
  function filter() {
    const words = input.value.trim().toLowerCase().replaceAll("\\","/").split(/\s+/).filter(Boolean);
    matches = [];
    for (const entry of entries) {
      if (!words.length && entry.preference) continue;
      const title = entry.title.toLowerCase(), hint = entry.hint.toLowerCase();
      const path = entry.file?.path.toLowerCase();
      let score = 0;
      for (const word of words) {
        if (title === word) score += 8;
        else if (title.startsWith(word)) score += 5;
        else if (title.includes(word)) score += 3;
        else if (path?.includes(word) || hint.includes(word)) score++;
        else { score = -1; break; }
      }
      if (score >= 0) matches.push({...entry,score});
    }
    if (words.length) matches.sort((a,b)=>b.score-a.score);
    results.replaceChildren();
    hidden("finder-empty",!!matches.length);
    text("finder-count",matches.length+" 项");
    more();
    change(matches.length ? 0 : -1);
  }
  function open(filesOnly) {
    if (document.querySelector("dialog[open]")) return;
    entries = filesOnly ? [] : [...actions(),...preferences];
    for (const file of workspace.readableFiles()) {
      const parts = file.path.split("/"), title = parts.pop();
      entries.push({file,title,hint:(parts.join(" / ") || "根目录")+" · "+bytes(file.blob.size)});
    }
    text("finder-title",filesOnly ? "跨文件夹搜索" : "搜索文件和操作");
    input.placeholder = filesOnly ? "搜索所有文件名和路径" : "搜索文件名、路径或操作";
    input.value = "";
    dialog.showModal();
    filter();
    input.focus();
  }
  dialog.addEventListener("close",()=>{
    if (dialog.open) return;
    entries = matches = [];
    input.value = "";
    results.replaceChildren();
  });
  input.oninput = filter;
  $("finder-more").onclick = ()=>{
    input.focus({preventScroll:true});
    change(more());
  };
  input.addEventListener("keydown",e=>{
    if (e.isComposing) return;
    if (e.key === "Escape") dialog.close();
    else if (e.key === "Enter" && !e.repeat) choose(selected);
    else if (matches.length && ["ArrowDown","ArrowUp"].includes(e.key)) {
      const next = selected + (e.key === "ArrowDown" ? 1 : -1);
      if (next === results.childElementCount && next < matches.length) more();
      change((next + results.childElementCount) % results.childElementCount);
    } else return;
    e.preventDefault();
  });
  $("finder-open").onclick = ()=>open(false);
  $("file-finder").onclick = ()=>open(true);
  document.addEventListener("keydown",e=>{
    if ((!e.ctrlKey && !e.metaKey) || e.altKey || e.isComposing || e.repeat ||
        e.defaultPrevented || document.querySelector("dialog[open]")) return;
    if (e.shiftKey && e.key.toLowerCase() === "f" && !$("file-finder").hidden) open(true);
    else if (e.shiftKey) return;
    else if (e.key.toLowerCase() === "k") open(false);
    else if (e.key === ",") openSettings();
    else return;
    e.preventDefault();
  });
}
