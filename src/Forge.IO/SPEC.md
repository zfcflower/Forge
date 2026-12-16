---
id: forge-io
type: module-design
title: Forge.IO
parent: forge-architecture
---

# Forge.IO

主程序的文件与进程底座,以及 Agent 的文件/搜索/shell 工具。只依赖 BCL 与 `Forge.Abstractions`(仅 `ITool` 契约;Abstractions 零依赖,无环),AOT 兼容、分析器 0 警告。所有“覆盖已有文件”的写入统一走这里。

## Rules

- **R1** 覆盖已有文件只经 `AtomicFile`(临时文件 → fsync → 改名);只读目标改名前拒绝,不重试。
- **R2** `AtomicJsonStore` 读到损坏内容抛 `InvalidDataException`。
- **R3** 写路径只经 `WorkspacePath.Resolve` 校验,解析链接后须落在工作区内(获准域外除外);`~` 展开为主目录(`~user` 报错);`read`/`ls`/`find`/`grep` 不设界。
- **R4** 可选字符串的空白等于省略;参数错误转 `IsError`,只有取消外抛。
- **R5** `edit` 只接受唯一匹配(或 `replaceAll`),失败时文件不变;`write`/`edit`/`append` 落盘就是给的字节,编码按原文件,不可表示字符报错。
- **R6** `write` 覆盖已存在文件前,本 Agent 须有与磁盘一致且**已读全**(分页覆盖到末行)的记录;内容哈希同仍算一致,只读一半拒绝覆盖。
- **R7** `delete`/`move` 永不作用于工作区根、主目录与 `.git`,获准域外同样。
- **R8** 进程参数永远是向量;内存只留头尾并把丢弃的字节数写成事实行 `[--- N bytes cut ---]`,有 scratch 且流超出答案时完整流写盘并给路径;超时与取消杀树。
- **R9** 读过的重定向流由调用方释放,不留管道句柄。
- **R10** 托管 grep 与 rg 后端命中集合相同。
- **R11** 同工作区非廉价命令串行。
- **R12** `shell` 只拒 Agent 缺写能力的命令。
- **R13** 泵的读异常不静默:哪一路读错就在该流的头行写明(`cut by a read error`),上限丢字节只写 `truncated`。
- **R14** `read` 的成功结果就是文件原文(CR 也算内容):不写行号与信息;超预算给 `[--- next: read {…} ---]` 续读,单行被截附 `line N truncated at col K`;`grep` 单行切 500 字符并给指针;`read`/`grep`/`find`/`ls` 压在同一预算内,`shell` 超预算转存 artifact。
- **R19** 带外元数据只经 `HarnessMarkers` 渲染成两种形状,正文逐字节不变(见 `forge-architecture`「带外标记」)。
- **R15** glob 只有一套:`GlobSet` 展开 `{a,b}`、`GlobMatcher` 逐段匹配;`find`/`grep` 收 `{a,b}`、点号名可搜;`GitIgnore` 把 `{` 当字符。
- **R16** `includeIgnored` 只关 `.gitignore` 与目录名列表;`.git` 与链接从不进入。
- **R18** 凡切开必可续读:`read`/`read_artifact` 的 `column`、`grep` 单行指针、`shell` 完整输出文件;没入口不切。
- **R17** `shell` 子进程的 `TMPDIR`/`TMP`/`TEMP` 指向本会话 scratch(释放时删除);五个写入点(含 `delete`)拒绝系统临时目录,`copy`/`move` 的源除外。

## 边界

- **路径**(`Paths/`):`WorkspacePath` 是工作区路径身份与包含检查的唯一实现,`Forge.Workspace` 的 `WorkspacePaths` 委托到这里;`PathGate` 串行同一路径的读-改-写。
- **文件**(`Files/`):`FileWalker`、`TextFileReader`(有界窗口读)、`LineEndings`(行尾归一,写入与匹配共用)、`TextFileWriter`(原子整写与追加)。
- **进程**(`Process/`):`ProcessRunner` 有界字节捕获的进程执行;`ShellResolver` 平台 shell 解析;`CommandLine` 引用感知切分与 direct/script 判定。
  - **实时输出尾部**:`ProcessRequest.OnOutput`(空则零开销)收到 stdout/stderr 按到达顺序合并后的最新尾部快照(≤ `OutputTailChars`,默认 16 KiB),至多每 `OutputInterval`(默认 250 ms)一次,间隔内的输出由一次性定时器补报;每路一个 UTF-8 `Decoder`;`ProcessOutputTail` 持锁调用监听者,快照因此严格有序、不并发,监听者须不阻塞、抛异常被吞;进程退出时未报的尾部丢弃(结果含全部输出)。
- **外部 Agent 委托**(`Antigravity/`):官方 `agy` CLI 的 ACP 客户端与 `antigravity` 工具;协议、审批桥、进程与会话生命周期、模型覆盖与额度读数见 `Antigravity/SPEC.md`(`forge-io-antigravity`)。协议形状内化自 CodeAlta(BSD-2),出处见 `THIRD_PARTY_NOTICES.md`。
- **搜索**(`Search/`):`GlobMatcher`、`GitIgnore`(完整 gitignore 语义)、`GrepEngine`(托管)、`RipgrepBackend`(可选加速)。
- **工具**(`Tools/`):十个 `ITool`、`FileTools` 聚合、`FileOps`(复制/删除的树遍历与路径规则)、`ToolOptions`、`ToolBase`。
- `AtomicFile`:无锁,可用于用户工作区文件。两组入口:整份写入 `WriteAllBytes`/`WriteAllBytesAsync`,以及只做发布的 `ReplaceFile`/`ReplaceFileAsync`(给已流式写好并落盘的临时文件);读取带 `FileShare.ReadWrite | Delete`。
- `AtomicJsonStore<T>` + `FileLock`:只给本程序自有、多进程共享的小状态文件(设置等);用户工作区文件不可加锁。审批记录改用 SQLite。
- **不管**:审批与权限交互(App/Core)、Git 与 PR(Workspace)、进程隔离与沙箱。`WorkspacePath` 也不是安全沙箱:能在工作区内建链接并抢在检查后替换的调用方仍可逃逸(TOCTOU)。

## 关键决策

### 原子写与跨进程状态文件

- **覆盖用改名覆盖,不用 `File.Replace`。** Windows 上 `File.Move(overwrite)` 在目标有任何打开句柄时被拒绝(访问被拒绝),`File.Replace` 写者不受阻但让读者约 12% 打开失败(文件名瞬时不存在)。前者读者零失败,故选前者并重试。
- **只重试确认的占用竞争:** Windows 上的 `UnauthorizedAccessException` 或共享/锁冲突类 `IOException`(HResult 低 16 位 32、33),且目标仍存在、不是目录、不带 `ReadOnly`。其余错误立即抛出。
- **确定性失败不重试:** 目标是 `ReadOnly` 文件、是目录、锁路径是目录或 `ReadOnly` 文件时,等待不会改变结果,立即原样抛出原异常,不消耗预算。
- **只读目标在改名前拒绝,不靠改名失败:** Unix 上目标目录可写时 `rename(2)` 能覆盖只读文件、并把权限换成临时文件的,所以发布前统一探测目标(判据见「发布、读取与锁的精确判定」),命中即抛 `UnauthorizedAccessException`(消息含路径),删临时文件,目标字节与属性原样保留;两个入口与两个异步变体共用同一段发布逻辑。
- **成功替换保留目标权限:** Unix 上发布前把目标的 `File.GetUnixFileMode` 设到临时文件,换名后权限(含可执行位)不变,而不是变成临时文件的 0644;非 Unix 跳过,设置失败忽略(权限不是发布的契约条件)。
- **重试节奏:** 先 `Thread.Yield()` 约 10 毫秒再 `Sleep(1)`,总预算默认 5 秒,可取消,耗尽重抛原始异常并清理临时文件;等待细节见「发布、读取与锁的精确判定」。
- **取消的响应上限:** 同步与异步的重试循环都在**每次尝试之前**检查令牌,等待本身可取消(同步 `WaitHandle.WaitOne(1)`,异步 `Task.Delay(1, token)`)⇒ 从取消到抛出的延迟上限是“**一次改名尝试 + 1 毫秒**”,异步再加一次续体调度(12 个竞争任务同进程时实测 ≤ 16 毫秒)。单次调用不担保:杀毒与慢盘能让一次 `File.Move` 或 `fsync` 停数百毫秒(托管 Windows runner 上实测过单次小文件写入 0.67 秒、整条写入 6.9 秒);创建/写入/`fsync` 临时文件本身不可取消,取消落在这段时在其后第一次令牌检查处抛出。
- **读者永不把瞬时缺失当作“无数据”。** 不存在时做有界复查,确认不存在才返回 null;损坏的 JSON 抛 `InvalidDataException`,绝不当作空状态(否则下一次更新会覆盖全部数据)。
- **已知局限:** 读者长时间持有句柄时重试无法保证写入成功,预算耗尽会明确失败而不是静默。

### 工具面

