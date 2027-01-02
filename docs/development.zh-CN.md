# 开发说明

## 前置条件

- .NET SDK 10.0.401，由 `global.json` 精确固定（`rollForward: disable`）。其他版本
  会直接报错而不是静默切换，因为 SDK 包会决定 `Microsoft.NET.ILLink.Tasks` 等隐式
  包的版本，且分析器与格式化器的输出必须与 CI 一致。要换到其他补丁版本，先安装该
  版本，修改 `global.json`，运行 `dotnet restore NetDisc.slnx --force-evaluate`，并在
  同一改动中提交重新生成的锁文件。
- Python 3.13，用于文本卫生检查。3.9 以上均可。

## 命令

```
dotnet restore NetDisc.slnx --locked-mode
dotnet build NetDisc.slnx -c Release --no-restore
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes --no-restore
python tools/text_hygiene.py
python -m unittest discover -s tests -p "test_*.py"
dotnet publish src/NetDisc.App/NetDisc.App.csproj -c Release --no-restore -o artifacts/publish
```

截至目前，这些门禁覆盖 305 个单元测试、21 个 Python 测试，以及文本卫生检查所检查的
103 个入库文件。

`NetDisc.App.csproj` 的发布默认值生成依赖框架的单文件，约 0.6 MB；目标机器需要
.NET 10 Desktop Runtime。在发布命令后追加 `-p:SelfContained=true` 得到携带运行时
的约 103 MB 构建。

