import { build } from "esbuild";
import { cp, readFile, writeFile, mkdir } from "node:fs/promises";
import { createHash } from "node:crypto";
const version = (await readFile(new URL("../Directory.Build.props", import.meta.url), "utf8")).match(/<Version>(\d+\.\d+\.\d+)<\/Version>/)?.[1];
if (!version) throw new Error("Missing release version in Directory.Build.props");
const release = "https://github.com/IcebearHound/CampusLink/releases";
await mkdir("dist", { recursive: true });
await cp("public", "dist", { recursive: true });
const output = await build({ entryPoints: ["app.js"], bundle: true, format: "esm", minify: true, write: false, legalComments: "eof" });
const js = output.outputFiles[0].contents;
const asset = "app-" + createHash("sha256").update(js).digest("hex").slice(0,12) + ".js";
await writeFile("dist/" + asset, js);
const icons = (await readFile(new URL("../ui/icons.svg", import.meta.url), "utf8"))
  .replace(/^<svg[^>]*>/, '<svg xmlns="http://www.w3.org/2000/svg" class="symbols" aria-hidden="true">')
  .replaceAll('id="', 'id="i-');
const index = (await readFile("public/index.html", "utf8")).replaceAll("__VERSION__", "v" + version)
  .replace("<!-- Shared icons -->", icons.trim())
  .replace("./app.js", "./" + asset)
  .replace('id="windows" href="' + release + '"', 'id="windows" href="' + release + '/download/v' + version + '/CampusLink-' + version + '-win-x64-Setup.exe"')
  .replace('id="windows-portable" href="' + release + '"', 'id="windows-portable" href="' + release + '/download/v' + version + '/CampusLink-' + version + '-win-x64.zip"');
await writeFile("dist/index.html", index);
const files = ["index.html", asset, "style.css", "theme.js", "campuslink.svg", "icon-180.png", "icon-192.png",
  "icon-512.png", "icon-maskable-512.png", "manifest.webmanifest"];
const cache = createHash("sha256");
for (const file of files) cache.update(await readFile("dist/" + file));
await writeFile("dist/sw.js", (await readFile("sw.js", "utf8")).replace('"__CACHE__"', JSON.stringify("campuslink-" + cache.digest("hex").slice(0,16)))
  .replace('"__FILES__"', JSON.stringify(files)));
await writeFile("dist/.nojekyll", "");