- **只给十个工具,名字对齐提示词。** `read`/`write`/`edit`/`ls`/`find`/`grep`/`copy`/`move`/`delete`/`shell` 的名字与 `Forge.Core.Prompts.BuiltInAgents` 的白名单逐字一致(各 Agent 的工具集见 forge-core),工具落地因此不用改提示词与白名单。`copy`/`move`/`delete` 是独立工具而非 `shell` 一行命令:进程启动比文件操作本身贵得多(同一批 600 个文件,进程 306 ms 对复制、112 ms 对删除;文件侧见「基准」),且工作区边界与 `PathGate` 看不到 shell 命令里的路径。
- **`repo_map` 在这十个之外,读-only、不进 `FileTools.All`。** 它回答“这个仓库长什么样”:一次 `FileWalker` 遍历产出目录骨架(每层标直属文件数)、构建入口(`*.slnx`/`*.sln`/`*.csproj`/`package.json` 一类的路径,只给路径不猜命令)与按扩展名的计数,忽略规则取自与 `find`/`grep` 同一条 `SearchFilter`,所以构建产物不算“项目的一部分”。不含 AGENTS.md 与 SPEC——前者在提示词里,后者有 `spec_*` 三个工具,再列一遍就是同一个事实的第二份。它**不在** `All` 里:那份列表是提示词白名单、`run_code` 直出面与已发布工具数组三方共用的十项契约,而地图是一次调用即终结的读,由 `AgentRuntimeServices.RepoMap` 单独接线。上限都写在 `RepoMapTool`:深度(默认 2,封顶 4)、骨架目录数、构建入口数、扩展名数与走查条目数,每处裁剪都写明略去了多少。裁剪分两种、说法相反:被目录数上限丢掉的条目,**调大 `depth` 不可能找回**(多出来的目录会被同一个上限再丢一次,模型只会爬到同一个裁剪),所以只说“narrow path”;被深度挡在下面的条目才说“调大 `depth`”,且已在封顶时不再提,那会让模型绕圈。
- **文件操作留在进程内。** 读、写、改、列、找、搜全部是原生实现,不搭 `cat`/`sed`/`find` 进程;只有真需要外部程序时才创建子进程,`grep` 的 ripgrep 后端只是可选加速。
- **常量 schema。** 每个工具的 `InputSchemaJson` 是 `const string`,参数由 `JsonDocument` 读取(无反射);两次请求字节相同,提示词缓存不被无意义地打散。
- **可选字符串的空白等于省略。** 可选参数按“空白 = 没给”读,取各自 schema 里写的默认值:`path`(`grep`/`ls`/`find`,经 `ToolJson.OptionalPath`)、`workdir`、`glob`、`pattern`、`git_diff` 的 `base`、`models` 的 `provider`。依据:模型常把未使用的可选字符串填成 `""`,当成输入错误会让三个只读遍历工具 100% 失败。`WorkspacePath.Resolve` 自己的空白守卫不动——它挡的是调用方漏传。
- **审批看副作用与边界。** `read`/`ls`/`find`/`grep` 是 `ReadOnly`(策略的只读规则放行),`write`/`edit`/`copy`/`move`/`delete` 是 `Write`,`shell` 声明 `Execute`、按调用判定(`IToolSideEffectResolver`):只读行是 `ReadOnly`,见下「`shell` 的只读行」。**四个只读工具没有工作区边界**(走 `ResolveReadable`,见「路径」),所以不实现 `IToolCallScope`;**文件五件与 `shell` 这六个写/执行工具实现 `IToolCallScope`**:域判定词汇 `CallScope`(在 `Forge.Abstractions`,与 Core、`Forge.Acp` 共用一份)只看参数的字面拼写(绝对路径落在工作区外、`~`/`~/`(展开到主目录后判)、`..` 逃逸、带 glob 的取第一个通配符前的目录、`shell` 另看 `workdir` 与命令里非开关的词),答 `OutsideWorkspace` 时策略出卡;它**不碰盘**,工作区内链接指向域外由执行时的包含性检查拒绝(错误,不是卡)。只有 `ToolContext.OutOfWorkspaceAllowed` 才把 `allowOutside` 传给 `WorkspacePath.Resolve`/`FileOps.ResolveTarget`/`ResolveEntry`/`PathPatterns.Expand`/`ShellTool` 的 `workdir`。**这一步的代价实测**(`tools/Forge.Bench` 的 `approval.scope.*`,i9-14900HX/Win11、Release、n=20):`approval.scope.write.1KiB` p50 0.001 ms / 352 B、`write.1MiB` 0.109 ms / 352 B(分配与 payload 无关)、`approval.scope.shell` 0.002 ms / 1,168 B;相对 1 MiB 原子写本身(见「基准」)约 3%,1 KiB 写可忽略。**十个工具都进 `run_code` 的脚本注册表**(放置见 forge-app SPEC);脚本内层调用的审批与直连同一份策略,整文件 `write` 的“先读再覆盖”检查用每 run 一份的读取账本(见 forge-host-client 与下「`write` 覆盖检查」)。用户在 `tools` 分区关掉某个工具后,脚本面也同步去掉它(`Tools.Names` 不列、调用按未知名拒绝)。运行一文件 C# 应用的边界见下「运行一文件 C# 应用按命令行判边界」。

### 读与写

- **`read` 返回文件原文,按行分页。** 成功结果里**没有行号、没有工具自己写的文件信息行(旧版首行 `path: N lines` / `path: lines A–B`)、没有额外装饰**:行按 `\n` 连接(CRLF 的 `\r` 留在各行末尾,原文不改写),模型看到的就是源码文本,复制回 `write` 不会带上行号槽。行窗口流式跳过与截取:读 100 行不会把 100 MiB 读进内存(本机实测分配 14–16 KB)。`offset` 是 1-based 首行,`limit` 是行数;越过末尾返回 `[--- the file ends before line N ---]`。单次返回上限是 `ToolOptions.ReadMaxChars`(由 `chatArtifactSpillChars` 写入,默认 32,000,4,000–256,000):整行放不下就停在下一行,尾部一行 `[--- next: read {"path":"…","offset":N} ---]`;首行本身超过上限时返回它的前缀,尾部写 `[--- next: read {"path":"…","offset":N,"column":K} · line N truncated at col K ---]`(K 为已返回的字符列)——指针指向**同一行的列**而不是下一行,否则压缩过的 js/json 只读得到开头;接着传 `column` 就从那里继续。**预算含它自己的指针**:内容上限是 `ReadMaxChars` 减去 256 字符的指针预留,所以一次读连同续读行仍在同一预算内——正好占满预算的那一页会被循环转存,把自限工具变成 artifact。`grep` 同理(`BoundedOutput.Join` 从预算里扣掉裁剪头与提示)。`ls`/`find`/`shell` 超过同一预算时由循环转存 artifact(头尾预览 + `read_artifact` 回读)。
- **`write` 覆盖检查。** 防的是 Agent 用过期的内容整体覆盖别人(其他 Agent、用户、命令)的改动,以及**只读了一页就整份替换**——后者更隐蔽:读了第 100–200 行,回写的文本只有那 101 行,其余各行无声消失。依据是调用方 Agent 的读取记录 `ToolContext.FileVersions`(见 forge-core;null 时不检查):`路径 → (长度, LastWriteTimeUtc, 已读行区间)`。规则:
  - `read` 在读**之前** stat,读完只记**答案真正交出的整行**(`firstLine … firstLine+shown-1`;被预算从中间截断的那一行不算——模型只拿到它的前缀,续读指针点名的是它的列,按列续读那一次(且那一列正是上次答案给出的续读列)才把它算进来);同时窗口跑到文件末尾、所有行都完整交出且没有截断行时 `ReachedEnd` 成立。区间累加合并,**从第 1 行起连续且到达末尾**才算“读全”。读的过程中被改则记下旧身份,之后的覆盖被拒,偏安全。
  - `write` 覆盖**已存在**的文件,在同一把 `PathGate` 租约内 stat,依次判:无记录 → “先 read”;身份(长度+mtime)不符 → “读过后被改过”;**记录未覆盖全文 → “was read only in part”**,文案以 `edit` 开头,后面是账本 `UnreadLines` 算出的补集,每段一个可照抄的 `next: read {"path":…,"offset":…,"limit":…}`(行号单位,因为 `read` 的唯一单位就是行)。新建文件不检查;写成功后整份已知。
  - `edit` 不检查(精确匹配本身是乐观并发),写后**仅当编辑前的磁盘状态与本 Agent 的记录一致**才推进身份,**不改变覆盖度**——它替换的是一段,其余各行仍是上次读到的那副样子。`append` 同 `edit`。
  - `copy` 的目标、`move` 的目标记“整份已知”(字节是本 Agent 给的);`move` 的源与 `delete` 的路径清掉记录——留着会让重建的同名文件被判“读过后被改过”。`shell` 的写入无法同步,靠身份比对兜住(它改了内容就拒;只 touch 不改内容仍会拒,这是写明的偏保守)。
- **内容哈希:写入者与校验者用同一个实现,只在身份已被动过时才读盘。** `TextFileReader` 边解码边对**原始字节**算 `XxHash64`,落进 `FileVersion.ContentHash`;`read` 交源文本,所以它交出的字节与磁盘上的字节可以直接比。整份读完才是全文件哈希(读不到 EOF 就记 0,不完整的哈希证明不了任何事)。`write` 只在**身份(长度+mtime)已经不同**时才读一遍盘算哈希比对(罕见路径,身份相同一次 I/O 不多花):相同则接受并刷新记录,不同仍是“读过后被改过”的拒绝。`edit`、`copy` 目标、`move` 目标与整份 `write` 写完之后都立刻按同一实现给新文件算一次哈希(`FileVersionCheck.Record`/`RecordWrite`),所以“自己写完、只有别人 touch 了一下”不会再被判脏;代价是每次成功写多读一遍自己刚写的文件,写本身受 fsync 支配,量级可忽略。`shell` 的写入仍然无法同步,只能靠身份比对兜住。**实测成本**(`tools/Forge.Bench` 的 `ledger.hash.*`,i9-14900HX/Win11、Release,两个对照在同一循环内交替测量):`ledger.hash.4KiB` 0.029 ms 对 0.022 ms(×1.32)、`ledger.hash.1MiB` 0.205 ms 对 0.102 ms(×2.00)——哈希是同一批字节上的第二遍,速度与磁盘交付相当,所以 1 MiB 上翻倍是它的真实价格而不是回归;验收阈值因此设在 3×,它拦的是“把文件读了两遍”这类真回归。

- **`copy`/`move`/`delete` 的契约。** 三者都是 `Write`、目标必须落在工作区内(沿用 `write` 的最深已存在祖先解析,末段是链接则跟随后再判界;被允许的域外调用除外,见「工具面」);**`copy` 的源例外**:读一律放开,边界只看 `to`(`move` 的源会被删,仍按写判)。目录树先整棵列完再复制,源是换名字的同一处也不会套娃。**三者要能完整替代 shell 的 `cp`/`mv`/`rm`**:`from`/`path` 收单个路径、glob 模式或它们的数组(`PathPatterns`:`* ? [..] ** {a,b}`;以点开头的名字只被同样以点开头的段匹配;`.git` 永不匹配也不进入;匹配到另一匹配之下的项被上层覆盖而去重;模式无匹配报错;不跟随链接,`copy` 不收链接、`move`/`delete` 收链接本身)。**`delete` 的模式默认遵守忽略规则**(`SearchFilter`:`.gitignore` 加目录名列表),`includeIgnored` 关掉它;同一次调用里**直接点名的路径永不过滤**(点名 `obj/x.dll` 就是有意删那个产物),`copy`/`move` 的模式不过滤——删除不可逆,搬走不是事故。

