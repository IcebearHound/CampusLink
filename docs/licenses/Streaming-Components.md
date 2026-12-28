# IPv6 串流组件：授权与对应源码

CampusLink 以独立进程启动以下软件，不把组件代码链接进 CampusLink。Windows x64 归档后缀 `-cl1` 表示 CampusLink 修改版（2026-12-28，GPL-3.0）。相对于下列原始归档，替换了主程序并附上补丁和授权说明。配置由 CampusLink 在用户目录生成。

| 随包组件 | 发布物 | 版本对应源码与构建配置 |
| --- | --- | --- |
| Foundation Sunshine · GPL-3.0 | [2026.1202.61647 发行页](https://github.com/AlkaidLab/foundation-sunshine/releases/tag/v2026.1202.61647.%E6%9D%82%E9%B1%BC) 中的 `Sunshine.v2026.1202.Portable-x64.zip`。授权与依赖通知在归档内 `Sunshine/LICENSE`、`Sunshine/NOTICE` 和 `Sunshine/licenses/`。 | [提交 d1bf615](https://github.com/AlkaidLab/foundation-sunshine/tree/d1bf61510a20169f012deb1d8035ab9fe952696e)；包括 CMake、构建工作流和依赖的固定子模块。 |
| Moonlight V+ for PC · GPL-3.0 | [v6.5.11 发行页](https://github.com/qiin2333/moonlight-qt/releases/tag/v6.5.11) 中的 `Moonlight-VPlus-Portable-x64-6.5.11.zip`。随包提供[上游 GPL 文本](Moonlight-VPlus-GPL-3.0.txt)。 | [提交 8620b8b](https://github.com/qiin2333/moonlight-qt/tree/8620b8b53bcd115b1cf38b5d822d20aca9b32dd5)；包括 qmake、构建工作流和依赖的固定子模块。 |

## 对应修改和构建方法

取源码时请检出上述对应提交，再执行 `git submodule update --init --recursive` 取得固定子模块。除上游源码外，请同时获取 [CampusLink 的补丁和打包脚本](https://github.com/IcebearHound/CampusLink/tree/stream-video-v1/streaming) 与 [Windows 构建工作流](https://github.com/IcebearHound/CampusLink/blob/stream-video-v1/.github/workflows/stream-components.yml)。组件和依赖继续适用各自的上游授权。

- Sunshine：在仓库根目录用 `git apply` 应用 `sunshine.patch`。托管会话暂停时跳过视频编码，恢复时请求关键帧。
- Moonlight：在 `moonlight-common-c/moonlight-common-c` 子模块（`b5346bca140ae1dac5bb68fa6f438f77ec129b98`）中应用 `moonlight.patch`。仅在托管会话收到首个关键帧且明确暂停时，暂缓无视频超时检查。

工作流分别以 UCRT64/Clang 和 Qt/MSVC 编译。将两个任务产出的 `sunshine.exe` 和 `Moonlight.exe` 放入 CampusLink 的 `artifacts/native/`，用 PowerShell 7 运行 `./streaming/package.ps1`。脚本校验上游包并在 `artifacts/stream-components/` 生成两个修改版归档。
