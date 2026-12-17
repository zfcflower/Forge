# 02 Agent 运行时

本文件说明 FORGE 的 Agent 循环、工具面、子 Agent、上下文管理、计划与评审门禁、用量与限速、自动化引擎。

## 2.1 循环

一次回合是不断重复的“流式请求 → 审批 → 执行 → 回写”：

- 模型输出流式增量（文本、思考、工具调用）经事件通道发往 UI；UI 侧按渲染帧合并，每帧最多更新一次。
- 工具调用按副作用分批：连续**只读**调用并发执行，**有副作用**的调用依序逐个执行；所有结果按调用顺序写成一条 Tool 消息。
- 审批看**本次调用的边界**加设置页 `tools` 的全局档位（「工作区授权」默认 / 「全部授权」）：读一律免问（含工作区外）；网络收发都不限制；写与执行在工作区内免问——工作区的范围包括它的 git 远端、PR 平台与配置的 MCP 服务器，远程写入不弹卡——只有参数里点名了本机上工作区外的路径（绝对路径、`~`、`..` 逃逸）才弹一张卡，允许后工具才真的越过边界；插件、MCP 与网络类工具按同一规则（批准即授权），只剩插件审批与删除确认仍必问。档位每次求值现读，改完从下一次调用生效。一文件 C# 应用的运行（`dotnet run --file`）与其他程序一样按命令行判边界、读不出的不问，细则与后果见 forge-io SPEC「运行一文件 C# 应用按命令行判边界」。
- 取消回合时，每个待决调用都补一条“已取消”结果，历史始终合法。
- 工具结果超过内联上限（默认 32,000 字符，设置页可调 4,000–256,000；`ls`/`find`/`shell`/web/git/MCP 等适用）时转存 Artifact（`forge.db` 的 `artifacts` 表 + `<UserData>/artifacts/<会话 id>/`），上下文里只留码点安全的头尾预览与一条收据（保留量、总行数、artifact id、可直接抄的下一步），模型用 `read_artifact` 按**行号**取回（负数从末尾数，一次最多 `OutputBudget.ReadWindowChars` 个字符，单行超窗时用 `column` 续读；只能读本会话的 artifact）。
- 单次工具调用可被单独取消（`AgentHost.CancelToolCall`）：取消链到回合令牌、登记在整棵树共享的取消表；工具抛出的取消转成“用户取消了该调用”的错误结果写回历史，回合继续。`shell` 等进程工具会杀整棵进程树；`spawn_agent` 没有同步模式，它一律立即返回（见工具表），它的 Reviewer 种类（评审入口）也一样。**模型回合里不再有等子 Agent 的阻塞路径**：还在用阻塞的 `SubAgentScheduler.SpawnAsync` 的只有自动化（`AgentHost.SpawnChildAsync`，它要的正是孩子的结论，且不发生在模型回合里）。`spawn_agent` 的子 run 刻意不链在发起它的那次调用/回合的令牌上（见下面工具表），子 run 刻意不链在发起它的那次调用/回合的令牌上（它要活过发起它的回合），只由 `subagent_stop`、所属会话的停止（按父会话取作用域，根会话停整棵树）或运行时拆除结束——拆除之后不再接受新的派生。
- 事件通道无界、不丢事件；UI 合并由 `FrameCoalescer` 完成（`DispatcherPriority.Background`，单次 flush 上限 2048 项）。

## 2.2 工具面

工具由四类来源合成：Core 内置、App 内置（文件/git/web/spec/扩展编写）、插件工具、MCP 适配器。同名以**首个注册者**为准（内置优先）；`run_code` 的脚本面里插件工具在前、同名先注册者生效。

### 内置工具清单（条件注册见各项；MCP 服务器工具另计）

文件与 shell 工具的路径参数接受工作区相对、绝对与 `~/`（用户主目录；`~user` 不支持）。

