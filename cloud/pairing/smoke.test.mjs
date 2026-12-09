import test from "node:test";
import assert from "node:assert/strict";
import { setTimeout as wait } from "node:timers/promises";

test("WebRTC mesh gates admission and routes SDP only to the selected device", async () => {
  const web=(route,data,expected)=>call("web/mesh"+route,data,expected);
  const host=await web("create",{name:"房主"}), tickets=[host];
  try {
    const b=await web("join",{code:host.code,name:"设备 B"}), c=await web("join",{code:host.code,name:"设备 C"});
    tickets.push(b,c);
    const chunks=["v=0","m=application 9 UDP/DTLS/SCTP webrtc-datachannel",
      "a=candidate:1 1 udp 2122260223 192.0.2.1 50000 typ host",
      "a=candidate:2 1 udp 2122260223 2001:db8::1 50001 typ host",
      "a=candidate:3 1 udp 123 2001:db8::2 50002 typ relay",""];
    const sdp=chunks.join("\r\n");
    const [x,y]=[b,c].sort((l,r)=>l.id.localeCompare(r.id));
    const offer={...x,peer:y.id,type:"offer",sdp};
    await web("signal",offer,403);
    const pending=await web("status",b);
    assert.equal(pending.peers.length,0);
    assert.equal(pending.firstJoinedName,undefined);
    assert.equal((await web("status",host)).pending.length,2);
    await web("decide",{...b,peer:c.id,allow:true},409);
    for (const p of [c,b]) await web("decide",{...host,peer:p.id,allow:true});
    await web("signal",offer);
    const admitted=await web("status",y);
    assert.equal(admitted.firstJoinedName,"设备 C");
    const {offer:filtered}=admitted.peers.find(p=>p.id===x.id);
    const ipv4=Number(filtered.match(/a=candidate:1 1 udp (\d+)/)[1]);
    const ipv6=Number(filtered.match(/a=candidate:2 1 udp (\d+)/)[1]);
    assert.ok(ipv6>ipv4);
    assert.doesNotMatch(filtered,/typ relay/);
    assert.ok((await web("status",host)).peers.every(p=>!p.offer && !p.answer && !p.key));
    await web("status",{...x,key:y.key},404);
    await web("signal",{...y,peer:x.id,type:"answer",sdp});
    await web("leave",host);
    const {peers,inviting,firstJoinedName}=await web("status",x);
    assert.equal(firstJoinedName,"设备 C");
    assert.equal(inviting,false);
    assert.equal(peers.length,1);
    assert.equal(peers[0].id,y.id);
    assert.ok(peers[0].answer);
  } finally { for (const t of tickets.reverse()) await web("leave",t).catch(()=>{}); }
});

test("WebRTC mesh rotates an invitation without changing member tickets", async () => {
  const web=(route,data,expected)=>call("web/mesh"+route,data,expected);
  const host=await web("create",{name:"设备组房主"}), tickets=[host];
  try {
    const old=await web("join",{code:host.code,name:"已加入的设备"});
    tickets.push(old);
    await web("decide",{...host,peer:old.id,allow:true});
    await web("invite",old,403);
    await web("invite",{...host,key:old.key},404);
    const invite=await web("invite",host);
    assert.notEqual(invite.inviteCode,host.code);
    assert.ok(invite.inviteUntil>Date.now());
    await web("join",{code:host.code,name:"旧邀请"},410);
    assert.deepEqual((await web("status",old)).peers.map(p=>p.id),[host.id]);
    assert.equal((await web("status",old)).inviteCode,undefined);
    assert.equal((await web("status",host)).inviteCode,invite.inviteCode);
    await web("join",{code:invite.inviteCode,name:"重复加入",joined:[host.code]},409);
    const added=await web("join",{code:invite.inviteCode,name:"新设备"});
    tickets.push(added);
    assert.equal(added.code,host.code);
    assert.deepEqual((await web("status",added)).peers,[]);
    await web("decide",{...host,peer:added.id,allow:true});
    assert.deepEqual((await web("status",old)).peers.map(p=>p.id).sort(),[host.id,added.id].sort());
    const second=await web("invite",host);
    assert.notEqual(second.inviteCode,invite.inviteCode);
    await web("join",{code:invite.inviteCode,name:"刚作废的邀请"},404);
  } finally { for (const t of tickets.reverse()) await web("leave",t).catch(()=>{}); }
});

const root = new URL(process.env.CAMPUSLINK_TEST_ORIGIN || "http://127.0.0.1:43137");
async function call(route, data, expected = 200, type = "application/json") {
  const r = await fetch(new URL("/api/" + route, root), {
    method: "POST", headers: { "Content-Type": type }, body: JSON.stringify(data),
    signal: AbortSignal.timeout(10000)
  });
  const result = await r.json();
  assert.equal(r.status, expected, result.error);
  return result;
}
test("public pairing service reports its protocol", async () => {
  const r = await fetch(new URL("/api/health", root));
  assert.deepEqual(await r.json(), { product: "CampusLink", protocol: 1 });
  const pages = "https://icebearhound.github.io";
  const health = new URL("/api/health",root);
  assert.equal((await fetch(health,{headers:{Origin:pages}})).headers.get("Access-Control-Allow-Origin"),pages);
  assert.equal((await fetch(health,{headers:{Origin:"https://unrelated.example"}})).headers.get("Access-Control-Allow-Origin"),null);
});

