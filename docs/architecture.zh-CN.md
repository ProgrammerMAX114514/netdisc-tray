# 架构

## 分层

```
NetDisc.App（WinForms，requireAdministrator）
    托盘图标、菜单、单实例守卫、计划任务注册
        |
        v
NetDisc.Core（不引用 WinForms）
    Adapters    AdapterFacts、AdapterClassifier、WindowsAdapterCatalog
    Switching   NetshCommand、ProcessRunner、NetshAdapterSwitcher（下一个变更）
    State       ToggleCoordinator、ModeState（下一个变更）
    Journal     StateDocument、StateJournal（下一个变更）
    Logging     IAppLog、FileAppLog
    Diagnostics SelfTestRunner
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

## 切换流程（待实现）

1. 枚举网卡，取分类为物理的集合，并记录当前启用状态。
2. 在触碰任何网卡之前写入状态日志并落盘。
3. 逐卡处理：断开时以太网在前、Wi-Fi 在后；恢复时 Wi-Fi 在前、以太网在后。
4. 执行 `netsh interface set interface name=<名称> admin=disabled|enabled`，
   使用参数数组而非拼接命令行；等待时带超时，随后以实际状态复核，不只信退出码。
5. 任一步失败则回滚已改动的网卡；回滚也失败则进入 `Faulted`，保留日志待下次
   启动处理。

失败分类：`AccessDenied`、`AdapterMissing`、`DriverRejected`、`Timeout`、
`VerificationFailed`。不解析 netsh 的本地化输出，只看退出码与观测到的状态。

## 状态日志（待实现）

位置：`%LOCALAPPDATA%\NetDiscTray\state.json`。

```json
{
  "schema_version": 1,
  "mode": "Disconnected",
  "phase": "Completed",
  "updated_utc": "2026-12-05T11:22:33.123Z",
  "adapters": [
    {
      "pnp_device_id": "PCI\\VEN_8086&DEV_15B8",
      "connection_name": "Ethernet",
      "was_enabled": true,
      "disabled_by_us": true,
      "verified": true
    }
  ]
}
```

不存 MAC、SSID、IP 与用户名。写入是原子的：同目录临时文件、`FileOptions.WriteThrough`
刷盘、再重命名覆盖目标。

恢复策略为 fail-open。设备禁用状态会被操作系统跨重启保留，因此一个没有运行的
工具不能把机器留在离线状态：启动时把日志中「由我们禁用」的网卡全部启用，并删除
日志文件。取舍很明确——主动断网不会跨越崩溃或重启。

## 路径

| 用途 | 路径 |
| --- | --- |
| 状态 | `%LOCALAPPDATA%\NetDiscTray\state.json` |
| 日志 | `%LOCALAPPDATA%\NetDiscTray\logs\netdisc-yyyyMMdd.log`；当日文件超过 1 MiB 后另有 `netdisc-yyyyMMdd.1.log` |
| 安装 | `%ProgramFiles%\NetDiscTray` |

安装路径固定，是因为「以最高权限运行」的计划任务不能指向用户可写目录。

## 线程模型

UI 线程独占托盘图标。切换逻辑在单一闸门之后执行，双击、菜单命令与定时器不会
并发；被拒绝的请求立即返回 `Busy`，不排队。状态由日志与观测结果推导，不盲目缓存。

## 文本策略

源码、脚本、工作流与英文文档为纯 ASCII。文件名包含 `.zh` 的中文文档允许 UTF-8，
但仍不允许 BOM、必须有末尾换行、不得有尾随空白。规则实现在 `tools/text_hygiene.py`，
由 CI 执行。
