---
id: forge-core-providers
type: submodule-design
title: Forge.Core 提供商与网络
parent: forge-core
---

# Forge.Core 提供商与网络

模型提供商、提示缓存、限速、提示词模板、模型名解析,以及出站的 web 与网络栈。

## Rules

- **R1** 缓存字段按协议发送;网关拒绝某字段时只去掉该字段重发一次,并记住这次拒绝。(manual)
- **R2** 限速按提供商各自的预算;等待超过 3 秒要作为一行可见的流事件报出。(manual)
- **R3** 模型名解析按精确、归一、snapshot、contains 四档匹配;一档出多个候选就停并全部返回,不猜。(manual)
- **R4** web 工具的私网判定以实际拨号地址为准,配置与默认值都不放宽。(manual)

## 关键决策

### 缓存与提示词前缀

**每家厂商的缓存旋钮各按它的文档给(`ProviderCacheWiring`)。** 缓存策略不可移植:Anthropic 是显式断点 + 寿命,OpenAI 是 `prompt_cache_key` 路由 + `prompt_cache_retention`(`in_memory`/`24h`,由 `CacheHint.Ttl` 映射,`5m`→`in_memory`,其余→`24h`),xAI 只认 `x-grok-conv-id`(自动缓存加命中率),**GitHub Copilot 的缓存按 `X-Interaction-Id` 分桶**——不填这个头(或填空)的客户端在它服务的那批 Claude 模型上几乎拿不到缓存命中,所以 `CacheWiring.Copilot` 会把路由键(会话 lineage 根)发过去;它和 `Copilot-Integration-Id` 是两回事,后者决定配额桶与模型白名单(适配器本来就发)。
  - 两个缓存头都取 `CacheRoutingKey ?? SessionId`,所以交接/分叉之后仍然命同一批条目;降级后一律不发。
 - **默认发,按端点自愈**:`prompt_cache_key` 与 `prompt_cache_retention` 现在对兼容与 Responses 协议**默认发送**(提供商条目写 `sendPromptCacheKey: false` 才关),不再按 host 名单挑厂商——实测 DeepSeek 与 opencode 网关都接受这两个字段(200),拒绝的一端由一次性降级记住并此后不发。DeepSeek 的旧注释("它拒未知字段")是厂商文档误读,实测已纠正为"接受但无效果"。
  - 另注意 Copilot 的 OpenAI 兼容面会把缓存写入摊进 `prompt_tokens`、只在 `prompt_tokens_details.cached_tokens` 报读取,所以那里的成本读数会把写入按普通输入价计——字段不存在,我们不做估算。
  - DeepSeek/Kimi/Meta/OpenRouter,以及走 OpenAI 兼容或 Responses 协议的自定义条目只有自动前缀缓存、没有任何请求级旋钮;自定义条目选 Anthropic 协议时按 Anthropic 那档走(显式断点 + 寿命)。
  - 于是预设携带 `CacheWiring`,只有声明了的那家才被发对应请求头(xAI、Copilot);两个请求体字段按上面的默认发送,`provider.sendPromptCacheKey: false` 关掉。
  - **Responses 通道与兼容通道同规则**:`OpenAiResponsesProvider` 同样在请求末尾写 `prompt_cache_key` 与 `prompt_cache_retention`(同一映射),被 400 点名时走同一条一次性降级(`ProviderDegradations` 键为 `Id|responses|BaseUrl`,与兼容通道的键互不影响)——两件事必须一起做,否则严格网关会让整轮 400。
  - **降级按字段分级**:只点名 `prompt_cache_retention`(模型不支持长寿命)时只去掉它,键为 `…|retention|BaseUrl`,`prompt_cache_key` 照发(它在 body 里排在 retention 之前,按顺序报第一个未知字段的校验器会先点名它);点名了 key、请求头,或同时点名两者,一律整体降级。一次请求最多重发两次(一次只点名一个字段的网关:先去 retention,再去 key),再失败就是真错误。
 - 实测:DeepSeek 的 Responses 端点接受并忽略这两个字段与任意未知字段、用量里 `input_tokens_details.cached_tokens` 能被正确读到,所以降级路径只由桩测试覆盖,未对真实的严格网关验证。
  - 被 400 拒的旋钮走与 Anthropic 同一条一次性降级路径(共享 `ProviderDegradations` 记忆:降级一次、记住这个端点、以 `MessageCompleted.Notice` 告知用户;该记忆 1 小时后过期再试完整形状,因为键里没有模型名,某个模型的拒绝不应让同网关的其它模型永久退回精简形状)。

**缓存纪律。** 请求的系统提示词只含稳定前缀(系统 → Artifacts → 全局 Agent → 项目 Agent → 角色,字节稳定);工具定义分三段、顺序固定且同类 Agent 一致:内置固定段按**声明顺序**(Core 自己的工具在前,宿主永远在场的工具在后:`read`、`write`、`edit`、`ls`、`find`、`grep`、`copy`、`move`、`delete`,shell 工具 `bash` 排在这些文件操作之后) → 内置条件段(按名称排序;`ask_user`/`set_title` 由宿主能力决定,`request_review`/git/PR/spec 等按会话条件决定) → 外部段(MCP/插件,按名称排序);外部工具的增减只改尾部、不动前两段字节;动态信息只作为末尾的一条临时 user 消息,正文两端带 `<forge-context>`/`</forge-context>` 标记(不落库、不进历史),**它前面永远压着一条固定的 assistant 承载消息**(`AgentLoop.ContextCarrier`,同样是固定字节)——见「缓存的实测事实」里为什么它必须独占一块。**这段头部对所有提供商是同一份字节,任何厂商适配都不许写进它**:各家缓存策略不同(Anthropic 是显式断点 + TTL,OpenAI 兼容是自动前缀缓存加路由键,再往后的厂商又是别的),所以能共享的只有头部本身;`ProviderConfig.SystemPromptPreamble`(Claude 的身份句)与 billing 块只在 `AnthropicProvider` 里加、只在 `Wire` 生效时加,不进 `ComposedPrompt.StablePrefix`,也不进 `PromptFingerprint`——否则切换开关会顺带改掉会话的缓存/回放身份。这是一条回归契约(头部不含厂商身份、指纹与开关无关、断言行数不变、别家适配器拿不到身份块)。缓存断点落在请求自身历史的最后一条(见「消息侧两个断点」)。压缩只追加一条新的会话级摘要并把切点前的原文替换成摘要视图,切点后的近期原文(至少 keepRecent)与继承前缀逐字节不变。

