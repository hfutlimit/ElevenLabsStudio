# Phone Agent CLI v1 验证方案

**第二版评审稿 · 2026-11-23 · 已纳入 Qoder 复核意见**  
**交付目标**　PO 描述一个场景，自己的 agent 扮演来电人与名称含 Staging 的 Phone Agent 试聊，根据 Phone Agent 的回答继续对话，最后给出有证据的逐项结论。本文中的 ID、对话和报告均为示例。实际运行情况见[实施计划与验收记录](../plans/2026-11-23-phone-agent-cli-v1.md)。

## 1. 从 PO 的一句话到一份结果

> “测一下陌生号码来电。给过全名以后，它还会不会再问一遍？”

| 步骤 | 谁做什么 | 产出 |
|---|---|---|
| 1. 准备用例 | PO 的 agent 选择团队预配的 staging Phone Agent、分支和陌生号码样例，将这句话整理为前提、来电人已知信息、验收项和停止条件。 | 前提为本次查号返回 `not_found`。来电人叫“林安”，被问到姓名才回答。从报出姓名起，观察到 Phone Agent 开始实际处理账号诉求、再次索要姓名或自然结束。仅询问来意时，继续扮演来电人。 |
| 2. 启动文本试聊 | agent 启动一个 `test session` 子进程并保持其标准输入输出打开。CLI 调用初始化 webhook，应用显式覆盖，连接目标分支，返回运行编号及实际条件。 | agent 检查前提。如果查号实际命中，就结束并报告“本次没测到陌生号码场景”。需要单测后续对话时可新开一轮、显式覆盖，并在报告标明。 |
| 3. 扮演来电人 | 先接收 Phone Agent 的真实开场白。PO 的 agent 只依据角色已知事实和刚收到的回复发送下一句，不向 Phone Agent 透露验收项。 | 编号的逐轮原话。回复完整后才推进下一轮。有意测试静默或无开场白的用例需显式指定由来电人先说。 |
| 4. 结束并取证 | 对方结束、达到用例停止条件或触及运行上限后，agent 调用独立的 `test result <run-id>`。 | 有效参数及来源、结束原因、逐轮原话、可取得的工具证据。断开或取证失败时保留已有证据。 |
| 5. 给 PO 结论 | PO 的 agent 按用例逐项给出“符合预期 / 有问题 / 无法判定”，附上轮次及原话，必要时列出缺少的证据。 | 例：“有问题。第 1 轮你已回答‘我叫林安’，第 2 轮它又问‘请告诉我您的全名’。本次为文本试聊，查号结果来自 webhook。” |

PO 负责描述期望，开发者负责配置改动。CLI 执行会话并记录事实。若 PO 只要求观察行为，报告应写观察结果，把尚无验收依据的判断留给 PO。文本试聊覆盖接待话术、信息收集和业务分支；音质、口音识别、抢话和真实电话接通需要对应通道的证据。

**首次使用的准备**　开发者随 CLI 提供一份供调用方读取的操作说明，包含选取 staging 测试配置、生成用例、保持子进程、按事件发言和报告模板；团队提供对应的测试身份与号码。安装后以 PO 实际使用的宿主完成一次“一句话”验收，记录宿主名称、版本和调用方式。当前尚未指定该宿主，Qoder 本轮是方案评审者。

## 2. 为什么采用一个会话进程

