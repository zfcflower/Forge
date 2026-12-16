---
id: forge-core-storage
type: submodule-design
title: Forge.Core 存储
parent: forge-core
---

# Forge.Core 存储

SQLite 存储与迁移:会话消息、摘要、Artifact 索引与轮次台账。

## Rules

- **R1** 迁移按 schema 阶梯逐级升;新库一次建到当前版本,旧库只补缺的列与表。(manual)
- **R2** 摘要行只追加不改写;折叠标记与摘要分开存。(manual)
- **R3** `turn_metrics` 缺表时读取按空处理、写入直接跳过,不阻塞会话。(manual)
- **R4** 全文检索只走 FTS5(`messages_fts`/`turn_ledger_fts`):随包 SQLite 自带该模块,建不出索引就让打开失败,不降级成 LIKE 或回退表。(manual)
- **R5** `provider_sessions` 存根会话的 ACP agent 会话状态(会话、供应商、agent 会话 id、cwd、branch、agent id 与版本),随会话删除清理;归档/恢复、换分支或目录即作废。(manual)

## 关键决策

### 存储与迁移

**存储。** SQLite 存会话、消息、摘要与全文索引(FTS5),Artifact 内容存文件。会话消息/摘要写入走单写线程批量提交;**取消只在每个操作执行前检查**,提交用 `CancellationToken.None`,所以写入落盘之后到达的取消不会让调用方误判为失败(已提交的写以成功返回);工作台各 store 另用每 store 连接 + 信号量串行(见「工作台存储」)。`summaries` 只读:视图 = 覆盖 `to_seq` 最宽的会话摘要 + 未被它覆盖的旧阶段摘要 + 原文尾部(`SummaryLayers.Build`,同 `to_seq` 取较新 `at`);旧阶段(layer 1)行照旧可读、无需迁移(新会话不再写摘要,见 forge-core-loop「旧会话」)。

