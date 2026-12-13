---
id: forge-editor
type: module-design
title: Forge.Editor
parent: forge-architecture
---

# Forge.Editor

文本缓冲、LSP 客户端、TextMate 词法着色、Diff 模型。不含 UI;只依赖 BCL 与 `Forge.IO`(仅保存时的原子替换)。TextMate 组件内化自 Tint(MIT,保留署名,见 `THIRD_PARTY_NOTICES.md`)。

## Rules

- **R1** 不含 UI;只依赖 BCL 与 `Forge.IO`(仅保存时的原子替换)。(manual)
- **R2** 保存原子:目标目录临时文件 → `FlushAsync` 与 `Flush(flushToDisk: true)` → 原子替换;失败或取消删除临时文件、原文件保持原字节。(manual)
- **R3** 编码与行尾:按 BOM 判编码,无 BOM 再探宽编码,都不命中回退 Latin1;保存默认不规范化行尾,写回保留原 BOM 与编码。(manual)
- **R4** LSP 自写 JSON-RPC over stdio;服务器请求 id 按 JSON 类型原样回传;同步泵按文档维护单一有序状态。(manual)
- **R5** 工作区编辑只认文本编辑:同一文件多处编辑互不重叠、越界拒绝;资源操作不声明也不应用,遇到计入 `UnsupportedOperations` 并报告部分未应用。(manual)
- **R6** 语言服务器进程随主程序回收(Windows/Linux `KillOnParentExit`),macOS 无等价机制保持现状。(manual)
- **R7** 服务器私有内存 ≥ `HighWaterBytes`(默认 700 MB)且 `RecycleQuiet`(默认 2 分钟)无请求时换新进程:会话、文档与诊断保留,新进程重收工作区与已开文档,不计入崩溃次数。

## 边界

- 不依赖 UI 工具包,快照与事件供上层(Avalonia)消费;LSP 服务器本体由用户安装,Forge 只负责启动与通信。
- 着色分两层(TextMate 词法层 + LSP `semanticTokens` 叠加),不使用 tree-sitter;分层与选型见 `forge-architecture`「编辑器着色」。
- **AvaloniaEdit 的边界。** AvaloniaEdit 只作为 `Forge.App` 的编辑 UI,不进入本项目;主文件编辑器当前用 `AvaloniaEdit.TextMate`(`Forge.App/Editing/ForgeEditorBridge.cs`),本项目的 TextMate 分词器不在该路径上,留着给语言服务/预览等无 UI 调用方,无剩余用途再移除;LSP 服务器并不因此自动具备。用户已批准其配套额外依赖(含 TextMate 集成与语法包),语言范围以实际采用的着色方案为准。12.0.0 已有 Rope、不可变快照、版本跟踪、撤销分组与文本锚点,应优先复用;它没有 LSP 会话与同步、Diff 内容重定位或等价原子保存,`TextEditor.Load(string)`/`Save(string)` 尚未实现、不得调用。本项目的语言服务器协议与会话、着色、原子保存、快照与 Diff 不是 AvaloniaEdit 的替代品;项目去留取决于迁移结果,删除须先完成等价能力迁移与调用方验证,不能仅因换了编辑控件就删。

## 关键决策

