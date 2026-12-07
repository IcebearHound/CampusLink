import { defineConfig } from "@playwright/test";

const live = process.env.CAMPUSLINK_WEB_TEST_ORIGIN;
export default defineConfig({
  testDir:"test", testMatch:"*.spec.mjs", workers:1, timeout:75000,
  use:{ baseURL:live || "http://127.0.0.1:41275/CampusLink/", ...(process.env.BROWSER_CHANNEL ? {channel:process.env.BROWSER_CHANNEL} : {}) },
  webServer:live ? [] : [
    { command:"node test/server.mjs", url:"http://127.0.0.1:41275/CampusLink/" },
    { command:"npm run dev -- --ip 127.0.0.1 --port 43137", cwd:"../cloud/pairing", url:"http://127.0.0.1:43137/api/health", timeout:60000 }
  ]
});
