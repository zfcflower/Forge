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
- **R2** 一轮没有请求数上限;连续 `NoEvidenceTurnLimit` 个批次没有新证据先提示、再正常收尾。(manual)
- **R3** 模型历史按消息折叠:一轮的首个 user 消息是任务原文,摘要是追加的 assistant 行,不改写历史。(manual)
- **R4** 工具面是(版本, 注册表)的不可变快照;循环在每个模型请求前取当前版本,版本未变不重建定义。(manual)

## 关键决策

### Agent 循环与工具面

**可选字符串的空白等于省略。** 每个工具的可选字符串参数里,缺省、`null` 与空白一律按“没给”读,取 schema 自己写的默认值——模型常把没用到的可选字段填成 `""` 而不是省略它,把空串当输入只让它白丢一回合,并收到一句 .NET 参数守卫的原话(点名内部形参、不给下一步)。落在各模块:`Forge.IO` 的 `path`/`workdir`/`glob`/`pattern` 走 `ToolJson.OptionalPath`,Core 的 `spawn_agent.resume_id` 与 `todo` 的 `after_id`/`title` 走 `JsonArguments.OptionalText`,`git_diff.base`/`git_fetch.remote`/`git_log.revision`/`git_sync.onto`·`remote`/`pr_create.base`·`body`/`screenshot.base`/`spec_graph.direction`·`edge` 在各自读取处归一。**例外只能本身就是有意义的空值**:`edit.new_string`、`write.content`(空串 = 删除/空文件)与 `todo.update` 的 `note`/`summary`/`commit_subject`/`verification`(空串 = 清除)——这些绝不能归一。

**循环。** 流式一轮 → 审批 → 执行 → 回写。连续只读工具并发,有副作用工具依序逐个执行;结果按调用顺序写成一条 Tool 消息。取消时每个待决调用都补一条"已取消"结果,保证历史始终合法。不自限长度的工具(bash、web、git、MCP 等)的超长输出(>16,000 字符,`ArtifactThresholdChars`)转存 Artifact,上下文里留码点安全的“头+尾”预览与一条收据：`[truncated: kept H + T of C characters · N lines · full text: artifact '<id>' · next: read_artifact {"artifact_id":"<id>","offset":-400}]`——每一处裁剪都带真实计数和一条可直接抄的下一步（`SpillNote` 渲染，App 也按它解析出卡片的入口）。已自限长度的工具(`IBoundedOutputTool`:read/ls/find/grep)与 `read_artifact` 不再转存;`run_code` 的结果按普通工具转存(子 Agent 也持有 `read_artifact`,`ToolRegistry.Select` 总带 `HarnessRetrievalTools`)。**单一裁剪者**：工具自己的截断只能是内存护栏（远高于转存阈值）或本身可续读的分页；砍了内容却没留下去处的截断不允许存在，MCP 因此把头截断的护栏放在 4M 字符（`McpServerManagerOptions.MaxResultChars`），越过护栏时结果明说“未收到、取不回”。每回合结束的 `turn tools` 日志行带 `spills`/`spilled_chars`/`artifact_reads`，用来判断转存阈值是否合适。超长工具输出只搬文本，图片随结果留下；`read_history` 仍是回取原始消息的入口（输出 200,000 字符封顶，越 32,000 字符落 Artifact、按 `read_artifact` 的 `offset`/`limit` 按行分片读回，单行超窗时用 `column` 续读）。旧版在这条路径上的"裁剪级"（把旧工具输出换成收据）已随托管上下文删除：跨轮上下文里不再有工具结果，收据也没有对象可裁；回合内的交换逐字保留，只有下面的「轮内收缩」在过回合内线时才动它。

**轮内收缩（`TurnResultElision`）。** 一轮**没有请求数上限**（见「一轮没有请求数上限」），折叠又只能移走已结算的轮，所以一个很长的单轮只能靠收缩自己留在窗口里。`FoldIfNeededAsync` 折完仍在线上时（回合首请求用触发线，回合内用回合内线 `CompactionPolicy.EmergencyRatio`，未设置时等于触发线），以及提供商判超长后的那次重发里，对进行中的轮（含开放尾带进来的被截断轮）按阶梯收缩：逐字保留的批次数依次为 4、2、1（`TurnResultElision.Ladder`），每一阶依次做两级，每级之后够了就停：(1) `Apply`——旧的大工具结果（≥4,000 字符或带图片）换成注记：第一行（≤160 字符；`read` 的头行点名文件）+ `[result moved out of context · N characters · read_history(from_seq=S, to_seq=S)]`；旧的大调用参数（`ArgumentsJson` ≥4,000 字符：长脚本、整文件写入）换成合法 JSON `{"moved_out_of_context":"N characters of input · read_history(from_seq=S, to_seq=S)"}`，调用的 id 与名字不变，结果仍与它配对。(2) `Collapse`——仍不够时，把本轮最新 N 个批次（N 为当前阶）之前的 assistant 与 tool 消息整体换成一条 user 注记 `[earlier part of this turn moved out of context · N tool-call and result messages · read_history(from_seq=A, to_seq=B)]`；本轮的 user 消息（任务、steering、插话、送达）原位保留——它们说明工作为了什么，且很小。一轮只有一条这样的注记：再次整段收缩时扩大它的区间、替换旧注记，已移出的区间记在实例上（`AgentInstance.Collapsed`），重新加载上下文（溢出重发前的折叠、被截断轮带进下一轮）时按记录再移出，不把原文从存储搬回来再收一遍；该轮关闭成 entry 后记录随之清除。共同规则：S/A/B 是存储 seq，只改实例内存，存储一字未动；每轮最新的 N 个批次（连同开启最旧那批的调用消息）逐字保留，先保 4 批，4 批本身仍超线才降阶，最新一批永远不动——下一个请求回答的正是它的结果；区间内有未编号消息时不动（没有取回入口）；幂等；一次把符合条件的全做掉，而不是每个请求收一点——每次都会从第一处改动起改写请求前缀，破缓存。零模型调用、不摘要，与折叠同一条规则；每次过线（折叠连同整段阶梯）只发一条 `AgentCompacted`（起止大小），卡片上一请求至多一条提示；阶梯走到底仍不够才发 `AgentCompactionStalled`。

**转存阈值（16,000 字符）的依据。** 只管不自限长度的工具。对 186 条本仓库真实 agent 会话的工具结果（中位 1.2k、p95 12.8k、最大 30.7k 字符，8–32k 的结果占全部工具字符的 55%）按「内联的输入成本 vs 预览加读回的概率成本」重放（缓存写 1.25×、后续请求缓存读 0.1×，读回 = 多一个请求 + 一个 8k token 窗口，上下文取 60k token）：读回概率 p 从 0.1 扫到 1.0，最优阈值从 4k 一路移到 32k，没有处处最优的值；最小化最大遗憾的是 12k（遗憾 0.23），16k 次之（0.36），32k 最差（0.47，p=0.1 时比最优贵 89%）。取 16k 而非 12k，是折中：p 在 0.55–0.7 时它与最优相差 <1%（p=1 时贵 6%，12k 贵 19%），而模型没计入读回多出的一次往返延迟，p 又是未测量的量（样本只有 3 份会话、12 个回合，`turn tools` 日志行的 `spills`/`artifact_reads` 积累够后应据此重估）。自限工具（`read`/`grep`/`ls`/`find`）不适用：模型要读文件就是要读它，p≈1，那条曲线的最优在 32k 以上，所以它们保持 32,000 的分页上限。

