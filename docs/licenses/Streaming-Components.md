# IPv6 串流组件：授权与对应源码

CampusLink 以独立进程启动以下上游软件。安装版与便携版在 `StreamComponents/` 内分发原样的 Windows x64 便携归档；不把组件代码链接进 CampusLink。CampusLink 另行生成当前用户的初始配置。

| 随包组件 | 发布物 | 版本对应源码与构建配置 |
| --- | --- | --- |
| Foundation Sunshine · GPL-3.0 | [2026.1202.61647 发行页](https://github.com/AlkaidLab/foundation-sunshine/releases/tag/v2026.1202.61647.%E6%9D%82%E9%B1%BC) 中的 `Sunshine.v2026.1202.Portable-x64.zip`。授权与依赖通知在归档内 `Sunshine/LICENSE`、`Sunshine/NOTICE` 和 `Sunshine/licenses/`。 | [提交 d1bf615](https://github.com/AlkaidLab/foundation-sunshine/tree/d1bf61510a20169f012deb1d8035ab9fe952696e)；包括 CMake、构建工作流和依赖的固定子模块。 |
| Moonlight V+ for PC · GPL-3.0 | [v6.5.11 发行页](https://github.com/qiin2333/moonlight-qt/releases/tag/v6.5.11) 中的 `Moonlight-VPlus-Portable-x64-6.5.11.zip`。随包提供[上游 GPL 文本](Moonlight-VPlus-GPL-3.0.txt)。 | [提交 8620b8b](https://github.com/qiin2333/moonlight-qt/tree/8620b8b53bcd115b1cf38b5d822d20aca9b32dd5)；包括 qmake、构建工作流和依赖的固定子模块。 |

取源码时请检出上述对应提交，然后执行 `git submodule update --init --recursive`，以取得 GitHub 自动生成的源码 ZIP 未包含的固定子模块；构建说明、依赖版本和平台工具链见各自仓库。组件和依赖继续适用各自的上游授权。
