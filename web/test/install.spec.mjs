import { devices, expect, test } from "@playwright/test";

for (const [device, text] of [["iPhone 13","共享 → 添加到主屏幕"],["Pixel 7","右上角 ⋮"]]) {
  test("Download area shows the home screen steps on " + device, async ({ browser, baseURL }, info) => {
    const page = await browser.newPage({baseURL,...devices[device],defaultBrowserType:undefined,deviceScaleFactor:1});
    try {
      await page.goto("./");
      await page.getByRole("link",{name:"下载与安装"}).click();
      await expect(page).toHaveURL(/#desktop-app$/);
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