**SubAgent。** `spawn_agent` 拒绝没有 `tools` 列表的 Agent(否则它会拿到全部工具):返回错误,提示模型用 `ask_user` 让用户选角色并给出推荐清单——推荐清单就是内置种类自己的清单(由 `BuiltInAgents` 拼出,不另写一份,手抄的那份曾漏掉 `run_code`),agent 文件改动从下个会话起生效(Agent 种类是每次建 host 的快照);内置 Scout/Worker/Plan/Reviewer 自带清单。Scout/Worker/Plan 的清单含 `web_search`/`web_fetch`(无可用搜索后端时 `web_search` 本就不注册;两者只读、免问),Reviewer 不含——它只判仓库内的变更,抓来的网页是不可信输入,不得进结论。只读 git 与规格工具:Scout/Plan 含 `git_log`/`git_status`(回答"何时、为何改的"),Worker 含 `git_status`/`git_diff`(自查自己的改动;提交归主 Agent,而用户手动开的 Worker 会话另得 `git_commit`,只提交自己轮次改过的路径),Worker/Plan/Reviewer 含 `spec_get`/`spec_graph`、Worker 另含 `spec_validate`(系统规则要求改代码前先读 SPEC,Reviewer 的 F 角度按 SPEC 判);这些工具只在有 git / 有规格的工作区注册,缺席即不选。
- **白名单不剥夺取回工具,用户会话另有提问、清单、命名与提交。** `ToolRegistry.Select` 在任何白名单上附带 `ToolRegistry.HarnessRetrievalTools`(`read_artifact`/`read_history`/`read_context`):转存收据、轮内收回注记与折叠条目都是循环自己写进上下文的下一步,白名单把它们剥掉就是一次没有退路的截断(四个内置种类原先都缺)。用户驱动的会话(`IsUserSession`)另附 `ask_user`、`todo`、`set_title` 与 `git_commit`:用户就在场,标签是它自己的对话、模型可以给它起名,而它的步骤完成与直接提交只覆盖它自己轮次改过的路径(范围见 forge-core-sessions「会话改动边界」);分支与远端仍只归根会话。反过来,`git_commit` 对任何别的会话都不给——根会话用步骤提交与 Git dock,模型派生的子 Agent 与其父共用 worktree、提交会扫走别人的工作——即使注册表里有它、白名单为空也不给。模型派生的子 Agent 不附 `ask_user`/`todo`/`set_title`/`git_commit` 这四项(它留着 `set_title` 也没有命名窗口,调用回 “kept”),其步骤完成不提交。
- **四个内置 Agent 都能用 `run_code`,脚本可调集 = 调用者持有 ∩ 脚本面(起脚本面含写/执行类)。** **权限不放大的落点不在白名单而在持有**:`ToolContext.Tools`(该 Agent 的白名单叠加用户开关)决定脚本能调什么,`Tools.List`/`Tools.Describe` 只列它真能调的;同一条规则用在两处:告诉脚本的声明,以及主进程对每个内层调用的复查(`ExtensionHostClient` 的 `host.tool_call` 按 `RunCodeToolSurface.IsHeld`)——脚本侧的过滤不是边界。所以 Explorer/Plan/Reviewer 的脚本仍写不了、跑不了命令(它们不持有 `edit`/`bash`),Reviewer 的脚本仍调不到 web;`git_diff` 不在脚本面,Reviewer 照旧直连。调用者不是 agent loop(`Tools` 为 null:插件桥、工作流步、测试)时一律为空(fail closed)。**放置(`ExternalTools.ScriptOnly` → `ToolRegistry.Select`)**:持有 `run_code` 的 Agent 不被直接提供宿主发布的 script-only 工具(仍持有、仍可解析,`IsScriptOnly` 为真),直调它们由循环回答指路文本(`AgentLoop.ScriptOnlyMessage`)而不执行;不持有 `run_code` 的 Agent 全部直出。规则只按名字集合与“是否持有 `run_code`”判定,不认 Agent 种类。
  - `spawn_agent` 按 `<kind>-<n>` 登记实例;同类型共享前缀,可按 id 续跑(同类型、且当前未在运行)。
  - **作用域是会话的 Agent 树。** 同一个 `AgentHost` 的登记表里有根派生的实例,也有每个 Agent 会话派生的实例,三者不是一个池:自动复用、`resume_id` 续跑与 `subagent_steer`/`subagent_followup`/`subagent_stop` 只认发起者自己那棵树里的实例,别人的 id 与别人的主题一样都按未知/不存在处理。归属按 spawn 时的 `ToolContext.SessionId` 记在实例上——那里正是发起者的会话(根,或用户驱动的 Agent 会话,模型派生可再派一层但不上移),重启后由 `sub_agent_state` 按存储的父子链还原出同一边界。理由:池一共享,根就能把一个 Agent 会话派过的 `Worker-1` 接进自己的回合(带走上一个会话的上下文),而它的会话行仍挂在原来那个会话下;id 是 `<种类>-<序号>`,猜中即可命中。
  - **没给 `resume_id` 时自动复用**:先在同类型、模型自有、当前空闲、同属一棵 Agent 树、上次 run 结束不超过 `AgentOptions.SubAgentReuseWindow`(默认 1 小时)的子 Agent 里挑,按 `SubAgentAffinity` 打分——新任务与候选历史里**所有 user/assistant 文本块**共享的文件名各 3 分、词各 1 分(工具调用与工具结果不读:历史的大头是工具输出,解析工具参数不划算,所以候选只在正文里点过名的文件才算;评审的 `verdict` 行同样不计——它说的是上一次评审怎么结束,不是评审内容;拉丁词按 ≥3 字符去停用词计,汉字段按相邻两字成词计——中文没有分词符,整句当一个词就只能自己匹配自己)——取最高分、平局取更晚结束者;分数低于 `SubAgentReuseThreshold`(默认 2)就新开,无关任务绝不接到别人的对话后面。候选打分每次 spawn 现场扫一遍,不做常驻缓存(证据只有正文,十万字节量级、毫秒级、全是短命分配)。
  - 命中时回执写成 `[agent_id: X, resumed]`。
  - `reuse: false` 的调用方既不挑候选、其孩子也不进复用池(自动化 `SpawnChildAsync`:它的孩子不是任何人接下来的任务;这类 child 由调度器记名,显式 `resume_id` 仍可续);`request_review` 走默认,评审者同类型同主题即续跑(它带着自己读过的上下文与上一次结论,靠自己的提示词按本次 package 判断;`verdict:` 行不进证据表,结论也只认本次 run 的文本——续跑的 Reviewer 这一轮不写结论就是 `Unstructured`,上一次的 approve 不会顶上来);带 `model`/`provider`/`thinking` 覆盖的 spawn 与显式 `resume_id` 也不走自动复用。
  - **重启后仍可续跑**:子 Agent 的 agent id、kind、模型设置(模型/provider/思考档/输出上限)、上一轮结束时刻与 `reusable` 写进侧表 `sub_agent_state`(spawn 写一行、每个 run 结束重写;走存储的单写队列,关进程前 `DisposeAsync` 把它排空),建 host 后由 `SubAgentScheduler.RestoreAsync(rootSessionId)` 重建为实例——历史经 `SessionHistory.LoadAsync`、模型取库里那四个字段、id 计数器推到已用最大值之后,于是窗口内的 `resume_id` 与自动复用都在新进程里照样成立。窗口外、`reusable=0`、kind 已不存在、历史读不出的行一律不恢复(进历史菜单);用户驱动的会话不用此表(它自带会话行)。
  - **host 重建不丢活名单**:prompt 热重载为同一会话重建 `AgentHost`(新 catalog/layers/composer),`SessionRuntime.Build` 调 `SubAgentScheduler.TakeOverFrom(旧 scheduler)` 把 `instances/owners/finished/lastFinishedAt/notReusable/counters` 接过(仍在跑的实例留在旧 scheduler——热重载本就在有子 Agent 运行时拒绝重建),所以重建后第一次 `spawn_agent` 仍能续跑之前那个 child,新派生的 id 也不与活着的重名。
  - `spawn_agent` 另收可选 `model`/`provider`/`thinking`：`AgentHostOptions.SpawnModels`（App 实现，Core 不认模型目录）把它解析成完整的 `ModelSettings`，匹配走 Core 的 `ModelResolver`（精确原文 → `ModelIdRules.Normalize` → 快照后缀双向 → 包含；多命中一律列候选、绝不猜），`provider` 先按 id/显示名收窄，thinking 由 App 夹到 `ThinkingStepsFor(model, providerId)` 接受档并在回执注明；覆盖只作用于这一次 spawn、不写 `settings.json`、与 `resume_id` 互斥（续跑沿用实例原模型）；宿主没有该回调时工具定义不含这三个参数（字节随宿主快照固定）。
  - 活跃 Agent 计数覆盖整棵树;父 Agent 等待子结果时交还名额,否则嵌套会死锁。
  - **`spawn_agent` 一律异步**（没有同步/阻塞模式可选，也没有那个参数）：它立即返回「已启动、尚无报告，报告稍后以会话回复消息回来」并给 `agent_id`/`child session id`，子 Agent 继续跑；父回合不再阻塞（父 Agent 因此可以在同一回合继续 spawn、干别的、或直接收回合），**用户也能在这一轮之外给它新任务**。子 run **不链在发起它的那一次调用/回合的令牌上**（那正是它必须超越的东西），只能由 `subagent_stop`、会话停止（`SessionWorkspace.Cancel` → `SessionRuntime.StopBackgroundChildren` → `SubAgentScheduler.StopBackgroundRuns`：按调度器自己的 `backgroundRuns` 登记表逐个 stop，不看 App 的子 Agent 行——后台子 Agent 可能在它的 start 事件穿过帧合并器之前就已经在跑；同一调用同时关掉「之后再接受后台派生」，运行时拆除也走它）、或用完自然结束。
  - 完成时以**回执消息**进父会话：`SessionReplies.BuildChildReport`（同 `SessionReplies.Marker`，头行 `[会话回复 · 子 Agent <kind> (<agent-id>) · 状态 · 任务]`，改动行 0/0，报告 4000 字符/250 行封顶、超出转 artifact；无 artifact 时用 `SessionReplies.Cut` 截断并保留「已截断」说明，**绝不让构造失败丢掉回执**；状态行带真实的停止/失败原因，`SubAgentOutcome.Reason` → `BackgroundChildReport.Reason`）。
  - 投递由 `AgentHost.DeliverBackgroundReportAsync` 决定：root 与用户驱动的子会话有 App 接缝，走 `ISessionMessageEndpoint.DeliverReceiptAsync`（父在跑→排到当前回合之后，空闲→立刻作为新任务起一轮；窗口不能跑它时写库，重开按回执回放；接缝回答“没保留”则由宿主自己写进历史）；模型自己派生的子 Agent 没有标签，回报直接进它的实例——正在跑就 `Interject`（下一批工具边界），空闲就追加进内存历史与 store；没有 App 接缝（脚本/测试）时父实例内存与 store 照写，报告永不丢。`request_review` 仍阻塞（它需要结论）。**停与拆**：普通停止按父会话取作用域（根标签 = 整棵树，Agent 会话标签 = 它自己派生的那些；草稿还没拿到自己的会话 id 时作用域为空、不退回整棵树），不停用宿主——之后的回合照样能再派生；只有运行时拆除（`SessionRuntime.Dispose` → `CloseBackgroundChildren` → `CloseBackgroundRuns`）才关掉新派生（此后 `spawn_agent` 一律拒绝），并且同样逐个 stop。**派生与停止的竞态**：派生先记下（全局 / 按父会话）两个停止代数，`PrepareAsync` 这段 await 里发生的停止由登记时的比对拒掉（不启动、实例进不可复用名单）；已经登记但 `SubAgentRun` 还没挂上的 run 进 `backgroundStopPending`，由 `Attach` 在同一个锁里兑现停止。**残余插话**：模型所有的 run（根、模型派生的子 Agent）结束时、在释放实例 gate 之前，`PersistLeftoverInterjectionsAsync` 把循环没走到边界的插话写进存储与内存历史——根在无 App 接缝时、模型子 Agent 总是走它；有 App 接缝的根与用户驱动的子会话仍由各自标签把残余插话收回队列。  - 嵌套深度上限 2(根与其子可派生,孙不可)。
  - 子 Agent 不应超出父 Agent 的工具集,但不做强制:父为子 Agent 且声明了 `tools` 时,若子声明了父没有的工具,`spawn_agent` 向事件流发一条 `AgentNotice` 提示用户(根 Agent 的工具面此处不可知,不比较)。
  - 树内并发上限默认 4、可在设置里调到 1–16(`AgentRuntimeServices.SubAgents` → `AgentOptions.MaxParallelSubAgents`,每回合前经 `AgentHost.SetMaxParallelSubAgents` 应用到活的宿主:扩容立即唤醒排队中的 Agent,缩容不打断已在跑的一轮、只是不再放新的进来)。
  - 该工具对未超深度的所有 Agent 隐式可用,Agent 定义无法关闭它;要停止派生就在工具开关里关掉 `spawn_agent`,已在跑的子树仍可用 steer/follow_up/stop 管理。

