# 12 存储与数据

本文件说明 FORGE 的数据目录、数据库 schema、设置文件与密钥库。所有写入都假定“进程可能在任意时刻被杀”，因此要么原子替换、要么事务。

## 12.1 数据根与目录布局

- 数据根默认 `<LocalApplicationData>/Forge`（Windows 通常为 `%LOCALAPPDATA%/Forge`），该目录不可用时回退 `<临时目录>/Forge`；`FORGE_DATA_DIR` 覆盖。
- 常规工作区默认 `文档/Forge/General`，`FORGE_GENERAL_WORKSPACE` 覆盖。
- 开发验证一律设置这两个变量，不写真实用户目录。

```
<数据根>/
├── forge.db                 # 会话、消息、摘要、TODO、项目、ui_state、检查点、自动化、artifact 索引
├── reviews.db               # 评审评论、标记、结论
├── approvals.db             # 插件审批记录（Host 所有，App 只读）
├── settings.json            # 偏好、提供商、Agent 默认、web/network/compaction/modelCatalog
├── settings.json.bak        # 首次写入损坏的 settings.json 前的备份（只备份一次）
├── provider-secrets.json    # 提供商密钥库（AES-GCM）
├── provider-secrets.key     # 密钥库旁钥（32 字节，非 Windows 上 0600）
├── provider-models.json     # 各提供商 /models 上报的窗口与价格
├── model-catalog.json       # models.dev 紧凑快照
├── mcp-secrets.json         # MCP OAuth token（同一套加密旁车件）
├── automations.json         # 自动化定义
├── forge.instance.lock      # 单实例锁（独占打开，进程死亡由 OS 释放）
├── builtin-skills/<hash>/   # 产品内置技能的物化目录
├── artifacts/<会话 id>/      # 超长工具输出
├── logs/forge-YYYYMMDD_N.log
├── updates/<version>/       # 下载暂存、app/、install.log、ok-<version>
└── purge-pending.txt        # 移除会话后待重试的附属文件清理记录（会话 id 与产出物清理计划）
```

## 12.2 `forge.db`

