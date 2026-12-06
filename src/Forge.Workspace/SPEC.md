---
id: forge-workspace
type: module-design
title: Forge.Workspace
parent: forge-architecture
---

# Forge.Workspace

Git 与 Worktree、统一 Diff、规格树(spec-graph)、评审意见存储。只依赖 `Forge.Abstractions`、`Forge.IO`(规格写入的原子替换)与 BCL + Microsoft.Data.Sqlite;不含 UI。

## Rules

- **R1** git 只经系统 `git` 的 `ArgumentList` 调用;接受引用/范围的类型化接口拒绝以 `-` 开头的参数并加 `--end-of-options`;子进程先移除继承的仓库定位变量。
- **R2** 推送只用 `--force-with-lease`,永不裸 `--force`;远程操作的预期失败以 `GitRemoteResult` 返回,只有取消抛异常。
- **R3** 结构化接口的输出超上限时抛 `GitOutputTruncatedException`,不把截断数据当完整结果。
- **R4** `GitCli`/`GhCli` 的捕获缓冲随输出增长,不按上限预分配。
- **R5** 非强制删除 worktree 在有未提交改动、未合入提交、游离 HEAD 独有提交或无法确定基线时拒绝;创建及其重试从不删除已存在的分支、目录或 worktree,失败创建的回滚只用 `branch -d`。
- **R6** `GetHeadAsync` 除取消外不抛异常;裸仓库与非仓库都报 `NotRepository`。
- **R7** `SpecGraph` 与三个规格工具只读;`spec_get` 按 `path` 答复最近的拥有者,并附每个外层拥有者的 `## Rules`。
- **R11** 本地评审意见:`apply` 才解决,`push_back` 只把意见置 `disputed` 等人裁决,`clarify` 必须带 note 且不解决;`dismissed` 只由人产生;只有 `blocking`/`major` 参与阻塞判定,且只有绑定了步骤的意见能是 `blocking`/`major`——没有步骤的意见一律存成 `note`。
- **R12** `reviews.db` 的 `outcome` 整数只在末尾追加新值。
- **R13** `spec_validate` 在图结构之外还校验 module/submodule 的 `## Rules`:缺失、不是首个二级节、行不是 `- **R<n>** `、编号重复、整节超过 1500 字符,都作为问题报出。
- **R14** 评审意见与文件标记的写事务提交后发一次 `ReviewStore.Changed`(同一批写只发一次);面板、浮层与计划行据此重读,不按行发事件。
- **R15** 评审级意见(`kind=Review`,无路径、无行号、无锚点)与行意见同权参与阻塞;归档只写 `archived_at` 不删行,批量删除只删 `draft`。

## 边界