**子 Agent 控制。** 每次 spawn 是一个 run,有独立 `CancellationTokenSource`(链到父 run 令牌),父 Agent 的 `subagent_steer` / `subagent_followup` / `subagent_stop` 与 UI 停止按钮共用 `AgentHost.SubAgentControl`(`ISubAgentControl`)。
- 转向在工具批次边界生效:已发出的调用跑完,本回合剩余未开始的调用补 `skipped: the agent was redirected` 错误结果(历史保持合法),指令作为下一条 user 消息注入;边界前的多条转向合并为一条消息、一个事件;批后无剩余调用时按丢弃 0 交付,指令不丢。
- 后续指令在子 Agent 本应结束(assistant 无工具调用)时注入并继续。排队期收到的转向/后续指令合入初始任务。
- 停止只取消该子 Agent:待决工具补 "Cancelled.",待决审批被取消释放;父 Agent 收到**非错误**结果 "Sub-agent '<id>' was stopped (<reason>). Partial output: …",由父决定后续。
- 生命周期 Started(父发出)→ 仅在确实等名额时 Queued → Running → 每个 run 恰一次 Finished(在调度器 `finally` 中,含异常与父取消;父取消记为 Stopped "parent cancelled")。用量为本 run 增量,耗时从 spawn 起算(含排队)。
- `runs` 只保存运行中的 run,结束即移除并释放其 CTS 与父令牌注册;已结束 id 记入紧凑集合以继续返回 `AlreadyFinished`;`instances` 保留以支持按 id 续跑。

### 工具热加载与审批路径

**工具热加载(`ToolSurface`)。** `AgentHost.ReplaceExternalTools` 发布不可变快照 `ToolSet(版本, 注册表)`(`Volatile` 读、只在发布时加锁、版本单调);同名时内置优先、外部同名静默丢弃。循环在每次模型请求前和每次查工具前取当前快照:版本未变复用同一 `Definitions` 数组实例(零分配,提示词缓存不变),变了才按白名单/深度重建,所以批准后的下一次模型请求(同一回合内也是)就能看到新工具;代价是该会话提示词缓存失效一次。工具开关也在这里:`AgentHost.SetDisabledTools`(或 `AgentHostOptions.DisabledTools` 初值)给 `ToolSurface` 一个禁用名集合,发布快照时内置与外部工具都按它过滤;集合与现值相同(`SetEquals`)时什么都不发布,版本不变、缓存不破;外部替换后禁用集合仍然生效,后注册的同名工具也被挡住。被禁用的工具既不出现在请求里,回合中途被关掉后模型再调用会得到错误结果。`AgentHost.AllTools` 列出全部内置与外部工具(含已禁用的),是宿主级别的注册表;**某个 agent 真正会收到什么,只由 `AgentHost.SelectTools(定义, 深度, 是用户驱动的会话)`给出**——它就是上面白名单/深度规则的一次应用,`PrefixFingerprint` 与 App 的资源窗口都读这一处,所以「窗口说的」与「下一次请求发的」不可能各说一套,而且描述一个 agent 不需要它的实例还活着。返回的 `ToolRegistry` 把「持有」与「这一次发给模型」分开:`Tools` 是发出去的,`Scripted` 是持有但只能在 `run_code` 里调到的(宿主级的外部集合已被 `Place` 按持有者是否拿到脚本工具逐个 agent 摆好),所以没有 `run_code` 的 agent 不会把工具算作脚本内。设置页的工具目录是应用级清单,不经宿主。`AgentLoopServices.Tools` 的类型是 `ToolSurface`。

**扩展工具仅限根 Agent。** `extension_*` 五个工具只对 `Depth == 0` 的 Agent 可见、可调用:`ToolRegistry.Select` 对子 Agent 一律剔除(无论 `ToolNames` 为 null 还是显式列出),派发查找走同一份选择结果;工具自身在 `ToolContext.AgentDepth > 0` 时也拒绝并返回错误结果。

