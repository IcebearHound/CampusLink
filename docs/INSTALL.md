# Windows 安装与发布

## 安装版还是便携版？

**平时使用选 `-Setup.exe`。** 向导沿用 CodexQuota 的三步 WPF 界面，跟随 Windows 的浅色或深色外观，右上角可切换中英文。默认安装到 `D:\Program Files\CampusLink`。选择其他上级目录时，会自动追加 `CampusLink` 并预览最终位置。没有 D 盘时，默认用 `%LocalAppData%\Programs\CampusLink`。

安装时总会添加开始菜单入口，默认还创建桌面快捷方式，可取消勾选。所选位置可写时，不请求管理员权限，只为当前 Windows 用户安装；写入被 Windows 拒绝时，向导才会请求 UAC 授权，为这台电脑安装。取消授权可返回改选可写位置。向导使用 Windows 内置的 .NET Framework，无需另装运行时，不修改防火墙。

**需要免安装时选 `-win-x64.zip`。** 把 ZIP 完整解压到独立、可写的目录后运行 `CampusLink.exe`。同一个 Windows 用户使用两种版本时，设置、证书、配对记录和接收目录不迁移，仍在原位置。启动前请先从托盘退出另一份正在运行的 CampusLink。

两种版本都可在 **设置 → 软件更新** 原地升级和回撤。程序目录和更新工作区可写时直接更新；安装在受保护的位置时，仅文件更新助手请求 Windows UAC，CampusLink 会以原用户身份重新打开。取消授权不会关闭程序或替换文件，更新仍只保留一个可回撤版本。

旧版受保护安装缺少独立的更新助手，需要用新版 Setup 安装一次：先从 Windows「已安装的应用」卸载旧版，再运行新版 Setup。卸载会移除程序和安装器创建的快捷方式，保留设置、配对记录和接收文件。便携版请放在当前用户可写的位置；需要装进受保护目录时改用 Setup。

## 从「此电脑」打开共享工作区

CampusLink 默认将工作区映射为当前 Windows 会话的普通盘符（优先 `W:`，被占用时选择其他空闲盘符），不分区、不格式化。以普通权限启动 App 后，从主窗口 **打开共享盘**，也可在文件资源管理器或应用的系统文件对话框里直接读写。盘符显示名称可能沿用所在物理磁盘的卷标，以工作台显示的盘符为准。

关闭窗口保留托盘时，盘符仍可用。完全退出 CampusLink 或在设置取消盘符显示只会移除映射，文件仍在 `%LocalAppData%\CampusLink\shared-workspace`。勾选 **登录 Windows 时启动** 可在下次登录后自动恢复盘符。通常以和资源管理器相同的权限运行 App；只以管理员权限运行时，普通权限的应用可能看不到它的盘符。

## 每个发行版都附带 Setup 和 ZIP

Windows + .NET 10 SDK + [Inno Setup](https://jrsoftware.org/isdl.php) 6.7.3 或更新：

~~~powershell
./scripts/get-libdatachannel.ps1
./scripts/package.ps1
~~~

跨平台传输使用 [libdatachannel v0.25.0 的官方 Windows x64 构建](https://github.com/paullouisageneau/libdatachannel/releases/tag/v0.25.0)；对应源代码及依赖版本见[上游源码](https://github.com/paullouisageneau/libdatachannel/tree/v0.25.0)，授权文本随安装包提供。运行时随程序打包，不需要 WebView2。

这会从同一份发布内容生成 `artifacts/CampusLink-<版本>-win-x64-Setup.exe` 和便携 ZIP。Setup 将 [CodexQuota 的 MIT 授权界面](licenses/CodexQuota-MIT.txt)编译为独立的 WPF 前端，由 Inno Setup 后端写入程序文件；前端不进入应用目录或更新包。若未找到本机编译器，可把环境变量 `ISCC` 设为 `ISCC.exe` 的完整路径。GitHub 发布运行器使用校验过的 Inno Setup 7.1.1。

发布时更新 `Directory.Build.props` 中的版本与 `docs/RELEASE_NOTES.md`，将改动合入 `main` 后，创建并推送同版本的 `vX.Y.Z` 标签。**Windows + GitHub Pages release** 工作流从同一标签构建并测试网页，验证当前用户和所有用户两种安装模式的快捷方式、首次启动和卸载，随后把两个 Windows 包一起发布，再切换 Pages 并检查两个实际下载地址。若 Pages 步骤失败，在 Actions 重跑失败的任务即可；无需覆盖已发布的安装包。无标签的手动运行只验证，不发布。0.x 发行版标记为预览版。

发布流水线会先检查线上 WebRTC 配对服务。涉及接口变更时，按[云配对部署与验收](CLOUD_PAIRING.md)安排 Worker 更新；退役接口应等新版应用和网页均已发布，再切换并验证。

若需要给已发布的版本补装安装包，用 `./scripts/package-installer.ps1 -PortableZip <该版本已发布的ZIP>` 重打安装器，不重建或替换原 ZIP。
