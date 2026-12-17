---
id: forge-core-loop
type: submodule-design
title: Forge.Core 循环
parent: forge-core
---

# Forge.Core 循环

Agent 循环与工具面、托管上下文、轮末收尾与工具交互。

## Rules

- **R1** 可选字符串参数的空白等于省略;缺省与空白都交回工具自己的默认值。(manual)
- **R2** 一轮无请求数上限;连续 `NoEvidenceTurnLimit` 个批次无新证据先提示再正常收尾;单轮每满 `ElapsedReminderMinutes`(10)分钟(`CacheTtlClock` 从取得运行槽起算)批次末追加一行超时提醒,对全部 Agent 有效且不终止回合。(manual)
- **R3** 模型历史按消息折叠:一轮的首个 user 消息是任务原文,摘要是追加的 assistant 行,不改写历史。(manual)
- **R4** 工具面是(版本, 注册表)的不可变快照;循环在每个模型请求前取当前版本,版本未变不重建定义。(manual)
- **R5** 取回按条目边界分页:装不下就停在边界并给可照抄的 `next` 指针;单条自身超 budget 时整体返回并转存 artifact,不静默截断、不出现取不回的内容。(manual)
- **R6** 一个量、一种单位:内联预算与 `read_artifact` 窗口都是字符,同取 `OutputBudget.InlineChars`;`read_session` 另有 200,000 字符硬上限。(manual)
- **R7** `read_artifact` 只读本会话的 artifact;别的会话的 id 与不存在返回同一句。(manual)
- **R8** 取回工具(`read_artifact`/`read_session`/`search_session`)对所有 Agent 保留:子 Agent 可按 id 续跑、跨多轮工作,需要自己找到未知轮号或 seq 的范围。(manual)
- **R10** 单轮步数 ≥ 10、上下文达可用预算 50% 或本轮已发生收缩时,动态尾附一行轻量 Meter;短轮低水位不发,零缓存与零分配开销。
- **R11** 轮内收缩先收回已过期的旧结果(后被改写或重读的 `read`、同命令重跑前的失败 `shell`)再收其余,并为 `shell`/`grep` 注记保留命令/退出码/尾行或模式/行数摘要。
- **R12** 仅根与用户驱动会话持有 `spawn_agent` 时于 `# Role` 携带并行派生引导(`BuiltInPrompts.Delegation`);模型派生子 Agent 不带。
- **R13** 回合内消息(子 Agent 报告、会话回执、用户插话)在工具批次边界交付,结束前再排空一次补一轮;排空后才到的消息让回合正常结束、成为下一条任务。
- **R14** 空答案永不冒充完成:无文本也无工具调用按可重试 `ProviderException` 收尾(控制项与插话排空后判),子 Agent 正常结束却无文本按失败回执。
- **R15** 外部 agent 调用(`antigravity` 与 ACP provider 拥有型调用)与 `shell`/`run_code` 同级进入「可能改树」(按调用来源判定):循环前后取工作树快照,其改动进入该轮 `[changed]` 与评审输入。
- **R16** provider 拥有型回合(ACP,见 `forge-acp`):不拼提示词/工具定义、不压缩,关闭无进展收尾/溢出重发/模型回退/回合内插话(插话排为下一条 prompt);工具调用交外部桥,审批只经循环绑给桥的委托。

## 关键决策

### Agent 循环与工具面

**可选字符串的空白等于省略。** 每个工具的可选字符串参数里,缺省、`null` 与空白一律按“没给”读,取 schema 自己写的默认值——模型常把没用到的可选字段填成 `""` 而不是省略它,把空串当输入只让它白丢一回合,并收到一句 .NET 参数守卫的原话(点名内部形参、不给下一步)。落在各模块:`Forge.IO` 的 `path`/`workdir`/`glob`/`pattern` 走 `ToolJson.OptionalPath`,Core 的 `spawn_agent.resumeId` 与 `todo` 的 `afterId`/`title` 走 `JsonArguments.OptionalText`,`git_diff.base`/`git_fetch.remote`/`git_log.revision`/`git_sync.onto`·`remote`/`screenshot.base`/`spec_graph.direction`·`edge` 在各自读取处归一。**例外只能本身就是有意义的空值**:`edit.newString`、`write.content`(空串 = 删除/空文件)与 `todo.update` 的 `note`/`summary`/`commitSubject`/`verification`(空串 = 清除)——这些绝不能归一。

**循环。** 流式一轮 → 审批 → 执行 → 回写。连续只读工具并发,有副作用工具依序逐个执行;结果按调用顺序写成一条 Tool 消息。取消时每个待决调用都补一条"已取消"结果。工具结果(含 `shell`/web/git/MCP 等)超过内联上限(`OutputBudget.InlineChars`,默认 32,000 字符)时转存 Artifact,上下文里留码点安全的“头+尾”预览与一条收据：`[--- truncated · kept H + T of C characters · N lines · full text: artifact '<id>' · next: read_artifact {"artifactId":"<id>","offset":-400} ---]`——每一处裁剪都带真实计数和一条可直接抄的下一步（`SpillNote` 渲染，App 也按它解析出卡片的入口）。唯一不转存的是 `read_artifact` 自己(它的窗口就是预算,再转存就是给收据开收据);`read`/`grep`/`find`/`ls` 自己把回答压在预算内(前两者带续读指针,后两者按 `totalChars` 裁并在末行报未列出的条数),算错预算也照样转存而不是悄悄超预算;`run_code` 的结果按普通工具转存(子 Agent 也持有 `read_artifact`,`ToolRegistry.Select` 总带 `HarnessRetrievalTools`)。**单一裁剪者**：工具自己的截断只能是内存护栏（远高于转存阈值）或本身可续读的分页；砍了内容却没留下去处的截断不允许存在，MCP 因此把头截断的护栏放在 4M 字符（`McpServerManagerOptions.MaxResultChars`），越过护栏时结果明说“未收到、取不回”。每回合结束的 `turn tools` 日志行带 `spills`/`spilled_chars`/`artifact_reads`/`context_reads`/`history_reads`/`search_reads`/`read_ranges`/`reply_chars`/`has_folded`/`elided_count`：前三项用来判断转存阈值是否合适，中间四项是三类取回工具的调用次数（`search_reads` 含两个搜索工具）与回读区间（`read_ranges` 最多三条，`t:1-6` 按轮、`s:41-41` 按 seq、省略上界写成 `t:1-*`，没取回时是 `-`），后三项追踪回复字符数、首请求是否含折叠块以及本轮触发轮内收缩的条目数。超长工具输出只搬文本，图片随结果留下；跨轮上下文里没有工具结果,回合内的交换逐字保留,只有「轮内收缩」在过回合内线时才动它。

**轮内收缩（`TurnResultElision`）。** 一轮**没有请求数上限**（见「一轮没有请求数上限」），折叠又只能移走已结算的轮，所以一个很长的单轮只能靠收缩自己留在窗口里。`FoldIfNeededAsync` 折完仍在线上时（回合首请求用触发线，回合内用回合内线 `CompactionPolicy.EmergencyRatio`，未设置时等于触发线），以及提供商判超长后的那次重发里，对进行中的轮（含开放尾带进来的待提问轮与被截断轮）按阶梯收缩：逐字保留的批次数依次为 4、2、1（`TurnResultElision.Ladder`），每一阶依次做三级，每级之后够了就停：(1) `ApplyStale`——优先收回**确定已过期**的旧大结果与大参数（同一路径已被后续 `edit`/`write`/`delete`/`move` 改写或被后续完整/同参数 `read` 覆盖的旧 `read`；同一命令已被后续 `shell` 重跑的旧失败 `shell`）；往往清完这层即跌回阈值以下、保留其余未过期旧结果。(2) `Apply`——其余旧大工具结果（≥4,000 字符或带图片）换成注记：摘要头行 + `[--- result moved out of context · N characters · read_session {"scope":"messages","fromSeq":S,"toSeq":S} ---]`；`read` 保留首行文件名，`shell` 保留 `$ <cmd>`、`exit:` 行与末尾诊断行，`grep` 保留模式与命中行数及首行，其余工具保留首行（≤160 字符）；旧的大调用参数（`ArgumentsJson` ≥4,000 字符：长脚本、整文件写入）换成合法 JSON `{"moved_out_of_context":"N characters of input · read_session {\"scope\":\"messages\",\"fromSeq\":S,\"toSeq\":S}"}`，调用的 id 与名字不变，结果仍与它配对；正常路径跳过全部 `ask_user` 调用与结果。(3) `Collapse`——仍不够时，把本轮最新 N 个批次（N 为当前阶）之前除受保护消息外的 assistant 与 tool 消息整体换成一条 user 注记 `[--- earlier part of this turn moved out of context · N tool-call and result messages · read_session {"scope":"messages","fromSeq":A,"toSeq":B} ---]`；本轮的 user 消息（任务、steering、插话、送达）、**以及 `ask_user` 调用+结果配对与纯文本 assistant 消息（如开放尾里向用户提问/澄清的回复）**原位保留。一轮只有一条这样的注记：再次整段收缩时扩大它的区间、替换旧注记，已移出的区间记在实例上（`AgentInstance.Collapsed`），重新加载上下文（溢出重发前的折叠、开放尾带进下一轮）时按记录再移出（同样保留受保护提问配对，若上次已降级放弃保护则按放弃后的区间恢复），不把原文从存储搬回来再收一遍；该轮关闭成 entry 后记录随之清除。**硬溢出兜底**：提供商拒绝超长且保留 `ask_user`/纯文本保护走完阶梯仍放不下（或未缩小）时，再允许放弃提问保护收缩一次，确保保护机制永不把会话锁死在不可恢复的 413 上。共同规则：S/A/B 是存储 seq，只改实例内存，存储一字未动；每轮最新的 N 个批次（连同开启最旧那批的调用消息）逐字保留，先保 4 批，4 批本身仍超线才降阶，最新一批永远不动——下一个请求回答的正是它的结果；区间内有未编号消息时不动（没有取回入口）；幂等；一次把符合条件的全做掉，而不是每个请求收一点——每次都会从第一处改动起改写请求前缀，破缓存。零模型调用、不摘要，与折叠同一条规则；每次过线（折叠连同整段阶梯）只发一条 `AgentCompacted`（起止大小），卡片上一请求至多一条提示；阶梯走到底仍不够才发 `AgentCompactionStalled`。

