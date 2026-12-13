# 06 编辑器与代码智能

本文件说明文件预览/编辑、TextMate 词法着色、LSP 客户端、诊断与问题面板、富文件查看器、行评审与可重绑的键位。

## 6.1 文本模型与保存

- 编辑控件是 AvaloniaEdit 12.0.0（Rope、不可变快照、撤销分组、文本锚点复用），`Forge.Editor` 提供语言服务、词法着色、Diff 模型与原子编码保存。
- 保存流式且原子：按快照 rope 分块写同目录 `<文件名>.<guid:N>.tmp`（`CreateNew` + `FileShare.None`）→ `Flush(flushToDisk: true)` → `AtomicFile.ReplaceFileAsync` 发布；失败或取消删临时文件、原文件字节不变；目标被占用时有界重试，只读/目录立即失败。
- 编码：先按 BOM 判 UTF-8 / UTF-16 LE/BE / UTF-32 LE/BE，无 BOM 探宽编码，都不命中回退 Latin1；含 NUL 等判二进制不作文本读。写回保留原 BOM 有无与编码。
- 行尾：按 LF/CRLF/CR 计数取主导；保存默认**不**规范化（`NormalizeLineEndingsOnSave` 默认关），开启时按主导行尾重写。
- 文件超过 8 MiB 明确拒绝（不再静默截断 20000 行）；超过 1 Mi 字符跳过 TextMate，但仍可显示、编辑、保存完整文本。
- 未保存关闭/替换需确认；多文件确认全部通过且内容未变才继续；保存中禁止替换/关闭；归档不保存也不丢弃仍打开的编辑。保存记录实际写入的快照版本，保存期间的新编辑保持脏。

## 6.2 TextMate 词法着色

- **主文件编辑器**使用 `AvaloniaEdit.TextMate`（`ForgeEditorBridge`），超过 1 Mi 字符时关闭词法着色；LSP 语义 token 仍可叠加。
- **`Forge.Editor` 自有 TextMate 分词器**内化自 Tint（MIT），Oniguruma 正则翻译为 .NET 正则（不内化 GregsEx，体积过大）：翻译不了的模式报诊断并不匹配；include 规则展开带环检测与深度上限。它保留供语言服务/预览等无 UI 调用方使用；主文件编辑路径当前不走这套分词器。
- 自有分词器的增量与全量结果一致：状态相等性覆盖影响后续分词的全部字段（含 `BeginRuleCapturedEol`）；用户语法可放在 `~/.forge/grammars` 与 `<workspace>/.forge/grammars`。
- 自有分词器在 span 上零分配匹配；仅当命中规则需要捕获组时才把缓冲物化为字符串；单次搜索 500 ms 预算，超预算**先重试一次**（首次搜索有解释器启动成本），仍超时才当作不匹配并记诊断。
- 自有字符串与快照高亮把 LF/CRLF/CR 都视为换行、行内容不含换行符。

## 6.3 LSP 客户端

- 自写 JSON-RPC over stdio（`Content-Length` 分帧，收发头缓冲分离）；同步泵按文档维护单一有序状态，增量变更携带不可变截止快照并支持有界批量增量合并；功能请求与 `didSave` 前均建立同步屏障；连接意外断开时释放失效客户端引用以便下次自动重启。
- 服务器请求 id 按 JSON 类型原样回传；支持 `.cmd`/`.bat` 的 `cmd /d /s /c` 引号规则；进程工厂可注入以便测试。
- 会话状态机以 initialize 握手为界：启动中观察到服务器退出（进程退出事件早于或晚于连接关闭都一样）落到 `Unavailable` 并记 `failed to initialize`；`Stopped` 只表示已 Running 的服务器崩溃、等待重启。

### 服务器来源（有界、离线）

