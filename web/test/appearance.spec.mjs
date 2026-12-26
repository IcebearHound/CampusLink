import { test, expect } from "@playwright/test";

test("Appearance follows the system until overridden and persists across pages", async ({ page, context }, info) => {
  await page.emulateMedia({ colorScheme: "light" });
  await page.goto("./");
  const theme = page.getByRole("combobox", { name: "外观主题" });
  const root = page.locator("html");
  const glyph = page.locator(".theme-icon use");
  const name = page.getByLabel("本机名称");
  await name.fill("保留当前表单");
  await expect(theme).toHaveValue("system");
  await expect(root).toHaveAttribute("data-theme", "light");
  // Force a paint before sampling computed styles. Headless WebKit can report
  // the unstyled body until it has actually painted the first frame.
  await page.screenshot({path:info.outputPath("system-light.png")});
  await expect(page.locator("body")).toHaveCSS("background-color", "rgb(244, 247, 252)");
  await expect(page.locator("#create .tile")).toHaveCSS("background-color", "rgb(35, 89, 214)");
  await page.emulateMedia({ colorScheme: "dark" });
  await expect(root).toHaveAttribute("data-theme", "dark");

  const second = await context.newPage();
  await second.goto("./");
  await theme.selectOption("light");
  await expect(root).toHaveAttribute("data-theme", "light");
  await expect(glyph).toHaveAttribute("href", "#i-sun");
  await expect(name).toHaveValue("保留当前表单");
  await expect(second.getByRole("combobox", { name: "外观主题" })).toHaveValue("light");
  await second.close();

  await page.emulateMedia({ colorScheme: "light" });
  await theme.selectOption("dark");
  await page.reload();
  await expect(theme).toHaveValue("dark");
  await expect(glyph).toHaveAttribute("href", "#i-moon");
  await page.screenshot({path:info.outputPath("restored-dark.png")});
  await expect(page.locator("body")).toHaveCSS("background-color", "rgb(11, 20, 37)");
  await expect(page.locator('meta[name="theme-color"]')).toHaveAttribute("content", "#0b1425");
  await theme.selectOption("system");
  await expect(root).toHaveAttribute("data-theme", "light");
});

test("Vector brand and the installed app icons load from the app shell", async ({ page, context }) => {
  await page.goto("./");
  await expect(page.locator(".brand img")).toHaveAttribute("src", "./campuslink.svg");
  await expect(page.locator(".brand img")).toHaveJSProperty("naturalWidth", 64);
  await page.evaluate(() => navigator.serviceWorker.ready);
  await expect.poll(() => page.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);
  await context.setOffline(true);
  try {
    await page.reload();
    await expect(page.locator(".brand img")).toHaveJSProperty("naturalWidth", 64);
    const assets = await page.evaluate(async () => {
      const manifest = await (await fetch("./manifest.webmanifest")).json();
      const icons = [...manifest.icons, {
        src: document.querySelector('link[rel="apple-touch-icon"]').getAttribute("href"), sizes: "180x180"
      }];
      return Promise.all(icons.map(async ({ src, sizes, purpose = "any" }) => {
        const image = new Image();
        image.src = src;
        await image.decode();
        return { size: image.naturalWidth + "x" + image.naturalHeight, expected: sizes, purpose };
      }));
    });
    expect(assets.map(({ size, expected, purpose }) => [size, expected, purpose])).toEqual([
      ["192x192", "192x192", "any"], ["512x512", "512x512", "any"],
      ["512x512", "512x512", "maskable"], ["180x180", "180x180", "any"]
    ]);
  } finally { await context.setOffline(false); }
});

test("a new worker never stores the previous release's fresh HTTP cache entries", async ({ page, context }) => {
  test.skip(!!process.env.CAMPUSLINK_WEB_TEST_ORIGIN, "Uses the local server's previous release fixture");
  // Start on the same origin before the app has registered a service worker.
  await page.goto("./theme.js");
  const cached = await page.evaluate(async () => {
    const names = ["./index.html", "./style.css"];
    for (const path of names) await (await fetch(path, {headers:{"x-test-shell":"previous"}})).text();
    return Promise.all(names.map(async path => (await (await fetch(path)).text()).includes("Previous shell")));
  });
  expect(cached).toEqual([true,true]);
  await page.evaluate(async () => { await navigator.serviceWorker.register("./sw.js"); });
  await expect.poll(() => page.evaluate(() => Boolean(navigator.serviceWorker.controller))).toBe(true);
  await context.setOffline(true);
  try {
    await page.goto("./");
    await expect(page.locator("#workspace-state")).toContainText("工作区还没有文件");
    await expect(page.locator("body")).toHaveCSS("background-color", "rgb(244, 247, 252)");
    await expect(page.locator("#create[data-unavailable] .tile")).toHaveCSS("background-color", "rgb(237, 243, 255)");
  } finally { await context.setOffline(false); }
});

test("Narrow dark workspace keeps appearance and download accessible", async ({ page }, info) => {
  await page.setViewportSize({ width: 320, height: 850 });
  await page.emulateMedia({ colorScheme: "dark" });
  await page.goto("./");
  await expect(page.getByRole("combobox", { name: "外观主题" })).toBeInViewport();
  await expect(page.getByRole("link", { name: "下载与安装" })).toBeInViewport();
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBe(320);
  const missing = await page.locator("svg.icon use").evaluateAll(nodes => nodes.map(
    node => node.getAttribute("href")).filter(id => !document.querySelector(id)));
  expect(missing).toEqual([]);
  await page.screenshot({ path: info.outputPath("mobile-dark.png"), fullPage: true });
});
