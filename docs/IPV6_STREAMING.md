# 用 Sunshine + Moonlight 经 IPv6 串流

要远程操作自己的电脑、看视频或玩游戏，用 Sunshine 编码、Moonlight 硬解，画面不经过 CampusLink 配对服务。临时协助、仅观看、文件和剪贴板仍使用 CampusLink 原生流程；锁屏登录使用 Windows RDP。

## 连上第一帧

1. **被控端**安装最新版 [Sunshine](https://github.com/SunshineStream/Sunshine/releases)，保持用户登录、有可采集的显示器，并保留默认的 **Desktop** 应用。在主机上打开 `https://localhost:47990` 初始化管理账号。按下方配置启用 IPv6，再重启 Sunshine。
2. **控制端**安装 [Moonlight PC 6.2 或更新版](https://github.com/moonlight-stream/moonlight-qt/releases)。进入 **工作台 → 远程访问… → IPv6 串流…**，填主机的 IPv6 地址或有 AAAA 记录的域名。DDNS 建议只发布该主机当前的一个稳定地址，别填临时地址。若改过 Sunshine 基准端口，用 `[2001:db8::10]:48100` 的格式填写（地址仅为示例）。
3. 点 **首次配对**，核对目标，在 **主机本地** Sunshine 管理页输入 Moonlight 显示的 PIN。配对成功后点 **开始串流**，先用默认的 **稳连**。手机或平板可直接在 Moonlight 内手动添加同一主机和配对。

CampusLink 先检查指定 IPv6 的控制端口，再把 IPv6 地址交给 Moonlight。TCP 连接成功不代表 UDP 串流正常。Moonlight 可能使用该主机以前保存的其他地址；验收 IPv6 路径时，在 Moonlight 日志中确认实际会话地址。需要重新配对时，从 Moonlight 移除旧主机，在 Sunshine 撤销旧配对后重试。

## 限制谁能连入

在 [Sunshine 网络设置](https://docs.lizardbyte.dev/projects/sunshine/latest/md_docs_2configuration.html#address_family) 启用 IPv4 + IPv6、关闭 UPnP、将管理页限制在本机。使用新版 Moonlight 时，可要求所有串流加密：

```ini
address_family = both
upnp = disabled
origin_web_ui_allowed = pc
lan_encryption_mode = 2
wan_encryption_mode = 2
```

优先走仅授权设备可达的局域网或能端到端直连的 VPN。原生公网 IPv6 需要两端都有 IPv6 路由，也需要主机和路由器入站策略允许访问；不需要做 IPv4 NAT 转发。只为可信设备或网段放行 Sunshine 串流端口。默认端口组为 TCP 47984、47989、48010，UDP 47998、47999、48000；以实际 Sunshine 版本与网络配置显示的端口为准。**不要对外开启 TCP 47990 管理页**，不要开放整段端口或关闭防火墙。

能打开应用列表但没有画面时，先在 Sunshine 日志确认找到了活动显示器和硬件编码器，再从控制端实际使用的网络检查 RTSP 和 UDP 视频、音频及控制流。同机或同一 Wi-Fi 测试不能替代跨网测试。不再使用时，在 Sunshine 撤销客户端配对，并移除专门添加的入站规则；撤销 CampusLink 信任不会撤销 Sunshine 授权。

## 调到链路能稳定支撑的最高档

| 档位 | 何时用 |
| --- | --- |
| **稳连** · 1080p60 / 15 Mbps | 首次连接、校园 Wi-Fi 或跨网波动 |
| **清晰** · 1440p60 / 30 Mbps | 稳连已跑稳，桌面文字还不够清楚 |
| **高刷** · 1440p120 / 50 Mbps | 两端的显示、硬编硬解都有余量，且 60 FPS 已跑稳 |
| **自定义** | 在 Moonlight 内选 16:10 原生分辨率、精调码率或比较编码器 |

1. **先测再升档。** 用统计面板（PC：`Ctrl+Alt+Shift+S`）观察实际帧率、网络 RTT 与方差、网络及抖动丢帧、主机处理和客户端解码时间。在实际网络上用同一段滚动网页、拖窗和播放视频，各试 3 分钟；选出的档位再跑至少 10 分钟。保留帧率接近目标、丢帧长时间接近 0%、画面和鼠标无反复卡顿的最高档。RTT 不是端到端输入延迟。
2. **按瓶颈调。** 网络掉帧或 RTT 随码率上升：优先双端有线，或用稳定的 5/6 GHz Wi-Fi；先降码率，再考虑降帧率和分辨率。网络稳定但解码慢：查硬解或换编码；主机处理慢：查采集和硬编用的 GPU，并降低负载。
3. **最后比清晰度。** 保持 SDR 做基线。两端都有 AV1 和 HEVC 的硬件路径时，用 **自定义** 固定分辨率、帧率和码率分别 A/B。细字优先用与主机采集相同的分辨率；拖窗节奏不匀时，把两端刷新率调成串流帧率或其整数倍（显示器支持时）。确认两端支持且链路有余量后，再试 4:4:4。

各项指标的含义见 [Moonlight 性能统计说明](https://github.com/moonlight-stream/moonlight-docs/wiki/Frequently-Asked-Questions#what-do-the-numbers-mean-in-the-on-screen-connection-statistics)。
