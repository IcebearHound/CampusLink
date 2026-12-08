import { test, expect, devices } from "@playwright/test";

test("iPhone layout can export the last pairing failure without revealing the invite", async ({browser,baseURL},info) => {
  const host = await browser.newPage({baseURL});
  const phone = await browser.newPage({baseURL,...devices["iPhone 13"],defaultBrowserType:undefined});
  try {
    await phone.addInitScript(() => {
      const Peer = window.RTCPeerConnection;
      window.RTCPeerConnection = class extends Peer {
        setRemoteDescription() {
          return Promise.reject(new DOMException("private diagnostic message 192.0.2.11","OperationError"));
        }
      };
      Object.defineProperty(navigator,"clipboard",{value:{
        writeText:async value => {
          if (!window.allowReportCopy) throw new Error("Blocked");
          window.reportClipboard = value;
        }
      }});
    });
    await host.goto("./");
    await host.locator("#name").fill("不可出现在报告中的电脑名");
    await host.locator("#create").click();
    const code = host.locator("#ticket-code");
    await expect(code).toHaveText(/^[0-9A-Z]{8}$/);
    const value = await code.innerText();
    await phone.goto("./#code=" + value);
    await expect(phone.locator("#last-pair-debug")).toBeHidden();
    await phone.locator("#join").click();
    await expect(phone.locator("#pair-message")).toContainText("等待对方允许");
    await expect(host.locator("#approve")).toBeVisible();
    await host.locator("#approve").click();
    await expect(phone.locator("#pair-title")).toHaveText("配对未完成");
    await phone.locator("#pair-debug").click();
    const panel = phone.locator("#diagnostics-dialog"), field = phone.locator("#diagnostics-report");
    await expect(panel).toBeVisible();
    const raw = await field.inputValue(), report = JSON.parse(raw);
    expect(report).toMatchObject({schema:"campuslink-pairing/1",mode:"join",outcome:"error",negotiation:"trickle"});
    expect(report.timeline).toEqual(expect.arrayContaining([
      expect.objectContaining({step:"worker-phase",value:"approved"}),
      expect.objectContaining({step:"set-remote-offer",value:"OperationError"})
    ]));
    expect(raw).not.toContain(value);
    expect(raw).not.toMatch(/不可出现在报告|private diagnostic|192\.0\.2\.11|a=ice-|#code=/);
    await panel.screenshot({path:info.outputPath("iphone-pairing-diagnostics.png")});
    await phone.locator("#copy-diagnostics").click();
    await expect(phone.locator("#diagnostics-feedback")).toContainText("全选");
    expect(await field.evaluate(el => el.selectionEnd - el.selectionStart)).toBe(raw.length);
    await phone.evaluate(() => { window.allowReportCopy = true; });
    await phone.locator("#copy-diagnostics").click();
    await expect(phone.locator("#diagnostics-feedback")).toContainText("已复制");
    expect(await phone.evaluate(() => window.reportClipboard)).toBe(raw);
    await phone.locator("#close-diagnostics").click();
    await phone.locator("#return-options").click();
    await phone.locator("#last-pair-debug").click();
    await expect(field).toHaveValue(raw);
  } finally { await Promise.all([host.close(),phone.close()]); }
});
