# ElevenLabsStudio

[![build & test](https://github.com/hfutlimit/ElevenLabsStudio/actions/workflows/build.yml/badge.svg)](https://github.com/hfutlimit/ElevenLabsStudio/actions/workflows/build.yml)

WPF 桌面工具：本地建议 + 推送更新 ElevenLabs Conversational AI Agent，
查询 conversation records，做端到端自检。

## 技术栈

- .NET 10 (`net10.0-windows`) / WPF
- Caliburn.Micro 5.0（MVVM + IoC + EventAggregator + Conductor）
- MaterialDesignThemes 5.3
- Microsoft.Extensions.*（HttpClient + Logging + Configuration）
- Polly 7.x（HTTP 重试 + 熔断）
- Python 3.14 + pytest（E2E 启动 .exe）

## 分层

```
src/
  ElevenLabsStudio.Core/             # 域模型 + 抽象 + 建议引擎 + MVVM 基类
  ElevenLabsStudio.Infrastructure/   # 真实 ElevenLabs HTTP + Polly + Mapping
  ElevenLabsStudio.Cli/              # studio，供 PO 的 agent 通过 JSONL 执行文本场景并取证
  ElevenLabsStudio/                  # WPF UI（Views + ViewModels + Bootstrapper）
tests/
  ElevenLabsStudio.UnitTests/        # 纯业务
  ElevenLabsStudio.IntegrationTests/ # 真实 ElevenLabs API
  ElevenLabsStudio.E2ETests/         # pytest 启动 .exe
docs/                                # 与 AgentBoard `ElevenLabs Specs/` 同步的本地副本
```

## 关键原则（MVVM 强约束）

- View **不写业务逻辑**（`*.xaml.cs` 只 `InitializeComponent()`）
- ViewModel **不引用 WPF**（`using System.Windows.*` 禁止）
- 服务接口在 `Core/Abstractions/`，实现在 `Infrastructure/`
- ViewModel ctor 仅注入抽象，便于 Mock 单测
- 跨 ViewModel 通信走 `IEventAggregator`

详细见 `docs/02-mvvm-conventions.md`，权威版同步在 AgentBoard 项目 19 `ElevenLabs Specs / 02`。

## 快速开始

### 配置 API Key

```
# ElevenLabs API
$env:ELEVENLABS_API_KEY = "your_key_here"
```

Staging Phone Agent 的 initiation webhook 使用单独的凭据。客户端启动通话时，从当前 Windows 用户的 `%LOCALAPPDATA%\ElevenLabsStudio\webhook.local.json` 读取 `apiKeyBase64`（UTF-8 密钥的 Base64 编码）。配置文件应保存在该用户目录中，Base64 可以解码还原。

在 **Live conversation → Set parameters** 中为当前场景填写来电号码。每次开始通话，Studio 都会先调用开发环境的 initiation webhook。默认使用本次返回的动态变量，在每行的 **Source** 下拉框中选择 **Override** 即可填写本地值（可以为空）；切回 **Webhook** 后输入框会隐藏，已填写的值会保留。点击 **Save parameters** 会把号码、选择和填写的值按场景保存到 `%LOCALAPPDATA%\ElevenLabsStudio\dynamic-variables.json`。初始化请求失败时，修正号码、密钥或连接后可重新开始。

如果场景配置的 JSON 已损坏，下次点击 **Save parameters** 会重新保存当前场景，并提示原文件的备份路径（同目录下的 `.bak` 文件）。如文件被占用或缺少写入权限，本次编辑仍可用于试聊，解除占用或恢复权限后可再次保存。

### 构建 & 运行

```powershell
dotnet build ElevenLabsStudio.slnx -c Debug
dotnet run --project src/ElevenLabsStudio
```

### Create and replay a Phone Agent test

In the Phone Agent's **Tests** tab, select **Copy creation prompt** and tell your agent what to test in your own words. Ask it to save the title, caller instructions and acceptance checks in English. Select **Refresh** to see the saved case. To author a case directly in Studio, select **New test** and **Save test**.

```powershell
$env:STUDIO_SETTINGS_FILE = (Resolve-Path src/ElevenLabsStudio/appsettings.elevenlabs.local.json).Path
$studio = '.\dist\studio-cli\studio.exe'
$case = & $studio test create --name 'Recognized caller' --scenario found `
  --prompt 'Check that a registered caller receives confirmation of number recognition.' `
  --behavior 'Ask in English whether Support recognizes the number. Stop after the answer.' `
  --expect 'The initialization webhook returns found.' --expect 'The agent confirms a matching account.' |
  ConvertFrom-Json
& $studio test show $case.case_id
```

Studio and the CLI share the local case library in `%LOCALAPPDATA%/ElevenLabsStudio/test-cases/`. Saving a new case captures the selected scenario's caller number, optional called number and explicit overrides. Replaying the case uses these saved values, even after Studio parameters change. Each call still performs a live webhook lookup. The CLI reports snapshot availability. Raw parameter values stay in the local case file.

To adopt the current Studio scenario values, use the capture action in **Tests**, or run `studio test refresh-parameters <case-id>`. This creates a new revision. Switching the case to a different scenario also captures the newly selected inputs. Routine edits to the test description and checks preserve its existing snapshot. If no caller number was saved when the case was created, or the case predates snapshots, set the caller number under **New Conversation → Set parameters**, then explicitly capture it for the case before running.

The CLI defaults to `ElevenLabs:TestAgentId`, the Studio default branch and the `found` scenario. To select another target, supply `--agent <id> --branch <id>`. For an agent whose name contains “Staging”, use its actual agent and branch IDs.

Use **Copy for agent** on a saved test to hand it to the caller agent. It reads `test show <case-id>`, runs `test session --case-id <case-id>` and obtains evidence with `test result <run-id>`. Record each judgment in English using `studio test record <run-id> --file verdict.json`. Use `inconclusive` and describe the missing evidence when a check cannot be decided. Keep quoted evidence in the speaker's original words. Example verdict format (use references from the actual run):

```json
{"checks":[
  {"id":"check_1","status":"passed","reason":"The webhook recognized the caller.","effective_keys":["lookup_status"]},
  {"id":"check_2","status":"passed","reason":"The agent confirmed a matching account.","seqs":[7]}
]}
```

Publish both applications to the same local directory to include the CLI's full path in the copied instructions:

```powershell
dotnet publish src/ElevenLabsStudio.Cli -c Release -o ./dist/Studio-PO
dotnet publish src/ElevenLabsStudio -c Release -o ./dist/Studio-PO
```

### 用 CLI 执行 Phone Agent 文本会话

在 Windows 安装 .NET 10 SDK，执行 `dotnet publish src/ElevenLabsStudio.Cli -c Release -o ./dist/studio-cli`。下文的 `studio` 指 `dist/studio-cli/studio.exe`。同目录可使用现有的 `appsettings.elevenlabs.local.json`，也可以设置 `STUDIO_SETTINGS_FILE` 指向该文件的绝对路径；`ELEVENLABS_API_KEY` 优先。沿用上面的 webhook 凭据。该入口执行与目标 Phone Agent 的真实文本会话。

1. 给 PO 的 agent 提供名称含 Staging 的 Phone Agent 的实际 agent ID、branch ID，以及 Studio 已保存的测试号码和显式覆盖。这里的 Staging 是名称；示例略去 `target.environment`，使用分支的默认路由。让它根据 PO 的要求填写[已识别联系人的示例用例](docs/examples/phone-agent-case.json)，角色信息和验收项只在本地使用。号码查询来自 development webhook，运行时核对 `ready.effective.lookup_status` 及其来源。
2. 用可持续读写 stdin/stdout 的子进程运行 `studio test session --case case.json`。使用 UTF-8 管道、逐行读取 JSONL，stderr 单独收集。保存第一个 `started.run_id`。在 `message` 或 `correction` 到达时记录原话，收到 `turn_ready` 再以角色身份回答。每条输入用新 ID 并写入换行，例如 `{"type":"say","id":"c1","text":"My name is Lin."}`。两轮之间保持 stdin 打开。
3. 达到用例停止条件时发送 `{"type":"stop","id":"end"}`，读取 `ended.reason`。有 `run_id` 就运行 `studio test result <run-id>`；它在独立进程输出单个 JSON。远端仍在处理时稍后用同一编号重读。退出码 0 表示命令完成，1 表示中断、预算上限或运行失败，2 表示输入错误。收到上限时先读已有证据，勿据此自动重跑。
4. 按“验收项 / 符合预期、有问题或无法判定 / 轮次与原话”报告。核对实际分支、初始化值以及调用结果；对方声称“已经建单”时应查工具证据。若平台缺少必要的回复完成信号或业务结果，向 PO 说明具体缺口。完整协议与 staging 验收用例见[设计方案](docs/superpowers/specs/2026-11-23-phone-agent-cli-v1.md)。

运行记录位于当前用户的 `%LOCALAPPDATA%/ElevenLabsStudio/test-runs/<run-id>/`。关闭会话后可继续按编号查询。首次使用可运行 `studio --help`。

### 跑测试

```powershell
# 单元 + 集成
dotnet test ElevenLabsStudio.slnx

# 单独跑 E2E
pytest -m e2e tests/ElevenLabsStudio.E2ETests/
```

## Status

| 阶段       | 状态     | 备注                                      |
| ---------- | -------- | ----------------------------------------- |
| 项目骨架   | ✅ 已完成 | src/ 三层 + tests/ 三套 + Bootstrapper  |
| Core 域模型 | ✅ 已完成 | Agent / Conversation / Suggestion / etc. |
| Infrastructure | ✅ 已完成 | HTTP client + Polly + Mapping |
| UI 骨架     | ✅ 已完成 | Shell + Agents + Conversations + MaterialDesign |
| 单元测试    | ✅ 已完成 | HeuristicSuggestionEngine + AgentMapping |
| 集成测试    | 🟡 占位  | 需 `ELEVENLABS_API_KEY` 启用 |
| E2E 测试    | ✅ smoke | pytest 启动 .exe + 退出清洁 |
| 真实功能    | ⬜ 未启动 | 待后续迭代补 Agent 编辑 / 推送 / 详情面板 |

## 文档链

| 主题               | 本地                          | AgentBoard 权威版                                  |
| ------------------ | ----------------------------- | -------------------------------------------------- |
| 架构与分层         | `docs/01-architecture.md`     | 项目 19 `ElevenLabs Specs / 01`                   |
| MVVM 规范          | `docs/02-mvvm-conventions.md` | 项目 19 `ElevenLabs Specs / 02`                   |
| 领域与 API         | `docs/03-domain-and-api.md`   | 项目 19 `ElevenLabs Specs / 03`                   |
| E2E 测试计划       | `docs/04-e2e-test-plan.md`    | 项目 19 `ElevenLabs Specs / 04`                   |

## 开发约定

- 每次改完 `git status` / `git add` / `git commit -m "<type>(<scope>): <desc>"` / `git push origin main` 自动完成
- commit type 走 conventional commits：`feat` / `fix` / `docs` / `style` / `refactor` / `test` / `chore`
- 凭据不入库，git remote: `hfutlimit/ElevenLabsStudio`
- 工作分支默认 `main`，直推
