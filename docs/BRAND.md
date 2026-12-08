# CampusLink 标志与配色

网页、PWA、Windows App、小组件、任务栏和安装器共用同一个链环标志。发布用的 PNG 在 `web/public/icon-512.png` 和 `web/public/icon-192.png`，多尺寸 Windows 图标在 `src/CampusLink.App/Assets/CampusLink.ico`。

- 浅色：暖白背景 `#F7F3ED`，梅紫操作色 `#6B3F86`。
- 深色：深梅背景 `#1D1728`，杏橙操作色 `#FFBA76`。

界面操作图标的源文件为 [ui/icons.svg](../ui/icons.svg)。每个图标用一个 `24 × 24` 的轮廓路径，采用圆形端点和圆角连接，颜色随控件状态与外观变化。网页构建将图标内嵌，Windows 主窗口、小组件和安装器直接读取同一源文件。操作图标不替代文字标签；只显示图标的控件保留可访问名称。

标志由内置 ImageGen 生成，保留透明圆角，裁去外侧空白后输出各平台尺寸。生成提示词：

> Use case: logo-brand. Create one new CampusLink application icon for browser, Windows taskbar, and app header. An abstract bridge between two devices: two chunky, offset rounded link shapes lock together to make one distinctive diagonal span, with an intentional dark negative-space gap through the middle. Solid warm ivory (#fff6e8) and muted amber (#ffba76) symbol on a single dark aubergine (#33264a) softly rounded square tile. Flat confident silhouette; clean optical balance, crisp generous spacing, no small features; recognizable as a Windows icon at 16px. The tile fills roughly 88% of the square output, centered, with genuinely transparent pixels outside the tile. Contemporary, warm, understated, professionally finished brand icon. No gradients, shadow, borders, mockups, lettering, numerals, wifi arcs, or additional marks. Show a single finished icon centered.
