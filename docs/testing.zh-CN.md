# 真机测试

单元测试针对替身覆盖了分类、状态日志、进程执行、切换、日志、自启与协调器，但用的是替身。它们证明不了两件事：`netsh` 能否在这台机器上真正禁用它的物理网卡，以及 Windows 重启之后这些网卡是否仍然保持禁用。这两问只能在有真实网卡的机器上回答。

请在一台可以还原的机器上执行：带快照的虚拟机，或者带还原点并且有本地控制台的物理机。测试者一旦失去网络，远程会话也会一起失去。

## 一次切换到底改了什么

断网会对每一块入选的网卡执行一次：

```
netsh interface set interface name="<连接名>" admin=disabled
```

结果是拿设备状态复核的，不看退出码。状态日志在任何网卡被触碰之前就已落盘。除此之外什么都不改：不动防火墙规则，不动 DNS，不动路由表。

恢复则是启用状态日志里记录的网卡，然后删除该文件。

启用一块网卡时先执行 netsh。被 netsh 拒绝，或观察窗内状态未变，切换器会改用
`pnputil /enable-device <PnP 设备 ID>` 针对设备节点重试，并重新读取设备状态。

## 用例顺序

TC-01 到 TC-04 与 TC-24 是只读的，顺序随意。TC-05 会让机器离线；TC-06 到 TC-09、TC-15、TC-17、TC-18、TC-19 都依赖它，应在 TC-05 之后、恢复网络之前执行。TC-20 从至少一块已禁用物理网卡且托盘已退出的状态开始。TC-21 需要在远程桌面会话中启动托盘，不会让机器离线。TC-22、TC-23 与 TC-27 验证开机自启，不碰网卡；TC-23 需要把可执行文件复制到 Program Files，TC-27 会创建并删除登录任务并需要注销登录。TC-25 会让 WMI 设备视图不可用，只能在一次性虚拟机或允许停止 WMI 服务的机器上执行；它并非只读，服务停止期间可能影响其他工具。TC-28 会从一个放着诱饵工具文件的目录启动托盘，并执行一次断网与恢复，因此会让机器离线，只能在本地控制台执行。TC-05 只能在本地控制台执行，或者在一台断网也无所谓的机器上执行。TC-26、TC-29 与 TC-30 会改动状态文件或目录安全设置，并非只读；只能在一次性虚拟机或可还原快照上执行。

## 用例

### TC-01 只分类，不碰任何东西

步骤：

1. 打开一个不提权的终端。
2. 执行 `dotnet run --project tools/NetDisc.Selftest -c Release -- --plan`。
3. 在命令前后各执行一次 `Get-NetAdapter | Format-Table Name, Status, AdminStatus`。

预期：

- 退出码 `0`，不弹提权提示，不弹 UAC。
- 计划里每块入选网卡标 `keep`，每块被排除的标 `skip` 并给出理由；`plan` 行末尾带 `observation=complete`。
- `Get-NetAdapter` 前后输出完全一致。
- `%PROGRAMDATA%\NetDiscTray` 下没有新增或改动的文件。

记录：计划里的网卡名称，以及数量是否与机器上物理网卡的数量一致。

### TC-02 不提权也能看状态与日志

步骤：

1. 执行 `dotnet run --project tools/NetDisc.Selftest -c Release -- --status`。
2. 若在 TC-05 之后仍有构建产物，再执行一次。

预期：退出码 `0`，不弹提示，输出说明状态日志是否存在、内容是什么，并附带 `observation=complete` 或 `observation=incomplete`。日志不存在不算错误。受保护数据目录特意给 Users 读取与执行权限，因此无需提权即可运行该检查；自检不创建、不改名、不删除任何文件。

### TC-03 全新配置下启动

步骤：

1. 若存在 `%PROGRAMDATA%\NetDiscTray\state.json`，先删除。
2. 运行发布出的可执行文件，同意提权提示。
3. 把鼠标悬停在托盘图标上，然后右键。

预期：

- 一秒内出现一个托盘图标：绿色圆底、白色对勾。
- 提示文字为 `NetDisc: connected, <N> adapters`，N 是已启用的物理网卡数。
- 菜单从上到下依次是：灰色不可点的状态行 `Status: connected (<N> adapters)`、`Disconnect`、一条分隔线、`Start with Windows`、`Open log folder`、`About`、`Exit`。
- `Disconnect` 处于可用状态。
- 日志中出现 `app.start`，随后是 `catalog.snapshot`，带 `adapters=` 与 `physical_enabled=`。

### TC-04 单实例

步骤：

1. 托盘已在运行时，再启动一次可执行文件。

预期：弹出提示 `NetDisc Tray is already running.`；第二个进程退出码为 `1`；第一个托盘图标不受影响；日志新增 `app.already_running`。

### TC-05 从菜单断网

这个用例会切断网络。不要通过远程桌面或任何远程会话执行。

步骤：

1. 记下当前 `Get-NetAdapter` 的状态。
2. 右键托盘图标，选择 `Disconnect`。
3. 等菜单重新变为可用。

预期：

