---
id: forge-mcp
type: module-design
title: Forge.Mcp
parent: forge-architecture
---

# Forge.Mcp

MCP(Model Context Protocol)客户端与服务器管理;依赖边界见 R1。

## Rules

- **R1** 自写 JSON-RPC 与传输,不引 MCP SDK;只依赖 Abstractions 与 BCL。(manual)
- **R2** 服务器声明 `annotations.readOnlyHint: true` 或配置 `readOnlyTools` 点名的工具是 `ReadOnly`,其余工具默认 `Execute`,其余注解不读。
- **R3** 服务器发起的请求队列上限 64,来不及应答时直接丢弃并计数,不排队。
- **R4** 断连前已到达的答复仍交给调用方;任何路径都不把 `JsonDocument` 及其池化缓冲留给 GC。
- **R5** 配置原文态与展开态分离:写文件只能用原文态(不展开 `${VAR}`、注释不保留),运行只能用展开态。(manual)
- **R6** OAuth 只对可流式 HTTP;每个端点必须 https(loopback 回调例外);401 每请求最多用新 token 重试一次,并发 401 只刷新一次;不静默弹浏览器。(manual)
- **R7** 工具暴露名由 (serverName, toolName) 的稳定哈希消歧,不依赖列表顺序,管理器生命周期内不重新绑定。(manual)

## 边界

- 两种传输:stdio 与可流式 HTTP(不含旧版 HTTP+SSE 与 `completions`);OAuth、`resources/subscribe` 与进度通知见「OAuth 与资源订阅」。
- 服务器工具经 `McpToolAdapter` 暴露为 `<server>__<tool>`,只读判定见 R2(`destructiveHint` 等其余注解不读);脚本/MCP 工具调用仍走主程序审批。
- 配置读 `~/.forge/mcp.json` 与 `<workspace>/.forge/mcp.json`(项目按名覆盖全局),坏条目产生诊断而不致命;`url` 只接受绝对 http/https URI(拒绝相对路径与 file 等其它 scheme)。
- **写**同一批文件(增删改/启停标记/从别家配置导入)只替换被编辑的那一条目,其它条目与根键原样保留;原文态见 R5(`JsonNode` 写不回注释)。文件 IO 与锁不在本库:只有纯文本变换(`McpConfigFile`)与原文形态(`McpServerEntry`),原子写与互斥由 App 的 `McpConfigStore` 复用 `SettingsFileMutex` + `AtomicFile`。
- 预设(`McpPresets`)只是命令行数据,标题与说明在 App 的字符串表里——本库不含用户可见文案。

## 关键决策

