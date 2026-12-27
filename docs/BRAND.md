# CampusLink 标志与配色

**CL 连字**用冰白色的 C 接住向右上方倾斜的薄荷绿 L。网页、Windows App、小组件、托盘和安装器共用[蓝色圆角标志](../web/public/campuslink.svg)。主屏幕图标延展蓝色背景，为系统裁切留出空间。[共享文件夹](../ui/WorkspaceFolder.svg)直接在文件夹上使用 CL 连字。

Windows 任务栏用蓝色 CL 表示工作台，用[紫底显示器与薄荷绿指针](../ui/RemoteDesktop.svg)表示远程桌面。备用远程桌面、从 CampusLink 发起的 Moonlight 串流和远程电脑快捷方式使用这枚显示器图标，任务栏仍按设备分组。远程应用保留各自图标，右下角加上 CampusLink 角标。独立打开的 Moonlight 客户端和配对界面沿用原图标。

- 浅色：冰蓝白背景 `#F4F7FC`，钴蓝操作色 `#2359D6`。
- 深色：深海军蓝背景 `#0B1425`，晴蓝操作色 `#8AB8FF`。

界面操作图标的源文件为 [ui/icons.svg](../ui/icons.svg)。每个图标用一个 `24 × 24` 的轮廓路径，采用圆形端点和圆角连接，颜色随控件状态与外观变化。网页构建将图标内嵌，Windows 主窗口、小组件和安装器直接读取同一源文件。操作图标不替代文字标签；只显示图标的控件保留可访问名称。

修改 SVG 后，用 `npm run build:brand --prefix web` 更新发布资产（依赖项目已有的 Playwright Chromium）。PNG 和 ICO 的每个尺寸都从矢量源单独渲染，Windows 图标包含 16–256 像素帧。
