# 架构

## 分层

```
NetDisc.App（WinForms，requireAdministrator）
    托盘图标、菜单（切换、Start with Windows、日志目录、About、Exit）、
    单实例守卫、启动对账、切换命令、AboutForm
        |
        v
NetDisc.Core（不引用 WinForms）
    Adapters    AdapterFacts、AdapterClassification、AdapterClassifier、
                AdapterSnapshot、AdapterEnumeration、WindowsAdapterCatalog
    Processes   ProcessRunner
    State       StateDocument、StateJournal、LegacyJournalMigrator
    Storage     ProtectedStorageLayout、WindowsStorageSecurity、PathSafety
    Switching   SwitchTarget、SwitchResult、NetshAdapterSwitcher、
                ToggleState、ToggleCoordinator、StatusRefreshCoordinator、
                TrayStatusDisplay、SessionProbe
    Autostart   AutostartManager、ExecutablePathPolicy、ITaskScheduler、
                WindowsTaskScheduler
    Logging     IAppLog、FileAppLog、AlertThrottle
    Diagnostics SelfTestRunner
    (root)      StartupBootstrap（受保护目录与日志准备边界）、
                ProductInfo（版本文本格式化与仓库 URL）
```

`NetDisc.Core` 单独成项目，使每个判定都能脱离消息循环、脱离真实网络做单元测试。

## 网卡分类

`AdapterClassifier.Classify` 是针对 `AdapterFacts` 的纯函数。规则按顺序求值，
排除优先：

| 步骤 | 条件 | 结果 |
| --- | --- | --- |
| 1 | 连接名为空 | 排除，`NoConnectionName` |
| 2 | 接口类型为回环 | 排除，`Loopback` |
| 3 | 接口类型为隧道 | 排除，`Tunnel` |
| 4 | 描述命中虚拟适配器关键词 | 排除，`VirtualDescription` |
| 5 | 无 PnP 设备 ID | 排除，`NoPnpDevice` |
| 6 | PnP 枚举器不是 PCI / USB / SD | 排除，`NonPhysicalEnumerator` |
| 7 | WMI 报告 `PhysicalAdapter = false` | 排除，`NotPhysicalAdapter` |
| 8 | WMI 不可用且无硬件地址 | 排除，`NoMacAddress` |
| 9 | WMI 不可用但有硬件地址 | 纳入，置信度 `Medium` |
| 10 | 其余 | 纳入，置信度 `High` |

