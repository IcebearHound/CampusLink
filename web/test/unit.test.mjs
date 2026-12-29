import test from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { setTimeout as delay } from "node:timers/promises";
import { deflateSync } from "node:zlib";
import { addressFamily, description, fileName, hashBlob, inviteUrl, isPrivatePairingText, pairingTarget, parseInvite, scannedPairingTarget, validOffer, windowBytes } from "../protocol.js";
import { Transfers, duration } from "../transfers.js";
import { ClipboardLink } from "../clipboard-link.js";
import { PairingDiagnostics } from "../pairing-diagnostics.js";

test("transfer estimates hide invalid speeds and use human time units", () => {
  assert.deepEqual([NaN,Infinity,-1,0,.9,59,59.6,81,3600,5400,129600].map(duration),
    ["","","","","1 秒","59 秒","1 分钟","2 分钟","1 小时","1.5 小时","1.5 天"]);
});

test("pairing diagnostics export useful categories without network addresses, tokens or session IDs", async () => {
  const trace = new PairingDiagnostics("join",{
    navigator:{userAgent:"Mozilla/5.0 (iPhone; CPU iPhone OS 18_6 like Mac OS X) Version/18.6 Mobile/secret Safari/604.1",maxTouchPoints:5},
    isSecureContext:true, document:{hidden:false}
  });
  trace.sdp("remoteSdp",[
    "v=0","a=setup:actpass","a=ice-options:trickle","a=sctp-port:5000",
    "a=ice-ufrag:private-ufrag","a=ice-pwd:private-ice-password","a=fingerprint:sha-256 PRIVATE-FINGERPRINT",
    "a=candidate:1 1 udp 2000000 private-host.local 62211 typ host",
    "a=candidate:2 1 UDP 1000000 2001:db8::bb2 62311 typ srflx raddr 192.0.2.81 rport 62211"
  ].join("\r\n"));
  trace.stunError({url:"stun:private-stun.example",address:"10.2.4.9",errorCode:701,errorText:"may contain a real address"});
  trace.reject({name:"OperationError",message:"raw ICE or key"});
  trace.phase("approved");
  trace.request("status",200,421);
  await trace.sample({signalingState:"stable",getStats:async () => new Map([
    ["private-pair-id",{type:"candidate-pair",state:"succeeded",requestsSent:17,responsesReceived:4,
      localCandidateId:"private-local-id",remoteCandidateId:"private-remote-id"}],
    ["private-local-id",{type:"local-candidate",candidateType:"host",address:"10.2.4.9",port:60000,protocol:"udp"}],
    ["private-remote-id",{type:"remote-candidate",candidateType:"srflx",address:"2001:db8::bb2",protocol:"udp"}],
    ["private-transport-id",{type:"transport",dtlsState:"connected",selectedCandidatePairId:"private-pair-id"}]
  ])});
  const serialized = trace.format("v0.8.5"), report = JSON.parse(serialized);
  assert.deepEqual(report.environment,{platform:"iOS/iPadOS",osVersion:"18.6",browser:"Safari",version:"18.6",
    secure:true,standalone:false,initialVisibility:"foreground"});
  assert.deepEqual(report.descriptions.remoteSdp,{dtlsRole:"actpass",trickle:true,sctpPort:true});
  assert.deepEqual(report.candidates.remoteSdp,{"host/udp/mdns":1,"srflx/udp/ipv6-global":1});
  assert.deepEqual(report.stunErrors,{"unspecified/701":1});
  assert.deepEqual(report.rejected,{OperationError:1});
  assert.deepEqual(report.stats.pairs,{succeeded:1});
  assert.deepEqual(report.stats.selected,{local:"host/udp/ipv4-private",remote:"srflx/udp/ipv6-global"});
  assert.equal(report.stats.responsesReceived,4);
  assert.doesNotMatch(serialized,/private-|secret|192\.0\.2|10\.2\.4\.9|2001:db8|60000|62211|fingerprint|raw ICE/i);
  await trace.sample({signalingState:"stable",getStats:async () => new Map([
    ["private-transport-id",{type:"transport",dtlsState:"new"}]
  ])});
  const afterFailure = JSON.parse(trace.format("v0.8.5"));
  assert.equal(afterFailure.stats.remote,0);
  assert.deepEqual(afterFailure.statsPeak,{local:1,remote:1,pairs:1,requestsSent:17,responsesReceived:4});
});

