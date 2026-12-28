import { expect, test } from "@playwright/test";

const file = (name,size) => ({name,mimeType:"text/plain",buffer:Buffer.alloc(size,65)});

test("phone shortcuts keep pairing and import within reach, including a short viewport",async ({browser,baseURL},info)=>{
  const page = await browser.newPage({baseURL,isMobile:true,hasTouch:true,viewport:{width:390,height:664},deviceScaleFactor:1});
  try {
    await page.goto("./");
    const nav = page.getByRole("navigation",{name:"工作台导航"});
    await expect(nav.getByText("配对")).toHaveAttribute("aria-current","true");
    await expect(page.locator("#scan-open")).toBeInViewport();
    const aboveNav = async () => {
      const [button,bar] = await Promise.all([page.locator("#choose-folder").boundingBox(),nav.boundingBox()]);
      return button.y + button.height <= bar.y;
    };
    await page.screenshot({path:info.outputPath("first-screen.png")});
    await expect.poll(aboveNav).toBe(true);
    await page.setViewportSize({width:320,height:568});
    await page.screenshot({path:info.outputPath("compact.png")});
    await expect.poll(aboveNav).toBe(true);
    for (const [label,id] of [["文件","workspace"],["剪贴板","clipboard-tool"],["传输记录","activity-title"],["配对","devices"]]) {
      const link = nav.getByRole("link",{name:label});
      await link.click();
      await expect(link).toHaveAttribute("aria-current","true");
      await expect(page.locator("#" + id)).toBeInViewport();
    }
    await page.locator("#name").fill("  设计组的手机  ");
    await page.locator("#name").blur();
    await page.reload();
    await expect(page.locator("#name")).toHaveValue("设计组的手机");
    await page.locator("#files").setInputFiles([file("长文件名".repeat(30)+".txt",100),file("a.txt",40)]);
    await expect(page.locator("#workspace-count")).toHaveText("2 项");
    for (const width of [320,375,768,820,821,980,1180,1440]) {
      await page.setViewportSize({width,height:810});
      expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBe(width);
      expect(await page.locator("#workspace").evaluate(el=>el.scrollWidth <= el.clientWidth)).toBe(true);
    }
  } finally { await page.close(); }
});

test("search and sort files; select across pages without removing hidden matches",async ({page},info)=>{
  await page.goto("./");
  const files = Array.from({length:63},(_,i)=>file("示例" + (i+1) + ".TXT", i+1));
  await page.locator("#files").setInputFiles([...files,file("保留.csv",150)]);
  const rows = page.locator("#workspace-files li");
  await expect(page.locator("#workspace-count")).toHaveText("64 项");
  await expect(rows).toHaveCount(60);
  await expect(page.locator("#workspace-total")).toContainText("64 个文件");
  await page.locator("#dismiss-import").click();
  await expect(page.locator("#workspace-import")).toBeHidden();
  const search = page.getByRole("searchbox",{name:"搜索当前目录"});
  await search.fill(".txt");
  await expect(rows.first()).toContainText("示例1.TXT");
  await expect(rows.nth(1)).toContainText("示例2.TXT");
  await page.locator("#file-sort").selectOption("largest");
  await expect(rows.first()).toContainText("示例63.TXT");
  await page.locator("#file-select").click();
  await page.locator("#select-all-files").check();
  await expect(page.locator("#selection-count")).toContainText("已选 63 个");
  await page.locator("#workspace-more").click();
  await expect(rows).toHaveCount(63);
  await expect(rows.last().getByRole("checkbox")).toBeChecked();
  await rows.last().locator("strong").click();
  await expect(rows.last().getByRole("checkbox")).not.toBeChecked();
  await expect(page.locator("#select-all-files")).toHaveJSProperty("indeterminate",true);
  await search.fill("查不到");
  await expect(page.locator("#selection-count")).toContainText("已选 0 个");
  await expect(page.locator("#remove-selected")).toBeDisabled();
  await expect(page.locator("#file-empty")).toBeVisible();
  await page.locator("#clear-search").click();
  await expect(search).toBeFocused();
  await search.fill(".txt");
  await page.locator("#select-all-files").check();
  await page.locator("#remove-selected").click();
  await expect(page.locator("#confirm-title")).toContainText("63 个文件");
  const review = page.locator("#confirm-items li");
  await expect(review).toHaveCount(63);
  await expect(review.first()).toContainText("示例63.TXT");
  await expect(review.last()).toContainText("示例1.TXT");
  await expect(page.locator("#confirm-items")).not.toContainText("保留.csv");
  await page.keyboard.press("Escape");
  await expect(page.locator("#remove-selected")).toBeFocused();
  await page.locator("#remove-selected").click();
  await page.locator("#confirm-action").click();
  await expect(page.locator("#notice")).toContainText("已移除 63 个文件");
  await page.reload();
  await expect(rows).toHaveCount(1);
  await expect(rows.first()).toContainText("保留.csv");
  await page.screenshot({path:info.outputPath("retained.png")});
});