单个非模式源时 `to` 是**确切的新路径**,唯一例外是**源为文件而 `to` 是已存在的目录**——那就是拷/移进去(与 `cp`/`mv` 同);多个源、含模式、或 `to` 以 `/` 结尾时 `to` 也是**拷/移进去的目录**(各用自己的名字,重名报错),不必再补尾 `/`。目录源进已存在目录仍是“确切路径 + `overwrite` 合并”,不改语义。所有源与目标先全部校验、再动手(任一不合规整个调用不执行;闸按固定序一次取全)。缺的父目录自动建;目标已存在默认报错,`overwrite` 才替换文件/合并进目录(`move` 永不替换目录)。源的最后一段不跟随链接:`delete`/`move` 作用于链接本身,删链接不碰目标;`copy` 目录时跳过树里的链接与 `.git` 项并计数。工作区根与 `.git`(含其下)永不可作 `delete`/`move` 的目标,`.git` 这条对域外路径同样成立(按完整路径的每一段判定),`copy` 也不碰 `.git`;目录不能复制/移入自身。`delete` 非空目录必须 `recursive`,只读文件先去属性再删。路径闸只锁顶层路径(`move` 按固定序锁源与目标),不锁树内文件。文件数 ≥64 时用至多 `min(核数,8)` 线程并行复制/删除(目录先建好、最深目录最后删),失败取首个线程的原异常。
- **临时目录一律拒绝,写工具与 shell 都算。** 判定集中在 `TemporaryFolders.Swallows(path, workspaceRoot)`(目标在工作区内时不拦——自动化会话的工作区本身就可能落在临时根里)与 `TemporaryCommand.Names(command, workspaceRoot, tempVariablesInWorkspace)`;路径判定覆盖工作区外、落在 `Path.GetTempPath()`/`TMPDIR`/`TEMP`/`TMP`(POSIX 另加 `/tmp`、`/var/tmp`)之下的目标。每个根按**原始拼写**与 `WorkspacePath.ResolveRealPath` 解出的真实路径各记一份(macOS 的临时根经 `/var` → `/private/var` 链接后两者才会重合,而命令文本里是用户敲的原始拼写)。
  - **内置写工具**:`write`(解析路径之后、拿 `PathGate` 租约之前)、`edit`(解析之后)、`copy`/`move` 的**目标**、`delete` 的每个待删路径。五者返回同一段文案(`TemporaryRefusal.Text`):原因 + 该用 `.forge/context/_work/`、交付物放 `.forge/context/` + "路径就是用户点开的入口"。这类调用在**出卡之前**就被拒:五个写工具实现 `IToolCallRefusal`,循环在策略求值前先问一次(仅对已判为域外的调用),所以用户不会为一次注定失败的写点"同意"。插件/工作流的内层调用面(`SessionToolCallRouter`)**不做这次预检**:那里只有策略决定要不要出卡,拒绝仍发生在工具执行时——代价是多一次点击,不丢数据。**破坏的一侧同样算**:`delete` 删掉临时目录里的文件与写进去一样不可恢复;而 `copy` 源与 `move` 源照旧放行——那是把文件**取出来**,不是丢掉。
  - **`shell`**:命令文本里**点名**了临时路径就在启动前拒绝(只读行除外:读临时目录里的日志不会丢任何东西;`TemporaryCommand`:`/tmp`、`/var/tmp` 按路径分量边界匹配,`AppData/Local/Temp` 直接命中,其余临时根按分隔符归一后比对;**变量类**标记 `%TEMP%`/`%TMP%`/`%TMPDIR%`/`$TEMP`/`$TMP`/`$TMPDIR`/`${…}` 只在没有重定向时才拒——本会话的 scratch 存在时它们指向工作区内的目录,点名它们就是点名工作区路径)。扫描前先抹掉命令里出现的**本工作区根**,工作区自己在临时目录时不受影响;测试靠 `RecordingRunner` 断言“被拒的请求根本没启动”。
  - **规则是"点名临时路径",不是"写临时路径"**:区分读写要 shell 解析器,而漏判方向会留洞。代价是读临时路径同被拒(消息让重跑时换工作区路径)。
  - **够不到的地方,明写**:裸 `mktemp`、语言运行时自己的临时文件、命令里算出来的路径(`$(… | base64 -d)`)、工具自己展开的变量。
- **每个会话有自己的临时目录(`SessionScratch`)。** `<workspace>/.forge/context/_work/<sessionId>`(`WorkspaceLayout.SessionScratchPath`)是工作区里的“系统临时目录”:**惰性创建**——`SessionRuntime` 建宿主时不预建 `.forge/context/` 与该目录(纯只读会话不在仓库留任何 `.forge/` 目录),只在 `shell` 首次运行需要它时尽力创建(幂等、不抛,与 seed 同一语义,并在创建前先保证 `.forge/context/.gitignore` 写好 `*`),`shell` 把子进程的 `TMPDIR`/`TMP`/`TEMP` 都指向它(`ToolContext.ScratchDirectory`;null 的调用不重定向,环境其余部分不变),会话释放时尽力删掉整个目录(失败只记日志,留给 `Housekeeping`)。因此 `mktemp`、编译器、包管理器的临时文件落在工作区内:Agent 能读,`write`/`edit`/`delete` 本来全放行工作区路径,`TemporaryCommand` 也不再拦那三个变量,而 `/tmp`、`/var/tmp`、`AppData/Local/Temp` 这些**字面**路径照旧拒绝——拦截因此更严不更松。提示词 `# Artifacts` 段点名这个文件夹与那三个变量(改它 = 全会话前缀缓存失效一次)。已接受的风险:第三方工具可能在那里写几个 GB,不做配额,靠会话释放与 `Housekeeping` 兜底——后者每日删除“名字是会话 id、对应会话及其祖先都已不打开、且超过 `ScratchMinAge`”的目录,`_work/` 下其他文件夹不动。
- **工作区产物目录的 seed(`WorkspaceSeed`)。** `EnsureContextIgnore(root)` 建 `.forge/context/` 并在 `.forge/context/.gitignore` 写 `*`,整棵子树不进 git 且不碰仓库自己的 `.gitignore`;`write`/`copy`/`move` 首次落入 `.forge/context/`、`AttachmentFiles` 落盘附件与 `SessionScratch.Ensure` 都会按需调用它,不预先铺空目录。`EnsureArtifacts(root)` 另建 `reports/`、`mockups/`、`data/`、`attachments/`、`_work/`。两者幂等且尽力而为:已存在的 `.gitignore` 不重写;`.forge/context` 被文件占位、目录只读或写入被拒时返回 false 而不抛——会话不因一个可有可无的目录失败,真正需要它的那次写入自己会报错。目录名与 `WorkspaceLayout` 同源,提示词 `# Artifacts` 段插的也是它。

- **编码策略明确。** 支持 UTF-8(可选 BOM)、UTF-16LE/BE(靠 BOM 识别)、GBK(936)、Windows-1252(1252)。嗅探 BOM;BOM 为无时样本依次试严格 UTF-8、GBK、Windows-1252,第一个解得通的胜出(同一串字节两者都解得通时按 GBK——中文优先;纯 ASCII 样本不决定编码)。二进制判据:样本含 `0x00`,或严格 UTF-8 失败且样本含 `\t` `\n` `\f` `\r` 之外的 C0 控制字节 ⇒ 报错(带字节数),不返回乱码。**解码全程严格**:窗口交出的每一行与 `edit` 读的整份内容都必须合法,失败即非文本报错(绝不产出 U+FFFD);只有被字节预算切断的窗口尾允许丢弃不完整字符。检测样本:窗口读取前 8 KiB 探针(探针纯 ASCII 且窗口字节在 UTF-8 下解不开时改由窗口字节判定);`edit` 用整份内容;`ProbeFormatAsync` 只探前 8 KiB(纯 ASCII 的头部按 UTF-8 写回)。
- **`edit` 要求唯一匹配。** 0 次出现、多于 1 次又没给 `replaceAll` 都返回错误,并给出文件行数与前两处行号:猜一处是最坏的结果。0 命中时另附诊断,最多两行:payload 自带 `\r`/`\n` 这两个转义序列时只报这一句(整份 payload 因此错位,位置对齐无从谈起);否则点名 **payload 的第几行**(`oldString line k of n`)对 **文件的第几行**,按“改动最小”的顺序取一条:**只差 Unicode 归一化(NFC/NFD)**的行(一侧是预组合字符、另一侧是它的基字母加组合记号,其余文本相同:给出两侧首个差异码位与该处的组合记号,并写明匹配是精确匹配、要抄文件的字符;该文件行同样必须在文件里唯一。宿主跑在 invariant globalization 下,`string.Normalize` 是空操作,所以按这条结构识别、不计算合成形式)、文件里根本没有的行(与**文件只持有一次**的最像文件行及首个分歧字符,文件在该行之后还有内容时改说续尾)、**去空白后完全相同而缩进不同**的行(明说缩进差 `file: 1 tab(s), oldString: 4 space(s)`——比较本身跑在 trim 过的文本上,不说这一句就只剩“整行相符”这个误导性提示)、整行单独存在于文件的行(差在周围各行)。**在文件里出现多次的通用行(如 `/// <summary>`)不得当作证据**——它证明不了周围任何事:payload 侧与文件侧同此,缩进差与“整行单独存在”都要求该行在文件里只出现一次,最像的文件行也只在唯一时被点名。诊断之后另起一行 `next: read` 圈住该文件行(`offset`/`limit`):指出位置却不给取回入口,等于再猜一次。匹配在归一 LF 之后做(见下行尾契约)。读-改-写整段持同一把 `PathGate` 租约,写回走 `AtomicFile`。
- **读的是源文本,写的是给的字节。** `read` 交给模型的是文件自己的字节:CRLF 的 `\r` 是内容,不删、不换行尾(裸 `\r` 同样保留);`write` 整写把 `content` 原样落盘,`append` 原样追加,`edit` 只替换命中的那一段——命中之前与之后的字节逐字节不变,`newString` 原样插入。BOM(`0xEF 0xBB 0xBF`)仍按编码标记处理:读时剥掉;整写与追加按原文件编码写回(UTF-8 按原 BOM、UTF-16LE/BE 必写 BOM、GBK 与 Windows-1252 无 BOM,新文件仍是 UTF-8 无 BOM),该编码存不下的字符(含孤立 UTF-16 代理项)报错、文件不变,不回退成 `?` 或 U+FFFD。**匹配**可以在 LF 视图上做(`LineEndings.Normalize` 把正文与 `oldString` 的 `\r`、裸 `\r` 归一成 `\n` 再找),但替换按 `LineEndings.MapToOriginal` 把命中区间映回原文再拼接——否则一次编辑会把别的仓库的 CRLF 整份洗成 LF,而 FORGE 自己的 LF 规矩只适用于 FORGE 这个仓库,不是用来改写用户项目的。取舍写明:`read` 不再提供"干净的 LF 视图",所以模型必须按文件真实的行尾理解文本;反过来 `edit` 对 `oldString` 的两种拼写都宽容(都在归一空间里找)。已接受边界:不读 `.gitattributes`/`.editorconfig`;CR-only(旧 Mac)文件上 `edit` 报的行号与行数按 `\r` 切分计数,整个 CR-only 文件算 1 行(`read` 同样)。

### 遍历、忽略与搜索