test("simultaneous clipboard updates converge; old consent cannot write after unbinding", () => {
  const aId = "11000000-0000-4000-8000-000000000000";
  const bId = "aa000000-0000-4000-8000-000000000000";
  const messages = [], receivedA = [], receivedB = [];
  const read = (link,m) => m instanceof ArrayBuffer ? link.frame(m) : link.control(m);
  const flush = () => { while (messages.length) messages.shift()(); };
  const a = new ClipboardLink(aId,bId,m => messages.push(() => read(b,m)),() => {},r => receivedA.push(r));
  const b = new ClipboardLink(bId,aId,m => messages.push(() => read(a,m)),() => {},r => receivedB.push(r));
  a.enable(true);
  a.publish("text",Uint8Array.of(1));
  flush();
  assert.equal(a.active,false);
  b.enable(true);
  flush();
  a.publish("text",Uint8Array.of(2));
  b.publish("text",Uint8Array.of(3));
  flush();
  assert.deepEqual(receivedA.map(r => [...r.bytes]),[[3]]);
  assert.deepEqual(receivedB,[]);
  a.enable(false);
  flush();
  assert.equal(a.canApply(receivedA[0].rev),false);
  assert.equal(b.active,false);
});

const sdp = "v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
test("clipboard sync treats device group links like other private pairing invitations", () => {
  const workspace="https://icebearhound.github.io/CampusLink/";
  for (const suffix of ["#room=0123ABCD","#code=0123ABCD","#invite=z1.ABCDE"])
    assert.equal(isPrivatePairingText("请加入 "+workspace+suffix),true);
  assert.equal(isPrivatePairingText("0123-ABCD"),true);
  assert.equal(isPrivatePairingText(workspace),false);
});
test("one field distinguishes codes, universal links and unsupported Windows-only invites", () => {
  const base="https://icebearhound.github.io/CampusLink/";
  const code={code:"0123ABCD"};
  assert.deepEqual(pairingTarget(" o123-abcd ",base),code);
  assert.deepEqual(pairingTarget("邀请 ["+"设备]("+base+"#code=0123ABCD)",base),code);
  const invite={v:1,id:crypto.randomUUID(),name:"对端",type:"offer",sdp,expires:Date.now()+300000};
  const link=inviteUrl(base,invite);
  assert.deepEqual(pairingTarget(link,base),{invite,link});
  assert.throws(()=>pairingTarget("campuslink://pair/example",base),/8 位配对码/);
  assert.throws(()=>pairingTarget("https://icebearhound.github.io.evil.test/CampusLink/#code=0123ABCD",base),/CampusLink/);
  assert.throws(()=>pairingTarget(base+"#code=0123ABCD "+link,base),/一条/);
});
test("scanner accepts only direct CampusLink QR invitations", () => {
  const base = "https://icebearhound.github.io/CampusLink/";
  const code = base + "#code=0123ABCD";
  assert.deepEqual(scannedPairingTarget(code,base),{code:"0123ABCD"});
  const offer = {v:1,id:crypto.randomUUID(),name:"工作电脑",type:"offer",sdp,expires:Date.now()+300000};
  const link = inviteUrl(base,offer);
  assert.deepEqual(scannedPairingTarget(link,base),{invite:offer,link});
  assert.throws(() => scannedPairingTarget(inviteUrl(base,{...offer,type:"answer"}),base),/离线应答/);
  assert.throws(() => scannedPairingTarget(inviteUrl(base,{...offer,expires:Date.now()-1}),base),/过期/);
  for (const value of ["0123ABCD", "说明 " + code, code.replace("github.io","github.io.example.net"),
    base + "?forward=1#code=0123ABCD", base + "#scan=old", "https://user@icebearhound.github.io/CampusLink/#code=0123ABCD"])
    assert.throws(() => scannedPairingTarget(value,base),/CampusLink/);
});
test("link preserves SDP, validates expiry and does not classify hidden IP addresses", () => {
  const data = {v:1,id:crypto.randomUUID(),name:"手机",type:"offer",sdp,expires:Date.now()+300000};
  const url = inviteUrl("https://example.com/CampusLink/",data);
  assert.deepEqual(parseInvite(url),data);
  assert.equal(parseInvite(inviteUrl(url,{...data,expires:Date.now()-1})),null);
  assert.throws(() => description("offer",sdp+"m=video 9 UDP/TLS/RTP/SAVPF 96\r\n"));
  assert.equal(fileName("NUL.txt"),"_NUL.txt");
  assert.equal(fileName("../foo.exe"),".._foo.exe");
  assert.equal(addressFamily("2001:db8::1","2001:db8::2"),"IPv6");
  assert.equal(addressFamily("192.0.2.4","192.0.2.9"),"IPv4");
  assert.equal(addressFamily("some-device.local","2001:db8::2"),"");
});

