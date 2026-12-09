# 用 Sunshine + Moonlight 经 IPv6 串流

要远程操作自己的电脑、看视频或玩游戏，用 Sunshine 编码、Moonlight 硬解，画面不经过 CampusLink 配对服务。临时协助、仅观看、文件和剪贴板仍使用 CampusLink 原生流程；锁屏登录使用 Windows RDP。

## 已配对设备：从工作台直接连接

两端都使用支持新版远程桌面的 Windows 版 CampusLink。点 **工作台 → 新版远程桌面…**，选择已直连的设备，或从历史设备发起重连。CampusLink 复用原远程桌面通道发送请求、撤销会话和交换首次配对信息；Moonlight 使用同一条连接选中的 IPv6 或可达的局域网 IPv4，不必填写 IP 或复制链接。画面和键鼠使用 Sunshine 的串流连接。

被控端点 **允许控制** 后，CampusLink 为这个设备启动独立配置的内置 Sunshine。首次 PIN 自动交换，控制端只需在 Moonlight 的配对成功提示点 **确定**；以后连接同一设备直接开始。勾选 **信任此设备的新版远程桌面** 后，只有通过设备身份验证的请求才能跳过确认。旧的仅观看、键鼠和文件授权不会自动转为新版信任。停止、锁屏或原通道断开会终止本次共享；可在 **远程访问…** 取消新版信任。

新版使用 Sunshine 的键鼠控制。只想让对方观看、指定屏幕或用原生工作区时，仍选 **远程桌面…**。若已手动启动 Sunshine，请先结束那个主机，释放默认串流端口，再用新版入口。

## 手动填写主机：连接自备 Sunshine 或另一台未配对电脑

1. **被控端**打开 **工作台 → 远程访问… → IPv6 串流… → 本机作为被控端**，点 **启动内置 Sunshine**，再点 **管理与 PIN**，在本机设置管理密码。保持 Windows 登录、显示器可采集。已有 Sunshine 主机占用端口时，继续用它或先停止它，再启动内置主机。
2. **控制端**打开同一个 **IPv6 串流** 入口，默认使用 **内置 Moonlight V+** 和 **自适应码率**。内置客户端首次解包时已打开 ABR，无需另装客户端或再进设置。
3. 填主机的 IPv6 地址或有 AAAA 记录的域名。DDNS 建议只发布主机当前的稳定地址，别填临时地址。若使用自备主机并改过基准端口，用 `[2001:db8::10]:48100` 的格式填写（地址仅为示例）。点 **首次配对**，在主机本地的 Sunshine 管理页确认 PIN。然后点 **开始串流**。

Setup 和便携 ZIP 都包含两个组件；首次使用时只解包当前需要的组件。设置与配对信息留在当前 Windows 用户的 CampusLink 配置目录，不写入系统注册表中的 Moonlight 设置，不改动已有 Sunshine 配置或注册 Windows 服务。CampusLink 保留在托盘时，已明确启动的内置主机继续运行；彻底退出 CampusLink 会结束该主机。随包版本和源码见[组件清单](licenses/Streaming-Components.md)。

V+ 把会话内的延迟、丢帧和解码反馈发给 Foundation 主机，由主机按反馈实时调节视频码率。分辨率、帧率和码率上限沿用 V+，不自动切换编码。保留 Foundation 的 AI/外部模型功能关闭即可，网络反馈调节不需要它。连接后在 V+ 日志中查看 **Sunshine ABR enabled**。也可用 **选择程序…** 指向自备 V+（需在其设置自行开启 ABR），或选 **稳连** 等预设连接标准 Sunshine / Moonlight。

CampusLink 先检查指定 IPv6 的控制端口，再把 IPv6 地址交给 Moonlight。TCP 连接成功不代表 UDP 串流正常。Moonlight 可能使用该主机以前保存的其他地址；验收时在 Moonlight 日志确认实际会话地址。需要重新配对时，从 Moonlight 移除旧主机，在 Sunshine 撤销旧配对后重试。