- **请求生命周期。** 每请求的截止期限覆盖发送与等待全程,关联调用方取消与连接生命周期;超时/取消在请求已发出后发 `notifications/cancelled`(`initialize` 与发送完成前就取消的预取消请求除外,后者引用服务端没见过的 id)。JSON-RPC id 按类型与值精确关联(字符串 id 不匹配数字 id)。**答复的所有权一次交接**(`Pending` 的 `Store`/`TryTake`/`End` 同一把锁):已摘出但无人取走的答复由请求结束时释放,请求移除后才到达的答复在查表失败时当场释放,断连前已到达的仍交给调用方(见 R4)。
- **服务端请求的等待队列有固定上限(64)。** 服务器发起的请求(`sampling`、`roots/list` 等)在客户端按序应答;来不及应答时继续推送的请求被直接丢弃并计数,不排队(R3)。
- **传输健壮性。** stdio 按字节分帧,stdout 非 JSON 行记入有界诊断环且读取继续,stderr 严格有界;两者各由独立任务读取,日志先后不保证。子进程退出时 `Closed` 携带的异常必须带退出码:stdout 读到 EOF 后先给退出 500 ms 观察窗口,进程确实没了就交给退出监控(报 `exited with code N`),仍活着才报 `closed its standard output`(Unix 上 SIGCHLD 晚到)。可流式 HTTP 按 SSE 流分别维护 Last-Event-ID,每个 POST SSE 响应流独立取消/释放,旧代际消息不完成新请求;会话 DELETE 带原始会话号并有独立关闭期限。
- **stdio 服务器进程随主程序回收。** 服务器用 `ProcessStartInfo.KillOnParentExit` 启动(仅 Windows/Linux,由 `OperatingSystem.IsWindows() || IsLinux()` 守卫):Forge 崩溃、被任务管理器结束或 `kill -9` 时不留孤儿。macOS 无等价机制,保持现状。
- **服务器管理。** 懒启动,状态 Stopped/Starting/Ready/Failed;连接或初始化失败即停止并回收传输;调用方取消不标记失败、不安排重连;崩溃后退避重连。
- **写回用原文态(R5)。** 写展开态会把明文密钥写进用户文件;`McpServerConfig.Source` 记录定义该条目的文件,供界面显示与定位。
- **运行期改配置。** `ApplyConfigAsync` 按名字差量应用:删掉的先停进程再释放传输;条目变了的**连传输一起回收**再带新条目重启——传输构造时捕获了 `command`/`args`/`env`/`cwd`(HTTP 是 `url`/`headers`),复用会用旧命令行重启;新增的注册为启用但懒启动。启用状态以文件里的 `disabled` 为准(手改删掉它即重启生效),不看运行期的旧开关。单台重启失败只落在它自己的状态上,不中断整次应用。
- **选项活读。** `McpServerManager` 接受 `Func<McpServerManagerOptions>`:请求超时在每次建客户端时读、重连延迟在每次退避时读,设置页改完的值对下一次连接生效,不必重建管理器。
- **工具面的体积。** `tools/list` 里 `inputSchema` 超过 `MaxToolSchemaChars`(默认 64 K 字符,0 关闭)的工具不提供给模型,并在该服务器的 `LastError` 写明跳过了几个、第一个是谁;描述超过 `MaxToolDescriptionChars`(默认 4 K)截断加省略号、不拆代理对。每次请求都带着全部已提供的 schema。**`MaxResultChars`(默认 4 M 字符)是内存护栏,不是上下文的边界**:超过 32,000 字符的普通结果由 Agent 循环转存成可读回的 artifact,头截断因此必须远高于那个阈值;护栏真的触发时结果写明“这些字符从未收到、取不回”,不冒充成可恢复。这三项是库默认值,不是用户偏好。
- **工具命名反查。** `ConfigOfTool(exposedName)` 走与暴露名分配同一张表反查服务器(R7),审批卡用它展示“这条命令来自哪台服务器”。
- **工具选面与检索。** 上限为 0 时全部就绪工具都给模型(默认)。上限生效时由 App 的 `McpToolExposure` 选面:固定的(pin) → 按当前请求打分的前若干名;被隐藏时同时提供 `mcp_tool_search`,调用它只改变“哪些工具可被调用”、不执行服务器工具,`Search` 命中即 pin,重新发布由调用方(App 的 `SessionRuntime`)在下一次工具面刷新(回合开始)完成,运行中的回合不改写工具定义——保证上限不会让某台服务器的工具**不可达**,同时不破提示词缓存前缀。**Extension Host 就绪时(全面 Code Mode)上限不生效**:全部就绪工具被持有、只经 `run_code` 调用(不进工具定义,没有提示词成本),也不提供 `mcp_tool_search`——脚本用 `Tools.Names`/`Tools.Describe()` 找;宿主不在时回到上面的选面(见 forge-app「会话运行」)。打分只做小写词包含(暴露名 > 工具名/服务器名 > 描述),(目录快照, 上限, 请求文本)三元组算一次并缓存,不动锁、不写状态。
- **工具结果的块。** `tools/call` 的 `content` 按块保留、不先扁平成字符串(audio 也只留占位):`McpContent` 携带 `Type`/`Text`(给人看,进字幕与日志)/`MimeType`/`Uri`/`SizeBytes`,图片块另带 `Data`。去程到 `Forge.Abstractions` 只留 app 能显示的四种图片格式(png/jpeg/gif/webp);单张解码后超过 5 MB 的丢弃字节、以及一次结果图片合计超过 20 MB 时其后的图片,都只留占位(安全边界,也是内存上限);`audio` 不保留字节。`McpToolAdapter` 因此返回块列表:文本优先(已变成图片的块从文本里剔掉),随后每张图一个 `ImageBlock`;`result.Text` 只在没有结构化 `content` 时作为唯一文本块;字符截断只作用于文本。

