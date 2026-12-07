# 配对码与手机扫码

**配对码**：在监听端选择对端可达的 IPv6，开始监听后点击 **配对码 / 二维码**。连接端点击 **输入配对码**，输入 8 位码，再由监听端允许。收到「已匹配，无法直连」时，按[网络排查](NETWORK_SETUP.md)检查 TCP 48620，重新扫码不会打开网络端口。

**手机扫码**：在监听端用同一个按钮显示二维码，连接端选择 **显示加入二维码**。手机用相机扫描任一屏幕，打开的网页会提示扫描第二台。手机浏览器相机不可用时，可选本机二维码照片或粘贴第二台的扫码链接。确认两台电脑后，回到监听端允许。手机无须接入同一 Wi-Fi，也不会参与文件传输。

配对会话两分钟过期；短码和二维码不能重复使用。匹配服务只处理临时设备名、指纹和监听地址；最终由两台电脑直接建立 TLS。二维码发往手机浏览器的凭据位于 URL 片段，照片和视频在手机本地处理。不要把短码或扫码链接发到公共聊天。

## 维护部署

官方预览服务：[CampusLink 配对页](https://campuslink-pairing.campuslink-pairing.workers.dev)。用户不需要 Cloudflare 账号。要自托管，部署方可使用 Cloudflare Workers 免费版和 SQLite Durable Objects：

~~~powershell
cd cloud/pairing
npm ci
npx wrangler login
npm run deploy
~~~

将部署返回的 HTTPS 地址（仅服务源地址）填写到应用的 **设置 → 云配对服务**。不要提交 Cloudflare 凭据。部署时若免费额度耗尽或站点打不开，使用离线配对邀请。

在运行本地服务 `npm run dev -- --port 43137 --ip 127.0.0.1` 后可用 `npm test` 验证；也可把 `CAMPUSLINK_TEST_ORIGIN` 设为已部署的服务地址后运行同一测试。测试只使用文档示例 IPv6 和临时会话。