- `PRAGMA user_version` 是 schema 阶梯，当前 **20**。每步在一个 `BEGIN IMMEDIATE` 事务内执行并同事务写版本号，事务内重读版本防止多进程重复迁移；读到更高版本立即 `InvalidDataException`，不降级不写库。
- 阶梯要点：
  - 1：工作台表。
  - 2：`todos` 加 `commit_subject`/`summary`/`verification`/`commit_id`/`commit_error` 五列 + `plan_summaries(session_id PK, text, updated_at)`。
  - 3：一次性规范化历史时间戳并为每个时间戳列装写守卫。
  - 4：`todo_groups(id PK, session_id, title, order_index, updated_at)` 与 `todos.group_id`/`todos.origin`（旧行 `group_id` 保持 NULL 即待排区、`origin` 默认 `agent`）。
  - 5：会话占用键回填 + `ux_sessions_occupancy`（`status='Active' AND parent_session_id IS NULL`）唯一索引；按键去重保留 `last_active_ticks` 最大者，被归档者写 `storage_notices`（`dedupe-archived`）。
  - 6：`deleted_at`。7：`projects.closed_at`（软关闭，同路径再添加复活原 id）。8：`fork_of_branch`/`fork_base_sha`。9：`lineage_root_id`（回填自身）/`origin_kind`（回填 `cold`）/`prefix_fingerprint`（继承的两列曾在这一步加入，已由 15 号步骤删除）。15：删 `inherits_from_session_id`/`inherits_up_to_seq` 与 `ix_sessions_inherits`，并把 `origin_kind='full'` 折回 `cold`（完整继承整个能力取消）。
  - 10：`automation_runs`、`automation_state`、`sessions.automation_id`/`automation_run_id`。
  - 16：`turn_ledger` + 其全文索引（见下）。空的 15 号之后新增，无回填：旧会话没有轮次行就是“还没开始记录”，读取按无行处理。
  - 17–19：无结构步骤。`turn_ledger` 的最终形状（`folded` 单向 0→1，“折叠到第几轮”= 已折行的最大 `turn_sequence`；读/改两份文件列；只存一份回复文本）直接写进 16 号建表脚本，不做 ALTER、不迁移旧行；旧库删除 `forge.db` 重建。
  - 11：`plan_summary_revisions(id 自增 PK, session_id, text, replaced_at)` + `ix_plan_summary_revisions_session(session_id, id DESC)`。
  - 12：`sessions.title_source TEXT`（NULL = 仍是创建默认标题，`derived`/`agent`/`user` 见 [01-sessions-and-workspaces.md](01-sessions-and-workspaces.md)），无回填——旧行读作“未命名”。它**走阶梯**而不是像 `child_driver` 那样直带建表脚本：NULL 对历史行有确切含义（还没人给它起名），补一列即可，不需要删库。
  - 13：`turn_metrics.effort TEXT NULL`（每轮实际跑的推理档，小写 `off`…`max`；旧行 NULL 即未知、不回填），只在表存在时补列——`turn_metrics` 的表仍由 V1 脚本直带，见下条。
  - 14：版本号直跳，**无结构步骤**。`turn_metrics.last_seq INTEGER NULL` 直接写入 V1 建表脚本，记录该轮最后一条持久化消息的 seq，供转录重放精确配对轮末指标；零写入轮为 NULL。fresh 库仍逐级经过 13→14；未投产的旧 13 号开发库不补列：`SqliteTurnMetricsStore.ExistsAsync` 以 `stream_ms`、`effort`、`last_seq` 三列作形状探针，缺任一列时记录器旁路整项指标写入，旧库读取同样按“无表”处理；重建库后恢复。
  - 不走阶梯的列：`todos.baseline_tree`（步骤首次转 `in_progress` 时的工作树内容指纹，旧行 NULL，不回填）、`sessions.child_driver`（NULL = 模型派生的子 Agent，`'user'` = 用户驱动的 Agent 会话）都**直带 V1 建表脚本**、不升 `user_version`——不向后兼容立场（commit 2802766，产品未投产）：旧库不迁移；`baseline_tree` 旧库缺列读 TODO 需删库重建；**`child_driver` 旧库缺列则读会话直接失败，已定删库重建（不做 `AddColumnIfMissing` 补列）**。`turn_metrics` 的表同样由 V1 脚本直带，但它的 `effort` 新列走阶梯：13 号步骤在表存在时补 `effort TEXT NULL`（表不存在就不做，整条特性仍旁路）——旧库无表旁路为 no-op（缺表读作 false/空/0，不是错误），而已经攒下的指标行不必因为一列而丢掉。
