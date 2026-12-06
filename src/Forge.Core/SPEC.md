---
id: forge-core
type: module-design
title: Forge.Core
parent: forge-architecture
depends-on: [forge-architecture]
---

# Forge.Core

Agent 循环、模型提供商、提示词合成、SubAgent 调度与会话存储。只依赖 `Forge.Abstractions`;不含 UI、Git、MCP、插件加载。

## Rules

- **R1** 只依赖 `Forge.Abstractions`、BCL 与 Microsoft.Data.Sqlite;不含 UI、Git、MCP、插件加载。
- **R2** 审批策略按序判定:精确工具名规则 → 只读免问 → 档位 `All` → 调用方算好的 `Scope == InsideWorkspace` → `Ask`。
- **R3** 没有审批处理器时按拒绝处理。
- **R4** 系统提示词只含字节稳定前缀;工具定义的内置固定段按声明顺序(`bash` 在文件工具之后),条件段与外部段按名称排序,外部工具增减只改尾部。
- **R5** 动态信息只作为末尾一条临时 user 消息,不落库、不进历史。
- **R6** 取消时每个待决工具调用都补一条“已取消”结果,历史始终合法。
- **R7** 不自限长度的工具结果超过当前转存阈值(`chatArtifactSpillChars`,4,000–256,000,默认 16,000 字符)时转存 Artifact,上下文留头尾预览与可直接照抄的读取收据;`IBoundedOutputTool` 与 `read_artifact` 不转存。
- **R8** `spawn_agent` 拒绝没有 `tools` 列表的 Agent;深度 2 的 Agent 不再派生。
- **R9** `extension_*` 工具只对根 Agent 可见、可调用。
- **R10** SQLite 是消息的唯一事实来源,返回 seq 时已落盘;摘要行只追加不改写。
- **R11** forge.db 时间戳只存 `"O"` 规范文本,读取严格。
- **R12** Turn ledger 写失败永不连累回合;harness 终止的轮只记本轮自己流出的文本。
- **R13** 出站 HTTP 只经 `NetworkStack`;`web_fetch` 默认拒绝回环、私网与链路本地地址。
- **R14** 请求体的分块缓冲不从池中租借。


## 边界

- 对外契约在 `Forge.Abstractions`;Core 的实现类通过这些接口被组合,审批弹窗、工具实现、工作区由上层提供。
- 审批:Core 只做策略求值(`IApprovalPolicy`)并在需要时调用 `IApprovalHandler`;没有处理器时按拒绝处理。
- 外部依赖仅 BCL 与 Microsoft.Data.Sqlite。

## 子规格

- [forge-core-sessions](Sessions/SPEC.md) — 会话、TODO 与门禁、自动化。
- [forge-core-loop](Loop/SPEC.md) — 循环与工具面、托管上下文、轮末收尾、工具交互。
- [forge-core-providers](Providers/SPEC.md) — 提供商、缓存与限速、提示词模板、模型名解析、web 与网络。
- [forge-core-storage](Storage/SPEC.md) — 存储与迁移。

## 未决

- 请求的令牌估算用 `ApproximateTokenCounter`(按字符类别加权:拉丁/代码/空白每字符 2 单位、CJK 汉字/假名/谚文/全角每字符 5 单位,8 单位 = 1 token,即拉丁 4 字符/token、CJK 约 1.6 字符/token),与分批预算同一口径;真实用量在应答回来后经 `Settle` 校正,所以估算偏差只影响一两个请求的提前等待,不会累积。