- 点击后的瞬间：图标变成琥珀色三个点，状态行 `Status: disconnecting`，`Disconnect` 变灰。
- 几秒之内：图标变成红色圆底加一道白斜线，状态行 `Status: disconnected`，菜单项变成 `Reconnect`。
- 提示文字为 `NetDisc: disconnected`。
- Windows 显示无网络；浏览器请求失败。
- 日志中每块网卡各有一条 `adapter.switched`，随后是 `toggle.disconnected`（带 `adapters=<N>`），再是 `tray.toggle state=Disconnected outcome=Completed`。
- `%PROGRAMDATA%\NetDiscTray\state.json` 存在，内容包含 `version=1`、`mode=disconnected`、`updated_utc`，以及每块网卡一条记录，字段为 `pnp_device_id`、`interface_id`、`connection_name`、`was_enabled=true`。
- 不出现错误对话框。

记录：`adapters=` 的确切数字，以及消失的网卡名称。

这个数字只统计切换开始时处于启用状态的网卡。本来就已禁用的设备不是目标：它不应被再次禁用，也不应出现在状态日志里。

### TC-06 断网期间的网卡状态

步骤：

1. 断网状态下执行 `Get-NetAdapter | Format-Table Name, Status, AdminStatus`。

预期：每块入选网卡都显示 `Disabled` / `Disabled`。回环、隧道和虚拟网卡不受影响，保持 TC-05 之前的状态。`Get-NetAdapter` 是本地查询，断网仍可运行。

记录：逐块网卡的名称与状态，以及是否有任何虚拟网卡发生了变化。

### TC-07 从菜单恢复

步骤：

1. 右键托盘图标，选择 `Reconnect`。
2. 等菜单重新变为可用。
3. 打开一个浏览器标签页。

预期：

- 图标先变琥珀色，状态行 `Status: reconnecting`；随后图标回到绿色，状态行变回 `Status: connected (<N> adapters)`。
- 菜单项回到 `Disconnect`。
- 日志中每块网卡各有一条 `adapter.switched`，随后是 `toggle.reconnected`（带 `adapters=<N>`）。
- `state.json` 已被删除。
- 网络恢复。Wi-Fi 可能需要几秒才会重新关联到已保存的网络；有线网卡启用后立即恢复。
- 不出现错误对话框。

### TC-08 断网中杀进程，再启动

这是 fail-open 用例：进程在机器离线时死掉，不能把机器留在离线状态。

步骤：

1. 按 TC-05 断网。
2. 确认 `state.json` 存在，机器离线。
3. 让进程非正常退出，例如 `taskkill /IM NetDiscTray.exe /F`。
4. 确认机器仍离线，`state.json` 仍在。
5. 重新启动可执行文件。

预期：

- 日志出现 `toggle.recovering_on_start`（带 `adapters=<N>`），随后 `toggle.recovered_on_start`，再是 `app.recovery outcome=Completed`。
- 网卡在托盘图标出现之前就被启用，所以图标不会先显示断网再跳回来。
- `state.json` 被删除。
- 不做任何菜单操作，网络即恢复。

### TC-09 断网中重启计算机

Windows 会让被禁用的设备在重启后保持禁用。这个用例证明状态日志能跨过重启。

步骤：

1. 按 TC-05 断网。
2. 正常重启 Windows。
3. 登录后启动可执行文件。`Start with Windows` 已实现但尚未在真机验证（TC-23）；未启用时这一步是手动的。
4. 重启后再跑一遍 TC-05 与 TC-07，确认引擎在重启后仍然工作。

预期：与 TC-08 相同。网卡在启动对账时被启用，状态日志被删除，托盘显示已连接。

### TC-10 没有可禁用的网卡

步骤：

1. 在设备管理器里禁用全部物理网卡。
2. 启动托盘程序，选择 `Disconnect`。

预期：

- 不写状态日志。
- 状态行停在 `Status: connected (no adapters)`，不弹错误对话框。
- 日志中出现 `toggle.nothing_to_disable`。
- 在设备管理器里重新启用网卡后网络恢复。

### TC-11 损坏的状态日志会被隔离

步骤：

1. 按 TC-05 断网，或者先启动一次程序让目录被创建。
2. 停止程序。
3. 往 `%PROGRAMDATA%\NetDiscTray\state.json` 里写入一段不是 JSON 的纯文本。
4. 启动程序。

预期：

- 该文件被改名为 `state.json.corrupt-<时间戳>`。
- 程序正常启动，显示绿色图标，不启用任何网卡。
- 日志中出现 `state.quarantined`。

### TC-12 日志里没有个人数据

步骤：在 TC-05、TC-07 与 TC-24 之后，打开 `%PROGRAMDATA%\NetDiscTray\logs` 下最新的文件。

