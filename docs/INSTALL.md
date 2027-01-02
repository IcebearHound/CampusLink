# Windows 安装与发布

## 安装版还是便携版？

**平时使用选 `-Setup.exe`。** 向导沿用 CodexQuota 的三步 WPF 界面，跟随 Windows 的浅色或深色外观，右上角可切换中英文。默认安装到 `D:\Program Files\CampusLink`。选择其他上级目录时，会自动追加 `CampusLink` 并预览最终位置。没有 D 盘时，默认用 `%LocalAppData%\Programs\CampusLink`。

安装时总会添加开始菜单入口，默认还创建桌面快捷方式，并在登录 Windows 后启动到托盘。两个选项都可在向导中取消；安装后也可在 **设置 → 常规 → 启动与托盘 → 登录 Windows 时启动** 关闭自启。应用内更新和回撤不会改动这个选择。

CampusLink 正在运行时，从快捷方式重新打开会唤回原来的主窗口，配对和传输继续进行。也可以双击托盘图标，或右键选择 **打开主窗口**。托盘菜单会根据小组件的当前状态显示 **显示小组件** 或 **隐藏小组件**。

工作台的任务栏图标是 **蓝色 CL**。如果升级前固定的入口仍显示旧图标，请取消固定，打开工作台后右键任务栏上的蓝色 CL，重新固定到任务栏。

需要你确认的设备请求到达后会立即弹出，显示本机收到的时间。主窗口最小化或收起到托盘时也会弹出；请求弹窗有独立的任务栏入口，未切到前台时会闪烁提醒。错过弹窗时，右键托盘图标并选择 **查看设备请求**，可打开最近一项。自动重连和已获授权的自动接收仍按原设置执行。

所选位置可写时，不请求管理员权限，只为当前 Windows 用户安装；写入被 Windows 拒绝时，向导才会请求 UAC 授权，为这台电脑安装。登录启动只为打开向导的用户设置，即使用了另外的管理员账户授权也不改变。取消授权可返回改选可写位置。向导使用 Windows 内置的 .NET Framework，无需另装运行时，不修改防火墙。

**需要免安装时选 `-win-x64.zip`。** 把 ZIP 完整解压到独立、可写的目录后运行 `CampusLink.exe`。同一个 Windows 用户使用两种版本时，设置、证书、配对记录和接收目录不迁移，仍在原位置。启动前请先从托盘退出另一份正在运行的 CampusLink。

两种版本都可在 **设置 → 软件更新** 原地升级和回撤。程序目录和更新工作区可写时直接更新；安装在受保护的位置时，仅文件更新助手请求 Windows UAC，CampusLink 会以原用户身份重新打开。取消授权不会关闭程序或替换文件，更新仍只保留一个可回撤版本。