### 提供商、限速与元数据

**提供商。** OpenAI 兼容、Anthropic 与 OpenAI Responses(`POST {baseUrl}/responses`,只在提供商模型只走 Responses 时使用:内置预设里是 Meta 与 ChatGPT 订阅,自定义条目则由用户自选;请求用 `instructions` 承载系统提示、`input` 承载消息与工具调用、`reasoning.effort` 承载推理档、`store:false`;流按 `output_text.delta`/`function_call_arguments.delta`/`response.completed` 解析,七档里 `Max` 与 OpenAI 兼容一样夹到 `xhigh`)。
  - **请求体分块写、不池化**(`Providers/ChunkedBuffer`):适配器把请求体写进 80 KiB 的块(低于大对象堆阈值),按序发出并带 `Content-Length`。长会话每个工具步都重发整段历史,请求体是一轮里最大的缓冲:写进一个倍增数组再拷出时每次请求分配约 3.6 倍体积且全在大对象堆,要等完整回收(`tools/Forge.Bench -- provider.request`,1 MiB 体:3.71 → 1.36 MB/次,二代回收 26 → 0)。块**不进数组池**:响应先于请求体发完时连接仍可能在读它,复用会把别的请求的字节发出去。
 - 重试只发生在首个事件之前,阶梯与可见性见「按提供商限速」一段;`HttpClient` 必须是无限超时,改由每次读取的空闲超时(默认 120 秒)判定停滞。
  - 每次模型调用的 `MessageCompleted` 必带 `StreamElapsed`(首个输出增量→流结束,适配器读循环里以注入的 `TimeProvider`(默认系统时钟,测试可换自己的时钟)取一对时间戳,零分配;零输出为 0;一次性降级重发同样产出——它仍走流式路径,被拒的那次没有任何增量也不产出完成;缺失即适配层缺陷,不存在「未知」,绝不回退墙钟)。
  - `AgentLoop` 把它逐次累加进 `AgentInstance.StreamElapsed`(与 `Usage` 同型实例累计,`AgentTurnCompleted` 带累计值,轮份额 = 起止快照差分),并把该轮的墙钟 `StartedAt`(取得运行槽之后起表,排队等待不进任何一轮的耗时)/`EndedAt` 一并带上——App 侧**子代理**每轮分隔行的耗时与子会话 `turn_metrics` 行的起止列来自它们(根仍用自己的发送墙钟);存储层落 `turn_metrics.stream_ms`。
  - 事件另带 **`LastSeq`**(该轮末一条消息的 seq,`PersistAsync` 刚 await 完的落库值,无存储为 0)——它是转录重放的精确配对键(见 forge-app),不是事后查库的 `MAX(seq)`。
  - `ProviderConfig.Headers` 经 `ProviderHeaders.Apply` 写入每个请求(覆盖同名头),值中的 `{session}` 取 `ChatRequest.CacheRoutingKey ?? SessionId` = 会话 lineage 根(换手/分叉后网关亲和桶不变);无会话时该头不发,模型列表请求同样不发。
  - `ProviderException` 的 Retry-After 暂存于 `Exception.Data`(契约缺口,未确认是否正式化)。
  - 非 2xx 的响应体由 `ProviderErrors.FromStatus` 经 `ProviderErrorBody.Describe` 读成一句人话(`error.message` → `message` → 字符串 `error` → 折成一行的原文,再补 `(param: …)`/`(use: …)`/非泛型 `(type: …)`),原始体存 `Exception.Data[ProviderErrors.ErrorBodyKey]`;短语规则(上下文溢出、两处一次性降级)一律用 `ProviderErrors.MatchText`(可读句 + 原始体)匹配,因为字段名常常只出现在 `error.param` 里。
  - OpenAI 兼容适配器在写 wire 消息时合并相邻的同角色 `user`/`assistant` 消息:文本按序拼接、段落间空一行,`tool_calls` 保持顺序;`tool` 角色消息不合并,`system` 保持现状(系统提示词在最前,历史中的 system 消息按原位置逐条写出)。
  - 内部历史不变,序列化结果对同一历史字节稳定。

**按提供商限速(`Providers/RateLimit*`)。** 每个请求在离开之前先从一个**按提供商**的本地预算里取额度,取不到就等,而不是让服务端用 429 告诉你。预算有两个维度(请求/分钟、令牌/分钟)加一个自动化恢复间隔;数值在一份进程级策略里(`ProviderRateLimitPolicy`,由外壳经 `ProviderRateLimiter.Shared.Publish` 在启动、偏好变更与读盘后发布),桶按 `IChatProvider.Id` 分开——两家提供商是两个账号、两个窗口,共用一个桶会让慢的那家拖住无关的那家)。默认宽松(600 请求/分钟、4,000,000 令牌/分钟;某一维为 0 表示不限),它的职责不是节流,而是防跑飞:子 Agent 扇出、自动化重试、另一个会话同时恢复,都能在一秒内烧掉一整分钟的额度。全局数字之外,策略还带**按提供商 id 的覆盖**(`Overrides`/`ProviderRateLimitLimits`,每一维可单独留空继承全局、填 0 表示这家不限):它不是“每家都要填一张表”,而是给全局数字表达不了的那一种情况——自建网关、小额度套餐这类只有运营者自己知道更紧的端点;报得出自己限额的提供商不需要条目;**生效上限取“手填/全局”与“响应头所报”两者的较小者**(0 = 该侧不设限):响应头只会收紧、永不放宽手填的更严上限,所报数字存在桶旁(`ProviderBuckets.ReportedRequests/ReportedTokens`),`Publish` 重配桶时按同一条取小规则重算,不会被覆盖的 50 冲掉已报的 20。覆盖会随 `Publish` 就地重配已存在的桶,所以加了、改了、删了都在下一次请求生效。

