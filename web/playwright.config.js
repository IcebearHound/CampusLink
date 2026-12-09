import { defineConfig } from "@playwright/test";

const live = process.env.CAMPUSLINK_WEB_TEST_ORIGIN;
const webPort = Number(process.env.CAMPUSLINK_TEST_WEB_PORT || 41275);
const pairPort = Number(process.env.CAMPUSLINK_TEST_PAIR_PORT || 43137);
const workspace = "http://127.0.0.1:" + webPort + "/CampusLink/";
export default defineConfig({
  testDir:"test", testMatch:"*.spec.mjs", workers:1, timeout:75000,
  use:{
    baseURL:live || workspace, channel:process.env.BROWSER_CHANNEL || "chromium",
    // The local peers run on one test host. Exercise real ICE/SCTP with
    // numeric host candidates, not the hosted runner's multicast DNS.
    ...(live ? {} : { launchOptions:{ args:["--disable-features=WebRtcHideLocalIpsWithMdns"] } })
  },
  webServer:live ? [] : [
    { command:"node test/server.mjs", url:workspace },
    { command:"npm run dev -- --ip 127.0.0.1 --port " + pairPort, cwd:"../cloud/pairing", url:"http://127.0.0.1:" + pairPort + "/api/health", timeout:60000 }
  ]
});
