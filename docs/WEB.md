# 网页端：跨设备配对与直传

在两台设备打开 [CampusLink 网页端](https://icebearhound.github.io/CampusLink/)或 Windows App 的 **配对设备**。一台点 **创建配对**，另一台扫码，或在同一个输入框填 8 位码、粘贴配对链接后点 **加入**；创建方确认设备名称再允许。配对码 5 分钟内有效。云配对服务不可用时，点 **生成离线链接**：把邀请发给对方，对方加入后生成应答，再把应答贴回创建方的工作台。只在可信渠道交换链接。

- **发送**：选择文件或拖入文件，接收端选择接收后才开始。浏览器支持文件夹选取时，可打包为 ZIP，保留文件相对路径（空文件夹不包含在内）。单文件最多 1 GiB；内置文件夹打包约 64 MiB、更大的目录可先压成 ZIP。未开放浏览器磁盘写入时，接收以 64 MiB 内存空间为限。
- **剪贴板**：把文本、图片或文件粘贴进输入框，再点击发送。接收端接受后可以复制文本、在浏览器允许时复制 PNG、或保存文件。文本最多 1 MiB，PNG 剪贴板图片最多 12 MiB。浏览器不支持设备间后台剪贴板监听、托盘或 Windows 原生拖出文件。
- **续传**：断线后保留两边原页面，重新配对，再由原发送方点 **继续 / 重试**。关页或刷新会结束会话。接收文件通过校验后才可保存；清除已结束的记录会移除浏览器临时副本。

## IPv6 和 Win 原生直连

网页开得出来，只代表能访问 GitHub Pages。传输走 WebRTC 协商出的直连路径，可以是 IPv6，也可以是 IPv4。浏览器隐藏地址时只显示「已直连」。连接失败可先换同一 Wi-Fi，留意校园网的终端隔离与移动端锁屏。

Windows App 在原有窗口里完成配对和传输，使用原生 WebRTC，无需网页或 WebView2。旧版 Windows 的链接、配对码和 CL1 口令也能从 **设备** 的同一个输入框加入，由 App 自动使用兼容协议。网页端无法接入只支持旧 TCP 协议的设备，请向对方索取通用邀请。

Windows 接收后可保存文件、复制文本或 PNG 图片；已保存的文件会出现在小组件的 **最近收到**。断线时保留本机的 App 或浏览器及对方工作台，重新配对再续传。关闭应用或刷新网页会结束当前会话。

文件和剪贴板不进服务器。官方配对服务只暂存设备名和 ICE/SDP 协商信息（可能包括网络地址），连接后清除或在 5 分钟到期删除；浏览器会向 STUN 服务查询公网候选地址。未配置 TURN，不会走文件中继。接收临时文件只在本地浏览器源内存储。

## 开发与测试

安装 Node.js 24 后，从仓库根目录运行：

~~~powershell
npm ci --prefix cloud/pairing
npm ci --prefix web
npm run build --prefix web
npm test --prefix web
npx --prefix web playwright install --no-shell chromium
npm run test:browser --prefix web
~~~

浏览器测试会启动本地信令与静态站点，默认使用 Playwright 自带的 Chromium 新无头模式，不再启动独立的 `chrome-headless-shell.exe`。只预览时，构建后运行 `node web/test/server.mjs`，打开 `http://127.0.0.1:41275/CampusLink/`。要本地测试配对码，再在 `cloud/pairing` 运行 `npm run dev -- --port 43137 --ip 127.0.0.1`。正式发布流程见[安装与发布](INSTALL.md)。