- 规格树文件写入被限制在所属工作区内;创建/更新/删除前解析符号链接与 junction 的真实目标,越界即拒绝。评审意见不入仓库,另存应用数据目录 SQLite(见「评审意见存储」),不受此工作区守卫约束。
- 经 `Forge.Abstractions` 暴露 3 个只读规格工具:`spec_get`/`spec_graph`/`spec_validate`;仅当编排开启或工作区已有带 `id` 的规格时由 App 注册(会话启动时一次性决定)。按代码路径找规格与按节读取见「规格按需读取」,修改走 `edit`。`spec_graph` 的 `direction`/`edge` 为空白时按缺省值(subtree / depends-on)走,见 forge-core 的工具参数约定。`spec_validate` 除重复 id、悬挂 parent/链接与环之外,还按 R13 校验 `## Rules` 的形状——那一节正是 `spec_get` 交给 Agent 的东西。
- 另有 6 个 git 工具(实现于 `Git/`,由 App 组合根构造、经 `AgentRuntimeServices.Git` 注入,不走 `Forge.Abstractions` 契约):`git_status`/`git_log`/`git_diff`/`git_fetch` 只读,`git_branch`/`git_sync` 写;`git_log` 可带 `paths` 与 `patch`(逐提交附 diff,只含这些路径)——解决冲突前读两边来历就靠它,PR syncing 指引与 `git_sync` 描述都指向它,而 `bash` 的 `git log` 一律转给它;副作用按工具名固定划分(`git_fetch` 只读、`git_sync` 含写),拉取策略与网络超时仅来自用户设置,不接受工具参数。`GitCli.GetDiffSnapshotAsync` 返回 `GitDiffSnapshot(Text, Files)`:一次 git 调用同时给出 diff 文本与解析后的文件,给“既要文本又要文件清单”的调用方(评审变更集)用,`GetDiffAsync` 改为它的 `.Files`,所以解析/补未跟踪的逻辑只有一份;`GitCli.EmptyTreeSha` 是 `public`(根提交的评审要与空树对比,常量只能有一份定义)。
- **评审变更集的 git 侧(`Git/ReviewChangeSetSource.cs`)属于 App,不在这里。** 它只调本模块的公开 API,不把 git 叶子能力拉到 Core(见 forge-app / forge-core)。
- 评审意见工具同理(经 `AgentRuntimeServices.ReviewTools` 注入):`review_comments` 只读、`review_comment_resolve` 写,两者都只作用于本会话的本地评审意见(见「评审意见存储」),没有会话或没有评审库时不注册。工具名常量各自留在工具文件里,不再有一张共享的名字表。
**评审意见存储。** 评审意见存应用数据目录的 SQLite,不入仓库;`MarkSentAsync` 幂等——对已发送评论重复标记不改写原始 `sent_at`。同一 `reviews.db` 有四张表:`review_comments`、`review_marks`、`review_conclusions`(一次 `request_review` 一行:工作目录、session、`step_id` 或 `base`、HEAD、`outcome` 整数、Reviewer 原文、时间)与步骤评审台账 `step_review_verdicts`((session, step) 主键:verdict 整数、commit、时间、工作树指纹 `tree`、非 approve 轮数;由 Core 的 `StepReviewLedger` 经 App 适配器读写)。**schema 没有版本号**:`EnsureInitializedAsync` 跑一份幂等脚本(`PRAGMA journal_mode=WAL` + `CREATE TABLE/INDEX IF NOT EXISTS`),后续波次加表只是往这份脚本里追加,已有数据库下次打开即补上,加列走 `PRAGMA table_info` 探测后 `ALTER TABLE ... ADD COLUMN`(只追加,不删不改不重写;旧行按该列声明的默认值读回,见 `AddedCommentColumns`);`outcome` 是整数(`0=Unstructured,1=Approve,2=RequestChanges,3=Stopped,4=Failed`),追加新值只能加在末尾。**意见也可以指向文件里没有行的那一块。** `ReviewRegionAnchor`(`kind`:`image`/`table`/`notebook`)给图像存归一化矩形(四元分数,0..1,宽高为正且不出画面)、给表格存零基行列区间、给 Notebook 存零基 cell 下标;它同时带着**文件字节的哈希**,这就是它唯一的锚——一张图里的矩形没法像一行文字那样在改动后重新找到,所以字节一变就是 `outdated`,不做像素级重定位。区域意见存文件路径、行号 0,不能同时带 `DiffAnchor`(`AddAsync` 抛 `ArgumentException`:两种位置只能有一个),落在 `region_json` 列(后加列,老库读回 null)。**每个文件一条评审会话。** `review_file_sessions`((workspace, session, file) 主键)记着一个文件的意见发到哪条会话,所以重开同一次评审找到的是原来那段对话,不是关于同一个文件的第二段。那条会话以 `child_driver='review-file'` 建成——与 `'user'` 分开是刻意的:归档根会话会晋升它的用户子会话,而一条关于某个文件的评论线程变成整个工作区的根,就是本末倒置(会话行因此永远只是根的子会话)。会话丢了(被归档、被移除、库来自另一台机器)时重开一条并替换映射,重开这件事写进日志——静默新建会让人以为原来的对话丢了。第五张表 `review_guides`((workspace_path, session_id, step_id) 主键,分支评审的 step_id 存空串)存 reviewer 的指南:一段 `summary` 与一段 `reading_order_json`;它是指导不是证据,不参与任何门禁,空指南不写(所以不会撤回上一次的),同一次评审目标后来的一次覆盖前一次的。**意见是一个带作者与严重度的对象。** 每行带 `author`(`user`/`reviewer`)、`severity`(`blocking`/`major`/`minor`/`note`)、可选 `step_id`(reviewer 为某步骤提的意见)与状态:未解决、`disputed`(agent 驳回,等人裁决)、`awaiting`(agent 反问,等人回答)、已解决、`dismissed`(人驳回)。reviewer 的发现经 `IReviewFindingWriter` 落成同样的行,只是 `author=reviewer`;面板与门禁因此只认一种对象。**没有步骤的意见只能是 `note`。** 绑定步骤才是「这条意见拦哪个步骤」的依据,而门禁、面板的「标为阻塞」与计划行都按步骤问;`step_id` 为空的意见是分支级意见,没有消费者会把它读成阻塞,所以 `AddAsync` 写入时把它的 `severity` 落成 `note`,`SetSeverityAsync` 对这类行一律写回 `note`(clamp 在 SQL 里,不先读后写),`SetStepAsync` 清空步骤时同一条语句里把严重度降到 `note`;迁移按同一判据降级已有数据(幂等 `UPDATE`,在加列之后执行,因为两列在老库里都是后加的)。**意见可以针对评审本身,也可以针对旧侧。** 每行还带 `kind`(`0=行级`,`1=评审级`)、`side`(`0=新侧 worktree`,`1=旧侧 base`)与 `archived_at`(空=在面板里,非空=已归档)。评审级意见不挂在任何行上:存成空 `file_path` 与 0 行号、必须不带 `Anchor`(有锚点即 `ArgumentException`),但 `step_id` 照旧,所以它与行意见同权参与阻塞(`OpenBlockingAsync` 返回的行里它的 `FilePath` 是空串);`side=base` 必须带 `base_commit`(`AddAsync` 校验),因为旧侧只相对于被审的提交存在。**归档只隐藏不删除:** `ArchiveAsync` 只给 `resolved`/`dismissed` 的行写 `archived_at`,行仍在库里、可按轮次查历史,`QueryAsync` 默认排除归档行、`ReviewQuery.IncludeArchived=true` 才带上;`DeleteDraftsAsync` 只删 `draft`,已发送的意见任何情况下不删。按文件完成被拒时用 `OpenBlockingByFileAsync` / `OpenBlockingByStepAsync`（按文件与按步骤数未解决阻塞，供「完成」拒绝与计划行显示） 点名,评审级那组的分组键是空路径。**按文件完成复用 `review_marks` 的已看标记**(界面文案叫「完成」,内容指纹一变自然失效),不另建文件级表。

