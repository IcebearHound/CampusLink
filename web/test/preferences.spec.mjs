import { test, expect } from "@playwright/test";

const settings = page=>page.getByRole("dialog",{name:"设置",exact:true});
async function open(page) {
  await page.getByRole("button",{name:"设置",exact:true}).click();
  await expect(settings(page)).toBeVisible();
}
const file = (name,size=24) => ({name,mimeType:"text/plain",buffer:Buffer.alloc(size,65)});
const overflow = page=>page.evaluate(()=>{
  const problems = [];
  if (document.documentElement.scrollWidth > innerWidth) problems.push("page: "+document.documentElement.scrollWidth);
  for (const el of document.querySelectorAll("dialog[open],dialog[open] .prefs-content,.header-inner,.utilities")) {
    const right = el.getBoundingClientRect().right;
    if (el.scrollWidth > el.clientWidth+1 || right > innerWidth+1)
      problems.push({element:el.id || el.className,width:el.clientWidth,content:el.scrollWidth,right});
  }
  return problems;
});

test("settings apply across tabs, persist on reload, and request durable storage only on demand", async ({ page, context },info)=>{
  await context.addInitScript(()=>{
    let durable = false;
    Object.defineProperties(navigator.storage,{
      estimate:{value:async()=>({usage:1048576,quota:4194304})},
      persisted:{value:async()=>durable},
      persist:{value:async()=>durable=true}
    });
  });
  await page.emulateMedia({colorScheme:"light"});
  await page.goto("./");
  await page.locator("#files").setInputFiles([file("讲义.pdf"),file("资料.zip",160)]);
  await expect(page.locator("#workspace-total")).toContainText("2 个文件",{timeout:15000});
  await page.locator("#file-sort").selectOption("largest");
  await open(page);
  const prefs = settings(page);
  await expect(prefs.locator("#keep-clipboard")).toBeHidden();
  await expect(prefs.locator("#privacy-summary")).toHaveText("保留记录 · 预览可见");
  await expect(prefs.locator("#storage-files")).toContainText("2 个文件");
  await expect(prefs.locator("#storage-estimate")).toBeEmpty();
  await prefs.locator("#privacy-title").press("Space");
  await expect(prefs.getByRole("switch",{name:"保留剪贴板记录"})).toBeChecked();
  await expect(prefs.getByRole("switch",{name:"发送前确认接收设备"})).not.toBeChecked();
  await prefs.locator("#storage-title").press("Enter");
  await expect(prefs.locator("#storage-gauge")).toHaveJSProperty("value",0.25);
  expect(await page.evaluate(()=>navigator.storage.persisted())).toBe(false);
  const second = await context.newPage();
  await second.goto("./");
  await expect(second.locator("html")).toHaveAttribute("data-accent","blue");
  await prefs.getByRole("radio",{name:"青松"}).check();
  await prefs.getByRole("radio",{name:"深色"}).check();
  await expect(page.locator("#theme")).toHaveValue("dark");
  await expect(second.locator("html")).toHaveAttribute("data-accent","mint");
  await expect(second.locator("#choose-files")).toHaveCSS("background-color","rgb(103, 223, 194)");
  await prefs.getByRole("switch",{name:"紧凑布局"}).check();
  await prefs.getByRole("switch",{name:"发送前确认接收设备"}).check();
  await prefs.getByRole("switch",{name:"隐藏剪贴板预览"}).check();
  await prefs.getByRole("switch",{name:"保留剪贴板记录"}).uncheck();
  await expect(prefs.locator("#privacy-summary")).toHaveText("已暂停记录 · 预览已隐藏");
  await expect(second.locator("#privacy-summary")).toHaveText("已暂停记录 · 预览已隐藏");
  await expect(second.locator("#clip-privacy")).toHaveText("显示预览");
  await expect(second.locator("#clip-pause")).toHaveText("恢复记录");
  await expect(second.locator("html")).toHaveAttribute("data-compact","");
  await expect(second.locator("#send-title")).toBeHidden();
  await second.close();
  await page.setViewportSize({width:1320,height:940});
  await page.screenshot({path:info.outputPath("preferences-dark.png"),animations:"disabled"});
  await prefs.getByRole("button",{name:"请求保留站点数据"}).click();
  await expect(prefs.locator("#storage-note")).toContainText("已允许持久存储");
  await expect(prefs.locator("#storage-persist")).toBeHidden();
  await page.keyboard.press("Escape");
  await expect(page.locator("#settings-open")).toBeFocused();
  await page.reload();
  await expect(page.locator("html")).toHaveAttribute("data-accent","mint");
  await expect(page.locator("#file-sort")).toHaveValue("largest");
  await expect(page.locator("#workspace-files li").first()).toContainText("资料.zip");
  await expect(page.locator("#confirm-recipient")).toBeChecked();
  await expect(page.locator("#hide-previews")).toBeChecked();
  await expect(page.locator("#keep-clipboard")).not.toBeChecked();
  await page.screenshot({path:info.outputPath("compact-workspace.png")});
  await page.locator("#theme").selectOption("light");
  await page.keyboard.press("Control+,");
  await expect(prefs.locator("#hide-previews")).toBeHidden();
  await expect(prefs.locator("#privacy-summary")).toHaveText("已暂停记录 · 预览已隐藏");
  await expect(prefs.getByRole("radio",{name:"浅色"})).toBeChecked();
  await prefs.getByRole("radio",{name:"紫藤"}).check();
  await page.screenshot({path:info.outputPath("preferences-light.png"),animations:"disabled"});
  await prefs.getByRole("button",{name:"关闭设置"}).click();
});