预期：每行由时间戳、级别、事件名与零个或多个以单个空格分隔的 `key=value` 字段组成。字段即各事件携带的内容：网卡数量、连接名、请求的状态、结果、退出码与细节字符串。分类理由出现在诊断报告里，不在日志里。不出现 MAC 地址、SSID、IP 地址、主机名、用户名或绝对路径。shell 启动失败记 `shell.open_failed`，`target` 字段只写目标类别（`log_folder` 或 `about_link`），不写路径。异常只记 `exception=<类型>` 与 `hresult=0x<十六进制>`，不写 `message=` 字段。字段名与值中的控制字符、CR、LF、TAB、空格、`=` 与引号一律替换为 `_`，连接名或其他字段内容因此无法注入字段或另起一行。

### TC-13 有些失败无法手工制造

下面这些路径由单元测试覆盖，列在这里是为了避免测试者把它们当成未测代码：

- 在触碰任何网卡前状态日志写不进去（`toggle.journal_write_failed`）；状态保持已连接，下一次请求重试断网。
- `netsh` 返回非零退出码，或返回后设备状态并未改变（`adapter.command_failed`、`adapter.state_not_observed`）。
- 连接名里含引号或控制字符（`adapter.rejected`、`toggle.disable_rejected`）。
- `netsh` 调用挂起超过超时（`adapter.timeout`）。
- 一块网卡已经禁用之后切换失败，随后回滚（`toggle.rollback_started`、`toggle.rollback_completed` 或 `toggle.rollback_incomplete`）。
- 启动时准备受保护目录或打开日志遇到意外失败：进程弹出启动失败对话框（`--autostart` 时不弹），以退出码 `2` 结束，而不是静默崩溃。
- 协调器释放后发出的切换请求或观测，以及在途切换期间释放：在途切换正常完成，之后的请求返回 `Busy`，不抛出 `ObjectDisposedException`。
- 创建或删除后回读与请求定义不符的计划任务（`autostart.enable_unverified`、`autostart.disable_unverified`、`autostart.cleanup_failed`）：任务会被删除并确认，或报告失败，而不是留下一个未经核实的任务。
- 同时灌满两条管道、或在截止时间后仍由后代进程占住管道的子进程：每条流最多保留 4,096 个字符，调用在 2 秒终止排空窗口后返回 `TimedOut`，且不产生未观察的任务异常。
- 与释放并发的日志写入、失败的写入，或抛异常的字段格式化器：写入被跳过或吞掉，字段记为 `<unformattable>`，事件本身不丢失。

不要通过改注册表或驱动状态去刻意制造这些情况。

### TC-14 已禁用的网卡不是目标

步骤：

1. 在设备管理器里禁用一块物理网卡，其余保持启用。
2. 选择 `Disconnect`。
3. 检查 `state.json` 与日志。
4. 选择 `Reconnect`。

预期：

- `adapters=` 等于切换时处于启用状态的网卡数，而不是总数。
- 状态日志里每块被本次操作禁用的网卡一条记录，那块本来就已禁用的没有记录。
- 恢复之后，那块本来已禁用的网卡仍然是禁用状态：工具只还原自己改过的东西。
- 断网后的状态行不把那块本来已禁用的网卡计入数量。

### TC-15 状态日志不存在时，恢复什么也不做

这是 `SECURITY.md` 承诺的依据：工具永远不会启用一块自己没有记录的网卡。

步骤：

1. 按 TC-05 断网。
2. 从菜单退出程序。
3. 删除 `%PROGRAMDATA%\NetDiscTray\state.json`。
4. 重新启动程序，选择 `Reconnect`。

预期：

- 弹出对话框，说明没有找到上次断网的记录，因此没有改动任何东西。
- 网卡保持禁用，网络保持断开。
- 状态行与图标停留在 faulted 状态。
- 日志出现 `toggle.journal_missing_on_reconnect`，其后没有任何 `adapter.command`。
- 不创建新的状态日志。

恢复方式：在设备管理器里启用网卡，或用
`netsh interface set interface name="<连接名>" admin=enabled`。

### TC-16 双击发出的是同一个请求

步骤：

1. 启动程序，确认菜单项是 `Disconnect`。
2. 关掉菜单，双击托盘图标。
3. 图标变成琥珀色时，再双击一次。
4. 状态稳定后，再双击一次以恢复。

预期：

- 第 2 步产生与 TC-05 相同的序列：图标先琥珀后变红、状态日志写入、日志出现
  `tray.toggle state=Disconnected outcome=Completed`，每块网卡各一条 `adapter.command`。
- 第 3 步不产生任何额外动作：没有第二条 `adapter.command`，没有第二个 `tray.toggle`，
  不弹错误对话框。
- 第 4 步与 TC-07 一致，结束后状态日志被删除。
- 失败对话框打开期间双击，不会在对话框背后启动新的切换。

### TC-17 在工具之外启用的网卡会让托盘回到已连接

步骤：

1. 按 TC-05 断网，用 `Get-NetAdapter` 确认网卡已被禁用。
2. 在设备管理器里启用其中一块。不要碰托盘。
3. 最多等 30 秒。

预期：

- 若断网时禁用了不止一块，只启用一块时图标保持红色、状态日志仍在磁盘上：记录依然
  描述着这台机器，因为还有一块目标处于禁用状态。