- 关键表：`sessions`、`messages`、`summaries`、`messages_fts`、`artifacts`、`projects`、`todo_groups`、`todos`、`plan_summaries`、`plan_summary_revisions`、`ui_state`、`turn_checkpoints`、`turn_metrics`、`sub_agent_state`、`storage_notices`、`automation_runs`、`automation_state`。
- 路径唯一性：`projects.root_key`（Windows 大写）唯一索引；General 项目由部分唯一索引保证单例，再次注册即改指向。
- 时间戳只存 `ToString("O")` 形状（带 offset、固定 7 位小数）的文本，读取严格；3 号步骤先就地规范化（有 Z 或 ±hh:mm 且能解析出唯一时刻的改写为规范形状，时刻与 offset 不变；无 offset/不可解析原样保留，由严格读取指名报错）。规范化后给 15 张表 23 个时间戳列建 `BEFORE INSERT`/`BEFORE UPDATE` 触发器（`turn_metrics.started_at`/`ended_at` 随 V1 建表 + `TimestampColumns` 登记，新库在 3 号步骤装上守卫），任何写者都写不进非规范文本（可空列仍允许 NULL）。新增时间戳列必须登记进 `StorageSchema.TimestampColumns`，否则既不会被规范化也没有守卫。`artifacts` 由 owner 在阶梯外自建，其 `at` 列经 `EnsureOwnedTimestampsAsync` 装同一份守卫；`sub_agent_state` 同样在阶梯外、每次打开库时以 `CREATE TABLE IF NOT EXISTS` 建出（产品未投产，不设迁移步），其 `finished_at` 在同一个创建点装守卫。
- 索引刷新：`Artifact` 内容存文件、`forge.db` 只存行；`FileArtifactStore` 按会话删除目录。
- 全文索引：`messages_fts`（FTS5）与阶梯解耦，首次建表与回填同事务；FTS5 是硬依赖（随包 SQLite 编译带该模块，`ENABLE_FTS5`），不探测也不降级：建不出索引就让打开失败，而不是拿 LIKE 或回退表顶替。搜索行与 `messages` 同事务写删，所以索引没有回填与修剪的补丁路径；已废弃的回退表 `messages_text`/`turn_ledger_text` 在打开时直接 `DROP`。
- **`turn_ledger`（16 号步骤，22 号补列）**：每任务轮一行，PK `(session_id, turn_sequence)`，列 `status`（`pending`，终态 `settled`/`awaiting_input`/`cancelled`/`failed`/`limit`/`stalled`）、`task_text`、`conclusion_text`、`read_files_text`/`changed_files_text`、`specs_text`、`messages_text`（本轮其它 user 消息及 `ask_user` 问答摘要的 `seq TAB 预览` 行）、`from_seq`/`to_seq`/`answer_seq`、`provider`/`model`/`agent_kind`/`agent_depth`、`created_at`/`updated_at`、`folded`、`failed_calls`、`ctx_pct`（列定义与规则见 `forge-core-loop` 与 [16-context-compaction.md](16-context-compaction.md)）。三个文本列都是按行分隔的纯文本（路径与 id 不含换行），不走 JSON；文件分成"读过"与"改过"两份，后续轮要复核的是后者：读写都不需要反射，AOT 下零成本，也不会因源生成上下文缺一项而报错。同一行先写 `pending`、轮末原地 settle，所以一轮永远只有一行（崩溃留下的 pending 行就是诚实的“不知道”）。它与 `summaries` 不同：**它就是模型读到的托管上下文**（见 [16-context-compaction.md](16-context-compaction.md)），每个回合开头由它重建历史区；没有它时（`AgentHostOptions.TurnLedger` 为空）会话退回摘要视图 + 原始尾部，不阻塞会话。
- `turn_ledger_fts`（FTS5）与 `messages_fts` 同一套：首次建表与回填同事务，零回填/修剪路径。索引的是 `task_text` + `conclusion_text`（回复只存 `conclusion_text` 一份；原始消息在 `messages`，由 `answer_seq` 指回）。`turn_ledger` 与索引同事务写；会话移除时随 `PurgeAsync` 一并删。
- 写模型：`SqliteSessionStore` 一个写队列，一个批次一个 `BEGIN IMMEDIATE`；可能业务冲突的操作（`UsesSavepoint`，如占用冲突）包在 `SAVEPOINT forge_op` 里，单个冲突只回滚到自己的保存点并以异常交还调用方，同批其它操作照常提交；其余操作失败仍连坐整批。返回 seq 时已落盘，提交后的取消不会让调用方误判失败。
- 每轮指标（`turn_metrics`）：PK `(session_id, turn)`，一行一轮（失败/取消/超限也留行，token 列全 NULL、未上报不补 0；`stream_ms INTEGER NOT NULL` 记模型流式生成时长——首个输出增量→流结束、回合内多次调用累加，零输出为 0，非空、绝不回退墙钟，失败轮也必带；`effort TEXT NULL` 记该轮实际跑的推理档，小写 `off`…`max`，根轮取回合开始时的快照、Agent 会话轮取该轮 definition，子 Agent 轮与加列之前的旧行留 NULL 即未知，读取时行末就不写 `:级别`）；表只记转录算好的轮号、不发号（发号取 `MAX(turn_checkpoints, turn_metrics)+1`，General 会话重开不再从 1 重数）。Agent 会话按自己的会话 id 写行、轮次从 1 独立编号，指标取自己实例的累计计数。写入走 App 级后台记录器——轮末一次有界通道入队（零分配、永不抛、满则丢行），单消费者逐行 `BEGIN IMMEDIATE` upsert，短 busy timeout，失败全吞，关闭时 drain ≤2 秒后放弃；**绝不进会话历史批队列**。换手/分叉不复制（指标属于原会话）；`PurgeAsync` 对它先探表存在再删（缺表跳过，旧库删会话不受影响）。派生量（成本、缓存命中率、tok/s）不入库，读取时算。
- 读写连接：工作台各 store 每个一条长连接 + `SemaphoreSlim` 串行 + 每写一个 `BEGIN IMMEDIATE`（deferred 读后升级会静默丢更新），读用池化短连接；`synchronous=NORMAL`（体验数据）。**关闭不阻塞在飞的写**：拿得到写闸才关那条长连接，拿不到就把连接交给最后那次写在自己的 `finally` 里关（闸不 `Dispose`）——否则关连接会把写线程的 `BEGIN IMMEDIATE` 在它脚下回滚，同一个事务被两个线程各完成一次，抛的是库里的 `NullReferenceException`（见 `src/Forge.Core/SPEC.md`「工作台存储」）。
- 计划摘要修订：替换时在同一事务记被替换的旧文本（相同则不记），每会话保留最新 50 条；`ListPlanRevisionsAsync` 按 id 倒序、limit 夹到 1..50；复制会话一并复制、清理会话一并删除。
- 会话生命周期与写入不连坐、`HandoverAsync` 单事务、`SoftDeleteAsync` 级联子会话；`PurgeAsync` 接受 `Archived` / `Deleted`（拒绝 `Active`），删会话及其子会话在 forge.db 内的所有 `session_id` 行（见 01）。`HealMissingDirectoriesAsync` 把目录缺失而项目根仍在的根会话置 `Deleted` 并写 `heal-deleted` 通知，启动时通知一次。
- `ui_state`：`layout`（v5）、`open-tabs`（v2）、`onboarding`（schema 版本 1）、`updates.lastCheck`，以及每个会话一条 `composer:<会话 id>`（输入区所选模型/推理档；移除会话时一并删除）。
- 自动化：`automation_runs` 按定义保留 200 条、总 2000 条修剪；`automation_state` 存心跳、尝试预算与各 runner 的持久笔记。

