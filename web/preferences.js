import { $, hidden, text } from "./ui.js";
import { bytes } from "./transfers.js";

function temporary() {
  text("prefs-save","浏览器未能保存设置。更改仅在当前页面生效。");
}

// Only preferences are shared between tabs. No device identities, file names,
// clipboard contents or transfer records are serialized here.
export function setupPreferences({clipboard,workspace,refresh}) {
  const settings = $("settings");
  const toggles = ["compact","confirm-recipient","keep-clipboard","hide-previews"];
  function describePrivacy() {
    text("privacy-summary",($("keep-clipboard").checked ? "保留记录" : "已暂停记录") +
      ($("hide-previews").checked ? " · 预览已隐藏" : " · 预览可见"));
  }
  const apply = id => {
    if (id === "compact") document.documentElement.toggleAttribute("data-compact",$(id).checked);
    else if (id === "confirm-recipient") refresh();
    else if (id === "file-sort") workspace.resort();
    else { describePrivacy(); clipboard.privacy(); }
  };
  const key = id => "campuslink-" + id;
  function load(id) {
    const field = $(id);
    let value;
    try { value = localStorage.getItem(key(id)); }
    catch { temporary(); return; }
    if (id === "file-sort") {
      const next = [...field.options].some(o=>o.value === value) ? value : "name";
      if (field.value === next) return;
      field.value = next;
    } else {
      const next = value === "true" || value === "false" ? value === "true" : field.defaultChecked;
      if (field.checked === next) return;
      field.checked = next;
    }
    apply(id);
  }
  window.addEventListener("campuslink:preferences-temporary",temporary);
  for (const id of [...toggles,"file-sort"]) {
    load(id);
    $(id).addEventListener("change",()=>{
      try { localStorage.setItem(key(id),id === "file-sort" ? $(id).value : String($(id).checked)); }
      catch { temporary(); }
      apply(id);
    });
    window.addEventListener("storage",event=>{
      if (event.key === null || event.key === key(id)) load(id);
    });
  }
  $("clip-privacy").onclick = ()=>$("hide-previews").click();
  $("clip-pause").onclick = ()=>$("keep-clipboard").click();
  describePrivacy();

  function describeFiles() {
    const {count,size,loading,partial} = workspace.usage();
    text("storage-files",loading ? "查看工作区用量与站点配额" : (partial ? "可用 " : "工作区 ") + count + " 个文件 · " + bytes(size));
  }
  let revision = 0;
  async function storage(request = false) {
    const current = ++revision;
    const api = navigator.storage;
    describeFiles();
    text("storage-estimate","正在读取站点用量…");
    text("storage-note","空间不足时，浏览器可能清理站点数据。请将重要文件另存到设备。");
    hidden("storage-gauge",true);
    $("storage-refresh").disabled = $("storage-persist").disabled = true;
    let persisted = false;
    try {
      persisted = request ? await api.persist() : await api?.persisted?.();
    } catch { /* Some browsers forbid storage requests in private mode. */ }
    if (current !== revision) return;
    hidden("storage-persist",!!persisted || typeof api?.persist !== "function");
    $("storage-persist").disabled = false;
    if (persisted) text("storage-note","浏览器已允许持久存储。清除站点数据仍会删除文件，请另存重要文件。");
    else if (request) text("storage-note","浏览器未允许持久存储。请将重要文件另存到设备。");
    let estimate;
    try { estimate = await api?.estimate?.(); } catch { /* The workspace remains usable. */ }
    if (current !== revision) return;
    const {usage,quota} = estimate ?? {};
    if (Number.isFinite(usage) && Number.isFinite(quota) && quota > 0) {
      text("storage-estimate","站点已用约 " + bytes(usage) + "，配额约 " + bytes(quota));
      $("storage-gauge").value = Math.min(1,usage/quota);
      hidden("storage-gauge",false);
    } else text("storage-estimate","浏览器未提供站点用量。");
    $("storage-refresh").disabled = false;
  }
  $("storage-refresh").onclick = ()=>void storage();
  $("storage-persist").onclick = ()=>void storage(true);

  const groups = settings.querySelectorAll("details");
  for (const group of groups) group.ontoggle = ()=>{
    if (!group.open || !settings.open) return;
    if (group.id === "storage-options") void storage();
    requestAnimationFrame(()=>{
      if (group.open && settings.open) group.scrollIntoView({block:"nearest"});
    });
  };
  function open(selector) {
    if (settings.open) return;
    const target = selector && settings.querySelector(selector);
    const section = target?.closest("details");
    for (const group of groups) group.open = group === section;
    describeFiles();
    settings.showModal();
    settings.querySelector(".prefs-content").scrollTop = 0;
    if (target) {
      target.focus({preventScroll:true});
      (section || target).scrollIntoView({block:"nearest"});
    }
  }
  settings.addEventListener("close",()=>{
    if (!settings.open) for (const group of groups) group.open = false;
  });
  $("settings-open").onclick = ()=>open();
  return open;
}