- **遍历不递归、不 LINQ、不整树收集。** `FileWalker` 是显式栈 DFS,只分类当前一层(类型与链接位直接取自枚举数据,不多 stat),目录项先于文件项,永不进入 `.git`,单个目录的权限错误跳过而不是让整次遍历失败。
- **不跟随链接。** 目录链接会被列出但不进入,文件链接带着 `IsLink` 上报;`find`/`grep` 跳过 `IsLink` 项,`ls` 用 `l <path>` 单列一指。依据:ripgrep 默认也不跟随链接(两后端才能给同一集合),检入仓库的链接也不该让 `grep` 读到工作区外。
- **忽略规则是完整的 gitignore 语义:** `#` 注释、`\` 转义、被转义的行尾空格、`!` 否定、前导 `/` 锚定、含 `/` 的模式相对其 `.gitignore` 所在目录、目录结尾 `/`、`**`;根 `.git/info/exclude` 参与。被忽略的目录不进入,因此目录内的 `!` 无法重新包含——与 git 一致。
- **点号名字按消费者分流。** `.github`、`.editorconfig` 必须搜得到,所以搜索(`find`/`grep`)的 glob 把前导点当普通字符,也不套用 rg 的“跳过隐藏项”默认。路径展开(`copy`/`move`/`delete` 的模式)按 shell 规则:**一个不以 `.` 开头的段永远不匹配以 `.` 开头的名字**,逐段判定而不是“模式里有一段以点开头就全放开”;`**` 同样不带点,跨不过隐藏目录,所以 `*` 跳过 `.env` 而 `.*` 能找到它。
- **一条规则给整个产品,`grep`/`find` 与规格扫描同一个过滤器。** `SearchFilter` = `.gitignore` 加目录名列表 `ToolOptions.IgnoredDirectories`(设置页可编辑,默认 `bin`、`obj`、`.vs`、`node_modules`、`target`、`.gradle`、`.venv`、`__pycache__` 等,含 `.forge` 与 `.forge-worktrees`,不含 `build`/`dist`/`out`);`grep`、`find`、ripgrep、工作树事件、`FileIndex` 与 `forge-workspace` 的规格扫描都走它,“什么不算项目的一部分”只有一处定义。只过滤起点之下的条目:搜 `src` 剪掉 `src/**/obj`,而直接点名已忽略文件、已忽略目录或其下任意路径(含整目录忽略如 `.gitignore` 写 `*`/`**/*` 的 `.forge/context/` 或无关联 `!other` 并存的 `dir/**`)时,通过 `SearchFilter.ForSearch` 只放行命中起点自身或祖先的规则,起点**之下**更深层的 `IgnoredDirectories` 与子级 `.gitignore` 规则仍照常剪除(仍始终跳过 `.git` 与符号链接);名字不区分大小写,空列表不剪。`ls` 用同一条规则但**只作标记、不剪除**:只列第一层(走更深是 `find` 的职责),被忽略的条目照常列出、答案末尾一条 `[--- N ignored entries: … ---]` 点名,`includeIgnored` 连这条标记也去掉——列目录仍要回答“这里有什么”,剪枝只发生在 `find`/`grep`。`find`/`grep` 的 `includeIgnored` 是唯一显式绕过:`SearchFilter.ForSearch(…, includeIgnored: true)` 在这次调用里既不读 `.gitignore` 也不套目录名列表(rg 就不再收 `--glob !<name>/`),`.git` 与符号链接照旧跳过——所以“这次连 node_modules 一起搜”有了干净的表达,不用点名起点去撞规则。
- **一套 glob 方言。** `GlobSet` 管 `{a,b}`:编译期展开成若干模式、任一匹配即匹配(嵌套组也展开;无逗号或未闭合的 `{` 保持字面量),`GlobMatcher` 管词法(`*` `?` `[..]` `**` `\`)。`find`/`grep` 编译 `GlobSet`(花括号开、点号名字可搜),`copy`/`move`/`delete` 的模式用同一引擎但走上面那条 shell 点号规则,`GitIgnore` 用**不展开花括号**的方言(git 本来不支持 `{a,b}`,字面量 `{` 因此仍是文件名的一部分)。路径展开留下的只是它自己的事:从模式第一个通配符前的目录起走、跳过 `.git`、匹配到另一匹配之下的项去重、模式无匹配报错。后果写明:含 `{` 的路径从“字面量”变成“模式”,`find '*.{cs,ts}'` 至此与 `copy '*.{cs,ts}'` 同义。
- **两个搜索后端必须给同一集合。** 托管后端是默认实现;`RipgrepPath` 非空时用 rg,并以 `--no-ignore-vcs --no-ignore-parent --no-ignore-global --no-ignore-dot --no-ignore-exclude --hidden` 关掉它自己的忽略判断,每条结果再经**同一个** `SearchFilter`(含祖先语义)过滤,rg 另收 `--glob !<name>/` 让它自己不扫这些目录。等价性由 fixture 仓库的 parity 测试固定(本机 rg 15.2.0,含“NUL 在探针窗之外”的二进制用例)。托管后端到达 `limit` 后**不停止**,继续只计数不存行,`GrepResult.TotalMatches` 是真实命中行数(代价:截断的查询也要扫完全部文件;本仓库 1306 个文件实测约 15 ms);rg 后端在 `limit` 处停止,`TotalMatches` 为 null,输出写“至少 limit+1”。大小写敏感、无上下文行的字面量在 UTF-8 字节上整缓冲区向量化搜索,只解码命中的行,结果与逐行字符串路径逐条相等。已知不等价:rg 的 globset 不支持 `[!...]` 取反字符类;`limit` 的截断位置两后端不同(集合一致、顺序不保证);`FilesSkippedTooLarge` 在 rg 侧拿不到时保持 0;`FilesSkippedBinary` 在 rg 侧只统计“NUL 之前产生过输出”的二进制文件,数字因此偏小。

- **`grep` 空结果要能判定。** 无命中时输出固定为 `no matches` + `scanned N file(s)`(0 个时改写成“路径空或全被 .gitignore 排除,用 ls 核对”)、`regex` 未开而 pattern 带正则语法时的一行提示(保守判定:`|`、首 `^`/尾 `$`、`(?`、`.*`、`[^`、`\s`/`\d`/`\w`/`\b`/`\\` 这类只有正则才这么读的转义;单独的 `.` `*` `+` `[` 不触发),以及 pattern 含**大写字母**且 `caseSensitive` 为 true 时的一句口径提示。命中结果不加这些行。`FilesScanned` 是后端各自的读数(托管侧是打开的字节流数,rg 侧取 `stats.searches`),**不承诺两侧相等**;承诺相等的是命中集合。
- **`find`/`ls` 的空结果与截断同样要能判定。** `find` 的否定结果带走过的条目数:一个都没走到时写 `no entries: the directory is empty or excluded by .gitignore — verify with ls`,走了 N 个但 glob 不匹配时写 `no entry matched '<glob>' (walked N entries)`;两个工具被条目护栏截断时写 `showing N of M entries` 加各自的收窄提示(`narrow path`/`narrow glob`),**不写 `raise limit`**——这两个工具都没有 `limit` 参数可调。裸 `(empty)` 分不清“glob 没匹配”和“目录被剪空”。
- **命中行按路径与行号排序输出。** 后端并发跑文件,`GrepResult.Lines` 仍是完成顺序(内存不变),但 `grep` 拼装文本时按 `path`(平台比较)+ 行号排一次。未排序时模型看不出哪个文件里有什么,于是又发一次 grep。排序让一次调用就能从上往下读,两后端的输出顺序也因此一致。
- **`grep` 的整形参数。** `filesOnly` 只要文件名单(`<path>: N matching lines`,无行文本);`totalChars` 是整份答案的预算,裁剪顺序**按文件行数从多到少**,密集文件吃不掉全部预算,自报 `… (totalChars=N: K more line(s) left out; raise totalChars or narrow with glob)`。`filesOnly` 也受 `totalChars` 限制并自报未列出的文件数。**没有按文件封顶的参数**:那只手写版本与“从最密的文件先裁”是同一条规则,两个旋钮会给出互相打架的结果。未给整形参数时输出与不带整形参数时逐字节相同。
- **列表类工具按字符收口(`find`/`ls`)。** 回答长度只由 `totalChars` 决定(默认与上限都是会话内联预算):在行边界停,末行写 `[--- truncated · showing N of M entries · totalChars=… reached · … ---]`。理由是同一预算下条数与字符不成比例:实测 32k 预算里,200 条在短路径树上只用 21%、在长路径树(平均 93 字符/行)上已 42%;抬到 700 条,短树撑满 93%、长树直接溢出。`ls` 先排序再按预算裁、**只列一层**(列更深是 `find` 的职责,两个工具不做同一件事),`find` 保持走查顺序。两者因此**不再靠循环转存**——它们按定义不会超过预算。
- **`grep` 的单行也有上限,且切开后可续读。** 一行超过 `ToolOptions.MaxGrepLineChars`(500 字符)时只留前缀,答案尾部给一条续读事实 `[--- line <path>:<line> cut at 500 chars · N more chars not shown · next: read {"path":…,"offset":<line>,"column":500} ---]`。没有这条时一行 2 MB 的 minified 文件命中会让整行无法入预算,答案只剩“0 行可见”;有了它,“单行超长”与“答案超预算”是两件事。指针指向第一个被切的行,一行一次就够——后续被切的行仍从各自的前缀可见。**切口与 `column` 同单位(码点)**:按 UTF-16 下标切会切开代理对,且指针在含 emoji/基本平面外字符的行上会指向错误位置。
- **数值参数两种策略,取舍标准是“越界是不是把请求变成了另一个请求”。** 低于语义下界的值(从第 0 行开始读、负数条数、`timeoutSeconds` 为 0、非整数)是调用错误,报错并写明收到的值与下界;从下界往上,**上界一律是预算**——夹到边界并在结果里写明实际生效值,一句话模板(`Forge.Abstractions.ToolNumber.Capped`:`limit 50000 requested, capped at 20000`)用于 `read`/`grep`/`read_artifact`/`git_log`/`search_session`/`mcp_tool_search`/`web_search` 的 `limit`,以及 `grep` 的 `context`/`totalChars`、`find` 的 `depth`、`shell` 的 `timeoutSeconds`;`grep` 的 `context` 在模板后追加 `· use read for more context`,且其 schema 的 `context` 属性带 `"maximum":5`(写死的上限公开给模型,不靠它自己记住描述里的 `max 5`)。**下界一侧同理**:`totalChars` 低于 1000 时抬到 1000 并写 `totalChars 500 requested · raised to 1000`——拒绝一个工具自己就能抬高的值只花掉模型一个回合(`ToolNumber.Bounded`,与 `Capped` 同一句话的镜像,两端一起判定)。理由:报错只省下工具的实现,却花掉模型一个回合;而“把 2000 当 1000 用会让它以为这就是全部命中”这个担心由那句声明解决——声明说的正是真实生效值,不声明才是欺骗。**两处例外写明,不是遗漏**:`read` 的声明只出现在它本来就会有的续读指针里(成功结果就是文件原文,不能加行,见 R14),上限没有切到内容时没有声明;`run_code` 的预算跨进程边界,只在脚本真的被它停住时由超时消息点名请求值与生效值(host 那一层不知道模型原本要多久)。
- **二进制口径两边一致。** 第一个 NUL 落在**前 8 KiB**内的文件整体跳过(不产生任何命中);NUL 在探针之外时,只保留 NUL **之前**的命中并停在那儿(托管引擎把扫描截在 NUL,rg 在 `end.binary_offset` 处停止,并丢弃 `absolute_offset >= binary_offset` 的条目)。两种情形都计入 `FilesSkippedBinary`;没有这条,同一查询换后端就会给出不同结果。
- **rg 只是加速,失败就退回。** 未配置、启动失败、退出码 ≥2、输出超过采集上限而没到 `limit`,都回退托管实现并在结果尾部写出原因:宁可慢,也不给模型半截结果。退出码 1 是“没有匹配”,不是错误。
- **并发有界。** 托管 grep 用容量 2×并发 的有界 Channel,消费者固定 `clamp(SearchConcurrency, 1, 8)`;字面量用 `MemoryExtensions.IndexOf`,正则用 `CultureInvariant` + 2 秒 `MatchTimeout`(超时的文件丢弃并列入跳过表),不为每个文件创建 Task。

### 进程执行

- **参数永远是向量。** `ArgumentList`,绝不 `string.Join` 拼命令行。
- **Direct 优先。** `CommandLine.TryParseSimple` 引用感知切分,只要出现 `| & ; < > ( ) $ ` * ? [ ] { } ~ # !`、换行、前导 `VAR=` 或未闭合引号就走脚本模式;否则直接启动 `argv[0]`(PATH 交给 OS);OS 起不来它(`NotStarted`:shell 内建如 `echo`/`true`/`dir`,或只有 shell 认的垫片如 `npm.cmd`)时改走脚本模式重跑一次——direct 行没有 shell 语法,shell 对它的解读与切分一致,且什么都没运行过。`\` 算转义,否则 Windows 上 `dotnet build src\a.csproj` 会被误判。误判成脚本只是慢一点,误判成 direct 才是错的。
- **输出按字节有上限,且上限内继续读。** 每流独立上限(默认 512 KiB);达到上限后继续读取并**丢弃**,否则子进程会因管道写满而永久阻塞。结束只解码一次(UTF-8,剥 BOM),截断位与真实字节数一起回报。**完整流在超出答案内联上限后才旁路写盘**:`ProcessRequest.FullOutputDirectory` 非空且该流确实长过答案携带量时,才写一份 `stdout.log`/`stderr.log`(每流 64 MiB 上限,超限或写失败时文件自称 partial),`shell` 只为“答案里不完整”的流写一条 `[--- full output: <工作区相对路径> ---]` 事实——一次短命令不留文件、也不指路,因为在答案里已有全部字节时那行只指向自身副本。进不写盘由调用方决定:非工作区会话没有 scratch,照旧只在内存里。
- **泵读到异常不当作 EOF。** 管道被子进程的孙进程吊住后被杀、句柄被提前关掉时,`ReadAsync` 抛出的 `IOException`/`ObjectDisposedException` 若当成 EOF,半截输出看起来就和完整输出一样。泵因此回报它是怎么结束的(`PumpEnd`):只有 `ReadError` 让 `ProcessResult.StdoutIncomplete`/`StderrIncomplete` 为真,`shell` 在对应的 `[--- stdout … ---]` 头上写 `cut by a read error`。取消导致的结束是 `Stopped`;被放弃的泵(宽限期用尽)不读结论。
- **输出解码:按证据判段,少数坏字节不推翻整段。** 跨平台工具写 UTF-8,Windows 原生控制台程序写 OEM 代码页(中文系统 936),固定按 UTF-8 解码会乱码。`ProcessTextDecoding` 的判据是**这一段里非 ASCII 字节有多少不是合法 UTF-8**:多数才整段按 OEM,否则按 UTF-8(坏字节是 U+FFFD)。按「有没有非法字节」判会让 4 个坏字节把一份 99% 合法的 UTF-8 日志全变成错字(实测 `dotnet test … | Select-Object -Last 15`)。最终捕获按行判:同一段里 OEM 行与 UTF-8 行各按各的字节解码,一行不决定另一行;实时尾部按到达块判,两者共用同一判定函数。截断造成的半个字符是切点不是损坏(`cutAtTail`/`cutAtStart`)。非 Windows 无备用代码页,非法字节一律 U+FFFD。
- **`pwsh` 脚本模式按 UTF-8 编解码。** PowerShell 用 `[Console]::OutputEncoding`(控制台的 OEM 代码页)解码原生命令输出、再按同一编码写回,UTF-8 工具的输出因此只在这一对字节恰好构成合法 OEM 字节对时原样存活。`ShellResolver.ArgumentsForScript` 因此在用户命令前注入 `[Console]::OutputEncoding` = UTF-8。**首语句只能在最前面时就不注入、原文照跑**(注入只值在这个前提下):`param` 块(`param` 与 `(` 分行也算)、`using `、`param` 块前的特性列表,以及任何以 `[` 或 `<#` 开头的首语句——块注释后面那句仍必须是首语句,而把真正的特性列表与以类型加速器开头的普通语句分开要写一个解析器,不值得。代价写明:这类命令仍走 PowerShell 的 OEM 往返,UTF-8 输出的零星字节损坏照旧(上面那条规则保证它不再整段乱码)。`ShellResolver` 逐行跳过空行与普通 `#` 注释后判定。代价写明:GBK 原生工具(`ipconfig` 等)在管道里与 cmdlet 混用时其输出由 PowerShell 按 UTF-8 解码,显示为 U+FFFD;不经管道仍原样透传,由上面的解码规则处理。`ShellPolicy`、`ShellReach` 仍按模型给的原文分析,注入不进审批与只读判定,`shell` 回显的 `[--- command: <原文> ---]` 事实也是原文。
- **读过的重定向流由调用方释放，不交给 `Process`。** 这对仓内每个启动子进程并读其输出的地方都成立(`ProcessRunner`、`GitCli`、`GhCli`、LSP/MCP/Extension Host 宿主等)。`Process.Dispose` 只关闭从未被访问或处于事件读取模式的输出流；而 .NET 11 在 Windows 上把 `StandardOutput`/`StandardError` 建成重叠 I/O 管道，读过的句柄被缓存的 overlapped 状态以强 GC 句柄钉住、永不终结,不显式释放就每次运行泄漏两个管道句柄(实测一次工作会话累计数千)。回归由 `tests/Forge.App.Tests/ProcessPipeHandleTests.cs` 守。
- **stdin 重定向后立即关闭。** 等输入的命令应当立刻拿到 EOF 并退出,而不是挂到超时(这是 Agent 的非交互调用该有的样子)。
- **超时与取消杀整棵树。** `Kill(entireProcessTree: true)` → 有界等待退出(10 s)→ 有界等待泵(3 s,再 1 s 取消读)。取消在清理完成后抛 `OperationCanceledException`;超时返回 `TimedOut` 并带回已捕获输出。进程树清理不是沙箱:后代自己 `setsid` 就能脱离。
- **退出经句柄等待观察,信号随结果回报。** 等待用 `Process.SafeHandle.WaitForExitAsync` 而非 `Process.WaitForExitAsync`:只有 `ProcessExitStatus` 能区分“被信号杀死”和“自己退出成 137”。`ProcessResult.Signal` 只在操作系统报告时非空:Windows 永不报告,`PosixSignal` 也只覆盖它列出的那 11 个信号,**崩溃信号(SIGSEGV/SIGABRT/SIGBUS)无法命名**,那类死亡仍只有 128+信号 的退出码。`shell` 的退出行只在 `Signal` 非空时补写信号名。
- **PATH 查找是公共设施。** `ShellResolver.FindExecutable(name)` 按 `PATHEXT` 在当前进程 PATH 上解析可执行文件(裸名字才查 PATH),启动自检用它找 `dotnet`/`pwsh`/`gh`;读的是**本进程** PATH,调用方前插目录后立即生效。
- **启动失败是结果不是异常。** `ProcessEndReason.NotStarted`(退出码 `ProcessRunner.StartFailedExitCode`)加 stderr 里的原因——用结束原因而非退出码判定,真实退出成 -1 的进程不会被当作没启动,由 `shell` 呈现为错误结果:模型该看到“没能启动”,而不是一次循环中断。
- **`shell` 的描述写明该优先用哪个工具与谁解析命令串。** 工具描述用一行列出与内置工具重叠的命令该换成哪个工具、为什么(输出有界;读取记录与审查闸门只认工具调用),并写明这些命令照样能跑、只读行与其余行各怎么审批——引导写在动手之前,不靠撞上拒绝才知道(拒绝口径在生产库里撞了 19 次)。首句后**按当前平台**写一段方言(`ShellTool.Dialect`):Windows 上是 PowerShell 7(缺它时 `cmd.exe`)并点名 POSIX 写法(`export`/`ls -la`/`$VAR`/`/bin/sh` 路径)在这里不成立,Unix 上是 bash(缺它时 `sh`)并点名 PowerShell 写法不成立,同时说明结果里的 `[--- mode: … ---]` 事实才是这次实际解析命令的那一个;方言跨会话不变,所以描述字节稳定、不破前缀缓存。并要求多行或带嵌套引号的命令先 `write` 成文件再跑,方言不等到执行结果才知道。另写一句:空的那一路输出是答案而不是丢失(exit 0 且 `[--- stdout · 0 bytes ---]` 下什么都没有 = 程序什么都没打印,干净树上 `git status --porcelain` 就是空的),只有没能启动才是错误结果。
- **`shell` 只拒绝缺失的写能力,重复只引导(`ShellPolicy`)。** 审批原则见 forge-app「全局档位与调用边界」:读一律放开,网络不限制,写在工作区内放开、本机上工作区外的路径出卡,`All` 档全放行。这一层因此只拒绝两种:调用者**不持有对应写工具**的写(shell 不是后门),以及带着裸命令所没有的安全语义的 git 改动(见下)。与持有的工具重复的命令照常运行,结果在 `mode` 事实后附一条 `[--- note: … ---]` 事实点名该优先用的工具——引导不花回合,拒绝花一个回合。边界由下面的只读判定与 `IToolCallScope` 的域外扫描守。
  - 读与搜(`cat/head/tail`、`ls/dir`、`find`、`grep/rg/findstr` 及 PowerShell 同义命令)对应 `read/ls/find/grep`:从不拒绝,持有工具时附提示(递归列目录的 `Get-ChildItem -Recurse`/`ls -R`/`dir /s` 指向 `find` 而非 `ls`;混合了非管道壳命令的复合语句不因其中一条 `read` 读命令发单工具替代提示)。写(`tee`/`Tee-Object`/`Set-Content`/`Add-Content`/`Out-File`、`sed -i`)对应 `write/edit`:不持有时拒绝,持有时附提示(`>` 重定向不在此列,见下「护栏不是沙箱」)。复制/移动/删除(`cp`/`mv`/`rm`、`Copy-Item`/`Move-Item`/`Remove-Item` 及 cmd 同义命令)对应 `copy/move/delete`:从不拒绝,持有工具且路径是工作区内字面路径时附提示(`$VAR`/命令替换、由管道供数、路径在工作区外时不算重复)。
  - **只过滤管道输入、不带文件操作数、不递归**的 `grep/head/tail/findstr/Select-String`(如 `dotnet build | grep error`)不是文件操作,放行——文件工具看不到进程输出。
 - 网络(`curl/wget/Invoke-WebRequest`、`ssh`/`scp` 等):**网络范围不限制**——收与发都不拒绝、不出卡,持有 `web_fetch` 时对本机以外的取数附提示(目标全是回环地址时不提示,测自己起的服务)。命令里点名的本机路径照常按工作区边界判定。
  - `git`:**只认 git 自带的子命令**(`KnownGit`,加 `lfs`),别的一律拒绝——那是别名或扩展,它代表什么这里不知道:`git -c alias.p=push p`、`git config alias.sw switch` 后的 `git sw`、`--config-env x=…` 被当成子命令,都曾能绕过下面的 `git_sync`/`git_branch` 接管;git 不允许别名遮蔽内置命令,所以认得的名字就是它说的那条命令。子命令前的全局选项只认一张表(`-C`/`-c`/`--git-dir`/`--work-tree`/`--namespace` 与无值开关),其余拒绝——`--attr-source HEAD push` 会让真正的命令被读成取值,`--exec-path=dir`/`--config-env` 改变 git 运行什么。**读 git 对所有调用者开放**(`status/log/diff/fetch/show/blame/grep/rev-parse/ls-files/ls-remote/…`;`branch` 只在每个开关都在列表白名单里、裸词只跟在过滤开关后时算读——缩写长选项 `--unset`、粘连短值 `-uorigin/x` 都算改动;`reflog`/`reflog show`;单参数的 `symbolic-ref` 查询;`fetch`/`ls-remote` 不带指向本地引用的 refspec(`a:b`)与 `-u`/`--update-head-ok`/`--refmap` 时,只读远端、只动远端跟踪引用),带 `-c` 设置或会运行程序/写文件的选项(`-O`/`--open-files-in-pager`、`--upload-pack`、`--receive-pack`、`--ext-diff`、`--output`、`--exec*`)不算读(`help` 会拉起浏览器,也不算),持有覆盖它的工具时附提示(经 shell 读的 diff 不计入会话的完整 diff 账本,提示写明;`git status` 带 `--ignored` 时 `git_status` 工具不支持该参数,不发替代提示)。**改动**要求持有 git 工具;工具覆盖的改动**仍拒绝**并指向工具——`switch/checkout`、改动型 `branch`、写 HEAD 的 `symbolic-ref`、`update-ref` 归 `git_branch`,`pull/push/rebase/merge`、`send-pack`/`http-push`、`lfs push` 归 `git_sync`:这两个工具带着裸命令没有的安全语义(用户设定的拉取策略、每次推送前现取远端的租约、不删当前或被检出的分支);其余改动(`add/commit/stash/reset/restore/cherry-pick/…`)要求持有写工具(`git_branch` 或 `git_sync`)。
 - **`shell` 的只读行(`ShellPolicy.IsReadOnly`)。** 一行里**每个 `|` 分出的段都是简单命令**(`CommandLine.TryParseSimple` 成立:除 `|` 外没有任何 shell 语法——重定向、`$`/反引号替换、`~`、`;`/`&`、括号与花括号、开头赋值都没有,那时除各程序本身外什么都不会动作;**通配符词是例外**(`allowGlobs`):`-Include *.axaml`、`a?.cs` 只是读者点名文件的方式,展开只会挑名字、不会动作,而直连解析(`ShellTool`)仍不接受通配符——它必须交给 shell 展开;例外里的例外是 `GlobRiskyReaders`(目前只有 `find`):通配符可能展开成一个名为 `-delete` 的文件而让 `find` 执行动作,所以 `find` 带通配符的行仍按 `Execute` 处理)、每个程序都是**不带路径与扩展名的裸名**(`cat.ps1`、`./ls` 不是 `cat`/`ls`)且在读者名单上(`cat/head/tail/ls/wc/stat/du/df/diff/cmp/*sum/realpath/readlink/basename/dirname/grep/find/findstr/echo/pwd/whoami/which/where/printenv`;**补齐 PowerShell 读者** `get-childitem/get-content/get-item/get-itemproperty/get-member/get-command/get-psdrive/resolve-path/test-path/select-string/measure-object/sort-object/select-object/format-table/format-list/format-wide/out-string/compare-object`——Windows 上模型写的是 `Get-ChildItem`/`Select-String` 而不是 `ls`/`grep`,同一个文件用 `ls` 工具 0.2 s 放行、用 `Get-ChildItem` 却要出卡,那是把"读"识别错了;`ForEach-Object`/`Where-Object` 这类吃脚本块的一律不在名单上)、没有 `find` 的动作选项(`-exec*/-ok*/-delete/-fprint*/-fls`)、且没有点名网络共享——每段原文里任何位置都没有 `//` 或 `\\`(选项值里的也算;管道交给 shell 时不经 `TryParseSimple` 的反斜杠处理,所以按原文判),`workdir` 也不是共享——时,这一次调用的副作用是 `ReadOnly`:与 `read` 一样不看边界、不出卡(工作区外读不问);`workdir` 可在工作区外;不受临时目录拒绝;不排工作区锁。**`git` 与 `dotnet` 不算**:仓库配置会让 git 运行程序(`core.fsmonitor`、diff/textconv 驱动、过滤器)、`status` 会改写索引,dotnet 宿主运行 `global.json` 选定的 SDK——那是执行而不只是读;它们在工作区内本来不问,只有点名工作区外的路径(`git -C ../x log`)才出卡。**为什么只认简单命令**:两轮独立评审给出的绕过——PowerShell `| % Delete`、`>&文件`、`GIT_EXTERNAL_DIFF=…` 前缀、`env -S`、`xargs` 长选项、同名脚本、`sort -o`、`git grep -O`——都依赖 `|` 以外的 shell 语法或名单外的程序;在 shell 文本上补黑名单补不完。代价:带 `2>&1` 或 `~` 的只读行仍按 `Execute` + 域外扫描审批(工作区内照常不问)。**已接受的风险(写明)**:裸名按进程启动的搜索顺序解析,先于 `PATH` 的目录里若有同名程序会被运行——与 Agent 能在工作区内写并运行任何程序同属一类(见「运行一文件 C# 应用按命令行判边界」的后果),不另设防。审批两条路(循环直连、`run_code` 内层调用)都按调用取副作用(`IToolSideEffectResolver.Of`)。
  - **目录授权问的是"这一行是不是只做它点名的那些文件操作"(`ShellReach.NamesEverythingItTouches`)。** 域外卡的「本会话允许此目录」(见 forge-app「域外卡可「本会话允许此目录」」)用**白名单 + 原始词**判:整行按 shell 的 `; | & ( ) { }` 与换行切段,每段**第一个原始词**(去掉引号、转小写)都必须在文件操作名单上——`cp/mv/rm/rmdir/mkdir/touch/ln/chmod/tee`、cmd 的 `copy/move/del/ren/md/rd`、PowerShell 的 `Copy-Item/Move-Item/Remove-Item/New-Item/Set-Content/Add-Content/Clear-Content/Out-File/Rename-Item`(短别名 `sc/ni/ri` 不收,它们与真程序重名)——且没有 `<` / `>` 重定向、不是一文件 C# 应用。**判的是写下来的词,不是分析器的产物**:包装器(`sudo`、`env -S`、`xargs`、`timeout`)与解释器(`sh/bash/pwsh/python*`…)自己就是原始词、不在名单上,所以 `sudo rm b.txt`、`pwsh -Command Remove-Item b.txt`、`env -S … rm b.txt` 都不给;行内出现 `$`、反引号或 `%`(cmd 与 PowerShell 的变量写法)也不给——它们指的都是这一行没有显示出来的地方。**为什么是白名单**:排除法("凡是不认识的形状就排除")补不完,而名单法漏一个只是少给一次便利、不会多给授权。判不出(空命令、读不出命令名)照旧逐次问。
  - `gh pr`、`gh run`、`gh workflow`、`gh api`:**读对所有调用者开放**(`gh pr view/list/diff/checks/status`、`gh run list/view/watch`、`gh workflow list/view`、不带 `-f/-F/--field/--raw-field/--input` 且方法为 GET/HEAD 的 `gh api`);改动一律拒绝——Forge 没有改 PR/CI 的工具(出货是 App 的「打开 PR」,合并是人的事),shell 不是绕过去的路;`glab` 同理:`glab mr`/`glab issue`/`glab ci` 的写子命令与带正文或非 GET/HEAD 方法的 `glab api` 一律拒绝,读(`glab mr view/list/diff`、`glab ci status/view`、`glab issue view/list`)开放——GitLab 是同一个托管平台,规则不能只对一个平台成立。`gh repo sync` 按 git 规则,其余 `gh`/`glab` 命令不限制。拒绝是错误结果,命令不启动。
  - **解析。** `ShellCommandAnalyzer` 按 `; | && || ( ) { }`、换行与反引号切分并记下“来自管道”,剥掉 `env/sudo -u x/timeout 5/xargs/nice/time` 等前缀(含其带值选项),看进 `$(…)` 与反引号(双引号里也看)和一层 `sh -c`/`pwsh -Command`/`cmd /c`。
 - **临时脚本只提示、不拒绝(`ShellPolicy.ScriptingHint`)。** 内联形态的 `python`/`python3.x`/`py`/`node`/`nodejs`/`bun`(`-c`、`-e`、`-p`、`--eval`、`--print`、`-`、heredoc、管道喂入)与 `deno eval`,以及**三行以上、含函数/循环/参数块的 shell 程序**(`function`、`foreach`、`for`、`while`、`param(`)照常运行,结果里 `mode` 事实后追加一条 `[--- note: … ---]` 事实:对文件内容的计算在 `run_code` 里用 `read` 读后用 C# 算,更重的活写一文件 C# 应用、`dotnet run --file`,细节交给技能 `csharp-file-apps`。**只读解释器自己的选项**,遇到 `-m` 或第一个非选项参数就停,其后的参数归项目所有(如 `python -m pytest -p no:cache`)。不拒绝:Python/JS 项目有权跑自己的工具链,且一个 `write` 再跑文件就能绕过。
 - **运行一文件 C# 应用按命令行判边界,读不出的不问。** `dotnet run --file x.cs`、`dotnet run x.cs`、`dotnet x.cs`、直接执行 `.cs` 文件的 `shell` 调用与其他程序一样只看命令行里的路径与 `workdir`:点名工作区外路径的照常出卡,其余按域内放行(`Workspace` 档同样不问),因为应用运行时做什么不在命令行里,逐次问换不来边界、只换来打断。**后果(写明、不掩盖)**:应用能做用户能做的任何事,所以对同时持有 `write` 与 `shell` 的 Agent(根与 Worker),`Workspace` 档在这一点上等同 `All`;工作区外的写入与网络访问不进工作树指纹,兜底只剩持有层(Explorer/Planner/Reviewer 不持有 `shell`)。卡片仍能识别文件应用(`FileApps.PathOf`):命令点名域外路径而出卡时,显示命令、“同意后不受限制”的说明与脚本前 60 行。`shell` 的域外卡不提供也不消耗“本会话允许此目录”(`OutsideDirectoryGrants.Offer` 对 `shell` 恒返回 null)。`--project` 项目运行、`dotnet build x.cs` 与 `--` 之后恰好以 `.cs` 结尾的参数不是文件应用。
  - **这是护栏不是沙箱**:脚本文件、`make`、`npm run` 内部再调的命令看不到;`>` 重定向写文件不拦(构建命令常用)。