- **文本模型。** Rope 加不可变快照;批量编辑原子提交为单版本;撤销/重做分组;锚点随编辑迁移;事件在提交后按版本顺序派发(重入安全);保存记录实际写入的快照版本,保存期间的新编辑保持 `IsDirty`。
- **保存流式。** `TextFileCodec.WriteAsync` 正常路径不在内存里拼整份文件(行尾规范化路径例外:会整份物化):按快照 rope 分块编码写入目标目录下的 `<文件名>.<guid:N>.tmp`(`FileMode.CreateNew` + `FileShare.None`),替换走 `AtomicFile.ReplaceFileAsync`,因此复用 `Forge.IO` 的有界重试契约(目标被占用时重试,`ReadOnly`/目录立即失败),不自己 `File.Move`;落盘与失败清理见 R2。
- **编码检测与行尾。** `TextFileCodec.ReadAsync` 按 R3 判编码;非宽编码、无 BOM 且 `LooksBinary`(含 NUL 等)判二进制(`IsBinary`,不作文本读)。行尾按 LF/CRLF/CR 计数取主导(`DetectLineEnding`);`NormalizeLineEndingsOnSave` 默认 off(绝不重排行尾),开启时按主导行尾重写;写回保留原 BOM 有无(`HasBom`)与编码。
- **LSP。** 传输与状态契约见 R4,另加 Content-Length 分帧;增量变更携带不可变截止快照,多条待同步增量在有界上限内合并为单次 `didChange` 的有序 `contentChanges` 数组(超上限或版本失配回退全量),功能请求与 `didSave` 前均建立同步屏障;连接意外断开时清理失效客户端引用,使后续同步或请求可触发自动重启;进程启动支持 `.cmd`/`.bat` 的 `cmd /d /s /c` 引号规则;进程工厂可注入。会话状态机以 initialize 握手是否完成为界:启动中观察到服务器退出(退出事件早于或晚于连接关闭都一样)一律落到 `Unavailable` 并记 `failed to initialize`;`Stopped` 只表示已 `Running` 的服务器崩溃、等待重启。两种观察顺序用可注入的进程内假服务器固定顺序。
- **进程随主程序回收(R6)。** 由 `OperatingSystem.IsWindows() || IsLinux()` 守卫:Forge 崩溃、被任务管理器结束或 `kill -9` 时不留孤儿,macOS 无等价机制。它与 `StopAsync` 的“先关 stdin 等自退、超时才杀”互不替代。
- **高水位与空闲回收(R7)。** 两件不同的事:`IdleTimeout`(默认 10 分钟,`SweepInterval` 默认 60 秒)只收**没有打开文档**的会话,会话从池里消失;高水位换的是**有文档在开**的会话的进程,会话对象、诊断存储与文档集全都留下,新进程经 `LanguageSession.RecycleAsync` 走与崩溃恢复同一条路径重收工作区与全部 `didOpen`。阈值的依据是实测:Roslyn 在一个 63 分钟的会话里从 300 MB 涨到 1.16 GB 私有内存,而重开的基线约 266 MB;2 分钟的安静条件保证不在打字时停顿。`HighWaterBytes <= 0` 关闭该规则,`RecycleQuiet` 为 0 表示下一次 sweep 即可动手。
- **自己装的语言服务器。** `LanguageServerDiscovery` 在本机找已安装的服务器,表里只有命令与参数,不下载、不执行探测:第一轮查 PATH 上的已知命令(C# 的 `roslyn-language-server`/`csharp-ls`/`OmniSharp`、`typescript-language-server`、`vscode-{json,css,html}-language-server`、`pyright-langserver`/`pylsp`、`gopls`、`rust-analyzer`、`clangd`、`bash-language-server`、`yaml-language-server`、`lua-language-server`),再查 npm 全局安装目录(`NPM_CONFIG_PREFIX` 或 npm 默认布局:Windows 为 `%APPDATA%\npm`,Unix 为 `/usr/local/bin`、`~/.npm-global/bin`、`~/.local/bin`)——`npm install -g` 装好的服务器常不在启动 Forge 的进程的 PATH 里(桌面启动器的 PATH 比登录 shell 短),只查 PATH 会把已安装的服务器当成没装;不运行 npm 去问 prefix。来源标为 `PATH` 或 `npm`;第二轮查 VS Code/Cursor 的扩展目录(`ms-dotnettools.csharp-*` 里的 `Microsoft.CodeAnalysis.LanguageServer.dll` 与 `.roslyn` 同名片、`omnisharp/OmniSharp`);第三轮查 VS Code 安装目录自带的 JSON/CSS/HTML 服务(用 `node` 跑 `*ServerMain.js`)。版本目录按版本号取最新、每个扩展最多看 32 个,不存在的根目录直接跳过。结果只作为 `LanguageDefinition` 的建议值并带 `ServerOrigin` 标出来源;`LanguageRegistry.WithDiscoveredServers` 按下文“发现优先,用户配置兜底”层叠;未配置的语言新增定义并继承其扩展名表。发现只在启动时跑一次,失败只记一条 trace,不影响编辑。
- **诊断:推送与拉取。** 客户端同时声明 `textDocument/publishDiagnostics`(带 `versionSupport`)与 `textDocument/diagnostic`,按 `diagnosticProvider` 决定能否拉取;拉取结果读 `kind: full` 的 `items` 与 `resultId`、`kind: unchanged`,也兼容旧式裸数组,后续拉取回传 `previousResultId`。拉取到的集合经 `LanguageSession.PublishDiagnostics` 写回会话诊断存储并**用与推送相同的事件**发出,所以渲染、“视图晚绑定后重放”只有一条路径。关闭文档(`didClose`)不强制清空工作区诊断存储,交由服务器自身决定或随会话关闭清理。还声明 `window.workDoneProgress`(否则 Roslyn 拿到 `discover projects` 后就停住)与 `workspace.diagnostics.refreshSupport`;`workspace/diagnostic/refresh` 冒泡为 `LanguageSession.DiagnosticsRefreshRequested`。
- **客户端持有的服务器设置。** `LanguageDefinition.Settings`(`languages.json` 的 `settings`,发现的 TS/JS 默认 `implicitProjectConfiguration.checkJs=true`)在握手后用 `workspace/didChangeConfiguration` 推送一次,并按 `section` 点路径回答 `workspace/configuration`。补全请求声明 `contextSupport`,服务器声明的触发符作为 `triggerCharacter` 随请求发出。Roslyn(`RoslynWorkspace.IsRoslyn`)连上后由客户端发 `solution/open`(根目录 `.slnx`/`.sln`,其一优先)或 `project/open`(否则最多 `MaxProjects` 个 `.csproj`,深度 ≤`MaxDepth`,跳过 `bin`/`obj`/`node_modules`/点目录);其他服务器不发。服务器的状态、`window/logMessage` 与 stderr 经 `LanguageSessionOptions.Log` 交给宿主(日志与动态登记在握手前就位,期间到达的不丢)。
- **用户自己配置语言服务器(`languages.json`)。** 全局文件 `<Forge 主目录>/languages.json` 与工作区文件 `<工作区>/.forge/languages.json`(仅此工作区,后者按语言、按字段覆盖前者),按语言 id 写;顶层可直接是语言表,也可包在 `"languages": {…}` 里;坏文件只报错、不阻止启动。每个语言可写 `extensions`、`filenames`、`displayName`、`server`(`command`/`args`/`env`)、`settings`、`initializationOptions`、`disabled`。发现到的服务器压过写的 `server`,写的那个退为回退;`"server": null` 表示没有可回退的服务器,不阻止发现结果。
- **发现优先,用户配置兜底。** 机器上真的装着的那个服务器才是能起来的那个,所以 `LanguageRegistry.WithDiscoveredServers` 把发现的服务器放 `Server`(带 `ServerOrigin`),用户写的 `server` 退居 `LanguageDefinition.Fallback`,只在发现的那个起不来时才用并 `ServerFellBack`;显式 `"server": null` 只表示没有可回退的服务器;`disabled` 仍然把语言整条移出表,发现的服务器不会把它拉回来;`server` 段无效(记入 `LoadErrors`)时保留原有服务器。用户写的其余字段照旧生效:扩展名与文件名取用户的,没写才用发现结果;`settings` 与 `initializationOptions` 按键深合并,用户赢。`LanguageSessionPool` 支持按工作区解析并缓存各自的 `LanguageRegistry`(全局配置 + 该工作区 `.forge/languages.json` + 发现结果),不同工作区配置互不串扰;会话的 `Options.ServerOrigin` 记录实际所用服务器的来源(发现的为发现来源,用户配置的为 null)。
- **更多能力。** 客户端声明并实现 `signatureHelp`、`documentHighlight`、`formatting`/`rangeFormatting`、`workspace/symbol`、补全 `resolveSupport(additionalTextEdits)` 与 `completionItem/resolve`(能 resolve 时每项保留其 `data`,回传 label/kind/data/textEdit/insertText/sortText/filterText)。`workspace/didChangeWatchedFiles` 的动态登记由 `WorkspaceWatcher` 履行:相对 glob 对工作区根,绝对 glob 对绝对路径并在其字面前缀目录上设监视,一个递归监视覆盖其下所有;`Created+Changed` 合并为创建,`Deleted` 压过之前的一切;目录自身的 `Changed` 不报。
- **安装建议。** `LanguageServerHints.ForPath` 按发现表的扩展名给出语言与安装命令;只是建议。
- **语义 token 的按行索引。** `semanticTokens` 一次给全文件、视图每帧只画几十行,两者之间隔一层 `SemanticLineIndex`:不可变、按行分相的 `(start, length, category)` 数组。`SemanticTokenMap` 把服务器的 (行, 字符, 长度) 换成行内偏移——UTF-16 直接取,UTF-8 两端各自解码(多字节字符同时改变起点与长度),越行的剪到行尾;图例按位置一次性映射成 `TokenCategory[]`。`SemanticLineIndex.Build` 接收与 token 平行的行号数组(非递减,乱序先排序再降级处理),**对内容未变的行直接复用上一版数组**,并暴露 `BuiltLines`/`ReusedLines`/`DroppedTokens` 使这件事可断言。索引带快照版本号;不是同一版本的文本是否还画由展示层决定(App 继续画,丢整层会闪)。`SemanticTokensDecoder.ApplyEdits` 先算长度再拼接,乱序的 edit 列表先排序、重叠的起点夹进上一条留下的区间。`workspace/semanticTokens/refresh` 经 `RefreshRequested` 冒泡为 `LanguageSession.SemanticTokensRefreshRequested`(与诊断的同名事件并列),它表示“分类变了”而不是“文本变了”。
- **代码操作、重命名与内联提示。** `LspClient` 以同一套请求口径(截止期限 + 会话取消)实现 `textDocument/codeAction`、`codeAction/resolve`、`textDocument/rename`、`textDocument/prepareRename`、`textDocument/inlayHint` 与 `inlayHint/resolve`,并处理 `workspace/{codeAction,inlayHint}/refresh`(冒泡成 `LanguageSession.CodeActionsRefreshRequested`/`InlayHintsRefreshRequested`)。
  - **能力声明。** `codeAction` 请求带 `codeActionLiteralSupport`(否则服务器只回裸 `Command`)、`dataSupport`(为真——`data` 是服务器关联两次调用的唯一线索)、`resolveSupport.properties: [edit]`(编辑可能要到 resolve 才出现)。能力解析同时接受 `true` 与选项对象两种形态,`resolveProvider`/`prepareProvider` 只从对象形态取;服务器没声明时请求直接回空、不发上线,编辑器据此把入口藏起来而不是报错。
  - **工作区编辑**(契约见 R5):`changes` 映射与 3.16 `documentChanges` 的 `textDocument/edits` 两种线形都读;资源操作不声明也不应用,遇到计入 `WorkspaceEdit.UnsupportedOperations`;只带 `Command` 的 code action 因为不声明 `workspace/executeCommand` 一样丢弃并计数。
  - `prepareRename` 兼容 3.12 的 `{range, placeholder}`、旧式四数字数组与 3.16 的 `{defaultBehavior: true}`。
  - 内联提示的 label 支持字符串与 `InlayHintLabelPart[]` 两种线形,空 label 保留(等 resolve 补),并按 `range` 请求——按视口分片是展示层的事,`LspClient` 不改写调用方的 range。
- **诊断的工作区聚合。** `WorkspaceDiagnostics` 把会话池里每个会话的 `DiagnosticsStore` 看成一个整体:订阅 `LanguageSessionPool.SessionStarted`/`SessionClosed` 与每个 store 的 `Changed`,只冒泡一次变更通知,展平/排序在读取时做,没有变化时零工作。行携带文件路径、**所属工作区**与**会话的位置编码**——后者让一条存储的 LSP 位置在文件后来才被打开时仍能正确换算成偏移,前者让跨工作区的列表项沿自己的会话打开而不是回退到活动会话。订阅集合与池对齐:池静默退役的会话在下次读取时摘掉;`Snapshot()` 也跳过状态为 Disposed 的会话——没人能再更新那批诊断。
- **Diff。** 行 Diff 默认比较行终止符(`CRLF` vs `LF` 是变更),`IgnoreLineEndings` 可关闭;评论锚点按内容哈希重定位(精确/移动/模糊/丢失),移动搜索按窗口×全文起始行暴力扫描(无每 hunk 索引,`MaxDistance` 默认不限),大文件下是平方级。
- **折叠范围。** 服务器能折叠时用 `textDocument/foldingRange`(`LspClient`/`LanguageSession` 向 App 返回与本地启发式同一形状的 `Forge.Editor.Folding.FoldingRange`),否则用 `StructuralFolding` 在不可变快照上算结构范围:括号族(识别行/块注释、字串、C# 逐字串与 raw string)、缩进族、`#region`/`#endregion`(四种注释标记)。单次线性扫描;超过 20000 行直接返回空(上层据此报提示而不是卡顿),区间上限 5000、嵌套深度上限 256,按起始行去重取最长。倒序/负数/字符串行号/`endCharacter=0` 指到下一块首行等非法区间一律丢弃。扩展名→启发式族是 UI 层的展示选择,放在 `Forge.App`;XML 类交给库自带 `XmlFoldingStrategy`。
- **TextMate。** Oniguruma 正则翻译为 .NET 正则(未内化 GregsEx,体积过大),翻译不了的模式报诊断并不匹配;include 规则展开带环检测与深度上限;状态相等性覆盖影响后续分词的全部字段(含 `BeginRuleCapturedEol`),保证增量与全量结果一致;用户语法可来自 `~/.forge/grammars` 与 `<workspace>/.forge/grammars`。字符串高亮源与快照高亮源都把 LF/CRLF/CR 视为换行且行内容不含换行符;快照经 `TextSnapshotHighlightSource` 适配 `IHighlightSource`,整份文本物化为一个字符串后按行返回 `ReadOnlySpan<char>`,分词在 span 上找最早匹配,只有命中的规则需要第 1 组及以上的捕获时才把该行物化为字符串交给 `Regex.Match`。单次搜索有 500 ms 匹配预算,超预算的搜索**先重试一次**——首次搜索某模式要付解释器启动成本,冷机器上这段成本本身就能吃掉整个预算,而一次慢搜索决定那一行的分词结果;第二次仍超时才当作不匹配并记诊断,最坏停顿因此是两个预算而不是一个。

## 未决

- 代码操作 / 重命名 / 内联提示在协议层的剩余缺口:`codeAction` 不按 `only` 过滤也不声明 `disabledSupport`;`workspaceEdit` 把 `documentChanges` 声明为 false(服务器因此只发 `changes`,资源操作不会出现);`inlayHint` 的 `textEdit` 不应用(接受提示时改写文本未做)。
- `Regex.Match` 没有返回捕获组的 span 入口,所以需要第 1 组及以上捕获的规则仍会把行文本物化成字符串;其余规则全程在 span 上匹配。
