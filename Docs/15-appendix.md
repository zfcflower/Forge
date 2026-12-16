# 15 附录：工具总表、常量与术语

## 15.1 内置工具总表（条件注册见各项；MCP 服务器工具另计）

副作用列：`R` = 只读，`W` = 写，`X` = 执行；`*` = 可被 `tools` 分区关闭，`—` = 必需项不可关闭，`†` = 只有根 Agent 可用（工具自身按调用深度拒绝，不是靠开关）。

| 工具 | 组 | 副作用 | 开关 | 一句话 |
|---|---|---|---|---|
| `read` | 文件 | R | * | 纯文本窗口读（2000 行 / 内联上限 32,000 字符，行上限 20000；返回原文、无行号） |
| `write` | 文件 | W | * | 原子整写或追加 |
| `edit` | 文件 | W | * | 唯一匹配替换，否则报错给行号 |
| `copy` | 文件 | W | * | 路径/glob/数组复制；默认不覆盖，不复制链接与 `.git` |
| `move` | 文件 | W | * | 路径/glob/数组移动；默认不覆盖，不替换目录 |
| `delete` | 文件 | W | * | 路径/glob/数组删除；非空目录须 `recursive`；glob 默认遵守忽略规则（`includeIgnored` 关掉） |
| `ls` | 文件 | R | * | 单层列目录，列出多少由 `totalChars` 决定（10000 条只是内存护栏） |
| `find` | 文件 | R | * | 遍历 + glob，`depth` 默认 16（上限 64），列出多少由 `totalChars` 决定（10000 条只是内存护栏） |
| `grep` | 文件 | R | * | 托管/ripgrep，`limit` 默认 100 行命中（上限 10000），回答由 `totalChars` 收口，单文件 8 MiB |
| `shell` | 文件 | X | * | Direct 优先进程，每流 512 KiB，默认 120 s |
| `todo` | 会话 | R/W | * | 7 种操作：清单、分组、计划摘要 |
| `set_title` | 会话 | W | * | 命名本会话（只写 `sessions.title_source`，只在第一轮生效、名字截成 24 字符标签，有 Agent 种类时名字后附种类；用户改名永久优先，不动分支与目录） |
| `ask_user` | 会话 | R | * | 问题卡（关于/选项/自由文本/选项补充/多选） |
| `message_session` | 会话 | W | — | 根与用户驱动的会话之间的纯异步投递（无授权表，见 02 §2.3） |
| `skill` | 会话 | R | — | 按名取技能全文（没有私有截断，超预算转 artifact） |
| `spawn_agent` | Agent | R | * | 派生 Scout/Worker/Plan 或用户 Agent；可带这一次的模型与档位（Reviewer 同样可用）。`kind: "Reviewer"` 转进评审管线（见 2.7），不是裸派只读子 Agent；`review.stepId` 评步骤并绑指纹 |
| `models` | Agent | R | * | 列已连接模型与接受档位，隐藏模型不列，内置子 Agent 不持有 |
| `subagent_steer` | Agent | R | — | 批次边界转向 |
| `subagent_followup` | Agent | R | — | 结束时追加后续指令 |
| `subagent_stop` | Agent | R | — | 只取消该子 Agent |
| `read_session` | 检索 | R | — | 按区间取回本会话的过去：`scope: turns` 取轮 entry 原文（折叠块的 `retrieve:` 行即用法），`messages`（默认）取被压缩的原始消息 |
| `search_session` | 检索 | R | — | 全文检索本会话：`scope: turns` 查历史轮（给轮号、seq 范围与片段），`messages`（默认）查历史消息 |
| `read_artifact` | 检索 | R | — | 读回超长输出 |
| `web_fetch` | Web | R | * | http/https 抓取，默认拒私网，5 MB/30 s |
| `web_search` | Web | R | * | Exa（无密钥走公共 MCP，默认）/ Tavily / DeepSeek（可复用模型提供商密钥）/ Brave / SearXNG，无可用后端不注册 |
| `git_status` | Git | R | * | 状态 |
| `git_log` | Git | R | * | 提交历史 |
| `git_diff` | Git | R | * | diff（`base`/`paths`/`statOnly`） |
| `git_fetch` | Git | R | * | 抓取 |
| `git_branch` | Git | W | * | 分支操作 |
| `git_sync` | Git | W | * | 拉取/推送（只 `--force-with-lease`） |
| `git_commit` | Git | W | * | 只给用户驱动的会话：`git commit --only` 提交它自己轮次改过的路径（根用步骤提交，模型派生的子 Agent 不给） |
| `review_comments` | 评审 | R | * | 本地意见（含 reviewer 的发现） |
| `review_comment_resolve` | 评审 | W | * | 回答一条本地意见（apply/push_back/clarify） |
| `spec_get` | 规格 | R | * | 读单节点与链接 |
| `spec_graph` | 规格 | R | * | 图遍历（depth ≤10） |
| `spec_validate` | 规格 | R | * | 校验重复/缺失/悬挂/环 |
| `extension_list` | 扩展编写 | R | * † | 列出已装/待决扩展 |
| `extension_stage` | 扩展编写 | W | * † | 暂存草稿：`mode: create` 新建，`mode: update` 替换已装版本 |
| `extension_manage` | 扩展编写 | W | * † | `operation: disable` 禁用 / `operation: delete` 永久封锁（删除需确认） |
| `run_code` | codemode | X | * | C# 脚本，一次执行器 |
| `<server>__<tool>` | MCP | 默认 X / 可标 R | 跟随服务器 | MCP 服务器工具 |
| `mcp_tool_search` | MCP | R | — | 回取被选面上限隐藏的工具 |