- 最后一块被记录的网卡也启用后，图标变绿、菜单项变回 `Disconnect`，无需重启。
- `state.json` 被删除，日志出现 `toggle.observed_restored adapters=N`。
- 刷新不会写 `adapter.command`：它只读设备状态，从不运行 `netsh`。

记录：变化用了多久出现，是由地址事件触发的，还是只在下一次 30 秒轮询时才出现。

### TC-18 刷新绝不启用任何东西

步骤：

1. 按 TC-05 断网，确认网卡已被禁用。
2. 托盘仍在运行时，手动删除 `state.json`。
3. 最多等 30 秒。

预期：

- 图标保持红色，菜单项仍是 `Reconnect`。日志缺失不构成任何证据，刷新保持原状态。
- 不写 `adapter.command`，也不会有网卡被启用。
- 此时点 `Reconnect` 会按 TC-15 报 `JournalMissing`：显式路径与刷新给出同一个答案，
  工具不猜。

记录：图标状态，以及是否出现过 `adapter.command`。

### TC-19 切换进行中无法退出

步骤：

1. 机器在线时右键托盘图标，确认 `Exit` 可用。
2. 关掉菜单，点 `Disconnect`，图标变琥珀色时再次打开菜单。
3. 等状态稳定后再打开一次菜单。

预期：

- 第 2 步：切换进行中 `Exit` 是灰的。
- 第 3 步：无论切换成功还是弹出失败对话框，`Exit` 都恢复可用。
- 除非切换开始时已有排队的点击，日志不应出现 `app.exit_blocked`。

记录：成功切换与失败切换之后 `Exit` 是否都恢复可用。

### TC-20 强制重置启用全部已禁用的物理网卡

步骤：

1. 从至少一块物理网卡已被禁用的状态开始，例如执行 TC-05 之后。
2. 从菜单退出托盘。
3. 在提权终端执行 `NetDiscTray.exe --force-enable-all`。
4. 查看 `%ERRORLEVEL%`，然后重新启动托盘。

预期：

- 全部已禁用的入选网卡都复核为已启用时退出码 0，否则为 1。
- `Get-NetAdapter -Physical` 显示网卡已启用；被排除的虚拟网卡保持原状态。
- `state.json` 被删除，托盘启动后显示 `Status: connected (N adapters)`。
- 日志出现 `toggle.force_enable_started`、`toggle.force_enabled` 与
  `app.force_enable_all state=Connected outcome=Completed`。
- 若 `netsh` 拒绝了启用命令，日志依次出现 `adapter.enable_fallback`、
  `adapter.fallback_command` 与 `adapter.switched`。
- 托盘仍在运行时执行，会弹出提示要求先退出托盘，退出码 1，并记录
  `app.already_running`。

记录：退出码、执行前后网卡状态，以及是否出现过 `adapter.enable_fallback`。

### TC-21 远程桌面会话中拒绝断网

步骤：

1. 通过远程桌面连接到该机器并登录。
2. 在会话中启动托盘，确认 `Status: connected`。
3. 点击 `Disconnect`（或双击图标）。
4. 退出托盘并以 `NetDiscTray.exe --allow-remote` 启动，仅在需要验证覆盖开关时继续。

预期：

- 第 3 步：弹出对话框，说明远程桌面会话中禁用断网且没有改动任何东西；图标保持绿色，
  菜单仍显示 `Disconnect`。
- `Get-NetAdapter -Physical` 无变化，日志不出现 `adapter.command`，不生成
  `state.json`。
- 日志出现 `toggle.remote_session_blocked`，`app.start` 带
  `remote_session=true allow_remote=false`。
- 以 `--allow-remote` 重启后，`app.start` 带 `remote_session=true allow_remote=true`，
  断网可正常执行。

记录：对话框中的结果、是否有网卡状态变化，以及 `app.start` 的字段值。

### TC-22 Program Files 之外的可执行文件被拒绝开机自启

步骤：

