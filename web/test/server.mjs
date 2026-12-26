import { createServer, request } from "node:http";
import { createReadStream } from "node:fs";
import { stat } from "node:fs/promises";
import { fileURLToPath } from "node:url";
const dir = new URL("../dist/",import.meta.url);
const webPort = Number(process.env.CAMPUSLINK_TEST_WEB_PORT || 41275);
const pairPort = Number(process.env.CAMPUSLINK_TEST_PAIR_PORT || 43137);
const headers = { ".html":"text/html; charset=utf-8", ".js":"text/javascript; charset=utf-8", ".css":"text/css; charset=utf-8", ".svg":"image/svg+xml", ".png":"image/png", ".webmanifest":"application/manifest+json" };
createServer(async (req,res) => {
  const path = new URL(req.url,"http://127.0.0.1").pathname;
  if (path === "/api/health" || /^\/api\/web\/[a-z]+$/.test(path)) {
    // Browser contexts run on one loopback address in CI. Treat their
    // connections as separate simulated networks so independent scenarios
    // don't exhaust a shared minute of the real Worker's write budget.
    const source = req.socket.remotePort;
    const headers = {"cf-connecting-ip":"2001:db8::"+source.toString(16)};
    if (req.headers["content-type"]) headers["content-type"]=req.headers["content-type"];
    const proxy = request({hostname:"127.0.0.1",port:pairPort,path,method:req.method,headers},result => {
      res.writeHead(result.statusCode,result.headers);
      result.pipe(res);
    });
    proxy.on("error",() => res.writeHead(502).end());
    res.on("close",() => { if (!res.writableEnded) proxy.destroy(); });
    req.pipe(proxy);
    return;
  }
  const name = path === "/CampusLink/" ? "index.html" : /^\/CampusLink\/([\w.-]+)$/.exec(path)?.[1];
  const type = name && headers[name.slice(name.lastIndexOf("."))];
  if (!type || name === "." || name === "..") return res.writeHead(404).end();
  // Seed the normal HTTP cache with a still-fresh response from a prior release.
  if (req.headers["x-test-shell"] === "previous" && (name === "index.html" || name === "style.css")) {
    res.writeHead(200,{"Content-Type":type,"Cache-Control":"public, max-age=600"});
    return res.end(name === "index.html" ? "<title>Previous shell</title>" : "/* Previous shell */");
  }
  const file = fileURLToPath(new URL(name,dir));
  if (!(await stat(file).catch(() => null))?.isFile()) return res.writeHead(404).end();
  res.writeHead(200,{"Content-Type":type});
  createReadStream(file).pipe(res);
}).listen(webPort,"127.0.0.1");