- **非廉价命令按工作区串行(`ExecutionGate`)。** 构建与测试会抢 `obj/`、`bin/`、测试宿主,并行只会互相失败,所以同一工作区(规范化后的根,进程内共享)同一时刻只跑一条;只有 `echo/pwd/cd/whoami/hostname/date/which/where/true/false/printenv`、只读的 `git`(`show/blame/rev-parse/…`;`stash/reset/restore/clean` 要排队)与 `dotnet --version` 一类明确廉价的命令免排队,无法识别的命令一律排队;只读行免排队。等锁时通过 `ToolContext.YieldSlot` 交还并行名额,结束后取回(用**整轮**的取消令牌,不用这次调用的:取消一次排队中的调用不会让 Agent 永久少占名额;这段时间工作区锁仍被这条命令占着,不会死锁);等锁不计入 `timeoutSeconds`(超时从拿到锁后算);结果里写 `[--- queued: waited Ns for <持有者> ---]`;最长等 10 分钟,超时返回“工作区繁忙”且不运行;取消立即退出并释放。
- **重复的噪声行折叠后再给模型。** 连续 ≥5 行“只有数字不同”的输出(MSBuild 的 `MSB3026` 每重试一行)折成首行,折掉的条数写进**该流的头行**(`[--- stdout · 412 bytes · 11 identical lines folded ---]`)。关于流的一切注记只挂头行:插在命令的输出行之间,模型会按提示词把同形状的行当成命令自己打印的内容原样抄回文件。字节数与截断标记仍是命令真实写出的量;非连续、不足 5 行、有任何非数字差异都原样保留。
- **构建前先探自己的输出(`BuildLockProbe`)。** `dotnet build|publish|test` 带项目路径时,对 `<项目>/bin` 里该项目自己的 `*.dll`(每个输出目录至多 64 个)试开 `FileShare.None`,并对它经无 `Condition` 的 `ProjectReference` 引用的项目(至多 64 个,含环检测)做同一探测——测试项目先编被引用项目时,锁就发生在后者的 `bin` 里,只看点名项目的 `bin` 拦不住。被占用就在启动前返回 `shell: not started: '<file>' is held open by another process…`,省掉 MSBuild 的 10×1 s 重试(生产里是 77 s 与 119 KB 日志)。解析不出项目或引用、`bin` 不存在、或失败不是共享冲突都不拦。
- **环境最小化。** 继承父进程后移除仓库定位变量(`GIT_DIR`/`GIT_WORK_TREE`/… 与 `GitCli` 同一份清单),`shell` 再设 `GIT_TERMINAL_PROMPT=0`、`GIT_PAGER=cat`、`PAGER=cat`、`TERM=dumb`、`NO_COLOR=1`;不覆盖 `LC_ALL`/`LANG`。
- **不复用进程。** 每次调用一个进程;不做常驻 shell 或进程池(没有实测收益前不引入,见规范 P2)。

