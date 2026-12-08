import { test, expect, devices } from "@playwright/test";
import { readFile } from "node:fs/promises";
import { unzipSync } from "fflate";

async function connect(a,b) {
  await a.locator("#create").click();
  await expect(a.locator("#ticket-code")).toHaveText(/^[A-Z0-9]{8}$/,{timeout:15000});
  const code = await a.locator("#ticket-code").innerText();
  await expect(a.locator("#qr")).toHaveAttribute("src",/^data:image\/gif/);
  await a.evaluate(() => Object.defineProperty(navigator,"clipboard",{configurable:true,value:{
    writeText:() => Promise.reject(new Error("Clipboard permission denied"))
  }}));
  await a.locator("#copy-ticket").click();
  await expect(a.locator("#ticket-link")).toBeVisible();
  await expect(a.locator("#ticket-link")).toHaveValue(new URL("./#code=" + code,a.url()).href);
  await b.goto("./");
  await b.locator("#code").fill(await a.locator("#ticket-link").inputValue());
  await b.locator("#name").fill("接收设备");
  await b.locator("#join").click();
  await expect(a.locator("#pair-message")).toContainText("接收设备",{timeout:12000});
  await a.locator("#approve").click();
  await expect(a.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
  await expect(b.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
}

test("Cloud pair, two-way verified transfers, clipboard, folder, mobile layout", async ({browser,baseURL}, info) => {
  const a = await browser.newPage({baseURL, colorScheme:"light", viewport:{width:1320,height:1040}});
  const b = await browser.newPage({baseURL, ...devices["iPhone 13"], defaultBrowserType:undefined, colorScheme:"light"});
  try {
    await a.goto("./");
    await b.goto("./");
    await expect(b.locator("h1")).toContainText("直接传");
    expect(await b.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
    await expect(a.locator("#windows")).toHaveAttribute("href",/\/CampusLink-\d+\.\d+\.\d+-win-x64-Setup\.exe$/);
    await expect(a.locator("#windows-portable")).toHaveAttribute("href",/\/CampusLink-\d+\.\d+\.\d+-win-x64\.zip$/);
    await b.getByRole("link",{name:"Windows 下载"}).click();
    await expect(b.locator("#desktop-save")).toBeInViewport();
    await expect(b.locator("#desktop-save")).toContainText("从网页发送");
    await b.goto("./");
    await a.screenshot({path:info.outputPath("desktop.png"),fullPage:true});
    await b.screenshot({path:info.outputPath("mobile.png"),fullPage:true});
    await a.locator("#name").fill("发送设备");
    await connect(a,b);
    const payload = Buffer.alloc(701000, 37);
    await a.locator("#files").setInputFiles({name:"跨设备.bin",mimeType:"application/octet-stream",buffer:payload});
    const received = b.getByRole("listitem").filter({hasText:"跨设备.bin"});
    await received.getByRole("button",{name:"接收",exact:true}).click();
    await expect(received).toContainText("已完成",{timeout:25000});
    await received.getByRole("link",{name:"用桌面 App 接收"}).click();
    await expect(b).toHaveURL(/#desktop-app$/);
    await expect(b.locator("#desktop-save")).toBeInViewport();
    await b.screenshot({path:info.outputPath("received.png"),fullPage:true});
    const saved = b.waitForEvent("download");
    await received.getByRole("link",{name:"保存文件"}).click();
    expect(await readFile(await (await saved).path())).toEqual(payload);

    await a.locator("#clip-toggle").click();
    await expect(a.locator("#clip-status")).toContainText("等待对方开启绑定");
    await expect(a.locator("#clip-records li")).toHaveCount(0);
    await b.evaluate(() => {
      Object.defineProperty(navigator.permissions,"query",{value:async () => ({state:"denied"})});
    });
    await b.locator("#clip-toggle").click();
    await expect(b.locator("#clip-input")).toBeVisible();
    await b.locator("#clip-input").evaluate(input => {
      const dt = new DataTransfer();
      dt.setData("text/plain","来自移动端的剪贴板\nCampusLink");
      input.dispatchEvent(new ClipboardEvent("paste",{clipboardData:dt,bubbles:true,cancelable:true}));
    });
    await expect(a.locator("#clip-records li")).toHaveCount(1);
    await expect(a.locator("#clip-records")).toContainText("对方 · 接收设备");
    await expect(a.locator("#clip-records")).toContainText("来自移动端的剪贴板");
    await expect(b.locator("#clip-records")).toContainText("本机 · 浏览器");
    await b.locator("#clip-input").evaluate(async input => {
      const png = await (await fetch("./icon-192.png")).blob();
      const dt = new DataTransfer();
      dt.items.add(new File([png],"clipboard.png",{type:"image/png"}));
      input.dispatchEvent(new ClipboardEvent("paste",{clipboardData:dt,bubbles:true,cancelable:true}));
    });
    await expect(a.locator("#clip-records li")).toHaveCount(2);
    const screenshot = a.locator("#clip-records li").first();
    await screenshot.locator("summary").click();
    await expect(screenshot.getByRole("img",{name:"剪贴板图片"})).toBeVisible();
    await b.screenshot({path:info.outputPath("clipboard-mobile.png"),fullPage:true});
    await a.locator("#clip-toggle").click();
    await expect(b.locator("#clip-status")).toContainText("等待对方开启绑定");

    // FileList with relative paths, equivalent to the directory picker's change event.
    await a.locator("#folders").evaluate(input => {
      const dt = new DataTransfer();
      const f = new File(["hello"],"note.txt");
      Object.defineProperty(f,"webkitRelativePath",{value:"demo/nested/note.txt"});
      dt.items.add(f); input.files = dt.files;
      input.dispatchEvent(new Event("change",{bubbles:true}));
    });
    const folder = b.getByRole("listitem").filter({hasText:"demo.zip"});
    await folder.getByRole("button",{name:"接收",exact:true}).click();
    await expect(folder).toContainText("已完成");
    const zipDownload = b.waitForEvent("download");
    await folder.getByRole("link",{name:"保存文件"}).click();
    const zip = unzipSync(await readFile(await (await zipDownload).path()));
    expect(Buffer.from(zip["demo/nested/note.txt"]).toString()).toBe("hello");

    await b.locator("#stop").click();
    await expect(a.locator("#connection")).toHaveText("未连接",{timeout:15000});
  } finally { await a.close(); await b.close(); }
});

test("Dark appearance uses the generated mark in the header", async ({page}, info) => {
  await page.emulateMedia({colorScheme:"dark"});
  await page.goto("./");
  await expect(page.locator("body")).toHaveCSS("background-color","rgb(29, 23, 40)");
  await expect(page.locator("#join")).toHaveCSS("background-color","rgb(255, 186, 118)");
  expect(await page.locator(".brand img").evaluate(img => img.complete && img.naturalWidth === 192)).toBe(true);
  await page.screenshot({path:info.outputPath("dark.png"),fullPage:true});
});

test("Manual invitations connect without signaling", async ({browser,baseURL}) => {
  const a = await browser.newPage({baseURL});
  const b = await browser.newPage({baseURL});
  try {
    await a.goto("./");
    await a.locator("#manual-open").click();
    const wire = a.locator("#manual-output");
    await expect(wire).toHaveValue(/#invite=/,{timeout:12000});
    await b.goto("./");
    await b.locator("#code").fill("发你的邀请：[" + "配对](" + await wire.inputValue() + ")");
    await b.locator("#join").click();
    await expect(b.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:12000});
    await a.locator("#manual-input").fill(await b.locator("#manual-output").inputValue());
    await a.locator("#manual-apply").click();
    await expect(a.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
    await expect(b.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
  } finally { await a.close(); await b.close(); }
});

test("Desktop link import uses the existing workspace and protects the active pairing", async ({browser,baseURL}) => {
  const host = await browser.newPage({baseURL});
  const peer = await browser.newPage({baseURL});
  const receive = (page,url) => page.evaluate(url => window.chrome.webview.dispatchEvent(
    new MessageEvent("message",{data:{type:"campuslink:invite",url}})),url);
  const workspace = "https://icebearhound.github.io/CampusLink/";
  try {
    await host.addInitScript(() => {
      const bridge = new EventTarget();
      window.desktopMessages = [];
      bridge.postMessage = value => window.desktopMessages.push(value);
      (window.chrome ??= {}).webview = bridge;
    });
    await host.goto("./");
    await expect(host.locator("html")).toHaveAttribute("data-embedded","true");
    await expect(host.locator("#windows")).toBeHidden();
    expect(await host.evaluate(() => window.desktopMessages)).toContain("campuslink:ready");
    await receive(host,"https://other.example/CampusLink/#code=0123ABCD");
    await expect(host.locator("#code")).toHaveValue("");
    await receive(host,workspace + "#code=0123ABCD");
    await expect(host.locator("#code")).toHaveValue("0123ABCD");

    await host.locator("#manual-open").click();
    await expect(host.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:12000});
    await peer.goto(await host.locator("#manual-output").inputValue());
    await expect(peer.locator("#target-hint")).toBeVisible();
    await peer.locator("#join").click();
    await expect(peer.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:12000});
    const answer = new URL(await peer.locator("#manual-output").inputValue()).hash;
    await receive(host,workspace + answer);
    await expect(host.locator("#manual-input")).toHaveValue(workspace + answer);
    await host.locator("#manual-apply").click();
    await expect(host.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
    await expect(peer.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
    await receive(host,workspace + "#code=AAAABBBB");
    await expect(host.locator("#pair-error")).toContainText("请先结束当前配对或连接");
    await expect(host.locator("#connection")).toHaveText(/直连$/);
    await host.locator("#stop").click();
    expect(await host.evaluate(() => window.desktopMessages.at(-1))).toBe("campuslink:idle");
  } finally { await host.close(); await peer.close(); }
});
