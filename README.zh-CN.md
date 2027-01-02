# netdisc-tray

![License](https://img.shields.io/badge/license-Apache--2.0-blue)
![CI](https://github.com/ProgrammerMAX114514/netdisc-tray/actions/workflows/ci.yml/badge.svg)
![Release](https://img.shields.io/github/v/release/ProgrammerMAX114514/netdisc-tray?include_prereleases&sort=semver)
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

当前版本：**0.1.0-beta**，已于 2026-12-20 作为预发布版本发布。

`netdisc-tray` 是 Windows 系统托盘工具：通过禁用物理网络适配器让机器断网，恢复时
只启用本次被它禁用的适配器。禁用适配器等价于拔掉网线——接口及其 IP 地址会消失，
Wi-Fi 恢复时需要重新关联。

右键单击托盘图标，菜单里只有一条命令：在线时是 `Disconnect`，被本工具断网后变成
`Reconnect`。双击图标发出的是同一个请求、走同一条路径。

## 当前状态

| 领域 | 状态 |
| --- | --- |
| 托盘宿主、单实例守卫、滚动日志 | 已实现 |
| 适配器分类（物理与虚拟的区分） | 已实现 |
| 只读诊断（`tools/NetDisc.Selftest`） | 已实现 |
| 命令行 `--status`、`--plan`、`--list-adapters` | 已实现，位于自检工具 |
| 切换引擎：状态日志、`netsh`、`pnputil` 回退、回滚 | 已实现 |
| 上次运行遗留状态日志的启动对账 | 已实现 |
| 托盘菜单切换，含忙碌与错误状态 | 已实现；已通过单网卡真机验证，完整用例矩阵待办 |
| 双击切换 | 已实现，尚未在真机验证 |
| 托盘状态跟随工具之外的变化 | 已实现：网络地址事件 + 每 30 秒轮询 |
| 远程桌面会话中拒绝断网、`--allow-remote` 覆盖 | 已实现，尚未在真机验证 |
| 显式重置：`--force-enable-all` | 已实现，尚未在真机验证 |
| 通过计划任务开机自启 | 已实现，尚未在真机验证 |
| 展示构建版本与 GitHub 链接的 About 对话框 | 已实现，尚未在真机验证 |
| 受保护的 ProgramData 状态/日志目录与一次性旧状态日志导入 | 已实现，尚未在真机验证 |
| 带 VirusTotal 门禁的发布工作流 | 已实现：从 main 手动触发、校验签名标签、环境独立审批与 VirusTotal 门禁；`0.1.0-beta` 已发布（预发布） |

其余真机用例见 [docs/testing.zh-CN.md](docs/testing.zh-CN.md)。

## 行为

- **排除虚拟适配器。** 回环、隧道、VPN、容器与过滤接口，以及 WMI 未标记为物理的
  设备一律跳过；证据不足时跳过而不是禁用。
- **失败会回滚。** 状态日志在触碰第一块网卡之前写入；禁用失败时已改动的网卡会被
  恢复，除非全部目标都回读为已启用，否则保留状态日志。
- **只恢复自己禁用的。** 恢复与启动对账只启用状态日志记录的网卡；状态日志不存在时
  什么都不动。恢复不会重新分类网卡，命令使用实时快照的连接名与 PnP ID；PnP 不一致
  时失败关闭并保留状态日志。
- **保护状态与日志。** `%ProgramData%\NetDiscTray` 及其 `logs` 目录归 SYSTEM 或
  Administrators 所有，仅二者可写，Users 可读可执行，并带 High 完整性
  no-write-up 标签。遇到预置联接、错误所有者或放宽的 ACL 时拒绝启动，不接管目录。
  `%LOCALAPPDATA%\NetDiscTray` 下的旧状态日志经校验后一次性导入并在受保护目录备份。
- **能触达已禁用设备。** `netsh` 拒绝的启用会回退到 `pnputil /enable-device`，结果
  与其他切换一样用 WMI `NetEnabled` 复核。
- **远程桌面会话中拒绝断网。** 未以 `--allow-remote` 启动托盘时什么都不改；恢复、
  启动对账与 `--force-enable-all` 永不被拒绝。检测只区分 Windows 控制台与远程桌面，
  第三方远控工具检测不到。
- **设备状态读不到时失败关闭。** 启用状态是三态的（启用、禁用、未知）；只有完整的
  WMI 设备视图才能报告启用或禁用。不完整观测或未知状态绝不算作启用或已恢复，会保留
  状态日志、让切换与对账失败，托盘显示 `Status: adapter query failed` 而不是已连接。
- **跟随机器。** 网络地址事件与每 30 秒轮询在工作线程上重读网卡状态；WMI 连接与查询
  各 5 秒超时，已被取代的刷新结果会被丢弃，既不重绘托盘也不进行对账。工具之外启用的
  网卡或被拔掉的 USB 网卡会让状态日志被丢弃、图标回到已连接——但只在完整观测确认之后。
  刷新绝不改动任何网卡。
- **按需开机自启。** 菜单里的 `Start with Windows` 勾选项会注册一个登录计划任务：
  登录时以当前用户（写 SID 而非用户名）身份、以该用户可用的最高权限运行
  `NetDiscTray.exe --autostart`——不是 SYSTEM（那需要另一个主体）；取消勾选即删除
  任务。任务通过任务计划程序 COM API 在内存中注册，不写任务定义文件；同名但定义
  不同的任务会报冲突而不是被覆盖。只接受 Program Files 里的可执行文件，因为指向
  用户可写目录的提权任务会让任何东西替换可执行文件，并在下次登录时以用户的提权
  令牌运行。
- **展示版本。** 托盘菜单的 `About` 打开一个对话框，显示构建版本与可点击的
  GitHub 仓库链接。工作区有未提交改动时，本地构建的版本末尾带 `-dirty`。
- **日志不含个人信息。** 只有时间戳、事件名与各事件携带的字段：网卡数量、连接名、
  请求的状态、结果、退出码与细节字符串；不记录 MAC 地址、SSID、IP 地址、主机名、
  用户名或绝对路径。异常只记类型名与 HRESULT，不记消息；字段内容经过清洗，无法
  伪造字段或另起一行。日志位于 `%ProgramData%\NetDiscTray\logs`。
- **诊断不改变任何状态。** 自检只读，可在 CI 运行器上安全执行。

### 恢复命令

常规恢复无效时（状态日志丢失，或网卡从未被记录），先退出托盘，再从提权终端运行：

```
NetDiscTray.exe --force-enable-all   # 启用全部已禁用的物理网卡
NetDiscTray.exe --allow-remote       # 启动托盘，允许在远程会话中断网
```

切换进行中退出命令不可用。不使用托盘时的恢复方式见
[docs/testing.zh-CN.md](docs/testing.zh-CN.md#托盘不可用时如何恢复)。

## 下载

预编译产物在
[Releases 页面](https://github.com/ProgrammerMAX114514/netdisc-tray/releases)。
`0.1.0-beta` 预发布包含：

- `netdisc-tray.win64.zip` —— `NetDiscTray.exe` 以及 `LICENSE`、`NOTICE`、
  `README.md`、`README.zh-CN.md`。可执行文件为依赖框架版本，目标机器需安装
  .NET 10 Desktop Runtime（x64）。
- `SHA256SUMS.txt` —— zip 的 SHA-256。

运行前请先核对校验和。每个发布可执行文件在发布前都经过 VirusTotal 扫描，见
[SECURITY.md](SECURITY.md#release-gate)。

## 系统要求

- Windows 10（2004 或更高版本）或 Windows 11，x64。
- 目标机器需安装 .NET 10 Desktop Runtime（x64）：默认发布为依赖框架版本。自包含
  构建不需要运行时。
- 运行托盘需要管理员权限；分类与自检不需要提权。
- 构建需要 .NET SDK 10.0.401。

## 构建

```
dotnet restore NetDisc.slnx --locked-mode
dotnet build NetDisc.slnx -c Release --no-restore
dotnet publish src/NetDisc.App/NetDisc.App.csproj -c Release --no-restore -o artifacts/publish
```

SDK 版本由 `global.json` 固定；警告即错误。`NetDisc.App.csproj` 的发布默认值生成
依赖框架的单文件，约 0.6 MB：目标机器提供 .NET 10 Desktop Runtime。目标机器没有
运行时，追加 `-p:SelfContained=true`；产物约 103 MB，因为 WinForms 不支持 IL 裁剪，
体积就是运行时本身。该构建的单文件压缩正在评估中。

## 测试与静态检查

```
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes --no-restore
python tools/text_hygiene.py
python -m unittest discover -s tests -p "test_*.py"
```

单元测试针对替身覆盖分类表、状态日志、进程执行器、切换器、日志、自启与协调器。替身
证明不了的是 `netsh` 能否禁用真实网卡、以及 Windows 重启后是否仍保持禁用；这些用例
列在 [docs/testing.zh-CN.md](docs/testing.zh-CN.md)。

## 诊断

```
dotnet run --project tools/NetDisc.Selftest -- --json artifacts/selftest.json
```

逐个列出接口的 `keep` 或 `skip`、原因与置信度。退出码：`0` 成功，`2` 枚举失败，
`3` 要求物理网卡但未找到，`4` 未预期异常。不要在托管 CI 运行器上使用
`--require-physical`：那类网卡挂在 `VMBUS` 总线上，按设计被排除。

## 目录结构

```
src/NetDisc.Core        适配器模型、分类、状态日志、切换、进程执行、日志、诊断
src/NetDisc.App         托盘宿主、运行时绘制图标、菜单、清单
tests/                  纯逻辑单元测试
tools/NetDisc.Selftest  只读诊断
tools/text_hygiene.py   仓库文本门禁
docs/                   架构、开发与真机测试说明，英文与中文并列
```

分类判定表与切换流程见 [docs/architecture.zh-CN.md](docs/architecture.zh-CN.md)。

## 安装与卸载

当前没有安装程序：可执行文件放在哪里就从哪里运行。托盘菜单里的 `Start with Windows`
是安装的第一步，它自己注册登录计划任务；但该菜单项拒绝 Program Files
之外的可执行文件，所以在使用前请先把发布的 `NetDiscTray.exe` 复制到
`%ProgramFiles%\NetDiscTray`。固定的安装布局与卸载程序仍在计划中。

## 安全

报告问题前请先读 [SECURITY.md](SECURITY.md)：通过 Security 页签私下报告，不要开公开
issue。`Start with Windows` 注册的登录计划任务以当前用户身份、以该用户可用的
最高权限运行，而不是 SYSTEM，且只接受 Program Files 内的可执行文件。没有遥测，
也没有自动更新。

杀毒软件可能会误报；评估结论、自行核验二进制的方法与有效处理方式见
[SECURITY.md](SECURITY.md#antivirus-false-positives)。每个发布可执行文件在创建
Release 前都会上传 VirusTotal 扫描：`tools/vt-allowlist.json` 所列引擎（当前仅
SecureAge APEX）的检出会被接受，其他任何恶意或可疑判定都会阻止发布。比对发布
公布的 SHA-256，并逐个阅读引擎判定，而不是关闭防护。

## 参与贡献

见 [CONTRIBUTING.md](CONTRIBUTING.md)：所有变更走 PR，需要独立审核、三项必需检查与
GPG 签名提交。社区期望见 [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)，变更历史见
[CHANGELOG.md](CHANGELOG.md)。

## 许可

Apache License 2.0，详见 [LICENSE](LICENSE) 与 [NOTICE](NOTICE)。
