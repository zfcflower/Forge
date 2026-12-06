---
id: forge-app
type: module-design
title: Forge.App
parent: forge-architecture
---

# Forge.App

Forge 的 Native AOT 桌面主程序(Avalonia 12.2.x,仅桌面)。承载组合根与停靠式工作台:把 `forge-core`(Agent 循环、存储)、`forge-workspace`、`forge-mcp`、`forge-editor`、`forge-host-client`(插件/CodeMode 代理)与 `forge-approval` 串成一个进程。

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

- **Native AOT**(`IsAotCompatible` + `PublishAot`):依赖闭包不含 Roslyn、`AssemblyLoadContext`、`Forge.Scripting`/`Forge.ScriptExecutor`;只用源生成 JSON(`PreferencesJsonContext`、`ProvidersJsonContext`、`WorkbenchJsonContext` 等);无 DI 容器与 MVVM 包(手写 `INotifyPropertyChanged` + `ICommand`)。setter 还要通知派生属性(如 `X` 之于 `HasX`)时用 `ViewModels/NotifyingObject.SetAndNotify`:零分配(`nameof` 常量走 `ObservableObject` 的 args 缓存),不写回 `if (Set(...)) OnPropertyChanged(nameof(...))` 的旧形态。
- **不实现存储与 Git 管道。** 只经 `ISessionStore`/`ISessionCatalog`/`IProjectRegistry`/`ITodoStore`/`IUiStateStore`/`ITurnCheckpointStore`、`GitCli`、`WorktreeManager`、`SpecGraph`、`ReviewStore` 组合;`src/Forge.App` 里不得出现 `SqliteConnection`、`CREATE TABLE`、`write-tree`、`GIT_INDEX_FILE`。审批数据库只读:哈希经 `plugins.status` 取,状态面用只读连接数 `plugin_approval` 的行数,进程里不持有可写审批连接、不建表、不迁移;文件不存在(不打开、不创建文件/`-wal`/`-shm`)或没有该表时返回 0,其余错误上抛,设置页的 `approvals` 分区与输入框上条显示“不可读”——损坏或锁住的库不显示成“没有插件”。
- **UI 线程不碰存储。** Microsoft.Data.Sqlite 的 `*Async` 是同步执行的,所以存储/SQLite/文件调用(含归档、重命名、`ui_state` 写入、TODO 增删)一律经后台助手,不在调度器上 await;唯一例外是退出——最后一次布局保存在后台执行,UI 线程最多等 3 秒(超时只记日志)。
- **无 P/Invoke**:进程归属是 `forge-extension-host` 的职责,App 只启动/重启 Host 子进程并保证退出时杀树等待。
- **工作台布局自写**(`Workbench/`),不用停靠框架。

## 子规格

- [forge-app-tokens](Tokens/SPEC.md) — 配色与令牌、控件形态。
- [forge-app-ui](Ui/SPEC.md) — 外壳、工作台布局、Git dock、标签与通知、浮层。
- [forge-app-sessions](Sessions/SPEC.md) — 会话输入、转录与渲染、子 Agent、审批。
- [forge-app-editor](Editor/SPEC.md) — 项目树、编辑器与预览、TODO、终端、全局搜索。
- [forge-app-settings](Settings/SPEC.md) — 组合根、日志、提示词模板、设置分区、自动更新。

## 未决

