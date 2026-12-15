---
id: forge-io-antigravity
type: submodule-design
title: Forge.IO · Antigravity 委托通道
parent: forge-io
---

# Forge.IO · Antigravity 委托通道

把一件任务交给官方 Antigravity CLI(`agy`,走 ACP stdio)的工具,以及它在这台机器上运行所需的协议代码。协议形状内化自 CodeAlta 的 `src/CodeAlta.Acp`(BSD-2-Clause,见 `../THIRD_PARTY_NOTICES.md`)。

## Rules

- **R1** 工具只在 `agy` 可发现时存在(PATH → `%LOCALAPPDATA%\agy\bin`);未安装时工具与目录行都不出现。
- **R2** 通道只说 ACP stdio:不读 Antigravity 凭据、不直连 `v1internal`。(manual)
- **R3** 一个 Forge 会话一个惰性子进程与一个 ACP 会话;`session/prompt` 串行;随会话释放,连接结束后下次调用重启。
- **R4** 每个 `session/request_permission` 走宿主策略:Allow 直接答、Ask 出卡、无 handler 或无人值守即拒绝;运行结束即撤回未决卡;这类卡不产生目录授予。
- **R5** 工具调用本身恒 `InsideWorkspace`;动作边界按 `kind` 与地点判定:execute 看命令行片段、其余看 `locations`,读不出目标即域外。
- **R6** `model`/`thinking` 的合法值只来自会话 `configOptions`;组合 id 按最长基名前缀拆分,显式 `thinking` 覆盖它自带的档位;模型不提供的档位即拒绝并列出可用值;覆盖只对本次调用生效,结束(含失败)后恢复。
- **R7** 取消与超时先发 `session/cancel`,宽限后杀整棵进程树;连接结束令所有未决请求失败。
- **R8** 输出按行按字节读,单行上限 32 MiB;超限即连接失败,不无限增长。
- **R9** 额度只来自 `agy usage`:后台、单飞、至少 1 分钟节流、失败保留旧读数;读数带读取时刻;失败原因像额度时强制读一次并进失败文本。
- **R10** 委托属于「可能改树」的调用:该轮 `[changed]` 与评审闸门看见它改的文件。

## 为什么是 ACP,不是 `agy -p`

实测(agy 1.5.28,2026-12-15):`-p` 把 agy 自己的工具审批直接放行——同一回合的 `write_file` 与 `run_command` 都没有询问就执行了,行为还随本机 agy 的 TURBO/授权设置变化,Forge 无法介入;`agy acp` 把同样的动作发成 `session/request_permission`,客户端 deny 时动作不执行、tool_call 记为 failed、回合正常结束。ACP 还给出 `-p` 没有的四样东西:`session/cancel`、`configOptions`(模型与思考档)、`tool_call` 事件、每轮 usage。成本上,`-p` 每次新进程约 13k input、0 缓存;同一个 ACP 会话的第二次 prompt 实测 2,298 input + 9,869 缓存读、3.4 秒。

## 进程与会话

- **惰性、每会话一个。** 第一次委托才启动,一个子进程承载一个 ACP 会话;`fresh` 关旧会话再开新的。子进程与读数都随 Forge 会话释放(异步,UI 线程不等它死)。
- **宿主重建不重启会话。** 通道活在 `SessionRuntime` 上而不是 `AgentHost` 里,提示词重载只换宿主。
- **串行。** 一个 ACP 会话一次一个 prompt;第二个调用在门里等,并在进度里报“正在等待”。
- **上限。** 总时长 `AntigravityOptions.TurnTimeout`(默认 60 分钟);取消先发 `session/cancel`,宽限 10 秒仍不结束时杀整棵进程树;连接 EOF/崩溃使所有未决请求以 `AcpConnectionClosedException` 失败。
- **读取。** stdout 上的 NDJSON 按字节读,单行缓冲上限 32 MiB;stderr 只留最近 40 行×1000 字符进错误文本,同时写日志。

