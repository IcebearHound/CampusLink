import { test, expect, devices } from "@playwright/test";
import qrcode from "qrcode-generator";

const mobileOptions = { ...devices["iPhone 13"], defaultBrowserType:undefined };
const image = link => {
  const qr = qrcode(0,"M");
  qr.addData(link);
  qr.make();
  return {name:"qr.gif",mimeType:"image/gif",buffer:Buffer.from(qr.createDataURL(8,32).split(",")[1],"base64")};
};

test("Mobile camera reads a live invitation locally, then joins after confirmation", async ({browser,baseURL}, info) => {
  const host = await browser.newPage({baseURL});
  const phone = await browser.newPage({baseURL,...mobileOptions,colorScheme:"dark"});
  try {
    await host.goto("./");
    await expect(host.locator("#scan-open")).toBeHidden();
    await host.locator("#create").click();
    await expect(host.locator("#ticket-code")).toHaveText(/^[A-Z0-9]{8}$/,{timeout:15000});
    const code = await host.locator("#ticket-code").innerText();
    const src = await host.locator("#qr").getAttribute("src");
    await phone.addInitScript(source => {
      Object.defineProperty(navigator.mediaDevices,"getUserMedia",{value:async options => {
        window.cameraOptions = options;
        const canvas = document.createElement("canvas");
        canvas.width = 600; canvas.height = 450;
        const ctx = canvas.getContext("2d"), frame = new Image();
        frame.src = source;
        await frame.decode();
        const stream = canvas.captureStream(12);
        window.cameraTrack = stream.getVideoTracks()[0];
        const tick = setInterval(() => {
          if (window.cameraTrack.readyState === "ended") { clearInterval(tick); return; }
          ctx.fillStyle = "#fff";
          ctx.fillRect(0,0,600,450);
          if (window.showFixtureQr) ctx.drawImage(frame,150,75,300,300);
        },80);
        return stream;
      }});
    },src);
    let requests = 0;
    phone.on("request",req => { if (req.url().includes("/api/web/")) requests++; });
    await phone.goto("./");
    await phone.getByRole("button",{name:/扫码加入/}).click();
    await expect(phone.getByRole("dialog",{name:"扫描配对二维码"})).toBeVisible();
    await expect(phone.locator("#scan-status")).toContainText("放入框内");
    const options = await phone.evaluate(() => window.cameraOptions);
    expect(options.audio).toBe(false);
    expect(options.video.facingMode.ideal).toBe("environment");
    await phone.locator("#scan-dialog").screenshot({path:info.outputPath("phone-camera.png")});
    await phone.evaluate(() => { window.showFixtureQr = true; });
    await expect(phone.getByRole("dialog",{name:"加入配对"})).toBeVisible();
    await expect(phone.locator("#code")).toHaveValue(code);
    await expect(phone.locator("#target-hint")).toContainText("确认来源");
    expect(await phone.evaluate(() => window.cameraTrack.readyState)).toBe("ended");
    expect(requests).toBe(0);
    await phone.locator("#join").click();
    await host.locator("#approve").click({timeout:15000});
    await expect(phone.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
    await expect(host.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
  } finally { await host.close(); await phone.close(); }
});

test("Album fallback rejects other QR URLs without leaving the workbench", async ({browser,baseURL}, info) => {
  const phone = await browser.newPage({baseURL,...mobileOptions});
  try {
    await phone.addInitScript(() => {
      Object.defineProperty(navigator.mediaDevices,"getUserMedia",{value:() =>
        Promise.reject(new DOMException("Permission denied","NotAllowedError"))});
    });
    await phone.goto("./");
    await phone.locator("#scan-open").click();
    await expect(phone.locator("#scan-error")).toContainText("相机权限未开启");
    await phone.locator("#scan-dialog").screenshot({path:info.outputPath("phone-fallback.png")});
    const choose = phone.waitForEvent("filechooser");
    await phone.locator("#scan-photo").click();
    await (await choose).setFiles(image("https://unrelated.invalid/CampusLink/#code=0123ABCD"));
    await expect(phone.locator("#scan-error")).toContainText("CampusLink");
    await expect(phone.locator("#scan-dialog")).toBeVisible();
    expect(phone.url()).toBe(baseURL);
    await phone.locator("#scan-file").setInputFiles(image(new URL("#code=0123ABCD",baseURL).href));
    await expect(phone.locator("#code")).toHaveValue("0123ABCD");
    await phone.locator("#close-pair").click();
    await phone.locator("#scan-open").click();
    await phone.locator("#scan-manual").click();
    await expect(phone.getByRole("dialog",{name:"加入配对"})).toBeVisible();
    await expect(phone.locator("#code")).toHaveValue("");
  } finally { await phone.close(); }
});

test("Closing before camera access resolves still releases the stream", async ({browser,baseURL}) => {
  const phone = await browser.newPage({baseURL,...mobileOptions});
  try {
    await phone.addInitScript(() => {
      Object.defineProperty(navigator.mediaDevices,"getUserMedia",{value:() => new Promise(resolve => {
        window.allowTestCamera = () => {
          const canvas = document.createElement("canvas");
          const stream = canvas.captureStream();
          window.lateTrack = stream.getVideoTracks()[0];
          resolve(stream);
        };
      })});
    });
    await phone.goto("./");
    await phone.locator("#scan-open").click();
    await expect(phone.locator("#scan-status")).toContainText("正在打开相机");
    await phone.locator("#close-scan").click();
    await phone.evaluate(() => window.allowTestCamera());
    await expect.poll(() => phone.evaluate(() => window.lateTrack.readyState)).toBe("ended");
    await expect(phone.locator("#scan-dialog")).toBeHidden();
    await expect(phone.locator("#scan-open")).toBeFocused();
  } finally { await phone.close(); }
});
