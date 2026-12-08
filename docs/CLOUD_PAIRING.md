# 云配对服务与部署

扫码、配对码和在线邀请链接都进入同一场 WebRTC 配对。服务为邀请保留最多 5 分钟；发起方允许连接后，双方交换建立直连所需的信息。文件和剪贴板不经过服务。在线配对不可用时，在工作台选择 **离线配对**，交换邀请和应答。

多设备房间使用独立的信令接口。它最多保留 10 分钟的加入入口、4 小时的成员和建连状态，只在获准成员之间交换对应设备对的 SDP。它不接收文件或剪贴板内容；已有的直连不依赖信令服务持续在线。

历史设备重连使用单独的 WebSocket 信箱。持有设备凭据的一端上线后，才可接收已配对设备发来的短时信令。信箱不保存离线消息；服务转发端到端加密的信令，不知道对应电脑名、网卡、登录端口或协商地址。两端仍通过 WebRTC 直连。

## 更新官方 Worker

维护者可在已有 Cloudflare 账号中部署 `campuslink-pairing`，沿用现有 Workers 和 SQLite Durable Object：

~~~powershell
cd cloud/pairing
npm ci
npm run dev -- --port 43137 --ip 127.0.0.1
~~~

保持本地 Worker 运行，在另一个终端从同目录运行 `npm test`。通过后，用具有 Worker 发布权限的现有登录运行 `npm run deploy`。不需要重建 Durable Object。

部署后设置 `$env:CAMPUSLINK_TEST_ORIGIN = 'https://campuslink-pairing.campuslink-pairing.workers.dev'`，再次运行 `npm test`：应能创建房间、等待批准并交换应答，历史双扫码页面和接口则应返回 404。v1.2.1 起还须检查历史设备信令协议、WebSocket 信箱和加密应答路由，再发布 Windows 安装包。

发布 0.8.1 或更新的客户端前先更新 Worker。新版可在批准时才提交邀请，并等服务立即回传状态变化；支持增量 ICE 的两端可以继续交换迟到的网络地址。旧客户端仍可在创建时提交邀请并按原方式查询状态，无需一起升级。