**评审意见存储。** 评审意见存应用数据目录 SQLite,不入仓库;`MarkSentAsync` 幂等(不改写原始 `sent_at`)。四张表:`review_comments`、`review_marks`、`review_conclusions`(一次 `request_review` 一行:工作目录、session、`step_id` 或 `base`、HEAD、`outcome` 整数、Reviewer 原文、时间)与 `step_review_verdicts`((session, step) 主键:verdict 整数、commit、时间、工作树指纹 `tree`、非 approve 轮数)。**schema 没有版本号**:`EnsureInitializedAsync` 跑幂等脚本(`PRAGMA journal_mode=WAL` + `CREATE TABLE/INDEX IF NOT EXISTS`);加列走 `PRAGMA table_info` 探测后 `ALTER TABLE ... ADD COLUMN`(只追加,旧行按该列默认值读回,见 `AddedCommentColumns`);`outcome` 是整数(`0=Unstructured,1=Approve,2=RequestChanges,3=Stopped,4=Failed`),新值只能加在末尾。每行:`author`(`user`/`reviewer`)、`severity`(`blocking`/`major`/`minor`/`note`)、可选 `step_id`、状态(未解决/`disputed`/`awaiting`/已解决/`dismissed`,语义见 R11)、`kind`(`0=行级`,`1=评审级`)、`side`(`0=新侧 worktree`,`1=旧侧 base`)、`archived_at`;reviewer 的发现经 `IReviewFindingWriter` 落成同样的行(`author=reviewer`)。评审级意见:空 `file_path` 与 0 行号、不带 `Anchor`(有锚点即 `ArgumentException`)、`step_id` 照旧,`OpenBlockingAsync` 返回的行里 `FilePath` 是空串;`side=base` 必须带 `base_commit`(`AddAsync` 校验)。`ArchiveAsync` 只给 `resolved`/`dismissed` 写 `archived_at`,`QueryAsync` 默认排除归档行、`ReviewQuery.IncludeArchived=true` 才带上;`DeleteDraftsAsync` 只删 `draft`。按文件完成被拒时用 `OpenBlockingByFileAsync` / `OpenBlockingByStepAsync`（按文件与按步骤数未解决阻塞）点名,评审级那组的分组键是空路径;按文件完成复用 `review_marks` 的已看标记(面板文案「完成」),不另建文件级表。