| 组 | 工具 | 副作用 | 说明 |
|---|---|---|---|
| 文件/搜索/shell | `read` | 只读 | 纯文本窗口读：返回文件原文（无行号、无工具写入的文件信息行），`offset`/`limit` 按行分页，默认 2000 行；单次内联上限默认 32,000 字符（4,000–256,000，与转存阈值同一个设置），超限用 `next: read {"path":…,"offset":N}` 续读，单行超限时附 `line N truncated at col K`；BOM 嗅探 + 严格 UTF-8 前 8 KiB；二进制即报错 |
| | `write` | 写 | 整写走原子替换（临时文件 + fsync + 改名）；整文件覆盖要求本 Agent 已读全该文件，只读了一部分时用 `edit` 或先把剩下读完；`append` 为普通追加 |
| | `edit` | 写 | 要求唯一匹配；0 次或多于 1 次且未 `replaceAll` 即报错并给行号；同路径串行 |
| | `copy` / `move` | 写 | `from` 收路径/glob（`* ? [..] ** {a,b}`）/数组，单个普通路径时 `to` 是确切新路径，多源或含 glob 时 `to` 就是目标目录（尾 `/` 可不写，各源保留自己的名字）；`copy` 的源可在工作区外（读不问），只有目标在工作区外才出卡；全部校验后再执行；目标已存在默认报错，`overwrite` 才替换文件/合并目录；目录树 ≥64 文件时并行复制；不复制链接与 `.git` |
| | `delete` | 写 | `path` 收路径/glob/数组；非空目录须 `recursive`；删链接不碰目标；工作区根、用户主目录本身与 `.git` 不可删；≥64 文件时并行删 |
| | `ls` | 只读 | 只列一层（更深用 `find`）；列出多少由字符预算 `totalChars` 决定（默认 = 会话内联预算，低于 1000 抬到 1000 并声明；10000 条只是内存护栏），显式目录不套忽略规则，链接以 `l` 标记，被忽略的条目在末行点名 |
| | `find` | 只读 | 遍历 + glob（`* ? [..] ** {a,b}`，与 `copy`/`grep` 同一套引擎；匹配基准是工作区根，域外起点用它自己的目录），列出多少由字符预算 `totalChars` 决定（默认 = 会话内联预算，低于 1000 抬到 1000 并声明），`depth` 默认 16、上限 64，遵循完整 gitignore 语义；`includeIgnored` 这一次不套忽略规则（`.git` 与链接照旧跳过） |
| | `grep` | 只读 | 托管引擎（可选 ripgrep 加速），`glob` 收同一套模式（含 `{a,b}`），`includeIgnored` 同 `find`，默认 100 条命中（工具常量，每次调用可用 `limit` 抬高，上限 10000），单文件 8 MiB，并发 `min(核数,8)`，正则 2 秒超时 |
| | `shell` | 执行 | 先 Direct（参数向量、不经 shell），出现 shell 语法才走解释器；命令串的解析器是**平台的那个 shell**（Windows 上 `pwsh`，缺它时 `cmd.exe`；Unix 上 `bash`/`sh`），与工具名无关，多行或嵌套引号的命令应先写成文件；每流 512 KiB、默认超时 120 s（1–600）、全局并发 8；超时/取消杀整棵树；与内置工具重叠的命令照常运行并在结果里提示该用的工具，读（文件、git、网络）从不拒绝，写只在不持有 `write`/`edit` 时拒绝；只由只读命令和 `|` 组成的行（`cat`/`ls`/`grep`/`find`/`wc`/`diff`、PowerShell 的 `Get-ChildItem`/`Get-Content`/`Select-String` 等，可带通配符，但无重定向；`git`/`dotnet` 不算）按只读审批，工作区外也不出卡；网络命令（`curl`/`wget`/`ssh`/`scp` 等）收发都不出卡；git 只认自带子命令（别名与扩展拒绝）；读 git 与读 `gh`/`glab` 的 PR/检查/MR 命令对所有调用者开放，`gh pr|run|workflow|api` 与 `glab mr|issue|ci|api` 的写操作一律拒绝（出货是 App 的动作、合并是人的决定，shell 不是绕过去的路），git 写要求持有 `git_*` 工具，切分支与拉推仍归 `git_branch`/`git_sync`;只过滤管道输入的 `grep/head/tail` 放行；非廉价命令按工作区串行（等锁不计超时）；子进程的 `TMPDIR`/`TMP`/`TEMP` 指向本会话的 `.forge/context/_work/<sessionId>`，系统临时目录本身仍拒绝点名 |
| | `repo_map` | 只读 | 目录骨架（每层标直属文件数，ignore 感知、有界）、构建入口（`*.slnx`/`*.sln`/`*.csproj`/`package.json` 等，只给路径不猜命令）、按扩展名的文件计数;被目录数上限或深度裁掉时分两种说法:前者说 narrow path——调大 `depth` 只会被同一个上限再丢一次 |
| 代码智能 | `file_outline` | 只读 | 一个文件声明了什么:名字、种类、行号，按语言服务器的嵌套缩进;比整篇 `read` 便宜 |
| | `find_symbol` | 只读 | 名字在哪声明，精确到种类与所属类型，不含注释与字符串里的同名文本;它是唯一没有文件可判语言的一个，所以一次只问一个语言(可选 `language`，省略时按 id 序尝试有服务器的语言、用第一个起得来的)，答案写明来源语言，空答案点名其他可选 id |
| | `hover` | 只读 | 这个位置上的符号是什么:类型、签名与服务器带的文档;编辑器里悬停一次就有的答案 |
| | `goto_definition` | 只读 | 这个位置上的符号定义在哪 |
| | `find_references` | 只读 | 谁在用它、改动的影响面，请求带 `includeDeclaration` 所以含声明与使用，按路径与行号数值排序（协议不标哪条是声明，答案不声称) |
| 会话 | `todo` | 读/写按参数 | 6 种操作：`list`/`add`/`update`/`remove`/`promote`/`plan_summary_get`；写操作先确认条目属于本会话；计划摘要随 `add`/`update` 的 `planSummary` 写入 |
| | `set_title` | 写 | 仅在会话首轮可命名；有 Agent 种类的会话（Agent 会话、子 Agent）名字后附 ` · <种类>`；用户改名永久优先，只写 `sessions.title_source`，不动分支与目录 |
| | `ask_user` | 只读 | 仅在宿主提供问题处理器时注册；问题卡（关于/选项/自由文本/选项补充）；支持多选 min/max |
| | `skill` | 只读 | 按名返回 `SKILL.md` 全文（没有私有截断；超内联预算由循环转存 artifact）；名字只在本会话发现的四个技能根里解析 |
| Agent | `spawn_agent` | 只读 | 派生内置 Scout/Worker/Plan/Reviewer 或用户 Agent；`<kind>-<n>` 登记；只有根会话与用户驱动 Agent 会话的顶层 Agent 能派生（模型派生的一层子 Agent 不能再派生，无孙级）；没有 `tools` 列表的用户 Agent 会被拒绝派生（返回错误并引导模型问用户选角色）；不能关闭子 Agent 时用它停；可选 `model`/`provider`/`thinking` 只作用于这一次派生（`models` 给确切 id，多命中列候选绝不猜），不写设置，与 `resumeId` 互斥（Reviewer 同样可用，见 2.7）；不带覆盖时种类当次用的模型/推理强度在每次 spawn 现读设置页当前值；**一律立即返回「已启动、尚无报告」并让子 Agent 在后台继续跑**，父回合不再被堵住（同一个回合里可以继续 spawn 或干别的，回合结束后用户也能给它新任务），子 Agent 结束时以回执消息回到父会话（父在跑回合就折进那一轮：下一批工具边界读到，或回合收尾前补的一轮里读到；父空闲就把回执当成下一轮的任务立刻跑起来——代码与 SPEC 都是这条；模型派生的子 Agent 没有标签，回报直接进它自己的实例；没有 App 接缝时父实例内存与 store 照写）；后台子 run 不链在发起它的那次调用/回合上，只能由 `subagent_stop` 或父会话的停止（按调度器的登记表停，不看可能还没刷新的子 Agent 行）结束，状态行带真实停止原因；传 `kind: "Reviewer"` 不裸派只读子 Agent，而是走评审管线：带 `review.stepId` 评该步骤（启动前绑工作树指纹，步骤门禁只认它），不带 `review` 评分支（任务文本作意图）；`review` 还接受 `base`/`paths`/`focus`，`stepId` 与 `base` 互斥；宿主没有评审管线时该调用以解释性错误拒绝（契约见 `forge-core-sessions` R8） |
| | `subagent_steer` | 只读 | 在工具批次边界重定向子 Agent（已发调用跑完，未开始的补 `skipped`） |
| | `subagent_followup` | 只读 | 子 Agent 本应结束时注入后续指令并继续 |
| | `subagent_stop` | 只读 | 只取消该子 Agent，待决工具补 `Cancelled.`，父收到非错误结果 |
| | `models` | 只读 | 列已连接提供商的模型与各自接受的思考档位（隐藏模型不列，`provider` 可收窄，单次上限 400 行） |
| 检索 | `read_session` | 只读 | 按区间取回本会话自己的过去，`scope` 选单位：`turns`（按轮区间取回**托管上下文的 entry 原文**——任务 + 回复 + 收据，折叠块的 `retrieve:` 行即用法，一次最多 50 轮）或 `messages`（默认，按 seq 区间取回**原始消息**——收据的 `seq` 字段、折叠块的 `originals:` 行或轮内收回注记即用法，头行回显轮号）。两个 scope 都按条目边界分页（budget 与转存阈值同值）并给可直接照抄的 `next` 指针，一次回答硬上限 200,000 字符，单条超 budget 转 Artifact 分片读 |
| | `search_session` | 只读 | 全文检索本会话：`scope: turns` 查历史轮的原文（任务与回复，命中给轮号、seq 范围与片段），`scope: messages`（默认）查历史消息（FTS5，命中给 seq、score 与匹配片段） |
| | `read_artifact` | 只读 | 读回超长输出转存的 Artifact（不可关闭）：`offset` 是 1-based 行号（负数从末尾数），一次最多 `OutputBudget.ReadWindowChars` 个字符，单行超窗时用 `column` 续读；只能读本会话的 artifact |
| Web | `web_fetch` | 只读 | 只取 http/https；默认拒绝回环/私网/链路本地；手动跟随最多 5 跳、每跳重查；正文上限 5 MB、30 秒超时；HTML 转纯文本 |
| | `web_search` | 只读 | 后端 Exa（无密钥走公共 MCP，默认）/ Tavily / DeepSeek（可用模型提供商的密钥）/ Brave / SearXNG；无可用后端时工具不注册；后端工厂每次调用现取 |
| Git | `git_status` `git_log` `git_diff` `git_fetch` | 只读 | 仅仓库项目的会话提供（General 常规会话不提供：其目录在共享的 General 仓库内，git 工具会看到所有常规会话的改动）；远程失败以结构化结果返回而非抛异常；`git_diff` 支持 `base`、`paths`、`statOnly` |
| | `git_branch` `git_sync` | 写 | 按工具名固定划分；推送只允许 `--force-with-lease`；拉取策略来自用户设置；只有根会话拿到 |
| | `git_commit` | 写 | 只给用户手动开的 Agent 会话：提交它自己轮次改过的路径（`git commit --only` 语义），根会话用步骤提交与 Git dock，模型派生的子 Agent 不给 |
| 评审意见 | `review_comments` | 只读 | 只用本会话的本地评审意见（面板里的用户意见与 reviewer 发现），与 git 工具同一条件、且需要会话有评审库；见 04 |
| | `review_comment_resolve` | 写 | `apply` 关闭、`push_back` 置待裁决、`clarify` 置等你回答；草稿不可答复 |
| 规格 | `spec_get` `spec_graph` `spec_validate` | 只读 | 读单节点与链接、走图、校验悬挂链接与重复 id；仅当编排开启或工作区已有带 `id` 的规格时注册（会话启动时一次性决定）；规格的查找与修改用 `grep`/`edit` |
| 扩展编写 | `extension_list` | 只读 | 列出已装与待决扩展 |
| | `extension_stage` | 写 | 一个工具两种意图：`mode: create`（默认，id 不存在才通过）或 `mode: update`（替换已装版本，id 必须存在）；暂存草稿并提交审批卡，阻塞到用户决定 |
| | `extension_manage` | 写 | 一个工具两种动作：`operation: disable` 注销工具（可恢复，不出卡）/ `operation: delete` 永久封锁（同 id+version 删除后不可恢复，出确认卡） |
| codemode | `run_code` | 执行 | 不内联工具名与 schema（脚本里 `Tools.Names`/`Tools.Describe()` 按需取）；脚本面只有白名单引用（无 `System.IO`/`System.Net`），作用面就是那些内层调用，它们逐次按边界判定；见 11 |
| MCP | `<server>__<tool>` | 默认执行；服务器声明 `readOnlyHint` 或配置 `readOnlyTools` 的是只读 | 服务器工具适配器，审批卡显示服务器段 |
| | `mcp_tool_search` | 只读 | 选面上限隐藏工具时的回取入口，命中即 pin 并当场重发工具面 |