1. 从 Program Files 之外的位置启动托盘，例如 `artifacts\` 下的构建产物。
2. 右键托盘图标，点击 `Start with Windows`。

预期：

- 弹出对话框，说明登录计划任务以当前用户身份、以该账户可用的最高权限运行，而不是
  SYSTEM，且可执行文件必须在 Program Files 内。
- `schtasks /Query /TN NetDiscTray` 退出码非零：没有创建任务。
- 日志出现 `autostart.path_rejected reason=outside_program_files`、
  `tray.autostart enabled=true outcome=PathRejected`，不出现 `autostart.enabled`。
- 菜单项保持未勾选。

记录：对话框文字与 `autostart.path_rejected` 行。

### TC-23 开机自启任务的注册与删除

步骤：

1. 把发布的 `NetDiscTray.exe` 复制到 `%ProgramFiles%\NetDiscTray\`，从该位置以管理员身份启动。
2. 点击 `Start with Windows`，确认随后菜单项被勾选。
3. 在提权终端执行 `Get-ScheduledTask -TaskName NetDiscTray | Format-List Principal, Triggers, Actions, Settings`（或 `schtasks /Query /TN NetDiscTray /XML`）查看任务定义。
4. 注销并重新登录，确认托盘出现且没有弹窗。
5. 再次点击 `Start with Windows` 取消勾选。
6. 再执行一次 `schtasks /Query /TN NetDiscTray`。
7. 可选的冲突检查：创建一个同名但定义不同的任务（`schtasks /Create /TN NetDiscTray /TR "notepad.exe" /SC ONLOGON /F`），点击 `Start with Windows`，随后删除该任务（`schtasks /Delete /TN NetDiscTray /F`）。

预期：

- 第 2 步：日志出现 `autostart.enabled task=NetDiscTray` 与
  `tray.autostart enabled=true outcome=Completed`；`%PROGRAMDATA%\NetDiscTray` 下
  不留 `autostart-task.xml` 或任何任务定义文件。
- 第 3 步：登录触发器启用，主体 `UserId` 是 SID（`S-1-5-...`），`RunLevel` 为
  `HighestAvailable`、`LogonType` 为 `InteractiveToken`、`ExecutionTimeLimit`
  为 `PT0S`、`MultipleInstances` 为 `IgnoreNew`，只有一个动作（路径为 Program
  Files 中的可执行文件，参数为 `--autostart`）与一个触发器；定义中不出现用户名。
- 第 4 步：托盘静默启动（日志有 `app.start`，没有“已在运行”对话框）。
- 第 5 步：`autostart.disabled task=NetDiscTray`；第 6 步退出码非零。
- 第 7 步：弹出失败对话框，日志出现 `autostart.task_conflict`，原有同名任务保持
  不变（未被覆盖），不出现 `autostart.enabled`。
- 变更进行中，`Start with Windows` 与 `Exit` 都是灰的。

记录：主体、动作与触发器行、登录是否启动了托盘、每次点击后的勾选状态，以及第 7 步
的冲突结果。

### TC-24 About 对话框

步骤：

1. 右键托盘图标，选择 `About`。
2. 查看版本行，点击 GitHub 链接。
3. 点击 `OK` 关闭对话框。

预期：

- 标题为 `About NetDisc Tray` 的对话框显示 `NetDisc Tray`、`Version <文本>` 行与链接
  `https://github.com/ProgrammerMAX114514/netdisc-tray`。
- `<文本>` 与 `Directory.Build.props` 中的 `<Version>` 一致（例如 `0.1.0-beta`）；
  工作区有未提交改动时，本地构建显示 `0.1.0-beta-dirty`。
- 点击链接用默认浏览器打开仓库；shell 无法打开时日志出现 `shell.open_failed`。
- 网卡、状态日志与状态文件均不改变。

记录：版本行的确切文字，以及链接是否成功打开。

### TC-25 设备视图不可用时失败关闭并保留状态日志

仅在一次性虚拟机或允许停止 WMI 服务的机器上执行本用例；停止 WMI 可能影响其他工具。使用本地控制台。先验证已连接状态下的查询失败显示，再验证加载状态日志后的断开显示与失败关闭路径。

步骤：

1. 在机器已连接且没有状态日志时启动托盘。在提权终端停止 WMI 服务，例如 `Stop-Service Winmgmt -Force`，或用其他方式让 `Win32_NetworkAdapter` 查询失败。
2. 等待最多 30 秒让轮询刷新，然后查看托盘图标与菜单。运行自检的 `--status` 与 `--plan`。
3. 恢复 WMI（`Start-Service Winmgmt`），等待下一次轮询，托盘回到绿色已连接显示。
4. 点击 `Disconnect`，确认网卡已禁用且 `%PROGRAMDATA%\NetDiscTray\state.json` 存在。保持托盘运行。
5. 再次停止 WMI 服务。
6. 等待最多 30 秒让轮询刷新，然后查看托盘图标、菜单与自检的 `--status` / `--plan`。
7. WMI 仍不可用时，在托盘点击 `Reconnect`。
8. 退出托盘，在 WMI 仍不可用时从提权终端运行 `NetDiscTray.exe --force-enable-all`。
9. 恢复 WMI（`Start-Service Winmgmt`），重新启动托盘并让启动对账执行（或点击 `Reconnect`）。

预期：

- 第 2 步：托盘显示灰色感叹号图标、`Status: adapter query failed` 与 `NetDisc: adapter query failed`，不显示绿色已连接。日志出现 `catalog.wmi_failed`；此时还没有状态日志可供对账，`toggle.observation_incomplete` 尚不出现，从第 6 步加载状态日志后才开始出现。`state.json` 仍不存在。自检退出码 0，`--status` 输出 `state=connected journal=missing observation=incomplete`，`--plan` 带 `observation=incomplete`，两者都不改动任何文件。
- 第 4 步：`state.json` 存在且网卡已禁用。
- 第 6 步：加载的状态日志仍描述已禁用的网卡，因此托盘保持断开显示——红色图标、`Status: disconnected`、提示 `NetDisc: disconnected`——不会把查询失败显示覆盖上去；该显示只属于已连接状态。日志出现 `catalog.wmi_failed`，且此时已有状态日志，出现 `toggle.observation_incomplete`、不出现 `toggle.observed_restored`；`state.json` 仍存在，网卡仍禁用。自检退出码 0，`--status` 输出 `state=disconnected journal=loaded observation=incomplete`，`--plan` 带 `observation=incomplete`，两者都不改动任何文件。
- 第 7 步：弹出失败对话框，状态为 `Faulted`，日志出现 `adapter.observation_incomplete`、不出现 `toggle.reconnected`，状态日志保留，网卡仍禁用。
- 第 8 步：`--force-enable-all` 退出码非零，日志出现 `toggle.observation_incomplete`，保留 `state.json`，网卡仍禁用。
- 第 9 步：WMI 恢复后日志被恢复（启动对账日志出现 `toggle.recovered_on_start` 与 `app.recovery`，或 `Reconnect` 日志出现 `toggle.reconnected`），状态日志被删除，网卡重新启用。