test("long removal lists keep the title, consequences and buttons visible on short screens",async ({page},info)=>{
  await page.emulateMedia({reducedMotion:"reduce"});
  await page.goto("./");
  const names = Array.from({length:6},(_,i)=>"项目"+(i+1)+"·课程设计与分析".repeat(12)+".pdf");
  await page.locator("#files").setInputFiles(names.map((name,i)=>file(name,i+1)));
  await page.locator("#file-select").click();
  await page.locator("#select-all-files").check();
  const remove=page.locator("#remove-selected"), dialog=page.locator("#confirm-dialog");
  const review=dialog.getByRole("list",{name:"所选项目"});
  for (const [width,height] of [[320,568],[740,360]]) {
    await page.setViewportSize({width,height});
    await remove.click();
    const cancel=dialog.getByRole("button",{name:"取消"});
    await expect(cancel).toBeFocused();
    await expect(review.locator("bdi")).toHaveText(names);
    await expect(review).toHaveJSProperty("scrollTop",0);
    await expect(dialog.locator("#confirm-message")).toContainText("无法恢复");
    await expect(dialog.locator("#confirm-title")).toBeInViewport({ratio:1});
    await dialog.screenshot({path:info.outputPath("review-"+width+".png")});
    await review.focus();
    await page.keyboard.press("End");
    await expect(review.locator("li").last()).toBeInViewport();
    for (const id of ["confirm-title","confirm-message","confirm-action"])
      await expect(dialog.locator("#"+id)).toBeInViewport({ratio:1});
    await expect(cancel).toBeInViewport({ratio:1});
    await page.keyboard.press("Escape");
    await expect(remove).toBeFocused();
    await expect(page.locator("#selection-count")).toContainText("已选 6 个");
  }
});

test("a stale tab cannot remove a new file under a reused name or part of a batch",async ({page,context})=>{
  await page.goto("./");
  await page.locator("#files").setInputFiles([file("原件.txt",5),file("未修改.txt",4)]);
  await expect(page.locator("#workspace-count")).toHaveText("2 项");
  const other = await context.newPage();
  try {
    await other.goto(page.url());
    await other.getByRole("button",{name:"移除 原件.txt"}).click();
    await other.locator("#confirm-action").click();
    await expect(other.locator("#workspace-count")).toHaveText("1 项");
    await other.locator("#files").setInputFiles(file("原件.txt",7));
    await expect(other.locator("#workspace-count")).toHaveText("2 项");
    await page.locator("#file-select").click();
    await page.locator("#select-all-files").check();
    await page.locator("#remove-selected").click();
    await page.locator("#confirm-action").click();
    await expect(page.locator("#notice")).toContainText("工作区已更改");
    await page.reload();
    await expect(page.locator("#workspace-count")).toHaveText("2 项");
    await expect(page.locator("#workspace-files")).toContainText("7 B");
  } finally { await other.close(); }
});

test("small files persist when neither OPFS nor IndexedDB Blob writes are available",async ({page})=>{
  await page.addInitScript(()=>{
    if (navigator.storage) Object.defineProperty(navigator.storage,"getDirectory",{value:undefined});
    const add = IDBObjectStore.prototype.add;
    IDBObjectStore.prototype.add = function(value,...args) {
      if (value?.blob instanceof Blob) { this.transaction.abort(); return; }
      return add.call(this,value,...args);
    };
  });
  await page.goto("./");
  const payload = [0,255,3,65,226,154,161];
  const input = {name:"样本.bin",mimeType:"application/octet-stream",buffer:Buffer.from(payload)};
  await page.locator("#files").setInputFiles([input,{...input,buffer:Buffer.alloc(0)}]);
  await expect(page.locator("#workspace-count")).toHaveText("2 项");
  const contents = name=>page.locator('#workspace-files a[download="'+name+'"]').evaluate(async link=>
    [...new Uint8Array(await (await fetch(link.href)).arrayBuffer())]);
  expect(await contents("样本.bin")).toEqual(payload);
  await page.reload();
  await expect(page.locator("#workspace-count")).toHaveText("2 项");
  expect(await contents("样本.bin")).toEqual(payload);
  expect(await contents("样本 (2).bin")).toEqual([]);
  await page.locator("#file-select").click();
  await page.locator("#select-all-files").check();
  await page.locator("#remove-selected").click();
  await page.locator("#confirm-action").click();
  await expect(page.locator("#workspace-count")).toHaveText("0 项");
  await page.reload();
  await expect(page.locator("#workspace-state")).toContainText("工作区还没有文件");
});