**forge.db 版本阶梯。** v5 的归档与通知写入在同一个事务里(通知写入缺列就整步回滚,去掉障碍后同一步可重跑并爬到 v9);每步在一个 `BEGIN IMMEDIATE` 事务内执行并同事务写入版本号,事务内重读版本防止多进程重复迁移,读到更高版本立即 `InvalidDataException`。
  - `PRAGMA user_version` 是唯一权威(0 = 无标记旧库,1 = 工作台表,2 = `todos` 加 `commit_subject`/`summary`/`verification`/`commit_id`/`commit_error` 五列 + 新表 `plan_summaries(session_id PK, text, updated_at)`;3 = 规范化历史时间戳并为每个时间戳列装写守卫;4 = `todo_groups(id PK, session_id, title, order_index, updated_at)` 与 `todos.group_id`/`todos.origin` 两列,旧行 `group_id` 保持 NULL 即待排区、`origin` 默认 `agent`,无需回写;11 = `plan_summary_revisions(id 自增 PK, session_id, text, replaced_at)` + `ix_plan_summary_revisions_session(session_id, id DESC)`,无回填,写守卫覆盖 `replaced_at`;12 = `sessions.title_source TEXT`,无回填——NULL 就是“仍是创建默认标题”,见「会话标题来源」;13 = `turn_metrics.effort TEXT NULL`,每轮跑的推理档(小写 `off`…`max`,与 `settings.json`/`composer.json` 同一套名字),旧行 NULL 即未知;5–10、15 见「会话生命周期与工作区占用」与 forge-core-sessions「自动化」,14、16–19 见下条,20 = 无结构步骤即升到 21(`turn_metrics.steps_json` 直接进 V1 建表脚本,同 14 号),21 = `turn_ledger` 加 `failed_calls INTEGER NOT NULL DEFAULT 0` 与 `ctx_pct INTEGER NULL` 升到 22(同时也直接进 V16 建表脚本,v16–v21 旧库平滑补列,旧行保持 0 / NULL),22 = 给 `turn_metrics` 补 `steps_json TEXT NULL` 升到 23(只在表存在且缺列时 ALTER,已有该列的库不动)——早于 21 号的库不再需要重建,补上列之后记录器的形状探针重新通过,该库的轮指标从此开始落库)。
  - `turn_metrics` 的表由 V1 建表脚本直带、表本身不进阶梯;13 号新列只在表存在时 `ALTER`(表不存在就什么都不做,整条特性仍旁路,见「工作台存储」);14 号起不再积累升级步骤:版本号直跳、**无结构步骤**(14 号是 `last_seq INTEGER NULL` 直接改入 V1 建表脚本——转录重放的精确配对键,见 forge-app;fresh 库逐级爬梯必经此级,旧 13 号开发库缺列由记录器形状探针把特性旁路,重建库即恢复)。**16 号步骤建出 `turn_ledger` 与它的全文索引**(含 `folded` 列,见「Turn Ledger」「托管上下文与确定性折叠」):INSERT OR IGNORE 的 pending 行 + 原地 settle,`(session_id, turn_sequence)` 主键,新建表所以不需要回填;17–19 号无结构步骤。侧表 `sub_agent_state`(见 forge-core-loop「重启后仍可续跑」)与 `session_written_paths`(会话写入记录,见 forge-core-sessions「会话改动边界」)不进阶梯也不改版本号:它们的 `CREATE TABLE IF NOT EXISTS` 在每次打开库时幂等执行(`EnsureSubAgentStateAsync` 与 `EnsureSessionWrittenPathsAsync`);`session_written_paths` 无时间戳列,`(session_id, path)` 主键、按 `worktree_path` 建索引;`finished_at` 登记进 `TimestampColumns` 并由这个创建点自己装规范化与写守卫(`EnsureOwnedTimestampsAsync`,与 `artifacts` 同一做法——阶梯装守卫时它还不存在)。
  - 旧会话回填 Active 与最后活动 = 创建时间(解析失败整步回滚)。
  - 排序用 `last_active_ticks`(UTC ticks)而非 ISO 文本。
  - `messages_fts` 与阶梯解耦:首次建表与回填同事务,单条坏消息只跳过(派生数据)。FTS5 不是可选能力——随包的 `e_sqlite3` 编译带该模块,所以不探测、不降级:索引建不出来就让打开失败,不用 LIKE 顶替(R4)。
  - 消息与台账两条搜索都只走 FTS5(`bm25` 排序 + `snippet` 片段,`SqliteSessionStore.SearchAsync` / `SqliteTurnLedgerStore.SearchAsync`);搜索行与它镜像的那张表在同一事务里写与删,所以索引既不缺行也不留孤儿,打开时只建缺的表,不做回填与修剪。
  - 已删除的 `messages_text` / `turn_ledger_text` 回退表在每次打开时 `DROP TABLE IF EXISTS`(派生数据,没有任何构建再读它;留着会让已被 `PurgeAsync` 清除的会话文本继续留在盘上)。

**ACP 会话状态(`provider_sessions`)。** 每个根会话一行:会话、供应商、agent 会话 id、cwd、branch、agent id 与版本。新表按 schema 阶梯新增一档建出并直接进 V1 建表脚本;随会话删除的逐表清理同行(`SqliteSessionStore.Lifecycle.cs`);归档/恢复、换分支或换目录即作废(判定规则见 `forge-acp` 与 `forge-core-sessions`)。`cwd` 存归一后的路径(大小写与尾分隔符按 `OccupancyKey.Compute` 的规则)。