顺序的理由：蓝牙 PAN 在 Windows 上报告为 Ethernet，Wi-Fi Direct 也带 MAC，
只有描述关键词能在早期拦住它们；枚举器白名单则排除 `ROOT\`、`SWD\`、`VMBUS\`、
`BTHENUM\` 这些软件、虚拟总线或蓝牙传输设备。

不确定时一律排除：误禁虚拟网卡会破坏 VPN 或容器网络，而漏判一块物理网卡可以
通过只读诊断发现，并在后续变更中修正。

### 启用状态来自哪里

`WindowsAdapterCatalog` 合并两份视图：`NetworkInterface` 提供接口类型与硬件地址，
WMI `Win32_NetworkAdapter` 提供 PnP 设备 ID、`PhysicalAdapter` 标记与 `NetEnabled`。

启用状态是三态的：只有完整 WMI 查询返回的 `NetEnabled` 才是 `Enabled` 或
`Disabled`，其余一律为 `Unknown`。网络接口存在从来不是启用证据，缺少 WMI 记录也
不是：设备刚被禁用时 Windows 仍会返回它的接口对象、媒体状态为断开，而失败或遗漏
该行的 WMI 读取无法给出任何方向。完全从网络栈消失的设备仍会依据 WMI 记录列出，
状态取自 `NetEnabled`。正是这一行记录，让恢复路径能找到被本工具自己禁用的网卡。

每次枚举都带完整性：两份视图都读到为 `Complete`，WMI 设备视图失败为
`InterfacesOnly`，网络栈失败为 `DevicesOnly`，两者都失败为 `Failed`。WMI 查询失败
记录 `catalog.wmi_failed` 并丢弃任何部分设备行，因此每块接口都是 `Unknown`，不会
保留半份结果。所有调用方都把不完整观测或未知目标状态视为不可用：不报告任何切换
成功、不清除状态日志，托盘显示网卡查询失败，`--force-enable-all` 保留日志并以非零
退出。只有完整观测才能判定网卡已恢复或已不存在。

## 切换流程

1. 枚举网卡，取分类为物理且当前启用的集合，按枚举顺序处理。观测必须完整且每块
   入选网卡状态已知，否则请求在未触碰任何网卡前失败。
2. 在触碰任何网卡之前写入状态日志并落盘。写不进去就中止——此时机器仍在线，什么都没
   碰，状态回到 `Connected`，请求返回 `JournalWriteFailed` 供用户重试。
   断网会在枚举之前先检查会话：远程桌面会话中请求返回 `RemoteSessionBlocked`、记
   `toggle.remote_session_blocked`，状态与所有网卡原样不动——禁用网卡会切断本该用来
   恢复它们的会话。检测通过 `ISessionProbe` 读取 `GetSystemMetrics(SM_REMOTESESSION)`，
   只覆盖 Windows 的控制台与远程桌面之分，驱动控制台会话的第三方远控工具检测不到。
   `--allow-remote` 显式解除该拒绝。恢复、启动对账与强制启用从不查询它，因为它们是在
   恢复连通性。
3. 逐卡处理：先按 PnP 设备 ID 重新解析（失败则退到接口 ID），再以参数数组执行
   `netsh interface set interface name=<名称> admin=disabled|enabled`。命令超时 20 秒，
   随后以最长 10 秒的观察窗口复核实际状态，不只信退出码。目标状态为 `Unknown` 时
   不执行命令：结果为 `StateNotObserved`、`detail=state_unknown`；观测不完整时在
   任何命令之前返回 `StateNotObserved`、`detail=observation_incomplete`。启用被
   `netsh` 拒绝、或观察窗内状态未变时，改用 `pnputil /enable-device <PnP 设备 ID>`
   针对设备节点重试一次，并以同样方式复核：设备被禁用后可能从网络栈里消失，
   `netsh` 会回答连接不存在。PnP ID 取自最新快照而非目标记录。只有启用方向有该
   回退；禁用失败时网卡保持原状，日志记录依然准确。观察窗超时后，若最后一次观测不
   完整则结果为 `StateNotObserved`、`detail=observation_incomplete`，若目标状态未知
   则为 `detail=state_unknown`；完整观测显示目标状态已知但未变化时 `detail` 为空。
4. 连接名为空、含控制字符或含引号的，在任何进程启动之前直接拒绝。
5. 任一步失败则回滚已改动的网卡，且回滚不受调用方取消影响；回滚命令的成功不被
   单独采信——所有目标都由完整观测回读，只有确认全部处于启用状态才清除状态日志。
   完整观测中已不在机器上的目标视为已恢复，因为下次启动也无法启用它。回滚也失败
   或复核不完整则进入 `Faulted`，保留日志待下次启动处理。

两个工具都以系统目录（通常为 `%SystemRoot%\System32`）下的绝对路径启动，
`ProcessRunner` 始终把该目录设为子进程的工作目录，并拒绝相对路径或裸文件名启动
请求，因此工作目录与搜索路径都无法重定向提权进程运行的工具。它的输出捕获是限额的：
两条管道被增量排空，每条流只保留前 4,096 个字符。同一个截止时间覆盖启动子进程、等待、
终止与排空管道；终止后管道另有 2 秒排空窗口，超时则取消读取并关闭流，使残留的后代
进程或失败的终止都无法无限阻塞调用。

结果分类：`Succeeded`、`AlreadyInDesiredState`、`AdapterNotFound`、`NameRejected`、
`StateNotObserved`、`TimedOut`、`CommandFailed`。不解析 netsh 与 pnputil 的本地化
输出，只看退出码与观测到的状态。netsh 与回退都失败时，上报 netsh 的结果。

## 恢复

恢复读取状态日志，启用其中 `was_enabled = true` 的网卡。它不会重新分类，也不会启用
日志里没有提到的网卡；即使分类器现在会排除某块网卡，日志记录的它仍会被恢复。日志只是
身份记录：命令使用实时快照的连接名与 PnP 设备 ID。日志与实时快照都带 PnP 设备 ID
且不一致时，恢复返回 `Faulted`、`pnp_mismatch`，并保留日志。只有完整观测确认全部
记录目标均已启用或已不存在后才清除日志；观测不完整或目标状态未知时保持 `Faulted`
并保留日志。完整观测中已不存在的目标视为已恢复，因为下次启动也无法启用它。

状态日志不存在时返回 `JournalMissing`，什么都不动。日志一旦丢失，本工具做的禁用与
用户自己做的禁用就无法区分，把两者一起启用会撤销用户的刻意操作。对话框会说明这一点
并指向 Windows 设置。

`NetDiscTray.exe --force-enable-all` 是显式出口。它启用分类器纳入且完整观测状态为
`Disabled` 的全部网卡——包括用户在工具之外自己禁用的——并在全部目标复核启用后清除
状态日志；校验范围还包括日志里记录、但分类器已不再纳入的网卡。观测不完整或入选网卡
状态未知时失败关闭、保留日志并以非零退出；只有成功才以 0 退出。它从不隐式触发，且
要求托盘已退出：另一个实例持有单实例互斥体时它什么都不改并说明原因。

## 托盘菜单

只有一条命令，文案由协调器状态决定：

| 协调器状态 | 图标 | 菜单项 | 状态行 |
| --- | --- | --- | --- |
| `Connected` | 绿色圆底、白色对勾 | `Disconnect` | `Status: connected (N adapters)` |
| `Disconnecting` | 琥珀色圆底、三个点 | 禁用 | `Status: disconnecting` |
| `Disconnected` | 红色圆底、白斜线 | `Reconnect` | `Status: disconnected` |
| `Reconnecting` | 琥珀色圆底、三个点 | 禁用 | `Status: reconnecting` |
| `Faulted` | 灰色圆底、感叹号 | `Reconnect` | `Status: faulted, see the log` |

图标与状态取自协调器，网卡数量来自另一次枚举。枚举失败或不完整时托盘不显示绿色
已连接状态：`Connected`/默认状态画成灰色感叹号图标，状态行为 `Status: adapter query
failed` 并配对应提示文字；`Disconnected`、`Faulted` 与忙碌状态仍保留各自的图标与
状态。切换失败会弹对话框，描述的是机器当前处于什么状态，而不是内部的 outcome 名称。

菜单项与托盘图标上的双击走同一个处理器，两个入口不会请求不同的操作，也不会对正在
发生的事给出不同说法。切换进行中到达的请求直接丢弃；失败对话框在忙碌标志清除之前
弹出，因此从对话框背后再双击一次也不会启动新的切换。

菜单项在首次枚举完成前禁用，切换进行中也禁用：在网卡清单尚未确定时发出的请求，
会和它即将作废的那次查询打起来。退出命令在切换进行中同样禁用，处理器也会拒绝已经
排队的点击——半路退出会丢掉操作剩余部分以及本该恢复它的回滚。

菜单里还有可勾选的 `Start with Windows`。它不属于协调器状态：勾选状态在启动时与
每次变更后通过任务计划程序查询（`ITaskScheduler` 抽象）读出，变更进行中该项禁用。
失败时弹出对话框；路径被拒绝时说明可执行文件必须在 Program Files 内。任务本身见
「路径」一节。

## 跟随机器

托盘状态不只来自最后一个请求。Windows 对地址变化会抛
`NetworkChange.NetworkAddressChanged`，上下文另外每 30 秒轮询一次，兜住事件不报告的
情况：驱动重置而地址未变，或事件在设备状态稳定之前就到达。两个入口都调用
`StatusRefreshCoordinator.RequestRefreshAsync`：枚举在工作线程执行，并把一串地址事件合并
成一次排队刷新。每次请求带递增序号，刷新在枚举前记录 `ToggleCoordinator.Version`。
如果结果返回时已有更新的请求、已有切换开始、刷新正因切换而暂停，或上下文已释放，结果
会被丢弃：既不调用 `Observe` 也不重绘菜单。WMI 连接与查询各受 5 秒超时约束，超时
表现为观测不完整。

刷新调用 `ToggleCoordinator.Observe(observation, version)`，这是对账而不是切换：它拿
状态日志与观测结果对比，从不写网卡，并拒绝在切换写下日志之前取得的快照。完整观测显示
日志记录的网卡全都重新启用、或均已不存在时，记录已不描述任何东西，于是被丢弃、状态
回到 `Connected`；至少一块仍禁用则保持 `Disconnected`。观测不完整、记录目标状态未知
或日志中的 PnP 设备 ID 与实时设备不一致时，日志与状态都保持不动。`Faulted` 不动：
上一次操作没干净结束，轮询无法判断机器是否真的好，只有显式请求或下次启动才能改它。
目录读取失败、观测不完整与状态未知的告警每 5 分钟最多写一次，条件清除后重置，因此
30 秒轮询不会刷屏日志。

## 受保护的状态目录

状态与日志位于 `%ProgramData%\NetDiscTray`（`state.json`、`logs`，按需创建
`legacy`）。根目录与 `logs` 必须是真实目录、不是重解析点，所有者是 SYSTEM 或
Administrators，使用受保护 DACL：SYSTEM 与 Administrators 完全控制，BUILTIN\Users
读取与执行，不存在其他规则；强制完整性标签为 High 且 no-write-up
（`S:(ML;OICI;NW;;;HI)`），由子项继承。创建目录时把该安全描述符直接传给
`CreateDirectoryW`，让目录从创建起就处于受保护状态；提权进程只在创建调用期间启用
SeRestorePrivilege 与 SeSecurityPrivilege。创建后及之后每次启动，
`WindowsStorageSecurity` 以 `FILE_FLAG_OPEN_REPARSE_POINT` 打开路径、核对最终路径，
并回读 owner、DACL 与完整性标签。预置目录、联接、错误所有者、放宽的 ACL 或标签不符
都会报错拒绝启动；托盘绝不接管目录、不自行修复 ACL、也不回退到用户可写路径。保留
Users 只读是有意为之：非提权自检需要读取状态日志与日志。
准备这两个目录与打开日志都在受控的启动边界内完成：准备目录或打开日志时的意外失败
会转为失败结果，弹出错误对话框（传入 `--autostart` 时不弹）并以退出码 `2` 结束，而
不是在托盘图标出现前崩溃。

旧版本留在 `%LOCALAPPDATA%\NetDiscTray\state.json` 的日志视为不可信。
`LegacyJournalMigrator` 先用 `StateJournal.Inspect` 校验，写入受保护副本并回读，
把原始字节备份到 `legacy\state.json.<时间戳>.bak` 并附匹配的 `.sha256` 文件，最后才
删除旧文件。非法旧文件会在旧目录改名为 `state.json.legacy-invalid-<时间戳>` 并按无
日志处理；旧日志不迁移。所有状态日志与日志路径在打开或替换前都检查重解析点，状态
日志临时文件使用随机名与 `FileMode.CreateNew`。

## 状态日志

位置：`%ProgramData%\NetDiscTray\state.json`。

```json
{
  "version": 1,
  "mode": "disconnected",
  "updated_utc": "2026-12-05T11:22:33.123Z",
  "entries": [
    {
      "pnp_device_id": "PCI\\VEN_8086&DEV_15B8",
      "interface_id": "{1B2C3D4E-0000-0000-0000-000000000000}",
      "connection_name": "Ethernet",
      "was_enabled": true
    }
  ]
}
```

不存 MAC、SSID、IP、主机名与用户名。写入是原子的：同目录随机命名的
`.<guid>.tmp` 文件以 `CreateNew` 创建，`Flush(flushToDisk)` 刷盘、再重命名覆盖目标。

读取会在使用前严格校验文档：合法 JSON、不超过 1 MiB、`version` 为 1、`mode` 为
`disconnected`、`updated_utc` 非空白、条目数 1 到 1024。每条条目要求 `interface_id`
非空白且去掉花括号归一化后仍非空、`connection_name` 非空白、`pnp_device_id` 为
null 或长度不超过 512 且无控制字符的字符串、`was_enabled` 为布尔值。
`StateJournal.Read` 会把校验失败的文件改名为 `state.json.corrupt-<时间戳>`，以免
每次启动都被同一份文件阻断；打开时的 I/O 错误则保持文件原位。`StateJournal.Inspect`
执行同样的校验，但不创建、不写日志、不改名、不删除任何东西，自检的 `--status` 与
`--plan` 使用的就是它。

恢复策略为 fail-open。设备禁用状态会被操作系统跨重启保留，因此一个没有运行的
工具不能把机器留在离线状态：启动时把日志中 `was_enabled` 为 true 的网卡重新启用，
并删除日志。没有日志时不动任何网卡，这样用户在本工具之外主动禁用的网卡不会被
误启用。取舍很明确——断网不会跨越重启。

## 路径

| 用途 | 路径 |
| --- | --- |
| 状态 | `%ProgramData%\NetDiscTray\state.json` |
| 日志 | `%ProgramData%\NetDiscTray\logs\netdisc-yyyyMMdd.log`；当日文件超过 1 MiB 后另有 `netdisc-yyyyMMdd.1.log` |
| 旧日志输入 | `%LOCALAPPDATA%\NetDiscTray\state.json`（只读一次，从不写入） |
| 旧日志备份 | `%ProgramData%\NetDiscTray\legacy\state.json.<时间戳>.bak` 与 `.sha256` |
| 安装 | `%ProgramFiles%\NetDiscTray` |

安装路径固定，是因为以用户可用的最高权限运行的计划任务不能指向用户可写目录。

登录计划任务在任务计划程序中的名称是 `NetDiscTray`。`AutostartManager` 通过
`ITaskScheduler` 与 `WindowsTaskScheduler` 背后的任务计划程序 COM API
（`Schedule.Service`）在内存中注册任务：不向磁盘写任务 XML 或其他文件，注册使用
`TASK_CREATE`，因此同名任务绝不会被覆盖；同名但定义不同的任务会报冲突。任务在登录时
以 `--autostart` 运行当前可执行文件：主体是当前用户（写 SID 而非用户名），`RunLevel`
为 `HighestAvailable`——该用户可用的最高权限，不是 SYSTEM；另用
`InteractiveToken`、`IgnoreNew`、不因电池排除、无执行时间上限。注册前
`ExecutablePathPolicy` 要求完全限定的 `.exe` 必须严格位于 `%ProgramFiles%` 或
`%ProgramFiles(x86)%` 之内：以用户提权令牌运行的任务若指向用户可写目录，任何东西都
能替换可执行文件并在下次登录时以该令牌运行。变更进行中该菜单项禁用，退出命令也同时
禁用。创建或删除后通过同一 API 回读任务定义，必须与可执行文件路径、`--autostart`、
运行级别、登录类型、用户 SID、一个登录触发器与一个动作一致；回读不符时删除任务并确认
已删除。删除要求现有任务具备该形状；定义不同按冲突上报。

## 线程模型

UI 线程独占托盘图标、菜单与轮询定时器。切换逻辑在协调器内部的单一闸门之后执行，来自
菜单或图标的两次请求、或请求与启动对账，都不会并发；被拒绝的请求立即返回 `Busy`，不
排队。`Observe` 用同一道闸门，因此刷新不会和跑到一半的切换交叉。切换进行中菜单项禁用，
忙碌图标在调用之前就画上去——即使 `netsh` 要跑几秒，点击也必须看起来已经被接收。状态
由日志与观测结果推导，不盲目缓存。

协调器的 `Dispose` 立即返回，不等待在途切换：正在执行的操作正常完成并释放闸门，
协调器此后以 `Busy` 拒绝所有请求与观测，不触碰网卡、状态日志或状态本身，也绝不在
仍持有闸门的操作脚下释放信号量。

刷新只在状态、网卡数量、忙碌标志或观测质量变化时重绘，因此每 30 秒一次的轮询不会
反复重写同样那三个控件。只有观测完整且没有已纳入网卡处于未知状态时才显示已连接，
否则经 `TrayStatusDisplay` 显示查询失败。

枚举在线程池上执行（`WindowsAdapterCatalog`），切换同样跑在工作线程上。刷新协调器
在切换期间暂停自身、切换后调用 `RefreshNowAsync`，丢弃请求序号或协调器版本已过期的
结果，并在释放后拒绝新请求。结果仍只通过首次空闲回调捕获的 WinForms 同步上下文回到
控件，入口另有释放守卫，工作线程不直接写控件。

## 构建版本与 About

`Directory.Build.props` 中的 `<Version>` 是唯一的版本来源：程序集元数据、About
对话框与发布工作流的校验都读取它。工作区有未提交改动时（`git status --porcelain`
非空），`Directory.Build.targets` 会在信息版本后追加 `-dirty`，以便区分本地构建与
干净检出；`ProductInfo.FormatVersion` 去掉 `+<commit>` 后缀，并把末尾的 `-dirty`
移到显示版本上（`0.1.1-beta` 或 `0.1.1-beta-dirty`）。

托盘菜单的 `About` 打开 `AboutForm`，显示该版本与指向
`ProductInfo.RepositoryUrl` 的可点击链接。链接经
`TrayApplicationContext.TryStartShell` 打开，与日志目录共用同一个 shell 启动点，
应用因此仍然只有两个进程启动点。

## 发布门禁

`.github/workflows/release.yml` 从 `main` 手动触发（`workflow_dispatch` 输入已有
签名标签），校验注解标签签名与 `.github/keys/` 中公钥及固定指纹匹配、标签提交是
`origin/main` 的祖先；构建作业不使用 Secret 并以 SHA-256 清单绑定产物；VirusTotal
扫描与发布作业绑定受保护的 `release` environment（独立审核人、禁止自审、仅
`main`）。`tools/vt_scan.py` 从该 environment 读取 `VT_API_KEY`，只接受
`tools/vt-allowlist.json` 中记录的引擎的检出，其他任何恶意或可疑判定都阻止发布。
判定前会先校验响应本身：`data.id` 必须等于本地 SHA-256、每个结果的类别必须已知、
逐类统计必须等于逐引擎计数；未知类别、统计不一致或畸形响应按失败处理，非检测类
（`undetected`、`harmless`、`timeout`、`confirmed-timeout`、`failure`、
`type-unsupported`）只记录、不阻断。发布流程与本地扫描命令见
`docs/development.zh-CN.md`。

## 文本策略

源码、脚本、工作流与英文文档为纯 ASCII。文件名包含 `.zh` 的中文文档允许 UTF-8，
但仍不允许 BOM、必须有末尾换行、不得有尾随空白。规则实现在 `tools/text_hygiene.py`，
由 CI 执行。
