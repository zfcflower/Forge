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

## 关键决策

### 存储与迁移

**存储。** SQLite 存会话、消息、摘要、全文索引(FTS5);Artifact 内容存文件。SQLite 是消息的唯一事实来源,不同时维护第二份消息日志。会话消息/摘要写入走单写线程批量提交,返回 seq 时已落盘;提交后的取消不会让调用方误判为失败(工作台各 store 另用每 store 连接 + 信号量串行,见「工作台存储」)。摘要行只追加不改写,被压缩的原文仍可检索和取回。每次压缩追加**一条**会话级(layer 2)摘要,范围从上一份会话摘要(或旧阶段摘要、或首条原文)的起点到最后一条被摘要的消息;视图 = 覆盖 `to_seq` 最宽的会话摘要 + 未被它覆盖的旧阶段摘要 + 原文尾部(`SummaryLayers.Build`,同 `to_seq` 时取较新 `at`)。旧版本写下的阶段(layer 1)行仍可读:恢复时照旧展示,下次压缩把它们的正文并入“上一份摘要”,新会话摘要覆盖后即不再出现,所以旧行无需迁移。切点由 `SummaryLayers.PlanCut` 定:只落在下标 ≥ 1 的 user 或 assistant 消息上(不落在工具结果上),所以压缩不会拆开工具调用与其结果。