test("canceling a local import leaves no partial workspace file",async ({page})=>{
  await page.goto("./");
  await page.locator("#files").evaluate(input=>{
    const dt=new DataTransfer();
    dt.items.add(new File([new Uint8Array(16*1024*1024)],"cancel.bin"));
    input.files=dt.files;
    input.dispatchEvent(new Event("change",{bubbles:true}));
    document.getElementById("cancel-import").click();
  });
  await expect(page.locator("#import-title")).toHaveText("已取消添加");
  await expect(page.locator("#workspace-files li")).toHaveCount(0);
  await expect(page.locator("#choose-files")).toBeEnabled();
});

test("large files persist and can be removed without OPFS",async ({page})=>{
  await page.addInitScript(()=>Object.defineProperty(navigator.storage,"getDirectory",{value:undefined}));
  await page.goto("./");
  await page.locator("#files").evaluate(input=>{
    const dt=new DataTransfer();
    dt.items.add(new File([new Uint8Array(64*1024*1024),"end"],"blocks.bin"));
    input.files=dt.files;
    input.dispatchEvent(new Event("change",{bubbles:true}));
  });
  const row=page.locator("#workspace-files li").filter({hasText:"blocks.bin"});
  await expect(row).toBeVisible({timeout:20000});
  await page.reload();
  await expect(row).toBeVisible({timeout:20000});
  expect(await row.getByRole("link").evaluate(async a=>
    (await fetch(a.href,{headers:{Range:"bytes=67108864-"}})).text())).toBe("end");
  await row.getByRole("button",{name:"移除 blocks.bin"}).click();
  await page.locator("#confirm-action").click();
  await expect(row).toHaveCount(0);
  expect(await page.evaluate(()=>new Promise(resolve=>{
    const request=indexedDB.open("campuslink-file-blocks");
    request.onsuccess=()=>{
      const count=request.result.transaction("blocks").objectStore("blocks").count();
      count.onsuccess=()=>resolve(count.result);
    };
  }))).toBe(0);
});

test("a storage permission change keeps other downloads usable and allows retry",async ({page},info)=>{
  await page.goto("./");
  await page.locator("#files").setInputFiles(file("磁盘.txt",7));
  await expect(page.locator("#workspace-count")).toHaveText("1 项");
  const blockDisk = ()=>Object.defineProperty(navigator.storage,"getDirectory",{configurable:true,value:undefined});
  await page.evaluate(blockDisk);
  await page.locator("#files").setInputFiles(file("备用.txt",4));
  await expect(page.locator("#workspace-count")).toHaveText("2 项");
  await page.addInitScript(blockDisk);
  await page.reload();
  await expect(page.locator("#workspace-state")).toContainText("有文件暂时无法读取");
  await expect(page.locator("#workspace-total")).toHaveText("1 个可用文件 · 4 B");
  const disk = page.locator("#workspace-files li").filter({hasText:"磁盘.txt"});
  await expect(disk).toContainText("暂时无法读取");
  await expect(disk.locator("a, button")).toHaveCount(0);
  const read = name=>page.locator('#workspace-files a[download="'+name+'"]').evaluate(async a=>(await fetch(a.href)).text());
  expect(await read("备用.txt")).toBe("AAAA");
  await page.locator("#workspace").screenshot({path:info.outputPath("storage-retry.png")});
  await page.locator("#file-select").click();
  await page.locator("#select-all-files").check();
  await expect(page.locator("#selection-count")).toContainText("已选 1 个");
  await page.evaluate(()=>delete navigator.storage.getDirectory);
  await page.locator("#workspace-retry").click();
  await expect(page.locator("#workspace-state")).toBeHidden();
  await expect(page.locator("#workspace-total")).toHaveText("2 个文件 · 11 B");
  expect(await read("磁盘.txt")).toBe("AAAAAAA");
  await expect(disk.getByRole("checkbox")).not.toBeChecked();
  await expect(page.locator("#select-all-files")).toHaveJSProperty("indeterminate",true);
  await expect(page.locator("#selection-count")).toContainText("已选 1 个");
});

test("a missing local payload does not block the other downloads",async ({page})=>{
  await page.goto("./");
  await page.locator("#files").setInputFiles([file("A.txt",3),file("B.txt",5)]);
  await expect(page.locator("#workspace-count")).toHaveText("2 项");
  await page.evaluate(async ()=>{
    const root = await navigator.storage.getDirectory();
    const folder = await root.getDirectoryHandle("campuslink-shared-files");
    for await (const [name,file] of folder.entries()) if ((await file.getFile()).size===3) await folder.removeEntry(name);
  });
  await page.reload();
  const rows = page.locator("#workspace-files li");
  await expect(rows.first()).toContainText("已丢失");
  await expect(rows.first().getByRole("link")).toHaveCount(0);
  await expect(rows.last().getByRole("link",{name:"保存文件"})).toBeVisible();
  await rows.first().getByRole("button",{name:"移除 A.txt"}).click();
  await page.locator("#confirm-action").click();
  await expect(rows).toHaveCount(1);
  await expect(rows.first()).toContainText("B.txt");
});