记录：第 2 步与第 6 步的托盘状态文字与图标、自检输出的确切行、`--force-enable-all` 的退出码、每一步之后状态日志是否仍在，以及网卡何时恢复。

### TC-26 被篡改、空条目与旧状态日志被安全隔离或迁移

仅在一次性虚拟机或可还原快照上执行。该用例会修改 `%PROGRAMDATA%\NetDiscTray` 与
`%LOCALAPPDATA%\NetDiscTray` 下的状态文件。

步骤：

1. 在全新快照上以管理员身份启动一次托盘后退出。保存一份由 TC-05 产生的有效状态日志副本，供第 3 步使用。
2. 用不是 JSON 的纯文本覆盖 `%PROGRAMDATA%\NetDiscTray\state.json`，启动托盘；再用 `entries: []` 和一条 `interface_id` 为 `{}` 的记录分别重复。每次尝试后退出托盘。
3. 停止托盘，删除 `%PROGRAMDATA%\NetDiscTray\state.json`，把保存的有效日志复制到 `%LOCALAPPDATA%\NetDiscTray\state.json`，启动托盘。
4. 停止托盘，删除受保护状态日志，把不是 JSON 的纯文本写入 `%LOCALAPPDATA%\NetDiscTray\state.json`，启动托盘。
5. 检查 `%LOCALAPPDATA%\NetDiscTray\logs` 与 `%PROGRAMDATA%\NetDiscTray`。

预期：

- 第 2 步：托盘不崩溃地启动，显示与机器状态相符的已连接或已恢复状态；每个非法文件都在受保护目录改名为 `state.json.corrupt-<时间戳>`；日志出现 `state.quarantined`，带 `reason=invalid_json`（或 `empty_entries`、`invalid_entry`）；隔离过程不触碰任何网卡。
- 第 3 步：`%PROGRAMDATA%\NetDiscTray\state.json` 含相同记录并可回读为 `journal=loaded`；旧文件消失；受保护目录下出现备份 `legacy\state.json.<时间戳>.bak` 与对应 `.sha256` 文件，`.sha256` 中的 SHA-256 与备份及原始副本都一致；日志有 `state.legacy_migrated` 与 `entries=` 计数。随后按常规执行启动恢复。
- 第 4 步：非法旧文件在旧目录改名为 `%LOCALAPPDATA%\NetDiscTray\state.json.legacy-invalid-<时间戳>`；不会由它创建受保护 `state.json`；日志出现 `state.legacy_invalid` 与 `reason=invalid_json`；托盘以已连接状态启动，不触碰任何网卡。
- 第 5 步：旧日志仍留在 `%LOCALAPPDATA%\NetDiscTray\logs`，不会被复制到 `%PROGRAMDATA%\NetDiscTray`。

记录：每个隔离文件的名字与原因、备份校验和是否匹配、迁移日志行，以及每次启动后的托盘状态。

### TC-27 开机自启通过 COM 注册且不写任务文件

TC-23 覆盖登录任务的菜单行为；本用例覆盖其背后的注册保证：任务只存在于任务计划程序中，任何位置都不写任务定义文件，创建使用 `TASK_CREATE`、绝不覆盖同名任务，每次变更后都回读定义，删除只删具备预期形状的任务。请在允许改动登录任务的机器上执行；该用例需要注销并重新登录。

步骤：