按 session 归属:`ReviewStore.CopySessionAsync`(接管/分叉)把结论与评论、标记一起复制且只换 `session_id`(台账不复制),`DeleteSessionAsync`(移除会话)把它们与台账一起删掉。`review_comments`/`review_comment_resolve` 与评审面板都带 `WorkspacePath` 和 `ReviewQuery.SessionId`:同 worktree 的根会话与 Agent 会话互不可见、互不 resolve;跨会话交办用 `message_session`。不改表。

## 关键决策

**Git 走系统 `git` 命令行。** 用 `ProcessStartInfo.ArgumentList`(不 shell 拼接);防注入由类型化接口负责(R1),底层 `RunAsync` 不受限。子进程先移除继承的仓库定位/发现变量(`GIT_DIR`、`GIT_WORK_TREE`、`GIT_COMMON_DIR`、`GIT_INDEX_FILE`、`GIT_OBJECT_DIRECTORY`、`GIT_ALTERNATE_OBJECT_DIRECTORIES`、`GIT_NAMESPACE`、`GIT_PREFIX`、`GIT_CEILING_DIRECTORIES`、`GIT_DISCOVERY_ACROSS_FILESYSTEM`),再应用调用方显式覆盖,仓库发现只取决于工作目录(用户外层的发现边界因此不生效)。

**分支列表保留引用身份。** `GitBranch.Name` 是给界面显示的短名称，`RefName` 保留 `refs/heads/...` 或 `refs/remotes/...` 完整引用，`IsRemote` 标识远端跟踪分支；调用方不得按名称中的 `/` 猜测分支类型，比较时使用完整引用以区分同名本地/远端分支。

**远程操作失败不抛、推送永不裸 `--force`。** 远程/分支操作的预期失败(非快进、远端不存在、落后/冲突、认证、超时)以 `GitRemoteResult` 返回,仅取消抛 `OperationCanceledException`。推送只允许 `--force-with-lease`,lease 对着推送前刚读的 `ls-remote` tip;git 在“Everything up-to-date”时不校验 lease 直接退 0,故该短语触发 lease 的二次核对,空或过期的 lease 升级为非快进失败。merge/rebase/pull/continue 的冲突报告打印在 stdout 而非 stderr、分类器只扫 stderr,故失败时再查 `GetConflictStateAsync` 把结果升级为冲突;git 2.56 的 `(fetch first)` 与旧的 `(non-fast-forward)` 都识别。

**捕获字节级且诚实。** 输出按原始字节流读取(不按行重拼),保留 CRLF 与末尾无换行;超上限时结构化接口抛 `GitOutputTruncatedException`。统一 Diff 解析器校验 hunk 声明的行数与内容一致,损坏块标记而非猜测。stdout 保留**前缀**,stderr 保留**末尾**(超 64 KiB 上限也不丢,hook 的最终裁决);逐行回调 `OnStandardOutputLine`/`OnStandardErrorLine` 在两种方向下都照常触发。捕获缓冲(`GitCli`、`GhCli` 的 `PumpAsync`)随输出按需增长,不按上限预分配。

**路径身份与符号链接。** `WorkspacePaths.Normalize` 只做 `GetFullPath` 加去尾分隔符;`WorkspacePaths.Equals` 先比规范化串(Windows 不区分大小写、其余平台 Ordinal),不同时再解析两侧已存在组件的符号链接后比较。git 回报解析后的真实路径、调用方可以经符号链接传入路径,所以 `AddWorktreeAsync`/`AttachWorktreeAsync` 在路径拼写不同时仍返回带分支、带 HEAD 的真实 worktree,而不是空分支的占位对象。

**Worktree 安全。** 每会话一个 worktree:分支默认 `forge/<slug>`,也可显式命名(显式名不加后缀、不重名复用;目录 slug 取名字最后一段,目录冲突才加 `-2` 起的后缀;显式分支已存在抛 `GitException`、非法名抛 `ArgumentException`,失败不创建任何分支或目录);非强制删除的拒绝条件见 R5。会话结束后 worktree 保留,由用户手动清理。`WorktreeOptions.Layout` 默认 `NestedByRepository`;App 用 `SiblingOfRepository`(`<repoParent>/<repoName>.worktrees/<slug>`)。

