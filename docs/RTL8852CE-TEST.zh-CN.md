# RTL8852CE 按需 AirDrop 测试单

第一轮用同一台 Apple 设备、同一份 ZIP、相近的距离，对比基线包和诊断包。先确认无线网卡能归还，再根据计数定位发现停在哪一步。请把两个安装包放在不同目录，文件名和界面版本都可能相同。

## 安装前

1. 在 Windows 本地控制台把 NekoDrop 切到 Off，确认原厂无线接口已连接且能上网。将联想提供的 WLAN 驱动、官方 2.6.11 安装包，以及当前安装目录中的 `restore.cmd` 和 `restore.ps1` 保存到本机。两个恢复脚本放在同一个目录。
2. 下载交付消息中对应运行的 **installer** 制品并解压。在 PowerShell 中对实际 EXE 运行 `Get-FileHash -Algorithm SHA256 -LiteralPath '.\nekodrop-2.6.11-setup.exe'`，与交付的 **EXE** 哈希逐位核对。记录构建提交、运行号和 Windows 构建号。
3. 保持当前 HVCI、Secure Boot 和驱动签名策略。如果 Windows 阻止安装，请记录提示并结束这轮。在设备管理器记录网卡驱动版本和设备状态，然后安装本轮的包。

## 每轮操作

1. Windows 选择 **OnDemand（按需）**，打开 AirDrop 查找面板。Apple 设备打开 Wi-Fi 和蓝牙，在 AirDrop 中选择“所有人”或“所有人，10 分钟”，保持设备解锁。记录开始时间、时区和对端的机型及系统版本。
2. 第一轮使用自动信道，尽量保持查找至少 180 秒。分别记录 Windows 列出 Apple 设备、Apple 设备列出 Windows 的时间。记录中途的空闲归还或重启。按需接管期间，Windows 的原厂 WLAN 接口可能暂时消失。
3. 两端各主动发起一次 AirDrop。使用“文件”中的同一份 ZIP，记录点击分享和接收的时间、错误原文、收到的字节数与 SHA-256。iPhone 上可以把收到的 ZIP 从“文件”原样发回 Windows 核对。某一端列表始终为空时，记录尝试到哪一步以及观察时长。
4. **先导出活跃态**，再 Off 并等待原厂 Wi-Fi 重连。用 `netsh wlan show interfaces` 检查 WLAN 接口，再通过该接口打开一个 HTTPS 页面。记录恢复时间、网卡驱动和设备问题代码，导出归还态。
5. 完成自动组后，可在相同条件下依次比较固定 44、固定 149；信道须符合当地规定。每轮单独记录 AP 主信道、radio 的 `ready on channel` 以及对端的 `peer-channel`。结束后还原信道设置。

## 导出两份日志

用当前登录用户的管理员 PowerShell 运行。每轮为 `A01` 换一个新编号，两个子目录分别保存运行中与归还后的快照。

```powershell
$runDir = Join-Path ([Environment]::GetFolderPath('Desktop')) 'NekoRuns\A01'
$report = Join-Path $env:ProgramFiles 'nekodrop\report.ps1'
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$report" -OutDir "$runDir\active" -NoOpen
Read-Host '请先切到 Off，核对原厂 Wi-Fi 及联网情况，记录后按 Enter' | Out-Null
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$report" -OutDir "$runDir\restored" -NoOpen
```

私下回传两个子目录中的 MD 和 TXT，以及下表。发送前检查报告中可能保留的设备实例尾、peer UUID、设备名、个人文件名和地址。保留时间戳、进程号及数值计数，便于还原同一次测试。

| 项目 | 本轮记录 |
| --- | --- |
| 包和设备 | 基线或诊断、提交、Actions 运行号、EXE 哈希、Windows 构建、对端机型及系统 |
| 操作时间 | 本地日期及时区、启动查找、两端首次可见、发起分享、停止、归还完成 |
| 模式与信道 | 请求及实际模式、自动或固定、AP 主信道、radio 就绪信道、任何重启 |
| Windows → Apple | 可见性、是否接受、结果、大小和哈希；未完成时写下最后一步 |
| Apple → Windows | 可见性、是否接受、结果、大小和哈希；未完成时写下最后一步 |
| 恢复 | 原厂 WLAN 接口、驱动、问题代码、重连耗时及实际联网结果 |

