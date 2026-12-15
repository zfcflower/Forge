---
id: forge-acp
type: module-design
title: Forge.Acp
status: draft
parent: forge-architecture
depends-on:
  - forge-architecture
references:
  - forge-core-loop
  - forge-core-providers
  - forge-core-sessions
  - forge-core-storage
  - forge-app-settings
  - forge-app-sessions
  - forge-io-antigravity
---

# Forge.Acp

外部 ACP agent（Agent Client Protocol）的协议内核、ACP 目录读取、会话适配与工具桥：让 ACP agent 成为 FORGE 内置的模型供应商。只依赖 BCL 与 `Forge.Abstractions`；不含 UI、安装器、模型目录与设置存储（归 `forge-app-settings`）。

## Rules

- **R1** 只依赖 BCL 与 `Forge.Abstractions`；不含 UI、安装器、模型目录与存储。(manual)
- **R2** 一个 Forge 会话一个 agent 子进程与一个 ACP 会话：惰性启动、`session/prompt` 串行、随会话释放；提示词重载不重启；同一供应商同一时刻只服务一个根会话。(manual)
- **R3** 只有 `session/prompt` 真正结束才产出无工具调用段；结束无文本产占位段；工具调用由桥等待 agent 报告的结果，不查 FORGE 工具注册表。(manual)
- **R4** 续接优先 `session/resume`，其次 `session/load`；`session/load` 应答前的重放更新全部丢弃；工作目录或分支变化即作废。(manual)
- **R5** 取消先 `session/cancel`，宽限后杀整棵进程树；用户根会话回合无墙钟上限；stdout 按行读且有单行上限，超限即连接失败。(manual)
- **R6** 权限映射：副作用 `execute` 为 Execute、其余（含未知 kind）为 Write；范围 execute 看命令行片段、其余看 `locations`，读不出即域外；只用 agent 提供的选项，不记 `allow_always`，不给目录授予。(manual)
- **R7** 对话记录归 FORGE：段与工具结果落 Forge 消息；续接失败新开 agent 会话用 FORGE 转录的有界摘要回灌首条 prompt；不注入 FORGE 系统提示与工具定义。(manual)
- **R8** 模型列表来自会话 `configOptions`；档位跟当前模型选项走，不逐模型探测；未知的模型元数据保持未知。(manual)
- **R9** ACP 供应商只允许根会话选择：不进子 Agent 种类默认、自动化、`spawn_agent` 覆盖与 `models` 工具。(manual)
- **R10** 目录里的 Claude Code（`claude-acp`）走 ACP 供应商：登录归 Claude Code 自己（FORGE 不读不改 `~/.claude`）；数据目录只对 `claude-acp` 注入 `CLAUDE_CONFIG_DIR`；权限模式保持默认，不暴露 `bypassPermissions`/`acceptEdits`；`CLAUDE_CODE_EXECUTABLE` 过旧报原因。(manual)

## 边界

- **只做协议与适配。** 协议内核、目录读取、会话适配与段映射在本模块；下载/校验/解压/更新在 `forge-app-settings`；审批策略与闸门在 `forge-core-loop`；存储表在 `forge-core-storage`；模型选择器与转录在 `forge-app-sessions`。Core 不引用本模块，循环与适配之间只经 `Forge.Abstractions` 的桥词汇。
- **协议形状内化自 CodeAlta `src/CodeAlta.Acp`**（BSD-2；署名写入本模块与 `Forge.IO` 的 `THIRD_PARTY_NOTICES.md`）。委托工具 `antigravity`（`forge-io-antigravity`）保留原样，是另一条路径；本轮不迁它的协议内核，两份内核的合并是已记录的技术债。
- **不做**：把 FORGE 自己的工具借给 agent（反向 MCP 工具桥）；FORGE 做 ACP 服务端；沙箱与独立 home；`elicitation` 转提问；侧问独立会话；每家 agent 的命名/目录怪癖层；`allow_always` 记忆；向 agent 注入 FORGE 系统提示与工具定义。

## 协议内核与段映射

- **调用集。** stdio NDJSON JSON-RPC。客户端方向：`initialize`（能力声明含 `loadSession` 等）、`session/new`、`session/load`、`session/resume`、`session/prompt`、`session/cancel`、`session/set_config_option`、`session/close`；入站：`session/update` 全事件（文本/思考/`tool_call`/`tool_call_update`/`usage_update`/`config_option_update`）与 `session/request_permission`；未知服务端请求答 `-32601`。
- **段映射器是独立纯组件**（吃 `session/update` 流与 prompt 结果，吐 assistant 段与工具结果，单独用假 agent 回放测试）：文本缓冲，只在工具调用边界或 prompt 真正结束时提交段；prompt 结束且无文本时产出占位段（不触发循环的空完成异常）；`session/load` 应答前的重放更新按显式状态位丢弃，不靠时间窗；工具调用在 `tool_call_update` 报完成/失败时交出结果。
- **会话适配器。** 每 Forge 会话一个通道——一个子进程 + 一个 ACP 会话，惰性启动，挂在 `SessionRuntime` 上（提示词重载不重启，随会话释放）；`session/prompt` 串行门（排队进度可见）；取消、宽限、杀进程树、单行上限、stderr 尾巴进错误文本、断连令未决请求失败（与 `forge-io-antigravity` 的进程规则同型）；不搬 60 分钟委托墙钟上限。
- **占用。** 同一供应商同一时刻只服务一个根会话（数据目录与登录共享，进程并发未验）：占用时提示或排队，不复制 profile。