**会话标题来源。** `sessions.title_source`(`derived`/`agent`/`user`,NULL = 仍是创建默认标题)记录“谁起的这个名字”;`ISessionCatalog.TryTitleAsync(sessionId, title, source)` 是唯一的替换入口,优先级写在一条条件 UPDATE 里:`derived` 只覆盖 NULL,`agent` 覆盖 NULL 或 `derived`,对话框改名的 `RenameAsync` 恒写 `user`——用户改名永远赢,并发的“还以为没命名”盖不掉刚落下的名字;返回 false 表示一行没写(标题仍是别人定的)。`set_title` 工具(`Agents/SetTitleTool.cs`)只改这一列:名字由宿主经 `AgentHostOptions.RenameSession` 写(没有该委派时工具不出现,固定工具段因此逐字节稳定),写的是**调用者自己的会话**(接缝带 `ToolContext.SessionId`),工具本身不碰文件、不碰 git——worktree 分支与目录用的是创建时的标题,改名绝不让 checkout 挪位。App 只在一个会话的第一轮打开写入面,此后一律拒绝。空名或没有字母数字的名字返回错误结果;长度归宿主规整(`SessionTitles` 截成标签长度),工具用落库后的名字回话。工具声明是静态常量,留在固定工具段。它不写工作区,App 的会话策略放行(见 Forge.App「会话标题」)。

**计划摘要修订。** `SetPlanSummaryAsync` 在同一个事务里把被替换掉的旧文本记成一条修订(相同则不记),每会话只留最新 `PlanRevisionLimit`(50)条;`ListPlanRevisionsAsync(sessionId, limit)` 按 id 倒序返回(limit 夹到 1..50);复制会话一并复制,清理会话一并删除;面板只读历史。

**计划批准(`Forge.Abstractions` 的 `PlanApproval`,存储在 `SqliteTodoStore`)。** 批准是 `plan_summaries` 行上的三列 `approved_text_hash`/`approved_steps_fp`/`approved_at`(全空 = 未批准):批准时摘要文本的 SHA-256,与计划组内步骤集合的 SHA-256 指纹——指纹取每个计划组步骤的 (group_id, id, title) 按序号排序后哈希,**不含**状态、note、summary、verification、提交字段,**不含**顺序与散项(拖拽不会让批准失效,散项 promote 成组前不属于计划)。**有效性每次现算**:当前摘要哈希与当前步骤指纹都等于记录才算 `Approved`,没有摘要是 `NoSummary`,其余是 `Pending`,没有写路径需要记得去作废它。`ITodoStore.SetPlanApprovalAsync(session, expectedTextHash, expectedStepsFp)` 在同一个 `BEGIN IMMEDIATE` 事务里重算当前哈希与指纹,不等就返回 false 且不写,所以被批准的只能是用户看到的那一版;它与 `ClearPlanApprovalAsync` 都不碰 `updated_at`、不记修订、成功后触发 `Changed`。复制与交接会话不带批准(步骤 id 重生,指纹天然不符)。`approved_at` 登记进 `TimestampColumns`(可空)。三列直接进 `plan_summaries` 的建表脚本、不写 ALTER、版本号不动:没有这三列的旧开发库读摘要会报缺列,删 `forge.db` 重建。两个新方法在 `ITodoStore` 上的默认实现抛 `NotSupportedException`。