**起点可选,新分支永不带上游。** `CreateAsync` 除默认从 HEAD 分叉外,还有带 `startPoint` 的重载:起点可以是本地分支、远程跟踪引用或任意 revision,先解析成它的提交再交给 `git worktree add -b`,所以从 `origin/main` 分叉也不会让新分支跟踪 `origin/main`;起点解析不出来抛 `GitException`。

**检出状态可读且不抛。** `GetHeadAsync` 回答“这个目录检出在哪”:`Branch`(有提交)、`UnbornBranch`(刚 `git init`、HEAD 指向的名字)、`Detached`、`NotRepository`。裸仓库按 `NotRepository` 回报(它没有工作树)。实现上先问 `rev-parse --show-toplevel`(一次调用同时排除非仓库与裸仓库),再 `symbolic-ref`/`rev-parse HEAD`;除取消除外一律返回枚举而不抛异常(R6)。

**Worktree 并发创建。** slug/分支/路径分配是检查后动作:进程内按规范化仓库根(OS 比较器)取引用计数门串行“列分支 → 挑后缀 → `worktree add -b`”,最后一个持有者/等待者释放时移除;跨进程冲突(`already exists`/`cannot lock ref` 或目标路径已存在)重读分支取下一后缀重试,上限 20,耗尽时抛带最后一次 git 失败详情的 `GitException`。

**按轮次改动。** `SnapshotTreeAsync` 把本 worktree 真实索引复制到 `<系统临时目录>/forge-snapshot-<pid>-<guid>.index`,以 `GIT_INDEX_FILE` + `GIT_OPTIONAL_LOCKS=0` 执行 `add --all` + `write-tree`,`finally` 删除副本:用户索引、HEAD、分支、refs、stash 不变,唯一副作用是未引用对象(gc 回收);同内容同哈希。文件名带进程号:`dotnet test` 并行跑多个测试程序集、共用同一个系统临时目录,按进程归属才能断言本进程无残留。本仓约 70 ms,一万文件约 80–120 ms。轮次改动 = 相邻两棵树的 diff(`GetTreeDiffAsync`/`GetTreeDiffTextAsync`/`GetTreeChangesAsync`)。每轮改动文件数**不入 `turn_metrics`**:树对树 diff 是权威,UI 按 `(session_id, turn)` join 懒算(git-only,General 会话无此读数,不落库不复制)。

**规格只读。** `SpecGraph` 只读索引(按文件大小 + 修改时间发现变化),不创建、不改写、不删除规格文件;规格由 Agent 经 `edit`/`write` 修改。索引范围是工作区根下的 `.md`,跳过规则与其他遍历**同一条**(见 `forge-io`):工作区自己的 `.gitignore` 加上`ToolOptions.IgnoredDirectories` 这份用户偏好(缺省含 `bin`/`obj`/`.forge`/`.forge-worktrees` 等);带 `ReparsePoint` 的目录与文件永不跟随,所以 `.forge/context/`(种了 `*` 的 `.gitignore`)里带 `id` frontmatter 的规格副本不会变成第二个节点。

**规格按需读取,不整份读。** `spec_get` 取 `id` 或 `path` 之一(两者都给或都不给即报错):

- `path`(绝对或相对工作区,越界报错)答复拥有它的规格,最近者在前,结果描述最近者,其余以 `outer_owners` 列出(id/title/path/rules,至多 8 个);无人拥有时返回非错误的说明文本。
- 拥有关系按整段路径前缀判定:规格的 `paths` 列表字段(工作区相对前缀,只做前缀,不支持通配)声明时用它,否则就是规格文件所在目录。排序为「最长前缀 → `parent` 树更深 → id `Ordinal`」。
- 默认返回大纲(`##` 及更深标题与各节行数,围栏代码块内的 `#` 不算标题),`section` 改为返回该节正文(含子节,标题不分大小写);没有该节时报错并列出全部节名。
- 有 `## Rules` 节(二级、名字不分大小写)时恒附其正文 `rules`;没有就不附,不退化成全文。
- 标题扫描在本模块自写:App 的 Markdown 解析器属于 `Forge.App`,本模块不能反向依赖。