**审批:策略只求值,边界由调用方算。** `DefaultApprovalPolicy` 按序判定:精确工具名规则 → `SideEffect == ReadOnly` 免问 → 全局档位 `All` 免问 → `ApprovalRequest.Scope == InsideWorkspace` 免问 → 否则 `Ask`。档位是 `Func<ToolPermissionMode>`(每次求值现读,改设置不用重启)。`Scope` 不是策略算的:调用方(`AgentLoop`、`ExtensionHostClient` 的 `host.tool_call`)用 `ToolScopes.Of` 写好——工具可实现 `IToolCallScope` 给出精确答案,否则退回参数扫描;`ApprovalRequest.Scope` 是必填参数(无默认值),漏算一处编译不过,而不是静默按域内放行。路径比较按 OS 大小写规则、不探测文件系统(macOS 大小写不敏感的写法会被判域外 → fail-closed 到 `Ask`)。被允许的域外调用由调用方在 `ToolContext.OutOfWorkspaceAllowed` 上标记,工具层才可越过工作区。

### 托管上下文与确定性折叠

**模型的历史区就是托管上下文。** 请求里的历史部分不是 `messages` 表的累加，而是每轮一条 entry 的累加，且**一条 entry 是三条消息**：任务文本发 `user`（`ManagedContext.RenderTask`，原样不截断），回复发 `assistant`（`ManagedContext.RenderReply`，原样、前面不加任何标题或粗体标签），收据发 `tool`——一个 synthetic 的 `evidence_receipt` 调用（参数只有 `turn`）加它的结果（`ManagedContext.RenderReceipt` 的 JSON）。

**为什么收据走 `tool`。** entry 里出现什么形状，模型就照着抄什么：实测两轮，先是它把 `**Conclusion**: … **Evidence**:` 抄回去、把 `turn:`/`seq:` 编出来，改成反尖括号的 `<evidence …>` 行之后又照抄那行、`seq` 依然编。`tool` 是协议里**模型写不出来**的角色，收据放在它的结果里结构上不可能被模仿；wire 上与真实工具结果同形（`assistant(tool_calls)` → `tool`），所有适配器不需要改动，网关也接受（实测）。这条调用不对模型声明（`ToolSurface` 的 dispatch-only 工具：能按名解析、不进 `Definitions`），但**真的实现了**——模型若把它从历史里抄出来调用，拿到的是这一轮真实的收据 JSON（`evidence_receipt`，`turn` 可省 = 最近一轮），而不是"未知工具"。这样一次照抄反而变成一次正确的溯源入口。

**收据的键就是工具参数的键。** `{"turn":3,"seq":"9-14","reads":[…],"writes":[…],"specs":[…]}`：`turn` 是 `read_context` 的 `from_turn`，`seq` 是 `read_history` 的 `from_seq`/`to_seq`，`reads`/`writes` 分别是这一轮读过与改过的文件（同一路径只进 `writes`，后续轮要复核的是改动），`specs` 是它碰过的 spec；列表为空时整键省略。`reads` 最多点名 10 个，其余只计数 `"readsMore":N`（每个未折叠轮都背着自己的收据，读过什么是其中最没用的一项；`writes` 不截断）。`writes` 只含文件工具（`edit`/`write`/`delete`/`copy`/`move`，`move` 的源与目标都算）改过的路径，`bash` 命令改的文件**不在其中**——图例明说了这一点，模型据此知道要核对 `git_status`，而不是把 `writes` 当成全集。`end`（仅在轮不是自己结束时出现）是 `cancelled`/`failed`/`limit`/`stalled` 之一：被截断的回复在模型看来与写完的回复无异，所以收据明说它只是被切断前说过的话；正常结束的轮不写这一键，字节不变。列表用复数键名，因为它们本来就可能是多个。`messages` 是这一轮里**除开场消息外**的其它 user 消息（空闲期送达的子 Agent 回执、回合内插话、steering），每条是 `{"seq":N,"text":"…"}`：`text` 是折成一行、最多 80 字符（不切断代理对）的预览，整条用 `read_history(from_seq=N, to_seq=N)` 取；最多预览 5 条，其余只计数 `"more":N`。**为什么只给预览、不给全文**：这类消息既有用户手敲的短句，也有很长的子 Agent 回执，存储里分不出来；回执的结论本轮回复已经消化过，全文每轮累积会白烧 token，而完全丢掉则会让模型不知道曾经有过这条消息——预览放在 `tool` 收据里（模型写不出来、不会被当成用户原话）是准确与省 token 的折中。预览在结算时从实例内存读出（`TurnLedgerEvidence.UserMessages`，不查库）并写进行的 `messages_text` 列（最多 20 条），所以已结算的 entry 字节不再变化。账本不再有"校验状态"这类东西（回复是自由格式，没有可校验的形状）；不再有 `[Turn N · …]` 表头，也没有 `# 任务` 标签。`RenderEntry` = 任务 + 回复 + 收据三段的拼接，是 `read_context` 与折叠测量用的唯一整条文本。原始执行照旧存 `messages`（不自限长度的工具的结果仍按 16k 阈值转 artifact），只作为证据，不再进跨轮上下文。

**轮内不受托管化影响。** 一个回合从第一个请求到最后一个请求，模型看到的都是本回合的真实交换（user、assistant+tool_calls、每个工具结果、插话与 steering），逐字完整：不裁剪、不收据、不摘要——唯一的例外是过回合内线时的「轮内收缩」。托管上下文只替换**已经结束的轮**的呈现；轮末进入累加历史的只有本轮那三条消息。

**每轮开头重建，且只丢"已关闭轮"。** `AgentLoop` 在回合开始时（写开场消息之前）用 `ReloadManagedAsync` 从 `turn_ledger.ListLiveAsync` 重建历史（已折叠的行只带编号、seq 区间与状态，**不读文本列**：折叠块只写范围，长会话里成百上千行旧回复每轮读一遍、分配一遍纯属浪费；折叠轮的文本由 `ListRangeAsync` 给 `read_context` 按需取）：折叠块（若有）+ 每个**已关闭**轮的 entry，然后**逐字保留 seq 高于最后一条已关闭轮的所有消息**——回合进行中折叠时那就是本回合的开场消息、工具调用、工具结果与 steering（折叠绝不能改写本轮已产出的东西），回合开始时那就是空闲期送达的回执/插话（否则模型永远读不到子 Agent 的报告）。

**开放尾（`ManagedContext.ClosedCount`）。** 行按轮号排列，末尾的开放尾不渲染、不折叠、不计入 `LastSeq`：`pending` 行（进行中的轮本身），以及紧挨在它前面（或回合开始时排在最后）的**一个**被 harness 截断的轮（`cancelled`/`failed`，以及旧库里的 `limit`）。被截断的轮原样带进下一轮——工具调用与结果都在——因为它的 entry 只有读过的文件清单和（常常为空的）已说文本：只读 entry 的模型会把已做的调查从头再做一遍（实测：被取消的第 1 轮之后，第 2 轮从同一句 grep 重新开始），续跑指令里“不要重复已有结果的调用”也只有在结果真在上下文里时才成立。**最多一个**：连续被截断的轮里，较早的在最新一个之后关闭成 entry，携带量始终是一轮，超长时由轮内收缩与溢出兜底约束（与进行中的轮同一套）。`stalled` 轮是关闭的：harness 判它没进展，它的原始交换是一串落空的搜索。下一个正常结束的轮之后，开放尾整体关闭为 entry。台账的 from-seq 不看这条视图边界而看最后一个**已结束**轮（`AgentInstance.SettledSeq`），所以续跑轮的 seq 区间不与被截断轮重叠。store 里多出来的消息（本进程恢复的会话）按 seq 并入，实例自己持有的副本优先（可能已被收回旧结果）；并入后经 `ManagedContext.Paired` 去掉没有紧跟结果的工具调用与没有调用的结果——崩溃或中断留下的这两种形状不得进入请求。收据 JSON 的路径一律按 JSON 转义（Windows 反斜杠、引号、控制字符）。同一进程与重开标签走同一条规则（`SessionHistory.LoadAsync` 的 ledger 分支），两处看到的历史逐字节一致。

