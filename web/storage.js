import { maxMemory } from "./protocol.js";

const staleAge = 7 * 24 * 60 * 60_000;
let folder;
async function staging() {
  if (!folder) folder = (async () => {
    const opfs = await navigator.storage.getDirectory();
    const root = await opfs.getDirectoryHandle("campuslink-staging", {create:true});
    const session = await root.getDirectoryHandle(Date.now() + "-" + crypto.randomUUID(), {create:true});
    // The current tab owns its partials. Old data from tabs closed without clearing expires.
    void (async () => {
      for await (const name of root.keys()) {
        if (/^\d{13}-[0-9a-f-]+$/.test(name) && Number(name.slice(0,13)) < Date.now() - staleAge)
          await root.removeEntry(name, {recursive:true}).catch(() => {});
      }
    })().catch(() => {});
    return session;
  })();
  return folder;
}

export async function receiveStore(id, size, memoryBudget = maxMemory) {
  try {
    const directory = await staging();
    const file = await directory.getFileHandle(id, {create:true});
    if (typeof file.createWritable !== "function") {
      await directory.removeEntry(id);
      throw new Error("OPFS writable streams unavailable");
    }
    let writer;
    return {
      async open(offset) {
        writer = await file.createWritable({keepExistingData:offset !== 0});
        await writer.truncate(offset);
        await writer.seek(offset);
      },
      write: data => writer.write(data),
      async seal() {
        if (!writer) return;
        const current = writer; writer = null;
        await current.close();
      },
      blob: () => file.getFile(),
      async clear() {
        if (writer) { await writer.abort().catch(() => {}); writer = null; }
        await directory.removeEntry(id).catch(() => {});
      }
    };
  } catch {
    if (size > memoryBudget) throw new Error("浏览器存储不可用，或内存接收空间不足（64 MiB）。");
    const parts = [];
    return {
      memory:true,
      open(offset) { if (offset === 0) parts.length = 0; },
      write(data) { parts.push(data); },
      seal() {},
      blob: () => new Blob(parts),
      clear() { parts.length = 0; }
    };
  }
}
