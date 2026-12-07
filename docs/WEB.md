# 网页端：跨设备配对与直传

在两台设备打开 [CampusLink 网页端](https://icebearhound.github.io/CampusLink/)。一台点 **创建配对码**，另一台扫码或输入 8 位码；创建方确认设备名称再允许。配对码 5 分钟内有效。无法使用配对码时，点 **手动交换邀请**：把邀请发给对方，对方打开链接生成应答，再把应答贴回原页面。只在可信渠道交换链接。

- **发送**：选择文件或拖入文件，接收端选择接收后才开始。浏览器支持文件夹选取时，可打包为 ZIP，保留文件相对路径（空文件夹不包含在内）。单文件最多 1 GiB；内置文件夹打包约 64 MiB、更大的目录可先压成 ZIP。未开放浏览器磁盘写入时，接收以 64 MiB 内存空间为限。
- **剪贴板**：把文本、图片或文件粘贴进输入框，再点击发送。接收端接受后可以复制文本、在浏览器允许时复制 PNG、或保存文件。文本最多 1 MiB，PNG 剪贴板图片最多 12 MiB。浏览器不支持设备间后台剪贴板监听、托盘或 Windows 原生拖出文件。
- **续传**：断线后保留两边原页面，重新配对，再由原发送方点 **继续 / 重试**。关页或刷新会结束会话。接收文件通过校验后才可保存；清除已结束的记录会移除浏览器临时副本。

## IPv6 和 Win 原生直连

网页开得出来，只代表能访问 GitHub Pages。传输走 WebRTC 协商出的直连路径，可以是 IPv6，也可以是 IPv4。浏览器隐藏地址时只显示「已直连」。连接失败可先换同一 Wi-Fi，留意校园网的终端隔离与移动端锁屏。

Windows 客户端顶部的 **跨平台传输** 会在 App 内打开同一工作台，可创建配对码、复制配对链接或手动交换邀请。收到网页链接时，可在 **设备 → 粘贴邀请** 直接导入，也可在工作台点 **粘贴网页邀请**。手动应答需贴回创建邀请的工作台，确认后才连接。Windows 原生 TCP 48620 直连仍供两台 Windows 客户端使用。

内置工作台使用 [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)。若系统缺少此组件，可改点 **在浏览器中打开**，或安装运行时后重新打开工作台。

文件和剪贴板不进服务器。官方配对服务只暂存设备名和 ICE/SDP 协商信息（可能包括网络地址），连接后清除或在 5 分钟到期删除；浏览器会向 STUN 服务查询公网候选地址。未配置 TURN，不会走文件中继。接收临时文件只在本地浏览器源内存储。

## 开发与测试

安装 Node.js 24 后，从仓库根目录运行：

~~~powershell
npm ci --prefix cloud/pairing
npm ci --prefix web
npm run build --prefix web
npm test --prefix web
npx --prefix web playwright install chromium
npm run test:browser --prefix web
~~~

浏览器测试会启动本地信令与静态站点。只预览时，构建后运行 `node web/test/server.mjs`，打开 `http://127.0.0.1:41275/CampusLink/`。要本地测试配对码，再在 `cloud/pairing` 运行 `npm run dev -- --port 43137 --ip 127.0.0.1`。正式发布流程见[安装与发布](INSTALL.md)。