**折叠。** 过线（回合首请求用 τ、回合内用 ε）时**把除最新 `CompactionPolicy.KeepRecentTurns` 轮之外的已结算轮全部折进折叠块**（默认 `ManagedContext.MinRecentEntries` = 3，设置页可调 1–10；轮是整体折或不折，所以按轮数而不是 token 数）。**没有"折到百分之几"的目标线**：折叠不花模型调用，也不产生文本，一次折到底与折一半的代价相同，而折得越深，下一次折叠来得越晚——每次折叠都要重写整个请求前缀，所以折叠次数才是要省的东西。用户想保留更多原文就调大轮数（那是唯一表达"我要多少最近历史"的旋钮）。`keepRecentTokens`（保留原文尾巴）与 `targetPercent`（折叠深度）两条旋钮都随摘要级压缩一起删除。折叠是纯代码：`MarkFoldedAsync(session, throughTurn)` 一次单调 UPDATE（折叠区间只增不减），随后一次重渲染；**零模型调用、零摘要**。折叠块固定三行：

```
[compacted: turns 1–30 · seq 1–18640 · 30 turns]
retrieve: read_context(from_turn=1, to_turn=30)
originals: read_history(from_seq=1, to_seq=18640)
```

它**不聚合任何内容**——不聚合"做完了什么"（那是变相摘要），也不再有 `open:` 行：折叠块只有范围与两个指针,没有 `unresolved`，尺寸随时间戳位数变化、不随被折轮的内容变化。**为什么按消息拆开（而非一条）：缓存单元是按消息切的。** 网关类提供商比对提示缓存的最小单位是**一条消息**（相邻同 role 的消息还会被合并成一条），所以一条 entry = 一条消息时，整段历史被拼成一个不可分的大块：新一轮多一条 entry，前 21.5k 的 system+tools 一个都不命中。实测（opencode-go/hy4-flash-free）：整条 entry 都是 `user` 时跨轮首请求 **0%**，拆成 `user` 任务 + `assistant` 报告后 **84%**（当时收据还是 assistant 消息里的一行，后来改走 `tool`）；同一形状在 DeepSeek（真 token 前缀缓存）上两种都是 98%，所以这是纯投影收益、不改其它 provider 的行为。推理与脚本：`artifacts/cache-exp/REPORT.md`（本地实验目录，不入仓）。

**模型侧的图例（每请求一次，托管模式下）**：`AgentLoop.BuildRequest` 把 `ManagedContext.Legend` 作为请求的第一条消息，一句话说明"一轮 = 一条 user 任务 + 一条 assistant 回复 + 一条 harness 的 tool 结果（收据）"、**收据是数据，不是要写或重复的东西**、`turn`/`seq` 分别用 `read_context(from_turn, to_turn)` / `read_history(from_seq, to_seq)` 回读、`reads` 是读过的、`writes` 是改过的文件、`messages` 是本轮其它 user 消息的预览（`more` 是没列出的条数）——字段名必须能从这句话或工具参数名直接读懂，不靠猜。**它属于请求、不属于视图**：放在视图里时，会话第一轮还没有 entry 可渲染，于是第一轮不带图例、第二轮突然带——写方会把相邻同 role 的消息合并成一条，这一跳就把历史第一块从"提问"变成"图例+提问"，那一轮每个请求都因此整段重读（实测 0%）。放请求层后这一块从第一个请求起就恒定；无 ledger 的宿主（脚本、测试）完全不发，字节与之前一致。图例是固定字节，改它等于一次性清掉所有人的历史前缀（可接受，不频繁）。

**图例、折叠块、以及第一条任务都是 `user` 消息**，会被合并成一块：稳态下没有代价（三者都不变），只有折叠发生时这一块整体失效——与它自己失效同价，不为它另插消息。

条目里的任务与回复都**逐字**进入请求视图，不裁剪：超长的提问、超长的报告都原样带进后续每轮。理由是投影里唯一会被改写的就是模型自己的话——一段剪短的 assistant 消息是**它没写过的过去**，而它分不出哪条是残缺的，只会按首尾把中间补齐并当真（“投影不往 assistant 里写东西”的另一面）。篇幅因此由生成侧负责（系统提示：结论先行、文档型产出落 `reports/`、正文不再粘一遍），历史预算由折叠负责（按轮折、折叠块只留指针），`read_context` 仍是折掉那一轮的取回入口。确定性不变：同一份行永远渲染成同样字节，缓存不受影响。

**轮内溢出。** 撞窗口时走同一条折叠（加大折叠区间、降到 1），再走「轮内收缩」的阶梯，重发那一次请求一次；仍被拒（最新一批自身就超窗口）才以原 provider 错误失败，没有第二次重发。拒绝写明了窗口 L 时（`ProviderErrors.TryReadContextLimit`：OpenAI 兼容的 `maximum context length is L tokens`，提示大小 P 取 `P in the messages`，没有就取 `resulted in`/`requested P tokens`；Anthropic 的 `prompt is too long: P tokens > L maximum`），L 记在实例上（`CompactionState.RefusedWindow`，按 provider+模型，只在进程内；由它算不出预算——比输出预留还小——时不记，沿用目录窗口，以免关掉该实例的自动折叠与仪表），此后该实例该模型的预算与上下文仪表都用它与目录窗口中较小的一个，目录未知时由它补上——服务端说出的数字是事实，目录只是声明；只收窄不放宽。同时写明 P 时，L 按“被拒请求的本地估计 / P”换算成本地估计的口径，阶梯收到回合内线以下即停，不必收到只剩一批；只有 L 没有 P、或什么数字都没有时，出错的正是本地估计，阶梯走到底。

**检索。** 托管上下文有自己的两个工具：`read_context(from_turn, to_turn)` 按轮取回 entry 原文（同一次渲染）、`search_context(query)` 走 `turn_ledger_fts`。原始证据另走 `read_history(from_seq, to_seq)` / `read_artifact`：entry 的 `seq:` 与折叠块的 `originals:` 就是入口。请求开头的图例（每请求一次）同时点名两者。`read_artifact` 与 `read` 同一套方言：`offset` 是 1-based 行号（**负数从末尾数**，`-400` = 最后 400 行），`limit` 是行数（默认 2000、上限 4000，再按 32,000 字节夹一次），输出带行号与续读指针；一行本身超过窗口时用 `offset`（该行）+ `column`（行内码点列）续读，指针打印的正是这两项——绝不给出"下一行"这种在一行 artifact 上必然越界的指令；按 1 MB 窗口扫行起点，不整块读出大文件；窗口按行边界（或单行超长时的码点边界）解码，不产生替换字符；越界 offset 报出总行数并说明是行号而非字节（旧会话里按字节写的提示会落到这里）。

**旧会话。** 没有 ledger 行的会话（功能上线前建的库）继续走 `summaries` 摘要视图 + 原始尾部；新会话不再写摘要，`summaries` 只读。摘要级（`SummaryCompactor`）与收据级（`ToolResultReduction`/`ContextReceipt`）已随本变更删除，`/compact` 与溢出兜底都改走折叠。

### Turn Ledger

**回复是自由格式（起）。** 没有任何终结模板：`turn.completion` 槽位、`# Turn Completion` 固定节、`**Status**:` 那一节、以及解析它的 `TurnLedgerParse` 全部删除。模型只被要求好好回答，账本只记录这一轮**是什么、产出了什么**，不评判回复的形状——它需要的字段都来自 harness（任务原文、回复原文、证据、seq），不来自模型的配合。理由是被实测说服的：模板要么让模型把历史里 entry 的形状抄回来（第 1 轮干净、第 2 轮开始自带 `**Conclusion**:` 与编造的 `**Evidence**:`/`seq:`），要么得靠不断加禁令去压，而它带来的那两个字段（`unresolved`/`next`）与 `todos` 表本来就重复。**结论**取回复正文本身，只 `Trim`，不剥任何标签或标记：收据已搬到模型写不出的 `tool` 角色，harness 不再往回复形状里写东西，也就没有可被照抄的东西。