实现要同时成立三件事:热路径零分配、不读时钟、只用一次原子操作。因此 `RateLimitBucket` 的发布状态不是“每次授权分配一个不可变对象再 CAS”,而是两个 64 位字(固定点余额 + 上次补充时间戳):补充协议是“先 CAS 时间戳赢下一个窗口,再按窗口加信用;输者按新时间戳重算自己更晚的窗口”,信用夹到容量上限,长时间空转只是把桶填满;余额在低水位以上时不读时钟(信用只与窗口和余额有关,推迟不会算错,低水位以下才补),成功路径是一次 CAS(`Take` 是 CAS 循环而不是“先减后回补”:后者在被拒的瞬间余额为负,并发的另一个请求会因为一笔只是借来的信用被拒,`Adjust` 的夹取还会多退)。`ExceedsCapacity`(单请求大于整个预算,等待也装不下,典型是长上下文)与 `NeverRefills`(空了且没有补充率或没有重置时间)一律放行;`ExceedsCapacity` 同时把桶清空(请求会被发出、提供商会计它,桶不能继续看起来是满的),且不计入“已收取”(见下),`Wait` 连同 retryTime 交回调用方。这三条由 `tools/Forge.Bench` 的 `ratelimit.acquire.*` 钉住:0 字节/次、无争用 p50 < 100 ns、8 线程共享一个桶时每次都授权,并与“同一语义、一把锁”的基线在同一循环里互测。

获取点在 `RetryingChatProvider`:它是最外层中间件,看得见每一次尝试,所以重试也计费。
 - 估算用 `ITokenCounter`(系统提示 + 消息 + 工具定义),应答回来后 `Settle` 用 `InputTokens + OutputTokens` 校正(TPM 口径计两侧修正:估算仍在请求前、只算输入——应答之前输出不存在——应答之后补扣输出;`OutputTokens` 缺失为 0 时退回只按输入,与旧版一致)。
  - `InputTokens` 仍是**完整计量输入**,三个适配器都把缓存读写含在里面(Anthropic 求和,OpenAI 形状直接传 `prompt_tokens`/`input_tokens`),`SessionUsageMath.BilledInputTokens` 正是因为这一点才减缓存得计费部分;把缓存再加一遍会让长缓存会话按两倍速吃预算。
  - `Acquire` 的重载经 `out chargedTokens` 报告实际从令牌桶收取的数(被拒、`ExceedsCapacity`、关闭都是 0),`Settle(chargedTokens, actualTokens)` 只对收取过的部分校正——没付过的估算不会在 Settle 里被退成凭空的信用。
  - 估算本身在限速关闭(或没有限流器)时整个跳过,不白数一遍提示。
  - `Observe` 用响应头校准:`ProviderRateLimit.Throttle` 给出上限、剩余与重置,桶直接被改成服务端的数字。
  - 读两类头的地方有两个:`AnthropicRateLimits`(`anthropic-ratelimit-requests-*`/`-tokens-*`,已存在)与新加的 `RateLimitHeaders`(通用 `x-ratelimit-limit|remaining|reset-{requests,tokens}`,OpenAI 和大多数兼容服务器每个响应都发,`-reset-*` 的时长方言 `1s`/`6m0s`/`1h2m3s`/`250ms` 与裸秒数都收);`HttpChatProvider.ReadRateLimit` 的缺省实现就是后者,所以 OpenAI 兼容提供商不再只能靠被拒绝来学习自己的限额,`AnthropicProvider` 覆盖时先读自己的家族、读不到再回落通用家族(OpenAI 形状的代理会转发 Anthropic 正文,却发通用头)。
  - 校准把服务端的数字写成桶的余额,并且**同时推进补充时间戳**:服务端的 `remaining` 已经包含它自己那个窗口到应答时刻的补充,不推进时间戳的话,随后一次低水位补充会把这段窗口再叠一遍、夹到容量,校准立刻被抹掉。
  - 剩余为 0 且有重置时间就 hold 到那一刻(逐次补充只会再被拒一次);被拒的用量窗(`IsRejected`)同样给 hold,因为它一次覆盖请求与令牌两个维度;一次读数里两个维度分别算出 hold 后才统一应用(有余额的维度不该取消另一维度要的 hold)。
  - **hold 有出口**:单次 hold 上限 1 小时(`Hold.MaxHold`),任何一次 `Publish`(含把开关关了再开)都清掉它;裸数字的重置值按时长处理并封顶 365 天,大于 1e9 的当 unix 时间戳(必须在未来且不超过一年),所以一个畸形的头不能把提供商永久锁死。
  - **被拒的读数一律在抛出之前上报**:`RetryingChatProvider` 在判断“重试/不可重试/额度”之前先 `Observe` 失败应答的读数(最后一次尝试、不可重试的错误、已判成额度的 429 也一样),否则下一个请求不知道窗口已被拒;反过来,**成功的应答不产生 `IsRejected` 的 hold**(`Observe(..., answered: true)`:应答本身证明请求被接受,超额通道可以让账号越过已花完的窗口)。
  - 等待放弃时抛出的 429 带的 `Retry-After` 是**还差多久**(剩余等待),不是已经睡过的加上还要的。
  - 等待超过 `_maxRetryAfter`(默认 5 分钟)不睡过去,而是抛一个带 `Retry-After` 的 429——`ProviderQuota` 于是把它判成额度、`QuotaResume` 按既有语义等重置,限速层与服务端的结论走同一条路径。
 - **重试阶梯按原因分(`RetryingChatProvider`)。** 传输层失败与 5xx 保留短阶梯(3 次尝试,0.5s 起倍增、封顶 30s);**429 走单独的过载阶梯**(`OverloadDelays`:1s/3s/8s/20s,共 5 次尝试),因为网关掉负载的恢复以十秒计,半秒退避只是把尝试烧在同一波里。
  - 抖动一律 full jitter(`[0, ceiling]` 均匀),两次同时被拒的会话不会同时回来;单请求累计等待上限 60 秒(`MaxRetryBudget`),到顶不睡、带服务端原值抛出。
  - `Retry-After` 有值时以它为准,但仍受那 60 秒约束(要 200 秒就不是抖动而是已花完的窗口;>5 分钟仍由 `ProviderQuota` 判成额度、走 `QuotaResume`)。
  - `RetryReason` 把 429 分成 `Overloaded`(无速率措辞的服务端过载)与 `RateLimited`(`ProviderQuota.IsRateWording` 命中,即分钟级限额),5xx 为 `Server`,无状态码的连接/超时异常为 `Transport`。
  - 判额度(`IsQuota`)仍在重试之前,额度类 429 一次尝试就抛出(不变)。