**轮内轻量 Meter。** 单轮无请求数上限,为避免模型在长单轮中对上下文水位与耗时无感,循环在满足以下任一条件时向动态尾 `<forge-context>` 追加一行固定格式读数:`step >= 10`(本轮第 10 次及以上模型请求)、上下文估算达可用预算 `50%`、或本轮已发生过轮内收缩(`elisions > 0`)。有已知窗口时输出 `[--- meter: ctx P% (Ck/Uk · shrink at T%) · step S · elapsed E ---]`(发生过收缩时附 `· elisions N`),无窗口时省略百分比与上限。读数经 `ContextCarrier` 隔离在缓存分歧点之后、不落库不进历史;普通短轮且低水位时不发出,零消息与零分配增量。普通回合的逐时提醒文案是「已在本单轮工作超过 N 分钟,勿偏离任务主线」,在批次末追加、不进历史。

**转存阈值(默认 32,000 字符)的依据。** 对 186 条真实会话的工具结果重放"内联的输入成本 vs 预览加读回的概率成本"(读回概率 p 未测量,样本只有 3 份会话),最优阈值随 p 从 4k 移到 32k。`read`/`grep` 的 p≈1,自限工具自己分页;其余工具与 `read` 共用同一个可配数字(默认 32k):读一次文件与转存一次结果预算一致,用户只有一个旋钮。`turn tools` 的 `spills`/`artifact_reads` 积累够后据此重估。