另有 **`message_session`**：只给根会话与它的 Agent 会话（见 §2.3），参数 `(target, message)`，异步投递。

### 工具开关与热加载

- `settings.json` 的 `preferences.toolsDisabled` 是开关集合（去空白、去重、按序数排序，为空不写）；三个检索工具（`read_artifact`、`read_session`、`search_session`）、三个子 Agent 控制工具、`skill` 与 `message_session` 是必需项，写了也忽略——前两个是会话自己的过去，harness 会把模型直接指到它们，`search_session` 是子 Agent 自己找轮号与 seq 区间的路。
- `spawn_agent` 按自己在允许清单里的条目开关，它的评审参数与步骤门禁随 `reviewToolEnabled`；不再有“允许派生 Agent”总开关。
- 工具面是可替换快照（`ToolSurface`：版本 + 注册表，`Volatile` 读）：版本未变复用同一 `Definitions` 数组，提示词缓存不破；集合没变时不发布。批准后的下一次模型请求就能看到新工具。
- 某个 Agent 下一次请求会收到哪些工具，只由 `AgentHost.SelectTools(定义, 深度, 是否用户驱动的会话)` 回答（白名单、深度与 `extension_*` 规则的一次应用），资源窗口与 `PrefixFingerprint` 都读它；`AgentHost.AllTools` 仍是宿主级注册表（含已禁用），不能当成某个会话的工具面——同一个根下所有标签共用一个宿主，按它统计会让根与 Agent 会话显示成同一张表。设置页 `tools` 分区的目录是应用级清单（`ToolCatalog.Describe`，组合根算出来），不读宿主，也不随会话变。
- `run_code` 的脚本面收插件工具、全部文件与 shell 工具、`repo_map`、五件代码智能工具、三件 `spec_*`、web、只读 git(`git_diff` 除外)与全部 MCP;git 写工具与扩展编写工具不进。Extension Host 就绪时,持有 `run_code` 的 Agent 直出**一次调用就能终结的读取**——十件文件/shell 工具、`web_fetch`/`git_status`/`git_log`、`repo_map`、五件代码智能工具与三件 `spec_*`——而 `web_search`、`git_fetch`、插件与 MCP 工具只在脚本里调用;宿主不在就全部直出。细则见 forge-app SPEC「会话运行」与 forge-core SPEC。

## 2.3 子 Agent

