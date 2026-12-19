# netdisc-tray

![License](https://img.shields.io/badge/license-Apache--2.0-blue)
![CI](https://github.com/ProgrammerMAX114514/netdisc-tray/actions/workflows/ci.yml/badge.svg)
![Platform](https://img.shields.io/badge/platform-Windows%2010%20%2F%2011-blue)
![Language](https://img.shields.io/badge/language-C%23%20%2F%20.NET%2010-blue)

[English](README.md) | 简体中文

> [!IMPORTANT]
> 本项目由 AI 生成，尚未经过充分审查。它会以管理员权限禁用网络适配器，托盘菜单里
> 点一下就足以让机器断网。在依赖它之前，请阅读代码，或在可回滚的虚拟机快照中试用；
> [docs/testing.zh-CN.md](docs/testing.zh-CN.md) 里的用例就是为此准备的。
>
> 作者不对使用本软件产生的任何后果负责或承担赔偿责任，详见 [NOTICE](NOTICE) 与
> [LICENSE](LICENSE)。

当前版本：**0.1.0**，尚未发布，还没有任何标签。

`netdisc-tray` 是 Windows 系统托盘工具：通过禁用物理网络适配器让机器断网，恢复时
只启用本次被它禁用的适配器。禁用适配器等价于拔掉网线——接口会消失，其 IPv4 与 IPv6
地址一并失去；Wi-Fi 恢复时需要重新关联。

交互是托盘图标上的右键菜单：机器在线时菜单项是 `Disconnect`，被本工具断网后变成
`Reconnect`。双击图标发出的是同一个请求、走同一条路径，两者不会给出不一致的状态。
双击更快，也更容易误触；文档里推荐的入口仍是菜单。

## 当前状态

| 领域 | 状态 |
| --- | --- |
| 托盘宿主、单实例守卫、滚动日志 | 已实现 |
| 适配器分类（物理与虚拟的区分） | 已实现 |
| 只读诊断（`tools/NetDisc.Selftest`） | 已实现 |
| 命令行 `--status`、`--plan`、`--list-adapters` | 已实现，位于自检工具 |
| 切换引擎：状态日志、`netsh`、`pnputil` 回退、回滚 | 已实现 |
| 上次运行遗留状态日志的启动对账 | 已实现 |
| 显式重置：`--force-enable-all` | 已实现，尚未在真机验证 |
| 远程桌面会话中拒绝断网 | 已实现，尚未在真机验证 |
| 托盘菜单切换，含忙碌与错误状态 | 已实现；已通过单网卡真机验证，完整用例矩阵见 [testing.zh-CN.md](docs/testing.zh-CN.md) |
| 双击切换 | 已实现，尚未在真机验证 |
| 托盘状态跟随工具之外的变化 | 已实现：网络地址事件 + 每 30 秒轮询 |
| 通过计划任务开机自启 | 计划中 |
| 发布流水线与签名标签 | 计划中 |

托盘菜单会真正切换并报告结果：`netsh` 运行期间图标是琥珀色，网卡被禁用后变红色，
恢复后回到绿色，上一次操作没有干净结束则变灰色。失败时会弹出对话框，说明适配器是否
已被还原。只读命令仍放在自检工具而非托盘程序里，问一个问题不需要提权。

恢复只读状态日志里记录的网卡。状态日志不存在时（被手动删除，或第一次切换在触碰任何
网卡之前就失败），工具什么都不改并说明原因，而不是把机器上所有已禁用的网卡一起启用。
那些网卡请在 Windows 设置里启用；工具不会去猜哪一块是自己关掉的。

`netsh` 拒绝的启用命令会回退到 `pnputil /enable-device`：设备被禁用后可能从网络栈里
消失，`netsh` 会回答连接不存在。常规恢复到不了的情况——状态日志丢失，或某块网卡从未
被记录——请先退出托盘，再从提权终端运行 `NetDiscTray.exe --force-enable-all`：它会启用
全部已禁用的物理网卡，全部复核通过后清除状态日志，成功时退出码为 0。切换进行中退出
命令不可用，进程无法被半路关掉。

远程桌面会话中 `Disconnect` 会被拒绝：断网会切断用来恢复机器的那个会话。托盘会弹
对话框并记 `toggle.remote_session_blocked`，什么都不改。恢复、启动对账与
`--force-enable-all` 永不被拒绝。确实要远程断网时，退出托盘并以
`NetDiscTray.exe --allow-remote` 启动。检测读取的是 Windows 会话标志，因此驱动控制台
会话的第三方远控工具检测不到。

托盘跟随的是机器，而不只是它自己发出的最后一个请求。Windows 会报告网络地址变化，
工具在每次事件以及每 30 秒都重读一遍网卡状态：从设备管理器启用的网卡、被拔掉的 USB
网卡，都会让状态日志被丢弃、图标重新变绿，不必等到下次启动。这种刷新绝不改动任何
网卡。

[docs/testing.zh-CN.md](docs/testing.zh-CN.md) 列出了需要真实网卡的用例：断网、恢复、
断网中杀进程、断网中重启，以及损坏的状态日志。

## 功能

目前可用：

- **宁可漏判，也不误伤。** 回环与隧道接口、虚拟适配器描述（Hyper-V、VMware、
  VirtualBox、TAP、Wintun、WireGuard、Tailscale、ZeroTier、Npcap、Docker、WSL、
  蓝牙 PAN、Wi-Fi Direct）、非硬件类 PnP 枚举器，以及 WMI 标记为非物理的设备一律
  排除。证据不足时跳过该适配器，而不是禁用。
- **已禁用的设备仍然可见。** 枚举合并了操作系统视图与 WMI 设备视图，因此当前被
  禁用的设备依然能被报告，后续也才能被重新启用。
- **切换可以撤销。** 一条菜单命令禁用全部入选网卡；同一条命令只启用本工具禁用过的
  那些网卡。状态日志在任何网卡被触碰之前写入，进程半路死掉留下的是记录，而不是一台
  下次启动无法解释的机器。
- **单块网卡失败会回滚。** 若禁用某块网卡失败，本次操作中已禁用的会重新启用，
  状态日志被丢弃，因为它描述的状态已不复存在。
- **能触达已禁用设备的恢复。** `netsh` 拒绝的启用会回退到针对设备节点的
  `pnputil /enable-device`，结果与其他切换一样用 WMI `NetEnabled` 复核。显式的
  `--force-enable-all` 启用全部已禁用的物理网卡，全部确认后清除状态日志，是日志丢失
  时的出口。切换进行中退出命令被禁用。
- **远程会话中不会误断网。** 远程桌面会话里 `Disconnect` 在触碰任何东西之前就被拒绝，
  因为断网会切断用来恢复机器的会话。恢复永远允许；`--allow-remote` 是显式覆盖开关。
- **托盘跟随机器。** 网络地址变化、以及其后的每 30 秒轮询，都会重读网卡状态。当状态
  日志记录的网卡全都重新启用、或均已不存在时，记录被丢弃、图标回到已连接。刷新绝不
  启用或禁用任何网卡；上一次操作没干净结束而留下的出错状态也不会被刷新洗白——那需要
  一次显式请求或下次启动，因为刷新无法判断机器是否真的好。
- **诊断不改变任何状态。** 自检只做枚举、分类与序列化，退出码有明确定义，可在 CI
  运行器上安全执行。
- **日志不含个人信息。** 只有时间戳与事件名，加上每个事件携带的字段：网卡数量、
  连接名、请求的状态、结果、退出码、细节字符串与日志目录路径；不记录 MAC 地址、
  SSID、IP 地址、主机名或用户名。分类理由出现在诊断报告里，不在日志里。

后续顺序：开机自启，最后是发布流水线。

## 系统要求

- Windows 10（2004 或更高版本）或 Windows 11，x64。`pnputil` 启用回退需要 Windows 10 2004。
- 运行托盘程序需要管理员权限；分类与自检不需要提权。
- 构建需要 .NET SDK 10.0.401。发布版本计划为自包含，用户侧无需安装运行时。

## 构建

```
dotnet restore NetDisc.slnx
dotnet build NetDisc.slnx -c Release --no-restore
dotnet publish src/NetDisc.App/NetDisc.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o artifacts/publish
```

SDK 版本由 `global.json` 固定，版本不符时直接失败，不会静默换用其它版本。警告即
错误，IDE 与 CI 一致。

当前单文件产物约 103 MB。WinForms 不支持 IL 裁剪，这个体积就是运行时本身；单文件
压缩正在评估中。

## 测试与静态检查

```
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes
python tools/text_hygiene.py
```

单元测试覆盖整张分类判定表，包括最容易判错的几类：以 Ethernet 上报的蓝牙 PAN、带
硬件地址的 Wi-Fi Direct、`ROOT\` 软件适配器，以及 WMI 不应答时的降级路径。状态日志、
进程执行器、`netsh` 包装器与协调器也都有针对替身的测试。

替身证明不了的是：`netsh` 能否禁用一台真实机器上的网卡，以及 Windows 重启后是否仍
保持禁用。[docs/testing.zh-CN.md](docs/testing.zh-CN.md) 列出了需要真机的用例、每个
用例预期的托盘状态与日志行，以及托盘不可用时如何恢复连接。

## 诊断

```
dotnet run --project tools/NetDisc.Selftest -- --json artifacts/selftest.json
```

输出逐个列出接口的 `keep` 或 `skip`、排除原因与置信度。退出码：`0` 成功；`2` 枚举
失败；`3` 要求物理网卡但未找到；`4` 未预期异常。

不要在托管 CI 运行器上使用 `--require-physical`：那类机器是虚拟机，网卡挂在 `VMBUS`
总线上，按设计会被分类器排除。

## 工作原理

分类是针对一个小型事实记录的纯函数，按固定顺序求值且排除优先：接口类型、描述关键词、
PnP 是否存在、PnP 枚举器（`PCI`、`USB`、`SD`）、WMI 物理标记，最后才用硬件地址兜底。
完整判定表见 [docs/architecture.zh-CN.md](docs/architecture.zh-CN.md)。

切换会逐卡执行 `netsh interface set interface name=<名称> admin=disabled`，使用参数
数组并带超时；随后复核实际状态，而不是只信退出码。netsh 的本地化输出永不解析。状态
日志在触碰第一块网卡之前写入，下次启动会启用所有被它禁用的网卡，因此进程被杀也不会
把机器留在离线状态。恢复时读的是状态日志，而不是重新分类，所以它只启用本工具自己
禁用过的网卡。以本节上方的状态表为准。

## 目录结构

```
src/NetDisc.Core        适配器模型、分类、状态日志、切换、进程执行、日志、诊断
src/NetDisc.App         托盘宿主、运行时绘制图标、菜单、清单
tests/                  纯逻辑单元测试
tools/NetDisc.Selftest  只读诊断
tools/text_hygiene.py   仓库文本门禁
docs/                   架构、开发与真机测试说明，英文与中文并列
```

## 安装与卸载

计划中。目标是 `%ProgramFiles%\NetDiscTray` 加一个最高权限的登录计划任务；注册任务
前会校验可执行文件路径，因为指向用户可写目录的最高权限任务等于提权漏洞。当前代码树
不安装任何东西：发布的可执行文件放在哪里就从哪里运行。

## 安全

报告问题前请先读 [SECURITY.md](SECURITY.md)。要点：通过 Security 页签私下报告，不要
开公开 issue。可执行文件申请管理员权限，托盘菜单正是用它来禁用适配器；状态日志在任何
网卡被触碰之前写入，失败的切换会被回滚。

远程桌面会话中拒绝断网（除非以 `--allow-remote` 启动托盘）；检测读取的是 Windows
会话标志，第三方远控工具检测不到。带路径校验的登录计划任务仍然缺失，列在
`SECURITY.md`。没有遥测，也没有自动更新。

杀毒软件可能会误报。已有一例记录：火绒把测试程序集判为下载器，而 VirusTotal 上其余 68
家引擎（含其余被测的国内厂商）均未检出。评估结论、自行核验二进制的方法与真正有效的处理
方式写在 [SECURITY.md](SECURITY.md#antivirus-false-positives)。简要说：比对发布公布的
SHA-256，并把误报提交给厂商，而不是关闭防护。

## 参与贡献

请阅读 [CONTRIBUTING.md](CONTRIBUTING.md)。所有变更走 PR，需要独立审核、三项必需
检查与 GPG 签名提交；分支规则是强制执行的，不是建议。社区期望见
[CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)，变更历史见 [CHANGELOG.md](CHANGELOG.md)。

## 许可

Apache License 2.0，详见 [LICENSE](LICENSE) 与 [NOTICE](NOTICE)。