## 12.3 `reviews.db`

- 四张表：`review_comments`、`review_marks`、`review_conclusions`、`step_review_verdicts`。
- **schema 没有版本号**：`EnsureInitializedAsync` 跑一份幂等脚本（`PRAGMA journal_mode=WAL` + `CREATE TABLE/INDEX IF NOT EXISTS`），后续波次加表只是往这份脚本里追加，已有库下次打开即补齐，任何版本都不 drop 或改写列。
- `step_review_verdicts` 同时收 reviewer 的通过与人给的批准（面板「完成本轮」），后者另写一行 `review_conclusions`（`outcome=1`、正文写明 "Approved by the user"）作为来源审计。`review_comments`：行/块评论、草稿与已发送；`author`（`user`/`reviewer`）、`severity`（0 note / 1 minor / 2 major / 3 blocking，数值只在末尾追加）、`step_id`（reviewer 的发现与人写意见所属的步骤，可空）、`state`（0 无 / 1 待裁决 / 2 等你回答 / 3 已驳回）、`resolved_by`、`kind`（0 行级 / 1 评审级）、`side`（0 新侧 / 1 旧侧）与 `archived_at`（非空即从默认查询里隐藏、也不再参与阻塞）都是后加的列（reviewer 的行级发现带文本锚点，位置不可确认的落 `kind=Review`），幂等 `ALTER TABLE ADD COLUMN` 迁移；`sent_at` 幂等（重复标记不改写原始时间）；`reply_verdict`/`reply_text` 是 Agent 的回答（apply / push_back / clarify 与说明）；每个写事务提交后发一次 `ReviewStore.Changed`。
- `step_review_verdicts`：步骤评审台账，主键 (session, step)——verdict 整数、commit、时间、工作树指纹、非 approve 轮数；步骤离开 done 时删行，会话被移除时一并删。
- `review_marks`：已查看按文件 diff 指纹、已保留按块内容哈希（内容相同的块按出现序号区分）。
- `review_conclusions`：一次评审一行——session、工作目录、`step_id` 或 `base`、HEAD、`outcome` 整数（`0 Unstructured / 1 Approve / 2 RequestChanges / 3 Stopped / 4 Failed / 5 ApproveBlocked`，只允许在末尾追加新值）、Reviewer 原文、时间。
- 四个 session 表（`review_comments`、`review_marks`、`review_conclusions`、`step_review_verdicts`）都按 session 归属：`CopySessionAsync`（接管/分叉）复制评论、标记与结论并只换 `session_id`，步骤台账不复制；`DeleteSessionAsync`（移除会话）把四者一起删。
- 不可释放：池化句柄靠 `SqliteSessionStore` 拆除时进程级 `ClearAllPools` 才释放（见 14）。