| 方式 | 适用性 |
|---|---|
| **单个子进程 + JSONL + 实时 WebSocket（推荐）** | 同一连接接收主动开场、发送多轮文本、捕获结束事件。子进程随本次运行退出。前提是 PO 实际使用的 agent 宿主支持多次读写同一子进程。 |
| 备选 B：每次运行一个文件邮箱 | 前提是宿主允许单次运行进程跨命令存活，且双方能读写同一运行目录。调用方单写 `inbox.jsonl`，持有 WebSocket 的进程单写 `events.jsonl`。沿用输入 ID 和去重规则，只消费完整行并按偏移续读。用运行锁判活，`stop` 或总时长上限回收进程；该模式忽略 stdin 关闭。 |
| 备选 C：本地后台服务 | 只有实际 PO 宿主的标准输入输出和文件邮箱两种方式都无法通过验收，才评估服务托管及其生命周期成本。 |
| 官方逐轮 HTTP API | 适合来电人先发言的文本场景。官方 Alpha 创建接口建立会话时不会触发 Phone Agent 的第一句话，覆盖不了本次目标中的主动接听。 [官方创建接口](https://elevenlabs.io/docs/eleven-agents/api-reference/conversations/create) |

`run_id` 标识一次本地运行并定位证据。`conversation_id` 由 ElevenLabs 签发，供查询远端详情。一个运行最多绑定一个远端会话；连接失败时后者可以为空。子进程退出后可以取证，再次试聊会产生新的运行编号。

**宿主先做离线探针。** 在 PO 的实际宿主启动回显进程，分两次工具调用各写一行，确认同一 PID 依次应答，再读取退出状态。检查输入回显、终端控制字符和 stderr 是否会干扰 JSONL 解析。若采用 B，用两个独立短命令追加输入，验证进程存活、逐行消费、去重和退出。2026-11-23 在当前 Windows Codex 桌面终端用 PTY 已观察到同 PID 两次应答且 EOF 后退出，原始输出含回显和终端控制字符。纯净 JSONL 读取、PO 实际宿主和 WebSocket 全流程仍待验证。

## 3. 命令一　`studio test session --case <file.json>`

用例文件由 PO 的 agent 生成。目标 ID、分支和测试号码取自预先提供给该 agent 的 staging 测试配置。PO 无需在每次试聊时填写。v1 建议将解析好的值写入用例，以便评审和复测。

```json
{
  "schema_version": 1,
  "target": {"agent_id":"agent_example","branch_id":"branch_example"},
  "scenario": {"key":"not_found","caller_number":"+12025550123","overrides":{}},
  "caller": {"facts":["姓名为林安"],"behavior":"被问到姓名时给出全名，其他问题按已知事实回答。"},
  "checks": [{"id":"name_once","expect":"给过全名后，到开始处理账号诉求前，不再要求提供全名。"}],
  "stop_when": "已开始处理账号诉求、再次索要姓名，或对方结束。若只询问来意，就提出账号问题并继续观察。",
  "opening": "agent_first",
  "limits": {"max_turns":10,"turn_timeout_s":30,"max_duration_s":180}
}
```

- 必填项为版本、目标、场景键及来电号码。可选 `called_number` 用于区分被叫号码。`overrides` 默认为空；先取本次 webhook 返回，再覆盖明确指定的非号码字段，保留显式空值。场景键是标签，实际前提以生效值为准。验收项、角色和停止条件仅供 PO 的 agent 与本地记录使用。
- 目标按 Staging Phone Agent 的实际 ID 和分支指定。此项目使用默认路由，省略 `target.environment`，签名请求也省略该参数。只有明确配置了命名环境的用例才传该字段。初始化 webhook 固定从 development 查号，远端报告的环境与 webhook 来源分别记录。运行时使用现有两套凭据，只记录必要的非敏感证据。签名 URL、API key 和密钥变量不进入命令行、日志或结果。
- `opening` 默认 `agent_first`；`caller_first` 允许连接成功后由来电人发言。示例中的三个上限为建议默认值，待 staging 校准。轮数按实际发送的来电人消息计，开场不占轮次。回复等待从发言提交开始计算，开场等待从会话就绪且获准进入后开始计算。平台报告排队时单列等待时间，总时长覆盖排队、调用方思考和等待时间。达到最后一轮时仍收完该轮回复，然后结束并记录上限原因。

### 标准输入与标准输出

UTF-8 JSONL，每行一个对象，输出逐行刷新。stdin 接受 `say` 和 `stop`。stdout 提供结构化事件，stderr 提供可读诊断。下面两段分别是调用方收到与发送的数据，展示同一条有问题的试聊。实际执行时按回应交错读写。

**stdout**

```jsonl
{"type":"started","run_id":"run_demo","schema_version":1}
{"type":"ready","conversation_id":"conv_demo","effective":{"lookup_status":{"value":"not_found","source":"webhook"}}}
{"type":"message","seq":1,"turn":0,"speaker":"agent","text":"您好，请问您怎么称呼？"}
{"type":"turn_ready","turn":0}
{"type":"message","seq":2,"turn":1,"speaker":"caller","input_id":"c1","text":"我叫林安。"}
{"type":"message","seq":3,"turn":1,"speaker":"agent","text":"谢谢。请问您需要什么帮助？"}
{"type":"turn_ready","turn":1}
{"type":"message","seq":4,"turn":2,"speaker":"caller","input_id":"c2","text":"我想问一个账号问题。"}
{"type":"message","seq":5,"turn":2,"speaker":"agent","text":"请告诉我您的全名。"}
{"type":"turn_ready","turn":2}
{"type":"ended","reason":"caller_stop","last_turn":2}
```

**stdin**

```jsonl
{"type":"say","id":"c1","text":"我叫林安。"}
{"type":"say","id":"c2","text":"我想问一个账号问题。"}
{"type":"stop","id":"c3"}
```

- `started` 在建立本地记录后发出。`ready` 表示已连接并取得远端 ID。准备连接时就要缓冲早到事件，确保首句能被调用方读到。`turn_ready` 表示允许发下一句；开场记为第 0 轮。对于 `caller_first`，会话就绪且排队已放行（如适用）即可发出第 0 轮的 `turn_ready`。
- 一次仅接受一条待回答的 `say`。收到完整回复且该轮待决工具调用已处理后才发 `turn_ready`。文本片段、事件间的短暂停顿和心跳都不能单独证明一轮已经结束。CLI 将输入 ID 随 `user_message.id` 发送。利用实际返回的 `in_response_to_ids` 关联输入，按 `response_id` 汇集同一回复。优先验证 `agent_response_complete` 及其 `event_id` 与当前回复的对应关系。仅收到流式文本时，可用 `agent_chat_response_part` 的 `stop` 作为候选边界，采用已验证的文本边界时，要求同一 `response_id` 的 start、stop 和完整 `agent_response`，回复须能关联开场或当前输入，并检查待决工具。回复归属明确、内容收齐且无需继续等待时才开放下一轮；信号不足则等待至超时，保留原话并记录缺少的信号。 [官方 AsyncAPI](https://elevenlabs.io/docs/eleven-agents/api-reference/eleven-agents/websocket.md)
- 正文在完整边界后发布。边界前收到 `agent_response_correction` 时合并更正；若原文已经发布，则追加如 `{"type":"correction","seq":6,"replaces_seq":5,"turn":2,"text":"更正后的原话"}` 的事件。原文保留供追溯，调用方以更正文继续，结果只计算该条发言一次。若下一句已按旧文本发出，记录该依赖关系，受影响结论待核实。
- 收到 `queue_status` 时输出 `queue` 事件及 `waiting/admitted/timed_out` 状态。排队时不开启开场等待、不允许发言；平台报告排队超时则结束为 `queue_timeout`。若先触及本地总时长，记 `duration_limit` 并保留当时的排队状态。
- 同一进程内重复的输入 ID、无效 JSON 或上一轮未完成时抢发，返回可机读的 `error`（含错误码、关联输入 ID 如可得、是否可恢复），保留原会话且不重复发送。可随时 `stop`。遇到 `client_tool_call.expects_response=true` 且缺少执行器时，终止为 `client_tool_unavailable` 并记录工具及调用 ID。无需回传的调用只记录，判定其业务结果仍须取证。遇到 `mcp_tool_call` 的 `awaiting_approval` 且没有审批通道时，终止为 `approval_unavailable`。两种情况下均保留截至调用处的证据。
- 正常收尾只发一次 `ended`，区分 `caller_stop`、有平台依据的 `remote_end`、`turn_limit`、`turn_timeout`、`duration_limit`、`stdin_closed`、`disconnected_unknown` 或带具体原因的队列、工具或连接故障。连接丢失即结束本次实时运行，v1 不自动重连或恢复；可用原编号取证，显式复测使用新编号。终端事件之前尽量写入本地记录。进程被强杀时可能缺少终端事件。建议用运行目录内的进程级排他写锁标记存活状态，允许其他进程并发读。锁已释放且没有终端记录时返回中断；丢弃最后一条未写完的 JSONL 并保留此前完整事件。

## 4. 命令二　`studio test result <run-id>`

独立进程读取本地运行记录，存在 `conversation_id` 时按该 ID 获取远端详情。stdout 返回一个 JSON 对象。重复调用仅刷新证据，远端仍在处理时可稍后再取，无需重跑场景。下面是上例的精简返回。

```json
{
  "schema_version": 1,
  "run_id": "run_demo",
  "conversation_id": "conv_demo",
  "target": {
    "requested":{"agent_id":"agent_example","branch_id":"branch_example"},
    "observed":{"agent_id":"agent_example","branch_id":"branch_example","version_id":"version_example","source":"conversation_detail"},
    "verification":"matched","channel":"text_ws"
  },
  "scenario": {"key":"not_found","webhook_environment":"development","overrides":[]},
  "effective": {"lookup_status":{"value":"not_found","source":"webhook"}},
  "remote_effective": {"lookup_status":"not_found"},
  "channel_evidence": {"text_only":true,"source_medium":["text"]},
  "end": {"reason":"caller_stop","last_turn":2},
  "evidence": {"local":"complete","remote":"available","tools":"unavailable"},
  "transcript": [
    {"seq":1,"turn":0,"speaker":"agent","text":"您好，请问您怎么称呼？"},
    {"seq":2,"turn":1,"speaker":"caller","input_id":"c1","text":"我叫林安。"},
    {"seq":3,"turn":1,"speaker":"agent","text":"谢谢。请问您需要什么帮助？"},
    {"seq":4,"turn":2,"speaker":"caller","input_id":"c2","text":"我想问一个账号问题。"},
    {"seq":5,"turn":2,"speaker":"agent","text":"请告诉我您的全名。"}
  ],
  "tool_events": [],
  "checks": [{"id":"name_once","expect":"给过全名后，到开始处理账号诉求前，不再要求提供全名。"}]
}
```

**证据和判定规则**

- 只有远端元数据能确认实际路由。关键字段均吻合时为 `matched`；有字段缺失且没有冲突时为 `unconfirmed`；明确不一致时为 `mismatch`。若实时阶段已发现不一致，停止发言并保留证据。后续才发现不一致或始终无法确认时，仍可引用观察到的话术，对指定目标的验收标为“无法判定”，附上请求值及可确认的实际值。

- `effective` 记录 CLI 发给平台的变量和来源。`remote_effective` 取自详情的 `conversation_initiation_client_data.dynamic_variables`，只对照验收所需且可展示的键。区分远端字段缺失、已脱敏、显式空值与不一致。服务端记录说明收到的初始化值；若与本地值明确冲突，依赖该前提的验收项标为“无法判定”。`channel_evidence` 取自 `metadata.text_only` 和各轮可用的 `source_medium`；缺失值保持未知。分支、环境和可选版本号同样只采信实际返回字段。 [官方详情 schema](https://elevenlabs.io/docs/eleven-agents/api-reference/conversations/get.md)
- 详情按 `request_id` 对应 `tool_calls` 与 `tool_results`，结合是否实际执行、错误标志和返回内容取证。可用时，实时 `agent_tool_response_full_payload` 按调用 ID 补充状态和必要的脱敏结果。平台的结构化转接成功可证明指定号码的转接操作成功；声称对方实际接听仍需电话链路证据。非空的 `metadata.termination_reason` 或明确的结束工具结果可补充平台结束依据，保留本地结束原因及其来源。 [详情字段](https://elevenlabs.io/docs/eleven-agents/api-reference/conversations/get.md) · [实时工具事件](https://elevenlabs.io/docs/eleven-agents/api-reference/eleven-agents/websocket.md)
- 建议在当前 Windows 用户的 `%LOCALAPPDATA%/ElevenLabsStudio/test-runs/<run-id>/` 保存必要的场景快照及追加写入的事件。每次运行独立建档，消息使用稳定序号并记录 UTC 时间。保留测试所需的变量值和来源（`webhook` / `override`），号码默认掩码；复测使用团队的测试号码配置。结果应区分请求的目标与远端可确认的实际分支、版本和环境。
- 逐轮试聊的本地序号保留。远端详情补充工具调用、工具返回、结束信息等。用远端事件或调用 ID 关联，归属不明时保留独立证据。若远端转录与本地不同，保留双方原文及来源，相关项列为待核实，避免把同一句重复算成两次提问。
- 远端状态区分可用、仍在处理、拒绝访问、读取失败及没有远端 ID。本地记录区分完整、运行中和中断。工具证据区分“有记录”“确认无调用”“未提供”。远端读取失败仍输出本地证据；只有相关验收项受到影响。例如，原话足以判定重复询问；“已建单”需要与本轮关联的成功返回及工单号，实际接通则需要电话链路证据。
- PO 的 agent 输出“验收项、结论、依据”，可直接引用 `run_id` 和 `seq`。前提未满足、超时截断了所需观察窗口、或缺少业务结果时，说明具体缺口。已出现两次询问即使随后断线，已有原话仍可支持“有问题”。一次文本运行的结果不外推为所有来电的结果。

**进程退出约定**　`0` 表示命令完成其工作，包括成功取回带缺口的本地结果。语法错误、目标无效或运行编号不存在用 `2`；会话异常、达到上限、意外 EOF 或无法建立/读取本地记录用 `1`。远端有依据地结束或调用方显式停止时用 `0`。业务验收失败也可能对应 `0`。调用方操作说明须写明：拿到 `run_id` 后，即使退出码为 `1` 也先读取原运行的 `test result`。`turn_limit` 和 `duration_limit` 是预算截断，报告已完成的观察及证据缺口；禁止仅凭退出码自动重跑。读取结果时会话仍在运行或远端记录仍在处理，都可凭同一编号重读。如果本地存储在试聊中途失效，停止该会话、报告最后已保存的序号；恢复磁盘后可读取已写入部分。

## 5. Staging 先验什么

下表列出验收标准。使用 PO 将实际使用的 agent 宿主、测试身份、目标分支与测试号码。保存脱敏后的事件、运行编号和远端会话编号，供 Qoder 对照。宿主的本地探针记录在第 2 节，不计入 staging 通过项。

| 顺序 | 怎样测 | 通过标准，以及未通过时怎么处理 |
|---|---|---|
| 1 · 宿主持有子进程 | 在实际宿主发起一次场景，中间让 agent 根据上一句决定下一句，至少两次独立写 stdin；最后停止，再开新进程取结果。 | 全程同一个子进程、同一个远端会话，stdout 可增量读取，退出后仍能取证。先依第 2 节完成离线探针。标准流不可用时验证文件邮箱，再用通过的方式完成本行的 staging 全流程。 |
| 2 · 路由和前提 | 比对 Studio 与 CLI 在同一号码、分支、环境下的 webhook 结果。由团队提供已知命中和未命中的测试号码，核对 development webhook 实际返回与 staging 用例前提，另测显式覆盖为空。 | 团队与 PO 确认此次 staging 验收接受 development 查号。若该号码返回与前提不符，换用经核对的测试号；若改用覆盖，结论仅适用于覆盖后的对话。目标分支和来源均可核对。缺号码、凭据被拒或 webhook 失败时明确报错，修正后可新开运行。 |
| 3 · 无麦克风收开场 | 用带已知开场白的 staging 分支，关闭麦克风权限，用纯文本启动；再验证配置为来电人先说的场景。 | 第一种在首条 `say` 前收到远端真实开场，第二种能直接接收来电人第一句。若文本覆盖被拒或未收到事件，核对目标分支的 override 权限、`agent_response` 配置和原始事件。 [官方 Chat Mode](https://elevenlabs.io/docs/eleven-agents/guides/chat-mode) |
| 4 · 什么时候能说下一句 | 记录两轮对话的输入关联 ID、回复 ID、完成事件和分片 stop 的顺序。另采样工具等待与续答、迟到更正、排队及末句紧邻断连；记录目标分支实际可观察的事件。 | 一个输入只发送一次。验证用哪个完成信号开放下一轮，分片不重复计数、末句不丢、更正能追溯。排队不误判为缺开场，等待工具期间不发言。未触发的事件保留为未验证。若服务端事件无法可靠区分某类回合，记录样本，将该类标为无法自动完成。 [官方 WebSocket 事件](https://elevenlabs.io/docs/eleven-agents/api-reference/eleven-agents/websocket) |
| 5 · 失败能否解释 | 分别触发主动停止、远端正常结束、等待超时、轮数上限、stdin 关闭、断网与强杀。 | 已记录的轮次可读；有事件依据才报告远端结束，不明断连单列；断网后不重连，强杀后可读的记录标为中断。宿主在 `*_limit` 后能直接取证而不自动重跑。部分失败不会被报告为 Phone Agent 业务失败。 |
| 6 · 证据足够判什么 | 通话结束即取结果，远端处理完成后再次取；验证无详情访问权限、缺工具字段，以及一条带已知业务返回的 staging 工具调用。运行第 1 节案例并实际生成 PO 报告。 | 核对真实详情中实际填充的目标分支、版本、环境、初始化变量、文本通道、工具返回及结束原因。记录字段缺失或脱敏的样本。部分结果可用、重复读取不会翻倍计算，有工具证据时能关联到具体调用。报告能指出第几轮重复询问及双方原话，并说明场景前提如何得到。 [官方会话详情](https://elevenlabs.io/docs/eleven-agents/api-reference/conversations/get) |

**首版可用标准**　PO 一句话即可完成“陌生来电 → 接听 → 给出姓名 → 观察后续 → 得到带引文的判定”。第 1、3、4 项直接决定该流程能否成立。即使没有工具明细，只要目标业务动作标为无法确认，已有对话证据仍可用于话术验收。对必须等待客户端工具结果或人工审批的分支，v1 只能验证至该调用处；后续话术和动作标为“无法判定”。

## 6. 仓库依据与评审重点

- 当前实时实现位于 WPF/WebView2。JS 启动会申请麦克风，发送文本经 `sendUserMessage`。建议在 Infrastructure 增加可无界面运行的文本客户端，复用现有 signed URL 和 webhook 客户端。现有 Core 接口提供发送文本、连接状态和 transcript 事件；仓库自带 JS bundle 可确认现有客户端行为，其中未检出 `agent_response_complete`。新客户端的字段定义以官方 AsyncAPI 为准，目标分支实际启用并下发的事件以第 4、5 项样本确认。 [客户端桥接](../../../src/ElevenLabsStudio/RealtimeClient/client.js) · [Core 实时接口](../../../src/ElevenLabsStudio.Core/Abstractions/IRealtimeConversationClient.cs)
- 场景合并规则目前在 WPF 的 `CreateOptionsAsync`。将共享规则提取单列为实现任务：在 Core 定义与 UI 无关的参数和合并逻辑，统一号码字段别名及优先级、排除号码字段覆盖、保留显式空值和 webhook 值类型。WPF 只将编辑行转换为该输入，CLI 从用例转换；Infrastructure 保留发起 webhook 请求时的号码格式化和凭据处理。用同一组样例比较两个入口的请求参数和生效变量，覆盖旧版号码别名及空字符串。远端详情已有 HTTP 入口，现有映射只保留说话人、文本和时间；工具明细及缺失状态要补充映射后再验收。 [参数合并](../../../src/ElevenLabsStudio/ViewModels/AgentDetail/LiveConversationViewModel.cs) · [初始化客户端](../../../src/ElevenLabsStudio.Infrastructure/Http/ConversationInitiationClient.cs) · [详情映射](../../../src/ElevenLabsStudio.Infrastructure/Http/Mapping/Mapping.cs)

请 Qoder 重点判断三件事：实际宿主能否驱动这个 JSONL 契约，目标分支的哪些事件足以开放下一轮，以及哪类业务结论能由现有 staging 证据支持。建议默认上限、本地记录位置和协议字段均为本轮设计提案。
