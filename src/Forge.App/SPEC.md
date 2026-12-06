---
id: forge-app
type: module-design
title: Forge.App
parent: forge-architecture
---

# Forge.App

Forge 的 Native AOT 桌面主程序(Avalonia 12.2.x,仅桌面)。承载组合根与停靠式工作台:把 `forge-core`、`forge-workspace`、`forge-mcp`、`forge-editor`、`forge-host-client` 与 `forge-approval` 串成一个进程。

## Rules

- **R1** 依赖闭包不含 Roslyn、`AssemblyLoadContext`、`Forge.Scripting`/`Forge.ScriptExecutor`;对 JIT 侧可执行项目的引用只为构建顺序,不产出、不复制。
- **R2** JSON 只走源生成上下文;不用 DI 容器与 MVVM 包。
- **R3** `src/Forge.App` 不实现存储与 Git 管道:不出现 `SqliteConnection`、`CREATE TABLE`、`write-tree`、`GIT_INDEX_FILE`。
- **R4** 无 P/Invoke。
- **R5** UI 线程不 await 存储、SQLite 与文件调用;唯一例外是退出时最多等 3 秒保存布局(manual)。
- **R6** 颜色只在 `Resources/Tokens.axaml` 定义,Light/Dark 键集相同;视图、样式与 `.cs` 不写颜色字面量(例外见「风格与配色 · 硬规矩」)。
- **R7** 独立窗口、窗口级卡片与弹层菜单只由共享外壳和样式表构建,视图不重写它们的几何与颜色;卡片不压暗工作台。
- **R8** 用户读到的 git、检查与 PR 文案在各托管平台逐字相同。
- **R9** 环境自检的修复只作用于本进程:不写注册表与用户/系统 PATH,不要求管理员权限。
- **R10** 计划面板只写用户的批准记录,不写计划摘要、步骤状态与标题、清单形状或步骤提交。
- **R11** 凭据只进加密密钥库,不进 `settings.json`、不写日志;库读不出时报错,不当作没有密钥再覆盖。
- **R12** 日志不记密钥、token、请求头值、提示词、消息正文与文件内容(manual)。

## 边界

- **AOT 的具体形态。** `IsAotCompatible` + `PublishAot`;只用源生成 JSON(`PreferencesJsonContext`、`ProvidersJsonContext`、`WorkbenchJsonContext` 等);手写 `INotifyPropertyChanged` + `ICommand`。setter 还要通知派生属性(如 `X` 之于 `HasX`)时用 `ViewModels/NotifyingObject.SetAndNotify`:零分配(`nameof` 常量走 `ObservableObject` 的 args 缓存),不写回 `if (Set(...)) OnPropertyChanged(nameof(...))` 的旧形态。
- **存储与 Git 只经接口组合**:`ISessionStore`/`ISessionCatalog`/`IProjectRegistry`/`ITodoStore`/`IUiStateStore`/`ITurnCheckpointStore`、`GitCli`、`WorktreeManager`、`SpecGraph`、`ReviewStore`。审批数据库只读:哈希经 `plugins.status` 取,状态面用只读连接数 `plugin_approval` 的行数,进程里不持有可写审批连接、不建表、不迁移;文件不存在(不打开、不创建 `-wal`/`-shm`)或没有该表时返回 0,其余错误上抛,设置页的 `approvals` 分区显示"不可读"——损坏或锁住的库不显示成"没有插件"。
- **UI 线程不碰存储。** Microsoft.Data.Sqlite 的 `*Async` 是同步执行的,所以存储调用(含归档、重命名、`ui_state` 写入、TODO 增删)一律经后台助手;唯一的例外是退出时最后一次布局保存在后台执行,UI 线程最多等 3 秒(超时只记日志)。
- **工作台布局自写**(`Workbench/`),不用停靠框架。

## 子规格

- [forge-app-tokens](Tokens/SPEC.md) — 配色与令牌、控件形态。
- [forge-app-ui](Ui/SPEC.md) — 外壳、工作台布局、Git dock、标签与通知、浮层。
- [forge-app-sessions](Sessions/SPEC.md) — 会话输入、转录与渲染、子 Agent、审批。
- [forge-app-editor](Editor/SPEC.md) — 项目树、编辑器与预览、TODO、终端、全局搜索。
- [forge-app-settings](Settings/SPEC.md) — 组合根、日志、提示词模板、设置分区、自动更新。

## 未决

- **编辑器与预览**:`context.diagnostics` 不回传;内联提示按整文件 range 请求;`inlayHint` 的 `textEdit` 不应用;`codeAction` 的 `disabled` 过滤未声明;WorkspaceEdit 对开在另一标签的文件跳过并计入 dropped;语义 token 只用 full/delta;语义叠加在两次答案之间不随编辑重映射(下一次答案即纠正);SVG 内部渲染与缩放/平移、声明式插件面板渲染未做。
- **聊天 Markdown**:用户消息按纯文本渲染;代码块没有行号、折叠与高亮;不封口的超大围栏代码块与不换行的超长单行会让每次 flush 重解析一遍。Mermaid 的未决项见「转录与渲染」。
- **`run_code`**:`prefix_fingerprint` 会陈旧一拍(会话落库的前缀指纹只在回合边界重算);扩展宿主启动期间它以 `IsError` 失败,此时工作工具全部直出。
- **资源窗口**:只列当前会话与其宿主上回合外启动的自动化子 Agent;不落库、不跨进程。工具与提示词表的大小是快照,不监听运行中的调用;`Calls` 一栏数的是本会话的顶层调用并随后续 `AgentToolFinished` 累加,不按 Agent 拆分。MCP 的重连/停止作用于全部会话。
- **会话交接**:对话框的模型/推理档位初值、缓存剩余时间、接近压缩阈值、前缀指纹不符等提示未做。
- **分叉与合并**:降级路径只给推送,不给"开 PR";worktree 行的分叉项按刷新时读到的 HEAD 种类禁用(读数可能落后一个刷新周期);无活动会话的工作区只能空白分叉。改名分支后已打开标签持有的 `Info.Branch` 不会即时更新。
- **树菜单**:刷新时每个已链接工作区三次 git 调用,靠 15 秒缓存与并发上限压住,工作区很多时会变慢;先发布树、读数回来再补标未做。
- **生命周期推迟**:`TurnCheckpointService` 是否上移到 `forge-workspace` 未定;`ReviewStore` 不可释放,`reviews.db` 的池化句柄靠 `SqliteSessionStore` 拆除时的进程级 `ClearAllPools` 释放;只读并行会话(`bash` 无法区分读写)、一个会话切换多个工作区目录、恢复到某轮、子 Agent 跨工作区派发、旧会话忙时"排队结束后自动接手"均未做;Worker 资源限制受威胁模型决策门控。
- **界面小项**:ChangesPanel 汇总行的数量徽标;文件面板刷新失败的呈现;小尺寸图标可读性;文件/规格树箭头槽宽与 `IndentMarks` 不一致;产物页没有「全部折叠」;模型只接受一档推理时整段控件仍显示;图片 diff 建文档即起解码;思考行固定先于文本;面包屑的根检出键比较不覆盖符号链接。
- **自动更新**:首次 tag 运行之前,默认清单地址下没有可解析的资产。