## 会话状态与续接

- 状态存 `provider_sessions`（表与清理归 `forge-core-storage`）：会话、供应商、agent 会话 id、cwd、branch、agent id 与版本。第一轮按能力顺序 `session/resume` → `session/load` → `session/new`；换目录/分支、归档/恢复或加载失败即作废重建。
- 回退新建时不重放整段历史：取 FORGE 转录的有界摘要作为首条 prompt 的前缀，不注入 FORGE 系统提示与工具定义；转录始终在 FORGE 的 `messages` 里，agent 那边是它的上下文副本。
- 状态的生命周期（归档/恢复/交接）归 `forge-core-sessions`。

## 模型与档位

- **模型列表**来自 `session/new`（或「测试/刷新模型」的探针会话）的 `configOptions`，读后关闭会话；不逐模型探测。
- **档位**跟当前模型的选项集走（`session/set_config_option` 的应答即新模型的完整选项集）；无效值由 agent 拒绝并把可用值带回给模型；按名映射到 `ThinkingEffort`，`Off` 表示不发送该选项，枚举外的值不可选并写明原因。
- **元数据保持未知。** 价格、上下文窗口与模态没有来源就不猜；上下文占用只取 `usage_update`，每轮用量只取 `session/prompt` 的结果，缺的字段记未知/0，不估价格。

## 权限与工具桥

- **provider 拥有型调用**由循环按来源标记识别：不查 FORGE 工具注册表、不自行 `Policy.Evaluate`；工具调用由桥等待 agent 报来的结果，写回 FORGE 的工具结果块并落库。
- **审批只有一处。** 桥在 JSON-RPC 读泵上调用循环绑定的审批委托（内部即 `Policy.Evaluate` + `IsApprovedAsync`，保留全树一次一张卡与宿主释放期拒绝）；循环分支不再二次评估。映射见 R6，域判定词汇（`CallScope` 与 shell 片段规则）在 `Forge.Abstractions` 与 `Forge.IO` 共用；批准选 agent 提供的 `allow_once`（无则 `allow_always`），拒绝选 `reject_once`（无则 `reject_always`/取消）；回合结束撤回未决卡。
- **四处按来源标记判断**（不是工具名）：目录授予（不提供「本会话允许此目录」）、改动快照（进 `[changed]` 与评审输入）、账本证据、审批不重复评估；详见 `forge-core-loop` 与 `forge-app-sessions`。

## Claude Code（`claude-acp`）

- **目录条目即接入。** `claude-acp` 是 ACP 目录里的官方 Claude Agent SDK 适配器条目（`agentclientprotocol/claude-agent-acp`）：独立可执行归档自带 `claude-agent-acp` 与 Claude CLI，不需要 Node；也可在 provider 的 `environment` 里设 `CLAUDE_CODE_EXECUTABLE` 指向本机 `claude`（要求 ≥ 2.1.327，过旧时探针报出原因）。不另写协议或原生 CLI（Agent SDK stream-json）provider。
- **登录归 Claude Code。** 默认用 `~/.claude` 的登录；FORGE 不读、不改、不删其凭据文件；未登录时探针报未登录并提示在终端运行 `claude` 登录。供应商数据目录存在时只对 `claude-acp` 注入 `CLAUDE_CONFIG_DIR`（多账号/隔离）；未设则共用默认登录。
- **权限模式保持默认。** 不提供 `acceptEdits`/`bypassPermissions` 选择：动作经适配器的 `session/request_permission` 按 R6 交 FORGE 策略与卡片判；Claude Code 自己的 `settings.json` 允许规则或 hooks 若先放行，属已知限制（与 agent 预设同类）。
- **能力边界。** 模型与 effort 跟适配器 `configOptions` 走，元数据保持未知；`session/load` 的重放丢弃，适配器提供 `session/resume` 时优先；v2 Preview 的 `fork`/`rewind`/`session/options`/auth、`elicitation`、slash 命令、`/mcp`/`/plugin`、嵌套子会话/子代理转录的专属渲染均不接（按通用 `session/update` 处理或忽略）；不注入 FORGE 系统提示与工具定义（R7）。

## 已知限制

- agent 自己的权限预设/自动批准可能先于 FORGE 放行，只对「它问到 FORGE 的动作」负责。
- FORGE 没有 OS 沙箱：下载的第三方二进制与 `npx`/`uvx` 拉来的包以用户权限运行，可读环境变量里的密钥。
- 每会话一个外部子进程（冷启动等待）；费用与上下文多数未知；`session/resume`/`session/close`/`systemPrompt` 属 ACP 不稳定面。
- `antigravity` 委托与 ACP 供应商并存，合并前协议内核维护两份。
