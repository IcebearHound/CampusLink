import { sha256 } from "@noble/hashes/sha2.js";
import { bytesToHex } from "@noble/hashes/utils.js";
import { Unzlib, Zip, ZipPassThrough, zlibSync } from "fflate";

export const MiB = 1024 * 1024;
export const maxMemory = 64 * MiB;
export const confirmationBytes = 100_000_000;
export const largeClipboard = kind => kind === "clipboard-text" || kind === "clipboard-image";
export const maxClipboard = 256 * MiB;
// Offsets must round-trip exactly in JSON. Ordinary files have no product quota.
export const transferLimit = kind => kind === "file" ? Number.MAX_SAFE_INTEGER : kind === "text" ? maxText
  : kind === "image" ? maxImage : largeClipboard(kind) ? maxClipboard : 0;
export const needsConsent = ({size, group}) => size > confirmationBytes || group != null;
export const maxText = MiB;
export const maxImage = 12 * MiB;
export const packet = 16 * 1024;
export const windowBytes = 16 * packet;
export const codePattern = /^[0-9A-HJKMNP-TV-Z]{8}$/;
export const isPrivatePairingText = value => /campuslink:\/\/|CL1\||\/pair\/#|#(?:code|invite|room)=/i.test(value) ||
  /^(?=.*[0-9]|[A-Z-]+$)[a-zA-Z0-9]{4}-?[a-zA-Z0-9]{4}$/.test(value.trim());