test("compact offline links preserve candidates and remain compatible with legacy invitations", () => {
  const data = {v:1,id:crypto.randomUUID(),name:"可复制的邀请",type:"answer",expires:Date.now()+300000,
    sdp:sdp+Array.from({length:5},(_,i) => `a=candidate:${i} 1 udp 2122260223 2001:db8::${i+1} 52224 typ host\r\n`).join("")};
  const base = "https://icebearhound.github.io/CampusLink/";
  const compact = inviteUrl(base,data);
  const compatible = inviteUrl(base,data,true);
  assert.match(compact,/#invite=z1\.[A-Za-z0-9_-]+$/);
  assert.match(compatible,/#invite=%7B/);
  assert.ok(compact.length < compatible.length * 0.75);
  assert.deepEqual(parseInvite(compact),data);
  assert.deepEqual(parseInvite(compatible),data);
  assert.throws(() => scannedPairingTarget(compact,base),/离线应答/);
  const offer = { ...data, type:"offer" };
  assert.deepEqual(scannedPairingTarget(inviteUrl(base,offer),base).invite,offer);
  const windowsOffer = { ...offer, direct:{addresses:["2001:db8::1"],port:49152,fingerprint:"A".repeat(64)} };
  assert.deepEqual(pairingTarget(inviteUrl(base,windowsOffer),base).invite,offer);
  const packed = deflateSync(JSON.stringify(data));
  assert.deepEqual(parseInvite(base + "#invite=z1." + packed.toString("base64url")),data);
  packed[packed.length-1] ^= 1;
  assert.equal(parseInvite(base + "#invite=z1." + packed.toString("base64url")),null);
  assert.equal(parseInvite(base + "#invite=z1." + deflateSync(" ".repeat(48000) + JSON.stringify(data)).toString("base64url")),null);
});

test("streaming hash includes a final short chunk and empty files", async () => {
  for (const bytes of [Buffer.alloc(0),Buffer.alloc(1048580,31)]) {
    assert.equal(await hashBlob(new Blob([bytes])),createHash("sha256").update(bytes).digest("hex"));
  }
});

class Wire extends EventTarget {
  readyState = "open";
  send(data) {
    if (this.readyState !== "open") throw new Error("closed");
    if (this.check && typeof data === "string" && !this.check(JSON.parse(data))) return;
    this.peer.dispatchEvent(new MessageEvent("message",{data}));
  }
  close() {
    for (const wire of [this,this.peer]) {
      wire.readyState = "closed";
      wire.dispatchEvent(new Event("close"));
    }
  }
}

const store = () => {
  let chunks = [];
  return {
    open(n) { if (!n) chunks = []; },
    write(data) { chunks.push(data); },
    seal() {},
    clear() { chunks = []; },
    blob() { return new Blob(chunks); }
  };
};
const attach = (a,b) => {
  const x = new Wire(), y = new Wire(); x.peer = y; y.peer=x;
  // Hold the first hello until both peers are attached.
  const sent = [];
  x.check = m => { sent.push(m); return false; };
  a.attach(x); b.attach(y); x.check = undefined; x.send(JSON.stringify(sent[0]));
  return [x,y];
};
const until = async check => {
  for (let i = 0; i < 150; i++) { if (check()) return; await delay(10); }
  assert.fail("timed out waiting for transfer state");
};
const row = service => [...service.rows.values()].at(-1);

test("an early remote hello is retained, but ready fires once after the local channel opens", async () => {
  let ready = 0;
  const a = new Transfers(() => {},() => ready++,store), b = new Transfers(() => {},() => {},store);
  const x = new Wire(), y = new Wire();
  x.peer = y; y.peer = x;
  x.readyState = "connecting";
  const sent = [];
  x.check = m => { sent.push(m.type); return true; };
  try {
    a.attach(x);
    b.attach(y);
    await until(() => a.link.peer);
    assert.equal(x.readyState,"connecting");
    assert.equal(ready,0);
    x.readyState = "open";
    x.dispatchEvent(new Event("open"));
    x.dispatchEvent(new Event("open"));
    await until(() => ready === 1 && b.link.peer);
    assert.deepEqual(sent,["hello"]);
  } finally { x.close(); }
});

test("a one-sided hello loss recovers without replaying readiness", async () => {
  let readyA = 0, readyB = 0;
  const a = new Transfers(() => {},() => readyA++,store), b = new Transfers(() => {},() => readyB++,store);
  const x = new Wire(), y = new Wire();
  x.peer = y; y.peer = x;
  // Both channels are open and the browser sends normally, but the first
  // frame from B is not observed by A. B will already consider itself ready.
  let drop = true, held;
  y.check = message => {
    if (message.type !== "hello" || !drop) return true;
    drop=false;
    return false;
  };
  x.check = message => { held=message; return false; };
  try {
    a.attach(x);
    b.attach(y);
    x.check = undefined;
    x.send(JSON.stringify(held));
    await until(() => readyB === 1);
    assert.equal(readyA,0);
    await until(() => readyA === 1);
    assert.equal(readyB,1);
  } finally { x.close(); }
});

test("resume from a persisted nonzero offset, then cancel a new transfer before consent", async () => {
  const a = new Transfers(() => {},() => {},store), b = new Transfers(() => {},() => {},store);
  const [x,y] = attach(a,b);
  const bytes = Buffer.alloc(windowBytes * 2 + 17,73);
  await until(() => a.link.peer && b.link.peer);
  a.queue([{blob:new Blob([bytes]),name:"partial.bin"}]);
  await until(() => row(b)?.status === "waiting");
  y.check = m => {
    if (m.type === "ack") { y.close(); return false; }
    return true;
  };
  await b.accept(row(b));
  await until(() => row(a).status === "interrupted" && row(b).status === "interrupted");
  assert.equal(row(b).count,windowBytes);
  assert.equal(x.readyState,"closed");
  const [again] = attach(a,b);
  await until(() => a.link.peer && b.link.peer);
  try {
    a.retry(row(a));
    await until(() => row(a).status === "done" && row(b).status === "done");
    assert.equal(row(a).startCount,windowBytes);
    assert.deepEqual(Buffer.from(await row(b).blob.arrayBuffer()),bytes);
    a.queue([{blob:new Blob(["do not receive"]),name:"cancel.txt"}]);
    await until(() => row(b).status === "waiting");
    a.cancel(row(a));
    await until(() => row(b).status === "canceled");
    assert.equal(row(b).count,0);
  } finally { again.close(); }
});

test("a failed checkpoint write cannot be acknowledged or used for resume", async () => {
  const a = new Transfers(()=>{},()=>{},store);
  let full = true, acks = 0;
  const b = new Transfers(()=>{},()=>{},()=>({
    ...store(), async flush() { if (full) throw new Error("quota"); }
  }),null,async ()=>{});
  const [x,y] = attach(a,b);
  try {
    await until(()=>a.link.peer && b.link.peer);
    y.check = m => { if (m.type === "ack") acks++; return true; };
    a.queue([{name:"retry.bin",blob:new Blob([Buffer.alloc(windowBytes+5,73)])}]);
    await until(()=>row(a)?.status === "interrupted" && row(b)?.status === "interrupted");
    assert.equal(acks,0);
    assert.equal(row(b).count,0);
    assert.match(row(b).detail,/无法写入/);
    full = false;
    a.retry(row(a));
    await until(()=>row(a).status === "done" && row(b).status === "done");
    assert.equal(row(a).startCount,0);
    assert.equal(acks,2);
  } finally { x.close(); }
});

test("Windows screenshot overflow can offer compressed PNG for confirmation", () => {
  const image={type:"offer",id:crypto.randomUUID(),kind:"clipboard-image",name:"screenshot.png",
    hash:"0".repeat(64),size:12_600_000};
  assert.equal(validOffer(image),true);
  assert.equal(validOffer({...image,kind:"clipboard-text"}),false);
});
test("large offers wait before opening storage; the boundary and legacy gate are strict", async () => {
  const a = new Transfers(() => {},() => {},store,null,async () => {});
  let opened = 0;
  const b = new Transfers(() => {},() => {},() => { opened++; return store(); },null,async () => {});
  const [x,y] = attach(a,b);
  try {
    await until(() => a.link.peer && b.link.peer);
    const offer = {type:"offer",kind:"file",name:"size.bin",hash:"0".repeat(64)};
    const send = (m) => x.send(JSON.stringify(m));
    const exact = crypto.randomUUID();
    send({...offer,id:exact,size:100_000_000});
    await until(() => row(b)?.status === "receiving");
    assert.equal(opened,1);
    send({type:"cancel",id:exact});
    await until(() => row(b).status === "canceled");
    const id = crypto.randomUUID();
    const size = 2**32+17;
    assert.equal(validOffer({...offer,id,size,relative:"folder/size.bin",group:{id:crypto.randomUUID(),size:2**43}}),true);
    for (const invalid of [-1,0.5,Number.MAX_SAFE_INTEGER+1])
      assert.equal(validOffer({...offer,id,size:invalid}),false);
    send({...offer,id,size});
    await until(() => row(b).status === "waiting");
    assert.equal(row(b).size,size);
    assert.equal(opened,1);
    x.send(new ArrayBuffer(10));
    await b.inbox;
    assert.equal(row(b).count,0);
    b.cancel(row(b),true);
    await until(() => row(b).status === "skipped");
    assert.equal(opened,1);
    a.link.controls = false;  // A legacy hello omits the feature bit.
    assert.throws(() => a.queue([{blob:{size:100_000_001},name:"legacy.bin"}]),/请先更新/);
  } finally { y.close(); }
});

test("either side can pause and resume; cancellation discards the partial and retries from zero", async () => {
  const a = new Transfers(() => {},() => {},store,null,async () => {});
  let contents, opens = [];
  const b = new Transfers(() => {},() => {},() => {
    const entry = store();
    return {...entry, open(n) { opens.push(n); return entry.open(n); }};
  },null,async (_,blob) => contents = Buffer.from(await blob.arrayBuffer()));
  const [x,y] = attach(a,b);
  const bytes = Buffer.alloc(windowBytes * 3 + 17,73);
  try {
    await until(() => a.link.peer && b.link.peer);
    let blocked = 0;
    y.check = m => m.type !== "ack" || (++blocked,false);
    a.queue([{blob:new Blob([bytes]),name:"control.bin"}]);
    await until(() => blocked === 1);
    b.pause(row(b));
    await until(() => row(a).status === "paused" && row(b).status === "paused");
    assert.equal(row(b).count,windowBytes);
    b.retry(row(b));
    await until(() => blocked === 2);
    a.pause(row(a));
    await until(() => row(a).status === "paused" && row(b).status === "paused");
    assert.equal(row(b).count,windowBytes * 2);
    a.retry(row(a));
    await until(() => blocked === 3);
    b.cancel(row(b));
    await until(() => row(a).status === "canceled" && row(b).status === "canceled");
    assert.equal(row(b).count,0);
    y.check = undefined;
    b.retry(row(b));
    await until(() => row(a).status === "done" && row(b).status === "done");
    assert.deepEqual(opens,[0,windowBytes,windowBytes * 2,0]);
    assert.deepEqual(contents,bytes);
  } finally { x.close(); }
});

test("clearing history neither abandons queued folder members nor clears a retried record", async () => {
  const make = () => new Transfers(()=>{},()=>{},store,null,async ()=>{});
  const a = make(), b = make();
  const [x] = attach(a,b);
  try {
    await until(()=>a.link.peer && b.link.peer);
    const group = {id:crypto.randomUUID(),size:100_000_001};
    a.queue(["first","next"].map(name=>({name,blob:new Blob([name]),relative:"project/"+name,group})));
    const [first,next] = a.rows.values();
    await until(()=>row(b)?.status==="waiting");
    a.cancel(first);
    await until(()=>row(b).status==="canceled" && a.canRetry(first));
    a.queue([{name:"other",blob:new Blob(["other"])}]);
    await until(()=>row(a).status==="done" && !a.link.out);
    assert.equal(await a.clear(),1);
    assert.deepEqual([...a.rows.values()],[first,next]);
    assert.ok(a.folderBlockers().has(first) && a.canRetry(first));
    assert.equal(next.status,"queued");
    assert.equal(await next.blob.text(),"next");
    const stale = new Map([[first,first.revision]]);
    a.retry(first);
    await until(()=>b.rows.get(first.id).status==="waiting");
    a.cancel(first);
    await until(()=>b.rows.get(first.id).status==="canceled" && a.canRetry(first));
    a.abandonFolder(first);
    assert.equal(next.status,"skipped");
    assert.equal(await a.clear(stale),0);
    assert.equal(await a.clear(),2);
    assert.equal(a.rows.size,0);
  } finally { x.close(); }
});

test("folder confirmation covers only the recorded root and byte budget", async () => {
  const b = new Transfers(() => {},() => {},store,null,async () => {});
  const a = new Transfers(() => {},() => {},store,null,async () => {});
  const [x,y] = attach(a,b);
  const sent = [];
  try {
    await until(() => a.link.peer && b.link.peer);
    y.check = m => { sent.push(m); return true; };
    const group = {id:crypto.randomUUID(),size:100_000_001};
    const offer = {type:"offer",kind:"file",name:"piece.bin",relative:"project/piece.bin",hash:"0".repeat(64),group,size:51_000_000};
    const send = m => x.send(JSON.stringify(m));
    const first = crypto.randomUUID();
    send({...offer,id:first});
    await until(() => row(b)?.status === "waiting");
    assert.equal(sent.length,0);
    await b.accept(row(b));
    assert.equal(sent.at(-1).type,"ready");
    send({type:"cancel",id:first});
    await until(() => row(b).status === "canceled");
    send({...offer,id:crypto.randomUUID(),relative:"other/piece.bin",size:49_000_001});
    await until(() => sent.at(-1).type === "skip");
    send({...offer,id:crypto.randomUUID(),size:49_000_002});
    await until(() => sent.length === 3);
    assert.equal(sent.at(-1).type,"skip");
    const second = crypto.randomUUID();
    send({...offer,id:second,size:49_000_001});
    await until(() => row(b).status === "receiving");
    assert.equal(sent.at(-1).type,"ready");
    send({type:"cancel",id:second});
    await until(() => row(b).status === "canceled");
    b.rows.delete(first); // Evicted history must not turn a replay into an approved new file.
    send({...offer,id:first});
    await until(() => sent.length === 5);
    assert.equal(sent.at(-1).type,"skip");
  } finally { x.close(); }
});