- 内置四种：**Scout**（只读侦察，read/grep/find/ls + `web_search`/`web_fetch`）、**Worker**（实现一个任务，加 edit/write/copy/move/delete/shell + 两个 web 工具）、**Plan**（只读产出有序计划，同样带两个 web 工具）、**Reviewer**（只读评审，多一个只读 `git_diff`，**不带** web 工具——抓来的网页是不可信输入，不进结论）。模型与思考强度可分别设置。
- 生成：`spawn_agent` 按 `<kind>-<n>` 登记实例，同类型共享稳定提示词前缀以命中缓存；同类型实例可按 id 续跑（当前未在运行）——完成回执头行用 agentId 命名孩子（`子 Agent <agentId> (<kind>)`），可复用的回执末尾带 `· 可复用`，把该 agentId 当 `resumeId` 传回即确定性续跑，`fresh: true` 新开。可选 `model`/`provider`/`thinking` 只作用于这一次派生：`models` 给出确切 id 与接受档位，解析器绝不猜（多命中一律列候选），thinking 夹到模型接受档并在回执注明，覆盖不写设置、与 `resumeId` 互斥。
- 并发与深度：只有会话顶层 Agent（根、用户驱动的 Agent 会话）能派生一层子 Agent，模型派生的子 Agent 不能再派生（无孙级）；整棵树的活跃 Agent 数默认 4，可在 `agents` 分区调到 1–16（扩容立即唤醒排队中的 Agent，缩容不打断已在跑的一轮）；父 Agent 等子结果时交还名额，避免嵌套死锁。
- 模型不可用：非根、非用户手开的 Agent 会话里，启动前发现目标提供商没有清单（未探测）时不回退；有清单而不含所配模型时回退到该提供商默认模型（非空、在清单内且不等于所配模型），默认模型不可用时再取第一个已连接（非 ACP）提供商的第一个模型；请求失败时再回退一次（见 `forge-core-loop` 的轮内模型回退）。推理档位下限只在回退或该种类没有自己的条目（继承）时生效：Reviewer `high`，其余至少 `medium`（用户显式设的可用档位照旧）。回退静默、不写设置；根与用户手开的 Agent 会话不变（规则见 `forge-app-settings` R11 与 `forge-core-loop`、`forge-core-providers` 的模型回退条目）。
- 生命周期事件：`Started`（父发出）→ 仅在确实等名额时 `Queued` → `Running` → 每个 run 恰一次 `Finished`（含异常与父取消；父取消记 `Stopped "parent cancelled"`）。用量是本 run 增量，耗时从 spawn 起算（含排队）。
- 控制语义：转向只在工具批次边界生效（批次内多条转向合并成一条消息、一个事件）；后续指令在子 Agent 本应结束时注入；停止只取消该子 Agent。
- 树上的子 Agent 行有两个来源：存储里按 `parent_session_id` 推出的历史行（重启后也在），与会话加载后的实时名单（带运行状态）；状态从最后几条存储消息推断，推不出显示“已结束”，不把未知当完成。
- 结束的子 Agent 收进底部组“SubAgents 历史 (n)”，可只读重放；没有运行/排队/已结束条目时整块从布局中移除。
- **Agent 会话**：用户在活动根会话下手动增加的子会话（种类在项目树的「新建 Agent 会话」二级菜单里选定，之后固定），跑在**根会话的 `AgentHost`** 里（共用工具面、审批处理、取消表、树内并发名额与限速）；存储形态与模型派生的子 Agent 相同（`parent_session_id` = 根、深度 1、初始上下文空白），区别只在**由用户驱动**。两条隔离是机械的：用户所有的实例不进模型可见名单，`spawn_agent` 续跑与 `subagent_steer`/`subagent_followup`/`subagent_stop` 对它一律按未知 id 处理；深度同为 1，可再派生一层（它自己的孩子不再能派生）。在根标签按停止**连带停**它名下的回合与已投递未开跑的消息，子会话标签的停止只停自己。
- **`message_session`**：根与它的 Agent 会话之间唯一的通道。**没有授权表**：目标只要在同一棵树里、仍是活动会话、名字能唯一解析就能收（从输入框 `@` 弹层点选只决定本轮要不要给模型一段投递注记，不产生任何许可）。调用是**纯异步投递**：立刻返回“已投递 #n / 已排队 #n”并明说“未完成，你现在没有结果”。回执是发起方的**下一个任务**：空闲立刻起一轮；正在跑回合就折进那一轮（工具批次边界读到，或收尾前补的一轮里读到）——那一轮照常带投递工具，但不能回给刚回复的那个会话（起于回执的那一轮整轮拒投），所以 A 投→B 回→A 再投递不会变成无人看管的循环。**回程回执**（定稿）：对方一轮结束——完成、失败、被停止都算——向发起方写一条结构化消息：头行（回复编号、来自谁、状态、指回发起方那条派发的 `read_session` 指针）、报告行（对方最终回复原文，**上限 4000 字符/250 行**，超出转 artifact 并在报告后附一行事实 `[--- full report: artifact '<id>' · next: read_artifact {"artifactId":"<id>"} ---]`，复用 `read_artifact`），**不带工具调用清单**。状态必填：失败/停止也发回执，否则发起方只能把“没有消息”当成功。送达时机：发起方空闲就作为它自己的新回合开始，正在跑回合就折进那一轮；窗口不能跑它时写库，重开按回执回放。投递本身不弹审批卡，对方回合内的工具调用照常审批；目标只读时直接报错。**双向都能发起**：根可以投给它的 Agent 会话，Agent 会话也可以投给它的根，不需要事先点名。
- **`write` 覆盖检查**：每个 Agent 实例一份内存读取记录（`路径 → (长度, mtime)`，由 `read` 记录），`write` 覆盖已存在文件时在路径门内比对，没读过或已被改则报错不写；`edit`/`append` 不检查，但只在“编辑前磁盘状态与本 Agent 记录一致”时才更新记录；记录不设上限、不落盘，实例重建即清空。完整规则见 `src/Forge.IO/SPEC.md`「`write` 覆盖检查」，热路径须给基准数据。

## 2.4 插话、排队、转弯、停止

- **插话**：消息在当前工具批次之后送达正在运行的 Agent；若回合先结束则成为下一回合。文字 + 附件合并成一条用户消息（键入文本以空行连接成一个文本块在前，附件随后），UI 为每条插话留一行提示（`插话：文字` / `插话：2 个附件（图片、report.pdf）`），这一行按用户自己的话显示——13px、主文字色（`TextPrimaryBrush`），与用户消息气泡同档，不像其它提示那样是 11px 的次要色 caption。
- **排队**：显示为小片，回合结束自动发送；运行中 Enter / Ctrl+Enter 默认排队。
- **转弯**：取消当前合并立即发送。
- **停止**：取消当前回合并暂停队列；空草稿发送即恢复队列。
- 附件随插话一起送达；未送达的插话连同附件回到队首。
- **等待期可撤回编辑**：排队小片与尚未送达的插话小片都带「撤回并编辑」按钮——从队列/待送达列表里取掉，文字接在已有草稿之后、附件放回输入框，绝不覆盖正在写的内容。插话一旦被循环在工具批次边界取走就不可撤回（`AgentInstance.Withdraw` 返回 false），小片随 `AgentInterjected` 自行消失并提示“已送达模型”；排队消息撤回收到了评审面板交办的那种消息时同时通知来源方“已撤回”。

## 2.5 托管上下文与确定性折叠

模型的历史区不是原始对话流水，而是**每轮一条 entry** 的累加，一条 entry 是三消息：任务发 `user`、回复发 `assistant`（原样，不加标题）、收据发 `tool`（一个 synthetic 的 `evidence_receipt` 调用 + 它的结果 `{"turn":…,"seq":"a-b","reads":[…],"writes":[…]}`）。每个回合开始时由 `turn_ledger` 重建一次历史区（折叠块 + 未折叠轮的 entry）；**回合内不受影响**——本回合的每一次请求都带着本回合的真实交换（工具调用与结果全在），不裁剪、不收据、不摘要。完整算法与找回路径见 [16-context-compaction.md](16-context-compaction.md)。

