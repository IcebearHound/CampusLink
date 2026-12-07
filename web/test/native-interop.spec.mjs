import { test, expect } from "@playwright/test";
import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import { readFile } from "node:fs/promises";
import { resolve } from "node:path";

const dll = process.env.CAMPUSLINK_NATIVE_SMOKE_DLL;
test.skip(!dll, "Requires the Windows .NET smoke binary and the native RTC library.");

function nativeProbe(mode) {
  const process = spawn(processEnv("CAMPUSLINK_DOTNET","dotnet"),
    [resolve(dll),"--browser-probe",...(mode==="cloud"?["--cloud"]:mode==="join"?["--join"]:[])],
    {windowsHide:true,stdio:["pipe","pipe","pipe"],env:{...globalThis.process.env,
      CAMPUSLINK_TEST_ORIGIN: processEnv("CAMPUSLINK_NATIVE_SIGNALING","http://127.0.0.1:43137")}});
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

for (const mode of ["cloud","manual","join"]) test("Windows native WebRTC with Chromium: "+mode,async ({page,baseURL})=>{
  const native=nativeProbe(mode);
  try {
    if(mode==="cloud") {
      const code=await native.wait("CODE ");
      await page.goto(new URL("#code="+code,baseURL).href);
      await expect(page.locator("#code")).toHaveValue(code);
      await page.locator("#join").click();
    } else if(mode==="manual") {
      const link=new URL(await native.wait("LINK "));
      await page.goto(new URL(link.hash,baseURL).href);
      await expect(page.locator("#target-hint")).toContainText("Windows 原生测试");
      await page.locator("#join").click();
      await expect(page.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:12000});
      const reply=new URL(await page.locator("#manual-output").inputValue());
      native.answer("https://icebearhound.github.io/CampusLink/"+reply.hash);
    } else {
      await native.wait("WAIT");
      await page.goto("./");
      await page.locator("#manual-open").click();
      await expect(page.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:12000});
      const offer=new URL(await page.locator("#manual-output").inputValue());
      native.answer("https://icebearhound.github.io/CampusLink/"+offer.hash);
      await page.locator("#manual-input").fill(await native.wait("LINK "));
      await page.locator("#manual-apply").click();
    }
    await native.wait("READY");
    await expect(page.locator("#connection")).toHaveText(/直连$/,{timeout:35000});
    const received=page.getByRole("listitem").filter({hasText:"native-offer.bin"});
    await received.getByRole("button",{name:"接收",exact:true}).click();
    await expect(received).toContainText("已完成");
    const saved=page.waitForEvent("download");
    await received.getByRole("link",{name:"保存文件"}).click();
    expect(await readFile(await (await saved).path())).toEqual(Buffer.alloc(708001,37));
    await page.locator("#clipboard").fill("来自浏览器的文本");
    await page.locator("#send-clip").click();
    await native.wait("DONE");
  } finally { native.stop(); }
});
