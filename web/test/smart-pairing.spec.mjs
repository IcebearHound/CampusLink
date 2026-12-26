import {test, expect} from "@playwright/test";

test("offline invites add peers to the same group without a server; selection follows live device count",async ({browser,baseURL},info)=>{
  const contexts = await Promise.all([0,1,2].map(() => browser.newContext()));
  const [host,first,second] = await Promise.all(contexts.map(ctx=>ctx.newPage()));
  try {
    for (const ctx of contexts) await ctx.route("**/api/web/**",route=>route.abort());
    for (const [page,name] of [[host,"离线工作台"],[first,"平板"],[second,"笔记本"]]) {
      await page.goto(baseURL);
      await page.locator("#name").fill(name);
    }
    async function pair(guest, scoped=false) {
      await host.locator(scoped ? "#room-offline" : "#manual-open").click();
      await expect(host.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:16000});
      await guest.locator("#join-open").click();
      await guest.locator("#code").fill(await host.locator("#manual-output").inputValue());
      await guest.locator("#join").click();
      await expect(guest.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:16000});
      await host.locator("#manual-input").fill(await guest.locator("#manual-output").inputValue());
      await host.locator("#manual-apply").click();
      await expect(guest.locator("#connection")).toHaveText(/直连$/,{timeout:22000});
    }
    const add=async (name)=>host.locator("#files").setInputFiles({name,mimeType:"text/plain",buffer:Buffer.from("local only")});
    await pair(first);
    await expect(host.locator("#room-title")).toHaveText("平板");
    await add("只有一台.txt");
    await expect(first.locator("#workspace-files")).toContainText("只有一台.txt");
    await expect(host.locator("#room-send")).toBeHidden();

    await pair(second,true);
    await expect(host.locator("#room-title")).toHaveText("平板");
    await expect(host.locator("#connection")).toHaveText("设备组 · 2 台已直连");
    await add("只给笔记本.txt");
    await host.locator("#room-import-send").click();
    await host.locator("#room-send").getByRole("checkbox",{name:"笔记本"}).check();
    await host.locator("#room-send-confirm").click();
    await expect(second.locator("#workspace-files")).toContainText("只给笔记本.txt");
    await expect(first.locator("#transfers")).not.toContainText("只给笔记本.txt");

    await add("给两台.txt");
    await host.locator("#room-import-send").click();
    await host.locator("#room-send-all").click();
    await expect(host.locator("#room-send").getByRole("checkbox",{checked:true})).toHaveCount(2);
    await host.locator("#room-send-confirm").click();
    await expect(first.locator("#workspace-files")).toContainText("给两台.txt");
    await expect(second.locator("#workspace-files")).toContainText("给两台.txt");

    await host.locator("#file-select").click();
    await host.locator("#workspace-files").getByRole("checkbox",{name:"选择 只给笔记本.txt"}).check();
    await host.locator("#workspace-files").getByRole("checkbox",{name:"选择 给两台.txt"}).check();
    await host.locator("#send-selected").click();
    await expect(host.locator("#room-send-count")).toContainText("2 个文件");
    await host.locator("#room-send").getByRole("checkbox",{name:"笔记本"}).check();
    await host.locator("#room-send-confirm").click();
    await expect(second.locator("#workspace-files")).toContainText("给两台 (2).txt");
    await expect(second.locator("#workspace-files")).toContainText("只给笔记本 (2).txt");
    await expect(first.locator("#transfers")).not.toContainText("只给笔记本");

    await second.locator("#stop").click();
    await second.locator("#disconnect").click();
    await expect(host.locator("#connection")).toHaveText(/直连$/);
    await expect(host.locator("#send-selected")).toBeDisabled();
    await host.locator("#file-select").click();
    await add("重新归于直连.txt");
    await expect(first.locator("#workspace-files")).toContainText("重新归于直连.txt");

    await host.locator("#group-edit").click();
    await host.locator("#group-rename-one").click();
    await host.locator("#group-name").fill("我的离线组");
    await host.locator("#group-name-dialog").getByRole("button",{name:"保存"}).click();
    await expect(host.locator("#group-options").getByRole("checkbox",{name:"我的离线组"})).toBeChecked();
    await host.locator("#group-new").click();
    await host.locator("#group-new").click();
    await host.locator("#group-options").getByRole("checkbox",{name:"新设备组"}).first().check();
    await host.setViewportSize({width:390,height:844});
    await host.locator("#group-editor").screenshot({path:info.outputPath("group-editor-mobile.png")});
    await host.locator("#group-delete").click();
    await expect(host.locator("#confirm-dialog")).toBeVisible();
    await expect(host.locator("#confirm-items li")).toHaveText(["新设备组","新设备组"]);
    await host.keyboard.press("Escape");
    await expect(host.locator("#group-delete")).toBeFocused();
    await expect(host.locator("#group-options input:checked")).toHaveCount(2);
    await host.locator("#group-delete").click();
    await host.getByRole("dialog",{name:"删除所选的 2 个设备组？"}).getByRole("button",{name:"删除",exact:true}).click();
    await expect(host.locator("#group-options").getByRole("checkbox")).toHaveCount(1);
    await host.locator("#group-editor").getByRole("button",{name:"完成"}).click();
    await expect(host.locator("#room-title")).toHaveText("我的离线组");
    await expect(first.locator("#connection")).toHaveText(/直连$/);
  } finally { await Promise.all(contexts.map(ctx=>ctx.close())); }
});
