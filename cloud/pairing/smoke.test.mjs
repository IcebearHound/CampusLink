import test from "node:test";
import assert from "node:assert/strict";

const root = new URL(process.env.CAMPUSLINK_TEST_ORIGIN || "http://127.0.0.1:43137");
const host = { role: "host", name: "Smoke listener", pin: "A".repeat(64), address: "2001:db8::7", port: 48620 };
const join = { role: "join", name: "Smoke connector", pin: "B".repeat(64) };
async function call(route, data, expected = 200) {
  const r = await fetch(new URL("/api/" + route, root), {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(data),
    signal: AbortSignal.timeout(10000)
  });
  const result = await r.json();
  assert.equal(r.status, expected, result.error);
  return result;
}
const manage = t => ({ id: t.id, key: t.key });
const status = t => call("status", manage(t));
const cancel = t => call("cancel", manage(t));

test("public health and phone reader", async () => {
  const r = await fetch(new URL("/api/health", root));
  assert.deepEqual(await r.json(), { product: "CampusLink", protocol: 1 });
  const page = await fetch(new URL("/pair/", root));
  assert.equal(page.status, 200);
  assert.match(await page.text(), /扫描第二台电脑/);
  const js = await fetch(new URL("/vendor/jsQR.js", root));
  assert.equal(js.status, 200);
});

test("one-use code only reveals address after host explicitly approves", async () => {
  await call("create", { ...host, address: "::1" }, 400);
  const a = await call("create", host);
  const b = await call("join", { ...join, code: a.code });
  try {
    assert.match(a.code, /^[0-9A-HJKMNP-TV-Z]{8}$/);
    assert.deepEqual(await status(b), { phase: "requested" });
    assert.deepEqual(await status(a), { phase: "requested", peer: { name: join.name, pin: join.pin } });
    await call("status", { id: a.id, key: b.key }, 404);
    await call("join", { ...join, code: a.code }, 404);
    await call("approve", { ...manage(a), pin: "F".repeat(64), allow: true }, 409);
    await call("approve", { ...manage(a), pin: join.pin, allow: true });
    assert.deepEqual(await status(b), { phase: "approved", peer: {
      address: host.address, port: host.port, pin: host.pin, name: host.name
    } });
  } finally { await cancel(b); await cancel(a); }
});

test("phone previews both QR codes and uses the same consent flow", async () => {
  const a = await call("create", host);
  const b = await call("create", join);
  try {
    await call("qr-preview", { first: a.qr, second: a.qr }, 409);
    const preview = await call("qr-preview", { first: b.qr, second: a.qr });
    assert.deepEqual(preview, { host: host.name, join: join.name });
    assert.deepEqual(await status(b), { phase: "waiting" });
    await call("qr-match", { first: b.qr, second: a.qr });
    await call("qr-match", { first: b.qr, second: a.qr }, 404);
    await call("approve", { ...manage(a), pin: join.pin, allow: false });
    assert.deepEqual(await status(b), { phase: "denied" });
  } finally { await cancel(b); await cancel(a); }
});

test("web pairing requires approval, uses separate credentials, and does not change native pairing", async () => {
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
