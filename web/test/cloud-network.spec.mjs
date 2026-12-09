import { test, expect } from "@playwright/test";

test("Online pairing explains Cloudflare access and offers offline pairing on timeout", async ({page}, info) => {
  await page.clock.install();
  let release;
  const pending = new Promise(resolve => { release = resolve; });
  await page.route("**/api/web/create", async route => {
    await pending;
    await route.abort();
  });
  try {
    await page.goto("./");
    const request = page.waitForRequest("**/api/web/create");
    await page.locator("#create").click();
    const message = page.locator("#pair-message");
    await expect(message).toBeVisible();
    await expect(message).toHaveText(/访问 Cloudflare.*中国大陆以外.*开启代理/);
    await expect(message).toContainText("设备直连和文件传输无需代理");
    await expect(page.locator("#cloud-offline")).toBeVisible();
    await page.screenshot({path:info.outputPath("cloud-network.png")});
    await request;
    await page.clock.fastForward(12_010);
    await expect(page.locator("#pair-message")).toHaveText(/Cloudflare.*超时.*开启代理.*离线配对/);
    release();
    await page.locator("#try-offline").click();
    await expect(page.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:12000});
    await expect(message).not.toContainText("Cloudflare");
  } finally { release(); }
});

test("Switch to offline pairing immediately and copy the invitation", async ({page}) => {
  let cloudCalls = 0;
  let release;
  const pending = new Promise(resolve => { release = resolve; });
  await page.route("**/api/web/create", async route => {
    cloudCalls++;
    await pending;
    await route.abort();
  });
  await page.addInitScript(() => Object.defineProperty(navigator,"clipboard", { value: {
    writeText: async value => { window.copiedInvitation = value; }
  }}));
  try {
    await page.goto("./");
    const request = page.waitForRequest("**/api/web/create");
    await page.locator("#create").click();
    await request;
    await page.locator("#cloud-offline").click();
    release();
    const link = page.locator("#manual-output");
    await expect(link).toHaveValue(/#invite=/,{timeout:12000});
    await page.locator("#copy-manual").click();
    await expect.poll(() => page.evaluate(() => window.copiedInvitation)).toBe(await link.inputValue());
    expect(cloudCalls).toBe(1);
    await expect(page.locator("#cloud-offline")).toBeHidden();
    await expect(page.locator("#pair-error")).toBeHidden();
  } finally { release(); }
});

test("Detected outage leaves Create tappable for explanation; retry recovers online pairing", async ({page},info) => {
  let reachable = false, creates = 0;
  await page.route("**/api/health",route=> reachable
    ? route.fulfill({json:{product:"CampusLink",protocol:1}})
    : route.fulfill({status:503,json:{error:"unavailable"}}));
  await page.route("**/api/web/create",route=>{
    creates++;
    return route.continue();
  });
  await page.goto("./");
  const create=page.locator("#create");
  await expect(create).toHaveAttribute("data-unavailable","");
  await expect(create).toBeEnabled();
  await create.focus();
  await page.keyboard.press("Enter");
  const popup=page.getByRole("dialog",{name:"暂时无法创建配对"});
  await expect(popup).toContainText("无法连接 Cloudflare");
  expect(creates).toBe(0);
  await popup.screenshot({path:info.outputPath("unavailable-action.png")});
  await popup.getByRole("button",{name:"重试创建"}).click();
  await expect(popup).toContainText("仍无法连接");
  expect(creates).toBe(0);

  reachable=true;
  await popup.getByRole("button",{name:"重试创建"}).click();
  await expect(page.locator("#ticket-code")).toHaveText(/^[A-Z0-9]{8}$/);
  await expect(create).not.toHaveAttribute("data-unavailable","");
  expect(creates).toBe(1);
});

test("Outage popup can go directly to offline pairing", async ({page})=>{
  await page.route("**/api/health",route=>route.abort());
  await page.goto("./");
  await expect(page.locator("#create")).toHaveAttribute("data-unavailable","");
  await page.locator("#create").click();
  await page.getByRole("button",{name:"使用离线配对",exact:true}).click();
  await expect(page.locator("#manual-output")).toHaveValue(/#invite=/,{timeout:12000});
});
