import test from "node:test";
import assert from "node:assert/strict";
import { setTimeout as wait } from "node:timers/promises";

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