## OAuth 与资源订阅

- **OAuth 只对可流式 HTTP(R6)。** 401 + `WWW-Authenticate` 触发发现:RFC 9728 → RFC 8414 授权服务器 metadata → RFC 7591 动态客户端注册 → 授权码 + PKCE(S256)+ loopback 回调(BCL `HttpListener`,随机端口)→ token 交换;过期用 refresh token 刷新。连接遇 401 只把服务器置为需要登录(不弹浏览器),用户在 MCP 设置里点「登录」才走流程,「退出」清除 token;会话中途的 401(工具调用、资源读写)同样置为需要登录并抛给调用方。
- **401 的重试有上限(R6)。** 每个请求(含服务端 GET 流的一次尝试)最多用新取得的 token 重试一次;重试后仍 401 按普通失败计入重试次数并走退避。取不到 token(没有、刷新被拒、没有任何可用的)不重试,直接报需要登录。同一服务器上并发到达的多个 401 **只刷新一次**(按服务器的单飞门),后到的复用已刷新的 token(轮换 refresh token 的服务器会作废后一次)。
- **每个端点都要求 https(R6)。** protected-resource metadata、授权服务器 metadata、注册、token 与授权端点的 scheme 必须是 `https`(RFC 9728 §2.1),唯一例外是 loopback(RFC 8252 的 http 回调地址,本地自建的 AS 同样落在那里);不合规的 URL 在发请求或打开浏览器之前就拒为 `McpOAuthException`。单个 OAuth 步骤 30 s 超时,连接失败、超时与读体失败都包成 `McpOAuthException`。交给系统的 URL 必须是绝对 http/https URI——`Process.Start(UseShellExecute)` 对 `file://`、UNC 路径有本地执行面。
- **token 不落明文。** 本库不存储 token:经 `IMcpTokenStore`(按 server url origin + resource 指示符的稳定键)注入,App 用 `ProviderSecretStore` 同款 AES-GCM 旁钥模式实现(`mcp-secrets.json` + owner-only 旁钥,原子写);两个加密存储共用同一份密文旁车件(`EncryptedSidecarFile`:密钥文件、加解密、信封与损坏检测),只在文件名与引用空间上不同。浏览器经 `IMcpOAuthUi` 注入。PKCE/loopback 助手在本库内实现而不抽公共(App 的 OpenRouter 助手进不了本库依赖边界,记为故意重复)。
- **进度。** `tools/call` 携带 `_meta.progressToken`(每调用唯一),`notifications/progress` 按 token 路由到该调用的 `ToolContext.Progress`(最新尾快照语义,与 `ShellTool` 同口径),资源检查器直接消费;无 token 的进度通知落通用事件。
- **资源订阅。** `resources/subscribe`/`unsubscribe` 请求 + `notifications/resources/updated` → `ResourceUpdated` 事件,能力位 `resources.subscribe` 已解析。**订阅集合归管理器**:订阅只属于发送它的那个 MCP 会话,`McpClient` 在 peer 重建时清空自己的订阅集合;管理器按服务器保存用户期望的订阅集合并于每次新会话建立后重放,所以断线重连不丢已订阅资源的通知,配置变更(换 URL/命令)则清空该集合。App 表面:MCP 设置分区每服务器的资源浏览器(列表/读取/订阅,更新通知即时刷新,已订阅徽标读管理器状态);**不加 agent 资源工具**(用户拍板)。通知触发的刷新不是用户动作:用分区自己的取消源、一个 tick 只列一次、有动作在跑时跳过。

## 未决

- 会话 id 跨重启持久化、`completions/complete`(按需)。
- `ProviderException` 式的协议错误细节未完全类型化(部分以 DataJson 字符串承载)。
- 写回 `mcp.json` 会丢注释、统一为两空格缩进:要保留注释需要一个带 trivia 的 JSON 模型,目前无此依赖。
- 工具选面按“当前请求文本”打分,没有跨回合的使用频次记忆(需要会话级的调用统计接缝);请求没命中任何词时按目录顺序取前 N 名。