**规格 frontmatter 往返无损。** 列表解析与序列化互逆(引号、逗号、转义);解析器不支持的语法保留 `RawText` 原样回写,不静默重写。

**AOT 兼容。** 工具 JSON 输出走反射无关的 `JsonPayload`;持久化的 `DiffAnchor` 走 `WorkspaceJsonContext` 源生成。五个主程序项目 `IsAotCompatible=true`,分析器 0 警告。

**`gh` 是一次性命令行,不是适配器。** 本模块只保留 `GhCli`(与 `GitCli` 同一套 `ArgumentList`/字节捕获/超时杀树纪律)与它的解析器 `GhParsers`/`GhJson`/`GhFailureClassifier`:每次调用起一个进程、参数逐个传入、JSON 经源生成上下文解析,不缓存、无会话状态。用它的是 App 侧四处:设置页问 `gh` 是否已安装并登录、项目树「配对远程仓库」建仓库、dock 的「打开 PR」建 PR、CI 修复链读 PR 与检查及失败作业日志。GitLab 的合并请求由 `GlabCli` 用同一套一次性纪律完成(`glab mr create`),只在 `glab` 回答得出来时 dock 才画那一行——Forge 不为第二个平台加适配层。**没有 `pr_*` 工具,也没有平台接口**:Agent 侧的 PR 工作(读 diff、看检查、回评审意见)由内置技能经 `bash` 调 `gh` 完成,Forge 不为它再包一层。

**PR 正文的计划按分组渲染。** `PrBodyRenderer.Render(planSummary, steps, groups)` 是纯函数:用户(Agent)写的 `## Summary/Changes/Testing` 正文照原样保留,其后追一个生成的 `## Plan`。计划按分组组织:每个**有步骤**的分组一个小节 `### <分组标题>`(组内步骤按 `TodoItem.Order` 从 1 编号),不属于任何分组(或 `GroupId` 指向已不存在的分组)的散项收进末尾的 `### Other steps`(重新从 1 编号,无散项时不出现);**空分组不出小节**——刚 promote 出来的分组本来就可能一条步骤都没有,裸 `###` 是噪音。每步仍展示标题、7 位提交 sha、summary 与 `Verification:`;未完成的状态标记为 `_(pending)_`/`_(in progress)_`/`_(paused)_`,done 不带标记。分组标题与步骤标题走 `OneLine` 压平换行(正文是 markdown,不许注入标题层级);标题与 id 都空时用 `Group` 兜底。正文的预填与「打开 PR」对话框用的是同一份文本:App 读一次计划摘要、一次条目与一次分组,再调 `Render`。

**生命周期用的 git 原语(`Git/GitCli.Lifecycle.cs`、`Worktrees/`)。**

- **可移除判定抽成两半。** `WorktreeManager.CheckRemovableAsync(path, baseBranch)` 是 `RemoveAsync` 的四条守卫抽出(行为不变),`baseBranch` 传分叉来源时以它判定未合入提交;`CheckCommitsAsync(repo, head, detached, baseBranch)` 是其中提交那一半(游离且无任何引用包含、未合入、无基准分支)改在仓库根目录用给定的 HEAD 跑,给 git 在 worktree 里跑不起来(`.git` 链接坏了)但 `git worktree list` 仍给出 HEAD 的情形用;未提交改动这样读不到,不报。
- **移除与回滚。** `RemoveAsync` 经守卫后用 `git worktree remove`(不删分支);App 层「移除工作区」另走回收站流程(先 `ITrashService` 移入回收站再 prune,见 forge-app),不经本方法;App 层要删分支时先经 `GitBranchNames.IsDefault` 与 `IsAncestorAsync` 判定(非默认分支、已合并),再调 `GitCli.DeleteBranchAsync(force: false)`。本模块自己的分支删除只有失败创建的回滚 `TryDeleteCreatedBranchAsync`:只删这次 `worktree add -b` 刚建出的分支(`WorktreeSession.CreatedBranch` 只在 `add -b` 成功后写入,手建或换名的会话一律拒绝),且分支仍停在 `BaseCommit` 才删,只用 `branch -d`,从不 `-D`;失败只记诊断不抛。
- **其余原语。** `MergeAsync(dir, rev, noFastForward)` 用 `--no-ff --no-edit`;`AbortMergeAsync`、`HasMergeInProgressAsync`/`HasRebaseInProgressAsync`(派生自各自 git dir 的 `MERGE_HEAD`/rebase 目录)、`ListCommitsAsync(range)`、`IsAncestorAsync`(`merge-base --is-ancestor`)、`RenameBranchAsync`(`branch -m`)、`GetUpstreamRemoteAsync`(只读 `branch.<n>.remote`,不联网)。`GitBranchNames.IsDefault(branch, defaultBranch)` 是“这是不是默认分支”的唯一定义(`GetDefaultBranchAsync` 答 `origin/main`,带远程前缀也是同一分支),树行的改名禁用与移除工作区的删分支守卫共用它。
- **稀疏检出。** `CreateAsync(..., sparse)` 走 `worktree add --no-checkout` → `sparse-checkout set --cone <dirs>` → `checkout`,失败时先非强制移除 worktree,再经 `TryDeleteCreatedBranchAsync` 回滚分支;不加 force 就清不掉的残留保留并在错误里写明(红线:不强删)。`GetSparseConfigAsync` 读源工作区配置供分叉复制,`ListTopLevelDirectoriesAsync` 列起点顶层目录;测试证明主检出不受影响。

