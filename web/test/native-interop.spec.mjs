import { test, expect } from "@playwright/test";
import { execFile, spawn } from "node:child_process";
import { promisify } from "node:util";
import { createInterface } from "node:readline";
import { readFile } from "node:fs/promises";
import { resolve } from "node:path";

const dll = process.env.CAMPUSLINK_NATIVE_SMOKE_DLL;
test.skip(!dll, "Requires the Windows .NET smoke binary and the native RTC library.");

function nativeProbe(mode) {
  const process = spawn(processEnv("CAMPUSLINK_DOTNET","dotnet"),
    [resolve(dll),mode==="mesh" ? "--mesh-probe" : "--browser-probe",...(mode.startsWith("cloud")?["--cloud"]:[]),...(mode.endsWith("join")?["--join"]:[])],
    {windowsHide:true,stdio:["pipe","pipe","pipe"],env:{...globalThis.process.env,
      CAMPUSLINK_TEST_ORIGIN: processEnv("CAMPUSLINK_NATIVE_SIGNALING","http://127.0.0.1:" + processEnv("CAMPUSLINK_TEST_PAIR_PORT","43137"))}});
  const output=[], waiters=new Set();
  let stderr="", exited=false;
  process.stderr.setEncoding("utf8").on("data",chunk=>{stderr+=chunk;});
  createInterface({input:process.stdout}).on("line",line=>{
    output.push(line);
    for(const w of waiters) if(line.startsWith(w.marker)){waiters.delete(w);w.resolve(line.slice(w.marker.length));}
  });
  const reject=why=>{
    exited=true;
    for(const w of waiters) w.reject(why);
    waiters.clear();
  };
  process.on("error",reject);
  process.on("exit",code=>reject(new Error("Native probe exited: "+code+" "+stderr)));
  return {
    wait(marker) {
      const message=output.find(line=>line.startsWith(marker));
      if(message!==undefined) return Promise.resolve(message.slice(marker.length));
      if(exited) return Promise.reject(new Error("Native probe already exited: "+stderr));
      return new Promise((resolve,reject)=>waiters.add({marker,resolve,reject}));
    },
    answer(link) { process.stdin.write(link+"\n"); },
    stop() { if(!exited) process.kill(); }
  };
}
function processEnv(key,fallback) { return process.env[key] || fallback; }

test("Windows trusted peers recover with stale addresses and a late mailbox",async ()=>{
  const desktop=process.env.CAMPUSLINK_DESKTOP_PROBE_DLL;
  test.skip(!desktop, "Requires the Windows desktop probe.");
  const url="http://127.0.0.1:" + processEnv("CAMPUSLINK_TEST_PAIR_PORT","43137");
  await promisify(execFile)(processEnv("CAMPUSLINK_DOTNET","dotnet"),
    [resolve(desktop),"--group-relay",url],{windowsHide:true,timeout:65000});
});

test("Windows native room sends directly to two browsers and receives a reply",async ({browser,baseURL})=>{
  const native=nativeProbe("mesh");
  const contexts=await Promise.all([browser.newContext(),browser.newContext()]);
  try {
    const code=await native.wait("CODE ");
    const [a,b]=await Promise.all(contexts.map(async (ctx,i)=>{
      const page=await ctx.newPage();
      await page.goto(baseURL);
      await page.locator("#name").fill("网页"+i);
      await page.evaluate(code=>location.hash="room="+code,code);
      await expect(page.locator("#code")).toHaveValue(new URL("#room="+code,baseURL).href);
      await page.locator("#join-form button[type=submit]").click();
      return page;
    }));
    await native.wait("READY");
    for (const p of [a,b]) {
      const row=p.locator("#transfers li").filter({hasText:"Windows群发.txt"});
      await row.getByRole("button",{name:"接收",exact:true}).click();
      await expect(row).toContainText("已完成");
    }
    await native.wait("SENT");
    await a.locator("#files").setInputFiles({name:"网页回传.txt",mimeType:"text/plain",buffer:Buffer.from("Web replies directly")});
    await a.getByRole("button",{name:"发送刚添加的文件…"}).click();
    const d=a.getByRole("dialog",{name:"选择接收设备"});
    await d.getByRole("checkbox",{name:"Windows 房主",exact:true}).check();
    await d.getByRole("button",{name:"发送",exact:true}).click();
    expect(await native.wait("RECEIVED ")).toBe("Web replies directly");
    await expect(b.locator("#transfers")).not.toContainText("网页回传.txt");
  } finally { native.stop(); await Promise.all(contexts.map(ctx=>ctx.close())); }
});