- 编辑器与文件预览:`context.diagnostics` 不回传(服务器按范围自算);内联提示按整文件 range 请求而不按视口分片;`inlayHint` 的 `textEdit` 不应用;`codeAction` 的 `disabled` 过滤未声明;WorkspaceEdit 对开在另一标签的文件跳过并计入 dropped(经 `FindOpenDocument` 查询,绝不背后写盘),命中者改走该标签文档应用未做;语义 token 的 range 请求未做(只用 full/delta);语义叠加在两次答案之间不随编辑重映射,一次编辑后旧坐标可能短暂错位,下一次答案(防抖 400ms 或服务器 refresh)即纠正——不在热路径上维护第二份坐标表;SVG 内部渲染、缩放/平移未做;声明式插件面板渲染未做。
- 聊天 Markdown:用户消息按纯文本渲染(用户输入的字面文本,不做 Markdown);代码块没有行号、折叠与高亮,复制成功没有提示;一个每帧都在长的**不封口**超大围栏代码块会让每次 flush 重设一遍整块文本(没有按行分片);一条**不换行**的超长单行写完之前每次 flush 都整行重解析一遍(分片只按行切,否则行号就不再是块的身份)。Mermaid 图的未决项见「转录与渲染」的已知限制。
- `run_code`:`prefix_fingerprint` 会陈旧一拍——`run_code` 描述随可见名单/预算活变,而会话落库的前缀指纹只在回合边界重算;扩展宿主启动期间 `run_code` 以 `IsError` 失败(代理存在、宿主未就绪),此时 `ScriptOnly` 为空、工作工具全部直出,不会出现“工具只在脚本里、脚本却跑不了”。
- 资源窗口:只列当前会话与其宿主上回合外启动的自动化子 Agent,不含回合内子 Agent 与未打开的后台会话;窗口不落库、不跨进程,关掉就没了;MCP 的重连/停止作用于全部会话;工具与提示词表的大小是快照,不监听运行中的工具调用;`Calls` 一栏是例外——它数的是**本会话**的顶层调用(存储的转录里的 `tool_call` 块,打开时读一次),并随后续 `AgentToolFinished` 累加,脚本内层调用算作那个 `run_code` 本身。转录不记录调用属于哪个 Agent,所以这一列是会话级数字,不按 scope 拆分。
- 会话交接:对话框的模型/推理档位初值、缓存剩余时间、接近压缩阈值、前缀指纹不符等提示未做。
- 分叉与合并:降级路径只给推送,不给“开 PR”。worktree 行的分叉项按刷新时读到的 HEAD 种类禁用(读数可能落后至多一个刷新周期,点击后流程仍读实时 HEAD)。无活动会话的工作区只能空白分叉。
- 树菜单:刷新时每个已链接工作区三次 git 调用,与根检出 HEAD 读取并行,靠 15 秒缓存与并发上限压住;缓存过期的那次刷新仍要等这些读数才发布,工作区很多时会变慢,先发布树、读数回来再补标未做。改名分支后,已打开标签持有的会话信息(`Info.Branch`)不会即时更新,重开后才是新名字。
- `TurnCheckpointService` 是否上移到 `forge-workspace`(目前只做编排)未定。
- Worker 资源限制做不做、做到哪一档,受威胁模型决策门控。
- `ReviewStore`(Forge.Workspace)不可释放:`reviews.db` 的池化句柄靠 `SqliteSessionStore` 拆除时进程级 `ClearAllPools` 才释放,拆除顺序或那次清池一变就会回退;给 `ReviewStore` 加 `IDisposable` 属于 forge-workspace,未做。
- 会话/工作区生命周期推迟:只读并行会话(`bash` 无法区分读写,要么禁 `bash` 要么每次审批);一个会话切换多个工作区目录(`turn_checkpoints` 主键要扩成 `(session, worktree, turn)`,步骤提交/PR 闸门/索引都要按当前目录取);恢复到某轮(届时被接手会话的检查点只读);子 Agent 跨工作区派发。旧会话忙时“排队结束后自动接手”。
- 界面小项:ChangesPanel 汇总行是否也换数量徽标;文件面板刷新失败原因无呈现位置;小尺寸图标可读性;文件/规格树箭头槽宽 8px 与 `IndentMarks`(10/6/6)不一致;产物页没有「全部折叠」工具。
- 模型弹层推理选择器:模型只接受一档(只有「关闭」)时整段控件仍照常显示,只有一枚分段。
- 图片 diff 建文档即起解码(与 `ImageDiffViewModel` 类注释「滚到才解码」不符,每图有界且后台)。
- 思考行与回复文本在同一 flush 内固定「思考先于文本」,交织顺序异常的提供商会倒序。
- 面包屑的「根检出」键比较用 OrdinalIgnoreCase,与树的分组一致,但路径规范化不覆盖符号链接。
- 自动更新:首次 tag 运行之前,默认清单地址下没有可解析的资产(生产者见「环境自检与依赖解析」)。