**SubAgent。** `spawn_agent` 拒绝没有 `tools` 列表的 Agent(否则它会拿到全部工具):返回错误,提示模型用 `ask_user` 让用户选角色并给出推荐清单——清单就是内置种类自己的清单(由 `BuiltInAgents` 拼出);agent 文件改动从下个会话起生效(Agent 种类是每次建 host 的快照)。Scout/Worker/Plan 含 `web_search`/`web_fetch`(无可用搜索后端时 `web_search` 本就不注册;两者只读、免问),Reviewer 不含——它只判仓库内的变更,抓来的网页是不可信输入。只读 git 与规格工具:Scout/Worker/Plan 含 `git_log`/`git_status`,Worker 另含 `git_diff`(自查自己的改动;提交归主 Agent,用户手动开的 Worker 会话另得 `git_commit`,只提交自己轮次改过的路径),Worker/Plan/Reviewer 含 `spec_get`/`spec_graph`、Worker 另含 `spec_validate`;这些工具只在有 git / 有规格的工作区注册,缺席即不选。
- **白名单不剥夺取回工具,用户会话另有提问、清单、提交与本地评审意见。** `ToolRegistry.Select` 在任何白名单上附带 `ToolRegistry.HarnessRetrievalTools`(`read_artifact`/`read_session`/`search_session`):两个指针工具是循环自己写进上下文里的下一步——转存收据、轮内收回注记与折叠条目——剥掉就是一次没有退路的截断;一个搜索工具同行,因为子 Agent 可按 id 续跑、跨多轮工作,它必须能自己找到尚未知道轮号或 seq 的范围。根与用户驱动的会话(`IsUserSession`)都持 `git_commit`(只提交自己轮次改过的路径),用户驱动的会话另附 `ask_user`、`todo`、`review_comments` 与 `review_comment_resolve`:用户就在场,标签是它自己的对话,它需要读并解决发给自己的评审意见,而它的步骤完成与直接提交只覆盖它自己轮次改过的路径(范围见 forge-core-sessions「会话改动边界」);分支与远端仍只归根会话。`set_title` 与检索工具同路、对每个 Agent 都附带(白名单不剥,含模型派生的子 Agent):每个 Agent 命名自己的会话,模型写下的名字后附它的 Agent 种类;子 Agent 只在它自己的第一轮可命名一次(Core 在 `AgentSubAgentStarted.FirstTurn` 上带 `LastSeqAsync(childSessionId) == 0`),复用或续跑的同一子 Agent 不再开窗。反过来,`ask_user` 只给根会话与用户驱动的会话(与 `message_session` 同一组):模型派生的子 Agent 即使白名单点名也不给——它的提问没有人在场,阻塞以报告回给调用方;`git_commit` 只给用户驱动的会话:根会话用步骤提交与 Git dock,模型派生的子 Agent 与其父共用 worktree、提交会扫走别人的工作。模型派生的子 Agent 不附这组用户会话工具(`ask_user`/`todo`/`git_commit`/本地评审意见)。
- **四个内置 Agent 都能用 `run_code`,脚本可调集 = 调用者持有 ∩ 脚本面(起脚本面含写/执行类)。** **权限不放大的落点不在白名单而在持有**:`ToolContext.Tools`(该 Agent 的白名单叠加用户开关)决定脚本能调什么,`Tools.Names`/`Tools.Describe` 只列它真能调的;同一规则用在两处:告诉脚本的声明,与主进程对每个内层调用的复查(`ExtensionHostClient` 的 `host.tool_call` 按 `RunCodeToolSurface.IsHeld`)——脚本侧的过滤不是边界。所以 Explorer/Plan/Reviewer 的脚本仍写不了、跑不了命令,Reviewer 的脚本仍调不到 web;`git_diff` 不在脚本面,Reviewer 照旧直连。调用者不是 agent loop(`Tools` 为 null:插件桥、工作流步、测试)时一律为空(fail closed)。**放置(`ExternalTools.ScriptOnly` → `ToolRegistry.Select`)**:持有 `run_code` 的 Agent 不被直接提供宿主发布的 script-only 工具(仍持有、仍可解析),直调它们由循环回答指路文本(`AgentLoop.ScriptOnlyMessage`)而不执行;不持有 `run_code` 的 Agent 全部直出。规则只按名字集合与“是否持有 `run_code`”判定。
  - **主动并行派生引导只进根与用户驱动会话的 `# Role`(`BuiltInPrompts.Delegation`)。** `AgentHost` 仅在 `(depth == 0 || isUserSession)` 且所选工具集含 `spawn_agent` 时把 `BuiltInPrompts.Delegation` 追进 `# Role`(无论编排开关是否开启均生效;关掉 `spawn_agent` 自动消失)。该段**不进 `BuiltInPrompts.System`**,避免模型派生子 Agent(`Scout`/`Worker`/`Plan`/`Reviewer`)拿到与自身角色冲突的提交归属指令或因结束回合而孤立回执(见下条投递规则:空闲的模型父级不会被回执重新唤醒)。口径(见 R12)与操作边界:耦合紧、有先后依赖或一步就能做完的事自己做;任务自含(子 Agent 看不到父对话);同一工作区里并发的 Worker 不得分到重叠文件,且跳过会争抢构建产物的共享全量构建/测试、留给父级汇总后统一执行;**对同一批文件/模块的后续追问、补查或返工优先复用同类型已完成子 Agent**（把回执头行的 agentId 当作 `resumeId` 传回确定性续跑并沿用原模型，或在同生效模型——默认或相同覆盖模型——的 `task` 中点出关键文件名以匹配自动复用门控，仅写增量指令；确需干净上下文传 `fresh: true`）；`spawn_agent` 描述与回执同步提醒并发子 Agent 的回执按完成顺序逐个唤醒父会话,须核对全部已派生 id 均已回报后再集成、校验或标步完成/提交。
  - `spawn_agent` 按 `<kind>-<n>` 登记实例;同类型共享前缀,可按 id 续跑(同类型且当前未在运行)。
  - **一个事件一条投递路径。** 子 Agent 比生出它的那个回合活得久(`spawn_agent` 不等待),所以它的 sink 只投一个目标:宿主给了会话口(`AgentHostOptions.SessionEvents`,由 shell 提供)就只投会话口,只有没有会话口(脚本、测试、bench)时才退回启动它的那个回合的 sink。两者不并联:一次事件到两次,消费端既区分不了「重复投递」和「同一 agent 真说了两遍」,还会把一次 run 的两条路径彼此重排。
  - **作用域是会话的 Agent 树。** 同一个 `AgentHost` 的登记表里有根派生的实例,也有每个 Agent 会话派生的实例,三者不是一个池:自动复用、`resumeId` 续跑与 `subagent_steer`/`subagent_followup`/`subagent_stop` 只认发起者自己那棵树里的实例,别人的 id 按未知/不存在处理。归属按 spawn 时的 `ToolContext.SessionId` 记在实例上——那里正是发起者的会话(根,或用户驱动的 Agent 会话;模型派生的子 Agent 自己不能再派生,不存在别的树),重启后由 `sub_agent_state` 按存储的父子链还原同一边界。
  - **没给 `resumeId` 时自动复用**:先在同类型、**同一生效模型（默认或相同覆盖 `ModelSettings`）**、模型自有、未禁复用、当前空闲、同属一棵 Agent 树、上次 run 结束不超过 `AgentOptions.SubAgentReuseWindow`(默认 1 小时)且**已有有效助手上下文**（至少一条含非空文本或工具调用的 assistant 消息，避免选中首轮失败/空输出的空壳）的子 Agent 里挑,按 `SubAgentAffinity` 打分——新任务与候选历史里**所有 user/assistant 文本块**共享的文件名各 3 分、词各 1 分(工具调用与工具结果不读,围栏 ```json 报告块也不计;拉丁词按 ≥3 字符去停用词计,汉字段按相邻两字成词计)——取最高分、平局取更晚结束者;分数低于 `SubAgentReuseThreshold`(默认 2)就新开。候选打分每次 spawn 现场扫一遍,不常驻缓存。
  - 命中或显式续跑时工具结果首句写 `Resumed <kind> '<id>' (session ..., keeping prior context)...`（`Reviewer` 经管线续跑时首句写 `Review resumed: Reviewer '<id>' (session ..., keeping prior context) is reading ...`）；可选 `fresh: boolean`（默认 `false`，与 `resumeId` 互斥，对 `Reviewer` 同样适用）跳过本次自动复用候选挑选并新开实例（新开实例之后仍可被复用）。
  - `reuse: false` 的调用方既不挑候选、其孩子也不进复用池(自动化 `SpawnChildAsync`:它的孩子不是任何人接下来的任务;这类 child 由调度器记名,显式 `resumeId` 仍可续);`spawn_agent` 的 Reviewer 始终经 `ReviewRunner` 管线运行，默认参与同生效模型自动复用，同时支持显式 `resumeId` 与 `fresh: true`(它带着自己读过的上下文与上一次结论，仍由管线重算变更集/delta 并按本次 run 的文本解析新结论——续跑的 Reviewer 这一轮不写结论就是 `Unstructured`,上一次的 approve 不会顶上来);带 `model`/`provider`/`thinking` 覆盖的 spawn 同样参与自动复用，只匹配生效 `ModelSettings` 完全一致的候选（不同模型不复用）；显式 `resumeId` 仍与模型覆盖互斥。
  - **重启后仍可续跑**:子 Agent 的 agent id、kind、模型设置(模型/provider/思考档/输出上限)、上一轮结束时刻与 `reusable` 写进侧表 `sub_agent_state`(spawn 写一行、每个 run 结束重写;走存储的单写队列,关进程前 `DisposeAsync` 把它排空),建 host 后由 `SubAgentScheduler.RestoreAsync(rootSessionId)` 重建为实例——历史经 `SessionHistory.LoadAsync`、模型取库里那四个字段、id 计数器推到已用最大值之后。窗口外、`reusable=0`、kind 已不存在、历史读不出的行一律不恢复(进历史菜单);用户驱动的会话不用此表(它自带会话行)。
  - **host 重建不丢活名单**:prompt 热重载为同一会话重建 `AgentHost`,`SessionRuntime.Build` 调 `SubAgentScheduler.TakeOverFrom(旧 scheduler)` 把 `instances/owners/finished/lastFinishedAt/notReusable/counters` 接过(仍在跑的实例留在旧 scheduler——热重载本就在有子 Agent 运行时拒绝重建),所以重建后第一次 `spawn_agent` 仍能续跑之前那个 child,新派生的 id 也不与活着的重名。
  - `spawn_agent` 另收可选 `model`/`provider`/`thinking`：`AgentHostOptions.SpawnModels`（App 实现，Core 不认模型目录）把它解析成完整的 `ModelSettings`，匹配走 Core 的 `ModelResolver`（精确原文 → `ModelIdRules.Normalize` → 快照后缀双向 → 包含；多命中一律列候选、绝不猜），`provider` 先按 id/显示名收窄，thinking 由 App 夹到 `ThinkingStepsFor(model, providerId)` 接受档并在回执注明；覆盖只作用于这一次 spawn、不写 `settings.json`、与 `resumeId` 互斥（续跑沿用实例原模型）,**对 Reviewer 种类同样可用**;不带覆盖时,种类当次运行用的模型/推理强度由宿主在每次 spawn 现读（设置页保存后,已开会话的下一次 spawn 就用新值;运行中的实例与根会话不变）,现读的模型与候选不同时不自动复用。宿主没有该回调时工具定义不含这三个参数。
  - 活跃 Agent 计数覆盖整棵树;父 Agent 等待子结果时交还名额。
  - **`spawn_agent` 一律异步**（没有同步/阻塞模式，也没有那个参数）：它立即返回「已启动、尚无报告，报告稍后以会话回复消息回来」并给 `agentId`/`child session id`，父回合不再阻塞，**用户也能在这一轮之外给它新任务**。模型能调的工具里只有 `spawn_agent` 会派生 Agent(它的 Reviewer 种类就是评审入口,带 `review.stepId` 即步骤评审)；唯一还在用阻塞的 `SubAgentScheduler.SpawnAsync` 的是不发生在模型回合里的自动化（`AgentHost.SpawnChildAsync`，它要的正是孩子的结论）。子 run **不链在发起它的那一次调用/回合的令牌上**，只能由 `subagent_stop`、会话停止（`SessionWorkspace.Cancel` → `SessionRuntime.StopBackgroundChildren` → `SubAgentScheduler.StopBackgroundRuns`：按调度器自己的 `backgroundRuns` 登记表逐个 stop，不看 App 的子 Agent 行；同一调用同时关掉「之后再接受后台派生」，运行时拆除也走它）、或用完自然结束。
  - 完成时以**回执消息**进父会话：`SessionReplies.BuildChildReport`（同 `SessionReplies.Marker`，头行 `<system-reminder>会话回复 · 子 Agent <agent-id> (<kind>) · 状态 · 任务: read_session {"fromSeq":a,"toSeq":a}[ · 可复用]</system-reminder>`（开头就用 agentId 命名孩子、括号里是种类，`agent-id` 为空时只写种类；id 只出现一次且不截断，复制即 `resumeId`）——`a` 是父会话里那条 `spawn_agent` 调用所在的 assistant 消息，宿主自己起的评审没有派发消息、头行不写 `任务:`，为什么不搬任务摘要见 forge-core-sessions「回程回执」；可复用标注仅对满足复用条件的子 Agent（模型自有、未禁复用、实例仍在活跃表且未超出 `SubAgentReuseWindow` 窗口、种类仍在目录中且有可用工具、并已产出有效助手上下文，含 `Reviewer`）附在头行末尾（不再重复 id；`spawn_agent` 描述说明把它当 `resumeId` 传回）；报告 4000 字符/250 行封顶、超出转 artifact；无 artifact 时用 `SessionReplies.Cut` 截断并保留「已截断」说明，**绝不让构造失败丢掉回执**；状态行带真实的停止/失败原因，`SubAgentOutcome.Reason` → `BackgroundChildReport.Reason`）。
  - **空文本即失败（R14）。** `DriveToEndAsync` 在 run 正常结束（未被停止、未抛错）后发现文本为空时，把该 run 记为错误结果：回执状态行写失败、原因行写 `the sub-agent ended without any text`、报告为一句可执行的失败说明（重新启动或收窄任务），并补一条 `AgentFailed` 让子 Agent 行也显示这次失败。run 自己的 `Finished` 事件仍按 Completed 发出——那次驱动本身是正常的，错在结果为空，所以错误只落在调用方读到的结果上。对全部后台子 Agent 生效（含评审：Reviewer 一个字都没回的 run 由它判为失败，评审侧按 `Failed` 结论记，不再有「完成但报告为空」的形态）。
  - 投递由 `AgentHost.DeliverBackgroundReportAsync` 决定：root 与用户驱动的子会话有 App 接缝，走 `ISessionMessageEndpoint.DeliverReceiptAsync`（去向见 forge-core-sessions「回程回执」）；模型自己派生的子 Agent 没有标签，回报直接进它的实例——正在跑就进同一个插话队列，空闲就追加进内存历史与 store；没有 App 接缝（脚本/测试）时父实例内存与 store 照写。**步骤评审走同一条后台路径**：带 `review.stepId` 时在启动前记一条 pending（`StepReviewLedger.MarkReviewPending`），报告到达前步骤门禁以「评审还在跑」拒绝标 done（见 forge-core-sessions「步骤完成门禁」）。**停与拆**：普通停止按父会话取作用域（根标签 = 整棵树，Agent 会话标签 = 它自己派生的那些；草稿还没拿到自己的会话 id 时作用域为空），不停用宿主；只有运行时拆除（`SessionRuntime.Dispose` → `CloseBackgroundChildren` → `CloseBackgroundRuns`）才关掉新派生，并且同样逐个 stop。**派生与停止的竞态**：派生先记下（全局 / 按父会话）两个停止代数，`PrepareAsync` 里发生的停止由登记时的比对拒掉（不启动、实例进不可复用名单）；已登记但 `SubAgentRun` 还没挂上的 run 进 `backgroundStopPending`，由 `Attach` 在同一个锁里兑现停止。**残余插话**：模型所有的 run（根、模型派生的子 Agent）结束时、释放实例 gate 之前，`PersistLeftoverInterjectionsAsync` 把循环没走到边界的插话写进存储与内存历史；有 App 接缝的根与用户驱动的子会话仍由各自标签收回队列。
  - 子 Agent 不应超出父 Agent 的工具集,但不做强制:父为子 Agent 且声明了 `tools` 时,若子声明了父没有的工具,`spawn_agent` 向事件流发一条 `AgentNotice` 提示用户(根 Agent 的工具面不可知,不比较)。
  - 树内并发上限默认 4、可调到 1–16(`AgentRuntimeServices.SubAgents` → `AgentOptions.MaxParallelSubAgents`,每回合前经 `AgentHost.SetMaxParallelSubAgents` 应用到活的宿主:扩容立即唤醒排队中的 Agent,缩容不打断已在跑的一轮)。
  - 该工具只对能派生的 Agent(根会话与用户驱动会话的顶层 Agent,`depth == 0 || isUserSession`,仍在结构性上限 `MaxSubAgentDepth` 内)隐式可用,Agent 定义无法关闭它;模型派生的子 Agent 不持有它,`SubAgentScheduler.PrepareAsync` 也拒绝从它们发起的派生(错误结果、不启动 run);要停止派生就关掉 `spawn_agent`,已在跑的子树仍可用 steer/follow_up/stop 管理。

**投递时机。** 子 Agent 报告、会话回执与用户插话走**同一条回合内消息通道**，时机由 `AgentLoop` 的两次排空决定，与父会话是谁无关：每个工具批次的结果落库之后、下一个模型请求之前排空一次（`DeliverInterjectionsAsync`），回合本来要结束（assistant 无工具调用）时再排空一次——第二次拿到任何一条就补一轮，既不 settle 台账也不发 `AgentTurnCompleted`，只有队列空才真正收尾。排的是**插话收件箱**（`AgentInstance.TakeInterjections`），不是 App 里排队等待的普通消息——那些是下一条任务，回合从不替用户消费它们。所以父会话总在**下一步规划之前**读到刚完成的结果，不会带着已经过时的判断继续；两次排空之间到达的消息让回合正常结束，它成为下一条任务（会话空闲就起一轮，空闲的模型派生子 Agent 不被唤醒）。排空不看来源：报告、回执、用户插话按到达顺序合并成一条 user 消息（`Interjection.Merge`），交付形状就是一条 user 消息，不做 `tool_result` 附加块。**回执来源**：折进回合的回执带 `Interjection.FromSessionId`，交付时记进 `AgentInstance.AnsweredSessionIds`，投递守卫见 forge-core-sessions「回程回执」。

**空完成是缺陷,不是结束(R14)。** 一次 `MessageCompleted` 里的 assistant 消息既没有文本块也没有工具调用时,模型什么也没说要也没说要做——把它当合法回合结束,交回的就是一个"已完成"但答案为空的结果,调用方分不出它和真的做完了。真实事例:一次评审的子 Agent 花了 18,905 个输出 token,最后一条 assistant 消息的 `content` 是空数组,会话仍报"完成"、报告为空。所以循环在这里抛可重试的 `ProviderException`(与 `HttpChatProvider.Truncated()` 同一类适配层缺陷),由既有的 `AgentFailed` 路径把真实原因交给用户。**边界**:判定放在回合真正收尾处,即控制项(`ContinueWithControlAsync`)与插话排空(`DeliverInterjectionsAsync`)都判过之后——排空拿到消息时回合还要继续,那一轮的"空"只是模型被追问了一次,不是空答案;空白字符组成的文本算空。带工具调用的空文本不算:`calls.Length > 0` 时回合本来就要执行工具。

**子 Agent 控制。** 每次 spawn 是一个 run,有独立 `CancellationTokenSource`(链到父 run 令牌),`subagent_steer`/`subagent_followup`/`subagent_stop` 与 UI 停止按钮共用 `AgentHost.SubAgentControl`(`ISubAgentControl`)。
- 转向在工具批次边界生效:已发出的调用跑完,剩余未开始的调用补 `skipped: the agent was redirected` 错误结果(历史保持合法),指令作为下一条 user 消息注入;边界前的多条转向合并为一条消息、一个事件;批后无剩余调用时按丢弃 0 交付。
- 后续指令在子 Agent 本应结束(assistant 无工具调用)时注入并继续;若追加前已有非空无工具调用答复,按完成顺序保留并拼接到最终答复之前(`steer` 则替换当前阶段答复),避免 follow-up 覆盖先前的核心结论。排队期收到的转向/后续指令合入初始任务。
- 停止只取消该子 Agent:待决工具补 "Cancelled.",待决审批被取消释放;父 Agent 收到**非错误**结果 "Sub-agent '<id>' was stopped (<reason>). Partial output: …",由父决定后续。
- 生命周期 Started(父发出)→ 仅在确实等名额时 Queued → Running → 每个 run 恰一次 Finished(在调度器 `finally` 中,含异常与父取消;父取消记为 Stopped "parent cancelled")。用量为本 run 增量,耗时从 spawn 起算。
- `runs` 只保存运行中的 run,结束即移除并释放其 CTS 与父令牌注册;已结束 id 记入紧凑集合 `finished` 以继续返回 `AlreadyFinished`;`instances` 保留活跃与窗口内实例以支持按 id 续跑,但闲置且超过 `AgentOptions.SubAgentReuseWindow` 的可复用模型子 Agent 会被淘汰以回收历史内存(与重启 `RestoreAsync` 窗口语义一致,不复用其 id,也不移除 `finished` 标记)。

### 循环拥有型回合(ACP)

**形状。** ACP 供应商(见 `forge-acp`)自己跑完整循环,FORGE 仍跑 `AgentLoop`:一次 `session/prompt` 被段映射器切成若干条 assistant 消息(文本/思考 + 0..n 个工具调用),每条消息的工具调用不查 FORGE 工具注册表,而是交给外部工具桥等待 agent 报来的结果;结果写成 FORGE 的工具结果块并落库。只有 prompt 真正结束才允许产出无工具调用的段(否则 FORGE 会当回合结束);prompt 结束而无文本时由适配器产一条占位段,不触发 R14 的空完成异常。

**不拼 FORGE 提示词。** 这类回合 `BuildRequest` 不拼系统提示与工具定义,不跑提示指纹与缓存断点;不向 agent 注入 FORGE 系统提示/项目指令;不产生每模型请求的用量,只取 `session/prompt` 的结果作为本轮 `MessageCompleted.Usage`,缺的字段未知/0。

**显式关闭的自愈与协作机制。** 上下文压缩(自动与手动)、溢出重发、模型回退重发、无进展收尾与提醒、`ElapsedReminder`、回合内插话交付、控制延续、托管上下文重载对这类回合全部关闭:agent 自己循环与压缩,FORGE 的判定会把仍在跑的 prompt 提前结束或与 agent 的状态机错位。用户插话不打断进行中的 prompt,排为下一条 `session/prompt`。这些关闭只作用于循环拥有型回合,普通 HTTP 供应商回合照旧。

**审批只有一处。** 循环把「`Policy.Evaluate` + `IsApprovedAsync`」组成一个委托绑给桥(保留 `approvalGate` 的逐张放行与宿主释放期拒绝语义),桥在 JSON-RPC 读泵上调用它以按时应答 `session/request_permission`;循环分支不再对 provider 拥有型调用评估策略。权限请求的映射、选项选择与域判定见 `forge-acp` R6;域判定词汇(`CallScope` 与 shell 片段规则)在 `Forge.Abstractions`,与 `Forge.IO` 共用一份。

**按调用来源标记,不按工具名。** provider 拥有型调用带来源标记,四处据它判断:目录授予(`OutsideDirectoryGrants.Offer` 返回 null,不给「本会话允许此目录」)、改动快照(R15:`MayChangeTree` 取前后快照,改的文件进 `[changed]` 与评审输入)、账本证据(`TurnLedgerEvidence` 计入)、审批不重复评估。工具名名单只继续服务 `antigravity` 与内置工具,不枚举 agent 的工具名。

**会话状态。** 每会话一个通道与一个 ACP 会话状态(`provider_sessions`),挂在会话运行时上;续接、作废与摘要回灌见 `forge-acp` 与 `forge-core-storage`,生命周期归 `forge-core-sessions`。ACP 供应商只在根会话可选(见 `forge-app-settings` 的共享谓词)。

### 工具热加载与审批路径

**工具热加载(`ToolSurface`)。** `AgentHost.ReplaceExternalTools` 发布不可变快照 `ToolSet(版本, 注册表)`(`Volatile` 读、只在发布时加锁、版本单调);同名时内置优先、外部静默丢弃。循环在每次模型请求前和每次查工具前取当前快照:版本未变复用同一 `Definitions` 数组实例(零分配,提示词缓存不变),变了才按白名单/深度重建,所以批准后的下一次模型请求(同一回合内也是)就能看到新工具;代价是该会话提示词缓存失效一次。工具开关:`AgentHost.SetDisabledTools`(或 `AgentHostOptions.DisabledTools` 初值)给 `ToolSurface` 一个禁用名集合,发布快照时内置与外部工具都按它过滤;集合与现值相同(`SetEquals`)时什么都不发布、版本不变;外部替换后禁用集合仍然生效。被禁用的工具不出现在请求里,回合中途被关掉后模型再调用会得到错误结果。`AgentHost.AllTools` 列出全部内置与外部工具(含已禁用的);**某个 agent 真正会收到什么,只由 `AgentHost.SelectTools(定义, 深度, 是用户驱动的会话)`给出**——它是白名单/深度规则的一次应用,`PrefixFingerprint` 与 App 的资源窗口都读这一处。返回的 `ToolRegistry` 把「持有」与「这一次发给模型」分开:`Tools` 是发出去的,`Scripted` 是持有但只能在 `run_code` 里调到的(宿主级外部集合已被 `Place` 摆好)。设置页的工具目录是应用级清单,不经宿主。`AgentLoopServices.Tools` 的类型是 `ToolSurface`。

**扩展工具仅限根 Agent(见 forge-core R9)。** `ToolRegistry.Select` 对子 Agent 一律剔除(无论 `ToolNames` 为 null 还是显式列出),派发查找走同一份选择结果;工具自身在 `ToolContext.AgentDepth > 0` 时也拒绝并返回错误结果。

**审批:策略只求值,边界由调用方算。** 判定顺序见 forge-core R2,`DefaultApprovalPolicy` 实现它;档位是 `Func<ToolPermissionMode>`(每次求值现读,改设置不用重启)。`Scope` 不是策略算的:调用方(`AgentLoop`、`ExtensionHostClient` 的 `host.tool_call`)用 `ToolScopes.Of` 写好——工具可实现 `IToolCallScope` 给出精确答案,否则退回参数扫描;`ApprovalRequest.Scope` 是必填参数(无默认值),漏算一处编译不过,而不是静默按域内放行。路径比较按 OS 大小写规则、不探测文件系统(macOS 大小写不敏感的写法会被判域外 → fail-closed 到 `Ask`)。被允许的域外调用由调用方在 `ToolContext.OutOfWorkspaceAllowed` 上标记,工具层才可越过工作区。

**审批门按 `AgentLoop` 串行化 `Ask`。** 进门与否由 forge-core R2 的判定顺序决定:规则表先于只读放行,所以被规则表配成 `Ask` 的只读工具同样进门(随附规则里没有这类条目,但不变量不依赖这一点)。一个循环发起的 `Ask` 经 `AgentLoop.approvalGate` 逐张放行:一张卡 `await` 期间,同一循环里另一条 `Ask` 在 `IsApprovedAsync` 里排队(免审批的调用不受影响,照常并发)。同批次的写/执行调用本来就依序执行(见「循环」),所以门管的是**并发 run 之间**的叠卡,不是同一批次的并行度。门的作用域就是一个循环,**包括它驱动的用户驱动子会话**(`SubAgentScheduler.Runner` 即 `AgentLoop.RunAsync`),因此子会话的 `Ask` 会排在根会话那张卡的后面——这是有意的取舍:同一循环里绝不同时摆出两张卡。它与卡片层的能力不矛盾但也不是同一件事:审批队列是非模态叠加层,**可以同时显示多张卡**,插件与工作流的 `host.tool_call` 经 `SessionToolCallRouter` 直达 `SessionApprovalHandler`、**不经此门**,每张卡各占一份等待并各自标注来源会话;forge-app 的「不阻塞其它会话」说的是这一层。

### 托管上下文与确定性折叠

**模型的历史区就是托管上下文。** 请求里的历史部分是每轮一条 entry 的累加，**一条 entry 是三条消息**：任务文本发 `user`（`ManagedContext.RenderTask`，原样不截断），回复发 `assistant`（`ManagedContext.RenderReply`，原样、前面不加任何标题或粗体标签），收据发 `tool`——一个 synthetic 的 `evidence_receipt` 调用（参数只有 `turn`）加它的结果（`ManagedContext.RenderReceipt` 的 JSON）。

**为什么收据走 `tool`。** `tool` 是协议里**模型写不出来**的角色,收据放在它的结果里结构上不可能被模仿;wire 上与真实工具结果同形(`assistant(tool_calls)` → `tool`),所有适配器不需要改动,网关也接受。这条调用不对模型声明(`ToolSurface` 的 dispatch-only 工具:能按名解析、不进 `Definitions`),但**真的实现了**——模型若把它从历史里抄出来调用,拿到的是这一轮真实的收据 JSON(`evidence_receipt`,`turn` 可省 = 最近一轮),而不是"未知工具"。

**收据的键就是工具参数的键。** `{"turn":3,"seq":"9-14","reads":[…],"writes":[…],"specs":[…],"failed_calls":1,"ctx":"62%"}`：`turn` 是 `read_session`（scope `turns`）的 `fromTurn`，`seq` 是它（scope `messages`）的 `fromSeq`/`toSeq`，`reads`/`writes` 分别是这一轮读过与改过的文件（同一路径只进 `writes`），`specs` 是它碰过的 spec；为空时整键省略。`reads` 最多点名 10 个，其余只计数 `"readsMore":N`（`writes` 不截断，取「证据由 harness 生成」那组路径）。`end`（仅在轮不是自己结束时出现）是 `cancelled`/`failed`/`limit`/`stalled` 之一：被截断的回复在模型看来与写完的回复无异，所以收据明说它只是被切断前说过的话；正常结束与 `awaiting_input` 的轮不写这一键。`messages` 是这一轮里**除开场消息外**的其它 user 消息（空闲期送达的子 Agent 回执、回合内插话、steering）**以及非错误、非 `cancelled`/非拒绝的 `ask_user` 问答摘要**，每条是 `{"seq":N,"text":"…"}`：普通 user 消息是折成一行、最多 80 字符的预览，`ask_user` 问答记在工具结果消息的 `seq` 上（剥除讨论指引尾注、将对应 `ask_user` 调用参数中的问题正文与选中选项的 `description` 配对附在题头与答案旁、无调用参数或未匹配时退回原结果行、以 `ask_user: ` 开头、最多 500 字符、均不切断代理对），整条用 `read_session {"scope":"messages","fromSeq":N,"toSeq":N}` 取；最多预览 5 条，其余只计数 `"more":N`。`failed_calls`（仅 `> 0` 时出现）是本轮工具返回 `IsError` 或 `shell` 非零退出/超时的次数（含 `run_code` 内层调用）。`ctx`（有可用窗口时出现，旧行 NULL 省略）是回合结算时持久化的一次性上下文占比快照 `"<N>%"`（对 `settled`/`stalled` 轮按新入口加入后的受管上下文计算、对开放尾保持原样计算，均夹到 `0–100`），历史收据字节因此永不随后续请求漂移。只给预览不给全文：这类消息既有短句也有很长的回执，回执的结论本轮回复已消化，全文每轮累积会白烧 token，完全丢掉又会让模型不知道有过这条消息或用户的选择。预览在结算时从实例内存读出（`TurnLedgerEvidence.UserMessages`，不查库）并写进行的 `messages_text` 列（最多 20 条），所以已结算的 entry 字节不再变化。`RenderEntry` = 任务 + 回复 + 收据三段的拼接，是 `read_session`（scope `turns`）与折叠测量用的唯一整条文本。原始执行照旧存 `messages`（结果仍按转存阈值转 artifact），只作为证据，不进跨轮上下文。

**轮内不受托管化影响。** 一个回合从第一个请求到最后一个请求，模型看到的都是本回合的真实交换（user、assistant+tool_calls、工具结果、插话与 steering），逐字完整：不裁剪、不收据、不摘要——唯一例外是过回合内线时的「轮内收缩」。托管上下文只替换**已经结束的轮**的呈现。

**每轮开头重建，且只丢"已关闭轮"。** `AgentLoop` 在回合开始时（写开场消息之前，无进行中轮）用 `ReloadManagedAsync` 从 `turn_ledger.ListLiveAsync` 重建历史（已折叠的行只带编号、seq 区间与状态，**不读文本列**，文本由 `ListRangeAsync` 给 `read_session` 按需取）：若有前次异常中断残留的末尾 `pending` 行，先按存储里 `from_seq` 起已落库的消息收口为 `failed`（记下实测 `to_seq` 与末条 assistant 输出）；再输出折叠块（若有）+ 每个**已关闭**轮的 entry，然后**逐字保留 seq 高于最后一条已关闭轮的所有消息**——回合进行中折叠时那就是本回合的开场消息、工具调用、工具结果与 steering（折叠绝不能改写本轮已产出的东西），回合开始时那就是空闲期送达的回执/插话。

**开放尾（`ManagedContext.ClosedCount`）。** 行按轮号排列，末尾的开放尾不渲染、不折叠、不计入 `LastSeq`：可选的末尾 1 条 `pending` 行（进行中的轮），往前可选 1 条紧邻的被 harness 截断且产出过交换的轮（`cancelled`/`failed`，以及旧库里的 `limit`；若 `ToSeq <= FromSeq && AnswerSeq == 0 && ConclusionText.Length == 0` 即零输出空截断轮，直接视为已关闭并在渲染时跳过，不把孤立开场提问重复带入下一轮或破坏下一轮首块缓存前缀），再往前紧邻的连续至多 `ManagedContext.MaxOpenQuestionTurns`（3）条 `awaiting_input`（待输入/待审批的提问轮）。触发 `awaiting_input` 的确定性与启发式条件（模型自行停下且未再有用户插话或非只读实作工具）：(1) 本轮最新一次 `ask_user` 返回讨论请求或被用户忽略；(2) 本轮触发了 `PlanApproval` 等待审批拒绝或带审批门时写入计划摘要等待确认；(3) 最终纯文本回复的最后一段非空非代码块正文以 `?`/`？`（允许末尾引号/括号/Markdown 强调闭合）结尾。这些轮原样带进下一轮——调查读取、`ask_user` 部分选择与提问原文都在——既保留 KV Cache 前缀，也避免用户答复或批准计划后模型重新调研；最多保留 3 轮连续提问，`stalled` 轮是关闭的，下一轮正常 `settled` 后整段开放尾在下一次重建时整体关闭为 entry（此前提问轮留下的 `ask_user` 回答继续经 `evidence_receipt.messages` 跨轮可见）。台账的 from-seq 不看这条视图边界而看最后一个**已结束**轮（`AgentInstance.SettledSeq`），所以续跑轮的 seq 区间不与开放尾历史轮重叠。store 里多出来的消息（本进程恢复的会话）按 seq 并入，实例自己持有的副本优先；并入后经 `ManagedContext.Paired` 去掉没有紧跟结果的工具调用与没有调用的结果。收据 JSON 的路径一律按 JSON 转义。同一进程与重开标签走同一条规则（`SessionHistory.LoadAsync` 的 ledger 分支），两处看到的历史逐字节一致。

**折叠。** 过线（回合首请求用 τ、回合内用 ε）时**把除最新 `CompactionPolicy.KeepRecentTurns` 轮之外的已结算轮全部折进折叠块**（默认 `ManagedContext.MinRecentEntries` = 3，设置页可调 1–10；轮是整体折或不折，所以按轮数而不是 token 数）。没有"折到百分之几"的目标线：每次折叠都要重写整个请求前缀，折叠次数才是要省的；想多留原文就调大轮数。折叠是纯代码：`MarkFoldedAsync(session, throughTurn)` 一次单调 UPDATE（折叠区间只增不减），随后一次重渲染；**零模型调用、零摘要**。折叠块固定三行：

```
[--- compacted: turns 1–30 · seq 1–18640 · 30 turns · body not in context ---]
[--- retrieve: read_session {"scope":"turns","fromTurn":1,"toTurn":30} ---]
[--- originals: read_session {"scope":"messages","fromSeq":1,"toSeq":18640} ---]
```

它**不聚合任何内容**——不聚合"做完了什么"（那是变相摘要）：折叠块只有范围与两个指针,没有 `unresolved`，尺寸不随被折轮的内容变化。**第一行末尾的 `body not in context` 明说这些轮的正文已不在上下文里**，块里两行 lookup 就是取回入口——折叠只把正文移出视图,没有把它移出会话。**entry 也不承载“每轮记忆字段”**：要留下的持久信息由那一轮的回复本身与仓库（SPEC / TODO / `reports/`）承担。**为什么按消息拆开（而非一条）：缓存单元是按消息切的。** 网关类提供商比对提示缓存的最小单位是**一条消息**（相邻同 role 的消息还会被合并成一条），一条 entry = 一条消息时整段历史就是一个不可分的大块，新一轮多一条 entry，前 21.5k 的 system+tools 一个都不命中；拆成三条后的命中率与实测条件见「缓存的实测事实」。

**模型侧的图例（每请求一次，托管模式下）**：`AgentLoop.BuildRequest` 把 `ManagedContext.Legend` 作为请求的第一条消息，为紧缩去重的单块 `Session Timeline & Memory Contract`，说明：(1) 轮后中间调用与原始输出移出上下文，每轮收口为 `user` 任务 + `assistant` 回复 + `evidence_receipt` 工具结果（数据而非文本），`turn`/`seq` 分别用 `read_session` 的 `turns` scope 与 `messages` scope 完整示例回读，涵盖 `end`、`reads`/`readsMore`、`writes`、`specs`、`messages`/`more`、`failed_calls`、`ctx` 及 `[--- compacted: ... ---]` 回查（不猜测，用 `read_session`/`search_session`/`read_artifact`）；(2) 回复同时写给用户和未来的自己（简洁散文、不堆空标题、不复述收据清单或大段代码日志；按需记录验证结论、死胡同、符号锚点与决策理由、未决状态）。**它属于请求、不属于视图**：放在视图里时第一轮还没有 entry 可渲染，第二轮突然带上图例，而写方会把相邻同 role 的消息合并成一条——历史第一块从"提问"变成"图例+提问"，那一轮每个请求都因此整段重读。放请求层后这一块从第一个请求起就恒定；无 ledger 的宿主（脚本、测试）完全不发。图例是固定字节，改它等于一次性清掉所有人的历史前缀。

**图例、折叠块与第一条任务都是 `user` 消息**,会被合并成一块:稳态下没有代价,折叠发生时这一块整体失效。

条目里的任务与回复都**逐字**进入请求视图，不裁剪：超长的提问、超长的报告都原样带进后续每轮。一段剪短的 assistant 消息是**模型没写过的过去**，它分不出哪条是残缺的，只会按首尾把中间补齐并当真。篇幅因此由生成侧负责（系统提示：结论先行、文档型产出落 `reports/`），历史预算由折叠负责，`read_session`（scope `turns`）仍是折掉那一轮的取回入口。确定性不变：同一份行永远渲染成同样字节。

**轮内溢出。** 撞窗口时走同一条折叠(加大折叠区间、降到 1),再走「轮内收缩」的阶梯,重发那一次请求一次;仍被拒(最新一批自身就超窗口)才以原 provider 错误失败。拒绝写明了窗口 L 时(`ProviderErrors.TryReadContextLimit`：OpenAI 兼容的 `maximum context length is L tokens`，提示大小 P 取 `P in the messages`，没有就取 `resulted in`/`requested P tokens`；Anthropic 的 `prompt is too long: P tokens > L maximum`)，L 记在实例上(`CompactionState.RefusedWindow`，按 provider+模型，只在进程内；由它算不出预算——比输出预留还小——时不记，沿用目录窗口)，此后该实例该模型的预算与上下文仪表都用它与目录窗口中较小的一个，目录未知时由它补上；只收窄不放宽。同时写明 P 时，L 按“被拒请求的本地估计 / P”换算成本地估计的口径，阶梯收到回合内线以下即停；只有 L 没有 P、或什么数字都没有时，出错的正是本地估计，阶梯走到底。

**轮内模型回退。** 模型派生的子 Agent 与评审（`Depth > 0` 且不是用户驱动的会话）的请求被提供商判为「模型不可用」（分类见 `forge-core-providers` 的 `ProviderErrors.IsModelUnavailable`）且这次请求还没收到任何内容事件（本地预算等待与重试等待不算内容，与溢出重发同一个 `received` 判定）时，循环向宿主问一次 `AgentHostOptions.ModelFallback`（Core 不认模型目录，App 实现：按种类给出回退设置与下限档位——`Reviewer` 取 `high`，其余至少 `medium`），拿到就把该实例的模型换成回退设置、重取提供商并把这次请求重发一次；实例从此跑在回退模型上（模型键控的压缩状态按 `ModelKey` 自然失效，自动复用的同模型全等匹配随之不再命中它）。每个实例每次运行至多回退一次（与溢出重发各自计数）：回调缺省、答 `null`、回退模型与原模型是同一个（按 `ModelKey` 的提供商与模型判定）、或重发仍被拒时，原错误照旧失败；回调或取回退提供商自身抛错时记异常日志、实例不换模型、原错误照旧失败。回退**静默**：不发提示行，回执与工具结果不变。根会话、用户手开的 Agent 会话与循环拥有型（ACP）回合不回退。取舍：清单可能过时，启动前的核对（`forge-app-settings`）查不清时只剩这一次机会；再猜一次会把真实的权限/参数错误掩盖成换模型后的同样失败。

**检索。** 两个工具、一个 `scope` 分工固定:`read_session` 的 `turns` scope 按轮取回 entry 原文(与请求里同一次渲染),`fromTurn` 取收据的 `turn` 或折叠块的 `turns a–b`,一次最多 50 轮;同一个工具的 `messages` scope 按 seq 取回原始消息(`MessageJson.ExtractVisibleText`,省略内部 `ThinkingBlock` 思考正文以降低噪音,原始思考仍保留在存储中),头行回显轮号;`search_session` 的 `turns` scope 走 `turn_ledger_fts`,命中行是 `turn 3 · seq 7-9 · 0.83: <片段>`,`messages` scope 走消息全文索引(`MessageJson.ExtractSearchText`,同样省略内部 `ThinkingBlock`)。**读工具按条目边界分页**:装不下就在边界停,末尾附一条可直接照抄的 `next` 指针(原请求带了上界时指针带上同一个上界),绝不静默截断、不切开一条 entry;单条自身超 budget 时整体返回并转存 artifact。两者都只读本会话自己的存储:别的会话的 seq 与轮号不可达。

**三个量,同一种单位:字符。** 转存阈值是用户可配的 4,000–256,000(默认 32,000),`read`/`grep` 的单次返回与 `read_artifact` 的读取窗口都取它(`OutputBudget.InlineChars`/`ReadWindowChars`),所以数字与单位都只有一个;`read_session` 的页预算就取转存阈值(转存关掉时取 200,000),并由 200,000 **字符**硬上限夹住(`ReadSessionTool.MaxOutputChars`,不随设置变),单条超预算时整体返回再走转存。

**`read_artifact` 的口径。** `read_artifact` 与 `read` 同一套方言：`offset` 是 1-based 行号（**负数从末尾数**，`-400` = 最后 400 行），`limit` 是行数（默认 2000、上限 4000，再按 `OutputBudget.ReadWindowChars` 的字符窗口夹一次），输出以一条事实头行开头(`[--- artifact '<id>' · N lines · M bytes ---]`,从行内某一列起读时再加 `window starts at character K of line N`),正文只带行号与 artifact 自己的文字；一行本身超过窗口时用 `offset`（该行）+ `column`（行内码点列）续读，指针打印的正是这两项；按 1 MB 窗口扫行起点，不整块读出大文件；窗口按行边界（或单行超长时的码点边界）解码，不产生替换字符；越界 offset 报出总行数并说明是行号而非字节。**往上翻页不用自己算负偏移**:读到尾部或中间页时,尾注在 `next:` 之后给一条 `previous: read_artifact {…,"offset":<正数>}`,按本页实际显示的行数回退(窗口按字符停在行边界,通常小于请求的 `limit`,按请求回退会跳页)。**只能读本会话的 artifact**：别的会话的 id 与“不存在”返回同一句。

**旧会话。** 没有 ledger 行的会话（功能上线前建的库）走 `summaries` 摘要视图 + 原始尾部；新会话不再写摘要，`summaries` 只读，`/compact` 与溢出兜底走折叠。

### Turn Ledger

**回复是自由格式（起）。** 没有任何终结模板——没有 completion 槽位、固定节或解析器:模型只被要求好好回答,账本只记录这一轮**是什么、产出了什么**,不评判回复的形状,它需要的字段都来自 harness(任务原文、回复原文、证据、seq)。模板只会让模型把历史里 entry 的形状抄回来(自带 `**Conclusion**:` 与编造的 `seq:`),而它带来的那两个字段(`unresolved`/`next`)与 `todos` 表本来就重复。**结论**取回复正文本身,只 `Trim`,不剥任何标签或标记:收据在模型写不出的 `tool` 角色里,harness 不往回复形状里写东西,也就没有可被照抄的东西。

**证据由 harness 生成。** **读过**取 `read` 的 `path`,**改过**取 `edit`/`write`/`delete` 的 `path` 与 `copy`/`move` 的 `to`;`run_code` 的内层调用按同一规则计入(只计真的执行过的 `Ok`/`Failed`;**一个脚本读了多于 `AgentLoop.ScanReadLimit`(10)个文件即视为扫描,读取不计入**,写入照计);命令改动的文件:`shell` 调用与代码里含 `Shell(` 或提到 shell/bash 的脚本,循环在前后各取一次工作树快照(`AgentHostOptions.WorkingTree`),`WorkingTreeDiff.Changed` 得出的路径计入改过,同一份路径也以 `[--- changed N files ---]` footer 接在该次结果末尾(footer 不参与转存预览)。归属尽力而为:两次快照之间别的 Agent 或用户改的文件也会计入,git 忽略的产物不在其中;快照读不出就不记,不阻断调用。路径先归一(Trim、`\` 换 `/`、去掉开头 `./`);一个路径既读又改只进 `writes`。同一批里本会话自己的调用改过的路径(没失败的文件工具参数路径、脚本内层调用、命令前后工作树差)另经 `AgentHostOptions.SessionWrites`(`ISessionWriteJournal`)报给 App 的会话写入记录,供提交范围扣掉同一 worktree 里别的会话写过的路径(见 forge-core-sessions「会话改动边界」);写记录失败只记一行警告,不阻断回合。`spec` 取自 `spec_get` 的 `id`(按 `path` 查时取其 JSON 顶层的 `id`),`read` 结果以带 `id:` 的 frontmatter 开头时从文本里取,一律不读盘。指针是上一个已结算轮之后第一条消息的 seq → 轮末 assistant 消息 seq,展示名为 `seq: <a>-<b>`(不加 `#`);模型看不到也写不了 seq。收集不做任何文件 IO。

**写库。** 回复只存一份：settle 时 `Trim()` 过的回复原文（`conclusion_text`），渲染与窗口都直接用它；原始消息留在 `messages`（`answer_seq` 指回）。表形状没有迁移层：旧库删除 `forge.db` 重建。轮开始写 pending 行（`ITurnLedgerStore.BeginAsync`），轮末在同一条行上 settle（`CompleteAsync`）；`(session_id, turn_sequence)` 是主键，数据库约束保证一轮一行。轮号：调用方有自己号的（App 的回合，与它的 checkpoint/metrics 行同号）直接传入；没有号的（子 Agent run）由 `BeginAsync` **在同一条 INSERT 里分配并占用**（分两步会让两个写者拿到同一个号）。begin 失败时 settle 以 `TurnSequence = null` 补建终态行（store 自己分配号），并先重试一次 begin 把任务文本与归属补上；重试也失败时 `TurnLedgerCompletion.Opened` 带着 begin 记录走，store 在补建时用它的任务文本、provider/model/kind/depth 与 from-seq 写入——两次 begin 都失败也要得到一行带身份的记录；settle 更新已有行时也以 `Opened` 的 provider/model 覆盖这两列（轮内模型回退的轮记实际跑的模型），`Opened` 缺省时两列不动。异常轮（取消、失败、无进展收尾）同样 settle 成 `settled`。**settle 必须在 `AgentTurnCompleted` 事件之前发出**：转录收到轮末事件时就要能看到这一轮有台账行。

**harness 结束的轮不得冒名(见 forge-core R12)。** settle 取的是该轮整个 run 内全部已流出文本(一轮内可能有多个请求,每请求的展示缓冲会被清空,不能用它)。`AgentInstance.PartialText` 在零输出时会回退到上一轮已提交的答案(展示用途),拿它会让被取消的轮把上一轮的话记成本轮的答案;所以 harness 终止的路径(取消、失败、无进展收尾)不看回退文本,答案文本只存本轮真实流出的部分(可能为空)。

**性能与预算。** 请求构造路径不得因 ledger 增加每请求的分配——稳态增量 ≤ 1 KiB/请求;轮级写库 ≤ 5 ms/轮(含 FTS 写)。基准:`turnledger.evidence` 0.053–0.058 ms/op、16,896 B/op,`turnledger.write` 0.13–0.24 ms/op,`agentloop.dynamic` 稳态 +640–740 B/请求。

**台账即上下文。** 模型的历史区就是它的渲染结果(见「托管上下文与确定性折叠」)。状态是 `pending` 加六种终态:`settled`(模型自己结束)、`awaiting_input`(待用户输入/审批的提问轮)、`cancelled`、`failed`、`limit`(只在旧库行里)、`stalled`(无进展收尾)——只说轮**怎么结束的**,不判定回复合不合规范。列是纯文本,加状态不需要迁移。**异常轮的回复**取本轮最后一个说过话的请求的文本(`AgentInstance.RunText`),不是各请求文本首尾相接——后者会造出一句谁也没写过的话;无进展收尾的回复是收尾注记。

**缓存的实测事实(打真实端点,非推断;原始数据是本地实验目录 `artifacts/cache-exp/REPORT.md`,不入仓,结论以本节数字为准)。** opencode 网关把相邻同 role 的消息拼成一块,复用只从块 0 起连续匹配完整块,而**块 0 单独不计数**——system 之后那条消息一变,`cached_tokens` 就是 0,哪怕 21.5k 的 system+tools 逐字节没变;紧跟 user 再追加 user 也会并进同一块。DeepSeek 相反,是真前缀缓存:共享前缀、尾部不同也命中,`prompt_cache_key` 对命中无影响,同一形状两种都是 98%。所以"每轮首请求 0 命中"是**投影形状**造成的:一条 entry 拆成 `user` 任务 + `assistant` 报告后实测跨轮首请求 84%(整条 entry 都是 user 时 0%)。

**子 Agent 与回执。** 契约在共享的 system 层，所以根会话、用户驱动 Agent 会话与四个内置子 Agent 都遵循；**角色层因此只写该角色的工具面、产出的形状与专属约束，不复述 system 的规则**。子 Agent 回执的报告行取该子 Agent 的「结论」节（回执头行、状态行形状不变）。

### 工具结果、取消、图片与附件

**工具结果多块。** `ToolResult`/`ToolResultBlock` 持有 `Blocks`(只允许 `TextBlock`/`ImageBlock`,构造与 `init`/`with` 都校验;传入后视为不可变),`(string, IsError)` 便捷构造保留;`Content` 是拉平文本(单文本块即原串,多块按行拼接,图片为占位文案如 `[image: image/png, 12 KB]`),`Equals`/`GetHashCode` 逐块比较。`Text` 是工具自己的话(只含 `TextBlock`,逐行,没有占位),给**自己把图片送上线路**的适配器用;`HasImages` 判断结果里有没有图而不建列表。只有一层嵌套。持久化:`tool_result` 恒写拉平后的 `content`,仅当块不是“恰好一个文本块”时多写 `blocks` 数组;旧行与旧读者照常工作,不升 schema。`AgentLoop` 的溢出归档只处理文本、图片块原样保留;`TokenCounter` 对工具结果里的每张图按附件图同一口径(1600 token)估算。

**工具进度。** `ToolContext.Progress`(`Action<string>?`)收到的是长任务实时输出的**最新尾部快照**(不是增量);`AgentLoop` 为每次调用派生独立 context,把它转成 `AgentToolProgress(AgentId, Call, Tail)`,夹在 `AgentToolStarted`/`Finished` 之间,不落库。监听者必须不阻塞(生产者在持锁时调用)。产者有两个:`shell` 与 `run_code` 脚本内层调用等待审批时的一行 `waiting for approval: <工具>`(由 `ExtensionHostClient` 写、`finally` 里清空,见 forge-host-client)。**App 侧**:`SessionWorkspace` 在工具执行线程上把快照写进该调用的实时条目(不派发、不落库),开始/结束仍走 coalescer;界面细节见 `Forge.App/SPEC.md`「资源检查器」。

**工具调用的生命周期事件。** 顺序固定为四步,UI 的卡片状态就按它翻牌:

1. `AgentToolStarted(AgentId, Call, AwaitingApproval)`——循环确定要调这个工具就发,**先于审批**;`AwaitingApproval` 为真表示策略答 `Ask`、这一调用要等用户。发的时机是“模型的 tool_use 块已完整”那一刻。可选的 `MessageSeq { get; init; }` 是含该调用块的 assistant 消息已落库的 seq(`PersistAsync` 返回值;无存储为 0),转录行用它按需从会话库读回入参、不常驻入参全文(见 forge-app-sessions「抽屉里的工具详情」)。
2. `AgentToolRunning(AgentId, Call)`——**只在** `AwaitingApproval` 的调用被放行后发一次;免问的调用没有这条。
3. `AgentToolFinished(AgentId, Call, Result)`——每个真正执行过的、**没有被回合取消中途截断**的调用的最后一条:回合取消时不再为在跑的调用补发 finished,App 靠回合边界清零自己的在飞计数。
4. `AgentApprovalDenied(AgentId, Call)`——被拒调用的**终局事件**:它从不执行,因此不发 `AgentToolFinished`。“在飞工具数”在常规路径上由 `AgentToolStarted` 与 `AgentToolFinished`/`AgentApprovalDenied` 成对收口,回合被取消的那一路靠回合边界清零(`SessionWorkspace` 在回合开始置 `runningTools = 0`)。拒绝仍给模型一个可见的错误结果 “The user denied this tool call.”。

**落库回告。** 两条事件只报存下来的位置、不带正文,供转录行把已丢弃的文本按 seq 读回(无存储、`PersistAsync` 返回 0 时不发):`AgentAssistantPersisted(AgentId, Seq, ThinkingBlocks)` 在 assistant 消息落库后、其工具调用开始前发,`ThinkingBlocks` 是该消息中非空 `ThinkingBlock` 的个数(实时思考行按它一一绑定到块序号);`AgentToolPersisted(AgentId, CallId, Seq)` 在一条 `tool` 消息落库后对该消息里的每个 `ToolResultBlock` 发一条(实时工具行据此绑定结果并丢弃行内结果文本)。两者在 `AgentToolFinished` 之后、下一批之前发出,顺序与落库一致。

**单个工具调用的取消(follow-up)。** `AgentLoop` 给每次工具调用派生一个链到回合令牌的 `CancellationTokenSource`,登记在 `ToolCallCancellations`(`ConcurrentDictionary<(AgentId, CallId), CTS>`,整棵树共用一份,因为它们共用一个 `AgentLoop`),在 `AgentToolRunning` 发出**之前**登记(也因此晚于 `AgentToolStarted`:还在等审批的调用没有可取消的东西,那条路上的卡片就不给停止按钮)、调用返回后在 `finally` 里注销并释放(`TryRemove(KeyValuePair)`:只摘掉自己那一项)。
  - `AgentHost.CancelToolCall(agentId, callId)` 取消且只取消该调用:取消走 `CancelAsync`(回调在线程池上跑),调用已结束、id 未知或已请求过取消都返回 `false`,与调用自身返回竞争时吞掉 `ObjectDisposedException` 并返回 `false`。
  - 工具因此抛出的 `OperationCanceledException`(回合令牌未取消)被转成错误结果 `AgentLoop.CancelledByUserResult`("Cancelled by the user: this tool call was stopped before it finished."),照常写回历史,模型继续;回合取消仍取消全部调用。
  - 不理会令牌、照常返回的工具保留它的真实结果。
  - **同一批并发执行的只读调用各算各的**：`RunCallsAsync` 仍然是全员并发,每条任务一完成就把结果写进该调用自己的槽位(取消 → `CancelledByUserResult`,异常 → 它自己的错误结果),`Task.WhenAll` 只当汇合点;整轮取消由调用方在全部结果落位之后 `ThrowIfCancellationRequested()` 结束,落盘的工具消息因此是一条条真实结局而不是四个「已取消」。
  - 不用 `Task.WhenAny`/`IAsyncEnumerable`:批次必须**全部**有结果才能拼一条工具消息(一次 assistant 消息只配一条工具消息)。
  - `shell` 等命令工具经 `ProcessRunner` 在令牌触发时 `Kill(entireProcessTree: true)`;`spawn_agent` 的子 Agent run 链到该调用的令牌,所以停掉这次调用即取消子 Agent(状态 Stopped "parent cancelled")。
  - 超长结果的转存仍用回合令牌。

**图片输入。** `ImageBlock(MediaType, Data)` 是用户消息的内容块(base64),`AgentHost.RunAsync(instance, ChatMessage, ct)` 接收带图片的用户消息。三个适配器按各自协议编码(Anthropic `image` source、OpenAI 兼容 `image_url` data URL、Responses `input_image`);`MessageJson` 原样持久化;`TokenCounter` 每张图按固定 1600 token 估算。

**工具结果的图片。** 发不发由 `ChatRequest.IncludeToolImages`(默认 true)决定,`AgentLoop.BuildRequest` 每请求算一次——`AgentOptions.SendToolImagesToModel`(一个 `Func<bool>`,每次请求现问,所以设置开关下一次回合就生效,不必重建宿主)与 `AgentOptions.ModelInputs`(目录里该模型的输入种类;未知视为可收图)。为 false 时**所有适配器都只写 `Content`**,图片仍在存下的消息里,改回开关只影响下一次请求。MCP 工具会产出图片块。

- **Anthropic**:`tool_result` 的 `content` 本来就收块数组。有图且有允许时写数组(`text`(取 `Text`)在前,随后每张 `image`),否则写字符串 `Content`——纯文本结果的线路字节与以前完全一致,提示词缓存的前缀不受影响。
- **Responses**:`function_call_output.output` 收 `input_text`/`input_image` 数组。同上,有图写数组(文本取 `Text`),否则写字符串。
- **Chat Completions**:`tool` 角色的 `content` 只能是文本(协议如此,不是选择)。所以结果文本(带占位,`Content`)照常写进 `tool` 消息,图片随后作为**一条用户消息**发出:`content` 数组 = 一行说明 `Images returned by the tool calls above.` + 每张 `image_url` data URL。多张图只发一条,顺序与 `ToolResultBlock` 的次序一致。协议要求一次 assistant 调用的所有 `tool` 消息紧跟其后,所以连续的 `tool` 消息按一组写:整组写完之后才追加这一条携图用户消息,绝不插在两条 `tool` 消息之间。

**文件附件。** `FileBlock(MediaType, Data, Name?)` 承载 PDF/音频/视频(base64)。各协议能承载的种类是静态表:`AnthropicProvider.WireInputs`/`OpenAiCompatibleProvider.WireInputs`/`OpenAiResponsesProvider.WireInputs`,按媒体类型细判用 `ProviderAttachments.CanCarry(kind|protocol, mediaType)`。编码:Anthropic PDF → `document` base64 块;OpenAI 兼容 PDF → `{"type":"file","file":{filename,file_data:data URL}}`、wav/mp3 → `input_audio`;Responses PDF → `input_file`(filename + file_data)。线路形状不存在的组合(Anthropic/Responses 的音视频、Chat Completions 的其他音频与视频)在**构造请求体时**抛不可重试的 `ProviderException`,请求不会发出——此句约束**用户附件的构造期**。**助手历史消息中的 FileBlock** 属于用户历史行为,适配器无法承载时允许丢弃,但必须保留语义占位且不影响轮次执行。`MessageJson` 以 `"type":"file"`(media_type、data、可选 name)持久化;`TokenCounter` 按每个已开始的 KB 250 token 估算(PDF 经验值,音视频同用)。文本文件不是 `FileBlock`:由 `TextAttachment` 内联成带 `File: <名称>` 头和自适应反引号围栏的 `TextBlock`。

**带附件的插话。** `AgentInstance.Interject(IReadOnlyList<ContentBlock>)` 与 `Interject(string)` 并存;`TakeInterjections()` 返回 `Interjection`(`Content`、键入文本 `Text`、附件 `Attachments`)。送达时所有待送插话合并为**一条**用户消息:键入文本以空行(`"\n\n"`)连接成一个文本块在前,随后按顺序是全部附件;每条插话各发一个 `AgentInterjected(AgentId, Text, At, Attachments)`:`Text` 是键入文本(纯附件时为空),`Attachments` 是该插话的附件列表(无附件时为空列表),元素就是调用方交进来的同一批块实例,UI 据此描述纯附件插话并按实例对上自己的小片。

### 交互、Web 与网络

**`ask_user`。** `AskUserTool` 仅在 `AgentHostOptions.QuestionHandler` 存在时注册:模型给出问题与可选项,回合挂起等待处理器返回答案(选项或自由文本),取消即返回取消结果。每题是短标题(≤24 字符)+ 问题正文 + 必填的 `about`(一句说明这题在问什么、为什么问)+ 2-6 个选项;`about` 与选项描述不设长度上限,由工具说明要求写得简洁准确。它是只读工具,默认策略放行。多选题可带 `minSelect`/`maxSelect`(整数,1 ≤ min ≤ max ≤ 选项数,允许自由输入时再加 1;单选题带这两个参数会报错,提示需要 `multiSelect`)。用户可给选中的任一选项加一条补充:结果里该题答案行之后,每个带补充的选项各占一行 `  note <选项标签>: <文本>`(换行折成空格),转录卡按同一前缀把补充放回对应选项。用户可跳过单个问题,结果里该题输出 `<header>: (skipped)`;全部跳过时 UI 不提交,而是用"忽略"(Declined)。用户也可对单题发起"讨论":结果里该题输出 `<header>: (discussion requested, reason: ...) <说明>`,并在末尾追加指令--模型须先用普通文本与用户讨论、澄清,同一条消息里不得再调用 `ask_user`,之后只对未解决的问题再次调用 `ask_user`(已有答案沿用)。