## 15.2 关键默认值与常量

| 常量 | 默认 | 可调范围 |
|---|---|---|
| `read` 窗口 | 2000 行 / 32,000 字符 | 上限 20000 行 / 256,000 字符（与转存阈值同值） |
| `shell` 超时 / 每流内存捕获 / 并发 | 120 s / 512 KiB（16 × 内联预算，夹 256 KiB–4 MiB）/ 8 | 超时 1–600 s；捕获无独立旋钮 |
| `grep` 命中 / 单文件上限 | 100 / 8 MiB（固定，不可调） | 命中硬上限 10000 |
| `find` 命中 / 遍历深度 | 200 / 16 | 命中硬上限 10000；深度 1–64 |
| 子 Agent 深度 / 并发 | 2 / 4 | 并发 1–16 |
| 压缩触发 / 目标 / 保留 | 85% / 50% / `max(1, min(20000, 0.2U))` | 触发 50–95；目标 ≥1% 且低于触发；回合内 ≤99 且不低于触发；keepRecent 1000–1000000 |
| 手动压缩保留 | keepRecent（W 未知时 20000），不再夹 `T/2` | — |
| 计划摘要修订 | 50 条/会话 | limit 1–50 |
| 评审包 | diff 48000 字符 / 提交 50 / 文件 200 / 字段 2000 | 1000–500000 / 5–500 / 20–2000 / 200–20000 |
| Reviewer 原文上限 | 8000 字符 | — |
| 本地限速 | 无设置项：取提供商上报的分钟上限，未上报即不限 | — |
| 限速 hold 上限 | 1 小时 | — |
| 上下文默认窗口 | 无（未知） | 正整数或 1–1000% |
| `/models` 列表分页 | `limit=1000`（Anthropic） | — |
| models.dev 快照 | 每日一次，约 235 提供商 / 8993 模型 / 1.4 MB | 地址可换 |
| 终端回滚 | 1000 行，另受每终端 32 MB 预算截断 | 1000–100000 |
| 终端窗口 / 输入队列 / 终端数 | 1 MiB / 1024×64 KiB / 32 | — |
| 终端 resize 防抖 / 搜索防抖 | 50 ms / 150 ms | — |
| 附件上限 | PDF 32 MB、音视频 20 MB、文本 256 KB、非图片 10 个/条 | — |
| 图片预览 / 工具缩略图 | 4096 长边、20 MB / 256 px（常量） | 预览 1–256 MB |
| CSV 行数 / 笔记本输出 / 笔记本读取 | 1000 / 20 KB / 8 MiB | 100–100000 / 1–1024 KB |
| MCP schema / 描述 / 图片 | 64 K / 4 K / 5 MB 单张、20 MB 合计 | schema 0 关闭 |
| MCP 超时 / 重连 / stderr 尾 | 60 s / 1 s / 200 行 | — |
| 插件 IPC 帧 / 产物 / 暂存 | 16 MiB / 8 MiB / 256 KiB 单文件、1 MiB 总量 | — |
| 插件失败预算 / 取消宽限 / 撤销等待 | 4 次 / 2 s / 10 s | — |
| 插件链深度 / 每插件有效并发 | 8 / 4（Host 派发闸门 `--concurrency` 默认 4；Worker 内层默认 8） | — |
| `run_code` 默认/最大预算 | 60 s / 600 s | — |
| `run_code` 内部并发 / 单次结果 | 8 / 20000 字符 | 1–32 / 500–400000 |
| 执行器并发槽 | 4 | — |
| 菜单结果上限 / 每来源上限 | 50 / 50 | 10–500 |
| Toast 上限 / 停留 | 5 / 4、4、6、8 s | — |
| 布局快照版本 | layout v5、open-tabs v2 | — |
| 检查轮询 / 最长等待 / 无检查确认 / 日志尾 | 30 s / 30 min / 3 / 200 行 | 10–300 s / 1–180 min / 1–10 / 20–2000 |
| 自动更新 | 每日/每周/从不；失败 6 h 重试；下载 2 GiB；确认 60 s | — |