test("quick search reveals a folded preference without activating it",async ({page},info)=>{
  await page.setViewportSize({width:360,height:580});
  await page.goto("./");
  await expect(page.locator("#clip-clear")).toBeHidden();
  const query=page.locator("#finder-query"), prefs=settings(page);
  await page.keyboard.press("Control+k");
  await expect(page.locator("#finder-results")).not.toContainText("隐藏剪贴板预览");
  await query.fill("剪贴板 隐藏");
  await query.press("Enter");
  const hide=prefs.locator("#hide-previews");
  await expect(hide).toBeFocused();
  await expect(hide).toBeInViewport({ratio:1});
  await expect(hide).not.toBeChecked();
  await expect(prefs.locator("#storage-refresh")).toBeHidden();
  await hide.press("Space");
  await prefs.locator("#privacy-title").click();
  await expect(hide).toBeHidden();
  await expect(prefs.locator("#privacy-summary")).toContainText("预览已隐藏");
  await page.keyboard.press("Escape");
  await page.keyboard.press("Control+k");
  await query.fill("存储");
  await query.press("Enter");
  await expect(prefs.locator("#storage-title")).toBeFocused();
  await expect(prefs.locator("#storage-refresh")).toBeVisible();
  await expect(hide).toBeHidden();
  await page.keyboard.press("Escape");
  await open(page);
  await expect(prefs.locator("#storage-refresh")).toBeHidden();
  await expect(page.locator("#hide-previews")).toBeChecked();
  await prefs.screenshot({path:info.outputPath("settings-phone.png"),animations:"disabled"});
});

test("compact phones, desktop thresholds and storage-disabled sessions stay usable", async ({page},info)=>{
  await page.addInitScript(()=>{
    Object.defineProperty(window,"localStorage",{get(){ throw new DOMException("blocked","SecurityError"); }});
    Object.defineProperties(navigator.storage,{
      estimate:{value:async()=>{throw new Error("blocked");}},
      persist:{value:undefined}
    });
  });
  await page.setViewportSize({width:320,height:568});
  await page.goto("./");
  await expect(page.getByRole("button",{name:"搜索文件和操作"})).toBeInViewport();
  await open(page);
  const prefs = settings(page);
  await expect(prefs.locator("#prefs-save")).toContainText("仅在当前页面");
  await prefs.getByRole("radio",{name:"石墨"}).check();
  await expect(page.locator("html")).toHaveAttribute("data-accent","graphite");
  await page.screenshot({path:info.outputPath("prefs-small.png")});
  await prefs.locator("#storage-title").click();
  await expect(prefs.locator("#storage-estimate")).toContainText("未提供");
  await expect(prefs.locator("#storage-persist")).toBeHidden();
  await prefs.locator("#storage-refresh").click();
  await page.screenshot({path:info.outputPath("prefs-small-storage.png")});
  await expect(prefs.getByRole("button",{name:"关闭设置"})).toBeInViewport();
  for (const width of [320,360,379,390,441,481,521,561,720,821,901,990,991,1061,1121,1201,1380]) {
    await page.setViewportSize({width,height:620});
    expect(await overflow(page),"No clipping at width "+width).toEqual([]);
  }
  await page.keyboard.press("Escape");
  await page.locator("#clip-pause").click();
  await expect(page.locator("#clip-pause")).toHaveText("恢复记录");
  await page.reload();
  await expect(page.locator("html")).toHaveAttribute("data-accent","blue");
  await expect(page.locator("#clip-pause")).toHaveText("暂停记录");
});

