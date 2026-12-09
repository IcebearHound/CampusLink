import { expect, test } from "@playwright/test";

test("pairing code has eight visual positions and one editable field",async ({browser,baseURL})=>{
  const context=await browser.newContext({viewport:{width:320,height:680},isMobile:true,hasTouch:true});
  const page=await context.newPage();
  try {
    await page.goto(baseURL);
    await page.getByRole("button",{name:"加入配对"}).click();
    const field=page.getByRole("textbox",{name:"8 位配对码或邀请链接"});
    const cells=page.locator(".code-slot");
    const join=page.getByRole("button",{name:"加入",exact:true});
    await expect(field).toBeFocused();
    await expect(join).toBeDisabled();
    await expect(cells).toHaveCount(8);
    expect(await cells.allTextContents()).toEqual(Array(8).fill(""));
    const positions=await cells.evaluateAll(el=>el.map(e=>e.getBoundingClientRect().top));
    expect(new Set(positions).size).toBe(1);
    const bounds=await cells.last().boundingBox();
    expect(bounds.x+bounds.width).toBeLessThanOrEqual(320);
    await field.pressSequentially("o123-abcd");
    expect((await cells.allTextContents()).join("")).toBe("0123ABCD");
    await field.press("Backspace");
    await expect(cells.last()).toBeEmpty();
    await field.press("ControlOrMeta+a");
    await field.pressSequentially("aabb1122");
    expect((await cells.allTextContents()).join("")).toBe("AABB1122");

    const invite=new URL("#code=0123ABCD",baseURL).href;
    await page.evaluate(value=>Object.defineProperty(navigator,"clipboard",{configurable:true,value:{readText:async()=>value}}),
      "配对链接："+invite);
    await page.getByRole("button",{name:"粘贴",exact:true}).click();
    await expect(field).toHaveValue("配对链接："+invite);
    await expect(join).toBeEnabled();
    await expect(page.locator("#code-slots")).toBeHidden();
    await field.fill("");
    await expect(page.locator("#code-slots")).toBeVisible();
    expect(await cells.allTextContents()).toEqual(Array(8).fill(""));
  } finally { await context.close(); }
});