已启用的[管理员键鼠随 CampusLink 一起更新](UPDATES.md#管理员键鼠一起更新)，不用重新授权设备。若 Windows 在新版启动时请求更新管理员键鼠，请在本机确认。

也可先从托盘退出 CampusLink，再打开较新版的 Setup，点击 **更新**。安装器沿用原位置、安装范围、桌面快捷方式和登录启动设置，保留配对记录和接收文件，无需先卸载。所有用户安装更新时需要管理员授权；新版 Setup 会补齐旧版缺少的独立更新助手。同版或更旧的 Setup 不会覆盖现有程序。便携版请使用应用内更新，或把新版 ZIP 解压到独立的可写目录。

## 首次打开：配对或直接进入工作台

首次打开 Windows 主窗口就能配对。点 **创建在线邀请**，用手机扫码，或在另一台设备点 **加入配对**，输入 8 位配对码。核对设备名称后再允许连接。没有外网时，两台 Windows 电脑可通过蓝牙或局域网使用 **附近配对**；也可通过 **离线配对** 手动交换邀请与应答。

暂时没有第二台设备？点右上角 **直接进入工作台**，或点击左侧任一步检查网络、练习拖放、设置登录启动和小组件快捷键。**收起到托盘** 会暂时隐藏导览，重新打开主窗口时可继续。登录时的托盘启动不弹出导览，已有配置的用户升级不强制重走。要重看导览，打开 **设置 → 常规 → 帮助 → 重看使用导览**。

## 让常用页面随启动打开

按 Ctrl+, 进入 **设置**，在 **常规 → 启动与托盘 → 启动时打开** 选择工作台、传输活动、设备、剪贴板、最近接收或统计。从托盘恢复时保留原页面。需要更多文件列表空间时，可打开 **紧凑侧栏**；窄窗口自动切换为图标导航，悬停可看名称和快捷键。普通小组件的弹出角落可在 **设置 → 小组件 → 默认弹出位置** 更改。

在设置中按 Ctrl+F 搜索全部分类，例如输入「自启」「回滚」或「缓存」。按方向键选择，Enter 定位并高亮，不会自动更改选项。

## 连接异常时检查网络

可在 **设置 → 网络** 重新检测。公网 IPv6 测试只建立 TCP 连接，不走代理；Cloudflare 检查访问 CampusLink 的在线配对服务。公网连通不代表两台设备一定能直连，仍需实际配对。

- **DHCPv6 首选期或有效期已过**：选择正在使用的网卡，点 **修复 DHCPv6**。授权后先尝试普通续租；若仍无首选公网 IPv6 地址，再释放这张网卡的旧租约并重新申请，最多申请三次。随后自动复查公网直连。修复可能短暂影响连接，请先结束配对或断开设备。
- **只有本地地址、找不到网关、或地址由路由器自动分配（SLAAC）**：先重连 Wi-Fi 或网线，再检测。若仍有问题，在 **Windows 网络设置** 检查网卡的 TCP/IPv6；校园网没有提供公网 IPv6 时请联系管理员或换网。
- **地址已被 Windows 删除**：如果本次运行此前记录过 DHCPv6 地址的有效期，工具还能提示疑似续租失败；没有先前记录时，只报当前缺少地址，不猜测原因。

## 从「此电脑」打开共享工作区

在资源管理器或使用 Windows 标准「打开」「另存为」窗口的应用中，进入 **此电脑 → 文件夹 → CampusLink 共享工作区**，辨认带 CL 字标的蓝色文件夹。入口指向实际的本地文件夹，可以正常读写，不分配盘符。主窗口的 **本机文件 → 打开文件夹** 也能直达。

关闭窗口保留托盘时，入口仍可用。完全退出 CampusLink 或在 **设置 → 文件与数据 → 文件位置 → 在「此电脑」中显示共享文件夹** 关闭显示，只移除入口；文件仍在 `%LocalAppData%\CampusLink\shared-workspace`。新版首次启动会收回旧版仍映射到该工作区的盘符，其他盘符不变。

## 每个发行版都附带 Setup 和 ZIP

Windows + .NET 10 SDK + [Inno Setup](https://jrsoftware.org/isdl.php) 6.7.3 或更新：

~~~powershell
./scripts/get-libdatachannel.ps1
./scripts/package.ps1
~~~

跨平台传输使用 [libdatachannel v0.25.0 的官方 Windows x64 构建](https://github.com/paullouisageneau/libdatachannel/releases/tag/v0.25.0)；对应源代码及依赖版本见[上游源码](https://github.com/paullouisageneau/libdatachannel/tree/v0.25.0)，授权文本随安装包提供。运行时随程序打包，不需要 WebView2。Windows 远程桌面使用系统 DXGI 屏幕捕获，随包附带的 Vortice 和 SharpGen 组件见 [MIT 授权](licenses/DesktopCapture-MIT.txt)。

两种 Windows 包都内置 [IPv6 自适应串流组件](licenses/Streaming-Components.md)。构建脚本按固定版本和发行摘要校验归档。首次打开支持串流的连接面板或用桌面快捷方式重连时，会提前解包本机客户端。安装时不启动主机或添加防火墙规则。

这会从同一份发布内容生成 `artifacts/CampusLink-<版本>-win-x64-Setup.exe` 和便携 ZIP。Setup 将 [CodexQuota 的 MIT 授权界面](licenses/CodexQuota-MIT.txt)编译为独立的 WPF 前端，由 Inno Setup 后端写入程序文件；前端不进入应用目录或更新包。若未找到本机编译器，可把环境变量 `ISCC` 设为 `ISCC.exe` 的完整路径。GitHub 发布运行器使用校验过的 Inno Setup 7.1.1。

发布时更新 `Directory.Build.props` 中的版本，在 `docs/RELEASE_NOTES.md` 顶部按 `# CampusLink X.Y.Z · 标题` 和 `- 更新内容` 添加本版说明。GitHub Release 与应用内的 **本版更新** 只显示本版条目，旧版记录保留在文档中。将改动合入 `main` 后，创建并推送同版本的 `vX.Y.Z` 标签。**Windows + GitHub Pages release** 工作流从同一标签构建并测试网页，验证当前用户和所有用户两种安装模式的原地更新、快捷方式、启动和卸载。Setup 和 ZIP 以带版本号的文件名和固定下载名附在同一份 Release 草稿中，确认附件完整后才发布。最新正式版发布后再部署 Pages，并验证两个固定下载地址确实指向该版。旧标签重跑或 0.x 预览版不会替换最新正式版；无标签的手动运行只验证，不发布。若 Pages 步骤失败，在 Actions 重跑失败的任务即可，无需替换已发布的安装包。

在已解锁的独立测试桌面执行以下命令。第一项使用两个临时配置，不需要配对服务，验证只有一个方向的旧地址可用时的自动恢复、双方同时点重连，以及确认前后的设备列表。后两项需要在另一个终端保持本地配对 Worker 运行，分别验证旧地址都失效和延迟上线、首次授权和远程桌面免确认及撤销。最后一项会短暂地在本机的两个测试窗口之间共享主屏幕。

~~~powershell
dotnet run --project tests/CampusLink.DesktopProbe -c Release -- --saved-link
dotnet run --project tests/CampusLink.DesktopProbe -c Release -- --group-relay http://127.0.0.1:43137
dotnet run --project tests/CampusLink.DesktopProbe -c Release -- --trusted-reconnect http://127.0.0.1:43137
~~~

发布流水线会先检查线上 WebRTC 配对服务。涉及接口变更时，按[云配对部署与验收](CLOUD_PAIRING.md)安排 Worker 更新；退役接口应等新版应用和网页均已发布，再切换并验证。

验证[内置串流组件](licenses/Streaming-Components.md)时，请在已解锁、有显示输出且未运行 Sunshine 的独立 Windows 测试桌面执行 `./scripts/get-stream-components.ps1`，然后执行 `dotnet run --project tests/CampusLink.DesktopProbe -c Release -- --video-pause-loopback`。测试使用临时配置，仅在本机回环地址配对并串流该测试桌面，核对暂停 12 秒期间的帧计数和恢复后的会话编号。

若需要给已发布的版本补装安装包，用 `./scripts/package-installer.ps1 -PortableZip <该版本已发布的ZIP>` 重打安装器，不重建或替换原 ZIP。
