# Windows 安装与发布

## 安装版还是便携版？

**平时使用选 `-Setup.exe`。** 向导沿用 CodexQuota 的三步 WPF 界面，跟随 Windows 的浅色或深色外观，右上角可切换中英文。默认安装到 `D:\Program Files\CampusLink`。选择其他上级目录时，会自动追加 `CampusLink` 并预览最终位置。没有 D 盘时，默认用 `%LocalAppData%\Programs\CampusLink`；若所选目录不可写，请换一个可写位置。

只为当前 Windows 用户安装，从开始菜单启动，在 Windows「已安装的应用」卸载。不另装 .NET，不修改防火墙。卸载记录和程序文件分开，后续仍可原地更新和回撤。

**需要免安装时选 `-win-x64.zip`。** 把 ZIP 完整解压到独立、可写的目录后运行 `CampusLink.exe`。同一个 Windows 用户使用两种版本时，设置、证书、配对记录和接收目录不迁移，仍在原位置。启动前请先从托盘退出另一份正在运行的 CampusLink。

两种版本都可在 **设置 → 软件更新** 原地升级和回撤；内置更新仍使用同一发行版的 ZIP。已有安装版请用内置更新；要手动重装，先卸载旧安装版，再运行 Setup。卸载会移除程序与开始菜单入口，保留个人设置、配对记录和接收文件。

## 每个发行版都附带 Setup 和 ZIP

Windows + .NET 10 SDK + [Inno Setup](https://jrsoftware.org/isdl.php) 6.7.3 或更新：

~~~powershell
./scripts/get-libdatachannel.ps1
./scripts/package.ps1
~~~

跨平台传输使用 [libdatachannel v0.25.0 的官方 Windows x64 构建](https://github.com/paullouisageneau/libdatachannel/releases/tag/v0.25.0)；对应源代码及依赖版本见[上游源码](https://github.com/paullouisageneau/libdatachannel/tree/v0.25.0)，授权文本随安装包提供。运行时随程序打包，不需要 WebView2。

这会从同一份发布内容生成 `artifacts/CampusLink-<版本>-win-x64-Setup.exe` 和便携 ZIP。Setup 将 [CodexQuota 的 MIT 授权界面](licenses/CodexQuota-MIT.txt)编译为独立的 WPF 前端，由 Inno Setup 后端写入程序文件；前端不进入应用目录或更新包。若未找到本机编译器，可把环境变量 `ISCC` 设为 `ISCC.exe` 的完整路径。GitHub 发布运行器使用校验过的 Inno Setup 7.1.1。

发布时更新 `Directory.Build.props` 中的版本与 `docs/RELEASE_NOTES.md`，将改动合入 `main` 后，创建并推送同版本的 `vX.Y.Z` 标签。**Windows + GitHub Pages release** 工作流从同一标签构建测试网页、验证 Setup 安装、首次启动和卸载，随后把两个 Windows 包一起发布，再切换 Pages 并检查两个实际下载地址。若 Pages 步骤失败，在 Actions 重跑失败的任务即可；无需覆盖已发布的安装包。无标签的手动运行只验证，不发布。0.x 发行版标记为预览版。

如果本次改变云配对接口，先按[云配对部署与验收](CLOUD_PAIRING.md)部署兼容的 Worker。发布流水线会检查线上服务再发包。

若需要给已发布的版本补装安装包，用 `./scripts/package-installer.ps1 -PortableZip <该版本已发布的ZIP>` 重打安装器，不重建或替换原 ZIP。