还原对已提交的 `packages.lock.json` 使用锁定模式（见[包与锁文件](#包与锁文件)）。
修改包引用后运行 `dotnet restore NetDisc.slnx --force-evaluate` 重新生成锁文件，并与
改动一起提交。

警告即错误：`Directory.Build.props` 设置了 `TreatWarningsAsErrors`，分析器告警在
本地与 CI 都会让构建失败。不要为通过检查而降低分析级别；修掉告警，或在最小范围
内抑制并写明理由。

## 发布

发布由 `main` 上已签名的版本标签触发，并且由人工发起：

1. 修改 `Directory.Build.props` 里的 `<Version>`（例如 `0.1.0` 或 `0.2.0-beta`）。
2. 可选：在 `.github/release-notes/<tag>.md` 写发布说明，内含一行
   `Package:`（如 ``Package: `netdisc-tray.win64.zip` ``）。工作流会在该行后插入
   "Full Changelog" 对比链接；没有该文件时生成最小说明。
3. 用 `git tag -s <tag> -m "<说明>"` 创建签名标签，用 `git tag -v <tag>` 校验后
   再推送：`git push origin <tag>`。标签规则集只允许仓库所有者创建标签，并禁止
   标签更新或删除。
4. 在 `main` 上以已有标签手工触发发布工作流：

   ```
   gh workflow run release.yml --ref main -f tag=<tag>
   ```

`.github/workflows/release.yml` 只响应来自 `main` 的 `workflow_dispatch`；推送
标签不再触发。每个作业都检查 `github.ref` 并在第一步再次断言。工作流共四个作业：

- `verify`：校验标签格式（`MAJOR.MINOR.PATCH` 加可选 `-prerelease` 后缀）、要求
  注解标签、把 `.github/keys/release-signing-key.asc` 导入临时密钥环后用
  `git verify-tag` 验签、要求签名主密钥指纹等于
  `.github/keys/release-signing-key.fingerprint`，并要求标签提交是 `origin/main`
  的祖先。不校验提交签名（GitHub 合并提交由 web-flow 签名）。输出已验证的提交与
  版本。
- `build`：以 `fetch-depth: 1` 检出已验证的提交，不使用任何 Secret、只读权限；
  构建、运行单元测试、发布默认的依赖框架单文件、要求标签/`<Version>`/`ProductVersion`
  三者一致、把 `NetDiscTray.exe`、`LICENSE`、`NOTICE` 与两份 README 打包为
  `netdisc-tray.win64.zip`、写 `SHA256SUMS.txt`、准备发布说明、生成
  `artifact-sha256.json`（可执行文件、zip、校验和文件与说明的 SHA-256），并作为
  `release-artifacts` 上传。
- `scan`：检出 `main`（只使用已审核的工具），下载构建产物，按清单重算可执行文件
  哈希，然后用 `release` environment 的 `VT_API_KEY` Secret 运行 `tools/vt_scan.py
  --upload`。
- `publish`：下载构建产物，按清单重算 zip、`SHA256SUMS.txt` 与发布说明的哈希，
  核对 `SHA256SUMS.txt` 描述的是该 zip，再通过固定到提交 SHA 的发布 Action 创建
  Release；不执行仓库脚本。

`scan` 与 `publish` 使用受保护的 `release` environment：必需审核人
`BuddyPRReviewer`、禁止自审、部署分支仅允许 `main`；两个作业都会在运行前等待
审核人批准。标签中带 `-` 的标记为预发布。

创建 Release 之前，工作流通过 `tools/vt_scan.py` 用 VirusTotal 扫描
`NetDiscTray.exe`：哈希没有报告时上传该文件；命中 `tools/vt-allowlist.json`
所列引擎的检出会被报告并接受，其他任何恶意或可疑判定都会让作业失败、不创建
Release。JSON 报告作为 `virustotal-report` artifact 上传，并写入 job summary。
扫描读取受保护 `release` environment 的 `VT_API_KEY` Secret，缺少 Secret 时按
失败处理。判定之前脚本先校验响应：`data.id` 必须等于本地 SHA-256，
`last_analysis_results` 必须是非空对象且每项带有已知类别，`last_analysis_stats`
只允许已知类别、值为非负整数且与逐引擎计数一致。检测类（`malicious`、
`suspicious`）需要引擎与类别同时命中白名单；`undetected`、`harmless`、`timeout`、
`confirmed-timeout`、`failure`、`type-unsupported` 只记录、不阻断。未知类别、统计
不一致、畸形响应或非法白名单都按失败处理。Markdown 摘要会转义表格分隔符与换行；
`Text hygiene` CI 作业还会运行 `tests/test_vt_scan.py` 中的标准库单测。本地可用
同样的检查：

```
python tools/vt_scan.py artifacts/publish/NetDiscTray.exe --upload
```

`VT_API_KEY` 只保存在 `release` environment secret 中，不存在仓库级 Secret。白名单
当前只有 SecureAge APEX。首个发布 `0.1.0-beta` 通过门禁：仅该引擎命中白名单，其余
68 家未检出（哈希
`c5d7df59744d56153620963434e7cc93ef6656196aa1395170b2df93cf39df7c` 的报告）。

`Directory.Build.props` 里的 `<Version>` 是唯一的版本来源：程序集元数据、About
对话框与发布工作流都读取它。工作区有未提交改动时，本地构建的信息版本为
`+<commit>-dirty`；About 显示的版本末尾带 `-dirty`，发布校验仍只比较 `+` 之前的部分。

## 文本规则

- 所有入库文件为 ASCII，文件名包含 `.zh` 的除外。
- 任何位置都不得有 UTF-8 BOM。
- 必须有末尾换行。
- 不得有尾随空白（含 CRLF 前）。
- 行尾为 LF，`.cmd` 与 `.bat` 除外。

中文文档与英文文档并列，使用 `.zh-CN.md` 后缀：`README.md` 与 `README.zh-CN.md`，
以及 `docs/` 下的 `architecture`、`development`、`testing` 三对文档。把标记放在
文件名里，使门禁只需一条规则，而不必维护目录清单。

源码、注释、界面文案与工作流一律英文 ASCII。界面文案集中在
`src/NetDisc.App/Strings.cs`，后续迁到资源文件时是机械改动。

## Action 版本

每条 `uses:` 都把 Action 固定到完整 commit SHA，并在行尾注释记录发布版本（例如
`actions/checkout@<sha> # v7.0.1`）。托管运行器已退役 Node.js 20，因此最低支持的
主版本为 `checkout` v5、`setup-dotnet` v6、`cache` v6、`upload-artifact` v7、
`download-artifact` v7、`setup-python` v7；发布工作流使用
`softprops/action-gh-release` v3.1.1 创建 GitHub Release。仓库禁用了 Dependabot
（其提交无法附带 GPG 签名），因此固定版本靠手工更新：

1. 在 Action 仓库把精确的发布标签解析为提交：
   `gh api repos/<owner>/<repo>/git/ref/tags/<version>`；若对象类型是 `tag`，再用
   `git/tags/<sha>` 解引用。使用 commit SHA 而不是标签对象，并优先选择已发布的
   `vX.Y.Z`，不要跟踪会移动的主版本标签。
2. 更新两个工作流中所有对应的 `uses:` 行与行尾版本注释。
3. 运行工作流并确认没有注解（`ci.yml` 由拉取请求上的 CI 运行；`release.yml` 的修改
   由下一次发布验证），然后在拉取请求中记录新的 SHA 与版本：

```
gh api repos/<owner>/<repo>/actions/runs/<run-id>/jobs --jq '.jobs[] | "\(.id) \(.name)"'
gh api repos/<owner>/<repo>/check-runs/<job-id>/annotations --jq '.[] | .message'
```

## 包与锁文件

`Directory.Build.props` 启用 `RestorePackagesWithLockFile`，因此每个项目提交
`packages.lock.json`（解析后的依赖图与内容哈希）。`NuGet.config` 清空继承的包源，
只保留 nuget.org，机器级源无法改变还原结果。本地与 CI 还原都使用 `--locked-mode`：
锁文件与项目文件不一致时还原失败，而不是静默解析到新版本。

添加或升级包：

1. 修改项目文件中的版本（或新增 `PackageReference`）。
2. 运行 `dotnet restore NetDisc.slnx --force-evaluate` 重写锁文件。
3. 审核锁文件 diff（直接版本、传递依赖与内容哈希），与项目改动一起提交。

## 诊断

```
dotnet run --project tools/NetDisc.Selftest -- --json artifacts/selftest.json
```

默认输出是网卡清单。三个开关各回答一个问题，都不改变网络状态、也不写入状态目录：

| 开关 | 输出 |
| --- | --- |
| `--list-adapters` | 同上清单；与其它开关同时给出时也强制打印 |
| `--plan` | 一次断网会禁用哪些网卡，下次启动会恢复哪些 |
| `--status` | 一行：`state=connected\|disconnected\|faulted journal=<状态> observation=complete\|incomplete` |

`--plan` 与 `--status` 通过 `StateJournal.Inspect` 读取
`%ProgramData%\NetDiscTray\state.json`：这是严格只读路径，不创建、不写日志、不改名、
不删除任何东西（`StateJournal.Read` 则会把非法文件隔离）。受保护目录给
BUILTIN\Users 读取与执行权限，因此自检无需提权。两行末尾都带
`observation=complete|incomplete`；网卡清单打印同样的值，状态读不到的网卡显示
`enabled=unknown`。不完整观测表示 WMI 设备视图不可用或不完整，切换会对这些网卡
失败关闭而不是贸然操作。

`--require-physical` 在没有 `High` 置信度物理网卡时以退出码 3 结束。不要在托管 CI
运行器上使用该参数：那类机器是虚拟机、网卡挂在 `VMBUS` 总线上，按设计会被分类器
排除。

## 真机测试

单元测试跑在替身上，因此证明不了 `netsh` 能否禁用一块真实网卡，也证明不了 Windows
重启后是否仍保持禁用。[docs/testing.zh-CN.md](testing.zh-CN.md) 列出了用例、每个用例
预期的托盘状态与日志行，以及托盘不可用时如何恢复连接。

执行者需要守住两条：

- 用一台断网也无所谓的机器：快照、还原点、并且有本地控制台。第一次成功断网，远程
  会话就结束了。
- 用例失败时保留 `state.json` 与日志文件，它们是工具当时认为自己正在做什么的唯一
  证据。

## 拉取请求

绑定规则见 `CONTRIBUTING.md`，要点：

- 从 `main` 拉分支，前缀为 `feat/`、`fix/`、`docs/`、`ci/`、`test/` 或 `chore/`；
  约定式提交信息；一个提交只做一件逻辑上的事。
- 每个提交带 GPG 签名。GitHub 自身生成的提交（合并提交、"update branch"）例外，
  因为无法附加签名。
- 一次只开一个 PR。请求审核后不要继续推送。
- 只用合并提交合并。

## 仓库设置

`.github/` 下的文件与仓库标签是项目对外接口的一部分，不是装饰。各自的归属：

| 用途 | 文件或设置 |
| --- | --- |
| 拉取请求检查清单 | `.github/PULL_REQUEST_TEMPLATE.md` |
| Issue 表单 | `.github/ISSUE_TEMPLATE/*.yml`，其中 `config.yml` 管外链与 `blank_issues_enabled` |
| 发布说明分类 | `.github/release.yml`，按拉取请求标签分组 |
| 每个标签的发布说明 | `.github/release-notes/<tag>.md`，可选 |
| 包源与锁文件 | `NuGet.config`（仅 nuget.org）与 `**/packages.lock.json` |
| 发布工作流 | `.github/workflows/release.yml`（从 `main` 手动 `workflow_dispatch`，输入已有签名标签） |
| 发布签名公钥 | `.github/keys/release-signing-key.asc` 与 `.github/keys/release-signing-key.fingerprint` |
| 标签保护与发布审批 | 标签规则集（仅所有者可创建，禁更新/删除）与 `release` environment（审核人 `BuddyPRReviewer`、禁自审、仅 `main`、`VT_API_KEY` environment secret） |
| 审核指派 | `.github/CODEOWNERS` |
| 合并策略 | 仅合并提交；关闭 squash 与 rebase；合并后删除分支 |

两条会静默失效的规则：

- 表单或发布说明分类引用了不存在的标签时，功能照常，但标签永远不会被打上。新增这类文件时先把标签建好。
- 每个页面都有 `.zh-CN.md` 对应版本。只改一半属于缺陷，不能算作后续任务。

Dependabot 是刻意不启用的：它创建的拉取请求由 GitHub 署名，提交无法带 GPG 签名，而本仓库要求所有非 GitHub 自身创建的提交都必须有签名。因此 Action 固定版本与包锁文件靠手工维护，流程见「[Action 版本](#action-版本)」与「[包与锁文件](#包与锁文件)」两节。

GitHub 还会在公开仓库上自动启用 CodeQL 默认扫描。该检查不在分支保护内，只提示、不阻断。是否保留属于待决事项，不是既定设计。

## 引导阶段的顺序偏差

分支保护要求三项检查，但最初的 CI 工作流只开 `workflow_dispatch`。在这些检查还
无法运行时启用保护，会让所有 PR 永远无法合并。因此第一个 PR 同时引入可构建骨架
与真实 CI，由审核账号手工批准并以合并提交合并，随后立刻启用分支保护，再进入
第二个 PR。记录在此，避免后人把顺序误认为疏漏。