1. PATH 上的已知命令：`roslyn-language-server` / `csharp-ls` / `OmniSharp`、`typescript-language-server`、`vscode-{json,css,html}-language-server`、`pyright-langserver` / `pylsp`、`gopls`、`rust-analyzer`、`clangd`、`bash-language-server`、`yaml-language-server`、`lua-language-server`。同一个查找还会看 npm 全局安装目录（`NPM_CONFIG_PREFIX`，否则 Windows 的 `%APPDATA%\npm`、Unix 的 `/usr/local/bin`、`~/.npm-global/bin`、`~/.local/bin`），因为 `npm install -g` 装好的服务器常常不在启动 Forge 的进程的 PATH 里；不运行 npm 去问 prefix。这样找到的来源标为 `npm`，其余仍标 `PATH`。
2. VS Code / Cursor 扩展目录（`ms-dotnettools.csharp-*` 的 Roslyn LSP、`.roslyn` 同名片、`omnisharp/OmniSharp`），每个扩展最多看 32 个版本、按版本号取最新。
3. VS Code 安装目录自带的 JSON/CSS/HTML 服务（用 `node` 跑 `*ServerMain.js`），按根 / `resources/app` / `<版本>/resources/app` 三种布局展开。

- 只做存在性检查：不下载、不安装、不执行探测命令；不存在的目录直接跳过。
- 命中后静默使用，并在编辑器状态行写明“语言服务:<服务器名>(来源)”；找不到时说明已查过 PATH、npm 全局安装目录与 VS Code 扩展/安装目录。
- 发现的服务器优先：`languages.json` 里写的 `server` 退为它的回退，只在发现的那个起不来时才换上并弹 Toast；用户写的其余字段照旧生效（发现结果只补用户没说的部分，规则见下条与 Editor SPEC“发现优先，用户配置兜底”）；未配置的语言继承发现结果与扩展名表。
- 带注释的 JSON 用独立 `jsonc` 语言（`.jsonc`、`tsconfig.json`/`jsconfig.json`/`devcontainer.json`、`.vscode` 下任意 `.json`）。
- TypeScript/JavaScript 带 `initializationOptions.tsserver.path`（npm 全局 → npm prefix → 编辑器自带），找不到就不带；另带 `settings.implicitProjectConfiguration.checkJs = true`（经 `workspace/didChangeConfiguration` 推送），否则普通 JS 只报语法错。`languages.json` 里的字段照旧生效：只写 `settings`/扩展名等（不提 `server`）时直接用发现的服务器，`settings` 按键深合并、用户的值赢；写了 `server` 时发现的那个在前、写的那个是回退，只在发现的那个启动失败时换上并弹 Toast；`"server": null` 只表示没有可回退的服务器，不阻止发现结果；`disabled` 是明确的“不用”，发现结果不会把它拉回来；`server` 段本身写错（无 `command`、`env` 非字符串）按配置有误处理，认写的那个，并弹 Toast 列出错误。
- Roslyn 连上后由客户端发 `solution/open`（根目录的 `.slnx`/`.sln`）或 `project/open`（无解决方案时的 `.csproj`，上限见 Editor SPEC“客户端持有的服务器设置”），否则 `.cs` 停在“杂项文件”，没有诊断/悬停/跳转；同时声明 `window.workDoneProgress` 与 `workspace.diagnostics.refreshSupport`。
- 客户端声明 `workspace.didChangeWatchedFiles.dynamicRegistration`：服务器 `client/registerCapability` 登记的 glob（相对工作区根，或绝对路径如包目录）由 `WorkspaceWatcher` 监视，150 ms 合并后用 `workspace/didChangeWatchedFiles` 报告；登记与服务器日志都在握手前就可能到达，所以经 `LspClientOptions` 的回调交付，不等调用方拿到客户端。
- 没有服务器的已知语言文件：编辑器顶部横幅写出语言与安装命令（`LanguageServerHints`，只是建议，Forge 不下载安装），可关闭，关闭后同语言不再提示直到重启；服务器配了但起不来也在横幅里说明原因。一次性事件（回退到配置的服务器、`languages.json` 有误）用 Toast。启动工作区的语言表里没有一个**本机存在**的语言服务器程序、而根目录是代码项目时，启动即一条 Toast（key `lsp-missing`）：那种“编辑器就是不聪明”的失败没有别的入口会说。判据问的是磁盘（命令在本机解析得到才算），读的是**启动工作区的语言表**——内置默认 + 全局 `languages.json` + 该工作区 `.forge/languages.json` + 发现的服务器——并把发现失败后的 `Fallback` 一并算进去；这张表按提示现合、不进服务器池的缓存，所以照着 Toast 写好配置后打开文件即生效，不必重启；同一份合成顺带报出该文件自身的解析错误，所以坏配置在启动时就有 Toast，不必等打开文件。判据只证明**程序存在**（不做启动探测），所以“装了但起不来”不会触发这条；它也只覆盖启动工作区。判据细节与代码项目的名单见 Editor SPEC「顶部横幅与 Toast」。
- 服务器状态、`window/logMessage` 与 stderr 写入应用日志（`editor` 类别，前缀 `lsp`；服务器日志与 stderr 另带 `[语言]`，stderr 每会话只记前 200 行，完整的近期行在崩溃报告里）。
- 不使用 Pylance（许可只允许在 VS Code 内使用）。