- 缓存:兼容/Responses 协议的请求默认带 `prompt_cache_key`(lineage 根)与 `prompt_cache_retention`;拒绝这两个字段的端点由适配器一次性降级记住,之后不再发。
- 预算 `U = W − R`（窗口减输出预留）：回合首请求用触发线，回合内用回合内线（默认都是 85%，过线时的轮内收缩见 forge-core「轮内收缩」）。**没有目标线**——折一次就折到底。
- 过线时把除最新 N 轮以外的**已结算**轮全部折进指针块（N 默认 3，设置里可调 1–10）。折叠不花模型调用，一次折到底与折一半代价相同，而折得越深下一次折叠越晚——所以不设“折到百分之几”。折叠 = 一次单调 `folded` 标记 + 一次重渲染，**零模型调用、零摘要**。
- 指针块固定三行：`[--- compacted: turns a–b · seq x–y · n turns · body not in context ---]` / `[--- retrieve: read_session {"scope":"turns","fromTurn":…,"toTurn":…} ---]` / `[--- originals: read_session {"fromSeq":…,"toSeq":…} ---]`。`body not in context` 说明这些轮的正文已不在上下文里，两个 lookup 就是取回入口。它**不聚合任何内容**——聚合“做完了什么”会变成变相摘要，而它过去聚合的 `unresolved` 已随状态节一起删除；entry 也不承载“每轮记忆字段”，持久信息由回复本身与仓库（SPEC / TODO / `reports/`）承担。
- 回合内撞窗口：折到只留最新 1 轮后重发一遍（普通折叠仍按配置的 N 轮）；仍不够（本回合自身超窗口）按原错误失败。没有第二级压缩。
- 手动 `/compact`：折叠到只剩最新 N 轮，忽略阈值与开关，不再接受“关注点”（折叠是确定性的，没有可steer的余地）；命令词必须整词匹配，`/compact` 后跟任何文本（含 `/compactfoo`）都不算命令，按普通消息发出。
- 找回：entry 收据里的 `seq` 与折叠块的 `originals:` 指向 `read_session`（`messages` scope）；超过内联上限的工具输出仍在 artifact 里，用 `read_artifact`。折叠轮的 entry 用 `read_session` 的 `turns` scope 取回，`turn_ledger` 的全文索引用 `search_session` 的 `turns` scope 查。
- 旧会话（无 ledger 行，或宿主没配 ledger）继续走 `summaries` 摘要视图 + 原始尾部；新会话不再写摘要。摘要级与收据级的代码、`compaction.summarizer` 槽位都随本变更删除。
- 计划摘要（`plan_summaries`）与此无关，另存：每次替换把旧文本记一条修订，每会话保留最新 50 条。

## 2.6 计划与 TODO

- 清单按**分组**组织：`todo add` 带 `group`（按标题找，没有就新建）把条目收进该组步骤；不带 `group` 进**待排散项队列**。`promote` 把一条散项升成以它命名的新分组，继承其 id 与标题。
- 同一时刻只有一步 `in_progress`（存储层保证：写 `in_progress` 会把同会话其它 `in_progress` 退回 `pending`）；`paused` 表示等外部输入或依赖，永不触发步骤提交。
- 序号层内致密：`(session_id, group_id)` 是一层（`group_id` 为 NULL 即待排区），插入/删除/移动只重排本层；分组顺序只增不减（没有分组删除入口）。
- `update` 接受 `commitSubject` / `summary` / `verification`；状态变 `done` 先过**步骤完成门禁**（2.7），通过后才提交这一步，提交结果（短 sha 或失败原因）写进工具结果；提交失败不回滚 done。
- 计划摘要随写入带上：会话还没有摘要时，把步骤加进组的那次 `add` 必须带 `planSummary`；`update` 不带 `id`、只带 `planSummary` 重写整份摘要。三段（**Summary / Changes / Testing**）成为 PR 正文的来源。
- 面板：置顶输入行（计划入口 + 输入框 + `＋` 按钮）→ 未完成分组（组行 + 步骤，未完成组始终展开）→ 待排散项 → 完成区（已完成分组收成一行、可展开）→ 历史压底。面板**只读**：没有勾选框、不能改状态，只支持新建、删除**用户自己加的条目**、同层拖拽调序、失败步骤重试提交；计划里的条目由 agent 收口。新条目落库时若会话空闲且队列为空，面板会把它交给 agent 开工；删掉正在做的那一条会停下当前回合（契约见 forge-app 「TODO 与计划面板」）。

## 2.7 步骤完成门禁与评审

### 完成门禁

**改了代码的步骤要标 done，必须先有 `spawn_agent` 的 Reviewer 对该步骤的 approve 结论与非空、且不是 `not verified` 的 verification；没改代码的步骤直接放行。**

- 证据来源是窄接口 `IStepChangeProbe.ProbeAsync(sessionId, workingDirectory, ct)`，返回 `NotApplicable` / `Clean` / `Dirty` / `Unknown`：
  - 无 probe、`NotApplicable` → 放行；`Unknown` → **失败关闭**并写出 git 的原因；`Clean` 且该步骤没有自己的 `CommitId`、也没有基线 → 放行；步骤基线（首次转 `in_progress` 时记下的工作树内容指纹）与当前相等 → 放行；其余要 approve + 有效 verification，且评审结论记录的工作树指纹必须等于当前指纹（评审后内容变过即过期，需重新评审；`Clean` 但内容与基线不同表示代码在步骤自己的提交之外被提交了，同样要评审）。
