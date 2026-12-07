# 先确认 TCP 能到，再配对

## 两台电脑连接

在接收连接的一端打开 **设备**，选择当下有效的本机 IPv6 地址，使用 TCP 48620，或双方约定的其他端口。应用只在你选中的 IPv6 地址开启监听。

直接配对时，监听端点 **复制配对链接**；另一端复制收到的链接，在 **设备 → 加入设备** 点 **粘贴邀请 → 使用邀请连接**。粘贴后会先显示对端地址，不会立即联网。

需要诊断时，可把对端 IPv6 及端口填入 **设备 → 加入设备** 的地址栏，然后点 **连接诊断 → 检查 IPv6 TCP**。TCP 成功后，再使用邀请或已配对设备进行带 TLS 的正式连接。

- 如果 **连接被拒绝**，先检查另一端是否开始监听、端口是否一致。
- 如果 **超时**，检查是否使用了已经变化的 IPv6 地址；再检查受限入站规则。无线与有线可能受不同校园网策略限制。
- 如果 **TLS 身份验证失败**，核对邀请来源；重新生成设备身份后，应撤销旧信任并重新配对。若邀请已过期或已使用，请监听端重新复制，不需要重新启动监听。
- 链路本地地址的作用域必须使用连接发起端本机的接口号。首次创建邀请请选可达的全局 IPv6；`::1` 只用于同机测试。

Windows 只读检查：

~~~powershell
Get-NetIPAddress -AddressFamily IPv6
Get-NetConnectionProfile
Test-NetConnection -ComputerName '<listener-ipv6>' -Port 48620 -InformationLevel Detailed
~~~

如果没有安装 CampusLink，也可以在监听端运行仓库内的探针（把占位符替换为两台电脑各自当前的 IPv6）：

~~~powershell
./scripts/Test-IPv6Listener.ps1 -LocalIPv6 '<listener-ipv6>' -AllowedIPv6 '<connector-ipv6>' -Port 48620
~~~

探针只测试 TCP，不测试 TLS 或用户认证，超时后自行退出。在另一端运行 `Test-NetConnection`。测试结束后停止探针再启动 CampusLink，同一端口不能由两个程序同时监听。

## 确认确实需要规则后，再请管理员配置

应用和探针不会修改系统防火墙。如果管理员确认 Windows 入站规则是问题所在，应仅允许 **监听端所选本机 IPv6、应用所用 TCP 端口、连接发起端当前 IPv6 和实际网络类别**，应用运行时还可限制到 CampusLink 可执行文件。地址变化后更新来源限制，不把网络类别改成专用，不采用任意远端地址规则，也不关闭防火墙。

在校园网络策略明确允许的情况下，管理员可以创建最小范围规则（示例为 Public；请先核实实际配置文件及参数）：

~~~powershell
New-NetFirewallRule -DisplayName 'CampusLink restricted IPv6' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 48620 -LocalAddress '<listener-ipv6>' -RemoteAddress '<connector-ipv6>' -Program '<absolute-path-to-CampusLink.exe>' -Profile Public
~~~

探针是在 PowerShell 进程中运行的，不匹配上面限制为 CampusLink 程序的规则。应用测试应优先使用 **开始监听**。若监听和有效规则都正确、TCP 仍超时，由网络管理员确认是否有 WLAN 客户端隔离、VLAN 或 IPv6 TCP 策略。
