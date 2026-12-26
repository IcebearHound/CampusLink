import { test, expect, devices } from "@playwright/test";

test("Chromium event ufrag does not resend an ICE candidate already in SDP", async ({page,request,baseURL}) => {
  await page.addInitScript(() => {
    const Peer = window.RTCPeerConnection;
    window.RTCPeerConnection = class extends Peer {
      constructor(...args) {
        super(...args);
        window.testIcePeer = this;
      }
      set onicecandidate(handler) { window.deliverTestCandidate = handler; }
    };
  });
  await page.goto("./");
  await page.locator("#create").click();
  const code = page.locator("#ticket-code");
  await expect(code).toHaveText(/^[0-9A-Z]{8}$/);
  await expect.poll(() => page.evaluate(() => window.testIcePeer?.localDescription?.sdp.includes("a=candidate:"))).toBe(true);
  const api = (route,data) => request.post(new URL("/api/web/" + route,baseURL).href,{data});
  const joined = await api("join",{name:"ICE 对照端",code:await code.innerText(),trickle:true});
  expect(joined.ok()).toBe(true);
  const ticket = await joined.json();
  try {
    const decided = page.waitForResponse(r => r.url().endsWith("/api/web/decide") && r.ok());
    await page.locator("#approve").click();
    const {sdp} = (await decided).request().postDataJSON();
    const embedded = sdp.match(/^a=(candidate:[^\r\n]+)/m)[1];
    const ufrag = sdp.match(/^a=ice-ufrag:(\S+)/m)[1];
    const late = "candidate:late 1 udp 2130706431 192.0.2.40 50000 typ host ufrag " + ufrag;
    const sent = page.waitForRequest("**/api/web/candidates");
    await page.evaluate(({embedded,late,ufrag}) => {
      const duplicate = embedded.replace(/ ufrag \S+/g,"") + " ufrag " + ufrag;
      window.deliverTestCandidate({candidate:{candidate:duplicate,sdpMLineIndex:0}});
      window.deliverTestCandidate({candidate:{candidate:late,sdpMLineIndex:0}});
    },{embedded,late,ufrag});
    expect((await sent).postDataJSON().candidates).toEqual([{candidate:late,sdpMLineIndex:0}]);
  } finally {
    await api("cancel",ticket);
  }
});

// Keep real ICE and SCTP, but withhold the browser's candidates until after
// both descriptions were posted, as can happen on a slow mobile network.
function holdCandidates(useIndex) {
  const ready = [];
  let released = false;
  // A fast peer can finish the handshake and abort its pending signaling
  // requests before both successful POST responses reach Playwright. Delay
  // applying remote candidates, not their actual upload or delivery.
  const apply = new Promise(resolve => { window.applyCampusIce = resolve; });
  const Peer = window.RTCPeerConnection;
  window.RTCPeerConnection = class extends Peer {
    async addIceCandidate(candidate) {
      await apply;
      return super.addIceCandidate(candidate);
    }
    set onicecandidate(handler) {
      this.addEventListener("icecandidate", event => {
        const c = event.candidate;
        const deliver = () => handler(useIndex && c ? {candidate:{candidate:c.candidate,sdpMLineIndex:c.sdpMLineIndex}} : event);
        if (released) deliver();
        else ready.push(deliver);
      });
    }
    get localDescription() {
      const local = super.localDescription;
      if (!local || released) return local;
      return {type:local.type, sdp:local.sdp.replace(/^a=(?:candidate:.*|end-of-candidates)\r?\n/gm,"")};
    }
  };
  window.releaseCampusIce = () => {
    released = true;
    ready.splice(0).forEach(deliver => deliver());
  };
}

test("invite and approval don't wait for mobile candidates; late ICE opens both channels", async ({browser,baseURL},info) => {
  const a = await browser.newPage({baseURL});
  const b = await browser.newPage({baseURL,...devices["iPhone 13"],defaultBrowserType:undefined});
  try {
    await a.addInitScript(holdCandidates);
    await b.addInitScript(holdCandidates,true);
    await a.goto("./");
    const create = a.waitForRequest("**/api/web/create");
    await a.locator("#create").click();
    expect((await create).postDataJSON()).toEqual({name:"我的设备",trickle:true});
    const ticket = a.locator("#ticket-code");
    await expect(ticket).toHaveText(/^[0-9A-Z]{8}$/,{timeout:3000});
    await a.locator("#pair-dialog").screenshot({path:info.outputPath("fast-invite.png")});
    await b.goto("./#code=" + await ticket.innerText());
    await b.locator("#join").click();
    await expect(b.locator("#pair-message")).toContainText("等待对方允许");
    await expect(a.locator("#approve")).toBeVisible();
    await b.locator("#pair-dialog").screenshot({path:info.outputPath("mobile-waiting.png")});
    const decided = a.waitForRequest("**/api/web/decide");
    const answered = b.waitForResponse(r => r.url().endsWith("/api/web/answer") && r.ok());
    await a.locator("#approve").click();
    expect((await decided).postDataJSON().sdp).not.toContain("a=candidate:");
    expect((await answered).request().postDataJSON().sdp).not.toContain("a=candidate:");
    const pushed = [
      a.waitForResponse(r => r.url().endsWith("/api/web/candidates") && r.ok()),
      b.waitForResponse(r => r.url().endsWith("/api/web/candidates") && r.ok())
    ];
    await Promise.all([a.evaluate(() => window.releaseCampusIce()), b.evaluate(() => window.releaseCampusIce())]);
    await Promise.all(pushed);
    await Promise.all([a.evaluate(() => window.applyCampusIce()), b.evaluate(() => window.applyCampusIce())]);
    await expect(b.locator("#connection")).toHaveText(/直连$/,{timeout:15_000});
    await expect(a.locator("#connection")).toHaveText(/直连$/,{timeout:15_000});
    await b.locator("#files").setInputFiles({name:"迟到地址.txt",mimeType:"text/plain",buffer:Buffer.from("direct")});
    await expect(a.locator("#workspace-files")).toContainText("迟到地址.txt");
    await b.locator("#last-pair-debug").click();
    const report = JSON.parse(await b.locator("#diagnostics-report").inputValue());
    expect(report.outcome).toBe("connected");
    expect(report.stats).toBeDefined();
    expect(report.timeline).toEqual(expect.arrayContaining([
      expect.objectContaining({step:"handshake",value:"hello-sent"}),
      expect.objectContaining({step:"handshake",value:"hello-accepted"})
    ]));
  } finally { await Promise.all([a.close(),b.close()]); }
});