**批准闸门(`todo` 工具)。** 偏好 `planApprovalRequired`(默认关,经 `AgentHostOptions.PlanApprovalRequired` 的 `Func<bool>` 每次尝试时读)开启时:
- 闸门是**提醒,不是墙**。目标状态是 `in_progress` 或 `done`、原状态不是 `in_progress` 的更新(含 `pending`/`paused` 起步和重开 `done`),计划未获批准时**第一次**返回拒绝文案、写入不发生;**同一步骤再调一次就放行**,写入照常发生。豁免 `done`→`done` 的提交重试与**已在进行中**的步骤做完(它是在批准下起步的)。闸门按更新**之后**的计划求值:同一次调用里改标题再起步,拿到的是新标题下的指纹,旧批准不作数。
- "已提醒过"是**内存状态**,按 (会话 id, 步骤 id) 记在 `TodoTool` 里,不落库、不加列、不改 schema;宿主重建(重启、热重载)后清空,该步骤的第一次尝试会再被提醒一次。计划修订(摘要或步骤集合变化、批准再次失效)**不重置**它:已提醒过的步骤不再被打断,没提醒过的步骤各自仍拿到它的一次提醒。
- **散项不受闸门管辖**:不属于任何组的条目可以直接起步与完成,不提醒、不拒绝。批准约束的只是计划里的步骤。
- `ToolContext.AgentDepth > 0`(用户驱动的子会话)不受闸门;模型派生的子 Agent 本就没有 `todo`。已知限制:该会话改的是同一工作树,这些改动会被根会话下一次步骤提交带走,不经批准。
- 批准闸门保持**硬拒**:批准无效时一律拒绝,**即使会话从没写过步骤**,也不因重复调用放行——对外交付前的人工确认不软化。
- 状态文案(`PlanApproval.Status`)与拒绝文案同一处给出,`todo` 的 `list` 表头在闸门开着时先写一行——闸门在步骤起步时才表态,而 agent 是在 `list` 时选计划的,先看到这一行才写得成摘要。偏好开着就写(三态都写,清单为空也写),偏好关着或会话是用户驱动的子会话(`AgentDepth > 0`,闸门本就不判它)则不写;判的是与正文同一份条目,表头与正文不会各说一套。表头说的是计划的**当前状态**,与软闸门"这一步已经提醒过、再试会放行"不矛盾:它写给还没起步的步骤看。
- 拒绝文案(`PlanApproval.Refusal`,两处共用)分两种:无摘要 → 先用 `add` 的 `planSummary` 写摘要、把每个步骤加进它的组、再告诉用户计划在等批准并结束本回合;有摘要但批准无效 → 同样告诉用户并结束本回合。两支都**不得用 `ask_user` 求批准**(用户的批准消息会排在一个没回答的提问后面),表头里同一状态的文案也带这条禁令。
- 关闭时与批准功能出现前行为一致(工具描述文字除外:它是静态常量)。
- 已知限制:不经 `todo`、直接改代码的 Agent 不会被门禁挡住,过程中不受控。独立性只在**记录层面**成立——评审结论、轮次、提交按步分键,一步被拒不污染他步;推进层面同一时刻仍只有一个 `in_progress`,`ask_user` 仍会占住整个回合。评审达到轮次上限的现状不变(提示 Agent 用 `ask_user` 问用户,问答即记录),不新增人工放行。

**forge.db 时间戳由库自己把关。** 时间戳列只存 `ToString("O")` 形状的文本(带 offset、固定 7 位小数),读取严格——一行坏值就让整个 `forge.db` 读不出来。3 号步骤先就地规范化:凡文本自带 `Z` 或 `±hh:mm`、能解析出唯一时刻的,改写为规范形状(时刻与 offset 不变);无 offset 或无法解析的值原样保留,由严格读取指名报错——迁移不猜时间。之后给 8 张表 10 个时间戳列各建 `BEFORE INSERT`/`BEFORE UPDATE` 触发器(`NEW.col IS NOT NULL AND NOT (NEW.col GLOB <规范形状>)` 时 `RAISE(ABORT)`),任何写者都写不进非规范文本,可空列(`turn_checkpoints.ended_at`)仍允许 NULL。守卫只建在**步骤执行时已存在**的表上(3 号步骤在 `todo_groups` 之前跑),4 号步骤建出新表后按同一份清单把全量守卫重装一遍(`DROP TRIGGER IF EXISTS` + `CREATE`,幂等);现在是 15 张表 24 个列(`turn_metrics.started_at`/`ended_at` 随 V1 建表,新库在 3 号步骤装上守卫)。新增时间戳列必须登记进 `StorageSchema.TimestampColumns`,否则既不会被规范化也没有守卫。`artifacts` 由 `FileArtifactStore` 在阶梯外自建,其 `at` 列的守卫与规范化由 owner 在初始化时经 `StorageSchema.EnsureOwnedTimestampsAsync` 装(同一份登记、同一套规范化,不新增版本步)。审批库 `approvals.db` 仍按其 SPEC 只接受规范文本。