for (const mode of ["cloud","cloud-join","manual","join"]) test("Windows native WebRTC with Chromium: "+mode,async ({page,baseURL})=>{
  const native=nativeProbe(mode);
  try {
    await page.addInitScript(() => {
      Object.defineProperty(navigator.permissions,"query",{value:async () => ({state:"granted"})});
      Object.defineProperty(document,"hasFocus",{value:() => true});
      window.testClipboard = "绑定前的内容";
      Object.defineProperty(navigator,"clipboard",{value:{
        readText:async () => window.testClipboard, writeText:async value => { window.testClipboard = value; }
      }});
    });
    if(mode==="cloud") {
      const code=await native.wait("CODE ");
      await page.goto(new URL("#code="+code,baseURL).href);
      await expect(page.locator("#code")).toHaveValue(code);
      await page.locator("#join").click();
    } else if(mode==="cloud-join") {
      await native.wait("WAIT");
      await page.goto("./");
      await page.locator("#create").click();
      const code = page.locator("#ticket-code");
      await expect(code).toHaveText(/^[0-9A-Z]{8}$/);
      native.answer(await code.innerText());
      await expect(page.locator("#pair-message")).toContainText("Windows 原生测试");
      await page.locator("#approve").click();
    } else if(mode==="manual") {
      const link=new URL(await native.wait("LINK "));
      expect(link.hash).toMatch(/^#invite=z1\./);
      await page.goto(new URL(link.hash,baseURL).href);
      await expect(page.locator("#target-hint")).toContainText("Windows 原生测试");
      await page.locator("#join").click();
      await expect(page.locator("#manual-output")).toHaveValue(/#invite=z1\./,{timeout:12000});
      const reply=new URL(await page.locator("#manual-output").inputValue());
      native.answer("https://icebearhound.github.io/CampusLink/"+reply.hash);
    } else {
      await native.wait("WAIT");
      await page.goto("./");
      await page.locator("#manual-open").click();
      await expect(page.locator("#manual-output")).toHaveValue(/#invite=z1\./,{timeout:12000});
      const offer=new URL(await page.locator("#manual-output").inputValue());
      native.answer("https://icebearhound.github.io/CampusLink/"+offer.hash);
      await page.locator("#manual-input").fill(await native.wait("LINK "));
      await page.locator("#manual-apply").click();
    }
    await native.wait("READY");
    await expect(page.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
    await page.getByRole("button",{name:"打开文件夹 Windows",exact:true}).click();
    await page.getByRole("button",{name:"打开文件夹 项目",exact:true}).click();
    const received=page.locator("#workspace-files li").filter({hasText:"native-offer.bin"});
    await expect(received).toBeVisible();
    const saved=page.waitForEvent("download");
    await received.getByRole("link",{name:"保存文件"}).click();
    expect(await readFile(await (await saved).path())).toEqual(Buffer.alloc(708001,37));
    await page.locator("#folders").evaluate(input => {
      const files = new DataTransfer();
      const file = new File(["browser file"],"回传.txt");
      Object.defineProperty(file,"webkitRelativePath",{value:"网页/嵌套/回传.txt"});
      files.items.add(file);
      input.files = files.files;
      input.dispatchEvent(new Event("change",{bubbles:true}));
    });
    await native.wait("SHARED");
    const consent = page.getByRole("dialog",{name:"同意绑定剪贴板？"});
    await expect(consent).toContainText("Windows 原生测试");
    await consent.getByRole("button",{name:"同意绑定"}).click();
    await expect(page.locator("#clip-status")).toContainText("前台时自动同步");
    await page.evaluate(() => { window.testClipboard = "来自浏览器的文本"; });
    await expect.poll(() => page.evaluate(() => window.testClipboard)).toBe("来自 Windows 的自动同步");
    await expect(page.locator("#clip-records")).toContainText("对方 · Windows 原生测试");
    native.answer("DONE");
    await native.wait("DONE");
  } finally { native.stop(); }
});
