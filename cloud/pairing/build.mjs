import { cp, mkdir } from "node:fs/promises";
await mkdir("site", { recursive: true });
await cp("public", "site", { recursive: true });
await mkdir("site/vendor", { recursive: true });
await cp("node_modules/jsqr/dist/jsQR.js", "site/vendor/jsQR.js");
await cp("node_modules/jsqr/LICENSE", "site/vendor/jsQR-LICENSE");
