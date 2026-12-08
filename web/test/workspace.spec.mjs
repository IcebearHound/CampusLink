import { test, expect, devices } from "@playwright/test";
import { readFile } from "node:fs/promises";

async function openFolders(page,...names) {
  for (const name of names) await page.getByRole("button",{name:"打开文件夹 " + name,exact:true}).click();
}

async function connect(a,b,info) {
  await a.locator("#create").click();
  await expect(a.locator("#ticket-code")).toHaveText(/^[A-Z0-9]{8}$/,{timeout:15000});
  const code = await a.locator("#ticket-code").innerText();
  await expect(a.locator("#qr")).toHaveAttribute("src",/^data:image\/gif/);
  await a.evaluate(() => Object.defineProperty(navigator,"clipboard",{configurable:true,value:{
    writeText:() => Promise.reject(new Error("Clipboard permission denied"))
  }}));
  await a.locator("#pair-dialog").screenshot({path:info.outputPath("cloud-invite.png")});
  await a.locator("#copy-ticket").click();
  await expect(a.locator("#ticket-link")).toBeVisible();
  await expect(a.locator("#ticket-link")).toHaveValue(new URL("./#code=" + code,a.url()).href);
  await b.goto("./");
  await b.locator("#name").fill("接收设备");
  await b.locator("#join-open").click();
  await b.locator("#code").fill(await a.locator("#ticket-link").inputValue());
  await b.locator("#join").click();
  await expect(b.locator("#pair-message")).toContainText("等待对方允许连接",{timeout:12000});
  await expect(a.locator("#pair-message")).toContainText("接收设备",{timeout:12000});
  await a.locator("#pair-dialog").screenshot({path:info.outputPath("approve.png")});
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
    await a.screenshot({path:info.outputPath("desktop.png"),fullPage:true});
    await b.screenshot({path:info.outputPath("mobile.png"),fullPage:true});
    await a.locator("#name").fill("发送设备");
    await connect(a,b,info);
    const payload = Buffer.alloc(701000, 37);
    await a.locator("#files").setInputFiles({name:"跨设备.bin",mimeType:"application/octet-stream",buffer:payload});
    const received = b.locator("#workspace-files li").filter({hasText:"跨设备.bin"});
    await expect(received).toBeVisible({timeout:25000});
    await expect(b.locator("#transfers").getByRole("button",{name:"接收",exact:true})).toHaveCount(0);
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
    await openFolders(b,"demo","nested");
    const nestedFile = b.locator("#workspace-files li").filter({hasText:"note.txt"});
    await expect(nestedFile).toBeVisible();
    await expect(b.locator("#workspace-path [aria-current]")).toHaveText("nested");
    const download = b.waitForEvent("download");
    await nestedFile.getByRole("link",{name:"保存文件"}).click();
    expect((await download).suggestedFilename()).toBe("note.txt");
    expect(await readFile(await (await download).path(),"utf8")).toBe("hello");
    await nestedFile.getByRole("button",{name:"发送"}).click();
    await openFolders(a,"demo","nested");
    await expect(a.locator("#workspace-files")).toContainText("note (2).txt");
    await a.locator("#workspace-path").getByRole("button",{name:"根目录"}).click();
    await b.locator("#workspace-path").getByRole("button",{name:"根目录"}).click();

    await b.locator("#drop").evaluate(drop => {
      const file = {name:"note.txt",isFile:true,file:ok => ok(new File(["from browser drop"],"note.txt"))};
      const directory = (name,entries) => ({name,isDirectory:true,createReader() {
        const batches = entries.map(entry => [entry]);
        return {readEntries:ok => ok(batches.shift() ?? [])};
      }});
      const root = directory("拖入",[directory("子目录",[file]),{...file,name:"second.txt"}]);
      const event = new Event("drop",{bubbles:true,cancelable:true});
      Object.defineProperty(event,"dataTransfer",{value:{types:["Files"],files:[],items:[{
        kind:"file",webkitGetAsEntry:() => root
      }]}});
      drop.dispatchEvent(event);
    });
    await openFolders(a,"拖入");
    await expect(a.locator("#workspace-files")).toContainText("second.txt");
    await openFolders(a,"子目录");
    await expect(a.locator("#workspace-files")).toContainText("note.txt");
    await a.locator("#workspace-path").getByRole("button",{name:"根目录"}).click();

    await a.locator("#files").setInputFiles({name:"跨设备.bin",mimeType:"application/octet-stream",buffer:Buffer.from("second")});
    await expect(b.locator("#workspace-files")).toContainText("跨设备 (2).bin");
    await b.locator("#clear-history").click();
    await expect(b.locator("#transfers")).not.toContainText("跨设备.bin");
    await expect(received).toBeVisible();

    await b.locator("#stop").click();
    await b.locator("#keep-connected").click();
    await expect(b.locator("#connection")).toHaveText(/直连$/);
    await b.locator("#stop").click();
    await b.locator("#disconnect").click();
    await expect(a.locator("#connection")).toHaveText("未连接",{timeout:15000});
    await b.reload();
    await openFolders(b,"demo","nested");
    await expect(nestedFile).toBeVisible();
    await b.locator("#workspace-path").getByRole("button",{name:"根目录"}).click();
    const persisted = b.waitForEvent("download");
    await received.getByRole("link",{name:"保存文件"}).click();
    expect(await readFile(await (await persisted).path())).toEqual(payload);
    await b.locator("#files").setInputFiles({name:"离线.txt",mimeType:"text/plain",buffer:Buffer.from("offline")});
    await expect(b.locator("#workspace-files")).toContainText("离线.txt");
    await expect(a.locator("#workspace-files")).not.toContainText("离线.txt");
  } finally { await a.close(); await b.close(); }
});