**证据由 harness 生成。** 文件分两份：**读过**的取自 `read` 的 `path` **与 `paths` 数组**，**改过**的取自 `edit`/`write`/`delete` 的 `path`、`copy`/`move` 的 `to`；`run_code` 脚本的内层调用按同一规则计入（宿主客户端经 `ToolContext.InnerCalls` 报给循环，只计真的执行过的——`Ok`/`Failed`，被拒或被拦的从未运行，不算改过；**一个脚本读了超过 `AgentLoop.ScanReadLimit`（10）个文件即视为扫描，它的读取不计入**——模型只看到脚本返回的东西，而每轮最多记 50 个读取路径、先到先得，扫描会挤掉真正依据的文件；它的写入照计，扫过的路径留在该次 `[calls]` 账本里）；**命令改动的文件**：`bash` 调用、以及代码里含 `Sh(` 或 `bash` 的脚本，循环在调用前后各取一次工作树快照（`AgentHostOptions.WorkingTree`，`IWorkingTreeChanges`，Core 只声明接口、App 用 git status 加每个改动文件的长度与写入时间实现），`WorkingTreeDiff.Changed` 得出的路径（新改、再改、改回干净）计入改过——参数里没有点名、由构建或单文件应用写出的文件因此也有据；同一份路径也以 `[changed] N` 块（每行一个路径，超过 50 个只计数）接在该次调用结果的末尾，模型当场就知道命令写了什么，不依赖程序自己打印；归属是尽力而为：两次快照之间含排队等 `ExecutionGate` 与命令运行的全程，共用同一工作区的其他 Agent 或用户在此期间改的文件也会计入（git 忽略的构建产物不在其中）；快照读不出（非仓库、git 失败、取消）就不记，不阻断调用（路径归一：Trim、`\` 换成 `/`、去掉开头的 `./`，所以 `src\a.cs` 与 `./src/a.cs` 是同一个文件）；一个路径既读又改只进 `writes`——后续轮要复核的是改动，两列都出现会被读成两个不同文件；`spec` 取自 `spec_get` 的 `id` 参数（按 `path` 查时取其 JSON 结果顶层的 `id`），**不读盘**：`read` 结果以带 `id:` 的 YAML frontmatter 开头时从**结果文本**里取，多文件 `read` 不扫。指针是**上一个已结算轮之后的第一条消息 seq**（没有已结算轮时才是本轮开场消息）→ 轮末 assistant 消息 seq，所以空闲期送达的消息落在本轮范围内、`read_history` 能取回，**展示名为 `seq: <a>-<b>`**（不加 `#`：`#4201` 会被读成 issue 号；`seq` 与 `read_history` 的 `from_seq`/`to_seq` 同源，模型不用推断它是什么）。模型看不到也不能写 seq（由 harness 落库时分配），所以证据节整节由代码生成——这同时消灭了“编造证据指针”那一类失败。不写行号：seq 指向历史消息永不失效，行号会随后续改动漂移；证据收集也**不做任何文件 IO**（否则会在工具批次里同步开文件、且取消不可中断）。

**写库。** 回复只存一份：settle 时 `Trim()` 过的回复原文（`conclusion_text`），渲染与窗口都直接用它；原始消息留在 `messages`（`answer_seq` 指回）。表形状没有迁移层：旧库删除 `forge.db` 重建。轮开始写 pending 行（`ITurnLedgerStore.BeginAsync`），轮末在同一条行上 settle（`CompleteAsync`）；`(session_id, turn_sequence)` 是主键，数据库约束保证一轮一行。轮号：调用方有自己号的（App 的回合，与它的 checkpoint/metrics 行同号）直接传入；没有号的（子 Agent run）由 `BeginAsync` **在同一条 INSERT 里分配并占用**——分开“先读 MAX+1”与“再插入”两步是两个写者拿到同一个号的原因，不允许。begin 失败时 settle 以 `TurnSequence = null` 补建终态行（store 自己分配号），并先重试一次 begin 把任务文本与归属补上；重试也失败时 `TurnLedgerCompletion.Opened` 带着 begin 记录走，store 在补建时用它的任务文本、provider/model/kind/depth 与 from-seq 写入——两次 begin 都失败也要得到一行带身份的记录，而不是空任务行。异常轮（取消、失败、无进展收尾）同样 settle 成 `settled`，答案文本只存本轮真实流出的部分。**settle 必须在 `AgentTurnCompleted` 事件之前发出**：转录收到轮末事件时就要能看到这一轮有台账行。

**harness 结束的轮不得冒名。** settle 只取**本轮自己流出的文本**——是该轮整个 run 内全部已流出文本（一轮内可能有多个请求，每请求的展示缓冲会被清空，不能用它），不是最后一次请求的缓冲，也不是历史本轮之前的内容。`AgentInstance.PartialText` 在零输出时会回退到上一轮已提交的答案（展示用途），拿它会让一个被取消的轮把上一轮的话记成本轮的答案。所以 harness 终止的路径（取消、失败、无进展收尾）不看回退文本，答案文本只存本轮真实流出的部分（可能为空）。

**写失败永不连累回合。** ledger 是旁路记录：`BeginAsync`/`CompleteAsync` 的任何异常（**含 `OperationCanceledException`**——这两个调用带 `CancellationToken.None`，从它们抛出的取消只能来自存储自身）一律吞掉，回合照常跑完、答案照常交付，行停在上一个状态（`CompleteAsync` 失败则停 `pending` 即“未知”）。不重试——存储故障不该在回合末尾多一轮写入。这也是 store 用**自己的连接与写闸、不进会话历史写队列**的理由：两边堵了一边不连累另一边。

**性能与预算（`tools/Forge.Bench/TurnLedgerScenarios.cs`）。** 两条路径分开要求：请求构造路径（`BuildRequest`/`DynamicText`/压缩测量）不得因 ledger 增加**每个请求**的分配——稳态实测增量必须 **≤ 1 KiB/请求**；轮级写库 ≤ **5 ms/轮**（含 FTS 写）。bench 行：只有 `agentloop.dynamic`（带/不带 ledger 的同一宿主编排与脚本供应商）给硬 Check，`turnledger.write`、`turnledger.evidence`、`prompt.compose` 只报告并注明预算（`turnledger.parse` 随解析器一起删除）。**实测（win-x64，Release，多轮复现）：** `turnledger.evidence` 0.053–0.058 ms/op、16,896 B/op（40 次调用）；`turnledger.write` 0.13–0.24 ms/op（含 begin 分配+占用号、settle、FTS，预算 5 ms）；`agentloop.dynamic` 稳态 **+640–740 B/请求**、+7–9% 耗时（进程级分配计数的跑间噪声就是 ~70 B，所以只能读量级；初版 1,814 B 超出门槛，把每轮 `Text(assistant)` 提到一次并给 `Text` 加单文本块快路径后才过）。注意 `agentloop.dynamic` 是一轮一请求的场景，所以那 638 B 含该轮的解析与证据开销，这两项另有自己的行与预算。

**台账即上下文。** ledger 不再是旁路记录：模型的历史区就是它的渲染结果（见「托管上下文与确定性折叠」）。状态是 `pending`（轮在跑）加五种终态：`settled`（模型自己结束）、`cancelled`（用户停止）、`failed`（出错）、`limit`（只出现在旧库行里：轮没有请求数上限）、`stalled`（无进展收尾）——只说轮**怎么结束的**，没有"回复合不合规范"这类判定，那是这个字段过去在做、现在不做的事。列是纯文本，加状态不需要迁移。**异常轮的回复**与正常轮用同一条口径：本轮最后一个说过话的请求的文本（`AgentInstance.RunText`：每个请求的第一个 delta 替换它，只调工具的请求不动它），而不是各请求文本首尾相接——后者会造出一句谁也没写过的话；无进展收尾的回复是收尾注记（它已经引了最后那段话），不再把同一段话存两遍。