**等待可见**:预算等待入睡之前(预计等待 ≥3 秒、每个 attempt 至多一次)先 yield 一条 `BudgetWait(need)` 流事件,`AgentLoop` 转成 `AgentBudgetWait(AgentId, ProviderId, Wait)`——不计入「收到内容」的守卫,不影响溢出重试判定——外壳把它画成运行中轮次的一行非错误提示(`rateLimit.waiting`,含 provider 与秒数),不 toast、不落库;短于 3 秒的簿记性等待不报。**重试也可见**:每次重试入睡之前 yield 一条 `RetryWait(Delay, Attempt, Total, Reason)`(没有 3 秒门槛——重试正是“看起来卡住”的那个形状),`AgentLoop` 转成 `AgentRetryWait` 并像 `BudgetWait` 一样不计入「收到内容」的守卫;外壳画成运行中轮次的一行(`rateLimit.retrying`:provider、第 n/N 次、秒数、原因),成功也不撤这行。**自动化恢复间隔不是独立组件**:它由 `ProviderRateLimiter.ReserveAutomationSlot` 负责(每个 provider 一个 CAS 时间戳的预留:三次同一瞬间的预留得到 0、gap、2×gap),间隔进策略(`AutomationGap`,默认 10 秒),所以同一提供商的自动恢复与用户回合共享一个预算(限速关闭时 `ReserveAutomationSlot` 返回 0:那个开关同时关掉自动化间隔)。**`RetryMiddleware` 缺省(`null`)= 不限速**,不再悄悄回落到 `ProviderRateLimiter.Shared`;`ProviderCatalog` 显式传 `Shared`,所以只有外壳建出的提供商受预算约束,测试里随手 new 的中间件不会碰进程级状态。限流器内的提供商 id 区分大小写(序数比较),覆盖表的 id 从偏好到策略到桶全程保持原写法。
**提供商认证与端点。** `ProviderConfig.AuthStyle` 决定凭据怎么走:`Default`(各协议自己的约定:Anthropic `x-api-key`,OpenAI 兼容 bearer)、`BearerOnly`(OAuth 与 Copilot 用的 `Authorization: Bearer`,Anthropic 走这条时另加一个逗号连接的 `anthropic-beta: claude-code-20250219,oauth-fine-grained-tool-streaming-`)、`None`(不写凭据头,凭据全部由调用方放进 `Headers`)。`Headers` 在 `ApplyAuth` 之后逐个覆盖同名头,所以网关能用自定义方案而不是被内置方案绑死。`SystemPromptPreamble`(Claude 身份句)非空时作为 Anthropic `system` 数组里单独一块文本;声称官方身份(Wire 生效)时 billing 块在前、身份块在后(见「官方身份」),cache 断点仍在最后一块——非 Haiku 的订阅请求缺身份块会被服务端以 400 拒绝。

- **Claude 订阅凭据(`ClaudeSubscriptionCredentials`)。** 读本机 `~/.claude/.credentials.json` 的 `claudeAiOauth`;距 `expiresAt` 5 分钟内(或过期、或到期时间缺失/单位不可判)用 refresh token 向 `https://platform.claude.com/v1/oauth/token` 换新(client_id `9d1c250a-e61b-44d9-88ed-5944d1962f5e`,请求 UA 用 `axios/…`,因为带 `claude-code/` 前缀的 UA 会被限流),成功后原子写回原文件并保留全部外来字段;写回失败只记一行 Trace,不让本轮失败。**并发刷新按凭据文件全路径串行**(Windows 忽略大小写):同一文件的刷新经 per-path 信号量门控,门内重读双检避免重复刷新与写回竞态,不同文件互不阻塞(与设备码 bundle 同款串行模式)。无文件/无该节点/空 token 返回 `None`(不是异常);JSON 坏、刷新失败抛不可重试的 `ProviderException`,消息里永远不含 token。
- **额度读数(`AnthropicRateLimits`)。** Anthropic 在每个响应里报告账号用量窗(`anthropic-ratelimit-unified-{5h,7d}-{utilization,status,reset}`、`-representative-claim`、`-overage-status`),这是窗口**花完之前**唯一能看见它的地方:满了以后只有一条 429,而那句错误文本既不说明是哪个窗口也不给重置时间。解析宽容:缺头/非数字/负利用率都是 null,全部缺失返回 null(没有量表的提供商不能看起来像空窗口);`reset` 是 unix 秒,不像秒数的值丢弃而不重新解释——错的重置时间会把自动化挂到永远不会到的时刻。
 - 承载有两处:`MessageCompleted.RateLimit`(成功轮)与 `ProviderException.RateLimit`(失败轮,429 的证据只在响应头里),都是可选 init 属性,注入点是 `HttpChatProvider` 的虚钩 `ReadRateLimit(HttpResponseMessage)`;基类读通用 `x-ratelimit-*` 家族(见「按提供商限速」),自带量表的协议覆盖它,所以 OpenAI/Responses 适配器本身零改动。
  - 读数分两类,**语义不许混**:`anthropic-ratelimit-unified-*` 是订阅的用量窗(5 小时/周),`anthropic-ratelimit-requests-*`/`-tokens-*` 是 Console 的**分钟级限流**(API 密钥用),后者落在 `ProviderRateLimit.Throttle`(`ProviderThrottle`),不参与 `IsRejected`/`ResetAt`——撞上它是瞬时的,该由重试层处理,而不是被判成额度耗尽。两类重置时间的格式不同(unified 是 unix 秒,限流是 RFC 3339),解析器都接受。`ProviderQuota.Classify` **先**看读数:任一窗口 `rejected` 即配额耗尽,`ResetAt` 取该窗口的 `reset`(已过期则为 null);之后才退回文本标记与长 `Retry-After` 的推断。
 - 实测那次 429 的正文不含任何标记短语,旧逻辑只靠 `retry-after: 3240` 兜住——若某次 429 不带 `Retry-After`,旧逻辑会把它当瞬时限流重试。
