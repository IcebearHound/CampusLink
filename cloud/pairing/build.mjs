import { cp, rm } from "node:fs/promises";

const site = new URL("site/", import.meta.url);
await rm(site, { recursive: true, force: true });
await cp(new URL("public/", import.meta.url), site, { recursive: true });