test("WebRTC pairing wakes both sides and exchanges late candidates only after approval", async () => {
  const sdp = "v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
  const candidates = [{candidate:"candidate:1 1 udp 2122260223 192.0.2.1 54321 typ host",sdpMid:"0"}];
  const web = (route, data, expected) => call("web/" + route, data, expected, "text/plain;charset=UTF-8");
  const a = await web("create",{name:"快发",trickle:true});
  try {
    const waiting = await web("status",{...a,after:-1});
    const changed = async (ticket, prior, action, errorCode) => {
      let finished = false;
      const next = web("status",{...ticket,after:prior.revision},errorCode).finally(() => { finished = true; });
      await wait(200);
      assert.equal(finished,false,"status should wait when the revision is current");
      await action();
      const result = await Promise.race([next,wait(4500,null,{ref:false})]);
      assert.ok(result,"update should release the pending status before its idle timeout");
      return result;
    };
    assert.equal(waiting.phase,"waiting");
    let b;
    const requested = await changed(a,waiting,async () => { b = await web("join",{code:a.code,name:"快收",trickle:true}); });
    assert.deepEqual(requested,{phase:"requested",name:"快收",revision:1,trickle:true});
    await web("candidates",{...a,candidates},409);
    await web("decide",{...a,allow:true},400);
    const approved = await changed(b,requested,() => web("decide",{...a,allow:true,sdp}));
    assert.equal(approved.sdp,sdp);
    const withHost = await changed(b,approved,() => web("candidates",{...a,candidates}));
    assert.deepEqual(withHost.candidates,candidates);
    const hostView = await web("status",{...a,after:-1});
    const answered = await changed(a,hostView,() => web("answer",{...b,sdp}));
    assert.equal(answered.sdp,sdp);
    const withJoin = await changed(a,answered,() => web("candidates",{...b,candidates}));
    assert.deepEqual(withJoin.candidates,candidates);
    const canceled = await changed(a,withJoin,() => web("cancel",b),404);
    assert.match(canceled.error,/过期、取消或不存在/);
  } finally { await web("cancel",a).catch(() => {}); }
});

test("retired dual-scan page and signaling endpoints are unavailable", async () => {
  const page = await fetch(new URL("/pair/", root));
  assert.equal(page.status, 404);
  for (const route of ["create","join","qr-preview","qr-match"]) await call(route, {}, 404);
});

test("WebRTC pairing uses separate credentials and requires approval", async () => {
  const sdp = "v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n";
  const web = (route, data, expected) => call("web/" + route, data, expected);
  const a = await web("create", { name:"网页发送",sdp });
  const b = await web("join", { name:"网页接收",code:a.code });
  try {
    assert.equal(b.code,a.code);
    assert.notEqual(b.key,a.key);
    await web("join", {name:"另一个设备",code:a.code},409);
    assert.deepEqual(await web("status",a),{phase:"requested",name:"网页接收"});
    assert.deepEqual(await web("status",b),{phase:"requested",name:"网页发送"});
    await web("answer",{...b,sdp},409);
    await web("decide",{...b,allow:true},409);
    await web("decide",{...a,allow:true});
    assert.deepEqual(await web("status",b),{phase:"approved",name:"网页发送",sdp});
    await web("answer",{...b,sdp});
    assert.deepEqual(await web("status",a),{phase:"answered",name:"网页接收",sdp});
    const r = await fetch(new URL("/api/web/status",root),{method:"OPTIONS",headers:{Origin:"https://icebearhound.github.io","Access-Control-Request-Method":"POST","Access-Control-Request-Headers":"Content-Type"}});
    assert.equal(r.status,204);
    assert.equal(r.headers.get("Access-Control-Allow-Origin"),"https://icebearhound.github.io");
    const rejected = await fetch(new URL("/api/web/status",root),{method:"OPTIONS",headers:{Origin:"https://unrelated.example"}});
    assert.equal(rejected.status,403);
  } finally { await web("cancel",a); }
});

test("known device relay rejects missing credentials and does not queue messages for offline devices", async () => {
  const endpoint = new URL("/api/known/send", root);
  const protocol = await fetch(new URL("/api/known/protocol", root));
  assert.equal(protocol.status, 200);
  assert.deepEqual(await protocol.json(), {protocol:1});
  const registered = { "Content-Type":"application/json", Authorization:"Bearer " + "e1".repeat(32) };
  const body=JSON.stringify({to:"f3".repeat(32),sealed:"AQAA".repeat(24)});
  const unauthorized=await fetch(endpoint,{method:"POST",headers:{"Content-Type":"application/json"},body});
  assert.equal(unauthorized.status,401);
  const invalid=await fetch(endpoint,{method:"POST",headers:registered,body:JSON.stringify({to:"incorrect",sealed:"invalid"})});
  assert.equal(invalid.status,400);
  const offline=await fetch(endpoint,{method:"POST",headers:registered,body});
  assert.equal(offline.status,404);
});