**克隆带进度、取消不留半截。** `GitCli.CloneAsync`(`Git/GitCli.Clone.cs`)跑 `git clone --progress -- <url> <destination>`。

- **入参校验。** `url` 去首尾空白后**不得**以 `-` 开头(否则会被 git 当选项);`destination` 必须是绝对路径、不存在或为空目录(否则 `InvalidOperationException`,不交给 git 去失败),父目录不存在则创建。
- **进度。** 从 stderr 解析成 `GitCloneProgress(Phase, Percent, Detail)`:阶段是 `Connecting/Enumerating/Counting/Compressing/Receiving/Resolving/Updating`,`Percent` 是该阶段自身百分比,`Detail` 是速率/计数尾部(截 `MaxDetailCharacters`=120 字符)。`GitCloneProgress.TryParse` 是纯函数、可单测:`remote: ` 前缀、计数列的空白填充、`done.` 结尾、`Cloning into '…'…` 与不含百分比的阶段行都吃。同一阶段同一百分比只报一次、倒退被过滤;回调在 stderr 读取线程上跑,抛出的异常被吞掉。
- **`\r` 断行。** `git clone --progress` 用 `\r` 原地重写同一行(只在阶段结束才写 `\n`),只按 LF 断行会让一整个阶段的更新在末尾一次性到达,所以 `GitRunOptions.CarriageReturnEndsLine` 让 `RunAsync` 的逐行回调也按裸 CR 断行、并把 CRLF 当一个断行(跨 chunk 的 `\r`|`\n` 边界也要吞对):开关默认关,关着时行为与之前逐字节一致,`StreamLinesAsync`/`StreamRecordsAsync` 不受影响。
- **失败与清理。** 失败/超时抛 `GitException`(带 stderr 尾),取消杀进程树并抛 `OperationCanceledException`;两条路径都删除**本次调用创建**的目标目录,原本就存在的(调用方准备的空)目录保留但清空 git 写进去的东西(`GitCli.DeleteTreeQuietlyAsync(path, keepRoot)`,先清只读属性、短重试 5×100 ms,应用层 `git init` 失败的清理也走它),中断的克隆不留半截仓库,重试也不会被判“非空”。
- **安全边界。** 克隆进程带 `GIT_ALLOW_PROTOCOL=https:http:ssh:git:file`(`GitCli.AllowedCloneProtocols`,压过用户配置里任何 `protocol.*.allow`),`ext::`/`fd::`/其他远程助手一律由 git 自己拒绝;抛出的 `GitException` 的消息、`Arguments` 与 `StandardError` 都经 `GitCli.RedactCredentials` 去掉每个 `scheme://` 地址的 user-info,以 `-` 开头被拒时的消息同样脱敏。
- 本波不做浅克隆、不带子模块、不写 `--filter`——那是后续决定。

## 未决

- 索引刷新默认信任长度+mtime;外部工具保留时间戳的同长度修改需 `force` 刷新才可见(已提供强制刷新路径)。
