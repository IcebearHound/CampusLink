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
  const send=async (page,name,body,target,single=false)=>{
    await page.locator("#files").setInputFiles({name,mimeType:"text/plain",buffer:Buffer.from(body)});
    if (single) {
      await expect(page.locator("#import-detail")).toContainText("发送进度见传输记录");
      await expect(page.locator("#room-send")).toBeHidden();
      return;
    }
    await page.getByRole("button",{name:"发送刚添加的文件…"}).click();
    const d=page.getByRole("dialog",{name:"选择接收设备"});
    const confirm=d.getByRole("button",{name:"发送",exact:true});
    await expect(confirm).toBeDisabled();
    if (target) await d.getByRole("checkbox",{name:target,exact:true}).check();
    else await d.getByRole("button",{name:"全选",exact:true}).click();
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
    await host.locator("#group-create").click();
    await host.locator("#room-add").click();
    await expect(host.locator("#room-code")).toHaveText(/^[A-Z0-9]{8}$/);
    const code=await host.locator("#room-code").textContent();
    await join(first,code);
    await expect(first.locator("#connection")).toHaveText(/直连$/,{timeout:30_000});
    await send(first,"第一台设备.txt","first pair uses direct send",undefined,true);
    await accept(host,"第一台设备.txt","first pair uses direct send");
    await host.getByRole("button",{name:"换新邀请码",exact:true}).click();
    await host.getByRole("dialog").getByRole("button",{name:"换新邀请码",exact:true}).click();
    await expect(host.locator("#room-code")).not.toHaveText(code);
    await expect(first.locator("#connection")).toHaveText(/直连$/);
    await join(second,await host.locator("#room-code").textContent());
    for (const p of [host,first,second]) {
      await expect(p.locator("#connection")).toHaveText("设备组 · 2 台已直连",{timeout:45000});
      await expect(p.locator("#room-title")).toHaveText("乙手机");
    }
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
    await expect(host.locator("#import-detail")).toContainText("2 项 · 保留在本机",{timeout:20_000});
    await host.getByRole("button",{name:"发送刚添加的文件…"}).click();
    const d=host.getByRole("dialog",{name:"选择接收设备"});
    await expect(d.locator("#room-send-count")).toContainText("2 个文件");
    const recipients=d.getByRole("checkbox");
    await recipients.first().focus();
    await recipients.first().press("Space");
    await expect(recipients.first()).toBeChecked();
    await d.getByRole("button",{name:"全选",exact:true}).click();
    await expect(d.getByRole("checkbox",{checked:true})).toHaveCount(2);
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
    await pending.getByRole("checkbox",{name:"甲电脑",exact:true}).check();
    await host.getByRole("button",{name:"离开设备组",exact:true}).click();
    await host.locator("#confirm-dialog").getByRole("button",{name:"删除",exact:true}).click();
    for (const p of [first,second]) await expect(p.locator("#connection")).toHaveText(/直连$/);
    await expect(pending.getByRole("checkbox",{name:"甲电脑",exact:true})).toHaveCount(0);
    await expect(pending.getByRole("button",{name:"发送",exact:true})).toBeDisabled();
    await expect(pending.getByRole("status")).toHaveText("所选设备已断开，请重新选择。");
    await pending.getByRole("button",{name:"取消",exact:true}).click();
    await send(second,"房主离开后.txt","C to B still direct",undefined,true);
    await accept(first,"房主离开后.txt","C to B still direct");
  } finally { await Promise.all([a,b,c].map(({context})=>context.close())); }
});