### 自己配置语言服务器

在 `<Forge 主目录>/languages.json`（全局）或 `<工作区>/.forge/languages.json`（仅此工作区，覆盖全局）里按语言 id 写；后者按语言、按字段覆盖前者，坏文件只报错、不影响启动。顶层可直接写语言表，也可包在 `"languages": {…}` 里。

```json
{
  "lua": {
    "extensions": [".lua"],
    "server": { "command": "lua-language-server", "args": [], "env": { "LUA_LOG": "warn" } },
    "settings": { "Lua": { "diagnostics": { "globals": ["vim"] } } },
    "initializationOptions": {}
  },
  "javascript": { "settings": { "implicitProjectConfiguration": { "checkJs": false } } },
  "python": { "disabled": true }
}
```

- 字段、优先级与回退见 Forge.Editor SPEC「用户自己配置语言服务器」与上文 6.3。

## 6.4 代码智能能力

| 能力 | 入口 | 行为与限制 |
|---|---|---|
| 诊断 | 波浪线 + 行尾按严重度着色圆点 | 同时支持推送（`publishDiagnostics`，带 `versionSupport`）与拉取（`textDocument/diagnostic`，LSP 3.17，保存并回传 `previousResultId` 以命中 `unchanged`）；拉取结果写回会话诊断存储并走与推送同一条映射/渲染/重放；视图绑定、编辑防抖 500 ms、`workspace/diagnostic/refresh` 时拉取；打开后有一次延时重拉兜底；`didClose` 不强制清除工作区诊断 |
| 问题面板 | 编辑器底部状态行的计数 → 浮起面板（右侧工具组已无“问题”标签） | 状态行只统计**当前文件**四类计数；面板覆盖正文、不压缩编辑器，上沿 1 px 分隔线（悬停与拖动期间为主题色，无阴影），Esc/再点状态行/面板上的 ✕ 收起；修复所选与 ✕ 在面板的计数行右端；面板仍列**当前工作区**（活动会话的工作目录）的诊断，切会话即换列表；顶部是与文件面板同一条 28 px 分段带（全部/错误/警告/信息/提示，单选 + 计数徽标，没有刷新按钮），列表按严重度/路径/行排序；超过 2000 条只列前 2000 并明说截断；行首多选框是唯一的勾选（打开行不勾选），底部一枚 tinted 按钮把所选交给当前工作区新开的 Worker 会话（预填草稿、不自动发送） |
| 语义 token | 叠加在 TextMate 之上 | `semanticTokens` full/delta；`SemanticLineIndex` 按行分桶，只重建服务器真的改了分类的行；映射在 UI 线程之外；请求时机：视图绑定、编辑防抖 400 ms、`workspace/semanticTokens/refresh`、打开后 2.5 s 兜底；过期版本落地后立即再要一份 |
| 补全 | Ctrl+Space / 服务器触发符 / 无会话时词表 | `triggerCharacters` 自动触发（并作为补全上下文带给服务器）；服务器支持补全时，敲词的首个字符（ASCII 字母、`_`）在无列表时自动请求，随后的字母只在该请求未完成时把它顺延到停笔处（120ms 防抖），服务器无结果则静默、不退回词表、不写状态行；选中项 120 ms 后预取 `completionItem/resolve`（客户端声明 `resolveSupport: additionalTextEdits`），接受时带上自动 import 的附加编辑；预取未完成则先插入正文、答案到达后按期间的改动映射位置再补上（5 s 超时丢弃）；`isIncomplete` 在下一个字符后重试；`InsertTextFormat.Snippet` 按纯文本插入（`${1:name}` → `name`，无默认值则不插入，取首项，畸形片段消失，不做 Tab 跳转）；无会话时用文档词表（光标附近窗口、200 项上限） |
| 悬停 | 鼠标悬停 | 卡片而非系统 ToolTip：贴在符号上方的视图内浮层、停 200 ms 即请求；正文按 Markdown 用回复卡同一渲染器（代码块带语言标签/复制/TextMate 颜色），`plaintext` 答案不解析；底部「转到定义」「查找引用」可点，「固定」只在本次打开期间有效；诊断在前 |
| 跳转定义 | F12 / Ctrl（Cmd）+ 点击 | 只跟随第一个定义目标；跨文件沿源文件的工作区与固定评审会话打开，显式无所属会话不回退到活动会话 |
| 查找引用 | Shift+F12 | `textDocument/references`（含声明），按“本文件在前，然后路径、行、列”排序去重，远程 URI 丢弃；结果 Flyout 贴在光标处；空结果是真答案（状态行写“没有找到引用”），服务器未声明时写“不支持查找引用” |
| 重命名 | F2 | 服务器声明 `prepareProvider` 时先 `prepareRename` 取占位符；Enter 走 `textDocument/rename`；服务器不支持时 F2 不弹框，只在状态行说明 |
| 签名提示 | 输入服务器声明的触发/重触发字符 | `textDocument/signatureHelp`（带触发上下文）；编辑器视图内浮层贴在光标上方、一次列出全部重载，激活行用选中底色 + 2 px 品牌色左条并展开该行文档，当前参数加粗加下划线；点击行或 ↑/↓ 只移动高亮与文档、不改文本，答案为空或 Esc 关闭；弹出期间每个字符与光标移动都重新请求（150 ms 防抖）；不写状态行 |
| 符号高亮 | 光标停住 | `documentHighlight`，250 ms 防抖，出现次数不足 2 时不画；范围随编辑漂移直到下一次答案 |
| 格式化 | Shift+Alt+F / 编辑器菜单 | `textDocument/formatting`（有选区且服务器支持 `rangeFormatting` 时只格式化选区），缩进取编辑器设置；结果作为一次编辑应用；服务器不支持则状态行说明 |
| 工作区符号 | Ctrl+T | 弹出搜索框，200 ms 防抖向本工作区所有在运行且支持的服务器请求 `workspace/symbol` 并合并（与当前文件的语言无关），最多 200 行；Enter 跳转，Esc 关闭；没有这样的服务器则状态行说明 |
| 代码操作 | 灯泡 / Ctrl+. | 光标停 300 ms 后以选区 range（无选区则光标零宽 range）并携带重叠的 `context.diagnostics` 请求；行号与正文之间的 18 px 边距恒占宽（有无操作不影响正文位置），有操作时画灯泡并给手型指针；`data` 动作先 `codeAction/resolve` 再应用；`WorkspaceEdit` 只认文本编辑（同文件多处编辑必须互不重叠，当前文件及其他已打开标签均在各自编辑器文档中合并成一个撤销步，未打开文件线程池读—按目标文件行尾符映射—原子写回）；文件资源操作与只带 `Command` 的动作不执行、只计数说明 |
| 内联提示 | 编辑器菜单“显示 → 内联提示”（默认关） | `inlayHintProvider`；视图绑定、编辑防抖 500 ms、滚动视口变化与 `workspace/inlayHint/refresh` 时按可视视口（含上下缓冲行）拉取，空 label 且 `resolveProvider` 时逐条 resolve（每次上限 32 条）；零文档长度元素，不改文本、不进光标与复制，编辑期间跟随偏移平移 |
| 折叠 | 折叠边栏与命令 | 优先语言服务器 `textDocument/foldingRange`，否则结构启发式（括号族、缩进族、`#region`），XML/HTML 用库自带策略；文本变化 250 ms 防抖，结果按文档版本校验；超过 20000 行不折叠并在编辑器提示 |
| 文档符号 | 命令面板 `@` 来源 | 当前编辑器文档的语言服务器；位置取 `SelectionRange` 起点；上限 2000 后排序 |