**缓存的实测事实（打真实端点，非推断）。**
- **opencode 网关（OpenAI 兼容）的缓存单元是「消息块」**（复测，236 次真实请求，模型 `hy4-flash-free`）：块 0 = system+tools，此后**每条消息一块，相邻同 role 的消息被网关用单个 `\n` 拼成一块**；复用 = 从块 0 起**连续匹配的完整块**，命中数按 256 向下去整（22 个非零命中值 22/22 是 256 倍数）。**块 0 单独不计数**：system 之后那条消息一变，`cached_tokens` 就是 0，哪怕 21.5k 的 system+tools 逐字节没变。所以“token 前缀相同就能命中”对它不成立：同行前提、只改最后一句 = **0**；追加 assistant（或 assistant+user）= 命中；**紧跟 user 再追加 user = 0**（并进同一块）；改中间只保留分歧点之前的完整块。`prompt_cache_key` 切命名空间（同 body 换 key → 0），`x-opencode-session` 与缓存无关（换 session 仍 99%）；写入同步（间隔 0ms 也命中90%+）；`prompt_cache_retention: 24h` 被接受但**不等于生效**（同一 body +25 分钟仍命中，`cache_write_*` 恒 0）。
- **DeepSeek 是真前缀缓存**：同一 prompt 第二次 `prompt_cache_hit_tokens` 2304/2447；**共享前缀、尾部不同也命中 2304**（与 opencode 相反）；`prompt_cache_key`/`prompt_cache_retention`/`max_completion_tokens` 全部接受（200）但**对命中毫无影响**（带/不带两组 hit/miss 完全相同），所以发不发都一样,默认照发(见上文「默认发」),不为它另设名单——更正过的理由:它不拒未知字段,只是这些字段对它没有收益。`deepseek-v4-pro` 同样接受这些字段。
- 由这两组数据可知："每轮首请求 0 命中"不是托管上下文的必然代价，而是**投影形状**造成的——一条 entry 一条消息时整个历史被拼成一块，新 entry 一来就全废；**一条 entry 拆成 `user` 任务 + `assistant` 报告（现行实现）后实测跨轮首请求 84%**，不需要放弃托管上下文或折叠。轮内与跨轮的剩余损失靠**承载消息**消掉（实测后实施）：动态尾前面压一条固定 assistant 消息（`AgentLoop.ContextCarrier`）独占一块。理由是写方会把相邻同 role 的消息合并成一条 wire 消息，于是尾直接跟在开场提问后面时两者是**同一块**；下一个请求里尾落在工具结果之后，那一块就变回提问本身——前缀在第一块处断掉，而块 0 单独不计数（实测该请求 `cached_tokens = 0`，21k 的 system+tools 全量重读）。加了 role 切换后，被隔开的形状实测轮内第二请求从 0% 到 55%（那次 system 只占 5.1k/9.2k，按本仓比例约 95%）。承载消息**只在确实有动态尾的请求里**出现（新会话头 1–2 个请求、纠正 nudge 的那一轮），其余请求的字节与之前逐字节相同，成本 = 每个带尾请求约 4 token。承载消息文本是固定常量（会变的承载消息只是把同一个问题往后挪一条消息）。把尾改成末尾 `system` 消息这条路仍然封着：`AnthropicProvider.BuildMessages` 写 wire 时跳过列表里的 system 消息，模型会完全收不到尾。

**历史区字段命名的规矩（阶段 2 用）。** 每个字段名要么直接映射到模型已知的概念或某次工具调用的参数名，要么必须在投影开头出现一次图例——不能指望“单词拆开看还挺像”。投影开头固定一行：`seq: <a>-<b> are message sequence numbers in this session — read them with read_history(from_seq, to_seq); files/spec name what that turn touched.` 它每请求只出现一次（动态区），不随轮数增长。

**子 Agent 与回执。** 契约在共享的 system 层，所以根会话、用户驱动 Agent 会话与四个内置子 Agent 都遵循；**角色层因此只写该角色的工具面、产出的形状与专属约束，不复述 system 的规则**（复述既有两份字节的代价，也会在 system 改动后漂移）。子 Agent 回执的报告行改取该子 Agent 的「结论」节（回执头行、改动行、状态行形状不变）。

### 工具结果、取消、图片与附件

**工具结果多块。** `ToolResult`/`ToolResultBlock` 持有 `Blocks`(只允许 `TextBlock`/`ImageBlock`,构造与 `with` 都校验;传入后视为不可变),`(string, IsError)` 便捷构造保留;`Content` 是拉平文本(单文本块即原串,多块按行拼接,图片为占位文案),相等按元素比较。持久化:`tool_result` 恒写拉平后的 `content`,仅当块不是“恰好一个文本块”时多写 `blocks` 数组;旧行与旧读者照常工作,不升 schema。`AgentLoop` 的溢出归档只处理文本、图片块原样保留;`TokenCounter` 对工具结果里的每张图按附件图同一口径(1600 token)估算。**适配器已按各协议发送工具结果图片**:`IncludeToolImages` 为真且结果含图片时,Anthropic 与 Responses 写图片块数组,Chat Completions 在连续 tool 消息之后追加一条携图 user 消息;MCP 工具会产出图片块。关闭“把工具结果图片发给模型”或模型输入能力不匹配时只写 `Content` 占位文本,存储与界面显示不变。

**工具进度。** `ToolContext.Progress`(`Action<string>?`)收到的是长任务实时输出的**最新尾部快照**(不是增量);`AgentLoop` 为每次调用派生独立 context,把它转成 `AgentToolProgress(AgentId, Call, Tail)`,夹在 `AgentToolStarted`/`Finished` 之间,不落库。监听者必须不阻塞(生产者在持锁时调用它以保证有序)。产者有两个:`bash`(长任务输出的尾部)与 `run_code` 脚本内层调用等待审批时的一行 `waiting for approval: <工具>`(由 `ExtensionHostClient` 写、`finally` 里清空,见 forge-host-client)。**App 侧已消费**:`SessionWorkspace` 在工具执行线程上直接把快照写进该调用的实时条目(不派发、不落库),工具行的实时尾部与资源检查器在 UI 线程按自己的 tick 读最新快照;开始/结束仍走 coalescer,详见 `Forge.App/SPEC.md`「资源检查器」。

**工具调用的生命周期事件。** 顺序固定为四步,UI 的卡片状态就按它翻牌:

1. `AgentToolStarted(AgentId, Call, AwaitingApproval)`——循环确定要调这个工具就发,**先于审批**;`AwaitingApproval` 为真表示策略答 `Ask`、这一调用要等用户。发的时机因此是“模型的 tool_use 块已完整”那一刻,不再晚于审批。
2. `AgentToolRunning(AgentId, Call)`——**只在** `AwaitingApproval` 的调用被放行后发一次,让界面把卡片从“等你”翻成“在跑”;免问的调用没有这条,热路径上不多一个事件。
3. `AgentToolFinished(AgentId, Call, Result)`——每个真正执行过的、**没有被回合取消中途截断**的调用的最后一条:回合取消时循环不再为在跑的调用补发 finished,App 靠回合边界清零自己的在飞计数。
4. `AgentApprovalDenied(AgentId, Call)`——被拒调用的**终局事件**:它从不执行,因此不发 `AgentToolFinished`。所以“在飞工具数”在常规路径上由 `AgentToolStarted` 与 `AgentToolFinished`/`AgentApprovalDenied` 成对收口,回合被取消的那一路另靠回合边界清零(`SessionWorkspace` 在回合开始的 `runningTools = 0`)。拒绝仍给模型一个可见的错误结果 “The user denied this tool call.”(工具消息照旧写回)。

