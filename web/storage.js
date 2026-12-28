import { maxMemory } from "./protocol.js";
import { blockStore } from "./file-blocks.js";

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

export async function receiveStore(id, size, memoryBudget = maxMemory, kind = "file") {
  try {
    const directory = await staging();
    const part = crypto.randomUUID();
    const file = await directory.getFileHandle(part, {create:true});
    if (typeof file.createWritable !== "function") {
      await directory.removeEntry(part);
      throw new Error("OPFS writable streams unavailable");
    }
    let writer, moved;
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
      async commitPayload(folder,dataId) {
        if (!folder || typeof file.move !== "function") return;
        // A move invalidates the old File snapshot. Read a fresh one after it.
        try { await file.move(folder,dataId); }
        catch (error) {
          if (error.name === "NotSupportedError") return;
          throw error;
        }
        moved = true;
        return {data:{dataId},file,folder};
      },
      async clear() {
        if (writer) { await writer.abort().catch(() => {}); writer = null; }
        if (!moved) await directory.removeEntry(part).catch(() => {});
      }
    };
  } catch {
    if (size > memoryBudget && kind === "file") return blockStore();
    if (size > memoryBudget) throw new Error("浏览器存储不可用，或剪贴板接收空间不足。");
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