- 门禁在写状态**之前**判定：拒绝时条目状态不变、不提交；只上抛取消，probe 其它异常按 `Unknown`。
- 结论落 per-host `StepReviewLedger`（按 session + step），App 经 `StepReviewLedgerStore` 持久化到 `reviews.db.step_review_verdicts`：重启后恢复仍与当前工作树指纹匹配的结论；未配置 store 的宿主重启后需重新评审。步骤离开 done 时 `Forget` 并删除台账行。
- 三个相互独立的开关（均在 `settings.json`）：`reviewToolEnabled`（**默认关**）——Agent 能否拿到步骤评审参数（`spawn_agent` 的 `review`）与是否装步骤门禁，建宿主时读取；关掉时管线仍在（评审面板仍能评审这一步、人仍能手工批准），只是没有门禁要求它；`stepReviewRequired`（默认开）——改了代码的步骤标 done 是否要过本节门禁，每次尝试读取；`reviewAutoFix`（默认关）+ `reviewAutoFixMaxRounds`（默认 3，1–10）+ `reviewAutoRereview`（默认开，每个 verdict 最多自动重评一次）——`request changes` 后 Agent 自己修复并再评审，同一步骤已完成的非 approve 评审达到上限时停止并用 `ask_user` 问用户，一次评审的发现要合并在一轮里全部修；关掉自动修复则只向用户汇报并等待。旧总开关 `workflowGatesEnabled` 已删除，仅在加载旧文件时把 `false` 迁移为 `stepReviewRequired=false`。`ledger.Rounds` 在 approve 或步骤离开 done 时清零。非空 verification 是固定行为，不可关。**门禁还读未解决的评审意见**：App 经 `IReviewFindings`（`Git/ReviewFindingSeam.cs`）回答"这个步骤还有几条未解决的 blocking/major 意见"，非空时拒绝并点名（最多 5 条 `rc/<id> @ path:line`）；Reviewer 的结构化发现由评审入口在写结论**之前**经 `IReviewFindingWriter` 落成 `review_comments` 里作者为 `reviewer` 的行（位置能在 worktree 确认的是行级并带文本锚点；无路径、无行号或位置无效的落评审级 `kind=Review`，两者都参与阻塞），人在评审面板解决或驳回后门禁才放行。该 seam 存在但读失败时门禁失败关闭；宿主没有这个 seam 时这一条不生效（"没有步骤评审参数就没有门禁"同一条规矩）。 **approve 也可以由人给**：评审面板的「完成本轮」按当前工作树指纹写同一条步骤台账（只对本会话进行中的步骤），并另写一行结论表记录「用户批准」；门禁不区分来源，区别只在结论表里。

### 评审入口（`spawn_agent` 的 Reviewer）

- **后台派生，与其它子 Agent 同一条路**（`kind: "Reviewer"` 是唯一的评审入口：带 `review.stepId` 评步骤、不带 `review` 评分支，两种目标共用一个 `ReviewRunner`，见 `forge-core-sessions` R8）：调用立即返回“评审已启动”+ Reviewer 的 `agentId`/子会话；Reviewer 继续跑，结论与发现稍后以回执消息回到父会话（回执的报告段就是下面那串结论行、`reviewed:` 行、下一步与原文）。启动它的那次工具调用不再等到结论。
- **带 `review.stepId` 时在启动前记一条“评审中”**：报告到达前步骤门禁拒绝标 done，说的是“它的评审还在跑，等回执”，而不是“还没有评审结论”（后者会让模型对同一份内容再发起一次评审）。启动失败或被停都会清掉这条标记；步骤在评审期间被 Forget（离开 done / 重开 / 删除）时它也随之失效，那次报告即使写完了也不再记账——旧评审不能冒充重开后的评审。
- 两种目标：带 `review.stepId` 评该步骤自己的提交（`commit^..commit`，根提交对空树），`task` 是该次评审的意图（步骤标题/摘要/验证作为步骤记录另行进包）；不带 `review.stepId` 评 `review.base`（默认仓库默认分支的 merge-base）+ 未提交与未跟踪的树，`task` 作意图。`review.stepId` 与 `review.base` 同时给是错误；已知参数的 JSON 类型不对也是错误。`review.paths` 收窄变更集（带 `stepId` 时不绑指纹，门禁不接受），`review.focus` 指定关注点。
- 评审包一次渲染：意图、步骤记录、分支/HEAD/基准/计数/提交清单/文件清单、diff、焦点、最后一句指针。上限默认 diff 48000 字符、提交清单 50 行、文件清单 200 行、每个文本字段 2000 字符，可在 `git` 分区调（1000–500000 / 5–500 / 20–2000 / 200–20000）；截断时提示按 `git_diff {"base": …}` 读其余，收窄过的变更集自述“只看这些路径”。
- 结论与发现只认 Reviewer 最终文本里最后一个 ```json 报告块：必填 `verdict`（`approve` / `request_changes`）与 `findings` 数组，可选 `summary` 与 `readingOrder`（至多 12 步）。整块严格校验：坏块、缺/错 verdict、`request_changes` 却零 finding、任一 finding 或 readingOrder 不合规都让整次评审没有结论（`Unstructured`，不记台账、不落发现）；`approve` 可以零 findings，绝不从缺失推断通过。findings 无路径/无行号/位置无效落评审级意见，有效位置落行级意见并带文本锚点。
- 变更集为空时不启动 Reviewer，返回“没有可评审的内容”；评审被停止或启动失败时回执写明没有结论，且**不解析**报告块。
- 结论到达时写入台账；App 经 `StepReviewLedgerStore` 持久化到 `reviews.db.step_review_verdicts`（见 2.7）。**approve 但该步骤仍有未解决的 blocking/major 意见时不算定论**：不记台账，结论表记 `ApproveBlocked`，回执写明「已批准但未定论」并让 agent 解决已处理发现后重评同一步骤。
- 结论落 `reviews.db` 的 `review_conclusions`：session、工作目录、`stepId` 或 `base`、HEAD、结论态、Reviewer 原文（截 8000 字符）。结论态六值固定：`0 Unstructured / 1 Approve / 2 RequestChanges / 3 Stopped / 4 Failed / 5 ApproveBlocked`，后三者与 `Unstructured` 都不是定论通过。
- 评审没有“方式”开关：Agent 发起的评审走独立的 Reviewer 会话，人也可以在评审面板里评审并批准；自动重评由一个开关（`reviewAutoRereview`）决定。
- 模型与推理强度：Reviewer 用 `agents.reviewer` 的当前值，每次评审启动现读（设置页保存后下一次评审生效；评审已经跑起来就保持启动时的模型）；`spawn_agent` 的 `model`/`provider`/`thinking` 对 Reviewer 与其它种类同规则——覆盖这一次、与 `resumeId` 互斥、带覆盖不参与复用。
- 评审者与其他子 Agent 同规则复用：同一会话里上一次评审已结束（1 小时内）、类型相同且任务文本与它读过的变更集足够相似时，步骤评审续跑同一个 Reviewer 而不是新开一个。它自己的提示词要求按本次 package 判断，所以上一次的报告块不是这一次的结论；不变量只剩“结论只认它本次最后一个 ```json 报告块”。

## 2.8 提问卡（`ask_user`）

- 模型给问题与可选项，回合挂起等待；选项或自由文本作答、取消即返回取消结果。
- **只有根会话与用户驱动的 Agent 会话拿得到它**；模型派生的子 Agent 即使种类声明了也拿不到——没有人在场回答，它的阻塞以报告回给调用方（系统提示词的提问条这么说）。
- 每题 = 短标题（≤24 字符）+ 问题正文 + 必填的「关于」一句（这题在问什么、为什么问）；关于与选项描述不设长度上限，界面整段换行、不截断，只由工具说明要求 Agent 写得简洁准确。
- 用户可给选中的任一选项加一条补充；结果里该题答案行之后，每个带补充的选项各占一行 `  note <选项标签>: <文本>`，转录卡按同一前缀把补充放回对应选项。
- 多选题可带 `minSelect`/`maxSelect`（整数，1 ≤ min ≤ max ≤ 选项数；允许自由输入时再加 1，因自由文本算一次选择）；单选题带这两个参数会报错。
- 每题有“跳过本题”开关；全部跳过时提交禁用，改用“忽略”（Declined）。当前 UI 已删除逐题“跳过本题”，只保留底部“忽略”；`UserQuestionAnswer.Skipped` 仍作为公共契约保留。
- 同一会话（含子 Agent，共用会话 id）同时多个提问时，审批队列每会话只把一张卡放进列表，其余 FIFO 暂存；当前卡解决后下一张出现，可见卡显示“还有 N 个问题等待”。不同会话互不阻塞，问题不阻塞审批卡。

