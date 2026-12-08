# CampusLink 标志与配色

**折纸桥**由两条反向折叠的纸带组成，中间留出的通道代表设备之间的双向直传。网页直接使用[矢量标志](../web/public/campuslink.svg)；PWA、Windows App、小组件、任务栏和安装器使用同一设计。资源管理器的[共享文件夹图标](../ui/WorkspaceFolder.svg)将折纸桥嵌入文件夹轮廓。

- 浅色：冰蓝白背景 `#F4F7FC`，钴蓝操作色 `#2359D6`。
- 深色：深海军蓝背景 `#0B1425`，晴蓝操作色 `#8AB8FF`。

界面操作图标的源文件为 [ui/icons.svg](../ui/icons.svg)。每个图标用一个 `24 × 24` 的轮廓路径，采用圆形端点和圆角连接，颜色随控件状态与外观变化。网页构建将图标内嵌，Windows 主窗口、小组件和安装器直接读取同一源文件。操作图标不替代文字标签；只显示图标的控件保留可访问名称。

修改 SVG 后，用 `npm run build:brand --prefix web` 更新发布资产（依赖项目已有的 Playwright Chromium）。PNG 和 ICO 的每个尺寸都从矢量源单独渲染，Windows 图标包含 16–256 像素帧。