## 审批桥

- 每个动作合成 `ApprovalRequest(antigravity, args, Execute 或 Write, 工作区, scope)`,与 `shell`/`write` 走同一条 `IApprovalPolicy`;Ask 时交给会话的 `IApprovalHandler`,无 handler(脚本宿主)或无人值守回合即拒绝。
- **域外卡不给目录授予。** `OutsideDirectoryGrants.Offer` 对 `antigravity` 直接返回 null:一次「允许这个目录」只对参数界得住触达的工具成立,而这层是另一个 agent 的工具调用,一条命令可以写到任何地方,授权会放大成整目录。
- **agy 自己的设置先于客户端。** 它的 preset/全局授权在客户端被问之前就放行了某些动作(本机 TURBO 下实测写文件可以不出现在 `request_permission` 里)。此时 Forge 没有可判的动作,但转录里仍有 `tool_call` 事件;这是边界,不是缺陷。

## 模型与强度

- 会话 `configOptions` 是唯一事实源(不抄一份会过期的模型表)。`model` 接受基名(`gemini-4-carbon`、`claude-opus-5-5`)或 `agy models` 的组合 id(`gemini-4-carbon-high`):按最长基名前缀拆出档位。
- `thought_level` 只在模型提供时存在(orchestrator 没有;carbon 到 high,neon/hydrogen 有 xhigh)。模型不提供的档位由 agent 以 `-32602` 拒绝,通道转成 `AntigravityRefusalException` 让模型照值改正。
- 覆盖只对本次调用:调用前设置,`finally` 恢复上一次的值;设置在切换模型之后进行,因为档位表随模型变。
- 不接受 `mode`:权限模式不能由模型放宽;永不传 `--dangerously-skip-permissions`。

## 额度

- 订阅窗口只有 `agy usage --output-format json` 报(`command.data.groups[].buckets[]`,一次网络往返实测 5.7–7.1 秒);ACP 只报上下文占用(`usage_update`)与每轮 token(`result.usage`)。
- 读数是背景任务:单飞,至少 1 分钟节流,失败保留旧值;每次委托结束后预取一次,资源窗口打开时只在已有读数时再读。
- `status` 不是 `SUCCESS`、形状不认识或进程失败都算“没有读数”,不补零、不猜窗口。
- 强制读一次(`ReadQuotaNowAsync`)发生在额度类失败的工具调用路径上,有 45 秒上界:它绕过 1 分钟节流,为的是把重置时间写进同一条错误里。

## 不做

- **不是 provider(仅指这条委托通道)。** agy 是完整 agent(本机 init 列 60 个工具、自己的循环与权限),不是 `generateContent` 端点;接进 `IChatProvider` 会变成嵌套 agent,并把上下文付两遍。外部 agent 作为可选模型供应商是另一条路径(`forge-acp`),委托工具保留。
- **不做 ACP 全量前端**(独立会话类型、slash 命令、fork/list、附件、MCP 透传):loop 在 agy 那边,Forge 会退化成前端,spec 图/评审/审批/压缩都不再作用于那段对话。ACP 供应商形态(只做供应商,不含 slash/fork/list/附件/MCP 透传)见 `forge-acp`。
- **不碰凭据。** 直连 Antigravity token 打 `v1internal` 违反其条款 §6(a),可致账号被停。
- **不在脚本面提供** `run_code` 内层调用:一次委托要整轮审批与长时间等待,不属于脚本的同步面。
- **Vertex ADC** 与这条通道无关,另开任务。

## 已知限制

- agy 自己的权限 preset/全局授权优先于客户端(见「审批桥」)。
- `ask_question`/`ask_permission` 在 ACP 下的映射未验;未知的服务端请求答 `-32601`,不让 agent 等待。
- 单条通知的最大尺寸未测;32 MiB 行上限是护栏,不是实测值。
