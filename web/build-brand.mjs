// Render the editable SVGs at native pixel sizes. Run after installing Playwright Chromium.
import { chromium } from "@playwright/test";
import { readFile, writeFile } from "node:fs/promises";

const sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
const fromHere = path => new URL(path, import.meta.url);
const mark = await readFile(fromHere("public/campuslink.svg"), "utf8");
const desktop = await readFile(fromHere("../ui/RemoteDesktop.svg"), "utf8");
const folderSource = await readFile(fromHere("../ui/WorkspaceFolder.svg"), "utf8");
const defs = mark.match(/<defs>[\s\S]*?<\/defs>/)[0];
const folder = folderSource.replace("<path", defs + "\n  <path").replace("../web/public/campuslink.svg#relay", "#relay");
// System masks supply the corners. Keep both letters inside the 80% safe circle.
const maskable = mark.replace('rx="16"', 'rx="0"')
  .replace(/<use [^>]+\/>/, '<g transform="translate(3.84 3.84) scale(.88)">$&</g>');

const browser = await chromium.launch({ channel: "chromium" });
try {
  const page = await browser.newPage({ colorScheme: "light" });
  const render = (svg, size) => page.evaluate(async ({ svg, size }) => {
    const image = new Image();
    image.src = "data:image/svg+xml," + encodeURIComponent(svg);
    await image.decode();
    const canvas = document.createElement("canvas");
    canvas.width = canvas.height = size;
    const context = canvas.getContext("2d");
    context.drawImage(image, 0, 0, size, size);
    return canvas.toDataURL("image/png").split(",")[1];
  }, { svg, size }).then(data => Buffer.from(data, "base64"));

  async function ico(svg, name) {
    const table = Buffer.alloc(6 + 16 * sizes.length);
    table.writeUInt16LE(1, 2);
    table.writeUInt16LE(sizes.length, 4);
    const frames = [];
    let offset = table.length;
    for (const [i, size] of sizes.entries()) {
      const png = await render(svg, size);
      const entry = 6 + i * 16;
      table[entry] = table[entry + 1] = size % 256;
      table.writeUInt16LE(1, entry + 4);
      table.writeUInt16LE(32, entry + 6);
      table.writeUInt32LE(png.length, entry + 8);
      table.writeUInt32LE(offset, entry + 12);
      offset += png.length;
      frames.push(png);
    }
    await writeFile(fromHere("../src/CampusLink.App/Assets/" + name + ".ico"), Buffer.concat([table, ...frames]));
  }

  for (const size of [192, 512]) {
    await writeFile(fromHere("public/icon-" + size + ".png"), await render(mark, size));
  }
  await writeFile(fromHere("public/icon-180.png"), await render(maskable, 180));
  await writeFile(fromHere("public/icon-maskable-512.png"), await render(maskable, 512));
  await ico(mark, "CampusLink");
  await ico(desktop, "RemoteDesktop");
  await ico(folder, "WorkspaceFolder");
} finally {
  await browser.close();
}