test("device groups coexist with a direct pair and keep broadcasts in the selected group",async ({browser,baseURL},testInfo)=>{
  const contexts=[];
  async function device(name) {
    const context=await browser.newContext();
    contexts.push(context);
    const page=await context.newPage();
    await page.goto(baseURL);
    await page.locator("#name").fill(name);
    return page;
  }
  const [host,direct,first,second]=await Promise.all(["组主","原直连","甲组成员","乙组成员"].map(device));
  async function join(page,value,label) {
    await page.getByRole("button",{name:label}).click();
    await page.locator("#code").fill(value);
    await page.locator("#join-form button[type=submit]").click();
  }
  async function addFile(name) {
    await host.locator("#files").setInputFiles({name,mimeType:"text/plain",buffer:Buffer.from("组内内容")});
    await expect(host.locator("#workspace-files")).toContainText(name);
  }
  const select=host.getByLabel("当前连接",{exact:true});
  const existing=host.locator("#room-roster");
  const groupConnected=/直连$/;
  try {
    await expect(host.locator("#room-active")).toBeHidden();
    await host.locator("#create").click();
    await expect(host.locator("#room-active")).toBeHidden();
    await expect(host.locator("#ticket-code")).toHaveText(/^[A-Z0-9]{8}$/);
    await join(direct,await host.locator("#ticket-code").textContent(),"加入配对");
    await host.getByRole("button",{name:"允许连接",exact:true}).click();
    await expect(existing).toContainText("原直连",{timeout:30_000});
    await expect(existing).toBeVisible();
    await host.locator("#group-create").click();
    await host.locator("#room-add").click();
    await expect(host.locator("#room-code")).toHaveText(/^[A-Z0-9]{8}$/);
    const firstLink=await host.locator("#room-link").inputValue();
    await join(first,firstLink,"加入配对");
    await host.getByRole("button",{name:"允许加入",exact:true}).click();
    await expect(first.locator("#connection")).toHaveText(groupConnected,{timeout:30_000});

    await host.locator("#group-create").click();
    await host.locator("#room-add").click();
    await expect(host.locator("#room-title")).toHaveText("新设备组");
    await expect(host.locator("#room-link")).not.toHaveValue(firstLink);
    await expect(host.locator("#room-code")).toHaveText(/^[A-Z0-9]{8}$/);
    await join(second,await host.locator("#room-link").inputValue(),"加入配对");
    await host.getByRole("button",{name:"允许加入",exact:true}).click();
    await expect(second.locator("#connection")).toHaveText(groupConnected,{timeout:30_000});
    await expect(first.locator("#connection")).toHaveText(groupConnected);

    await select.selectOption({label:"甲组成员"});
    await expect(host.locator("#room-roster")).toContainText("甲组成员");
    await expect(host.locator("#room-roster")).not.toContainText("乙组成员");
    await host.locator(".connect").screenshot({path:testInfo.outputPath("device-groups.png")});
    const desktop=host.viewportSize();
    await host.setViewportSize({width:390,height:844});
    await expect(select).toBeVisible();
    await host.locator(".connect").screenshot({path:testInfo.outputPath("device-groups-mobile.png")});
    await host.setViewportSize(desktop);
    await addFile("仅发甲组.txt");
    await expect(host.locator("#import-detail")).toContainText("发送进度见传输记录");
    await expect(host.getByRole("dialog",{name:"选择接收设备"})).toBeHidden();
    await first.locator("#transfers li").filter({hasText:"仅发甲组.txt"}).getByRole("button",{name:"接收",exact:true}).click();
    await expect(first.locator("#workspace-files")).toContainText("仅发甲组.txt");
    await expect(second.locator("#transfers")).not.toContainText("仅发甲组.txt");
    await expect(direct.locator("#transfers")).not.toContainText("仅发甲组.txt");

    await select.selectOption({label:"乙组成员"});
    await host.getByRole("button",{name:"离开设备组",exact:true}).click();
    await host.locator("#confirm-dialog").getByRole("button",{name:"删除",exact:true}).click();
    await expect(host.locator("#room-title")).toHaveText("甲组成员");
    await expect(first.locator("#connection")).toHaveText(groupConnected);
    await select.selectOption({label:"原直连"});
    await expect(existing).toContainText("原直连");
    await addFile("原直连仍可发送.txt");
    await expect(direct.locator("#workspace-files")).toContainText("原直连仍可发送.txt");
    await expect(first.locator("#transfers")).not.toContainText("原直连仍可发送.txt");
  } finally { await Promise.all(contexts.map(context=>context.close())); }
});