1. 在全新快照上确认 `schtasks /Query /TN NetDiscTray` 退出码非零。把发布的 `NetDiscTray.exe` 复制到 `%ProgramFiles%\NetDiscTray\`，从该位置以管理员身份启动。
2. 列出 `%PROGRAMDATA%\NetDiscTray`、`%LOCALAPPDATA%\NetDiscTray`（若存在）与 `%ProgramFiles%\NetDiscTray` 下的文件，并统计其中的 `*.xml` 文件。旧版本生成任务文件的位置是 `%LOCALAPPDATA%\NetDiscTray\autostart-task.xml`。
3. 点击 `Start with Windows`，等待勾选与日志行出现。再次列出这三个目录。
4. 在提权终端查看任务：`Get-ScheduledTask -TaskName NetDiscTray | Format-List Principal, Triggers, Actions, Settings`（或 `schtasks /Query /TN NetDiscTray /XML`）。
5. 注销并重新登录。
6. 再次点击 `Start with Windows` 取消勾选，然后执行 `schtasks /Query /TN NetDiscTray`。
7. 菜单项此时未勾选，创建一个同名但无关的任务：`schtasks /Create /TN NetDiscTray /TR "notepad.exe" /SC ONLOGON /F`。在托盘点击 `Start with Windows`（重新读取任务之前菜单仍显示未勾选），等待结果。
8. 重启托盘，让菜单重新读取任务——此时因存在同名任务而显示勾选。点击 `Start with Windows` 并等待结果。最后用 `schtasks /Delete /TN NetDiscTray /F` 清理。

预期：

- 第 3 步：日志出现 `autostart.enabled task=NetDiscTray` 与 `tray.autostart enabled=true outcome=Completed`；任务定义与 TC-23 第 3 步所列形状一致（主体为 SID、`HighestAvailable`、`InteractiveToken`、一个启用的登录触发器、一个带 `--autostart` 的动作、`PT0S`、`IgnoreNew`）。变更前后，三个目录下都不出现 `autostart-task.xml`、新的 `.xml` 文件或其他任务定义文件：定义只存在于任务计划程序中。
- 第 5 步：托盘由登录任务启动，没有 UAC 提示，也没有“已在运行”对话框；日志新增 `app.start`。
- 第 6 步：日志出现 `autostart.disabled task=NetDiscTray`；`schtasks /Query` 退出码非零，说明回读确认任务已消失。
- 第 7 步：弹出失败对话框，说明已存在另一个名为 `NetDiscTray` 的任务；日志出现 `autostart.task_conflict task=NetDiscTray`、`tray.autostart enabled=true outcome=CommandFailed detail=task_conflict` 与 `tray.autostart_failed`，不出现 `autostart.enabled`。无关任务保持原样（`schtasks /Query /TN NetDiscTray /FO LIST /V` 仍运行 `notepad.exe`）；对话框关闭后菜单项重新读取任务并显示勾选，因为存在同名任务，尽管应用并不拥有它。
- 第 8 步：再次弹出失败对话框；日志出现 `autostart.task_conflict task=NetDiscTray` 与 `tray.autostart enabled=false outcome=CommandFailed detail=task_conflict`；不出现 `autostart.disabled`；无关任务仍在且未变。

记录：第 3 步前后的文件清单、第 4 步的任务定义、第 3、6、7、8 步的日志行，以及无关任务在两个方向上是否都完好。

### TC-28 工作目录中的诱饵工具无法劫持切换

切换工具以 `%SystemRoot%\System32` 下的绝对路径启动，并以该目录作为工作目录；放在托盘启动时所在目录里的 `netsh.exe` 或 `pnputil.exe` 必须被忽略。仅在一次性虚拟机或可还原快照上、从本地控制台执行本用例：它会让机器断网。

步骤：

1. 创建 `C:\Temp\cwd-decoy`，在其中放入两个名为 `netsh.exe` 与 `pnputil.exe` 的纯文本文件，例如 `Set-Content C:\Temp\cwd-decoy\netsh.exe 'decoy'`，`pnputil.exe` 同理。记录它们的内容与 SHA-256 哈希。
2. 在提权终端以该目录为工作目录启动托盘，例如 `Start-Process -FilePath "C:\Program Files\NetDiscTray\NetDiscTray.exe" -WorkingDirectory C:\Temp\cwd-decoy`。
3. 确认菜单显示 `Disconnect`。点击 `Disconnect`，等菜单稳定，确认网卡已被禁用。
4. 点击 `Reconnect`，等菜单稳定，确认网络恢复。
5. 检查日志与诱饵目录。

预期：

- 第 3、4 步与 TC-05、TC-07 完全一致：真实网卡被禁用并重新启用，每块网卡出现 `adapter.command` 与 `adapter.switched`，随后是 `toggle.disconnected` 与 `toggle.reconnected`，不弹错误对话框。
- 诱饵从未被执行：没有 `adapter.command_failed`，没有失败对话框，也没有“不是有效的 Win32 应用程序”错误。若切换使用了任一诱饵，由于诱饵不是有效可执行文件，切换会以 `adapter.command_failed` 失败；切换成功因此证明工具来自 `%SystemRoot%\System32`。
- 两个诱饵文件保持原样（内容与哈希不变），旁边没有新文件出现。
- 若第 4 步发生了向 `pnputil` 的启用回退（日志出现 `adapter.enable_fallback`），它同样因相同原因使用的是系统工具并成功。

记录：两次切换的日志行、是否出现 `adapter.command_failed`、`adapter.enable_fallback` 或失败对话框，以及前后诱饵文件的哈希。

### TC-29 受保护数据目录校验与预置/放宽目录被拒绝

仅在一次性虚拟机或可还原快照上执行；该用例会改动目录所有者、DACL 与联接。除特别说明外使用提权终端。

步骤：

1. 在全新快照上确认 `%PROGRAMDATA%\NetDiscTray` 不存在。以管理员身份启动托盘后退出。
2. 执行 `Get-Acl "%PROGRAMDATA%\NetDiscTray" | Format-List Owner, Sddl` 与 `icacls "%PROGRAMDATA%\NetDiscTray"`；对 `logs` 子目录重复。
3. 在不提权的终端运行 `dotnet run --project tools/NetDisc.Selftest -c Release -- --status`。
4. 若托盘在运行先退出；把 `%PROGRAMDATA%\NetDiscTray` 改名为 `%PROGRAMDATA%\NetDiscTray.good`，创建普通目录 `C:\Temp\decoy`，并用 `mklink /J "%PROGRAMDATA%\NetDiscTray" C:\Temp\decoy` 创建联接。启动托盘。随后删除联接并恢复原目录。
5. 用默认所有者/ACL 创建 `%PROGRAMDATA%\NetDiscTray`（例如从不提权终端创建，或执行 `icacls "%PROGRAMDATA%\NetDiscTray" /grant *S-1-5-32-545:(OI)(CI)M`），然后启动托盘。之后还原快照。
6. 重复第 4 步，但以 `--autostart`（登录任务传入的参数）启动可执行文件。之后删除联接并恢复原目录。

预期：

- 第 2 步：两个目录都存在；所有者为 `BUILTIN\Administrators` 或 `NT AUTHORITY\SYSTEM`；SDDL 含受保护 DACL（`D:P`），仅 SYSTEM 与 Administrators 完全控制、Users 读取与执行（`0x1200a9`），并带标签 `S:(ML;OICI;NW;;;HI)`；不存在额外允许或拒绝规则。
- 第 3 步：退出码 `0`，不弹提权提示；输出行读取状态日志并带 `observation=`；受保护目录内没有文件改动。
- 第 4 步：弹出错误对话框说明数据目录不安全，并给出 `reparse_point`；进程退出码 `2`；`C:\Temp\decoy` 未被改动；不写日志或状态日志；不会在 `%LOCALAPPDATA%\NetDiscTray` 下生成回退目录。
- 第 5 步：拒绝启动并给出失败的所有者或 ACL 检查项（`owner_not_protected`、`dacl_rights`、`dacl_rule_count` 等）；不接管目录、不修复其 ACL，进程退出码 `2`。
- 第 6 步：进程退出码 `2`，不弹任何对话框；拒绝静默发生，不出现托盘图标，也不写日志或状态日志。

记录：各目录的所有者与 SDDL、自检输出、每个否定用例的错误细节与退出码，并确认目录与诱饵目录未被改动。

### TC-30 驱动更新后分类器排除的网卡仍被恢复

仅在一次性虚拟机或可还原快照上执行。使用提权终端。

步骤：

1. 启动托盘，点击 `Disconnect`，确认状态日志记录了网卡。退出托盘。
2. 在不改变网卡 PnP 设备 ID 的前提下，修改其驱动描述，使实时分类表现在排除它（例如使用描述中含 `Virtual` 等虚拟网卡标记的测试驱动）。记录 PnP 设备 ID 是否保持不变。
3. 启动托盘，让启动对账执行。
4. 保持托盘运行重复第 1-2 步，然后点击 `Reconnect`（而不是重启）。
5. 若驱动更换同时改变了 PnP 设备 ID，再重复一次并观察拒绝路径。

预期：

- 第 3 步：即使分类器现在排除该网卡，启动恢复仍启用状态日志记录的网卡；状态日志被删除；日志出现 `toggle.recovered_on_start` 与 `adapter.switched`；托盘显示已连接。
- 第 4 步：`Reconnect` 行为相同；日志出现 `toggle.reconnected`；状态日志被删除；托盘显示已连接。
- 切换日志行报告实时快照的连接名，而不是状态日志中保存的名字；`netsh` 命令使用该实时名字，回退使用实时 PnP ID。
- 第 5 步（PnP 改变）：恢复拒绝并进入 `Faulted`、`detail=pnp_mismatch`，日志出现 `toggle.restore_pnp_mismatch`，保留状态日志，不启用不匹配的设备。

记录：网卡是否恢复、日志行（含 `adapter.command` 的连接名）、状态日志是否仍在，以及 PnP 改变用例的结果。

## 托盘不可用时如何恢复

如果托盘用不了，用提权终端按 `Get-NetAdapter` 显示的连接名逐块启用：

```
netsh interface set interface name="<连接名>" admin=enabled
```

设备管理器也可以：右键网卡，选择“启用设备”。启用一块本工具从未碰过的网卡无害；下一次成功启动时状态日志会被清除。

如果失败的切换弹出“至少一块网卡保持了新状态”的对话框，说明状态日志按设计仍留在磁盘上：再次启动程序，启动对账会启用日志里记录的那些网卡。不要为了让对话框消失而删掉 `state.json`。

## 反馈什么

每个用例给出：通过或失败、状态行与菜单项的确切文字、网卡数量、上面点名的那几行日志。每种状态的托盘图标截图比文字描述更有用。若某个用例失败，请保留 `state.json` 与日志文件，它们是工具当时认为自己正在做什么的唯一证据。