## 限制谁能连入

内置 Sunshine 首次启动前已写好下面的网络配置；自备主机可在 [Sunshine 网络设置](https://docs.lizardbyte.dev/projects/sunshine/latest/md_docs_2configuration.html#address_family) 中匹配这些设置：

```ini
address_family = both
upnp = disabled
origin_web_ui_allowed = pc
lan_encryption_mode = 2
wan_encryption_mode = 2
```

优先走仅授权设备可达的局域网或能端到端直连的 VPN。原生公网 IPv6 需要两端都有 IPv6 路由，也需要主机和路由器入站策略允许访问；不需要做 IPv4 NAT 转发。只为可信设备或网段放行 Sunshine 串流端口。默认端口组为 TCP 47984、47989、48010，UDP 47998、47999、48000；以实际 Sunshine 版本与网络配置显示的端口为准。**不要对外开启 TCP 47990 管理页**，不要开放整段端口或关闭防火墙。

能打开应用列表但没有画面时，先在 Sunshine 日志确认找到了活动显示器和硬件编码器，再从控制端实际使用的网络检查 RTSP 和 UDP 视频、音频及控制流。同机或同一 Wi-Fi 测试不能替代跨网测试。不再使用时，在 Sunshine 撤销客户端配对，并移除专门添加的入站规则；撤销 CampusLink 信任不会撤销 Sunshine 授权。

## 验证自动降码率与恢复

打开统计面板（PC：`Ctrl+Alt+Shift+S`），在目标网络上播放持续运动的测试画面，记录实时码率、网络延迟和掉帧。短时限制测试链路的可用带宽再解除：预期同一个会话内先降码率、稳定后回升，键鼠保持可用，码率不超过客户端和主机的上限。画面静止时流量变小并不能证明 ABR 生效。公网路径以 IPv6 跨网测试为准。

如果要固定一档作为对照，用标准 Moonlight，或先在 V+ 关闭 ABR：

| 档位 | 何时用 |
| --- | --- |
| **稳连** · 1080p60 / 15 Mbps | 首次连接、校园 Wi-Fi 或跨网波动 |
| **清晰** · 1440p60 / 30 Mbps | 稳连已跑稳，桌面文字还不够清楚 |
| **高刷** · 1440p120 / 50 Mbps | 两端的显示、硬编硬解都有余量，且 60 FPS 已跑稳 |
| **自定义** | 在 Moonlight 内选 16:10 原生分辨率、精调码率或比较编码器 |

1. **先测再升档。** 观察实际帧率、网络 RTT 与方差、网络及抖动丢帧、主机处理和客户端解码时间。在实际网络上用同一段滚动网页、拖窗和播放视频，各试 3 分钟；选出的档位再跑至少 10 分钟。保留帧率接近目标、丢帧长时间接近 0%、画面和鼠标无反复卡顿的最高档。RTT 不是端到端输入延迟。
2. **按瓶颈调。** 网络掉帧或 RTT 随码率上升：优先双端有线，或用稳定的 5/6 GHz Wi-Fi；先降码率，再考虑降帧率和分辨率。网络稳定但解码慢：查硬解或换编码；主机处理慢：查采集和硬编用的 GPU，并降低负载。
3. **最后比清晰度。** 保持 SDR 做基线。两端都有 AV1 和 HEVC 的硬件路径时，用 **自定义** 固定分辨率、帧率和码率分别 A/B。细字优先用与主机采集相同的分辨率；拖窗节奏不匀时，把两端刷新率调成串流帧率或其整数倍（显示器支持时）。确认两端支持且链路有余量后，再试 4:4:4。

各项指标的含义见 [Moonlight 性能统计说明](https://github.com/moonlight-stream/moonlight-docs/wiki/Frequently-Asked-Questions#what-do-the-numbers-mean-in-the-on-screen-connection-statistics)。