test("the toolbar accommodates a wide wordmark and a pending transfer count",async ({page})=>{
  await page.goto("./");
  await page.evaluate(()=>{
    const brand=document.querySelector(".brand");
    brand.style.fontFamily='Verdana,"DejaVu Sans",sans-serif';
    brand.style.letterSpacing="-.015em";
    const badge=document.querySelector("#activity-badge");
    badge.textContent="99+";
    badge.hidden=false;
  });
  for (const width of [320,379,411,441,481,521,561,821,901,1061,1121,1201]) {
    await page.setViewportSize({width,height:700});
    expect(await overflow(page),"Wide toolbar at "+width).toEqual([]);
    await expect(page.locator("#settings-open")).toBeInViewport({ratio:1});
  }
});

test("finder reaches nested files, paste stages locally, keyboard selection stays scoped",async ({page},info)=>{
  await page.goto("./");
  await page.locator("#files").evaluate(input=>{
    const dt = new DataTransfer();
    for (const path of ["设计稿/发布/海报.png","设计稿/讲义.pdf","示例.zip"]) {
      const blob = new File(["示例内容"],path.split("/").at(-1));
      Object.defineProperty(blob,"webkitRelativePath",{value:path});
      dt.items.add(blob);
    }
    input.files = dt.files;
    input.dispatchEvent(new Event("change",{bubbles:true}));
  });
  await expect(page.locator("#workspace-total")).toContainText("3 个文件",{timeout:15000});
  await page.keyboard.press("Control+k");
  await expect(page.locator("#finder-query")).toBeFocused();
  const query = page.getByRole("combobox",{name:"搜索关键词"});
  // Compare layout after the dialog's entrance transform has finished.
  await page.locator("#finder").evaluate(node=>Promise.all(node.getAnimations().map(animation=>animation.finished)));
  const top = (await query.boundingBox()).y;
  await query.fill("无此项目");
  await expect(page.locator("#finder-empty")).toBeVisible();
  expect((await query.boundingBox()).y).toBe(top);
  await expect(query).not.toHaveAttribute("aria-activedescendant",/result-/);
  await query.fill("设计稿");
  await expect(page.locator("#finder-results li")).toHaveCount(2);
  expect((await query.boundingBox()).y).toBe(top);
  await query.press("ArrowDown");
  await expect(query).toHaveAttribute("aria-activedescendant","result-1");
  await query.fill("设计稿/发布/海报");
  await expect(page.getByRole("option",{name:/海报.png/})).toBeVisible();
  await query.press("Escape");
  await page.keyboard.press("Control+Shift+f");
  await expect(page.getByRole("dialog",{name:"跨文件夹搜索"})).toBeVisible();
  await query.fill("设计稿\\发布\\海报.PNG");
  await expect(page.locator("#finder-results li")).toHaveCount(1);
  await query.fill("发布 PNG");
  await query.press("Enter");
  await expect(page.getByRole("link",{name:"保存文件"})).toBeFocused();
  await expect(page.locator("#workspace-path")).toContainText("发布");
  await page.keyboard.press("Alt+ArrowUp");
  await expect(page.locator("#workspace-path [aria-current]")).toHaveText("设计稿");
  await page.keyboard.press("Control+a");
  await expect(page.locator("#selection-count")).toContainText("已选 1 个");
  await page.keyboard.press("Escape");
  await expect(page.locator("#file-batch")).toBeHidden();
  await expect(page.locator("#file-select")).toBeFocused();
  async function paste(id) {
    await page.locator(id).evaluate(node=>{
      const dt = new DataTransfer();
      dt.items.add(new File(["请保留在本机"],"记录.txt",{type:"text/plain"}));
      node.dispatchEvent(new ClipboardEvent("paste",{clipboardData:dt,bubbles:true,cancelable:true}));
    });
  }
  await paste("#name");
  await paste("#file-search");
  await paste("#workspace");
  await expect(page.locator("#workspace-total")).toContainText("4 个文件");
  await expect(page.locator("#import-detail")).toContainText("保留在本机");
  await page.getByRole("button",{name:"跨文件夹搜索"}).click();
  await expect(page.locator("#finder-results li")).toHaveCount(4);
  await page.screenshot({path:info.outputPath("file-finder.png"),animations:"disabled"});
  await page.getByRole("option",{name:/记录.txt/}).click();
  await expect(page.locator("#workspace-files li").filter({hasText:"记录.txt"}).getByRole("link")).toBeFocused();
  await page.locator("#finder-open").click();
  await page.screenshot({path:info.outputPath("quick-finder.png"),animations:"disabled"});
  await query.fill("设置");
  await query.press("Enter");
  await expect(settings(page)).toBeVisible();
});
