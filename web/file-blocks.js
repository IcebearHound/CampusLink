// Some browsers support IndexedDB, but neither OPFS writable streams nor
// IndexedDB Blob values. Keep their large files in individually bounded blocks.
import { MiB } from "./protocol.js";

let opening;
async function blocks(mode,operation) {
  opening ??= new Promise((resolve,reject) => {
    const request = indexedDB.open("campuslink-file-blocks",1);
    request.onupgradeneeded = () => request.result.createObjectStore("blocks");
    request.onsuccess = () => resolve(request.result);
    request.onerror = () => reject(request.error);
  }).catch(error => { opening = null; throw error; });
  const db = await opening;
  return new Promise((resolve,reject) => {
    const tx = db.transaction("blocks",mode);
    const request = operation(tx.objectStore("blocks"));
    tx.oncomplete = () => resolve(request.result);
    tx.onabort = () => reject(new Error("无法写入浏览器工作区，请检查站点存储容量。"));
  });
}

export function deleteBlocks(id) {
  return blocks("readwrite",store=>store.delete(IDBKeyRange.bound([id,0],[id,Infinity])));
}

// A tab may close without canceling its partial. Only collect old, unreferenced
// block sets after a successful workspace listing, never on a storage error.
export async function pruneBlocks(entries) {
  const live = new Set(entries.map(entry=>entry.recordId));
  const cutoff = Date.now() - 7*86400000;
  const keys = await blocks("readonly",store=>store.getAllKeys());
  for (const id of new Set(keys.map(([id])=>id))) {
    if (!live.has(id) && Number(id.split("-")[0]) < cutoff) await deleteBlocks(id);
  }
}

export async function readBlocks({recordId,blockCount,size}) {
  const parts = [];
  let bytes = 0;
  for (let i=0;i<blockCount;i++) {
    const data = await blocks("readonly",store=>store.get([recordId,i]));
    if (!data) throw new Error("工作区文件缺失。");
    parts.push(new Blob([data]));
    bytes += data.byteLength;
  }
  if (bytes !== size) throw new Error("工作区文件不完整。");
  return new Blob(parts);
}

export function blockStore() {
  const data = {recordId:Date.now()+"-"+crypto.randomUUID(),blockCount:0,size:0};
  let pending = [], length = 0, saved = false;
  async function flush() {
    if (!length) return;
    const buffer = await new Blob(pending).arrayBuffer();
    await blocks("readwrite",store=>store.put(buffer,[data.recordId,data.blockCount]));
    data.blockCount++;
    data.size += length;
    pending = []; length = 0;
  }
  return {
    open(offset) {
      if (offset !== data.size) throw new Error("断点无效。");
    },
    async write(chunk) {
      pending.push(chunk);
      length += chunk.byteLength;
      if (length >= 4*MiB) await flush();
    },
    seal:flush,
    blob:()=>readBlocks(data),
    commitPayload:()=>({data,retain:()=>{ saved = true; }}),
    async clear() {
      pending = []; length = 0;
      if (!saved && data.blockCount) await deleteBlocks(data.recordId).catch(()=>{});
    }
  };
}
