import { fileName, maxMemory, MiB, validRelative } from "./protocol.js";
import { blockStore, deleteBlocks, pruneBlocks, readBlocks } from "./file-blocks.js";

async function payloads() {
  const root = await navigator.storage.getDirectory();
  return root.getDirectoryHandle("campuslink-shared-files",{create:true});
}

// Some WebKit storage modes allow IndexedDB but abort writes containing
// a Blob. Own the bytes in the same transaction as the file's identity.
async function memoryData(blob) {
  return {recordId:crypto.randomUUID(),bytes:await blob.arrayBuffer()};
}

// An IndexedDB Blob can still reference the original file, including an OPFS
// partial that we are about to delete. Copy into workspace-owned storage first.
async function storePayload(blob,{store,progress,signal}) {
  let folder, file;
  const dataId = crypto.randomUUID();
  try {
    folder = await payloads();
  } catch { /* Older browsers can keep small, materialized files in IndexedDB. */ }
  if (store?.commitPayload) {
    const adopted = await store.commitPayload(folder,dataId);
    if (adopted) return adopted;
  }
  if (folder) file = await folder.getFileHandle(dataId,{create:true});
  if (typeof file?.createWritable !== "function") {
    if (file) await folder.removeEntry(dataId).catch(() => {});
    if (blob.size <= maxMemory) return {data:await memoryData(blob)};
    const target = blockStore();
    try {
      await copy(new WritableStream({write:target.write,close:target.seal}));
      return {...target.commitPayload(),clear:target.clear,blob:await target.blob()};
    } catch (error) { await target.clear(); throw error; }
  }
  try {
    await copy(await file.createWritable());
    return {data:{dataId},file,folder};
  } catch {
    await folder.removeEntry(dataId).catch(() => {});
    signal?.throwIfAborted();
    throw new Error("无法写入浏览器工作区，请检查站点存储容量。");
  }

  async function copy(writable) {
    let count = 0;
    const source = blob.stream();
    const stream = progress ? source.pipeThrough(new TransformStream({
      transform(chunk,controller) { count += chunk.byteLength; progress(count); controller.enqueue(chunk); }
    })) : source;
    await stream.pipeTo(writable,{signal});
  }
}

// Older workspaces can already contain Blob records. Return the same object
// shape for both formats without retaining an extra copy of the byte buffer.
function storedFile(entry) {
  if (!(entry.bytes instanceof ArrayBuffer)) return entry;
  const {bytes,...metadata} = entry;
  return {...metadata,blob:new Blob([bytes])};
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

export async function saveFile(relative, blob, options = {}) {
  if (!validRelative(relative)) throw new Error("文件路径无效。");
  const db = await open();
  const payload = await storePayload(blob,options);
  const {data,file,folder: payloadFolder} = payload;
  try {
    const saved = file ? await file.getFile() : data.blockCount ? payload.blob ?? blob : null;
    options.signal?.throwIfAborted();
    const [entry] = await commit(db,[{relative,data}]);
    payload.retain?.();
    return saved ? {...entry,blob:saved} : storedFile(entry);
  } catch (error) {
    await payload.clear?.();
    if (payloadFolder) await payloadFolder.removeEntry(data.dataId).catch(() => {});
    throw error;
  }
}

export async function* saveFiles(entries,options = {}) {
  // Without OPFS, reading and committing one file at a time can dominate
  // folder imports. Bound both the concurrent reads and the byte budget.
  const disk = typeof navigator.storage?.getDirectory === "function";
  for (let i = 0; i < entries.length;) {
    options.signal?.throwIfAborted();
    const start = i++;
    const {relative,blob} = entries[start];
    let size = blob.size;
    while (!disk && i < entries.length && i - start < 64 && size + entries[i].blob.size <= 4 * MiB)
      size += entries[i++].blob.size;
    if (i === start + 1) {
      yield await saveFile(relative,blob,options);
      continue;
    }
    const db = await open();
    const batch = await Promise.all(entries.slice(start,i).map(async ({relative,blob})=>{
      if (!validRelative(relative)) throw new Error("文件路径无效。");
      return {relative,data:await memoryData(blob)};
    }));
    options.signal?.throwIfAborted();
    for (const entry of await commit(db,batch)) yield storedFile(entry);
  }
}

function commit(db,batch) {
  return new Promise((resolve,reject) => {
    const tx = db.transaction("files","readwrite");
    const files = tx.objectStore("files");
    const saved = [];
    // Queue each name check after the preceding insert. Repeated names are
    // resolved in selection order even when reading the files in parallel.
    const insert = () => {
      const {relative,data} = batch[saved.length];
      const slash = relative.lastIndexOf("/");
      const folder = relative.slice(0,slash+1), name = relative.slice(slash+1);
      const dot = name.lastIndexOf(".");
      const [stem,ext] = dot > 0 ? [name.slice(0,dot),name.slice(dot)] : [name,""];
      const tryPath = n => {
        const path = n === 1 ? relative : folder + stem + " (" + n + ")" + ext;
        const pathKey = path.toLowerCase();
        const check = files.getKey(pathKey);
        check.onsuccess = () => {
          if (check.result !== undefined) { tryPath(n+1); return; }
          const entry = {pathKey,path,...data};
          files.add(entry);
          saved.push(entry);
          if (saved.length < batch.length) insert();
        };
      };
      tryPath(1);
    };
    tx.oncomplete = () => resolve(saved);
    tx.onabort = () => reject(new Error("无法保存到浏览器工作区。请检查站点存储容量和权限。"));
    insert();
  });
}

export async function listFiles() {
  const db = await open();
  const entries = await new Promise((resolve,reject) => {
    const req = db.transaction("files").objectStore("files").getAll();
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
  // A change in storage permissions may hide OPFS while IndexedDB still
  // works. Don't mistake that for a deleted file or hide readable copies.
  const folder = entries.some(entry => entry.dataId) ? await payloads().catch(()=>null) : null;
  void pruneBlocks(entries).catch(()=>{});
  return Promise.all(entries.map(async entry => {
    if (entry.blockCount) {
      try { return {...entry,blob:await readBlocks(entry)}; }
      catch { return {...entry,unavailable:true}; }
    }
    if (!entry.dataId) return storedFile(entry);
    if (!folder) return {...entry,unavailable:true};
    try { return {...entry,blob:await (await folder.getFileHandle(entry.dataId)).getFile()}; }
    catch (error) {
      return error.name === "NotFoundError" ? entry : {...entry,unavailable:true};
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
  for (const file of entries) if (file.blockCount) await deleteBlocks(file.recordId).catch(()=>{});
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
