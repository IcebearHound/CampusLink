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
    await page.locator("#room-input").fill(code);
    await page.getByRole("button",{name:"加入房间",exact:true}).click();
    await expect(page.locator("#room-status")).toContainText("等待房主允许");
    await host.getByRole("button",{name:"允许加入",exact:true}).click();
  };
  const send=async (page,name,body,target)=>{
    await page.locator("#files").setInputFiles({name,mimeType:"text/plain",buffer:Buffer.from(body)});
    await page.getByRole("button",{name:"发送刚添加的文件…"}).click();
    const d=page.getByRole("dialog",{name:"发送文件"});
    if (target) await d.getByLabel("发送给").selectOption({label:target});
    else await d.getByLabel("发送给").selectOption("all");
    await d.getByRole("button",{name:"发送",exact:true}).click();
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
    await host.getByRole("button",{name:"创建房间",exact:true}).click();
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
    await host.getByRole("button",{name:"离开房间",exact:true}).click();
    for (const p of [first,second]) await expect(p.locator("#connection")).toHaveText("房间 · 1 台已直连");
    await send(second,"房主离开后.txt","C to B still direct","乙手机");
    await accept(first,"房主离开后.txt","C to B still direct");
  } finally { await Promise.all([a,b,c].map(({context})=>context.close())); }
});