### 路径

- **`ResolveRealPath` 对不存在的尾段原样追加**(不返回最深的已存在祖先):`a/b/c.txt` 全不存在时结果是 `.../a/b/c.txt`,否则 `write` 建新目录会写到错误的位置。
- **`Resolve(root, requested)` 是工具路径校验的唯一入口:** `GetFullPath` → 逐段解析已存在组件的链接 → 结果必须等于 root 或在 root 之下(Windows 不区分大小写);越界抛 `WorkspacePathException`,工具转成错误结果。两处例外:读走 `ResolveReadable`(域外按 `GetFullPath` + `ResolveRealPath` 取);写侧 `allowOutside` 只关掉包含性检查,链接照旧解析。工具看到的根也必须是真实路径(`ToolBase.Root` 做 `ResolveRealPath`),否则工作区本身经过链接时(macOS 的 `/var`、junction、subst 盘)受守卫的工具会全部失败。逐段解析让链接无法跨出工作区,但挡不住 TOCTOU。
- **无边界的一侧是读,不是写。** 四个只读工具(`read`/`ls`/`find`/`grep`)的起点都走 `WorkspacePath.ResolveReadable`:工作区内的相对路径仍走 `Resolve`(`read` 与 `edit` 的版本账本是同一个键),工作区外的路径按 `GetFullPath` + `ResolveRealPath` 解析。域外时报告的路径是**绝对路径**(`read` 本来如此;`ls`/`find` 每行、`grep` 的 `path:line` 都带绝对路径),因为这些名字要能直接交给 `read`/`edit`,相对拼写会读到别处去。**`ls`/`find` 的回答由字符预算收口**,与 `grep` 同一条规则(默认与上限都是内联预算),所以一份路径列表按定义不会超过预算、不由循环转存;`ListMaxEntries`/`FindMaxResults` 只是内存护栏,不是参数。`ls`/`find`/`grep` 的起点在域外时用它自己的目录作锚(`FileOps.ReadAnchor`):`.gitignore` 与构建目录名只看那棵树,报告路径再冠上该目录。代价:读取等于进程权限,模型可以读任意可读文件。
- **`~` 是用户主目录。** 文件工具的参数只认 `~`(主目录本身)与 `~/…`(其下,`\` 同 `/`);`~user`、以及解不出主目录的环境一律报错,不退化成字面 `~` 目录。展开发生在 `WorkspacePath` 的四个入口(`Resolve`/`ResolveReadable`、`FileOps.ResolveTarget`/`ResolveEntry`)之前,之后与普通路径同规则:主目录通常在工作区外,所以读照旧不问、写按域外出卡(获准后 `allowOutside` 放行);`delete`/`move` 的目标不能是主目录本身。`shell` 的 `~` 仍由 shell 展开,`CallScope` 对命令文本里的 `~` 按域外处理(它在 shell 里是真的);模式(`copy`/`move`/`delete`)的 `~` 前缀经 `WorkspacePath.Resolve` 解析,所以 `~/x/*` 走主目录下的 `x`。
- **逐段解析的开销:** 每段只做一次目录项读取(存在性与是否链接同一次得到)。调用方已持有真实根时用 `Resolve(root, requested, rootIsReal: true)`:根不再重走,位于根下的路径只解析根以下的段;不在根下仍整条解析。`copy`/`move`/`delete` 的单文件三连调用实测 9.9 ms → 2.6 ms(bench `copy.single`,基线为裸 `File.*` 0.9 ms)。
- **同一个路径的写串行。** `PathGate` 用引用计数门,条目归零即移除,长会话不会积累百万条目;跨会话共享一个实例,两个会话可能指向同一个目录。

### 回收站服务(`Trash/`)

`ITrashService.MoveToTrashAsync(path)`,`TrashService.CreateDefault()` 按平台选实现。

- **Windows 走 shell 回收站。** `Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(..., UIOption.AllDialogs, SendToRecycleBin)`(`Task.Run` 包装,用户在系统对话框取消抛 `OperationCanceledException`,视为失败)。shell 只在有回收站的位置回收,别处直接永久删除,压掉对话框(`OnlyErrorDialogs`)时这种删除是静默的,所以两道防线:UNC 路径、卷 GUID 路径与非固定盘(网络、可移动、光驱、RAM、类型读不出)先拒绝、什么都不动,路径上(含该项自身)的链接按目标所在的卷同样判定(超过 16 跳按环拒绝);对话框保持开启,回收站放不下时 shell 会弹“永久删除?”,用户取消即失败。回收确认框跟随用户的回收站设置(默认不弹);对话框的所有者由该库取自 `Process.MainWindowHandle`。
- **`subst` 盘。** 它没有自己的回收站、却报为固定盘:先读 `%SystemRoot%\System32\subst.exe` 的映射列表(`X:\: => C:\folder`,按 OEM 代码页解码;运行失败或超时 5 秒按无映射处理),把路径换成它映射的真实目录再判定与回收;换出来的路径不存在而原路径存在(映射读错)时不换,仍由对话框兜底。
- **Linux** 自实现 XDG trash(`$XDG_DATA_HOME/Trash/{files,info}` + `.trashinfo`,缺省 `~/.local/share`,重名加后缀);**macOS** 移到 `~/.Trash`,重名加后缀,跨卷失败如实报错、不退化为删除。路径不存在时抛异常,调用方先判存在。
- 以上都不用 P/Invoke(P/Invoke 只允许在 Host 的 `WorkerProcessOwnership`,见 `architecture.md`)。不对仓库根检出或项目根调用(由 App 的目录归属判定保证)。

### 单实例锁

`SingleInstanceLock.TryAcquire(dataRoot)` 在数据根(按需创建)独占打开 `forge.instance.lock`,成功返回持有到进程结束的 `IDisposable`,已被占用返回 `null`;进程崩溃由 OS 释放句柄,不是“存在即锁”的标记文件。锁文件只放数据根。

### 发布、读取与锁的精确判定

- **临时文件**:与目标同目录,名字 `<文件名>.<guid:N>.tmp`,`FileMode.CreateNew` + `FileShare.None`;目标目录不存在则创建。`ReplaceFile(tempPath, destinationPath, options, token)`/`ReplaceFileAsync` 接受调用方已写好并 `Flush(flushToDisk: true)` 的临时文件,其余契约与 `WriteAllBytes` 一致;非正预算在动任何文件前抛 `ArgumentOutOfRangeException`。
- **只读探测的顺序**:发布前、预算计时之前,目标存在且不是目录时依次检查 `File.GetAttributes` 带 `ReadOnly`、(Unix)`File.GetUnixFileMode` 的写位全为 0、(Unix)以写方式打开目标被拒;命中即抛带路径的 `UnauthorizedAccessException`,临时文件由既有 `catch` 删除。
- **首次发布走不覆盖的改名**:目标此刻不存在时用 `File.Move(tmp, path, overwrite: false)`;因目标被他人创建而失败(`IOException`,HResult 低 16 位 183 / 80 / 17 且目标现在存在)时回退到覆盖重试循环,不依赖 `File.Exists` 的原子性。
- **重试等待**:前 10 毫秒 `Thread.Yield()`,之后 `Sleep(1)`(可取消时 `WaitHandle.WaitOne(1)`);预算从改名开始计时,不含写临时文件与 `fsync`;`Write`/`WriteAsync` 之后、`Flush(flushToDisk: true)` 之前再检查一次令牌。异步路径的 `fsync` 与改名仍是同步的,等待用 `Task.Delay(1, token)`。
- **读取的缺失复查**:`FileNotFoundException`/`DirectoryNotFoundException` 最多复查 16 次(10 毫秒自旋窗口),仍缺失返回 `null`;替换竞争类失败按同一预算重试,耗尽重抛原异常。
- **锁竞争的平台判定**:Windows 认 `IOException`(HResult 低 16 位 32、33)与 `UnauthorizedAccessException`;Unix 认 `EWOULDBLOCK`(Linux 11、macOS/BSD 35)。其他错误不重试;锁路径是目录或带 `ReadOnly` 的文件同样不重试。退避从 5 毫秒起翻倍到 100 毫秒封顶,每次在 `[d/2, d]` 内抖动,单次等待不超过剩余预算。锁文件用 `OpenOrCreate` + `ReadWrite` + `FileShare.None`,OS 在进程死亡时释放;本类型永不删除锁文件,也不做过期锁清理。
- **`AtomicJsonStore` 的路径与内容**:`Path` 是 `Path.GetFullPath` 之后的值,锁文件为 `Path + ".lock"`;文件缺失或长度为 0 ⇒ `new T()`,非空内容反序列化失败或得到 `null` ⇒ `InvalidDataException`(消息含路径)。`Update` 在锁内重读 → 修改 → 写回(`AtomicFile.WriteAllBytes`),`mutate` 返回 `null` 视为错误(`InvalidOperationException`)不写盘;`Stamp` 用 `FileInfo`,文件缺失或路径是目录返回 `null`。
- **构建与分析器**:`IsAotCompatible` 打开,AOT/裁剪分析器零告警;序列化只走调用方提供的 `JsonTypeInfo<T>`。
### 工具实现的常量

上限集中在 `ToolOptions` 里,每个值都有硬上限(偏好只能在硬上限内移动默认值,不能撑开):读 32,000 字符 / 2000 行(字符上限 4,000–256,000、行上限 20000);`edit` 整文件上限 8 MiB(硬上限 32 MiB);`shell` 每流 512 KiB 的内存捕获(由内联预算派生,见 `ToolPreferences.CaptureBytes`;硬上限 4 MiB)、默认超时 120 s(1–600)、全局并发 8;`grep` 100 条命中(硬上限 10000,默认值是工具的常量而不是偏好)、单文件 8 MiB、并发 `min(核数, 8)`;`find`/`ls` 的条数只是内存护栏(各 10000,`ls` 的硬上限 50000),实际列多少由 `totalChars`(默认与上限都是内联预算,下限 1000,低于它抬到 1000 并声明)推出;遍历深度上限 64。

读路径的探测窗 8 KiB、读块 64 KiB;进程的退出等待 10 s、泵等待 3 s + 1 s;rg 的 stdout 采集上限按 512 B/命中 缩放并夹在 1–16 MiB。这些都是安全默认,不是性能最优值。

## 验证

以下为当前平台实测结论;未跑的组合按"未验证"读,不得据此声称已支持。

- Windows 10/11 上原子写与跨进程状态文件全部验收:4 读者 + 1 写者、100 KB 负载、1000 次改写零读者错误/零半文件/零写失败;持有锁的进程被 kill 后锁在约 4 毫秒内可用;只读目标在 Windows 与 WSL2 上都不被覆盖(`WriteAllBytes`/`ReplaceFile` 及两者的异步变体同一断言,目标字节、属性、Unix 模式不变,无 `.tmp` 残留)。
- 取消的响应上限只对重试循环成立(触发到 `OperationCanceledException` 净延迟 ≤ 41 毫秒);整条 `WriteAllBytes` 还含不可取消的临时文件创建/写入/`fsync`,因此只断言“在预算之内抛出,且不是预算耗尽”。
- 多进程状态文件:同进程 8 个 store ×100 次 `Update` + 1 个 `dotnet` 子进程 ×100 次 ⇒ 计数 900/900。
- Linux(Ubuntu 24.04 / WSL2,ext4)同一套 harness 全绿;macOS 未实测(按 BSD 的 `EWOULDBLOCK` = 35 列入竞争判定)。
- 待跑:Linux/macOS 由 CI 的三 OS 测试矩阵冒烟(`.github/workflows/ci.yml` 已接线,首跑通过前仍算未验证);`ShellResolver` 的 `/bin/bash`→`/bin/sh`、进程组杀树与 rg parity 只在本机 Windows 验过。
- Windows `PublishAot=true` + `TrimmerSingleWarn=false` + `TreatWarningsAsErrors=true` 发布零告警,原生二进制可正常读写与加锁。
### 基准(`tools/Forge.Bench`,win-x64 32 逻辑核,Release,两次全量 18/18 验收通过)

基线与目标场景在同一循环内交替测量、取配对中位差:比值稳定,绝对值噪声可达 1.5–2×。

| 场景 | 实测 |
|---|---|
| `read` 100 MiB 全读 | 59.8 ms(1.5–1.6 GB/s);100 MiB 取 100 行 0.071 ms(≈14k 次/秒) |
| `read` 1 MiB 取 100 行 | 0.119 ms vs BCL 0.089 ms(窗口读定开销 +16–31 µs) |
| `write` 1 KiB 原子写 | 2.67 ms vs 直写 0.40 ms(差距全在 `fsync`,是耐久性代价) |
| `write` 1 MiB 原子写 | 4.34 ms vs 直写 5.53 ms(比 BCL 快 21%) |
| `File.Copy` 100 MiB | 31.7 ms(3.09 GB/s) |
| `copy` 600 文件目录树(4 KiB/个) | 94–99 ms,对手写 `File.Copy` 循环 0.42×、对 `cp -r`/`xcopy` 进程 0.31×(顺序版 201 ms,并行 2.2× 加速) |
| `delete` 600 文件目录树 | 21–24 ms,对 `Directory.Delete(recursive)` 0.47×、对 `rm -rf`/`rmdir /s /q` 进程 0.21×(顺序版 35 ms) |
| `FileWalker` 1k/10k/100k | 0.79 / 9.19 / 56.9 ms(100k 为 1.8 M 项/秒);比 `EnumerateFileSystemEntries` 慢 1.7–2.2×,因为它同时给出全路径、相对路径与目录/链接分类 |
| 托管 `grep` 10k 文件(14 MB) | 命中 114 ms / 无命中 121 ms(≈85k 文件/秒);rg 103–105 ms,即慢 11–15%,命中数 420/420 相同 |
| `ProcessRunner` 短命令 | p50 19.6 ms,直接 `Process.Start` 19.9 ms(启动开销主导) |
| `ProcessRunner` 长命令 | p50 216.3 ms,直接 219.7 ms(配对差 −1.7 ms / −0.8%) |
| 100 MiB 子进程输出(头尾各半,现行) | p50 103.7 ms、分配 2.86 MB、工作集增量 2.9 MiB;同一次运行里相对无界排空的基线与前值同档(0.99–1.05×),跨运行绝对值噪声可达 ±30%(未改代码的 100 KiB 行在两次之间 50.2↔65.0 ms),所以只读配对比值 |
| 100 MiB 子进程输出(仅留头,上一版) | p50 68.3 ms、分配 2.03 MB、工作集增量 0.0 MiB;配对基线 0.99–1.01× |
| 10 MiB 子进程输出(头尾各半 / 仅留头) | 分配 2.49 MB / 1.70 MB;B/op 的增加是 256 KiB 环形缓冲 + 两侧各一次连续化拷贝,只在流真的溢出上限时发生(100 KiB 行两者均为 394 KB) |
| 并发 | 4×1 MiB 并行读 0.786 ms(聚合 4.97 GB/s);1/2/4/8 并发进程 p50 22.6/22.5/32.4/45.4 ms,0 失败 |

## 未决

- 全局 `core.excludesFile` 与 `.gitmodules` 未参与忽略判定(需要读 git config)。
- 行尾只认 LF;想按仓库声明(`.gitattributes` 的 `eol=`、`.editorconfig` 的 `end_of_line`)改写 content 未做——那是一套 glob 与多级优先级的子系统。
- ripgrep 不随应用分发,只接受偏好里给出的路径;是否按 RID 打包待基准数据决定。
- `GitCli`/`GhCli` 仍各自实现进程执行与捕获,尚未改为复用 `ProcessRunner`(它们有各自的 head/tail 与逐行回调契约,单独立项)。
- `shell` 的输出只在结束时一次性返回,不流式进 UI;`ls` 的截断发生在遍历顺序上而不是排序之后(保留的是遍历顺序的前 N 条,再排序)。
- 已知分配成本(基准实测):`FileWalker` 约 353 B/文件(全路径 + 相对路径 + 分类);托管 `grep` 一次 1 万文件扫描分配约 82 MB、gen0 92 次。两者都不影响内存上界,需要时再改成按行跨字节解码。
- 回收站服务:过期清理、容量上限、网络盘导出兜底与 jsonl 镜像联动均推迟。
- **`.forge/context/` 不进搜索与 spec 扫描的忽略表。** 忽略机制按**目录名**匹配(`ToolOptions.IgnoredDirectories` 与 `SpecGraph` 的 `SkippedDirectories` 都是 `Contains(名字)`),表达不了“只忽略嵌套的 `.forge/context`”;把整个 `.forge` 加进去又会连带藏起 `AGENTS.md`、`prompts/` 这类该被搜到的配置。现状:该目录里的文件会被 `grep`/`find`/spec 扫描看到(`.gitignore(*)` 只影响 git 类工具),要排除得由调用方用 `path`/`glob` 限定。
