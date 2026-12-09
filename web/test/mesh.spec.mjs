import { test, expect } from "@playwright/test";

test("three web room members connect directly, send to one, broadcast, and survive the host leaving",async ({browser,baseURL})=>{
  const make=async name=>{
    const context=await browser.newContext();
    const page=await context.newPage();
    await page.goto(baseURL);
    await page.locator("#name").fill(name);
    return {page,context};
  };
  const [a,b,c]=await Promise.all(["甲电脑","乙手机","丙手机"].map(make));
  const host=a.page, first=b.page, second=c.page;
  const join=async (page,code)=>{
    await page.getByRole("button",{name:"加入配对"}).click();
    await page.locator("#code").fill(code);
    await page.locator("#join-form button[type=submit]").click();
    await expect(page.locator("#room-status")).toContainText("等待房主允许");
    await host.getByRole("button",{name:"允许加入",exact:true}).click();
  };
  const send=async (page,name,body,target)=>{
    await page.locator("#files").setInputFiles({name,mimeType:"text/plain",buffer:Buffer.from(body)});
    await page.getByRole("button",{name:"发送刚添加的文件…"}).click();
    const d=page.getByRole("dialog",{name:"选择接收设备"});
    const confirm=d.getByRole("button",{name:"发送",exact:true});
    await expect(confirm).toBeDisabled();
    await d.getByRole("radio",{name:target ?? "发给全部已直连设备",exact:true}).check();
    await expect(confirm).toBeEnabled();
    await confirm.click();
  };
  const accept=async (page,name,body)=>{
    const row=page.locator("#transfers li").filter({hasText:name});
    await expect(page.locator("#incoming-link")).toHaveText("有文件等待接收");
    await expect(page.locator("#incoming-link")).toBeVisible();
    await row.getByRole("button",{name:"接收",exact:true}).click();
    await expect(row).toContainText("已完成");
    const file=page.locator("#workspace-files li").filter({hasText:name});
    const href=await file.getByRole("link",{name:"保存文件"}).getAttribute("href");
    expect(await page.evaluate(async u=>(await fetch(u)).text(),href)).toBe(body);
  };
  try {
    await host.getByRole("checkbox",{name:"允许更多设备加入"}).check();
    await host.getByRole("button",{name:"创建配对"}).click();
    await expect(host.locator("#room-code")).toHaveText(/^[A-Z0-9]{8}$/);
    const code=await host.locator("#room-code").textContent();
    await join(first,code);
    await join(second,code);
    for (const p of [host,first,second]) await expect(p.locator("#connection")).toHaveText("房间 · 2 台已直连",{timeout:45000});
    await send(first,"只给丙.txt","direct B to C","丙手机");
    await accept(second,"只给丙.txt","direct B to C");
    await expect(host.locator("#transfers")).not.toContainText("只给丙.txt");
    await send(host,"发给所有设备.txt","same source to two receivers");
    await Promise.all([first,second].map(p=>accept(p,"发给所有设备.txt","same source to two receivers")));
    await host.locator("#folders").evaluate(input => {
      const dt = new DataTransfer();
      for (const [name,size] of [["first.bin",52_000_000],["second.bin",49_000_001]]) {
        const file = new File([new Uint8Array(size)],name);
        Object.defineProperty(file,"webkitRelativePath",{value:"大项目/"+name});
        dt.items.add(file);
      }
      input.files = dt.files;
      input.dispatchEvent(new Event("change",{bubbles:true}));
    });
    await host.getByRole("button",{name:"发送刚添加的文件…"}).click();
    const d=host.getByRole("dialog",{name:"选择接收设备"});
    const recipients=d.getByRole("radio");
    await recipients.first().focus();
    await recipients.first().press("ArrowRight");
    await expect(recipients.nth(1)).toBeChecked();
    await d.getByRole("radio",{name:"发给全部已直连设备",exact:true}).check();
    await d.getByRole("button",{name:"发送",exact:true}).click();
    const offered = p => p.locator("#transfers li").filter({hasText:"首项：first.bin"});
    for (const p of [first,second]) await expect(offered(p).getByRole("button",{name:"接收文件夹"})).toBeVisible({timeout:15000});
    await offered(first).getByRole("button",{name:"拒绝",exact:true}).click();
    await expect(offered(second).getByRole("button",{name:"接收文件夹"})).toBeVisible();
    const toSecond=host.locator("#transfers li").filter({hasText:"first.bin"}).filter({hasText:"丙手机"});
    await toSecond.getByRole("button",{name:"暂停",exact:true}).click();
    const paused=second.locator("#transfers li").filter({hasText:"first.bin"});
    await expect(paused).toContainText("已暂停");
    await paused.getByRole("button",{name:"继续",exact:true}).click();
    await expect(offered(second).getByRole("button",{name:"接收文件夹"})).toBeVisible();
    await offered(second).getByRole("button",{name:"拒绝",exact:true}).click();
    await first.locator("#files").setInputFiles({name:"不发送.txt",mimeType:"text/plain",buffer:Buffer.from("not sent")});
    await first.getByRole("button",{name:"发送刚添加的文件…"}).click();
    const pending=first.getByRole("dialog",{name:"选择接收设备"});
    await pending.getByRole("radio",{name:"甲电脑",exact:true}).check();
    await host.getByRole("button",{name:"离开房间",exact:true}).click();
    for (const p of [first,second]) await expect(p.locator("#connection")).toHaveText("房间 · 1 台已直连");
    await expect(pending.getByRole("radio",{name:"甲电脑",exact:true})).toHaveCount(0);
    await expect(pending.getByRole("button",{name:"发送",exact:true})).toBeDisabled();
    await expect(pending.getByRole("status")).toHaveText("所选设备已断开，请重新选择。");
    await pending.getByRole("button",{name:"取消",exact:true}).click();
    await send(second,"房主离开后.txt","C to B still direct","乙手机");
    await accept(first,"房主离开后.txt","C to B still direct");
  } finally { await Promise.all([a,b,c].map(({context})=>context.close())); }
});