- 事件通道保持无界(决定):`AgentHost.RunAsync` 的 `Channel.CreateUnbounded<AgentEvent>` 不加背压、不丢事件;UI 合并在 App 侧由 `FrameCoalescer` 实现,见 forge-app。
- 不响应取消的工具要等其返回才真正停止。
- **一轮没有请求数上限。** 一轮一直跑到模型自己回答、用户停止、出错或无进展收尾;它自身的增长由「轮内收缩」约束,不靠按请求数截断。取舍依据:Claude Code/Codex 默认不设轮次上限、靠轮内压缩撑长任务,Cursor 去掉了 25 次调用上限;Gemini CLI(100)与 OpenHands(500)撞上限即停,但它们的停止同样另有循环检测兜底——真正该停的是“原地打转”,不是“做了很多步”,固定请求数会把长任务从中间切断。
- **无进展收尾。** 连续 `NoEvidenceTurnLimit`(默认 3,0 关闭)个批次“没有新证据”时,先在该批最后一个工具结果末尾追加一行 harness 提示(说明原因、要求换方法或带着已有结果作答,写进存储的就是这条结果;该结果的 `AgentToolFinished` 已发出,所以另发 `AgentToolResultAmended`,实时卡片与重开后显示同一行,调用与结果计数不重复),下一个批次仍没有新证据就正常结束并返回已产出文本(尾部一行停止原因,同时作为一条 assistant 消息落盘并流式发给 UI,台账 `stalled`)。“没有新证据”只两种形状:批内每个调用连同结果(名字、参数、成败、结果逐块比较——图片按数据而非占位文本,同尺寸的不同截图不算重复)都与本轮前 4 个批次中的某个调用相同——抓住 A,A 与 A,B,A,B 这类周期 ≤4 的循环(4 是轮内收缩最多保留的批次数;阶梯降到更少时不随之缩短:收走后重读一次是取回原文,单独到不了上限,而连续重读刚被收走的内容说明这一轮要用的东西已装不进窗口,没有请求数上限,只能由提示与收尾结束它);或批内每个调用都是 `grep`/`find`/`ls` 且每个结果都是“没有命中”(`no matches…` 或 `(empty)`)。判第二种形状时 `run_code` 被它的内层调用替换(脚本里的搜索就是本批的搜索);一个没做任何内层调用的脚本只是计算,不算“搜索落空”。结果变了就是新证据:编辑后重跑构建、轮询到新输出都会清零,同一个失败原样重复才计入;steering 落地归零;到收尾那一刻若有排队的后续指令,先送达并继续。
- 内置 Agent 的工具白名单未含 `todo`(加入会改动其可缓存工具集),目前只有根 Agent 可用。
- 评审方式已接线（`git` 分区）：`reviewMode` = `subagent`（默认）/ `manual`；`reviewAfterStepCommit`（默认关）在步骤提交成功且模式为 subagent 时，把一条带 `step_id` 的 `request_review` 请求交给该会话（空闲起一回合、忙则进草稿，绝不背着用户起第二回合）。评审结论被步骤完成门禁读取并持久化到 `step_review_verdicts`，计划面板按步骤只读显示它，`pr_create` 不读取它。
- Artifact 转存阈值、keepRecent 默认值与摘要文件清单的两个字符预算(4000/8000)都未经使用验证(前两项现分别由 `preferences.chatArtifactSpillChars`/`ChatArtifactPreviewChars` 与 `compaction.keepRecentTurns` 覆盖);清单预算没有设置项,按长会话实测再调。
- 文件追踪只认 `read`/`edit`/`write`/`delete`/`copy`/`move` 的工具参数；`grep`/`ls`/`find` 与插件工具不产生条目。
- 分批预算按 4 字符/token 折算,对中文等高密度文本偏乐观,0.6 的窗口份额是余量;旧 Turn Context 的合并依赖摘要模型遵从指令,代码只保证正式标题不叠加。
- `search_history`/`read_history` 只看本会话自己的消息。`read_history` 的普通读取按条目边界分页(budget 处停下、给一条可照抄的 `next` 指针),但**单条消息超过 200,000 字符时仍被截断**:单条没有“下一个条目”可续,提示的 "narrow the range" 也切不开它,越出的尾部只能靠 Spill 后的 Artifact 分片读,(未修)——分页解决的是“多条装不下”,不是“一条装不下”。
- Tavily 的 Bearer 认证方式未经实测。
- Exa 公共 MCP 的匿名限额与可用性未量化实测(已实调成功);其文本区块格式与 DeepSeek Search 的字段映射未经长期验证,DeepSeek 的 Bearer 鉴权也未实测(无密钥)。
- 网络栈:socks4(非 4a)代理由 .NET 在本机用系统 DNS 解析目标;DoH 服务器自身的主机名用系统解析器解析(写 IP 形式的 URL 可避免)——两者是平台/协议限制,不在 Core 修,App 的网络设置页对这两种输入给出内联提示;代理服务器地址本身不过地址过滤。
- `web_search` 的有无在 App 的会话回合开始时同步;正在运行的回合直到结束都保留开始时的工具集,其间后端被移除由工具每次调用的后端读取兜底(返回“未配置”)。
- 多个 `ask_user` 并行调用由 App 层按会话串行展示(见 `Forge.App/SPEC.md`),Core 不感知。
- 限速的未决项:(1) hold 的出口目前只有 1 小时封顶与“发布一次策略”,没有 UI 上的显式“忽略服务端的 hold”;(2) `Calibrate` 假定 `x-ratelimit-limit-requests` 是**每分钟**上限——OpenAI 的头确是 RPM,但某些兼容服务发的是日/小时限额,会被当成分钟桶(偏松不会误锁,但偏紧的口径错误无法识别;定为 P3:后果是多余的 429、由 `Retry-After` 与额度流兑底,不改代码,后续如修,方向是 reset 时长 ≤2 分钟才把 limit 入补充率、否则只取 remaining/reset 做 hold)。
- 额度读数目前只覆盖 Anthropic:非 Anthropic 提供商的订阅额度读数(Codex 用量端点;OpenAI 通用 `x-ratelimit-*` 已作为分钟级限流读数接入)、设置页“已连接”行的额度摘要、额度历史曲线与跨会话持久化均未做;配额横幅文案改造(说清 5h/周/超额)待用户选择。