- **官方身份(`AnthropicWire`、`ProviderConfig.Wire`)。** 订阅请求默认声称自己就是官方客户端,四件事一起做才自洽:`system[0]` 是 `x-anthropic-billing-header: cc_version=<版本>.<构建>; cc_entrypoint=<入口>;`(无 cache 断点)、`system[1]` 是官方身份句 `You are a Claude agent, built on Anthropic's Claude Agent SDK.`、`user-agent: claude-cli/<版本> (external, <入口>)`、`x-app: cli` 加 SDK 传输头(`x-stainless-*`、`anthropic-dangerous-direct-browser-access`、`x-claude-code-session-id`)与 `?beta=true`;`anthropic-beta` 用官方的 17 项列表而不是 OAuth 必需的 3 项。
  - **入口值同时出现在 billing 块与 UA 里**,只给一处是自相矛盾的指纹。
 - **消息侧两个断点**:`CacheHint.StableBoundaryIndex` = 托管历史最后一轮的索引(折叠块与已完成轮的 entry,每次请求字节相同),`CacheThroughMessageIndex` = 请求自身历史的**最后一条**（在承载消息与动态尾加进来**之前**就算定，所以承载消息与动态尾不在断点内）。前者是换轮后唯一还稳定的字节边界——没有它,新的一轮找不到可读回的缓存点。后者不取倒数第二条：最新一条（通常是刚返回的工具结果）是一次请求新增最多的内容，断点落在它前面，它先按全价计一次、下一请求再按缓存写入价计一次。两个消息断点加 system 的一个(声明身份时 preamble 与主块各一个,共两个),最多正好是 Anthropic 的四个上限,再加一个就是 400。
  - 缓存形状也对齐实测:identity 块与主 system 块各带一个 **`ttl: "1h"`** 的断点(官方就是 1 小时;5 分钟的断点会在一轮对话的两次请求之间过期,等于把同一前缀的写入付两遍),**工具数组不带断点**(官方不在那里打点,它在两个 system 块上打),消息断点仍是最后一条;billing 块永远无断点。
  - `anthropic-beta` 取**本机 CLI 自己报的那一份**(见下),因为这份表本身随版本与特性开关变——同一台机器连跑三次,官方自己报出 12/13/14 项不等,冻结一份必然会与我们声称的版本不一致;`accept: application/json` 也对齐。
 - **缓存形状只有一套,与凭据无关**:两个 system 块 1 小时、工具数组不带断点(断点即前缀,最后那个 system 断点已经把工具一起缓存了,官方也不在那里打点)、消息末块 1 小时;API 密钥请求为此声明 `extended-cache-ttl-` 这一个 beta(它不声称客户端身份,但同样要声明自己真正用到的长缓存);**寿命由 `CacheHint.Ttl` 一处决定**(`null`/`"1h"` → 1 小时,`"5m"` → 不写该字段、用服务端默认),system 块与消息块永远取同一个值——两边取不同值只会让同一段前缀按两种价格各写一次。
  - 策略在 `AgentLoop.ResolveCacheTtl`:`"5m"`/`"1h"` 直用;`"auto"`/null 先 5 分钟,一旦本实例两次请求的间隔 ≥ `AgentOptions.CacheTtlPromotionGap`(默认 5 分钟,即短寿命自身的过期点)就在**下一次写入**时永久升到 1 小时。
  - 判据是价格:1 小时写入 2×、5 分钟 1.25×、读取都是 0.1× 且读一次就续命,所以不出现 5 分钟以上停顿的会话(无人值守、连续回合)用 5 分钟严格更省,出现一次 5–60 分钟停顿后 1 小时就开始省;升档只发生在缓存本来已过期的那一刻,所以不多付一次写入,降档永不在会话中途发生(那会强制一次写入)。
  - 生效值经 `AgentContextMeasured.CacheTtl` 上报给外壳。
  - 身份声称(billing 块、UA、`x-app`、SDK 头、`?beta=true`)仍然只在 `BearerOnly` + `Wire` 下发生——一个 API 密钥没有可声称的客户端身份。
  - 这样两套代码只有"是否加身份块",不再有两套缓存配置。
 - 入口的**默认值由实测定**:在本机 Pro 账号、opus-5.5 上,形状完全一致只换标签,`sdk-cli` 每推动 5 小时窗口 0.01 只需 31–33k token,而 `cli`、`claude-vscode`、`claude-desktop-3p` 需要 62–68k(两趟反序复现),所以默认是 `sdk-cli`。
  - 这与公开报告的方向相反(报告称 SDK 标签更贵),因此这条实测、连同 haiku 上三臂无差别的结果,都写在这里作为默认值的证据,而不是把报告当成结论。
  - **分类不是加权轴**:`cli`(`claude_code_cli`)与 `claude-vscode`(`claude_code_vscode`)分类不同却成本相同,说明起作用的是标签取值本身;`cc_entrypoint` 是唯一发出去的标签,`claude_code_*` 是官方客户端内部映射的分类,任何客户端都不会把它写在线上。
  - **此处修正本 spec 先前的一句判断**:身份块并**不是**必须在 `system` 的第一块——真实顺序是 billing 块在前、身份块在后,实测带着 billing 首块的请求被正常受理(429 而不是 400)。
  - **身份与提示词必须说同一件事(`BuiltInPrompts`)。** 索取官方身份时,系统提示用 `BuiltInPrompts.System`(首句 `You are a coding agent…`,不自报产品名);用户在 `claudeWire` 里关掉后改用 `SystemNamed`(首句 `You are Forge, a coding agent…`),因为那时自称 Forge 才是诚实的而不是自相矛盾的。 Ground rules 里的脚本条(C#、不留“项目语言”例外;有 `run_code` 才点它的名)属 system 层,全树共享,改它清一次前缀缓存;`PromptAndToolSetTests` 断言它不含 `bash`/`shell` 与 `unless the project`。
  - 两份文本**除首句那个名字外逐字符相同**(由测试钉住),否则切换开关会顺带改掉 Agent 的规则。
  - 哪一份生效由 `AgentRuntimeServices.ClaimsOfficialIdentity` 给出(App 从 `ProviderCatalog.ClaimsOfficialIdentity` 取:**`claudeWire` 生效且确实连着一个 `claude-subscription` 提供商**,两条件同时成立才声称;只有 API 密钥的安装不声称);用户自己给了 system 模板文本时两者都不参与。
  - **beta 被拒时降级一次,不失败**(`HttpChatProvider.CanDegrade`/`Degrade`)。
  - 服务端或网关可能拒绝我们声明的某个 beta(典型是 `anthropic-beta: unknown value …` 的 400):那说明请求要的比账号给的多,不是请求本身错,所以 `StreamAsync` 用同一份 `ChatRequest` 重建一次 body 再发——beta 缩到订阅必需的 3 项、API 密钥则一个都不发、`ttl` 不写(退回服务端默认 5 分钟),身份块与缓存断点位置不动。
  - **只降级一次**:第二次 400 是真正的错误。
  - 降级成功后按 `Id|AuthStyle|入口` 记进进程级备忘,后续实例不再多付一个往返;`AnthropicProvider.ForgetDegradations()` 供账号或设置变更时清空。
  - 降级必须可见:`MessageCompleted.Notice` 带上解释(丢了什么、代价是什么),`AgentLoop` 把它转成 `AgentNotice` 事件,外壳以 toast 呈现——静默降级等于把成本变化藏起来。
  - `ProviderConfig.Wire` 为 null 时请求与旧版字节完全一致(无 UA、无 billing 块、OAuth 三项 beta、无查询串),该不变量由测试钉住。
  - **`cc_version` 的两段来自不同地方(`ClaudeCliProbe`)。** 版本是稳定量:读本机 CLI(`claude --version`,实测 0.19 秒;按 PATH → WinGet 链接 → `~/.claude/local` → VS Code 扩展内置二进制的顺序找),在保存提供商时写进 `claudeWire.version`。
  - 后缀**不是构建号**,不能存进配置:实测同一二进制、同一凭据(credentials 文件的 mtime 未变)先后报出 `68a`、`d83`、`da9`,随目的地/时间变化,且不在二进制里(不是文件 sha256、不是 git sha/build time/版本串/token 的哈希,也没有字面量),所以它只能在发请求时现问一次:`TryReadBuild` 起一个 127.0.0.1 监听口,把 `ANTHROPIC_BASE_URL` 指向它跑一次 CLI,从它自己构造的请求里读出 billing 块就立刻杀进程(不杀的话实测会挂到 91 秒)。
  - `Lazy` 每进程只问一次、失败即空;settings 里的 `build` 只是可选的钉死值,钉了就不再问。
  - 那条 loopback 请求的头部带着用户的 OAuth token——探针只从**请求体**里取 billing 块,头部一律不复制、不记录、不落盘;读不到就是 `cc_version=<版本>;`(省略点号段),而不是拿常量冒充。
- **GitHub Copilot(`CopilotAuthentication`)。** 设备码 `POST https://github.com/login/device/code`(client_id `Iv1.b507a08c87ecfe98`,scope `read:user`)→ 轮询 `POST /login/oauth/access_token`(pending/slow_down 返回 null,其余错误抛)→ `GET https://api.github.com/copilot_internal/v2/token` 换会话 token(`Authorization: token <ghu_…>`,带 `Copilot-Integration-Id: copilot-chat` 与 `Editor-Version`/`Editor-Plugin-Version`),会话 token 约半小时有效、`IsValidAt` 留 60 秒余量。这是非官方客户端用法,界面必须如实标注。
- **模型列表(`ProviderModelListing`)。** 原先在 App 的 `/models` 解析搬到这里。地址由协议决定(`ListRequest`):Anthropic 的消息路径带版本段(`{base}/v1/messages`),所以它的列表在 `{base}/v1/models` 并显式要 `limit=1000`(该端点默认每页 20 条,不显式要全量会在模型变多后静默截断;实测该值被接受),其余协议就是 `{base}/models` 且不带查询串。订阅登录的凭据与 API 密钥列同一端点(密钥路径按 Anthropic 公开文档与同一段头构建代码,未在本机实测);调用方给头,20 秒链接超时(超时抛 `TimeoutException`),按服务端顺序去重;上下文窗口认 `context_length`/`max_context_length`/`top_provider.context_length`,价格认 `pricing.prompt|completion|input_cache_read|input_cache_write` 的**每 token** 值并换算成每百万 token。
- **内化落点(`Providers/Internal/ChatProviderPipeline`)。** 参照 microsoft/agent-framework(`Microsoft.Extensions.AI` 的 `ChatClientBuilder.Use`)的**中间件管道形状**:端点只管协议,重试作为最外层中间件(`RetryMiddleware` 就是 `RetryingChatProvider` 的管道包装)。没有逐字拷贝上游文件,也没有引入它的 OpenAI/Anthropic SDK 客户端——本适配器直接讲 wire 协议;provenance 记在 `src/Forge.Core/THIRD_PARTY_NOTICES.md`。
- **预设(`ProviderPresets`)。** 纯数据:协议、base URL、环境变量、文档链接、种子模型、是否支持 `/models`。它是"便捷接入"的唯一来源,不参与运行时判断;某个预设被删后旧配置仍按自己的 URL 工作(降级为自定义)。

**模型元数据与用量换算(`Providers/`)。** 没有内置的价格表:链是 **目录快照 → provider 上报的元数据 → 用户 `settings.json` 的 `providers[].modelMeta`**(`ModelMetadataResolver.Resolve`),逐字段合并(`ModelMetadata.With`),任何一半未知就保持未知,绝不补 0--离线时跑不了 agent,需要价格的时刻一定有网,而编译期的旧价只会悄悄错。
  - 目录快照来自 models.dev 的 `api.json`:`ModelCatalogParser` 把它读成紧凑的 `ModelCatalogSnapshot`(`limit.context`/`limit.output`、四个价格、`modalities.input`、`reasoning` 与其 `effort` 档位),`ModelCatalogFetcher` 用存下的 `ETag` 发条件请求(304 即"无需更新")并在超时/状态/形状失败时返回消息而不是异常,`ModelCatalogJson` 负责 `model-catalog.json` 的读写(损坏或版本不同即当作没有快照)。两个读取都顺着 `Utf8JsonReader` 前向读(`CatalogReader`),不建 `JsonDocument`,与属性顺序无关;下载按块读进 `ChunkedBuffer` 再按分段序列解析,不拼成一个大数组;推理档位按位集合取共享列表。实测(`tools/Forge.Bench -- catalog.`,5.7 MB 上游、9.6K 模型):每次刷新 29.3 → 8.6 MB、每次启动读缓存 11.6 → 2.7 MB。
  - `ModelCatalogView` 负责查:`ModelIdRules.Normalize` 归一化 id(小写、去掉 `vendor/` 前缀与 `:free`/`-latest`),先按"预设 → 目录提供商"映射取该提供商自己的条目(同一模型各网关价格不同),映射不到预设的先试提供商**自己的名字**:id 或显示名 trim+小写后与某个目录提供商键相同的,直接用该家的条目——名字是用户对"我在跟哪家网关说话"的声明,聚合商转列的同名模型(推算值,如 openrouter 给 glm-5.3 的 943718)争不过网关自己上报的条目;名字也无人认领的自定义提供商才按模型 id 全局兜底(一方优先序,首方优先、网关先于聚合商),id 匹配是"精确 → 最长已知 id + 快照后缀(`-yyyyMMdd`/`-vN`/`-latest`)→ 包含",版本号递增(`gpt-4o` → `gpt-5`)不继承。
  - `SessionUsageMath` 全是纯算术:缓存命中率以 `InputTokens` 为分母(OpenAI 兼容的 `prompt_tokens` 与 Anthropic 的 `input + cacheRead + cacheWrite` 都把缓存折进输入)、计费输入先减去缓存、每个 token 数夹到 ≥ 0 后按每百万单价计费、窗口占比夹到 0..1。
  - 展示层(百分比、`9% / 1.0M`、`$0.041`)与它无关,见 forge-app 的会话输入框一节。
 - **1h 缓存写计价(定案)**:`CacheWrite1hTokens` 是 `CacheWriteTokens` 的子集(Anthropic 回包 `cache_creation.ephemeral_1h_input_tokens` 是 `cache_creation_input_tokens` 的分解,契约见 `Forge.Abstractions/Messages.cs`),计价时 5m 余额 = 总量-1h 按缓存写价(1.25×),1h 部分按 `2 × 输入价` 单列计(命名常数 `OneHourCacheWriteInputMultiple`,依据是 AgentOptions 缓存升档论证与用户可见悬停文案的既有知识);声明多于总量的 1h 被夹回总量。
  - `MessageJson` 补 `cache_write_1h`(仅 >0 写、缺键读 0)不升 schema;重放求和含第五字段。
  - **剩余限制**:`last_seq` 列出现之前的旧行无位置、不配对(各段读「—」),不猜不回填;两种 v11 库变体(有/无 turn_metrics 表)以表存在性区分;失败轮中已落库消息的 usage 在重放时计入而实时条带不计(微小正向漂移,与失败轮 NULL 口径并存)。

### 提示词模板

- **提示词模板(`Prompts/Templates/`)。** `PromptTemplateRegistry` 收编译期内置模板(Core 的四个 Agent、四个命令、`system`/`handover.summary` 两个槽位;组合根可 `With` 追加自己的槽位),`PromptTemplateStore` 按三层来源读写 `<种类目录>/<id>.md`（层见 `forge-architecture`「提示词三层」）,`Resolve` 得到不可变的 `PromptTemplateSet`(命令、Agent 定义、槽位文本;`FormatSlot` 单次替换 `{名字}`,`TryExpandCommand` 展开 `/名称 参数`)。frontmatter 由手写的 `PromptFrontmatter` 解析(无 YAML 库,AOT 安全)。`AgentHostOptions.Templates` 提供 `handover.summary`（终结模板与摘要级压缩都已退役，不再有 `turn.completion`/`compaction.summarizer`）;`PromptComposer` 把 `PromptLayers.System` 当作完整系统层(即生效的 `system` 槽位),空时回落 `BuiltInPrompts.System`——此前它总把内置文本再拼在前面,调用方又传了同一段内置文本,系统层重复了两次。**系统层之后固定插入 `# Artifacts` 段(`BuiltInPrompts.Artifacts`)且不可覆盖**:产物写 `.forge/context/` 的哪个子目录(`reports`/`mockups`/`data`/`attachments`/`_work`)、**清单之外的种类也仍然只落在这棵树下**(自己再开一个子目录,不放仓库别处)、路径即用户入口(不重复正文)、**回答本身就是文档(且该 Agent 持有写工具)时落 `reports/` 并只留路径**、就地更新不删不移、绝不写临时目录、用户指定别处则从命。`attachments/` 由 App 在发送回合时写入(附件副本)。它是独立小节而不是系统文本的一段,所以替换 `system` 槽位只换身份、不丢产物契约;段内目录名由 `Forge.Abstractions.WorkspaceLayout` 常量插值,与 `WorkspaceSeed` 建出的目录同源;它**刻意不复述** `BuiltInPrompts.System` 的既有规则(spec 是事实源、最小改动、先读后改、跑项目检查、结论先行与省略执行细节),也不设篇幅上限。这段是固定字节:改动等于一次性清掉所有会话的前缀缓存。Agent 以名称派生,名称即身份:内置 Agent 的覆盖文件不得改名,用户 Agent 不得占用内置名或内置 id,空 `tools` 列表无效;`PromptTemplateSet.ResolvedAgents` 给出每个 Agent 的模板 id(设置键)与 `thinking` 是否由文件显式给出。`Read` 拒绝超过 `MaxFileBytes`(256 KiB)或非 UTF-8 的文件。**合成本身只有一条规则**:同种类同 id 时高层替换低层,`mode: append` 时高层正文接在低层合成结果之后(空一行)、没写的元数据继承;合成从链上最后一个 replace 成员开始(内置算 replace)。

### 模型名解析

- **模型名解析（`Providers/ModelResolver.cs`）。** 都匹配不上时 `Suggest` 按字母数字词共享数（再按长度差）给至多 5 个最接近的 id，只作提示、不参与解析——生产中 `luna-6.1` 猜了四次才拿到 `gpt-6-luna`。

**Web 工具(`Tools/Web/`)。** `WebFetchTool` 只取 http/https,默认拒绝回环、私网、链路本地地址(`AllowPrivateNetwork` 每次调用现读),重定向手动跟随且每跳重查(最多 5 跳),正文上限 5 MB,超时 30 秒,HTML 经 `HtmlToText` 转成纯文本后按长度截断。
  - 私网判定以连接时为准:App 给它的 `HttpClient` 来自 `NetworkStack.CreateHandler`,`AddressFilter` 在 `ConnectCallback` 里检查实际拨号的地址,拒绝时抛 `NetworkAddressRefusedException`,工具把它报成与预检相同的私网拒绝,因此 DNS rebinding 无效;请求前的解析预检只在请求走代理时保留(经 `ConnectsDirectly` 判断,代理连接看不到目标地址),直连时跳过以免重复解析。
  - `WebSearchTool` 走可替换的 `IWebSearchBackend`(Exa、Tavily、DeepSeek、Brave、SearXNG),每次调用经工厂现取后端,未配置时返回“请让用户在 Web 工具设置里配置”的失败结果;App 只在有可用后端时注册它,并在各会话回合开始时按设置增删(见 forge-app 的 Web 工具设置),工厂现取后端是回合中途后端被移除时的兜底。
  - Exa 是唯一无需任何密钥就能用的后端,有两条路径:配置了密钥时 POST `https://api.exa.ai/search`(`x-api-key`,结构化 JSON,`contents.text.maxCharacters` 取正文);无密钥时 POST Exa 公共 MCP 端点 `https://mcp.exa.ai/mcp`,单次 JSON-RPC `tools/call`(`web_search_exa`,`objective` 由查询合成),免 `initialize`、免 session,回复是 SSE,正文是 `Title:/URL:/Published:/Author:/Highlights:` 文本区块,按 `---` 分行取标题、URL 与 highlights(每条截断 600 字符)——这个无密钥路径是“开箱可用”的唯一实现,依赖对方文本格式,格式变更时只会返回无结果而非静默错误。
  - DeepSeek 走 `POST https://api.deepseek.com/v1/tools/search`(Bearer,`need_content` 恒 false),结果取长 `summary`、空时回退 `snippet`。两者由 App 作为外部工具注入,默认策略为“询问”。

**网络(`Net/`)。** `NetworkStack` 实现 `INetworkStack`,是全部出站 HTTP 的唯一来源(提供商、模型列表、models.dev、MCP HTTP 传输、Web 工具;`HostClient` 的本机 IPC 不经过它)。
  - `Apply` 原子替换设置并触发 `SettingsChanged`,之后新请求即按新设置走;`CreateHandler` 返回 `SwappableNetworkHandler`(包一层可替换的内层 `SocketsHttpHandler`,`Proxy` 与 `ConnectCallback` 仍在每次连接时读当前设置):`Apply` 只在设置确实不同(逐字段比较,列表按元素)时递增路由版本,各包装器在 `SettingsChanged` 上换一个新内层(同一份 `NetworkHandlerOptions`,`AddressFilter` 等原样带上),所以已建的客户端无需重建,旧连接池不会被新请求复用,设置相同的 `Apply` 不换。
  - 请求路径无锁:volatile 读当前代、CAS 递增在途计数、经 `HttpMessageInvoker.SendAsync` 发送、返回(收到响应头)时递减;换代在锁内先发布新代再退役旧代,旧代在途计数归零时由最后一个请求(没有在途请求时由退役方)恰好释放一次,不用定时器也不设宽限期,在途请求不会遇到已释放的内层,退役的内层不泄漏;已收到响应头、仍在读取的响应体不计入在途(释放 `SocketsHttpHandler` 只关空闲连接,使用中的连接用完才关)。
  - 包装器释放时释放当前内层并取消订阅 `SettingsChanged`(事件不持有已释放的包装器),之后的请求抛 `ObjectDisposedException`。
  - `PooledConnectionLifetime` 仍为 5 分钟,只用于刷新 DNS TTL。
  - 代理:`system` 用 `HttpClient.DefaultProxy`,`none` 直连,`manual` 用 `proxyUrl`(http/https/socks4/socks4a/socks5,userinfo 转为凭据并从 URL 去掉),`proxyBypass` 支持 `*`、`*.域名`/`.域名`(含自身)、精确主机与 IP,回环与 `localhost` 恒直连;manual URL 无效时回退到 system。
  - DNS:`system` 走 `Dns.GetHostAddressesAsync`;`servers` 是手写的 RFC 1035 客户端(`DnsWire` 编解码,A 与 AAAA 并发查询,UDP 先发、TC 置位改 TCP,按服务器顺序逐个尝试,超时或 SERVFAIL/REFUSED 换下一台,NXDOMAIN 立即失败;校验事务 id 与问题段,忽略伪造或错位的报文);`doh` 按 RFC 8484 POST `application/dns-message`(id 为 0,只允许 https,回复上限 64 KB)。
  - 两者共用按 TTL 过期的 `DnsCache`(默认容量 256、maxTtl 1 小时;TTL 0 不缓存,失败不缓存,容量满时先清过期项再逐出最早到期项)。
  - 解析失败抛 `DnsResolutionException`(`SocketException` 子类,带主机名)。
  - 连接只在直连时解析并过滤:`ConnectCallback` 的端点等于请求 URI 的主机与端口且不是 CONNECT 时视为直连,先解析(IP 字面量不解析),逐个地址过 `NetworkHandlerOptions.AddressFilter`,全部被拒抛 `NetworkAddressRefusedException`(`Find` 沿内层异常链查找);走代理时端点是代理本身,目标由代理解析,不做过滤。
  - `CreateResolver(candidate)` 按候选设置造一次性解析器,供设置页“测试”使用而不应用。
  - `NetworkSettingsRules` 是设置校验的唯一实现(服务器、DoH URL、代理 URL、绕过模式、`Problems`),App 的存储与设置页都调用它。
