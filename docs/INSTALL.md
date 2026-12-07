# Windows 安装与发布

## 安装版还是便携版？

**平时使用选 `-Setup.exe`。** 安装程序只为当前 Windows 用户安装，可从开始菜单启动，也可在 Windows「已安装的应用」卸载。不需要管理员权限或另装 .NET，不修改防火墙。默认程序位置是 `%LocalAppData%\Programs\CampusLink\App`。更改安装位置时，请选一个新的或空的独立文件夹。

**需要免安装时选 `-win-x64.zip`。** 把 ZIP 完整解压到独立、可写的目录后运行 `CampusLink.exe`。同一个 Windows 用户使用两种版本时，设置、证书、配对记录和接收目录不迁移，仍在原位置。启动前请先从托盘退出另一份正在运行的 CampusLink。

两种版本都可在 **设置 → 软件更新** 原地升级和回撤；内置更新仍使用同一发行版的 ZIP。已有安装版请用内置更新；要手动重装，先卸载旧安装版，再运行 Setup。卸载会移除程序与开始菜单入口，保留个人设置、配对记录和接收文件。

## 每个发行版都附带 Setup 和 ZIP

Windows + .NET 10 SDK：

~~~powershell
./scripts/package.ps1
~~~

这会从同一份发布内容生成 `artifacts/CampusLink-<版本>-win-x64-Setup.exe` 和便携 ZIP。打包工具使用 [NSIS 3.13](https://sourceforge.net/projects/nsis/files/NSIS%203/3.13/) 的固定版本，从 Tauri 的镜像获取并验证 SHA-256，不安装系统级构建依赖。

发布时更新 `Directory.Build.props` 中的版本与 `docs/RELEASE_NOTES.md`，将改动合入 `main` 后，创建并推送同版本的 `vX.Y.Z` 标签。**Windows + GitHub Pages release** 工作流从同一标签构建测试网页、验证 Setup 安装、首次启动和卸载，随后把两个 Windows 包一起发布，再切换 Pages 并检查两个实际下载地址。若 Pages 步骤失败，在 Actions 重跑失败的任务即可；无需覆盖已发布的安装包。无标签的手动运行只验证，不发布。0.x 发行版标记为预览版。

如果本次改变云配对接口，先按[云配对部署与验收](CLOUD_PAIRING.md)部署兼容的 Worker。发布流水线会检查线上服务再发包。

若需要给已发布的版本补装安装包，用 `./scripts/package-installer.ps1 -PortableZip <该版本已发布的ZIP>` 重打安装器，不重建或替换原 ZIP。