## 15.3 设置分区速查

`provider` 100 · `agents` 120 · `prompts` 130 · `automations` 150 · `appearance` 200 · `keymap` 210 · `editor` 350 · `palette` 380 · `git` 500 · `projects` 510 · `notifications` 550 · `idle-archive` 570 · `network` 580 · `extensions` 600 · `skills` 710 · `mcp` 720 · `tools` 730 · `updates` 800 · `environment` 880。分组：AGENT（100–150、710–730）、界面（200–380）、仓库与项目（500–510）、系统（550–600、800–880）。每个分区的内容见 [07-workbench-ui.md](07-workbench-ui.md) 7.12。

## 15.4 数据文件速查

见 [12-storage-and-data.md](12-storage-and-data.md) 12.1 的目录树。最常见的四个：

- `settings.json`：唯一的偏好/提供商/Agent 配置源，三个写者互斥。
- `forge.db`：会话与工作台状态，`user_version` 当前 14。
- `reviews.db`：评论、标记、结论，无 schema 版本、幂等建表。
- `approvals.db`：插件审批，Host 所有，App 只读。

## 15.5 术语表

| 术语 | 含义 |
|---|---|
| worktree | Git 的工作树；FORGE 每个仓库会话一个，目录在 `<仓库>.worktrees/<slug>` |
| 占用键 | 由工作树与工作区路径算出的规范化键，唯一索引保证一个工作区一个活动根会话 |
| 接手（handover） | 把工作区活动权从一个会话事务性交给另一个会话 |
| 分叉（fork） | 从某个提交点开出独立分支继续，源会话不受影响 |
| spec-graph | 规格文件组成的带类型边的图；规格是行为契约 |
| codemode | 模型写 C# 脚本、在一次性执行器里并行调用已注册工具的模式 |
| 一次性执行器 | 每次 `run_code` 一个新进程，跑完杀整棵进程树，绝不复用 |
| Extension Host | 常驻 JIT 进程，负责插件发现/编译/审批把关/Worker 与执行器管理/PTY |
| Plugin Worker | 每插件一个 JIT 进程，只在已验证字节上装载插件 |
| L0 | 声明式工作流（JSON，步骤 + `after` + JSON 路径映射），不写 C# |
| L2 | 动态 C# 插件 |
| verdict | Reviewer 最终文本最后一个 json 报告块里的结论（approve / request_changes）；approve 但仍有未解决发现时为未定论 |
| 步骤完成门禁 | 改了代码的 TODO 步骤标 done 前必须已有 approve 结论与有效 verification |
| 出货（ship） | 分支的发布/PR/合并一组动作，位于文件面板第 1 行 git 头 |
| 已查看 / 已保留 | diff 审阅的两种标记，按会话存在 `reviews.db` |
| 首启向导 | 四步覆盖层（语言、环境自检、提供商、通知权限）；环境自检在无缺件时整步跳过，由 `ui_state` 决定向导是否显示 |
| 资源窗口 | 一眼看全**当前这个 Agent**（根会话或 Agent 会话）的自动化子 Agent、起效的 MCP、真实持有的工具与真实收到的提示词 |
| 编排（orchestration） | 五份内置技能 + 根 Agent 的 per-task 路由，由输入条编排 chip 逐条选择 |
| 机械门禁 | 由代码强制（而非提示引导）的一个节点：步骤完成门禁（出货改为界面动作 + 技能，PR 不再有 `pr_*` 工具） |

相关文档：[README.md](README.md)、[02-agent-runtime.md](02-agent-runtime.md)、[07-workbench-ui.md](07-workbench-ui.md)、[11-extensions-and-codemode.md](11-extensions-and-codemode.md)、[14-limitations.md](14-limitations.md)。
