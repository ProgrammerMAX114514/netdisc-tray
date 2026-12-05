# 开发说明

## 前置条件

- .NET SDK 10.0.401，由 `global.json` 固定，`rollForward: latestPatch`。大版本不符
  会直接报错而不是静默切换，因为分析器与格式化器的输出必须与 CI 一致。
- Python 3.13，用于文本卫生检查。3.9 以上均可。

## 命令

```
dotnet restore NetDisc.slnx
dotnet build NetDisc.slnx -c Release --no-restore
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes
python tools/text_hygiene.py
dotnet publish src/NetDisc.App/NetDisc.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o artifacts/publish
```

警告即错误：`Directory.Build.props` 设置了 `TreatWarningsAsErrors`，分析器告警在
本地与 CI 都会让构建失败。不要为通过检查而降低分析级别；修掉告警，或在最小范围
内抑制并写明理由。

## 文本规则

- 所有入库文件为 ASCII，文件名包含 `.zh` 的除外。
- 任何位置都不得有 UTF-8 BOM。
- 必须有末尾换行。
- 不得有尾随空白（含 CRLF 前）。
- 行尾为 LF，`.cmd` 与 `.bat` 除外。

中文文档与英文文档并列，使用 `.zh-CN.md` 后缀：`README.md` 与 `README.zh-CN.md`、
`docs/architecture.md` 与 `docs/architecture.zh-CN.md`。把标记放在文件名里，使门禁
只需一条规则，而不必维护目录清单。

源码、注释、界面文案与工作流一律英文 ASCII。界面文案集中在
`src/NetDisc.App/Strings.cs`，后续迁到资源文件时是机械改动。

## 诊断

```
dotnet run --project tools/NetDisc.Selftest -- --json artifacts/selftest.json
```

`--require-physical` 在没有 `High` 置信度物理网卡时以退出码 3 结束。不要在托管 CI
运行器上使用该参数：那类机器是虚拟机、网卡挂在 `VMBUS` 总线上，按设计会被分类器
排除。

## 拉取请求

绑定规则见 `CONTRIBUTING.md`，要点：

- 从 `main` 拉分支，前缀为 `feat/`、`fix/`、`docs/`、`ci/`、`test/` 或 `chore/`；
  约定式提交信息；一个提交只做一件逻辑上的事。
- 每个提交带 GPG 签名。GitHub 自身生成的提交（合并提交、"update branch"）例外，
  因为无法附加签名。
- 一次只开一个 PR。请求审核后不要继续推送。
- 只用合并提交合并。

## 引导阶段的顺序偏差

分支保护要求三项检查，但最初的 CI 工作流只开 `workflow_dispatch`。在这些检查还
无法运行时启用保护，会让所有 PR 永远无法合并。因此第一个 PR 同时引入可构建骨架
与真实 CI，由审核账号手工批准并以合并提交合并，随后立刻启用分支保护，再进入
第二个 PR。记录在此，避免后人把顺序误认为疏漏。