## 12.4 `approvals.db`

详见 [11-extensions-and-codemode.md](11-extensions-and-codemode.md) 11.4。要点：`user_version` 阶梯（0/1/2）、`WITHOUT ROWID`、`BEGIN IMMEDIATE` 每写、`synchronous=FULL`、WAL 不可用回退回滚日志、构造期 fail-closed、App 只读。

## 12.5 `settings.json` 与三个写者

- 段：`preferences`、`providers`、`agents`、`web`、`network`、`compaction`、`modelCatalog`（以及迁移期只读的旧 `provider` 段）；旧的 `claudeWire` 段忽略并在下次保存时删除。
- 三个写者（`preferences`、`providers`、`agents`）都会把整份文件读—合并—原子写；`SettingsFileMutex` 按路径互斥，否则后写者会把先写者的分区合并丢。`AtomicFile` 只保证文件完整、不保证合并正确，所以互斥是必需的。
- 文件根不是对象或 JSON 无效时拒绝保存，原文件保持不动；未知段与未知字段原样保留。
- 偏好加载：文件损坏或 `preferences` 段无效时用默认值并填 `LoadProblem`，绝不因加载覆盖文件；第一次写入前先把损坏原文件复制成 `settings.json.bak`（只备份一次）。源生成 `PreferencesJsonContext`。
- 设置页保存即写；偏好修改有 500 ms 防抖，`DisposeAsync` 强制落盘。
- 提供商的旧单 `provider` 段只在第一次读到时迁移成一条并按协议推断预设，第一次保存写 `providers` 并删旧段。

## 12.6 其他文件

| 文件 | 内容 | 写入纪律 |
|---|---|---|
| `provider-secrets.json` + `.key` | 提供商密钥与设备码 token bundle | AES-GCM，原子写；损坏明确报 `Problem`，不当“没有密钥”覆盖 |
| `mcp-secrets.json` | MCP OAuth token | 与提供商同一套加密旁车件，文件名与引用空间不同 |
| `automations.json` | 自动化定义 | 校验错误带本地化键与参数；定义行按当前语言显示 |
| `provider-models.json` | 各提供商 `/models` 的窗口与价格 | 一次刷新只写一次（在池上写，写完才算完成） |
| `model-catalog.json` | models.dev 紧凑快照 | 损坏或版本不同即当作没有快照；304 只更新 `checkedAt` |
| `approvals.db` 的旧 `approvals.json` | 旧版审批记录 | 仅一次导入，导入后改名 `.migrated`（失败不影响正确性） |
| `purge-pending.txt` | 移除会话后待清理的附属文件记录（会话 id + 工作区 `.forge/context` 产出物清理计划） | 整文件临时替换写入；只接受合法会话 id 与合法相对路径；`ui_state` 的会话草稿也在这条清理里 |
| `builtin-skills/<hash>/<name>/SKILL.md` | 五份内置编排技能 | 启动时物化、幂等、best-effort 清旧版本；写不出只记日志 |
| `logs/forge-YYYYMMDD_N.log` | 诊断日志 | 见 13.2 |
| `forge.instance.lock` | 单实例锁 | 独占打开、不删文件；进程崩溃由 OS 释放 |

相关文档：[01-sessions-and-workspaces.md](01-sessions-and-workspaces.md)（会话状态与事务）、[11-extensions-and-codemode.md](11-extensions-and-codemode.md)（审批库）、[13-operations-and-tooling.md](13-operations-and-tooling.md)（日志与更新）。