test("Workspace loading, retry, empty and saved states stay in place", async ({page}, info) => {
  await page.setViewportSize({width:390,height:900});
  await page.emulateMedia({colorScheme:"dark", reducedMotion:"reduce"});
  await page.addInitScript(() => {
    const realOpen = indexedDB.open.bind(indexedDB);
    let held = true;
    indexedDB.open = (...args) => {
      if (held && args[0] === "campuslink-workspace") {
        held = false;
        const request = {};
        window.failWorkspaceLoad = () => request.onerror();
        return request;
      }
      return realOpen(...args);
    };
  });
  await page.goto("./");
  await expect(page.getByRole("progressbar",{name:"正在加载工作区"})).toBeVisible();
  await expect(page.locator("#workspace-state")).toHaveCSS("background-color","rgb(15, 26, 47)");
  await page.locator(".workspace-column").screenshot({path:info.outputPath("workspace-loading.png")});
  await page.evaluate(() => window.failWorkspaceLoad());
  await expect(page.locator("#workspace-state")).toContainText("暂时无法读取工作区");
  await page.locator("#workspace-retry").click();
  await expect(page.locator("#workspace-state")).toContainText("工作区还没有文件");
  await page.locator("#files").setInputFiles({name:"status.txt",mimeType:"text/plain",buffer:Buffer.from("saved")});
  await expect(page.locator("#workspace-import")).toContainText("已存入共享工作区");
  await expect(page.locator("#workspace-files")).toContainText("status.txt");
  await expect(page.locator("#workspace-state")).toBeHidden();
  await expect(page.locator("#import-progress")).toBeHidden();
  await page.locator(".workspace-column").screenshot({path:info.outputPath("workspace-saved.png")});
});

test("Browse folders offline and return to a parent when the last file is removed", async ({page},info) => {
  await page.setViewportSize({width:390,height:900});
  await page.goto("./");
  await page.locator("#folders").evaluate(input => {
    const dt = new DataTransfer();
    for (const path of ["设计文档/初稿/说明.txt","设计文档/计划.txt","资料/计划.txt"]) {
      const file = new File([path],path.split("/").at(-1));
      Object.defineProperty(file,"webkitRelativePath",{value:path});
      dt.items.add(file);
    }
    input.files = dt.files;
    input.dispatchEvent(new Event("change",{bubbles:true}));
  });
  await expect(page.locator("#workspace-count")).toHaveText("2 项");
  await openFolders(page,"设计文档");
  await expect(page.locator("#workspace-files li").first()).toHaveText("初稿");
  await expect(page.locator("#workspace-files")).toContainText("计划.txt");
  await expect(page.locator("#workspace-files")).not.toContainText("说明.txt");
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
  await page.locator(".workspace-files").screenshot({path:info.outputPath("workspace-folders-mobile.png")});
  await openFolders(page,"初稿");
  await expect(page.locator("[aria-current=location]")).toBeFocused();
  await expect(page.locator("#workspace-files").getByRole("button",{name:"发送"})).toHaveCount(0);
  page.once("dialog", dialog => dialog.dismiss());
  await page.locator("#workspace-files").getByRole("button",{name:"移除"}).click();
  await expect(page.locator("#workspace-files")).toContainText("说明.txt");
  page.once("dialog", dialog => dialog.accept());
  await page.locator("#workspace-files").getByRole("button",{name:"移除"}).click();
  await expect(page.locator("[aria-current=location]")).toHaveText("设计文档");
  await expect(page.locator("#workspace-files")).toContainText("计划.txt");
  await expect(page.locator("#workspace-files")).not.toContainText("初稿");
  await page.locator("#workspace-path").getByRole("button",{name:"根目录"}).click();
  await openFolders(page,"资料");
  await expect(page.locator("#workspace-files")).toContainText("计划.txt");
});