## 2.9 附件输入

- 三条入口（粘贴、拖放、选取）走同一个分类器：扩展名决定“声称是什么”（超限文件读之前就拒），前导字节嗅探决定“实际是什么”，其余严格 UTF-8 解码（含 NUL 或非法 UTF-8 即拒并弹 Warning）。
- 每类上限：PDF 32 MB、音频/视频 20 MB、文本 256 KB、非图片附件每条最多 10 个（图片另有数量限制）。
- 图片成为 `ImageBlock`（走缩放路径）；PDF/音频/视频成为 `FileBlock`（带文件名）；文本文件内联成带 `File: <名称>` 头与自适应反引号围栏的 `TextBlock`。
- 门控：模型声明的 `ModelInputs` 缺该类即拒绝；协议没有该类的线路形状（如 Anthropic 无音视频、Chat Completions 只认 wav/mp3）同样拒绝并通知；文本文件不受模型门控。
- 换模型后已有附件不再被接受时：弹一次 Warning、输入框下方常驻原因、发送/排队/插话/转弯全部禁用，附件**绝不静默丢弃**；移除或换回模型即解除。
- 工具结果里的图片条数/大小按协议发送；界面显示不受“发给模型”开关影响——开关只决定模型收不收。
- 点击已发送消息里的附件：图片与文本/源码进 FORGE 自己的预览（图片预览标签页 / 编辑器），PDF、音频、视频交本机默认应用打开；内联字节先写成 `<工作区>/.forge/context/attachments/` 下的文件（名称 = 内容哈希 + 原名，同一附件只写一次；发送时就已经写入，点击只是复用那一份）。没有工作区的宿主（单独重放的转录）退回 `%TEMP%/forge-attachments/`，那份会按周清扫；工作区里的副本属于用户，永不清理或移动。

## 2.10 用量、成本、缓存与上下文读数

- 用量读数是根 Agent 的：输入、输出、缓存读、缓存写、成本、缓存命中率。
- 计费输入 = `InputTokens − CacheRead − CacheWrite`（`InputTokens` 已含缓存），逐项 `max(0, tokens) × 单价 / 1e6`；缓存命中率 = `CacheRead / InputTokens`；窗口占比夹到 0..1。
- 元数据链：目录快照 → 提供商 `/models` 上报 → `settings.json` 的 `providers[].modelMeta`，逐字段合并，未知保持未知，绝不补 0。
- composer 条带：`RC 98.5%` + 五段量规 + `62k/170k · 36%`（C / U · 百分比）；窗口未知时只写 C 的 token 数。量规三态：常态、C ≥ 触发线 − 10 个百分点为警告色、C ≥ 触发线为超限色。
- 账号额度读数（`strip-quota`）：只在提供商确实报告了限流读数时出现（通用 `x-ratelimit-*` 解析成分钟级限流）；倒计时 ≤90 秒用秒、≤5 秒写“即将”；颜色只跟服务端状态（`allowed_warning` 警告色、`rejected` 超限色）。
- **Agent 会话的用量取每轮事件**：轮次指标直接取该轮 `AgentSubAgentFinished` 上的 `Usage`/`Elapsed`（事件本就带每 run 增量，底部子 Agent 区已在用），不要复用只读根实例的 `ReadRootCounters`（那会让子会话那一轮把根的 token 再记一遍）。需要在一轮之外显示实时读数时再按实例取数。

## 2.11 按提供商限速与额度恢复

- 每个请求离开前先从**按提供商**的本地预算取额度，取不到就等（不靠服务端 429）。**预算没有设置项**：它就是提供商在响应里报的分钟级限流（`x-ratelimit-*` 的上限、剩余与重置），没报过的提供商本地不过闸；口径唯一权威在 `forge-core-providers`「按提供商限速」。
- 自动化恢复的间隔同样派生（有分钟请求上限就按“一个请求的量”，没报过才走递减阶梯），口径见 `forge-core-providers`「按提供商限速」。
- 获取点在重试中间件最外层，所以重试也计费；估算按字符类别加权（拉丁 4 字符/token，CJK 约 1.6 字符/token），应答后按 `InputTokens + OutputTokens` 校正。
- 响应头校准同时推进补充时间戳；剩余为 0 且有重置时间就 hold 到那一刻，单次 hold 上限 1 小时；被拒的 5h/周窗口也 hold 到它的重置，一次新的“还有剩余”读数会释放它。
- 预算等待 ≥3 秒且每个 attempt 至多一次，先发 `AgentBudgetWait`，界面画成运行中轮次的一行非错误提示（含 provider 与秒数），不 toast、不落库；短于 3 秒的簿记性等待不报。
- 重试：传输层失败与 5xx 保留三次（0.5s 起倍增、封顶 30s）；429 走过载阶梯五次（1s/3s/8s/20s，full jitter），单请求累计等待 ≤60 秒，`Retry-After` 有值时以它为准；判额度仍在重试之前，额度类 429 一次尝试就抛。每次重试在运行中轮次画一行「重试中：provider · 第 n/N 次 · 约 X 秒后重发（原因）」，不 toast、不落库。
- 一轮没有请求数上限（forge-core「一轮没有请求数上限」）：一轮跑到模型自己回答、用户停止、出错或原地打转为止。原地打转（搜索连续落空，或连同结果重复最近几步的调用）先在工具结果里提示一次，再犯就带着已有结果收尾（forge-core「无进展收尾」）。
- 过载自动续跑：一轮因 `Overloaded`/`RateLimited` 的 429 耗尽阶梯后，等 60 秒经普通回合入口自动发一条「继续」，一条失败链最多 3 次（跨度约 3 分钟）；横幅显示倒计时并可取消，用户发消息即取消，额度类与未被重试过的 429 不走这条路。
- 失败轮的脚注是服务端原句，重试过则加「（已重试 N 次，共等待 X 秒）」；跑过工具的轮给「继续」（发一条继续指令，不重放工具），没跑过工具的轮给「重试」（整轮重放），额度在等的轮两颗都不给。
- 额度耗尽（402、带额度标记或长 Retry-After 的 429、带额度标记的 400/403）：重试层不重试，`AgentHost` 以 `AgentQuotaExhausted` 上报；没有重置时间时按退避用最小请求探测恢复。

## 2.12 自动化引擎

