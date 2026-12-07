import { test, expect, devices } from "@playwright/test";
import { readFile } from "node:fs/promises";
import { unzipSync } from "fflate";

async function connect(a,b) {
  await a.locator("#create").click();
  await expect(a.locator("#ticket-code")).toHaveText(/^[A-Z0-9]{8}$/,{timeout:15000});
  const code = await a.locator("#ticket-code").innerText();
  await expect(a.locator("#qr")).toHaveAttribute("src",/^data:image\/gif/);
  await b.goto("./#code=" + code);
  await expect(b.locator("#code")).toHaveValue(code);
  await b.locator("#name").fill("接收设备");
  await b.locator("#join").click();
  await expect(a.locator("#pair-message")).toContainText("接收设备",{timeout:12000});
  await a.locator("#approve").click();
  await expect(a.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
  await expect(b.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
}

test("Cloud pair, two-way verified transfers, clipboard, folder, mobile layout", async ({browser,baseURL}, info) => {
  const a = await browser.newPage({baseURL, viewport:{width:1320,height:1040}});
  const b = await browser.newPage({baseURL, ...devices["iPhone 13"], defaultBrowserType:undefined});
  try {
    await a.goto("./");
    await b.goto("./");
    await expect(b.locator("h1")).toContainText("直接传");
    expect(await b.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(390);
    await expect(a.locator("#windows")).toHaveAttribute("href",/\/CampusLink-\d+\.\d+\.\d+-win-x64-Setup\.exe$/);
    await a.screenshot({path:info.outputPath("desktop.png"),fullPage:true});
    await b.screenshot({path:info.outputPath("mobile.png"),fullPage:true});
    await a.locator("#name").fill("发送设备");
    await connect(a,b);
    const payload = Buffer.alloc(701000, 37);
    await a.locator("#files").setInputFiles({name:"跨设备.bin",mimeType:"application/octet-stream",buffer:payload});
    const received = b.getByRole("listitem").filter({hasText:"跨设备.bin"});
    await received.getByRole("button",{name:"接收",exact:true}).click();
    await expect(received).toContainText("已完成",{timeout:25000});
    const saved = b.waitForEvent("download");
    await received.getByRole("link",{name:"保存文件"}).click();
    expect(await readFile(await (await saved).path())).toEqual(payload);

    await b.locator("#clipboard").fill("来自移动端的剪贴板\nCampusLink");
    await b.locator("#send-clip").click();
    const clip = a.getByRole("listitem").filter({hasText:"剪贴板文本"});
    await clip.getByRole("button",{name:"接收",exact:true}).click();
    await expect(clip.locator("pre")).toHaveText("来自移动端的剪贴板\nCampusLink");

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

test("Manual invitations connect without signaling", async ({browser,baseURL}) => {
  const a = await browser.newPage({baseURL});
  const b = await browser.newPage({baseURL});
  try {
    await a.goto("./");
    await a.locator("#manual-open").click();
    const wire = a.locator("#manual-output");
    await expect(wire).toHaveValue(/#invite=/,{timeout:12000});
    await b.goto(await wire.inputValue());
    await b.getByRole("button",{name:/接受.*的邀请/}).click();
    await expect(b.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:12000});
    await a.locator("#manual-input").fill(await b.locator("#manual-output").inputValue());
    await a.locator("#manual-apply").click();
    await expect(a.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
    await expect(b.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
  } finally { await a.close(); await b.close(); }
});