export function pairingTarget(value, base) {
  const input = value.trim();
  if (input.length > 46000) throw new Error("内容太长，请只粘贴一条配对链接或配对码。");
  const code = input.toUpperCase().replace(/[\s-]/g,"").replace(/O/g,"0").replace(/[IL]/g,"1");
  if (codePattern.test(code)) return { code };
  const matches = Array.from(input.matchAll(/(?:^|[^a-z0-9:/%?=+._@-])(https?:\/\/[^\s<>()\[\]{}"'“”‘’〈〉《》，。；！？、]+)/gi),m=>m[1]);
  if (matches.length !== 1) throw new Error("请输入 8 位配对码，或粘贴一条完整的 CampusLink 链接。");
  return readPairingLink(new URL(matches[0].replace(/[.,;]+$/,"")),base);
}

export function scannedPairingTarget(value, base) {
  let url;
  try { url = new URL(value.trim()); }
  catch { throw new Error("这不是 CampusLink 配对二维码。"); }
  if (!/^#(?:code|invite|room)=/.test(url.hash) || url.href.length > 46000)
    throw new Error("这不是 CampusLink 配对二维码。");
  const target = readPairingLink(url,base);
  if (target.invite?.type === "answer")
    throw new Error("这是离线应答，请交给创建离线邀请的设备。");
  return target;
}

function readPairingLink(url, base) {
  const here = new URL("./",base);
  const official = url.origin === "https://icebearhound.github.io" && url.pathname === "/CampusLink/";
  if (!(official || url.origin === here.origin && url.pathname === here.pathname) || url.username || url.password || url.search)
    throw new Error("请使用 CampusLink 的配对链接。");
  if (url.hash.startsWith("#code=") && codePattern.test(url.hash.slice(6))) return { code:url.hash.slice(6) };
  if (url.hash.startsWith("#room=") && codePattern.test(url.hash.slice(6))) return { room:url.hash.slice(6) };
  const invite = parseInvite(url.href);
  if (!invite) throw new Error("邀请无效或已过期，请让对方重新发送。");
  return { invite, link:url.href };
}
export const idPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
export function addressFamily(local, remote) {
  const v6 = s => typeof s === "string" && s.includes(":") && /^[\da-f:]+$/i.test(s);
  const v4 = s => typeof s === "string" && /^(?:\d{1,3}\.){3}\d{1,3}$/.test(s);
  if (v6(local) && v6(remote)) return "IPv6";
  if (v4(local) && v4(remote)) return "IPv4";
  return "";
}
export const cleanName = value => value.replace(/[\p{Cc}\p{Cf}]/gu, "").trim().slice(0,48);
export const fileName = (value, fallback = "CampusLink") => value.replace(/[<>:"/\\|?*\p{Cc}\p{Cf}]/gu, "_").trim()
  .replace(/^(?=CON(?:\.|$)|PRN(?:\.|$)|AUX(?:\.|$)|NUL(?:\.|$)|(?:COM|LPT)[1-9](?:\.|$))/i,"_").slice(0,180).replace(/[. ]+$/g, "") || fallback;

export function validRelative(value) {
  return typeof value === "string" && value.length > 0 && value.length <= 850 && value.split("/").every(part =>
    part.length > 0 && part.length <= 240 && !/[. ]$/.test(part) &&
    !/[<>:"\\|?*\x00-\x1f]/.test(part) && part.toLowerCase() !== ".campuslink-parts" &&
    !/^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³])$/i.test(part.split(".")[0].trimEnd()));
}

export function validOffer(m) {
  if (!idPattern.test(m.id) || typeof m.name !== "string" || !m.name || m.name !== fileName(m.name) ||
      typeof m.hash !== "string" || !/^[0-9a-f]{64}$/.test(m.hash) || !Number.isSafeInteger(m.size) || m.size < 0) return false;
  if (m.relative != null && (m.kind !== "file" || !validRelative(m.relative))) return false;
  if (m.group != null && (m.kind !== "file" || !m.relative?.includes("/") ||
      typeof m.group.id !== "string" || !idPattern.test(m.group.id) ||
      !Number.isSafeInteger(m.group.size) || m.group.size <= confirmationBytes ||
      m.group.size < m.size)) return false;
  const limit = transferLimit(m.kind);
  return limit > 0 && m.size <= limit && (m.kind === "file" || m.size > 0) &&
    (m.kind !== "clipboard-text" || m.size > confirmationBytes);
}

export async function hashBlob(blob, check = () => {}) {
  const hash = sha256.create();
  for (let i = 0; i < blob.size; i += MiB) {
    check(i);
    const data = await blob.slice(i, i + MiB).arrayBuffer();
    if (data.byteLength !== Math.min(MiB,blob.size-i)) throw new Error("文件读取不完整。");
    hash.update(new Uint8Array(data));
  }
  check(blob.size);
  return bytesToHex(hash.digest());
}

export function packFolder(files, pathFor = file => file.webkitRelativePath) {
  if (!files.length) throw new Error("文件夹为空。");
  if (files.length > 5000 || files.reduce((sum, f) => sum + f.size + 1024, 0) > maxMemory)
    throw new Error("文件夹最多 5000 个文件、约 64 MiB；较大的文件夹请先压缩为 ZIP 再发送。");
  return (async () => {
    const parts = [], paths = new Set();
    let failure;
    const zip = new Zip((err, bytes) => { if (err) failure = err; else parts.push(bytes); });
    for (const file of files) {
      // Use only paths relative to the browser-selected folder. No absolute paths or traversal entries.
      const raw = pathFor(file).split("/");
      if (raw.length < 2 || raw.some(s => !s || s === "." || s === "..")) throw new Error("无法读取文件夹的相对路径。");
      const path = raw.map(s => fileName(s)).join("/");
      if (paths.has(path.toLocaleLowerCase("en-US"))) throw new Error("文件夹中有重名路径，请先重命名。");
      paths.add(path.toLocaleLowerCase("en-US"));
      const stream = new ZipPassThrough(path);
      // Some ZIP readers cannot handle dates outside the DOS range.
      stream.mtime = Math.min(Math.max(file.lastModified, Date.UTC(1981,0,1)), Date.UTC(2099,0,1));
      zip.add(stream);
      for (let i = 0; i < file.size; i += MiB) stream.push(new Uint8Array(await file.slice(i,i+MiB).arrayBuffer()));
      stream.push(new Uint8Array(), true);
    }
    zip.end();
    if (failure) throw failure;
    return new File(parts, fileName(pathFor(files[0]).split("/")[0]) + ".zip", { type:"application/zip" });
  })();
}

export function description(type, sdp) {
  if (!["offer","answer"].includes(type) || typeof sdp !== "string" || sdp.length > 12000 ||
      !/^v=0\r?\n/.test(sdp) || !sdp.includes("m=application ") || /^m=(?!application )/m.test(sdp))
    throw new Error("邀请格式无效。");
  return { type, sdp };
}

const packedPrefix = "z1.";
const maxInviteJson = 48000;
const utf8 = new TextEncoder();
const text = new TextDecoder("utf-8",{fatal:true});
const toUrlBase64 = bytes => btoa(String.fromCharCode(...bytes)).replace(/\+/g,"-").replace(/\//g,"_").replace(/=+$/,"");

export function inviteUrl(base, invite, compatible = false) {
  const url = new URL(base);
  const json = JSON.stringify(invite);
  let value = encodeURIComponent(json);
  if (!compatible) {
    const bytes = utf8.encode(json);
    if (bytes.length <= maxInviteJson) {
      const packed = packedPrefix + toUrlBase64(zlibSync(bytes,{level:9}));
      if (packed.length < value.length) value = packed;
    }
  }
  url.hash = "invite=" + value;
  return url.href;
}

function unpackInvitation(value) {
  if (!/^[A-Za-z0-9_-]+$/.test(value)) throw new Error("Invalid invitation encoding");
  const input = Uint8Array.from(atob(value.replace(/-/g,"+").replace(/_/g,"/")), c => c.charCodeAt(0));
  if (input.length < 6) throw new Error("Incomplete invitation");
  const output = new Uint8Array(maxInviteJson);
  let length = 0;
  const zip = new Unzlib(chunk => {
    if (chunk.length > output.length - length) throw new Error("Invitation is too large");
    output.set(chunk,length);
    length += chunk.length;
  });
  // Feed small chunks so a malformed compressed invite cannot allocate a large expansion.
  for (let i=0; i<input.length; i+=128) zip.push(input.subarray(i,i+128),i+128>=input.length);
  // The streaming decoder does not check the zlib Adler-32 footer.
  let a = 1, b = 0;
  for (let i=0; i<length; i++) {
    a = (a + output[i]) % 65521;
    b = (b + a) % 65521;
  }
  if (new DataView(input.buffer).getUint32(input.length-4) !== b*65536+a) throw new Error("Incomplete invitation");
  return text.decode(output.subarray(0,length));
}

export function parseInvite(value) {
  try {
    const hash = new URL(value.trim()).hash;
    if (!hash.startsWith("#invite=") || hash.length > 45000) return null;
    const payload = hash.slice(8);
    const v = JSON.parse(payload.startsWith(packedPrefix) ? unpackInvitation(payload.slice(packedPrefix.length)) : decodeURIComponent(payload));
    if (v.v !== 1 || v.expires < Date.now() || v.expires > Date.now() + 10 * 60_000 ||
        !Number.isSafeInteger(v.expires) || typeof v.name !== "string" || !v.name || v.name !== cleanName(v.name) ||
        !idPattern.test(v.id)) return null;
    return { ...description(v.type, v.sdp), v:1, id:v.id, name:v.name, expires:v.expires };
  } catch { return null; }
}
