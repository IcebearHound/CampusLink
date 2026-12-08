# Windows 远程访问

在 Windows App 打开 **工作台 → 远程访问…**。这里可以保存常用电脑、发送局域网唤醒、启动 Windows 原生远程桌面，以及撤销 CampusLink 的信任设备。

## 已连接、未锁屏：信任后的接管

两端使用 v1.1.0 或更新版。控制端先与对方配对，再点 **工作台 → 远程桌面…**。被协助方选择显示器、勾选需要的键鼠权限，并明确选择是否信任这台设备。

后续只要两端已有 CampusLink 直连、被协助方已登录且未锁屏，同一设备可在保存的屏幕和权限内直接开始。切换显示器后需要重新确认。被协助方始终可通过共享提示结束，也可以在 **远程访问… → 允许免确认的设备** 中取消信任并立即结束该设备的共享。信任只免去接管确认，不代替 CampusLink 配对或 Windows 登录。

## 睡眠：先唤醒，再登录

在 **常用电脑** 填写目标电脑的唤醒网卡 MAC 地址并保存。两台电脑在同一局域网时点 **唤醒**；状态显示已发信号，不代表电脑已经上线。目标网卡及固件须支持并启用网络唤醒，建议优先用有线网卡。睡眠或休眠能否唤醒取决于设备配置；快速启动关机和完全关机不保证。[Windows 电源状态与网络唤醒](https://learn.microsoft.com/en-us/windows/win32/power/system-power-states)

## 已锁屏：由 Windows 验证并登录

在目标电脑的 **设置 → 系统 → 远程桌面** 启用远程桌面，并给需要使用的 Windows 账户授予访问权限。使用局域网或可信 VPN；不要将远程桌面端口直接暴露到公网。

在控制端的 **常用电脑** 保存目标电脑名或 IP 地址，点 **Windows 登录**。接下来的证书与账户验证由 Windows 远程桌面处理；如果系统允许保存凭据，后续可由 Windows 使用已保存的凭据。CampusLink 不读取或保存 Windows 密码，也不修改 Windows 防火墙或认证策略。

Windows 专业版、企业版、教育版和 Windows Server 可以作为原生远程桌面主机；家庭版仅可作为原生远程桌面客户端。家庭版仍可使用已配对且未锁屏时的 CampusLink 信任接管。原生 RDP 登录与 CampusLink 的原桌面共享是两种不同的会话入口。[Microsoft 远程桌面设置](https://learn.microsoft.com/windows-server/remote/remote-desktop-services/remotepc/remote-desktop-allow-access)
