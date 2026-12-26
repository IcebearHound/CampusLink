import { fileName, maxMemory, validRelative } from "./protocol.js";

async function payloads() {
  const root = await navigator.storage.getDirectory();
  return root.getDirectoryHandle("campuslink-shared-files",{create:true});
}

// An IndexedDB Blob can still reference the original file, including an OPFS
// partial that we are about to delete. Copy into workspace-owned storage first.
async function storePayload(blob) {
  let folder, file;
  const dataId = crypto.randomUUID();
  try {
    folder = await payloads();
    file = await folder.getFileHandle(dataId,{create:true});
  } catch { /* Older browsers can keep small, materialized files in IndexedDB. */ }
  if (typeof file?.createWritable !== "function") {
    if (file) await folder.removeEntry(dataId).catch(() => {});
    if (blob.size > maxMemory) throw new Error("此浏览器无法保存超过 64 MiB 的工作区文件。");
    return {data:{recordId:dataId,blob:new Blob([await blob.arrayBuffer()])}};
  }
  try {
    const writable = await file.createWritable();
    await blob.stream().pipeTo(writable);
    return {data:{dataId},file,folder};
  } catch {
    await folder.removeEntry(dataId).catch(() => {});
    throw new Error("无法写入浏览器工作区，请检查站点存储容量。");
  }
}

let database;
function open() {
  if (!database) database = new Promise((resolve,reject) => {
    const request = indexedDB.open("campuslink-workspace", 1);
    request.onupgradeneeded = () => request.result.createObjectStore("files", {keyPath:"pathKey"});
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  }).catch(error => { database = null; throw error; });
  return database;
}

export async function saveFile(relative, blob) {
  if (!validRelative(relative)) throw new Error("文件路径无效。");
  const db = await open();
  const {data,file,folder: payloadFolder} = await storePayload(blob);
  try {
    const saved = file ? await file.getFile() : data.blob;
    const entry = await commit(db,relative,data);
    return {...entry,blob:saved};
  } catch (error) {
    if (payloadFolder) await payloadFolder.removeEntry(data.dataId).catch(() => {});
    throw error;
  }
}

function commit(db,relative,data) {
  return new Promise((resolve,reject) => {
    const tx = db.transaction("files","readwrite");
    const files = tx.objectStore("files");
    const slash = relative.lastIndexOf("/");
    const folder = relative.slice(0,slash+1), name = relative.slice(slash+1);
    const dot = name.lastIndexOf(".");
    const [stem,ext] = dot > 0 ? [name.slice(0,dot),name.slice(dot)] : [name,""];
    let entry;
    const tryPath = n => {
      const path = n === 1 ? relative : folder + stem + " (" + n + ")" + ext;
      const pathKey = path.toLowerCase();
      const check = files.getKey(pathKey);
      check.onsuccess = () => {
        if (check.result !== undefined) { tryPath(n+1); return; }
        entry = {pathKey,path,...data};
        files.add(entry);
      };
    };
    tx.oncomplete = () => resolve(entry);
    tx.onabort = () => reject(new Error("无法保存到浏览器工作区。请检查站点存储容量和权限。"));
    tryPath(1);
  });
}

export async function listFiles() {
  const db = await open();
  const entries = await new Promise((resolve,reject) => {
    const req = db.transaction("files").objectStore("files").getAll();
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
  const folder = entries.some(entry => entry.dataId) ? await payloads() : null;
  return Promise.all(entries.map(async entry => {
    if (!entry.dataId) return entry;
    try { return {...entry,blob:await (await folder.getFileHandle(entry.dataId)).getFile()}; }
    catch (error) {
      // A single evicted payload must not block export of the other files.
      if (error.name === "NotFoundError") return entry;
      throw error;
    }
  }));
}

export async function removeFiles(entries) {
  const db = await open();
  const payloadIds = entries.map(entry=>entry.dataId).filter(Boolean);
  const folder = payloadIds.length ? await payloads() : null;
  await new Promise((resolve,reject) => {
    const tx = db.transaction("files","readwrite");
    const files = tx.objectStore("files");
    for (const {pathKey,dataId,recordId} of entries) {
      // A different tab might have replaced a file since the confirmation opened.
      // Check each identity and delete the entire selection in one transaction.
      const check = files.get(pathKey);
      check.onsuccess = () => {
        const current = check.result;
        if (!current || current.dataId !== dataId || current.recordId !== recordId) {
          tx.abort();
          return;
        }
        files.delete(pathKey);
      };
    }
    tx.oncomplete = resolve;
    tx.onabort = () => reject(new Error(tx.error ? "无法移除文件，请重试。" : "工作区已更改，请刷新页面核对文件。"));
  });
  for (const id of payloadIds) await folder.removeEntry(id).catch(() => {});
}

export function localPath(path) {
  const pieces = path.split("/");
  if (pieces.some(x => !x || x === "." || x === "..")) throw new Error("文件相对路径无效。");
  const relative = pieces.map(x => fileName(x)).join("/");
  if (!validRelative(relative)) throw new Error("文件路径过长或包含 Windows 保留名称。");
  return relative;
}

// The browser exposes dropped directory entries only during the drop event.
export async function droppedFiles(data) {
  const files = [...data.files];
  const entries = [...data.items].filter(i => i.kind === "file").map(i => i.webkitGetAsEntry?.());
  if (!entries.length || entries.every(e => !e)) return files.map(blob => ({blob,relative:localPath(blob.name)}));
  if (entries.some(e => !e)) throw new Error("浏览器无法读取部分拖入的项目。请用选择按钮添加。");
  const result = [];
  const readFile = entry => new Promise((resolve,reject) => entry.file(resolve,reject));
  async function walk(entry, prefix) {
    const path = prefix + entry.name;
    if (entry.isFile) {
      if (result.length >= 5000) throw new Error("一次最多添加 5000 个文件。");
      result.push({blob:await readFile(entry),relative:localPath(path)});
    } else if (entry.isDirectory) {
      const reader = entry.createReader();
      while (true) {
        const batch = await new Promise((resolve,reject) => reader.readEntries(resolve,reject));
        if (!batch.length) break;
        for (const child of batch) await walk(child,path+"/");
      }
    }
  }
  for (const entry of entries) await walk(entry,"");
  return result;
}
