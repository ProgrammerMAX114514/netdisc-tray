# netdisc-tray

Windows 系统托盘常驻的断网工具：禁用全部物理网络适配器实现断网，恢复时只启用
本次被它禁用的适配器。

双击托盘图标切换，右键唤出菜单。

当前状态：托盘外壳、网卡分类与只读诊断已完成，切换逻辑在下一个变更中实现；
计划见 `docs/architecture.zh-CN.md`。

## 行为说明

- 范围：全部物理网卡（Wi-Fi、以太网、USB）。Hyper-V、VMware、VirtualBox、
  VPN 客户端、容器运行时、Npcap、蓝牙 PAN 等虚拟适配器一律排除。
- 语义：禁用适配器等价拔网线。Wi-Fi 恢复时需重新关联，通常需要数秒。
- 恢复：在动第一块网卡之前先记录本次禁用的网卡；进程被结束后，下次启动会
  自动启用它们。断网是运行期模式，不是持久配置。
- 权限：禁用适配器需要管理员权限，因此程序启动时申请一次提权。
- 远程会话：断网会切断远程桌面连接，因此默认拒绝执行，需显式允许。

## 系统要求

- Windows 10 或 Windows 11，x64。
- 管理员权限。
- 使用发布的单文件版本时无需安装 .NET 运行时。

## 构建与测试

```
dotnet restore NetDisc.slnx
dotnet build NetDisc.slnx -c Release --no-restore
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes
python tools/text_hygiene.py
```

SDK 版本由 `global.json` 固定，版本不符时构建直接失败，不会静默换用其它版本。

## 目录结构

- `src/NetDisc.Core`：网卡模型、分类、切换、状态日志、日志与诊断，不依赖
  WinForms。
- `src/NetDisc.App`：托盘宿主、图标绘制、菜单、计划任务注册。
- `tests/NetDisc.Core.Tests`：纯逻辑单元测试。
- `tools/NetDisc.Selftest`：只读诊断工具，可在 CI 运行器上安全执行。
- `docs/`：架构、开发与运维说明，英文版与 `.zh-CN.md` 中文版并列。

## 诊断

```
dotnet run --project tools/NetDisc.Selftest -- --json artifacts/selftest.json
```

退出码：`0` 成功；`2` 枚举失败；`3` 要求存在物理网卡但未找到；`4` 未预期异常。
该工具不会改变任何网络状态。

## 仓库规则

首次提交前请阅读 `CONTRIBUTING.md`。所有变更走 PR，需要独立审核、必需状态检查
与 GPG 签名的提交。

采用 Apache License 2.0，详见 `LICENSE` 与 `NOTICE`。