**forge.db 版本阶梯。** v5 的归档与通知写入在同一个事务里:一次注入的失败(通知写入缺列)回滚到 v4、两条会话都还是 Active、`occupancy_key` 也随 DDL 一起消失,去掉障碍后同一步可重跑并爬到 v9。
  - `PRAGMA user_version` 是唯一权威(0 = 无标记旧库,1 = 工作台表,2 = `todos` 加 `commit_subject`/`summary`/`verification`/`commit_id`/`commit_error` 五列 + 新表 `plan_summaries(session_id PK, text, updated_at)`;3 = 一次性规范化历史时间戳,并为每个时间戳列装写守卫;4 = `todo_groups(id PK, session_id, title, order_index, updated_at)` 与 `todos.group_id`/`todos.origin` 两列,旧行的 `group_id` 保持 NULL 即待排区、`origin` 默认 `agent`,无需回写;5–10 见下两段;11 = `plan_summary_revisions(id 自增 PK, session_id, text, replaced_at)` + `ix_plan_summary_revisions_session(session_id, id DESC)` 索引,无回填,写守卫覆盖新表的 `replaced_at`;12 = `sessions.title_source TEXT`,无回填——NULL 就是“仍是创建默认标题”,见「会话标题来源」;13 = `turn_metrics.effort TEXT NULL`,每轮跑的推理档(小写 `off`…`max`,与 `settings.json`/`composer.json` 同一套名字),旧行 NULL 即未知、不回填;14 = 版本号直跳、**无结构步骤**:`last_seq INTEGER NULL` 直接改入 V1 建表脚本(转录重放的精确配对键,见 forge-app),case 13 只是把版本号爬到 14(fresh 库逐级爬梯必经此级;未投产不设 ALTER——旧 13 号开发库无声跳到 14 后缺列,由记录器形状探针把特性旁路,重建库即恢复全部功能)。
  - `turn_metrics` 的表由 V1 建表脚本直带、表本身不进阶梯;新列 13 号走步骤只在表存在时 `ALTER`(表不存在就什么都不做,整条特性仍旁路,见「工作台存储」),14 号起未投产即不再积累升级步骤——新列直接改建表脚本、版本号照跳。**16 号步骤建出 `turn_ledger` 与它的全文索引**（17 号步骤补 `folded` 列，见「托管上下文与确定性折叠」；18、19 号步骤先后去掉 `outcome` 与 `unresolved`/`next_action`/`validation_detail` 三列，都是空级跳——列原本可空、无读写者）(见「Turn Ledger」):INSERT OR IGNORE 的 pending 行 + 原地 settle,`(session_id, turn_sequence)` 主键,新建表所以不需要回填。侧表 `sub_agent_state`(子 Agent 重启续跑用)不进阶梯也不改版本号:它的 `CREATE TABLE IF NOT EXISTS` 在每次打开库时幂等执行(`StorageSchema.EnsureSubAgentStateAsync`),旧开发库无声得到该表;`finished_at` 登记进 `TimestampColumns` 并由这个创建点自己装规范化与写守卫(`EnsureOwnedTimestampsAsync`,与 `artifacts` 同一做法——阶梯装守卫时它还不存在)。
  - 每步在一个 `BEGIN IMMEDIATE` 事务内执行并同事务写入版本号,事务内重读版本防止多进程重复迁移;读到更高版本立即 `InvalidDataException`,不降级不写库。
  - 旧会话回填 Active 与最后活动 = 创建时间(严格解析,失败整步回滚)。
  - 排序用 `last_active_ticks`(UTC ticks)而非 ISO 文本。
  - `messages_fts` 与阶梯解耦(可用性取决于 SQLite 编译选项),首次建表与回填同事务,单条坏消息只跳过(派生数据)。
  - 建过 `messages_fts` 的库被无 FTS5 的构建打开时,同事务补建 `messages_text` 回退表并回填(已存在则只补缺失行),写与搜索都落到回退表。
  - 换回能读 `messages_fts` 的构建时,把降级期写入 `messages` 但缺于索引的行回填进 `messages_fts`(`NOT EXISTS` 去重,以 `messages_text` 存在为门槛,无缺失即跳过),使降级期写入的消息恢复可搜;降级 purge 留下的孤儿索引行则按 `messages` 反向修剪(见「写入不连坐」)。

**会话标题来源。** `sessions.title_source`(`derived`/`agent`/`user`,NULL = 仍是创建默认标题)记录“谁起的这个名字”,决定它还能不能被改。`ISessionCatalog.TryTitleAsync(sessionId, title, source)` 是唯一的替换入口,优先级写在一条条件 UPDATE 里而不是读-改-写:`derived` 只覆盖 NULL,`agent` 覆盖 NULL 或 `derived`,两个人起的名字(对话框改名的 `RenameAsync`,它恒写 `user`)永不被覆盖——所以模型和派生互不打架、用户改名永远赢,且并发的“还以为没命名”不可能盖掉刚落下的名字。返回 false 表示一行没写(标题仍是别人定的),调用方据此决定回什么话。`set_title` 工具(`Agents/SetTitleTool.cs`)只改这一列:名字由宿主经 `AgentHostOptions.RenameSession` 写(没有该委派时工具根本不出现,工具段因此仍是逐字节稳定的),写的是**调用者自己的会话**(接缝带 `ToolContext.SessionId`,所以 Agent 会话的模型命名的是它自己那一行、而不是派它出来的根),工具本身不碰文件、不碰 git——worktree 分支与目录用的是创建时的标题,改名绝不让 checkout 从评审或提交脚下挪走。何时写得进去由宿主决定,不由工具定:App 只在一个会话的第一轮(创建它的那条用户消息开始的那一轮)打开写入面,此后(包括关闭后重开的会话)一律拒绝,所以一个会话的名字只会被模型写一次。空名或没有字母数字的名字返回错误结果;长度不归工具管——`RenameSession` 回的是宿主规整后真正落库的名字(App 的 `SessionTitles` 把它截成一个标签长度),工具用这个名字回话。工具声明(名字、描述、schema)是静态常量,留在固定工具段里,不随会话或轮次变化。它不写工作区,所以 App 的会话策略放行(见 Forge.App「会话标题」)。

**计划摘要修订。** `SetPlanSummaryAsync` 在同一个事务里把被替换掉的旧文本记成一条修订(新文本与旧文本相同则不记),每会话只留最新 `PlanRevisionLimit`(50)条;`ListPlanRevisionsAsync(sessionId, limit)` 按 id 倒序返回(limit 夹到 1..50);复制会话时一并复制,清理会话时一并删除;面板只读历史,恢复旧版本不走 UI 写路径。

**计划批准(`Forge.Abstractions` 的 `PlanApproval`,存储在 `SqliteTodoStore`)。** 用户对计划的批准是 `plan_summaries` 行上的三列 `approved_text_hash`/`approved_steps_fp`/`approved_at`(全空 = 未批准):批准时摘要文本的 SHA-256,与计划组内步骤集合的 SHA-256 指纹。指纹取每个计划组步骤的 (group_id, id, title),按序号排序后哈希,**不含**状态、note、summary、verification、提交字段,**不含**顺序(用户拖拽不失效),**不含**散项(散项在 promote 成组前不属于计划)。**有效性每次现算**:当前摘要哈希与当前步骤指纹都等于记录才算 `Approved`,没有摘要是 `NoSummary`,其余是 `Pending`;没有任何写路径需要记得去作废它。`ITodoStore.SetPlanApprovalAsync(session, expectedTextHash, expectedStepsFp)` 在同一个 `BEGIN IMMEDIATE` 事务里重算当前哈希与指纹,不等就返回 false 且不写,所以被批准的只能是用户看到的那一版;它与 `ClearPlanApprovalAsync` 都不碰 `updated_at`、不记修订、成功后触发 `Changed`。复制与交接会话不带批准(步骤 id 重生,指纹天然不符)。`approved_at` 登记进 `TimestampColumns`(可空)。新列直接进 `plan_summaries` 的建表脚本、不写 ALTER、版本号不动(同 14 级起的约定):没有这三列的旧开发库读摘要会报缺列,删 `forge.db` 重建。两个新方法在 `ITodoStore` 上的默认实现抛 `NotSupportedException`,不得静默成功。

**批准闸门(`todo` 工具与 `pr_create`)。** 偏好 `planApprovalRequired`(默认关,经 `AgentHostOptions.PlanApprovalRequired` 与 `PrTools` 的同一个 `Func<bool>` 每次尝试时读)开启时:
- 闸门是**提醒,不是墙**。目标状态是 `in_progress` 或 `done`、原状态不是 `in_progress` 的更新(含 `pending`/`paused` 起步和重开 `done`),计划未获批准时**第一次**返回拒绝文案、写入不发生;**同一步骤再调一次就放行**,写入照常发生。豁免 `done`→`done` 的提交重试与**已在进行中**的步骤做完(它是在批准下起步的)。闸门按更新**之后**的计划求值:同一次调用里改标题再起步,拿到的是新标题下的指纹,旧批准不作数。
- "已提醒过"是**内存状态**,按 (会话 id, 步骤 id) 记在 `TodoTool` 里,不落库、不加列、不改 schema;宿主重建(重启、热重载)后清空,该步骤的第一次尝试会再被提醒一次。计划修订(摘要或步骤集合变化、批准再次失效)**不重置**它:已提醒过的步骤不再被打断,没提醒过的步骤各自仍拿到它的一次提醒。
- **散项不受闸门管辖**:不属于任何组的条目可以直接起步与完成,不提醒、不拒绝。批准约束的只是计划里的步骤。
- `ToolContext.AgentDepth > 0`(用户驱动的子会话)不受闸门;模型派生的子 Agent 本就没有 `todo`。已知限制:该会话改的是同一工作树,这些改动会被根会话下一次步骤提交带走,不经批准。
- `pr_create` 保持**硬拒**:第五道闸门在批准无效时一律拒绝,**即使会话从没写过步骤**,也不因重复调用放行——对外交付前的人工确认不软化。
- 状态文案(`PlanApproval.Status`)与拒绝文案同一处给出,`todo` 的 `list` 表头在闸门开着时先写一行——闸门在步骤起步时才表态,而 agent 是在 `list` 时选计划的,先看到这一行才写得成摘要。偏好开着就写(三态都写,清单为空也写),偏好关着或会话是用户驱动的子会话(`AgentDepth > 0`,闸门本就不判它)则不写;判的是与正文同一份条目,表头与正文不会各说一套。表头说的是计划的**当前状态**,与软闸门"这一步已经提醒过、再试会放行"不矛盾:它写给还没起步的步骤看。
- 拒绝文案(`PlanApproval.Refusal`,两处共用)分两种:无摘要 → 先用 `add` 的 `text` 写摘要、把每个步骤加进它的组、再告诉用户计划在等批准并结束本回合;有摘要但批准无效 → 同样告诉用户并结束本回合。两支都**不得用 `ask_user` 求批准**(用户的批准消息会排在一个没回答的提问后面),表头里同一状态的文案也带这条禁令。
- 关闭时与批准功能出现前行为一致(工具描述文字除外:它是静态常量)。
- 已知限制:不经 `todo`、直接改代码的 Agent 只会在 `pr_create` 被挡,过程中不受控。独立性只在**记录层面**成立——评审结论、轮次、提交按步分键,一步被拒不污染他步;推进层面同一时刻仍只有一个 `in_progress`,`ask_user` 仍会占住整个回合。评审达到轮次上限的现状不变(提示 Agent 用 `ask_user` 问用户,问答即记录),不新增人工放行。

**forge.db 时间戳由库自己把关。** 时间戳列只存 `ToString("O")` 形状的文本(带 offset、固定 7 位小数),读取严格、不兼容其它写法。进程外工具直接改库曾写入 6 位小数的 ISO 文本,一行坏值就让整个 `forge.db` 读不出来(左栏项目树空白、添加项目报错)。因此 3 号步骤先就地规范化:凡文本自带 `Z` 或 `±hh:mm`、能解析出唯一时刻的,改写为规范形状(时刻与 offset 不变);无 offset 或无法解析的值原样保留,由严格读取指名报错——迁移不猜时间。规范化之后给 8 张表 10 个时间戳列各建 `BEFORE INSERT`/`BEFORE UPDATE` 触发器(`NEW.col IS NOT NULL AND NOT (NEW.col GLOB <规范形状>)` 时 `RAISE(ABORT)`),任何写者(本程序、外部脚本、旧构建)都写不进非规范文本,可空列(`turn_checkpoints.ended_at`)仍允许 NULL。守卫只建在**步骤执行时已存在**的表上(3 号步骤在 `todo_groups` 之前跑,否则老库升到 3 会因缺表直接失败),4 号步骤建出新表后按同一份清单把全量守卫重装一遍(`DROP TRIGGER IF EXISTS` + `CREATE`,幂等),现在是 15 张表 24 个列(`turn_metrics.started_at`/`ended_at` 随 V1 建表 + `TimestampColumns` 登记,新库在 3 号步骤装上守卫)。新增时间戳列必须登记进 `StorageSchema.TimestampColumns`,否则既不会被规范化也没有守卫。`artifacts` 由 `FileArtifactStore` 在阶梯外自建,其 `at` 列的守卫与规范化由 owner 在初始化时经 `StorageSchema.EnsureOwnedTimestampsAsync` 装(同一份登记、同一套规范化,不新增版本步)。审批库 `approvals.db` 不在此列,仍按其 SPEC 只接受规范文本。

**工作台存储。** `projects` / `todo_groups` / `todos` / `ui_state` / `turn_checkpoints` / `turn_metrics` 与会话同库:每个 store 一条长连接 + `SemaphoreSlim` 串行 + 每写一个 `BEGIN IMMEDIATE`(deferred 读后升级会静默丢更新),读用池化短连接。
  - **关闭必须先让在飞的写收尾**:关闭只置位并不阻塞地试取写闸,拿到才关那条长连接,拿不到就交给最后一次写在自己的 `finally` 里关(闸本身就故意不 `Dispose`)。
  - 不这样做的代价是真实的:关闭线程关连接时会把写线程正持有的 `BEGIN IMMEDIATE` 事务在它脚下回滚,Microsoft.Data.Sqlite 里同一个事务被两个线程各完成一次——抛 `SqliteTransaction.Complete` 的 `NullReferenceException`(一次全量测试里的偶发失败:后台保存比分它写进的 store 活得久)。
  - `turn_metrics`(每轮指标,PK `(session_id, turn)`,失败轮 token 列全 NULL、未上报不补 0;`stream_ms INTEGER NOT NULL` 记模型流式生成时长——首个输出增量→流结束、回合内多次调用累加,零输出为 0,**绝不回退墙钟**,写入前四舍五入到毫秒、负值钳 0,失败轮也必带;`effort TEXT NULL` 记该轮实际跑的推理档,根轮取回合开始时的快照、Agent 会话轮取该轮 definition,子 Agent 轮与加列之前的旧行留 NULL 即未知;`last_seq INTEGER NULL` 记该轮末一条消息的 seq——重放配对的唯一精确键,根/子/delivery 三路都在轮末源处取实例读数且只有同实例且有新写入才名位置(轮中重建实例从库载入旧历史,不名位置),绝不用事后 `MAX(seq)`;零写入轮 NULL 即无位置、不配对不猜)的表由 V1 建表脚本直带(与 `turn_checkpoints` 同款先例),表本身不进阶梯,新列 13 号走步骤补;14 号起未投产即直接改建表脚本,阶梯只留空级跳版本号(缺列旧开发库由探针旁路,重建库即恢复);App 侧记录器一次性表存在性探测**以 `stream_ms`、`effort`、`last_seq` 三列齐全为形状标记**,探测不到就整条特性旁路为 no-op(读作 false/空/0,不是错误)——缺列旧表只会被旁路,不会让每次写入失败;`PurgeAsync` 对它先做表存在性检查再删,缺表跳过(不能放进无条件删表清单,否则旧库删会话直接崩)。
  - 指标行由 App 级后台记录器 best-effort 写入(有界通道 + 单消费者 + 短 busy timeout,永不抛、可丢行),绝不进会话历史批队列;换手/分叉不复制(指标属于原会话)。
  - `ITodoStore.Changed` 在提交后、写锁外触发,订阅者异常被吞,一次写入只抬一次。
  - 路径唯一性靠 `root_key`(Windows 大写)唯一索引,General 项目由部分唯一索引保证单例,再次注册即改指向。
  - TODO 序号**层内**致密:`(session_id, group_id)` 是一层(`group_id` 为 NULL 就是待排区),插入、删除、`MoveAsync` 只重排本层,层与层互不牵连;分组顺序在会话内致密且只增不减(没有分组删除入口,面板侧也不提供)。
  - 同会话只能有一步行进中:写事务里把某条目写成 `InProgress` 时,同事务把该会话其余 `InProgress` 改回 `Pending`。
  - 检查点以 (session, turn) 为主键,已完成轮次不被再次 Begin 改写。
  - `synchronous=NORMAL`:这些是体验数据,丢失不影响安全(审批库用 FULL)。

**会话生命周期与工作区占用(v5–v9)。** 状态 `Active`/`Archived`/`Deleted`。占用键 `occupancy_key` = `OccupancyKey.Compute(worktree_path, workspace_path)`(`Path.GetFullPath` + 去尾分隔符,Windows 再大写;与 `WorkspacePath.Normalize` 同语义),由存储层在每次写路径时计算,调用方不传;部分唯一索引 `ux_sessions_occupancy`(`status='Active' AND parent_session_id IS NULL`)保证一个工作区同一时刻一个活动根会话,冲突映射为 `WorktreeOccupiedException(HolderSessionId)`。App 内把会话置 `Active` 只走条件插入、`ActivateAsync`、`HandoverAsync`;`SetStatusAsync` 是只受索引把关的原始写入。v5 迁移逐行在 C# 回填键,按键去重(保留 `last_active_ticks` 最大者,平局按 id 大者),被归档者写进 `storage_notices`(`dedupe-archived`);v6 `deleted_at`,v7 `projects.closed_at`(软关闭,`AddAsync` 同路径复活原 id),v8 `fork_of_branch`/`fork_base_sha`,v9 `lineage_root_id`(回填为自身)/`origin_kind`(回填 `cold`)/`prefix_fingerprint`(继承两列曾在这一步加入,v15 删掉);v15 删 `inherits_from_session_id`/`inherits_up_to_seq` 与 `ix_sessions_inherits`,并把 `origin_kind='full'` 折回 `cold`——完整继承整个能力取消。当前版本 20。

**写入不连坐。** 会话写队列一个批次一个 `BEGIN IMMEDIATE` 事务,**可能业务冲突的操作**(`UsesSavepoint`,如占用冲突)包在 `SAVEPOINT forge_op` 里:单个操作冲突只回滚到自己的保存点并以异常交还调用方,同批其它操作照常提交;其余操作(Append/PutSummary 等)不包保存点,失败仍连坐整批。
 - `HandoverAsync` 单事务:先条件归档旧会话(受影响行 ≠ 1 抛 `SessionNotActiveException`),再条件插入新会话(继承 `fork_*`/`lineage_root_id`,同事务写 `InitialMessages`,按开关复制 todos / todo_groups / plan_summaries)或恢复目标会话(只改状态),接手会话成为 root 后,旧 root 与该分支旧库残留的非 Active root 行一律降级为它名下的归档 Agent 会话、其 Agent 家族(含归档/已移除)一并改挂(新建路径 `AdoptPriorRoots` 直接扫,恢复路径随 `ActivateAsync` 同规则)——旧 root 留着 root 行会让「历史」组列出多个 root 会话,违背分支一根规则(用户复报);任一步失败整体回滚。
  - `SoftDeleteAsync` 级联子会话;`PurgeAsync` 删 `Archived` / `Deleted` 会话(拒绝 `Active`,先归档)及其子会话在 forge.db 内所有以 `session_id` 为键的行(两张搜索表 `messages_fts`/`messages_text` 各按存在性清理;无 FTS5 模块的构建只清 `messages_text`,它清不到的 `messages_fts` 残留行由下一个能读该索引的构建按 `messages` 反向修剪),没有任何继承守卫(完整继承取消后不存在继承者)。常规查询排除 `Deleted`,`ListHistoryAsync` 包含之。
  - `HealMissingDirectoriesAsync` 把目录缺失而项目根仍在的 `Active`/`Archived` 根会话(级联)置 `Deleted`,写 `heal-deleted` 通知(只列根 id);`ReadNoticesAsync`/`AcknowledgeNoticesAsync` 供 App 启动时通知一次。

**会话上下文与提供商缓存。** `SessionHistory.LoadAsync` 读的是**托管上下文**(见「托管上下文与确定性折叠」):折叠块 + 每个已结算轮一条 entry + 最后一条 entry 之后仍存着的 user 消息(空闲期送达的回执/插话),与 `ResumeRootAsync` 走同一渲染器,所以重开标签与同一进程看到同一份历史。没有 ledger 行的会话退回旧的「摘要视图 + 尾部」。上下文没有跨会话引用——接手/分叉只有摘要或空白两种起步,摘要经 `HandoverSummary.GenerateAsync`(交接专用提示词)生成一条用户消息。每次合成后计算 system + tools 的 `PromptFingerprint`,仅变化时写回 `prefix_fingerprint`。`ChatRequest.CacheRoutingKey` = `lineage_root_id`,兼容/Responses 协议**默认**把它写成 `prompt_cache_key` 并附 `prompt_cache_retention`(提供商条目写 `sendPromptCacheKey: false` 才关,拒绝的端点由一次性降级记住);DeepSeek 的用量用 `prompt_cache_hit_tokens` 计缓存读取(与 `cached_tokens` 同时出现时以后者为准)。每会话首个请求的缓存用量连同 `origin_kind`、提供商、模型写一条诊断日志。`AgentOptions.CacheTtl`(`provider.promptCacheTtl`)经 `AgentLoop.ResolveCacheTtl` 填进 `CacheHint.Ttl`,Anthropic 适配器遵循它(`5m`/`1h` 直用、`auto`/null 按 `CacheTtlPromotionGap` 自动升档,见「官方身份」)。