- 异步结果须验证文档、版本、会话与绑定代次；分离视图取消请求。
- 声明式能力同时接受 `true` 与选项对象；服务器没声明时请求直接回空、入口隐藏而不是报错。

## 6.5 编辑器交互全集

- 显示开关（全部落 `preferences`，改动立即套用到已打开编辑器）：行号、空白、制表符、行尾符、控制字符、文档末尾以下滚动、当前行高亮、超链接、自动折叠、缩进宽度、Tab 转空格、列标尺、着色主题（跟随界面/固定亮/固定暗）。
- 工具栏 `⋯` 与右键菜单共用一份菜单构建逻辑，但各自持有实例（`ContextMenu` 只能在挂接的控件上打开，工具栏用 `MenuFlyout`）；菜单项打开时读设置、点击时写设置，勾选状态不说谎。
- 菜单内容：撤销/重做/剪切/复制/粘贴/全选、显示开关、折叠命令、转换命令（大小写四种、前导 Tab↔空格、缩进选区、删除行）、查找/替换（库自带 `SearchPanel`，Ctrl+F / Ctrl+H）。
- 折叠快捷键：Ctrl+Shift+[ 折叠当前块，Ctrl+Alt+[ / ] 全部折叠/展开。
- 多光标：库 12.0.0 **没有实现**，按用户确认改用**矩形（列）选择**（Alt+拖拽），设置页与菜单写明这一点，不把多光标伪装成已实现。
- 行内 adornment：诊断行尾圆点（零文档长度，悬停显示该行消息）、折叠占位符；`¶` 与 `→` 由 Forge 自己的零长度元素绘制（库的行尾符生成器被注释、`ShowTabs` 无读取者）。
- 超链接只认 http/https/mailto、需 Ctrl/Cmd，交给系统默认程序；失败写编辑器提示行，不静默吞掉。
- 选区配色：`EditorSelectionBrush` —— 品牌主色 `BrandPrimaryBrush` 的半透明版（亮色约 24%、暗色约 30%），选中不遮住代码；搜索命中用半透明黄。取值见 `src/Forge.App/SPEC.md` 的「风格与配色」节。
- 原生文档与撤销历史属于文件模型，切换标签或分离视图不销毁缓冲；着色用 AvaloniaEdit.TextMate，不重建全文件行列表。

## 6.6 富文件查看器

文件标签先**分类再读**（纯函数 `FilePreviewClassifier.Classify(path, firstBytes)`，只喂前 512 字节）：

| 类型 | 判定 | 预览行为 |
|---|---|---|
| Git LFS 指针 | 内容以 `version https://git-lfs.github.com/spec/v1` 开头（优先于扩展名） | 按指针文本处理，不把 PNG 按扩展名误判 |
| 图片 | `.png/.jpg/.jpeg/.gif/.webp` | 后台解码；长边超 4096 直接解码到 4096（不先全尺寸解码）；小图不放大；头部读不出才退回原尺寸再缩放；`Release()` 释放位图 |
| 表格 | `.csv` / `.tsv` | 真 RFC 4180 读取器（引号、成对引号、CRLF/LF、字段内换行、参差行补齐；TSV 用制表符且不认引号）；默认行数上限 1000（100–100000，编辑器页底的文件预览块）；超限照常读完只计数并说明跳过多少；单字段 ≤4096 字符、单行 ≤1024 列；列宽按前 200 行估算，表头右缘可拖动调宽（内容窄于视图时先按比例铺满，用户拖过任一列后锁定在用户给的宽度上）；外框用控件自身 `BorderBrush`/`BorderThickness` 画并贴行高；行虚拟化 |
| 笔记本 | `.ipynb` | 读 `nbformat`；`stream`/`execute_result`/`display_data`/`error` 四种输出，每段按字符上限截断（默认 20 KB，1–1024 KB）并标出；`image/png` 超过 5 MB 直接不显示；坏 JSON 出提示不出异常；整篇读取上限 8 MiB |
| PDF | `.pdf` | 不内部渲染，出占位卡 + “用默认程序打开” |
| 网页 | `.html` / `.htm` | 在编辑器里就是可编辑源码；“打开”按钮换成“在浏览器中打开”，不在面板里渲染网页 |
| 其余文本 | 其余扩展名 | 走文本路径；只有 `TextDocument.LoadAsync` 抛 `NotSupportedException`（二进制）时才出二进制占位；超 `MaxFileBytes` 出“文件过大”错误 |

- 预览是**只读**的：`HasDocument` 保持 false，编辑器工具栏的换行/保存/复制/编辑菜单一起隐藏，`IsDirty`/`CanSave` 恒 false；标签始终显示路径，并常驻“用默认程序打开”。
- 编辑器页底的文件预览三项（原 `files` 分区）：CSV/TSV 预览行数、`.ipynb` 单段输出上限、图片预览上限（默认 20 MB，1–256 MB）。
- 分类、CSV/笔记本/LFS 解析都是纯逻辑、可单测；真实解码与文件选择器在无头测试中不覆盖。

## 6.7 行评审

- 文件与 diff 共用同一套浮层（`IReviewSurface`：`FileReviewController`、`DiffReviewController`），选中文本或点击行号即出评论图标，展开行范围 + “保存草稿 / 立即发送 / 取消”。
- 草稿存 `reviews.db`；单条发送只含该评论，批量发送把当前文件草稿合成一次消息；队列接受成功后才标记已发送；`MarkSentAsync` 幂等。
- 发送前保存并验证锚点；锚点随编辑迁移，无法重定位时显示失效；不可基于未保存内容发送。
- 详情与面板见 [04-git-diff-pr.md](04-git-diff-pr.md) 4.3 / 4.10。

## 6.8 可重绑的键位（keymap）

- `keymap` 分区（界面组）：搜索、捕获重绑、冲突检测、恢复默认；写 `preferences`，`KeymapApplier` 绑定到活偏好，改完立即重建窗口键绑定、编辑器菜单手势与视图按键处理器。
- 21 个可重绑动作，分三个作用域（窗口 / 编辑器 / 视图）：
  - 窗口：新建终端、打开文件面板、打开命令面板、打开工作区搜索。
  - 编辑器：撤销、重做、剪切、复制、粘贴、全选、折叠当前块、全部折叠、全部展开、查找、替换、代码操作、重命名。
  - 视图：保存文档、下一个未评审改动、LSP 补全、查找引用。
- 终端 VT 透传、编辑器内文本导航与列表上下文键（会话建议、面板导航）**不是**全局动作，故意不可重绑。

相关文档：[04-git-diff-pr.md](04-git-diff-pr.md)（diff 与评审）、[07-workbench-ui.md](07-workbench-ui.md)（面板与设置）、[14-limitations.md](14-limitations.md)（多光标与协议缺口）。
