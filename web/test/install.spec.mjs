import { devices, expect, test } from "@playwright/test";

for (const [device, text] of [["iPhone 13","共享 → 添加到主屏幕"],["Pixel 7","右上角 ⋮"]]) {
  test("Download area shows the home screen steps on " + device, async ({ browser, baseURL }, info) => {
    const page = await browser.newPage({baseURL,...devices[device],defaultBrowserType:undefined,deviceScaleFactor:1});
    try {
      await page.goto("./");
      await page.getByRole("link",{name:"下载与安装"}).click();
      await expect(page).toHaveURL(/#desktop-app$/);
      await expect(page.locator(".nav-download")).toHaveAttribute("aria-current","true");
      await expect(page.locator(".shortcuts [aria-current]")).toHaveCount(0);
      const area = page.locator("#desktop-app");
      const guide = area.locator("[data-install-guide]:visible");
      await expect(guide).toHaveCount(1);
      await expect(guide).toContainText(text);
      await expect(guide).toContainText("添加到主屏幕");
      await expect(guide).toBeInViewport();
      await expect(area.locator("#windows")).toHaveAttribute("href","https://github.com/IcebearHound/CampusLink/releases/latest/download/CampusLink-win-x64-Setup.exe");
      await expect(area.locator("#install-web-app")).toBeHidden();
      expect(await page.evaluate(() => window.dispatchEvent(new Event("beforeinstallprompt",{cancelable:true})))).toBe(true);
      await page.screenshot({path:info.outputPath("download.png")});
    } finally { await page.close(); }
  });
}

test("Desktop installs from the download area and falls back to browser instructions on dismissal", async ({page}, info) => {
  await page.addInitScript(() => {
    window.addEventListener("beforeinstallprompt", event => {
      if (event.isTrusted) event.stopImmediatePropagation();
    }, {capture:true});
  });
  await page.goto("./#desktop-app");
  const prompt = page.getByRole("button",{name:"安装网页应用"});
  const guide = page.locator("[data-install-guide=desktop]");
  await expect(guide).toBeVisible();
  await expect(prompt).toBeHidden();
  await page.screenshot({path:info.outputPath("menu-fallback.png")});
  const offer = outcome => page.evaluate(outcome => {
    const event = new Event("beforeinstallprompt",{cancelable:true});
    event.prompt = async () => {
      window.lastInstallOutcome = outcome;
      return { outcome };
    };
    return window.dispatchEvent(event);
  }, outcome);

  expect(await offer("dismissed")).toBe(false);
  await expect(prompt).toBeVisible();
  await page.screenshot({path:info.outputPath("install-button.png")});
  await prompt.click();
  expect(await page.evaluate(() => window.lastInstallOutcome)).toBe("dismissed");
  await expect(guide).toBeVisible();
  await expect(prompt).toBeHidden();

  await offer("accepted");
  await prompt.click();
  await expect(page.locator("#install-status")).toHaveText("网页应用已安装。");
  await expect(prompt).toBeHidden();
  await expect(guide).toBeHidden();
});

test("iPad with desktop Safari identification still gets the home screen steps", async ({browser,baseURL}) => {
  const page = await browser.newPage({
    baseURL, hasTouch:true,
    userAgent:"Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15"
  });
  try {
    await page.addInitScript(() => Object.defineProperty(navigator,"maxTouchPoints",{get:() => 5}));
    await page.goto("./#desktop-app");
    await expect(page.locator("[data-install-guide=ios]")).toBeVisible();
    await expect(page.locator("[data-install-guide=mac]")).toBeHidden();
  } finally { await page.close(); }
});

test("Check for updates without losing a session, then switch when the last tab closes", async ({ page, context }, info) => {
  test.skip(!!process.env.CAMPUSLINK_WEB_TEST_ORIGIN, "Installs a local test worker");
  await page.setViewportSize({ width:320, height:568 });
  await page.goto("./#desktop-app");
  const check = page.getByRole("button",{ name:"检查更新" });
  const status = page.locator("#web-update-status");
  const link = page.getByRole("link",{ name:"下载与安装" });
  await expect(check).toBeEnabled();
  await expect(page.locator("#web-install h3 small")).toHaveText(await page.locator(".version").innerText());
  await expect(status).toBeEmpty();
  await expect(link).not.toHaveAttribute("data-update","");
  await check.click();
  await expect(status).toHaveText("当前已是最新版。");
  await context.setOffline(true);
  try {
    await check.click();
    await expect(status).toContainText("请联网后重试");
  } finally { await context.setOffline(false); }
  await expect(check).toBeEnabled();

  const other = await context.newPage();
  await other.goto("./");
  await expect(other.locator("#check-web-update")).toBeEnabled();
  await other.locator("#join-open").click();
  await other.locator("#code").fill("ABC23456");
  // Same scope, different script URL: the browser installs a replacement
  // worker and keeps the current worker in control until both clients leave.
  await page.evaluate(async () => { await navigator.serviceWorker.register("./sw.js?next"); });
  for (const tab of [page,other]) {
    await expect(tab.locator("#web-update-status")).toContainText("新版已就绪");
    await expect(tab.locator(".nav-download")).toHaveAttribute("data-update","");
    await expect(tab.locator("#check-web-update")).toBeHidden();
  }
  await link.click();
  await expect(status).toBeInViewport();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(320);
  await page.screenshot({path:info.outputPath("update-ready.png")});
  const scope = new URL("./",page.url()).href;
  const next = new URL("sw.js?next",scope).href;
  await page.close();
  await expect(other.locator("#pair-dialog")).toBeVisible();
  await expect(other.locator("#code")).toHaveValue("ABC23456");
  expect(await other.evaluate(() => new URL(navigator.serviceWorker.controller.scriptURL).search)).toBe("");
  await other.close();
  const reopened = await context.newPage();
  // page.close() resolves before Chromium has necessarily detached the final
  // service worker client. A new in-scope navigation here can keep the old
  // worker alive. Observe activation from the same origin, outside its scope.
  const outside = new URL("../observer.html",scope).href;
  await reopened.route(outside,route=>route.fulfill({contentType:"text/html",body:"<!doctype html>"}));
  await reopened.goto(outside);
  await expect.poll(()=>reopened.evaluate(async scope=>{
    const registration = await navigator.serviceWorker.getRegistration(scope);
    const active = registration?.active;
    return active?.state==="activated" ? active.scriptURL : null;
  },scope),{timeout:15000}).toBe(next);
  await reopened.goto("./theme.js");
  await expect.poll(()=>reopened.evaluate(()=>navigator.serviceWorker.controller?.scriptURL)).toBe(next);
});