**单个工具调用的取消(follow-up)。** `AgentLoop` 给每次工具调用派生一个链到回合令牌的 `CancellationTokenSource`,登记在 `ToolCallCancellations`(`ConcurrentDictionary<(AgentId, CallId), CTS>`,整棵树——根与所有子 Agent——共用一份,因为它们共用一个 `AgentLoop`),在 `AgentToolRunning` 发出**之前**登记(也因此晚于 `AgentToolStarted`:一个还在等审批的调用没有被登记的东西可取消,那条路上的卡片就不给停止按钮)、调用返回后在 `finally` 里注销并释放(`TryRemove(KeyValuePair)`:只摘掉自己那一项,重复 id 的另一条调用不受影响)。
  - `AgentHost.CancelToolCall(agentId, callId)` 取消且只取消该调用:取消走 `CancelAsync`(回调在线程池上跑,UI 线程不被进程树终止阻塞),调用已结束、id 未知或已请求过取消都返回 `false`,与调用自身返回竞争时吞掉 `ObjectDisposedException` 并返回 `false`。
  - 工具因此抛出的 `OperationCanceledException`(回合令牌未取消)被循环转成错误结果 `AgentLoop.CancelledByUserResult`("Cancelled by the user: this tool call was stopped before it finished."),照常写回历史,模型继续;回合取消仍取消全部调用并照旧传播。
  - 不理会令牌、照常返回的工具保留它的真实结果。
  - **同一批并发执行的只读调用各算各的**：`RunCallsAsync` 仍然是全员并发,每条任务一完成就把结果写进该调用自己的槽位(取消 → `CancelledByUserResult`,异常 → 它自己的错误结果),`Task.WhenAll` 只当汇合点、不是失败通道,所以不存在「一条取消把其余调用已产出的结果一起丢掉」;整轮取消由调用方在全部结果落位之后 `ThrowIfCancellationRequested()` 结束,落盘的工具消息因此是一条条真实结局而不是四个「已取消」。
  - 不用 `Task.WhenAny`/`IAsyncEnumerable`:批次必须**全部**有结果才能拼一条工具消息(循环的契约是一次 assistant 消息只配一条工具消息),边完成边消费换不来可观察的东西,却要多一份按完成顺序对回调用下标的记账。
  - `bash` 等命令工具经 `ProcessRunner` 在令牌触发时 `Kill(entireProcessTree: true)`;`spawn_agent` 的子 Agent run 链到该调用的令牌,所以停掉这次调用即取消子 Agent(状态 Stopped "parent cancelled")。
  - 超长结果的转存仍用回合令牌。

**图片输入。** `ImageBlock(MediaType, Data)` 是用户消息的内容块(base64),`AgentHost.RunAsync(instance, ChatMessage, ct)` 接收带图片的用户消息。三个适配器按各自协议编码(Anthropic `image` source、OpenAI 兼容 `image_url` data URL、Responses `input_image`);`MessageJson` 原样持久化。`TokenCounter` 每张图按固定 1600 token 估算。压缩器给摘要模型的永远只是占位文本 `[image: <type>, <n> KB]`(文件为 `[file: <name>, <type>, <n> KB]`),原图与文件内容不进摘要请求。

**工具结果的图片。** `ToolResult`/`ToolResultBlock` 是块列表,不只是字符串(契约的一半由 定:`Blocks` 只允许 `TextBlock`/`ImageBlock` 并在 `init` 与 `with` 时校验,`Content` 是整份结果的文本视图、非文本块各占一行占位如 `[image: image/png, 12 KB]`,`Equals`/`GetHashCode` 手写为逐块比较)。本波在它上面补了两件:`Text` 是工具自己的话(只含 `TextBlock`,逐行,没有占位)给**自己把图片送上线路**的适配器——后者若还用 `Content` 就把同一张图说了两遍;`HasImages` 判断结果里有没有图而不建列表。只有一层嵌套:工具结果里放 `TextBlock`/`ImageBlock`,不嵌套工具结果。

三个适配器各自的形状,以及谁来决定发不发:`ChatRequest.IncludeToolImages`(默认 true)由 `AgentLoop.BuildRequest` 每请求算一次——`AgentOptions.SendToolImagesToModel`(一个 `Func<bool>`,每次请求现问,所以设置开关下一次回合就生效,不必重建宿主)与 `AgentOptions.ModelInputs`(目录里该模型的输入种类;未知视为可收图,与输入框对用户附件的规则一致)。为 false 时**所有适配器都只写 `Content`**,图片仍在存下的消息里,界面照常显示,改回开关只影响下一次请求。

- **Anthropic**:`tool_result` 的 `content` 本来就收块数组。有图且有允许时写数组(`text`(取 `Text`)在前,随后每张 `image`),否则写字符串 `Content`——纯文本结果的线路字节与以前完全一致,提示词缓存的前缀不受影响。
- **Responses**:`function_call_output.output` 收 `input_text`/`input_image` 数组。同上,有图写数组(文本取 `Text`),否则写字符串。
- **Chat Completions**:`tool` 角色的 `content` 只能是文本(协议如此,不是选择)。所以结果文本(带占位,`Content`)照常写进 `tool` 消息,图片随后作为**一条用户消息**发出:`content` 数组 = 一行说明 `Images returned by the tool calls above.` + 每张 `image_url` data URL。多张图只发一条,顺序与 `ToolResultBlock` 的次序一致。协议要求一次 assistant 调用的所有 `tool` 消息紧跟其后,所以连续的 `tool` 消息按一组写:整组写完之后才追加这一条携图用户消息,绝不插在两条 `tool` 消息之间。

溢出与计费:文本超阈值移入 Artifact 时只搬文本,图片跟着结果留下;`TokenCounter` 把工具结果里的图片按与顶层 `ImageBlock` 相同的 1600 token 估算;压缩器给摘要模型的仍是占位文本。

**文件附件。** `FileBlock(MediaType, Data, Name?)` 承载 PDF/音频/视频(base64)。各协议能承载的种类是静态表:`AnthropicProvider.WireInputs`/`OpenAiCompatibleProvider.WireInputs`/`OpenAiResponsesProvider.WireInputs`,按媒体类型细判用 `ProviderAttachments.CanCarry(kind|protocol, mediaType)`。编码:Anthropic PDF → `document` base64 块;OpenAI 兼容 PDF → `{"type":"file","file":{filename,file_data:data URL}}`、wav/mp3 → `input_audio`;Responses PDF → `input_file`(filename + file_data)。线路形状不存在的组合(Anthropic/Responses 的音视频、Chat Completions 的其他音频与视频)在**构造请求体时**抛不可重试的 `ProviderException`,请求不会发出,绝不静默丢弃——此句约束**用户附件的构造期**。**助手历史消息中的 FileBlock** 属用户历史行为,适配器无法承载时允许丢弃,但必须保留语义占位且不影响轮次执行(决策 4)。`MessageJson` 以 `"type":"file"`(media_type、data、可选 name)持久化;搜索/全文/压缩输入里只出现占位 `[file: <名称或类型>, <n> KB]`;`TokenCounter` 按每个已开始的 KB 250 token 估算(PDF 经验值,音视频同用)。文本文件不是 `FileBlock`:由 `TextAttachment` 内联成带 `File: <名称>` 头和自适应反引号围栏的 `TextBlock`。

**带附件的插话。** `AgentInstance.Interject(IReadOnlyList<ContentBlock>)` 与 `Interject(string)` 并存;`TakeInterjections()` 返回 `Interjection`(`Content`、键入文本 `Text`、附件 `Attachments`)。送达时所有待送插话合并为**一条**用户消息:键入文本以空行(`"\n\n"`)连接成一个文本块在前,随后按顺序是全部附件;每条插话各发一个 `AgentInterjected(AgentId, Text, At, Attachments)`:`Text` 是键入文本(纯附件时为空),`Attachments` 是该插话的附件列表(无附件时为空列表),元素就是调用方交进来的同一批块实例,UI 据此描述纯附件插话并按实例对上自己的小片。

### 交互、Web 与网络

**`ask_user`。** `AskUserTool` 仅在 `AgentHostOptions.QuestionHandler` 存在时注册:模型给出问题与可选项,回合挂起等待处理器返回答案(选项或自由文本),取消即返回取消结果。它是只读工具,默认策略放行。多选题可带 `minSelect`/`maxSelect`(整数,1 ≤ min ≤ max ≤ 选项数,允许自由输入时再加 1,因自由文本算一次选择;单选题带这两个参数会报错,提示需要 `multiSelect`)。用户可跳过单个问题,结果里该题输出 `<header>: (skipped)`;全部跳过时 UI 不提交,而是用“忽略”(Declined)。用户也可对单题发起“讨论”(原因可选:不够清楚/与问题无关/需要更多上下文,另可附说明):结果里该题输出 `<header>: (discussion requested, reason: …) <说明>`,并在末尾追加指令——模型须先用普通文本与用户讨论、澄清,同一条消息里不得再调用 `ask_user`,之后只对未解决的问题再次调用 `ask_user`(已有答案沿用)。
