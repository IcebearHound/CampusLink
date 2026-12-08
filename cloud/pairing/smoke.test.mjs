import test from "node:test";
import assert from "node:assert/strict";

const root = new URL(process.env.CAMPUSLINK_TEST_ORIGIN || "http://127.0.0.1:43137");
async function call(route, data, expected = 200) {
  const r = await fetch(new URL("/api/" + route, root), {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(data),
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
