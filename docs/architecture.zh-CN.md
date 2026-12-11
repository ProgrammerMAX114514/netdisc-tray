# 架构

## 分层

```
NetDisc.App（WinForms，requireAdministrator）
    托盘图标、菜单、单实例守卫、启动对账
        |
        v
NetDisc.Core（不引用 WinForms）
    Adapters    AdapterFacts、AdapterClassification、AdapterClassifier、
                AdapterSnapshot、WindowsAdapterCatalog
    Processes   ProcessRunner
    State       StateDocument、StateJournal
    Switching   SwitchTarget、SwitchResult、NetshAdapterSwitcher、
                ToggleState、ToggleCoordinator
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

## 切换流程

1. 枚举网卡，取分类为物理且当前启用的集合，按枚举顺序处理。
2. 在触碰任何网卡之前写入状态日志并落盘。写不进去就中止——此时机器仍在线。
3. 逐卡处理：先按 PnP 设备 ID 重新解析（失败则退到接口 ID），再以参数数组执行
   `netsh interface set interface name=<名称> admin=disabled|enabled`。命令超时 20 秒，
   随后以最长 10 秒的观察窗口复核实际状态，不只信退出码。
4. 连接名为空、含控制字符或含引号的，在任何进程启动之前直接拒绝。
5. 任一步失败则回滚已改动的网卡，且回滚不受调用方取消影响；回滚也失败则进入
   `Faulted`，保留日志待下次启动处理。

结果分类：`Succeeded`、`AlreadyInDesiredState`、`AdapterNotFound`、`NameRejected`、
`StateNotObserved`、`TimedOut`、`CommandFailed`。不解析 netsh 的本地化输出，只看
退出码与观测到的状态。

## 状态日志

位置：`%LOCALAPPDATA%\NetDiscTray\state.json`。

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

不存 MAC、SSID、IP、主机名与用户名。写入是原子的：同目录 `.tmp` 文件先写、
`Flush(flushToDisk)` 刷盘、再重命名覆盖目标。无法解析、或 `version` 不是当前值的
文件会被改名为 `state.json.corrupt-<时间戳>`，以免每次启动都被同一份文件阻断。

恢复策略为 fail-open。设备禁用状态会被操作系统跨重启保留，因此一个没有运行的
工具不能把机器留在离线状态：启动时把日志中 `was_enabled` 为 true 的网卡重新启用，
并删除日志。没有日志时不动任何网卡，这样用户在本工具之外主动禁用的网卡不会被
误启用。取舍很明确——断网不会跨越重启。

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