若 Off 后 Wi-Fi 无法恢复，先停止测试，再用开始菜单 **nekodrop - restore Windows Wi-Fi** 或离线的 `restore.cmd` 恢复，并保留 `%ProgramData%\nekodrop\restore.log`。恢复脚本会停止并禁用服务。仍无原生 WLAN 接口时，运行事先保存的联想原厂驱动安装包，再核对设备管理器和实际联网情况。

## 收到回传后

在仓库根目录运行 `python3 scripts/analyze_rtl_rx.py <nekodrop-logs-文件路径>`。优先使用 TXT，MD 只含服务日志尾部。先找覆盖点击分享时刻的会话，用相邻的 `rtl-rx` 和 `rxdiag awdld` 采样查看下列变化。样本不足或跨重启时，把相应阶段记为 UNKNOWN。

| 观察区间 | 计数的含义 |
| --- | --- |
| radio 收到 Data → 过滤 | `data` 含其他网络的帧。按 `crc`、`short`、`bssid_drop`、`bssid_match`、`bssid_unset` 区分接收和过滤状态，再看组地址、本机地址及其他地址计数。 |
| radio → 管道 | `reorder_in/out` 只覆盖经过重排的帧。直通和重排输出都计入 `pipe_ok/fail`。用同一轮 awdld 的 `pipe_data`、超长及队列淘汰计数核对管道接收情况。 |
| OWL → Windows | `owl_ok_data`、`owl_ignore_data`、`owl_error_data` 和 `owl_nomem_data` 按 802.11 Data 帧计数；`owl_ethernet` 按解包得到的以太网帧计数；`wintun_ok/fail` 按提交至主机的 IPv6 包计数。聚合和合并会改变数量。若主机提交增长、列表仍为空，接着核对同一时间的 mDNS 和 AirDrop 引擎记录。 |

这些计数包含同一信道上的其他设备。实机发现与传输结果以两端操作记录和文件校验为准。

## 从 NekoDrop 的 Wi-Fi 窗口连接路由器

wifi01 提供 RTL8852CE 的应用内独立联网。打开托盘猫头菜单里的 Wi-Fi 窗口，搜索并选择接入点。列表显示信道和信号强度。Windows 正用同一块卡连接列表里的同一接入点时，可以留空密码。选择另一个网络时，输入该网络的密码。程序在网卡仍由原厂驱动管理时获取扫描结果，接着接管网卡，自行完成关联、WPA2 握手和数据收发。

连接期间 AirDrop 暂停。等窗口显示网络名及 IPv4 地址后打开网页，关闭 Wi-Fi 窗口或重新打开它，连接应继续保持。可在同一窗口结束连接，将网卡归还 Windows。如果所连路由器发出有效的换信道公告，本版会结束连接并恢复原厂驱动；回到应用刷新列表可以重新选择。自动跟随路由器换信道和边上网边收发 AirDrop 仍需独立验证。

## 用脚本验证 RTL8852CE 的联网路径

测试分支提供一次性的 Wi-Fi 客户端实验。服务以当前 Windows 连接的路由器、主信道和已保存的 WPA2-Personal（AES）配置发起连接，测试期间暂停 AirDrop。普通模式菜单仍按原厂 Wi-Fi、按需 AirDrop 的方式工作。

