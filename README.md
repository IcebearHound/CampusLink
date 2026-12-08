# CampusLink

**在手机和电脑之间，直接传文件和剪贴板。** 一个配对邀请可发给网页端或 Windows App。新版使用加密的 WebRTC 直连；Windows App 收到旧版邀请时自动使用兼容的 IPv6/TLS 连接。

[打开网页端](https://icebearhound.github.io/CampusLink/) · [下载 Windows x64 安装版或便携版](https://github.com/IcebearHound/CampusLink/releases) · [网页版用法](docs/WEB.md) · [安装与发布](docs/INSTALL.md)

## 创建或加入配对

1. Android、iOS、macOS、Linux 和 Windows 可以打开[网页端](https://icebearhound.github.io/CampusLink/)。Windows App 从顶部进入 **配对设备**。
2. 一端点 **创建配对**，把链接或 8 位码发给对方，也可以让对方扫码。另一端把码或链接放进同一个输入框，再点 **加入**。创建方核对设备名称并允许。
3. 连接后在工作台传文件。Windows App 沿用原生界面和小组件，不会打开网页或 WebView2。无法访问 Cloudflare 时，推荐 **离线配对（复制链接）**，交换邀请和应答。

Windows App 也能从同一输入框接收旧版配对码、`campuslink://` 邀请和 CL1 口令。要主动邀请只能接收旧格式的客户端，用 **设备 → 旧版兼容与网络排查**；原来的 TCP 48620 和[网络排查](docs/NETWORK_SETUP.md)仍适用。扫码或输入通用邀请，不用选择传输模式。

## 更新与回撤

从 v0.2.0 起，CampusLink 启动后默认每天检查一次 GitHub Releases。发现新版时显示摘要，可选择 **原地更新**、**跳过一次** 或 **永不提示**；后两者不影响设置中的手动检查。

安装版与完整解压到独立文件夹的便携版都支持原地更新。更新器校验 ZIP，关掉旧进程后替换程序目录，验证新版启动后只保留上一个版本。设置里可 **回撤上一版本**。用户设置、设备与接收文件仍在原位置。从 v0.1.x 升级需手动安装或解压此版一次。[更新与恢复](docs/UPDATES.md)

## 日常操作

- **外观**：网页和 Windows App 的顶部均可选择 **跟随系统**、**浅色** 或 **深色**，各自记住选择。Windows App 的小组件与主窗口使用同一外观。
- **文件传输**：文件夹内的文件保留相对目录结构；空文件夹和重解析点跳过。列表显示已传字节、速度、预计时间和失败原因。每个文件可取消；同名文件可保留两份、跳过或明确覆盖。
- **断线续传**：接收端保留下载片段。发送端保持运行，重连原设备后，在传输活动点 **继续 / 重试**，从接收端已保存的偏移继续。接收目录改变、源文件改变或主动取消时不能使用原断点。
- **小组件**：从 Windows 文件资源管理器或桌面拖动文件时，右下角会自动弹出拖放目标；接收文件完成后也会弹出，不抢当前窗口的焦点。两项默认开启，可在 **设置 → 小组件自动弹出** 单独关闭，托盘模式同样有效。配对后可将文件或文件夹拖到小组件任意位置发送。跨平台收件可以直接从小组件拖出，或在工作台点 **保存文件** 留存。
- **传输缓存**：在 **设置 → 传输缓存** 分别选择文件、剪贴板缓存位置。可设置保留 1、7 或 30 天，定期清理默认关闭。**一键清理缓存** 删除未另存的临时收件、跨平台续传缓存和本机剪贴板记录，保留正在接收的文件、已保存文件、发送源文件和 Windows 剪贴板。旧版 IPv6/TLS 的未完成文件仍由 **设置 → 本地数据** 单独管理。
- **绑定剪贴板**：配对后，两端在 **剪贴板** 中开启绑定。之后新复制的文本和图片会自动双向同步，解除绑定或断开即停止。Windows 托盘运行时仍可同步；网页需留在前台并允许访问剪贴板。记录显示内容、时间和来源，可复制、删除或清空。文本最多 1 MiB，PNG 图片最多 12 MiB、1600 万像素；文件仍走工作台。
- **小组件快捷键**：默认 Ctrl+Alt+W 显示小组件，Ctrl+Alt+T 切换置顶。App 在托盘运行也有效，可在 **设置 → 小组件快捷键** 单独改键或停用。主窗口内原有的 Ctrl+O（选择发送文件）、Ctrl+Shift+W（打开小组件）保留。

## 构建与检查

需要 Windows 和 .NET 10 SDK；应用使用 WPF，跨平台传输使用 [libdatachannel v0.25.0](https://github.com/paullouisageneau/libdatachannel/tree/v0.25.0)。扫码页部署另需 Node.js。

~~~powershell
./scripts/get-libdatachannel.ps1
dotnet build CampusLink.sln -c Release
dotnet run --project tests/CampusLink.Smoke -c Release
dotnet run --project tests/CampusLink.Smoke -c Release -- --large
./scripts/package.ps1
~~~

套件在本机 IPv6 回环运行两个 TLS 端点，检查双向通信、文件安全、取消和从非零偏移续传。加上 `--large` 验证 1 GiB 文件；需要约 2 GiB 可用空间。安装 EXE 和便携 ZIP 同时输出到 `artifacts/`。跨设备的 Windows 系统剪贴板、校园网络准入与目标应用拖放兼容性，须在实际使用环境中确认。

**当前为预览版。** x64 安装版和便携版均未做代码签名。校园网跨设备直连受 IPv6 路由和入站策略约束。