**工作台存储。** `projects` / `todo_groups` / `todos` / `ui_state` / `turn_checkpoints` / `turn_metrics` 与会话同库:每个 store 一条长连接 + `SemaphoreSlim` 串行 + 每写一个 `BEGIN IMMEDIATE`,读用池化短连接。
  - **关闭必须先让在飞的写收尾**:关闭只置位并不阻塞地试取写闸,拿到才关那条长连接,拿不到就交给最后一次写在自己的 `finally` 里关(闸本身故意不 `Dispose`)——否则关闭线程会把写线程正持有的 `BEGIN IMMEDIATE` 事务在它脚下回滚,抛 `SqliteTransaction.Complete` 的 `NullReferenceException`。
  - `turn_metrics`(每轮指标,PK `(session_id, turn)`,停止/失败轮也写已测到的 token(与完成轮同一快照差),只有未上报才 NULL、绝不补 0;`stream_ms INTEGER NOT NULL` 记模型流式生成时长——首个输出增量→流结束、回合内多次调用累加,零输出为 0,**绝不回退墙钟**,写入前四舍五入到毫秒、负值钳 0,失败轮也必带;`effort TEXT NULL` 记该轮实际跑的推理档,根轮取回合开始时的快照、Agent 会话轮取该轮 definition,子 Agent 轮与旧行留 NULL 即未知;`last_seq INTEGER NULL` 记该轮末一条消息的 seq——重放配对的唯一精确键,三路都在轮末源处取实例读数且只有同实例且有新写入才名位置,绝不用事后 `MAX(seq)`;零写入轮 NULL 即无位置;`steps_json TEXT NULL` 记这一轮自己的步骤表(紧凑 JSON 数组:`k` 类型 `t`|`x`、`n` 名称、`c` 调用 id、`g` 所属分段序号(1 起,只在知道时写,缺省 0 即老行)、`s`/`e` 相对回合开始的毫秒、`r` `ok`|`err`|`deny`,见 `TurnStepsJson`)——每步耗时是消息流里重建不出的事实(并发只读批共享一个区间),回放靠它画时长条、按 `c` 认领重放出的工具行、按 `g` 把每步放回它当时所在的分段(思考正文不在这里,它随消息落库);老行 NULL 即没有步骤,该轮不出时长条而不是造假数据)表由 V1 建表脚本直带,新列 13 号走步骤补、21 号直接改入建表脚本。App 侧记录器一次性表存在性探测**以 `stream_ms`、`effort`、`last_seq`、`steps_json` 四列齐全为形状标记**,探测不到就整条特性旁路为 no-op(读作 false/空/0,不是错误)——23 号步骤之后不该再有这样的库,探测留着是因为它保护的是「读到一张不认识的表」而不是某个已知的旧版本;`PurgeAsync` 对它先做表存在性检查再删,缺表跳过。
  - 指标行由 App 级后台记录器 best-effort 写入(有界通道 + 单消费者 + 短 busy timeout,永不抛、可丢行),不进会话历史批队列;换手/分叉不复制。
  - `ITodoStore.Changed` 在提交后、写锁外触发,订阅者异常被吞,一次写入只抬一次。
  - 路径唯一性靠 `root_key`(Windows 大写)唯一索引,General 项目由部分唯一索引保证单例。
  - TODO 序号**层内**致密:`(session_id, group_id)` 是一层(`group_id` 为 NULL 就是待排区),插入、删除、`MoveAsync` 只重排本层;分组顺序在会话内致密且只增不减(没有分组删除入口)。
  - 同会话只能有一步行进中:写事务里把某条目写成 `InProgress` 时,同事务把该会话其余 `InProgress` 改回 `Pending`。
  - 检查点以 (session, turn) 为主键,已完成轮次不被再次 Begin 改写。
  - `synchronous=NORMAL`:这些是体验数据,丢失不影响安全(审批库用 FULL)。

