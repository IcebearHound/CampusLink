import { test, expect } from "@playwright/test";

test("Appearance follows the system until overridden and persists across pages", async ({ page, context }) => {
  await page.emulateMedia({ colorScheme: "light" });
  await page.goto("./");
  const theme = page.getByRole("combobox", { name: "外观主题" });
  const root = page.locator("html");
  const glyph = page.locator(".theme-icon use");
  const name = page.getByLabel("本机名称");
  await name.fill("保留当前表单");
  await expect(theme).toHaveValue("system");
  await expect(root).toHaveAttribute("data-theme", "light");
  await expect(page.locator("body")).toHaveCSS("background-color", "rgb(247, 243, 237)");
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
  await expect(page.locator("body")).toHaveCSS("background-color", "rgb(29, 23, 40)");
  await expect(page.locator('meta[name="theme-color"]')).toHaveAttribute("content", "#1d1728");
  await theme.selectOption("system");
  await expect(root).toHaveAttribute("data-theme", "light");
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