1. 安装与脚本同一提交的 Windows 测试包。右键托盘猫头，选“联网方式 → 暂停 AirDrop”，等 Windows 重新连上你有权测试的路由器。
2. 将 `scripts/test-rtl-station.cmd` 和 `scripts/test-rtl-station.ps1` 放在同一目录，双击 CMD，同意管理员提示。测试只针对 RTL8852CE 和当前 WLAN，凭据通过本机子进程的标准输入传递。
3. 确认开始后等待结果。状态按监听、认证、关联、密钥握手、连接依次记录。连接建立后，服务检查指定 TAP 的 IPv4 地址、网关回应、DNS 和 HTTPS。HTTPS 请求使用该 TAP 的本地地址及接口索引。桌面生成带时间的 `nekodrop-station-*.txt`。
4. 程序结束后检查 Windows Wi-Fi 和网页访问。异常退出时也保留桌面记录。原厂驱动恢复工具位于开始菜单“nekodrop - restore Windows Wi-Fi”。

首版实验使用 20 MHz、WPA2-Personal/AES 及非 DFS 主信道，WPA3、强制 PMF 和企业认证仍待实现或验证。结果中的 `state=connected` 表示 Wi-Fi 密钥已安装；`ifindex`、`dhcp`、`gateway`、`dns` 和 `https` 分别记录数据路径的实测结果。同信道及跨信道 AirDrop 并发需要后续独立验收。

## 在当前路由器上验证换台或同信道并发

安装对应测试版后，在 Windows 已恢复原厂 Wi-Fi、NekoDrop 已暂停 AirDrop 时双击 `scripts/test-rtl-coex.cmd`。保持同目录的 `test-rtl-station.ps1`。脚本询问后输入 Y，结束时桌面会生成 `nekodrop-coex-*.txt`。服务根据所连接路由器的实际主信道选择实验，限定 RTL8852CE 和已有 WPA2-Personal/AES 连接。

- **36**：先从 TAP 连接 HTTPS，再短暂切到 149 被动监听，回到 36 后用同一 TAP 建立新的 HTTPS 连接并读取数据。共三次。每次记录硬件调谐耗时和读到的字节数。这一步测量同一 Wi-Fi 连接能否承受短暂离开主信道。
- **6、44 或 149**：在 AP 的主信道启用 AWDL。脚本提示可以传文件后，在原有 NekoDrop 窗口向 iPhone 发送一个 ZIP，并从 iPhone 原样发回。同时服务定期用 TAP 读取 HTTPS 数据。结束后核对往返 SHA-256、会话期间的联网记录和 Wi-Fi 恢复结果。
- **其他信道**：脚本报告实际信道后退出，路由器设置无需更改。

coex02 每次从 Windows 读取当前网络配置，再由 NekoDrop 自行关联路由器。程序在离开 36 前校验芯片的射频通道，并在确认返回后恢复发送。如果基准测试时网关回应 ping，日志会分别记录切台前及跨越本次往返的最大回包间隔。这些间隔包含探测自身的采样间隔和操作系统调度时间。网关没有回应或样本无法覆盖往返时，对应数值为不可测。每轮仍要用同一 TAP 重新下载 HTTPS 数据。

本轮脚本用 UTC 记录事件顺序，并在接管前、运行中及归还后只读记录 Windows 的时区和 UTC 偏移。日志中的时间戳末尾为 `Z`，实际系统时区见 `windows-time-zone` 行。测试结束或中断后，由 Windows 原厂驱动恢复 WLAN。路由器中途换台后的自动重连仍待实现和验证。

wifi01 实机已通过应用内选网、连接、关闭 Wi-Fi 小窗口后保持联网以及原厂 Wi-Fi 恢复。wifi02 修复了窗口可能停留在“正在将网卡交还 Windows…”的问题。归还期间窗口向服务核对驱动状态，服务确认归还后显示完成。

配套的 coex04 脚本仍在路由器的实际信道上测试。信道 36 的往返会输出 `probe-ddv-write`（芯片两个数字信道寄存器写后是否与预期相符）、`probe-ddv`（重新锁定前与最终核验时的实际信道字节或 `io`）。`upper_a` 和 `upper_b` 表示写前寄存器高 12 位是否非零。20 毫秒驻留只会在基带、射频和禁发检查均通过后执行。