**会话生命周期与工作区占用(v5–v9、v15)。** 状态 `Active`/`Archived`/`Deleted`。占用键 `occupancy_key` = `OccupancyKey.Compute(worktree_path, workspace_path)`(`Path.GetFullPath` + 去尾分隔符,Windows 再大写;与 `WorkspacePath.Normalize` 同语义),由存储层在每次写路径时计算;部分唯一索引 `ux_sessions_occupancy`(`status='Active' AND parent_session_id IS NULL`)保证一个工作区同一时刻一个活动根会话,冲突映射为 `WorktreeOccupiedException(HolderSessionId)`。App 内把会话置 `Active` 只走条件插入、`ActivateAsync`、`HandoverAsync`;`SetStatusAsync` 是原始写入。v5 迁移逐行回填键并按去重(保留 `last_active_ticks` 最大者),被归档者写进 `storage_notices`(`dedupe-archived`);v6 `deleted_at`,v7 `projects.closed_at`(软关闭,`AddAsync` 同路径复活原 id),v8 `fork_of_branch`/`fork_base_sha`,v9 `lineage_root_id`(回填为自身)/`origin_kind`(回填 `cold`)/`prefix_fingerprint`;v15 删 `inherits_from_session_id`/`inherits_up_to_seq` 与 `ix_sessions_inherits`,并把 `origin_kind='full'` 折回 `cold`——完整继承整个能力取消。当前版本 22。

**写入不连坐。** 会话写队列一个批次一个 `BEGIN IMMEDIATE` 事务,**可能业务冲突的操作**(`UsesSavepoint`,如占用冲突)包在 `SAVEPOINT forge_op` 里:单个操作冲突只回滚到自己的保存点并以异常交还调用方,同批其它操作照常提交;其余操作(Append/PutSummary 等)失败仍连坐整批。
  - `HandoverAsync` 单事务:先条件归档旧会话(受影响行 ≠ 1 抛 `SessionNotActiveException`),再条件插入新会话(继承 `fork_*`/`lineage_root_id`,同事务写 `InitialMessages`,按开关复制 todos / todo_groups / plan_summaries)或恢复目标会话(只改状态),任一步失败整体回滚;接手者成为 root、旧 root 与其 Agent 家族的改挂按 forge-core-sessions「归档即换手」「恢复即归位」。
  - `SoftDeleteAsync` 级联子会话;`PurgeAsync` 删 `Archived` / `Deleted` 会话(拒绝 `Active`,先归档)及其子会话在 forge.db 内所有以 `session_id` 为键的行(`messages_fts` 与 `turn_ledger_fts` 同批清理,各自按表存在性),没有任何继承守卫(完整继承取消后不存在继承者)。常规查询排除 `Deleted`,`ListHistoryAsync` 包含之。
  - `HealMissingDirectoriesAsync` 把目录缺失而项目根仍在的 `Active`/`Archived` 根会话(级联)置 `Deleted`,写 `heal-deleted` 通知(只列根 id);`ReadNoticesAsync`/`AcknowledgeNoticesAsync` 供 App 启动时读一次。

**会话上下文与提供商缓存。** `SessionHistory.LoadAsync` 读的是**托管上下文**(与 `ResumeRootAsync` 同一个渲染器,所以重开标签与同一进程看到同一份历史),没有 ledger 行的会话退回「摘要视图 + 尾部」——两处渲染规则见 forge-core-loop「托管上下文与确定性折叠」「旧会话」;重建时丢掉孤立的首个工具结果与末尾未应答的工具调用(`SessionHistory.AppendLevelAsync`)。上下文没有跨会话引用——接手/分叉只有摘要或空白两种起步,摘要经 `HandoverSummary.GenerateAsync`(交接专用提示词)生成一条用户消息。每次合成后计算 system + tools 的 `PromptFingerprint`,仅变化时写回 `prefix_fingerprint`。`ChatRequest.CacheRoutingKey` = `lineage_root_id`(缓存头的收发与降级见 forge-core-providers);DeepSeek 的用量用 `prompt_cache_hit_tokens` 计缓存读取(与 `cached_tokens` 同时出现时以后者为准);每会话首个请求的缓存用量连同 `origin_kind`、提供商、模型写一条诊断日志。
