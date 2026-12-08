// Run after installing Playwright Chromium. The SVG is the editable source.
import { chromium } from "@playwright/test";
import { readFile, writeFile } from "node:fs/promises";

const sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
const svg = await readFile(new URL("../ui/WorkspaceFolder.svg", import.meta.url), "utf8");
const browser = await chromium.launch({channel:"chromium"});
try {
  const page = await browser.newPage();
  const manifest = Buffer.alloc(6 + 16 * sizes.length);
  manifest.writeUInt16LE(1,2);
  manifest.writeUInt16LE(sizes.length,4);
  const frames = [];
  let offset = manifest.length;
  for (const [i,size] of sizes.entries()) {
    await page.setViewportSize({width:size,height:size});
    await page.setContent("<style>body{margin:0}svg{display:block;width:100vw;height:100vh}</style>" + svg);
    const png = await page.screenshot({omitBackground:true});
    const entry = 6 + i * 16;
    manifest[entry] = manifest[entry + 1] = size % 256;
    manifest.writeUInt16LE(1,entry+4);
    manifest.writeUInt16LE(32,entry+6);
    manifest.writeUInt32LE(png.length,entry+8);
    manifest.writeUInt32LE(offset,entry+12);
    offset += png.length;
    frames.push(png);
  }
  await writeFile(new URL("../src/CampusLink.App/Assets/WorkspaceFolder.ico", import.meta.url),Buffer.concat([manifest,...frames]));
} finally { await browser.close(); }