test("Dark blue appearance uses the vector mark in the header", async ({page}, info) => {
  await page.emulateMedia({colorScheme:"dark"});
  await page.goto("./");
  await expect(page.locator("body")).toHaveCSS("background-color","rgb(11, 20, 37)");
  await expect(page.locator("#create .tile")).toHaveCSS("background-color","rgb(138, 184, 255)");
  await expect(page.locator(".brand img")).toHaveJSProperty("naturalWidth",64);
  await page.screenshot({path:info.outputPath("dark.png"),fullPage:true});
});

test("Manual invitations connect without signaling", async ({browser,baseURL}, info) => {
  const a = await browser.newPage({baseURL});
  const b = await browser.newPage({baseURL});
  try {
    await a.goto("./");
    await a.evaluate(() => Object.defineProperty(navigator,"clipboard",{value:{
      writeText:async value => { window.copiedOfflineLink = value; }
    }}));
    await a.locator("#manual-open").click();
    const wire = a.locator("#manual-output");
    await expect(wire).toHaveValue(/#invite=z1\./,{timeout:12000});
    await a.locator("#copy-manual-compat").click();
    await expect.poll(() => a.evaluate(() => window.copiedOfflineLink)).toMatch(/#invite=%7B/);
    await a.locator("#pair-dialog").screenshot({path:info.outputPath("offline-offer.png")});
    await b.goto("./");
    await b.locator("#join-open").click();
    await b.locator("#code").fill("发你的邀请：[" + "配对](" + await wire.inputValue() + ")");
    await b.locator("#join").click();
    await expect(b.locator("#manual-output")).toHaveValue(/#invite=z1\./,{timeout:12000});
    await a.locator("#manual-input").fill(await wire.inputValue());
    await a.locator("#manual-apply").click();
    await expect(a.locator("#dialog-error")).toContainText("应答链接");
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

    await host.locator("#close-pair").click();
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
    await host.locator("#disconnect").click();
    expect(await host.evaluate(() => window.desktopMessages.at(-1))).toBe("campuslink:idle");
  } finally { await host.close(); await peer.close(); }
});

test("A scanned invitation opens the join dialog; rejection and Escape return to pairing", async ({browser,baseURL}, info) => {
  const host = await browser.newPage({baseURL,colorScheme:"dark"});
  const mobile = await browser.newPage({baseURL,...devices["iPhone 13"],defaultBrowserType:undefined,colorScheme:"dark"});
  try {
    await host.goto("./");
    await host.locator("#create").click();
    const code = host.locator("#ticket-code");
    await expect(code).toHaveText(/^[A-Z0-9]{8}$/,{timeout:15000});
    await expect(host.locator("#ticket-time")).toHaveText(/剩余 [0-5]:\d{2}/);
    await host.locator("#pair-dialog").screenshot({path:info.outputPath("dark-invite.png")});
    await mobile.goto(new URL("#code="+await code.innerText(),baseURL).href);
    await expect(mobile.getByRole("dialog",{name:"加入配对"})).toBeVisible();
    await expect(mobile.locator("#target-hint")).toContainText("确认来源");
    await expect(mobile).not.toHaveURL(/#code=/);
    await mobile.locator("#pair-dialog").screenshot({path:info.outputPath("mobile-join.png")});
    await mobile.locator("#join").click();
    await expect(host.getByRole("dialog",{name:"允许此设备连接？"})).toBeVisible({timeout:12000});
    await host.locator("#deny").click();
    await expect(mobile.getByRole("dialog",{name:"配对未完成"})).toContainText("对方拒绝了配对",{timeout:12000});
    await mobile.keyboard.press("Escape");
    await expect(mobile.locator("#pair-dialog")).not.toBeVisible();
    await expect(mobile.locator("#join-open")).toBeVisible();
    await mobile.locator("#join-open").click();
    await mobile.locator("#code").fill("CL1|fixture");
    await mobile.keyboard.press("Enter");
    await expect(mobile.locator("#dialog-error")).toContainText("8 位配对码");
    await expect(mobile.getByRole("dialog",{name:"加入配对"})).toBeVisible();
  } finally { await host.close(); await mobile.close(); }
});