- 定义在 `settings.json` 旁的 `automations.json`，运行与状态在 `forge.db`（`automation_runs`、`automation_state`、`sessions.automation_id`）。
- 调度：间隔（每 N 小时的第 M 分）、每日若干时刻、每周若干天的若干时刻、5 段 cron；按本地时区算下一次，DST 跳过/重复的时刻各只触发一次；设置页给“接下来 5 次”预览。
- 引擎单个后台循环（最长睡 30 秒）；忙键 =（定义 id, 目标会话 id）；同一 occurrence 只跑一次；链条深度上限 5、运行不能触发自己；带目标键的请求计入尝试预算；每分钟写心跳；启动时把上次未结束的运行标为中断，`CatchUp` 定义补跑一次。
- **投递只走邮箱**：会话忙（回合、子 Agent、排队消息、交接）就等它空闲（`WaitingIdle`），从不打断；会话被接手/归档/移除/关闭即撤回；被回合闸拒绝时报告“撤回”，不落进输入框。
- 三种放置：`Scratch`（每次在 General 建暂存会话）、`FixedFork`（复用该自动化自己的 `forge/` 分支 worktree 会话）、`Scout`（在指定活动根会话下起只读 Scout 子 Agent）；`ReadOnlyTools` 限为 read/grep/find/ls；可单独指定模型。
- `Remind` 动作只发通知。
- **五个内置项**（可在设置页逐项停用，全局可暂停）：
  - `builtin.quota-resume`：额度用尽后按重置时间 + 0–60 秒抖动等待，经邮箱发“继续”，最多 5 轮；用户自己发消息即取消等待；关闭应用造成的取消保留状态供重启续跑。
  - `builtin.ci-chain`：每 5 分钟查有打开 PR 的分支会话检查结果，新失败先起 Scout 只读分析日志（每 job 200 行/12k 字符，总 40k），再把结论交给主 Agent 修复；修复后只推 PR head 分支、永不推 base，推送前逐项核对 head/游离/分支名/上游/后代关系，固定 `HEAD:refs/heads/<head>`、从不强推；跨仓库 PR 只提交不推送；每 PR 尝试预算 3 次。
  - `builtin.session-watch`：每分钟看已打开会话：回合 15 分钟无事件记“停滞”（有外部命令在跑时改按 60 分钟记“命令运行时间很长”）、审批卡等待 10 分钟记“待审批”、窗口在后台时用户回合结束记“已完成”；只通知。
  - `builtin.housekeeping`：每日 04:00 prune worktree 记录、删空的未使用暂存目录（不足 1 小时不动）、删除已结束会话的临时目录、修剪运行历史（每定义 200 / 总 2000）、归档闲置超过窗口且未打开的根会话（默认 7 天、默认只归档自动化创建的会话，可改为全部根会话或整体关掉）。
  - `builtin.model-catalog-refresh`：每日 05:00 抓模型目录快照并刷新每个已连接、凭据就绪且支持 `/models` 的提供商列表（单飞服务；304 只记“已是最新”）。
- 界面：会话视图输入框上方显示附着运行横幅（等待额度并倒计时 / 等待空闲 / 执行中）与“取消”；自动化创建的会话行带闪电标记；设置页列出定义（启停、立即运行、编辑、删除需确认）与运行历史（点运行可打开其会话）。

相关文档：[07-workbench-ui.md](07-workbench-ui.md)（composer、转录、面板）、[03-providers-and-network.md](03-providers-and-network.md)（提供商与限速设置）、[04-git-diff-pr.md](04-git-diff-pr.md)（步骤提交与 PR）、[15-appendix.md](15-appendix.md)（工具与常量速查）。

## 2.13 Turn Ledger

**回复是自由格式**：没有任何模板要模型遵守，答案就是它写的那段话；账本只记录这一轮的任务、回复、证据与 seq，从不评判回复的形状。不声明终结工具——工具面字节不变、无 JSON 参数开销，轮末判定用的就是既有的“assistant 消息无工具调用”。

- **没有契约节**：模型回复是自由格式，稳定前缀里只有 `# System` → 全局/项目 Agent → `# Role`，账本不再往前缀里追加任何模板。
- **答案不被改写**：回复原样交付（只 `Trim()`），不回退重生成；`TurnLedgerStatus` 只说明这一轮怎么结束（`settled`/`awaiting_input`/`cancelled`/`failed`/`limit`/`stalled`），没有“模板校验状态”这一层。
- **证据由 harness 生成**：每轮结束的收据是 `tool` 角色里的一条 JSON——`{"turn":3,"seq":"9-14","reads":[…],"writes":[…],"specs":[…],"messages":[…],"end":…}`。`turn` 是 `read_session`（`turns` scope）的 `fromTurn`，`seq` 是它（`messages` scope）的 `fromSeq`/`toSeq`（模型看不到也写不了 seq，整条由代码生成）；`reads`/`writes` 是读过与改过的文件（`writes` 含命令的工作树差异，口径见 [16](16-context-compaction.md) 与 forge-core-loop「收据的键」）；`messages` 是轮内其它 user 消息及非跳过/非忽略 `ask_user` 问答摘要的预览，`end` 只在这轮被中断/异常结束时出现（细节见 `forge-core-loop` 与 [16](16-context-compaction.md)）。
- **账本不存判定**：进度状态的权威源是 TODO 面板的 `todos` 表；账本的状态只有"轮在跑/轮已结束"，再存一份进度或一个自评词只会与面板分叉。
- **一轮一行**：轮开始写 `pending`，轮末原地 settle；`(session_id, turn_sequence)` 是主键。异常轮（取消、失败、无进展收尾）由 harness 按轮结局写终态，不要求模型配合。
- **台账即上下文**：ledger 不再是旁路记录——模型的历史区就是它的渲染结果（见 2.5）。异常轮（取消/失败/limit/stalled）照旧交付答案，但它们的 entry 仍进上下文，那是模型那一轮实际说过的话。
- **动态尾**：`<forge-context>` 每请求临时（不落库、不入历史），今天只载会话命名提示；它前面永远压一条固定的 assistant 承载消息让它独占一块——否则它会和开场提问并成同一块，下一次请求就在第一块断开、整段提示词重读。
- **一个观察窗**：输入区上条“资源”菜单里的“托管会话记录”弹出整个会话的 ledger 时间线——每轮一个节点「第 N 轮 — 用户输入」+ 一张与回复卡同款的卡片（结论、证据），分页异步读（见 [07-workbench-ui.md](07-workbench-ui.md)）；转录区的回复卡不再挂轮级 entry。
- **子 Agent 回执**：回执的“报告”行取该子 Agent 的「结论」节，头行、状态行形状不变。

相关文档：[07-workbench-ui.md](07-workbench-ui.md)（观察窗）、[12-storage-and-data.md](12-storage-and-data.md)（`turn_ledger` 表与索引）、[16-context-compaction.md](16-context-compaction.md)（压缩，本期未改）。
