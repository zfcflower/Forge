---
id: forge-app-editor
type: submodule-design
title: Forge.App 文件与面板
parent: forge-app
---

# Forge.App 文件与面板

项目树、文件预览与编辑器、TODO 与计划面板、终端、附件与全局搜索。

## Rules

- **R1** 编辑器、差分与预览不加内边距,自己管边到边排版。(manual)
- **R2** 树上不为已删除文件造行;状态字母与颜色只来自 `FileStatusMap`。(manual)
- **R3** 文件页与产物页是同一组的固定页签,正文里不再有按钮条。(manual)
- **R4** TODO 面板只读,改变状态只发生在 agent 的 `todo` 调用里。(manual)
- **R5** 面板只删用户自己加的条目(`TodoOrigin.User`),计划里的条目没有删除入口。
- **R6** 启动工作区按其 `.forge/languages.json` 合出的语言表里没有任何语言的服务程序(`Server` 或 `Fallback.Server`)在本机存在、且根目录是项目文件时,启动发一条 key 为 `lsp-missing` 的 Warning 提示;其余情况不提示。该表由服务器池按它的路径归一化合出,但**不写**池的工作区缓存,所以提示之后写的配置在下一次打开文件即生效;合成时该文件自身的解析错误也在启动时报出。
- **R7** 项目树的视口只由用户手势移动:展开/折叠、刷新、切换会话都不滚动列表,键盘移动选中把它带进视口。
- **R8** 树的运行圆点跟着整棵子树:自己或任一后代在跑就亮,已完成的 agent 行由后代的运行盖过绿勾;会话起停、agent 树重建与整表刷新三处都重算。
- **R9** 会话在问问题时,它的树行在名称前亮主题色问号,问号在未读点之前;事实只来自 `ApprovalQueue.Questions`。
- **R10** 未读点是名称前的紫色圆点(`StatusUnreadBrush`),只在整轮结束时打、且只在用户没看那个会话时;子 agent 结束、回执都打不了。

## 全局搜索与命令面板

Cmd/Ctrl+P 三个入口之外没有第四种面板:一个覆盖层、五个来源、一份结果列表、一个预览栏。`PaletteView.axaml` 只做键盘路由(隧道期吃掉 Esc/↑/↓/Enter)与聚焦;状态全在 `PaletteViewModel`,I/O 全在 `IPaletteHost` 后面(`MainWindowViewModel.Palette.cs`),视图模型可在无窗口的测试里驱动。

**入口。** `Ctrl+P` 文件、`Ctrl+Shift+P` 命令、`Ctrl+Shift+F` 工作区文本;同一手势再按一次关闭(手势属于来源)。标题栏放大镜是同一动作的按钮(`OpenPaletteCommand`,`AutomationId` 仍是 `shell-search`)。宿主是 `MainWindow.axaml` 末尾的 `ContentControl Content="{Binding Palette}"`:关闭时属性为 null、视图不存在;打开时 `App.axaml` 按视图模型类型模板出 `PaletteView`,画在审批卡与 toast 之上。来源内还认首字符前缀 `>` 命令、`#` 内容、`:` 会话、`@` 符号,前缀只在第一位生效,`a>b` 仍是文件查询;切换前台会话即关闭面板。

**五个来源。** 文件:`FileIndex`(仓库内 `git ls-files`,否则有界遍历,遵守 `.gitignore` 与构建目录),匹配复用 `@` 弹层的 `ComposerSuggestions.FilterFiles`,两处排序一致。内容:`GrepEngine`(字面量、大小写不敏感、`Limit` = 每来源上限),按路径与行号排序取前 N。会话:`ISessionCatalog.QueryAsync` 的内存快照,标题为主、`项目 + 分支` 为次,子 Agent 与软删除会话不入列,归档会话带徽标(只读打开)。命令:`PaletteCommandCatalog` 静态表,id 与 `MainWindowViewModel.RunPaletteCommand` 的 switch 一一对应,行里带手势。符号:当前文档的语言服务器(`FileDocumentViewModel.Symbols.cs` 复用编辑器的请求闸门),位置取 `SelectionRange` 起点,上限 2000 个后再排序。

**刷新模型。** 每来源 = 快照 + 后台刷新:打开或切来源先用上一次的快照出列表,同时发起刷新;每次刷新带代号,换代(切来源、关面板、换会话)后到达的答案丢弃。文件快照按工作区缓存在 `PaletteFileCache`;内容搜索 180 ms 去抖,一次只有一个在跑。UI 线程每敲一键只做一遍快照过滤,分配只在排好序的结果对与结果行。

**预览。** 命令与会话由行字段直接拼出;文件、匹配行、符号走 `PalettePreview`:最多 256 K 字符、首 40 行或命中行 ±12 行、带行号,解码在后台线程,最近一个文件留缓存。读不到(文件没了、无权限)、空文件、二进制(首块含 NUL,与内容搜索同一判据)给"没有可预览的内容";位置落在预算截掉的部分时显示已读部分的末尾。

**空与失败。** 列表为空说清原因:没有会话、没有打开的编辑器文件、没有语言服务器、搜索失败(带原因)、首份快照还在读;都呈现为一条不可打开的 notice 行。

**可配置项。** `preferences.palettePerSourceLimit`(默认 50,钳在 [10, 500])在设置页 `palette` 分区(界面组,`SettingsSectionIds.PaletteOrder`)编辑,写穿到活偏好,下一次按键即生效;分区由 `Composition/PaletteComposition.cs` 注册视图模型与视图(`SectionViewTemplate`)。**排除目录不是第二个设置**:内容搜索读 `preferences.toolsIgnoredDirectories`,并用与工具同一个解析器 `ToolOptions.ParseIgnoredDirectories`,所以两条搜索对同一串文本给出同一份目录名。排除在结果侧过滤:`GrepEngine` 不接受排除钩子,配了排除目录时要 4 倍上限的匹配行再丢掉排除目录下的行;过滤后仍多于上限或引擎自己截断时,状态行注明"只显示前 N 条"。

## 关键决策

### 项目树、标签与区域

**树一律扁平虚拟化。** 项目树、文件树、规格树(含「已改动」树)都是扁平 `RangeObservableCollection` 行列表 + 虚拟化 `ListBox`;展开/折叠只对子树做区间插入/删除,展开状态按路径/id 跨刷新保留;文件树与规格树刷新仍是整表 `ReplaceAll`,滚动位置回到顶部;行模型负责缩进档数与引导线,视图不递归。

**视口不跟着行集合走。** 项目树列表关掉 `AutoScrollToSelectedItem`(`Views/ProjectView.axaml` 的 `TreeList`):这棵树始终带一个选中(活动会话或用户点选的那行),而 Avalonia 的选择控件在行集合一变、锚点索引平移时也会把选中行滚回视口——于是展开/收起、以及每次刷新都把正在别处看的读者拽回那一行。视口只由用户手势移动(滚轮、拖滚动条、键盘上下移动选中——后者是焦点驱动,行跟着进视口);文件树没有选中、本来就不受这条影响。守护:`tests/Forge.App.Tests/ProjectTreeScrollAnchorTests`。

**树与图标。** 三棵树同一套样式;图标来源、尺寸档位与按钮几何见 `forge-app-tokens`「控件形态」与 `forge-app-ui`「面板外观」。树的落点:
- 树里的小箭头 12px;设置按钮是六齿齿轮(`IconGear`)。
- **行盒 26px、行距 26px。** 名称块(`Border.tree-row-content`)24px + 上下各 1px 间隙 = 行盒(`Border.tree-row`)。行内任何固定高的东西必须 ≤24px:箭头按钮 `tree-chevron-button`、文件树整行点击靶 `tree-row-hit`、项目树行尾 22px 新建按钮(`Button.tree-plus`,不写会拿到 `Button.icon` 的 28px 下限)。左侧项目/会话行图标 12px(`FluentIcon`),Agent 行 14px;超长标题省略并挂全文 tooltip。
- 活动会话行**的唯一底色来自 `IsActiveSession`**(行绑 `active-row`,`SurfaceSelectedBrush`),标签一切换它就跟着移;`ListBoxItem:selected` 不是第二个底色来源——视图把选中移到那一行(`ProjectTree.ActiveRowKey` → `ProjectView.SelectActiveRow`)。「已改动」树的 `active-row` 标编辑器里打开的那个文件。图标同源:会话气泡 `chat_sparkle`(标签与树同一枚),文件标签用文件树的 `document`,评论用 `comment_add`;`comment_mention`、`chat_arrow_back_down`/最深一级 `chat_lock` 成为前台时换实心变体,激活标签换 Filled 气泡;文件夹分闭合/打开,文件是带折角的纸张,规格节点用文件/文件夹图标。子 Agent 行与标题行不铺底色,其余见 `forge-app-ui`「工作台布局」。
- 项目树行尾工具只有一枚图标(22px 按钮):常规对话与 worktree 行 `TreeIcons.ChatAdd`,项目行 `TreeIcons.OrganizationAdd`;会话行没有行尾按钮(整行即打开入口),有子 Agent(direct 子件)的会话行在气泡前的箭头里展开;状态圆点与子 Agent 行的状态标记同在一个 22px 槽里(圆心距行右缘 11px)。**运行圆点跟着整棵子树**:行在自己或任一后代在跑时都亮(`TreeNodeViewModel.ShowsRunningDot`,`MarkRunning`、`RefreshAgentTrees`、整表刷新三处重算),已完成的 agent 行由后代的运行盖过绿勾——树一折叠,只有截到根的祖先链都亮才看得出下面还在跑。守护:`tests/Forge.App.Tests/TreeRunningDotTests`。**问号跟着待决的问题卡**:`ask_user` 的卡进 `ApprovalQueue.Questions` 时,卡所属会话的行在名称前亮主题色问号(`IconQuestionCircle`,`row-question` 类;问号在未读点之前),卡被回答或撤回即灭;整表重建经 `IsSessionQuestion` 回填,壳只写变了的行。守护:`tests/Forge.App.Tests/TreeQuestionMarkTests`。**未读点属于整轮**:会话自己的这一轮结束时(根会话 `TurnCompleted`、用户驱动的 agent 会话同一条),用户没在看它才在名称前画一个 `StatusUnreadBrush` 圆点(标签标题仍是 `TabTitle` 的 `● ` 字形,树行不再把标记写进文字);子 agent 结束、回执落到运行中的一轮都不打点,只打整轮的结束。守护:`tests/Forge.App.Tests/TreeUnreadMarkTests`。树列表右内边距比左侧多 6px(`8,8,14,8`)。
- 箭头是 Fluent `chevron_right`(`TreeChevronGeometry`,`PathIcon` 填充而非描边),折叠向右,展开转 90°(`FluentIcon.Rotated`);填充图标按 12px 画、在 10px 槽里左右各溢 1px。项目树箭头列再往右让一个面板内边距(6px)。
- 缩进:每级 `IndentMarks.Step` = 箭头槽宽(`ChevronSlot` 10px)+ 箭头与图标间距(`IconGap` 6px)= 16px,行首统一让 `RowInset` 6px。没有箭头的 Agent 行按 `IndentMarks.IconIndent`(6 + 空 10px 箭头槽 + 6 = 22px)起算,子 Agent 行正好比所属会话行深一级。文件树同一套 Step。
- 引导线:文件树与规格树在每个展开的文件夹下画一条 1px 竖线,对齐箭头中线、延伸到最后一个子孙行,画在名称块之外的缩进列上并跟着行盒拉伸。项目树不画(容器/会话/Agent 行统一用 `IndentMarks.Plain`:同样的 16px 进深、不带竖线)。行模型维护"祖先展开"位掩码,`IndentMarks.ForMask` 返回缓存数组,模板不分配;折叠/展开时递归刷新子孙的掩码。
- 悬停/选中底 6px 圆角,从本行箭头处铺到右边,不盖左侧缩进区。文件名用比例字体、正文色;规格树标题是链接样式(点击打开),状态以灰色小字跟在标题后。

**Agent 树。** 会话与它的主 Agent 是同一个东西,只占一行:子 Agent 直接接在会话行下(`PlanSessionAgents` 提上来),展开/折叠交给会话行前那个箭头——点箭头只展开,点标题打开主 Agent 会话;子 Agent 行按 `AgentSubAgentStarted` 的父 `AgentId` 继续嵌套。点子 Agent 行 = 在底部组的子 Agent 下拉里选它(`ProjectTreeViewModel.OpenSubAgent` → `MainWindowViewModel.OpenSubAgentTabAsync`):先把该会话带到主区前台、展开底部组并打开该标签;历史会话走 `OpenFinished`(只读 + 回放 transcript)。底部组当前选中的子 Agent 标签让对应行拿到 `IsActiveAgent` 并换成实心图标(不铺底色);它属于主区正在显示的会话,主区换会话时一并撤掉(`SetActiveSession` 同时清 `IsActiveAgent` 与 `activeAgentId`);点行时标签已开就直接激活、不读库,否则重新打开(`OpenSessionByIdAsync`)。
- 图标按**层级**选:一级子 Agent(根会话名下)用 `TreeIcons.ChatArrowBackDown`(`chat_arrow_back_down`,还能再派生一层),最深一级(`MaxSubAgentDepth` 那层)用 `TreeIcons.ChatLock`(`chat_lock`,不能再派生);行首只放图标,展开箭头跟在标题后。状态是标题右侧一个标记:排队/运行/失败/已停止/未知都是圆点(`Ellipse.status-dot` 的 `agent-*` 变体),正常完成是绿对勾(`IconTodoDone` + `wc|FluentIcon.status-check`),原文案退到 tooltip。**子 Agent 行的名字与标签同源**:实时名单取 `SubAgentViewModel.DisplayName`(活的是模型手里的 `Worker-3`,种类被 Core 净化成非字母 id 时退回「种类 · id」),存储推出来的行取 `AgentKind`(没有种类写「子 Agent」);任务原文永远不当行名,由子 Agent 标签与面包屑的 tooltip 承载(见「子 Agent 区」)。
- 不画引导线,只靠缩进和图标区分层级。图标按 `AgentState` 上色:运行中 `BrandActionBrush` 加透明度呼吸动画(1↔0.45,1.6s),排队/未知灰、完成绿、失败红、已停止橙;动画挂在 `wc|FluentIcon.tree-icon.agent-running` 上**无条件播放**(`TreeMotion` 闸门与偏好 `reduceMotion` 已删除、不加回)。
- **子 Agent 行有两个来源。** 树查**全部**会话,子行按 `parent_session_id` 从存储推出(`PlanStoredAgents`),没打开的会话也有子行与展开箭头;会话一加载就换实时名单(`PlanSessionAgents`),`RefreshAgentTrees` 对没有实时名单的会话继续用存储那份。启动第一遍重建还没有会话,`InitializeAsync` 末尾补一次 `RefreshAgentTrees`;`LoadHistoryAsync` 回放完 finished 名单后发 `SubAgentsChanged`,已加载会话的行切到实时版。**回放每标签一次,两条入口共用同一道闸**:shell 打开会话直接 `LoadHistoryAsync`(随后激活又调 `EnsureHistoryAsync`),恢复的标签只在首个激活时经 `EnsureHistoryAsync` 回放;后到的请求等已在路上的那次,否则 `finished` 多一份子 Agent 行、项目树把每个画成两行。重启后层级靠递归查 `parent_session_id` 还原;存储没有运行状态列,状态从最后几条消息推断(`Cancelled.`=已停止、错误结果或悬空调用=失败、最终文本=完成),推不出显示"已结束"。

**已改动徽标。** 与"改动"面板同语义(对 HEAD 的整树差异、含未跟踪,路径按会话目录裁剪,`scratch/…` 下也有计数);二进制只显示状态字母,绝不显示 `+0 -0`;watcher 700 ms 一跳,补丁按"状态 + 每文件大小/修改时间"指纹缓存,无变化不重算。**watcher 只放过能改变面板的事件**(`Services/WorkingTreeEvents`):`.git` 内只认 `HEAD`、`index`、`packed-refs` 与 `refs/`;被忽略规则隐藏的路径不触发,改了 `.gitignore` 先重载规则再算一次触发。**文件索引只在列出的文件集合可能变了时重走**:新建、删除、改名、目录变化、`.gitignore` 或 `.git/index` 变化(如 `git add -f`、`git rm --cached`),只改内容的一跳沿用已有索引。**一跳只读一次状态**:文件树读到的仓库根与状态(`Git/WorkingTreeStatus`)交给改动面板(算指纹)和 Git 坞;**索引沿用且状态逐条不变时不替换树行**;**建树(池线程)恢复展开的文件夹时不发面板通知**(通知只能在 UI 线程发)。守护:`tests/Forge.App.Tests/WorkingTreeEventsTests.cs`、`WatcherTickTests.cs`、`FileTreeViewTests.A_drawn_tree_with_an_open_folder_takes_a_new_file_on_refresh`。

**会话标签与归档。** 标签按会话 id 唯一:重开同一会话复用并重绑已有标签;归档先关闭其标签再释放运行时与视图模型。

**区域宽度分配。** 每区最小宽度:项目/检视 200px、主 360px;首次布局默认项目 336、检视 336、预览列 420,之后以保存的快照为准。拖分隔条时:
- 另一侧紧邻的区域吸收全部增量;被挤压的一侧,主区先缩到最小,其余区域再按离分隔条由近到远依次缩到最小。边栏越过最小宽度的一半(`CollapseOvershoot` = 0.5)才自动隐藏,主区永不隐藏。
- 空间够但边栏总宽过大时,同样先按顺序缩到最小、再隐藏非 protected 的边栏,主区最后拿到 ≥360px(`protected` 只缩不藏);窗口变窄先缩主区,再缩检视区、项目区,仍不够就依次自动隐藏,变宽的增量给主区。

计算由纯函数 `RegionWidthSolver` 完成,拖动路径不分配内存,松手才写快照。不用 `GridSplitter`。零分配要算上整条同步事件链:`ObservableObject` 缓存 `PropertyChangedEventArgs`,控件只刷新影响自身的属性名。

**面板内边距。** 两档主刻度(`forge-app-ui/R3` 只写转录与主体两档):设置页、会话转录(`ChatTranscriptPadding`)与输入卡(`ChatComposerMargin`)四边 12;横幅(`ChatBannerMargin`)、子代理面包屑条、子代理底部状态条上下 6、左右 12;其余有面板标题栏的主体(项目、文件、TODO、评审、规格树、问题等)**以及终端画面**(`TerminalView` 里 `TerminalControl` 的 `Margin`)四边 8,内层列表不再各留边距。正文就是列表时这 8px 由列表的 `Padding` 承担,否则由正文容器承担,两者不得叠加。终端只给**画面**留这 8px,搜索条与底部状态条仍**通栏**;浮层(palette、计划面板、审批队列、onboarding、对话框)不在这套刻度内。

**Panel 标题栏。** 28px 高(`PanelChrome.TitleBarHeight`,只用于工作台面板)。左侧是标题或选项卡条(只在本组内拖动排序)。`StackPanel.Orientation` 是组件局部的布局责任:未指定时保持 Avalonia 竖向默认,横排的工具条/按钮行在自己的容器上声明 `Orientation="Horizontal"`,Window/App 范围的类型样式不设方向。标题栏文字同一字号、两种字重:单块标题(`PART_Title`)与选项卡标签(`PART_Label`)都取 `FontSizeBase`(默认 13px),标题 `Bold`、标签 `Normal`;字重只取界面字体链上的两档(400 / 700)。浮出窗口的标题行由 `WindowShell` 画(40 px,见「独立窗口与窗口级浮层」),组的工具与停靠键在 `HeaderActions` 里。激活与未激活标签只靠颜色区分(次要色 → 主色)。右侧图标按钮按能力显示:
- 自动隐藏/停靠:两边边栏 panel 有,作用于整个区域;一个按钮、一个名字:tooltip 恒为"自动隐藏",实心图钉 = 已停靠,线条空心图钉 = 已自动隐藏。主区底部组没有这个图钉,它的收起就是下一条的缩小,由会话底部的"SubAgents · 收起/展开"开关、标题栏的还原按钮、开启终端时自动展开驱动。**没有停靠标签就一律缩小**:只靠标题栏工具活着的组没有正文,`WorkbenchLayout.ApplyBottomMinimize` 让它停在标题栏、高度还给转录区;缩小/还原按钮不因此失效,按下还原时组会真的展开,这个手开的空态由 `bottomOpenWhileEmpty` 记着,一条标签停靠或意图被改写就失效。意图(`SubAgentsCollapsed` / 快照的 `bottomMinimized`)与渲染状态是两件事:折叠空组**不写回意图**,意图为"展开"的会话点进项目树时只为**真有活子 Agent 标签**的会话展开(见 `forge-app-ui`「布局快照自管」)。输入条"SubAgents"chip 的强调色跟随真实状态(`WorkbenchLayout.IsBottomBodyOpen` → 会话 `SubAgentRegionOpen`),不跟意图。
- 缩小/还原:有可接收空间的展开同伴时显示(`IconMinimize` → 缩成标题条;`IconArrowMaximizeVertical` → 上下对开的 `arrow_maximize_vertical`,与窗口自身最大化/还原的 `square_multiple` 分开,与文件面板"全部展开"共用一个 key);缩小只留标题栏,正文隐藏但不销毁,同区域的纵向同伴回收高度;预览组缩成检视区顶部整宽标题条,文件与工具列回收其下空间。最后一个展开同伴消失时自动还原。缩小状态不持久化,不替代整个区域的自动隐藏。**唯一的例外是主区**:文档组与底部组随时可缩,两块都缩时两条标题栏上下摆,**前提是两块都还在布局里**(`UpdateCanMinimize` 用 `visible > 1` 门),底部组退出布局时文档组既不能缩也会被自动还原。
- 没有"放大":`PanelChrome`/`PanelModel` 都不带"撑满所在区域、收起同区域其他 panel"的能力;要局部放大用缩小同区域的同伴,或把标签浮出成独立窗口。
- 新窗口/停靠:只给可浮出的对象。
- **主操作在最右**:面板自己的那一枚 `IsAccent`(品牌墨色)工具画在**整行最后**——固定/缩小/浮出/关闭这些 chrome 键之后(`PanelChrome.AccentTools`;`HeaderTools` 拆成普通工具与主操作两组,模型里仍是一个集合,语言切换时的原位替换照样到达两边)。它是这个面板存在的动作(添加项目 / 新建常规对话),不是窗口控制。
- 其他按需工具,如子 Agent 的"SubAgents 历史 (n)":标题栏里是 20px 扁平按钮(文字 13px),点开 Flyout 按菜单式行列出历史会话(单行截断 + 全文 tooltip + `SurfaceHoverBrush` 悬停底色,结局由行首圆点颜色表述,行是共享的 `MenuRow`、整行一个命中区,见 `forge-app-tokens`「控件形态」的「弹层一个样」);空列表时按钮禁用。

除预览组的关闭按钮外不放菜单和关闭按钮;预览组标题栏的 X 倒序关掉组内全部标签 → 组不再 docked-visible、借用宽度归还 Main,与关掉最后一个预览标签同终态。用户关闭经终端与文件内容守卫串行处理,取消即停止;选项卡自带关闭,右键菜单每个选项卡一份实例。选项卡参考 VS 工具窗口标签:25px 高、贴标题栏底边;未激活透明、文字次要色(字号字重同上),悬停转主色;激活标签的轮廓由 `TabHeaderView` 自己画(`Render`,非模板里的 `Border`),底色取页签条自带的表面色(见 `forge-app-ui`「配色」),上两角内圆 5px、两侧边到底边处**向外**拐出 5px 圆角,底边压在标签条下方的 1px 分隔线上。**外翻绘制在控件矩形之外**:`TemplatedControl` 默认 `ClipToBounds=True`,TabHeaderView 主题须设 `ClipToBounds=False`,`PART_Tabs` 同样禁用子裁切并左右留 5px 安全区。可关闭标签预留 16px 关闭槽与 6px 间距,× 只在激活或悬停时可见;标签前的 14px 图标与项目树同一行一致(判据 `SubAgentViewModel.IsFirstLevel`:父链接为空或 `"root"` 即一级),`IsIconVisible=false` 时不预留宽度;不可关闭的标签(TODO / 评审 / 规格树)无关闭槽,左右内边距对称(`12,0,12,0`)。标签放不下时右端出现 `…` 按钮(`PART_Overflow`,20px,独占 `Auto` 列,实心圆点 `IconEllipsisSolid`):列出不在视口内的标签标题,点标题激活并滚进可视区;**激活即现身**(`TabGroupModel.ActiveTab` 经 `RefreshActive`),已完整在视口里的不滚;溢出判定每次 layout 后用 `ScrollViewer` 的 `Offset`/`Viewport` 与各标签 `Bounds` 比较,只在翻转时写 `HasOverflow`,滚轮横向滚动保留。

### 文件预览与编辑器

**文件预览与编辑。** 文本文件即进 AvaloniaEdit 可编辑视图,默认不换行;20px 图标切换换行;支持选择、复制、撤销/重做与工具栏保存/Ctrl+S;不切换着色预览与无着色编辑模式。文本与符号不得过滤或用占位字符替换。原生文档与撤销历史属于文件模型,切标签或分离视图不销毁缓冲,并保留模型侧的诊断、语义 token 与内联提示缓存(分离时暂停后台刷新,切回先渲染缓存再续拉)。着色用 AvaloniaEdit.TextMate,不重建全文件行列表。**着色安装不在点击路径上**:一次打开要新建整套 TextMate 安装(`Installation` 只收 `IRegistryOptions`),含文法表、文法与着色后那轮布局,耗时与文件大小无关;因此推到 `DispatcherPriority.Background`:点击那趟只读文件、绑定文档、按纯文本排一次版,颜色随后补上(文法表 `RegistryOptions` 按主题共享,见 `tools/Forge.Bench -- editor.preview`),`HighlightingInstalled` 与语义叠加的重新排序仍按原时序;原生文档增量镜像到 `Forge.Editor.TextDocument`(批量更新合并提交),保存经其原子编码保存,保存中的后续编辑保持脏;镜像故障须可见,保留原生未保存文本并阻止错误保存。读取/物化/保存在线程池;内容显示不等 LSP 启动,后台打开语言会话,变更/保存/关闭沿既有同步泵,失败显示独立语言服务状态;移除工作区或关闭项目前关闭对应工作区的 LSP 会话(`CloseWorkspaceAsync`)。打开的文件在外部磁盘变更时(如 Agent 工具写回或 git 切分支):未脏文档自动平滑同步最新内容并沿 `didChange` 通知 LSP,有未保存编辑时保留本地内容并在顶部横幅提示外部改动与重载入口。绝对路径去重复用文件标签。未保存关闭/替换需确认,多文件全部通过且内容未变才继续;保存中禁止替换/关闭。归档不保存也不丢弃仍打开的编辑;加载取消、标签关闭取消在途加载和语言会话打开。

超过 8 MiB 明确拒绝;超过 1 Mi 字符跳过 TextMate,仍可显示、编辑和保存完整文本。预览/文件列之间拖动保持检视区总宽,在预览最小宽与文件侧栏最小宽之间分配。

**文件编辑与行评审。** 同一代码视图支持文本/行号选择、复制、撤销/重做、保存,语言服务沿 `Forge.Editor` 接入。选中文本或点行号出现评论图标,点开锚定所选末行的浮动评论框(行范围 + "保存草稿 / 立即发送 / 取消");草稿复用 `ReviewStore`,单条发送只含该评论,批量把当前文件草稿合成一条消息,队列接受后才标记已发送。浮层不推开代码、不插入占位文本,自身输入和复制不被编辑器截获。

**评审面板按文件分组、可批量,发送按文件原子。** 面板顶部并排两枚动作(同一行,放不下才换行;两者的可见条件各自独立,不得摆进同一个格子——叠字就是这么来的):「评审下一步」跳过台账中最新结论已为 `Approve` 的步骤,每次点击只把计划里下一个待评审步骤(进行中或未通过的已完成步骤)交给评审(一次只跑一个),「完成本轮」记录一次**人工批准**(与 reviewer 的 approve 同一种覆盖——按当前工作树指纹写 ledger,refused 时说明原因),并把已解决/已驳回的意见归档;它有未解决阻塞意见时不执行(与门禁同一条判定),没有进行中的步骤时也不执行。评审结束时发一条 Info 通知(按 `session+step` 去重),这条通知只是提醒,发现仍在面板里。列表上方是「整体评论…」:一条不挂在任何行上的意见(`Kind=Review`),创建时同样盖上当前 `in_progress` 步骤 id,保存进它自己的评审级分组。列表按文件分组(`ReviewFileGroupViewModel`),按路径 ordinal 排序(评审级空路径分组在前):文件头一行是折叠按钮、可点开的路径(评审级为「评审整体」且不可打开)、该文件未解决的阻塞/重大意见计数徽标、 「完成」动作与一行三段计数(`草稿 n · 未解决 n · 已解决 n`);展开后是该文件的三个子段(草稿 / 未解决 / 已解决,各只在该文件有对应行时出现),草稿按文件内顺序编号「1.」「2.」。折叠状态按路径保留(刷新与别的写入不重开),切换会话时清空。**行内排版以评论本身为先**:草稿与未解决行先写正文(自动换行)、再写 meta 行(作者·严重度、位置 `Line`、状态词)与 agent 的回答,已解决/已驳回行压成一行带删除线的摘要;动作仍只写 `ReviewStore`,刷新一律由 `ReviewStore.Changed` 触发(面板、计划行、浮层各自按 workspace+session 过滤,跨线程经 UI 线程投递)。**行本身可点**:点正文、文件头路径或草稿「编辑」都走同一个锚点感知的 `ReviewOpenTarget`(路径、行区间、旧/新侧、是否区域、评论 id);工作树侧行意见打开文件编辑器并滚动选中行区间,旧侧意见打开已改动 diff(必要时切到并排以显示旧侧)定位到旧侧行,区域意见打开该文件预览,评审级意见不跳转;目标面滚动到该评论并打开只读卡片(`ReviewOverlay.Reveal`),文件打不开时回退到已改动 diff。文件头打开该文件(取组内第一条有位置的评论的锚点策略),指南步骤打开文件编辑器;顶层另有「正在读取…」与(无内容时的)「读取失败,点这里重试」状态行,列表有内容时读取失败只写状态行,不用占位盖住列表。该行按当前状态现建的一枚 `⋯` 菜单:草稿给「发送 / 编辑 / 删除」(编辑只在能打开文件的草稿上出现),未解决给「解决 / 驳回 / 降级 / 标为阻塞」,`disputed` 给「接受驳回 / 维持」,`awaiting` 给「回答」,已解决/已驳回没有动作、不画 `⋯`。勾选按 id 记在面板(刷新后只保留还在的行,切会话清空):草稿与已解决/已驳回行可勾,未解决行不可勾;面板底部批量条只在有草稿或有勾选时出现,按勾选显示「已选 n」「发送所选 n」「删除所选 n」「归档所选 n」,有草稿时另有「发送全部 n」。发送走 `ReviewSender`,按文件分组、每组一条消息且**只包含被勾选的草稿**(`ReviewDispatcher.BuildSelectedAsync`,每条消息带评论 id `[rc/<id>]` 与代码摘录),队列接受后才标记已发送,一组失败或撤回只影响该组并把原因写进状态行。**评审面板是能操作的面板,不是只读列表。** 文件头另有「完成」:写的是改动视图同一个已看标记(`ReviewMarkKind.Viewed`,内容指纹由改动视图提供),该文件还有未解决的阻塞/重大意见时拒绝并点名——同一个判据,同一个答案。人写的草稿默认 `note`(不阻塞),「标为阻塞」对任意未解决的普通意见(含整体意见、区域意见与创建时未挂步骤的意见)可用,执行时按当前 `in_progress` 步骤加盖 `stepId` 后升为 `blocking`(无进行中步骤时提示拒绝),是唯一让人工意见拦步骤的入口。**浮层画全部状态,不只草稿。** 已发送(`disputed`/`awaiting` 也算)是实心标记,已解决与已驳回是浅色小点(仍标出"这行曾被评论"),同一行多条按 id 顺序错开不做叠死;任何一条点开只读弹层(正文可选中复制、行号用存档行号、状态行给出作者/严重度/状态,只有关闭键),它复用草稿那张卡片但不碰草稿状态机。重载时先比对整份读取结果(草稿按 id+正文、已存意见按 id 集合),内容没变就不重载,免得别的写入把正在打字的 composer 关掉——代价是别人对已显示评论的 resolve 要等下一次重载才折成小点。

发送目标统一遵循 `forge-app-sessions` 的评审意见投递路由(归属的根会话或用户驱动 Agent 会话 → 模型子 Agent 回其父 Agent 会话 → 目标已归档/移除时回退同工作区活动根会话并改挂意见 `session_id`),忙时排队;草稿可基于未保存代码,发送前必须保存成功且锚点仍有效,失败保留草稿;普通文件仍可编辑保存,无所属会话时不启用评审发送。锚点须跟随文本变化,无法重定位时明确显示失效。开启 `planApprovalRequired` 且计划未批准时,从应用内打开 PR/MR 一律硬拒绝并提示先批准计划。

**diff 中的行评审。** 改动视图复用同一套浮层:`ReviewOverlay` 绑定 `IReviewSurface`,文件预览由 `FileReviewController`、diff 由 `DiffReviewController` 实现;选区按行映射到 (文件, 侧, 行号):新侧 `Side=Worktree`,拆分模式的左(旧)编辑器 `Side=Base`(锚点为空、钉在撰写时的 `base_commit` 上,不重锚,行号漂移退回文件头),统一/堆叠模式只评新侧;跨文件或只落在占位行上不出评论图标。锚点用该文件的真实 `FileDiff`,发送不保存文件,存储同 `ReviewStore`。草稿按所在侧坐标存,被折叠时显示在折叠条上、文件折叠时显示在文件头上;两侧草稿各自建包发送(`BuildSelectedAsync`),不带另一侧的意见。

**按文件「完成」,被意见拦住时说不。** 改动视图按文件只有一个状态:**完成**(`ReviewMarkKind.Viewed` 那份 `review_marks` 行):顶栏 `完成 a/N`、底栏进度条与文件头那枚勾是同一个计数,底栏两个动作叫 `全部完成` 与 `下一个未完成`。**失效依据是内容指纹**:标记存该文件那次 diff 的 `DiffBlocks.Fingerprint`(路径、状态、旧路径、二进制位与各变更块的哈希),不含未改动的行,`ApplyFullContext` 后仍是同一个标记。**完成被评审拒绝:** 有未解决 blocking/major 意见时不许标完成——勾上去会退回、不写标记行、状态行说「这个文件还有 N 条未解决的意见」;判定用 `ReviewStore.OpenBlockingByFileAsync`(工作目录 + session,键是仓库相对、`/` 分隔的路径),口径 `ReviewComment.IsBlocking`:`status='sent'`、未归档、未解决/未驳回、major 或 blocking;草稿与已驳回不拦,评审级意见(空路径那组)不拦单个文件。每次勾选现读一次,刚解决的立刻放行;存储读不出按"什么都不拦"并记日志。**「全部完成」跳过被拦的文件并点名叫它们**,超过 3 个只列前 3 个加省略号;取消勾选永远允许。

实现状态:采用 AvaloniaEdit + 浮层 + 原生 LSP 交互;依赖白名单与语言范围见 `forge-editor`「AvaloniaEdit 与自有实现的边界」。构建通过不替代真实编辑、评论提交与 Native AOT 发布验证。

**编辑器能力全集与入口。**
- 折叠:安装 `FoldingManager` 与 `FoldingMargin`,范围优先取 `textDocument/foldingRange`,否则结构启发式(`Forge.Editor.Folding.StructuralFolding`),XML/HTML 用库自带 `XmlFoldingStrategy`(判据与上限见 `forge-editor`「折叠范围」)。文本变化后 250ms 防抖重算,结果按文档版本校验,过期即丢。折叠状态属于控件,不写盘、不跨标签继承。超过 20000 行不折叠并在编辑器提示行说明。
- 显示与交互开关:行号、空白、制表符、行尾符、控制字符、文档末尾以下滚动、当前行高亮、超链接、自动折叠、缩进宽度、Tab 转空格、列标尺、着色主题(跟随界面/固定亮/固定暗)。全部落 `settings.json` 的 `preferences` 段(每项可选、缺失取默认),设置页"编辑器"分区给出默认值,改动立即套用到已打开的编辑器。
- 入口:工具栏 `⋯` 与右键菜单共用同一份**菜单构建逻辑**,但各自持有实例——两个宿主都是 `MenuFlyout`(放置方式不同:工具栏 `Bottom`、右键 `Pointer`),一个控件不能同时待在两个菜单里;两边都开 `OverlayDismissEventPassThrough`,菜单开着再右键就是「关掉并立刻重开」,而不是只关掉、要第三次点击才回来。菜单项无绑定:打开时读设置、点击时写设置(Native AOT 安全)。**每个宿主只建一次树**(一个控件不能同时待在两个菜单里),打开时由 `EditorMenuBuilder.Menu.Refresh` 把勾选、可见性(格式化一项只在语言服务支持时出现)、快捷键与文案刷新一遍——行实例跨多次打开存活,这是二级菜单不卡的原因:每次重建要重新套 11 行模板,「显示」弹开 30–40ms,刷新同一棵树约 10ms(实测,`OverlayPopups` 已开,不含原生弹窗开销)。框架菜单的两个 glyph 一并在 8(菜单里的记号比 12 的图标档小一档):勾选列由 `MenuItem /template/ ContentControl#PART_ToggleIconPresenter` 收到 8,子菜单箭头的 8×16 是模板值、由 `Views/MenuGlyphs` 在 `TemplateApplied` 时写成 8(等比重排后实际画成 4×8)。内容:撤销/重做/剪切/复制/粘贴/全选、显示开关、折叠命令、转换命令(大小写四种、前导 Tab↔空格、缩进选区、删除行)、查找/替换。Ctrl+F / Ctrl+H 用库自带 `SearchPanel`;Ctrl+Shift+[ 折叠当前块、Ctrl+Alt+[ / ] 全部折叠/展开。
- 选区配色:遵守 `forge-app-tokens`「交互色」的**选区标准**——`EditorSelectionBrush` 是 `SelectionBackgroundBrush` 的别名,并清掉库主题给的深底白字前景与边框,选中文字保留语法色;搜索命中底色同理用半透明黄。
- 评审图标位置:评论图标挂在选中终点(或行号点击所在行的行首)的**右下角**,靠右边界放不下就翻到左下方,并始终夹在可视区内。
- 多光标:库 12.0.0 **没有实现**(源码只有单 `Caret` 与 `RectangleSelection`)。改用矩形(列)选择:保持 `EnableRectangularSelection`,Alt+拖拽选出一列后输入/删除作用于整列,并在设置页与菜单里写明。
- 行内 adornment:诊断行尾按严重度着色的圆点(零文档长度元素,不改文本与光标;悬停显示该行消息),以及折叠占位符。库 12.0.0 的 `ShowTabs` 无读取者,`¶` 与 `→` 由 Forge 自己的零长度元素绘制;空格与控制字符框仍用库的内置生成器。
- 超链接:只认 http/https/mailto,需 Ctrl/Cmd,交给系统默认程序(经 Avalonia `Launcher`);Forge 在编辑器层接管 `VisualLineLinkText.OpenUriEvent`,失败写编辑器提示行。
- 补全:按服务器声明的 `triggerCharacters` 自动触发,服务器支持补全时敲词首字符(ASCII 字母、`_`)在无列表时也自动请求(带防抖)——无结果或失败则静默,不退回文档词表,也不写状态行;自动打开的弹窗只接管上下键(Home/End/PageUp/PageDown 与 Esc 仍归编辑器),过滤到空时关闭;弹窗内的 `ListBoxItem` 用 `completion` 类拿回可见的选中背景;`isIncomplete` 在下一个字符后重试,`InsertTextFormat.Snippet` 的项按纯文本插入(`${1:name}`→`name`,占位符无默认值则不插入,选择项取首项,畸形片段整段消失,不做 Tab 占位符跳转);无会话或服务不支持时用文档词表补全(光标附近窗口、200 项上限)。

**语义 token 叠加。** 服务器声明 `semanticTokensProvider.full` 时,`SemanticTokenColorizer`(`DocumentColorizingTransformer`)把分类叠在 TextMate 词法色之上:词法层给"看起来像什么",语义层给"实际是什么"。按行索引与 delta 解码见 `forge-editor`「语义 token 的按行索引」;颜色取自编辑器自己的 `Syntax*Brush`(即 Dark+/Light+ 调色板,与周围 TextMate 文字同源),按编辑器实际使用的主题变体解析(`EditorSettings.Theme` 固定主题时也一致)。请求时机:视图绑定、编辑尾沿防抖 400ms(后到编辑重置窗口)、`workspace/semanticTokens/refresh`、打开后 2.5s 一次兜底;映射在 UI 线程之外完成并使用与响应对应的文档快照版本,过期就立即再要一份。

**查找引用。** Shift+F12 向服务器要 `textDocument/references`(含声明),结果按「本文件在前,然后路径、行、列」排序并去重。列表(`Views/ReferenceListView`)是**编辑器视图内的浮层**——挂在 `ReferenceLayer` 画布上,和悬停卡片同一套坐标与同一份落位算法(`PlaceAboveSymbolLine`):底边压在被查询符号所在行的上沿再上 2px,上方放不下才翻到该行下方,横向夹在视图内;不用 `Flyout`,弹窗位置属于平台、与被查符号无关。列表宽度 460,视图更窄时收到视图宽度。关闭路径与悬停卡片一致:`Esc`、在正文里按下鼠标、滚动、换文档/换绑;关掉时把键盘还给编辑器。行显示 文件名 · 目录 · 行:列,**整行是共享的树行面**(`Border.tree-row-content`,悬停 `SurfaceHoverBrush`)并带手型指针——它表示「这一行能带你去别处」;打开仍要 Enter 或双击:单击只选中,一个手势不回答两个问题。跳转时本文件用 `RevealEditorPosition`,跨文件走与定义跳转同一条「沿源文件工作区打开并定位」的路径。状态行写「没有找到引用」;未声明 `referencesProvider` 时写「不支持查找引用」。请求绑定绑定代次、文档版本与编辑器实例,过期即丢。

**悬停卡片。** `textDocument/hover` 的答案用**卡片**呈现,不再走系统 ToolTip。
- 时机:指针在同一符号上停 200ms 就发请求——用编辑器自己的空闲期,比平台 400ms 的 hover 事件早;平台的 `PointerHover` 仍接着走,两路共用同一份去重(同符号不重复请求)。换符号原地换卡片内容与锚点。
- 位置:卡片是**编辑器视图内的浮层**(`HoverLayer` 画布,与行评审层同一种做法),不是 Popup 窗口——它按编辑器自己的坐标贴在符号所在**行**的上方:底边落在那行的上沿再上 2px,锚点取行的上沿(`LineTop`)而不是符号偏移所在的位置(`LineBottom`)——后者会把整张卡片压在被解释的那一行上;夹在视图内,上方放不下时翻到该行下方(顶边落在行的下沿再下 2px),滚动即关闭;指针从符号移到卡片有 220ms 宽限,移入卡片取消关闭——这是从符号走到卡片上按按钮的唯一通道;`Esc`、在正文里按下鼠标、滚动与重绑定都会关掉它。
- **不用 Popup**:先是不开 light dismiss 会被全窗口遮罩夺走指针(卡片刚出现就被 220ms 宽限关掉,实测),换成 `PlacementRect` 锚定后仍在真实窗口里不显示——于是改成视图内浮层,渲染与置位都由编辑器自己负责。"点别处"由编辑器的按下处理:`OnEditorLspPointerPressed` 先 `CloseHover`;卡片自己的按钮在浮层里覆盖在正文之上,按它们不会落到编辑器。
- 内容:该偏移上的诊断(与行尾圆点同源)在前,服务器原文在后。客户端声明 `contentFormat` 为 `markdown` 优先,所以原文按 Markdown 解析(`MarkdownBlockParser`,与回复卡同一份 AST)后由 `EditorHoverBody` 单控件自绘:段落/标题/列表/引用/表格/分隔线变成带行内样式覆盖的缓存 `TextLayout`,代码块是真正的代码块(语言标签 + 复制 + `CodeHighlighter` 的 TextMate 颜色,同步着色),而不是剥掉标记的纯文本;服务器明确给 `plaintext` 时按原文显示、不解析 Markdown。单次答案的原文截到 4000 字符。**卡片里的代码块换行而不是横向滚动**:卡片宽上限 560、下限 220,未排版的后续块尚未构建时先取满可用宽、全部建完后取内容自然宽(下限 220),单行签名不能藏在横向滚动条后面;回复卡里的代码块仍是横向滚动。**正文不再建 `MarkdownTextView`/`MarkdownCodeBlock`/`ScrollViewer` 控件树**:每次悬停只解析一次并排版视口附近的块(下方未显示的块随滚动按需补齐),`Render` 单趟画缓存布局,卡片显示后不再有后台着色或控件重排;正文高度夹在 260px,超出用滚轮滚。数学公式、图片与 Mermaid 围栏在悬停卡片里以文本/源码呈现,不建渲染控件;代码块复制钮与可打开链接由正文自己命中(`LinkLauncher`),正文文字不提供拖选。
- 可点:底部「转到定义」「查找引用」两个动作**靠卡片右端**,走与 F12/⇧F12 同一条请求路径,执行前先关卡片。卡片没有"固定":一个要靠手一直停在卡片上的浮层不需要第二个把它留住的开关,`Ctrl+点击` 那个手势已经是跳转定义(见下文交互边界)。

**代码操作、重命名与内联提示。** 能力声明、`WorkspaceEdit` 规则与 `prepareRename` 线形在 `forge-editor`「代码操作、重命名与内联提示」;这里只定 App 的请求时机与落地。
- 声明 `codeActionProvider` 时,光标停下 300ms 后以选区 range(无选区则光标处零宽 range)并携带与该 range 重叠的当前文档 `context.diagnostics` 要 `textDocument/codeAction`,有结果就在行号与正文之间的 margin 画一枚灯泡;该 18px 边距**恒占宽**,有无操作只改变是否绘制与是否给手型指针(按需伸缩会让正文在光标换行时横向跳动);服务器 `workspace/codeAction/refresh` 经 UI 线程派发。点击灯泡或 Ctrl+. 弹出列表(标题 + kind,`isPreferred` 排前,`disabled` 的项禁用并给原因 tooltip)。
- 执行时只有 `data` 的动作先 `codeAction/resolve` 再应用;`WorkspaceEdit` 只认文本编辑,当前文件与其他已打开标签页的文件均在各自编辑器文档中合并成一个撤销步应用(并正常触发 `didChange`),未打开的其它文件在线程池里读—按目标文件自身行尾符映射—原子写回,单文件要么全应用要么整份丢弃,丢弃数写进状态行;文件资源操作与只带 `Command` 的动作不执行,只计数。声明 `renameProvider` 时 F2 先 `textDocument/prepareRename`(声明 `prepareProvider` 时)取服务器占位符,输入框预填它(否则预填光标处标识符),Enter 走 `textDocument/rename` 的 `WorkspaceEdit`,与代码操作同一条应用路径;服务器不支持重命名时 F2 不弹框,只在状态行说明。
- 声明 `inlayHintProvider` 时在视图绑定、编辑防抖(与诊断同一 500ms,后到的编辑重置窗口)、滚动视口变化防抖与 `workspace/inlayHint/refresh` 时按当前可视视口(含上下缓冲行,无视口时取文件末行末列)拉 `textDocument/inlayHint`,空 label 的提示在 `resolveProvider` 下逐条 resolve(每次答案上限 32 条);提示是零文档长度元素,画在对应偏移,不改文本、不进光标与复制,渲染只读可见行的按行索引(`InlayHintLineIndex`),同偏移只留第一条,编辑期间偏移随文档改动同步平移且切换主题时刷新画刷。开关在编辑器菜单「显示」里的「内联提示」,默认关,写穿偏好 `EditorShowInlayHints`(重启保留;编辑器设置分区的模板在冻结的 `App.axaml` 里,分区行待解冻)。

**问题面板。** 右侧工具组**不再有 `问题` 标签**(工具组只有待办、评审、规格树三个固定标签);问题从编辑器自己的入口走:
- **编辑器状态行**:`FileDocumentView` 底部 24px 一行,只在源代码编辑视图出现(图片/Markdown 预览不出现),显示**当前文件**的错误/警告/信息/提示四个计数(颜色点 + 数字,数字来自同一份 `bridge.Diagnostics`,随每次诊断落地重算)。点击该行任意位置浮起问题面板,再点收起;`Esc` 由编辑器视图自己的隧道处理器关闭,焦点落在面板行里也生效。
- **浮起面板**:同一份 `ProblemsPanelView`,挂在编辑器底部、**覆盖**正文(高度 320 起,最小 160、最多留 120px 给编辑器),面板**不投阴影**。它的**上沿就是分隔线**,按停靠面板的 `PanelSplitter` 同一口径画:1px、色取 `BorderBrush`,线落在面板自己的第一像素上,严重度筛选带紧接其下,线上、线下都不留底色条;抓取带 6px **跨在线上**(线上 3px 落在代码上、线下 3px 落在筛选带首行上),指针落在这条带里或整个拖动期间线变 `BrandInteractiveBrush`。颜色只能写在样式里(`Border.grabber-line` 的 `:pointerover` / `.dragging`):线自己带一个局部底色就会压过这两个状态,交互色永远不出现。它盖在文字上而不是占一行——开关面板不得让读者正在看的那行移动。面板自己的同一行里,左端是严重度筛选带,右端依次是 `修复所选 n 条` 与关闭按钮(关闭用全应用同一枚 `IconClose` 12px 图标,抛 `CloseRequested` 由宿主收起);面板不再有底部按钮条。外壳在打开每个文件标签时把**同一个** `ProblemsPanelViewModel` 交给文档(`AttachEditorNavigation`),所以状态行、面板、交给 Worker 的所选都是同一份数据。
- 面板内容(数据源、筛选带、行结构、交给 Worker)不变,列表仍列**当前工作区**(活动会话的工作目录)的诊断,不限于当前打开的文件;切会话即切工作区,没有活动会话时列表为空并写明。数据来自 `WorkspaceDiagnostics`(聚合规则见 `forge-editor`):订阅 `SessionStarted`/`SessionClosed` 与每个会话的 `Diagnostics.Changed`,把变化冒泡成一次通知,面板合并成一次 UI 线程刷新,展平与排序在线程池上做。
- **筛选带**与文件面板顶部的 `全部 / 已改动` 是同一条带(`Border.band`,28px,见 `forge-app-tokens`「控件形态 › 带行」):`全部 / 错误 / 警告 / 信息 / 提示` 五段**单选**(`Button.tab` + `Border.count-badge`),每段徽标是该**未过滤**总数,切段不改数字;窄于约 340px 时整条带横向滚动。**没有刷新按钮**:发布本身就是刷新信号,"只在被显示时刷新"由附加到可视树/`DataContext` 变化时的首刷承担,语言切换后重建文案。
- **每行**:整行就是点击靶。行面(`Border.tree-row-content`)占满面板正文的 8px 内框(见「面板内边距」),行内不再叠第二层 padding;行首 3px 严重度竖线(错误/警告/信息各一色,提示取弱色)是行面**内部**的标记,内缩 6px 与树的行首同一条刻度,行内容上下各 3px。第一行是文件名(14px 等宽主色)+ 目录(12px 弱色,相对工作区)+ 右侧位置(12px 次要色)与规则代码(11px 弱色),四段**共用一条基线**(小字号挂在行字号 14px 的 run 上);第二行是消息,**一行**省略号,全文挂 tooltip。行面与已改动树同构(悬停 `SurfaceHoverBrush`、选中 `SurfaceSelectedBrush`)。
- **打开与勾选是两件事**:行首 22px 列放一枚多选框(`ProblemRowViewModel.IsPicked` 是唯一选择源),勾选才会改变「修复所选 n 条」;行本身的 Button 只负责打开文件并定位到诊断,不再选任何东西。`Shift`/`Ctrl` 连选与锚点已删除——同一个手势回答“读这条”和“把这条交给 Worker”两个问题,误点就会把不相干的问题送进草稿。诊断刷新后消失的行退出勾选(按行对象对账,不按下标)。
- **交给 Worker**:列表下方满宽一枚 `Button.tinted`,"修复所选 n 条";未选或无活动根会话时禁用(45%),原因写 tooltip。点击 = 在**该工作区活动根会话**下新建一个 Worker Agent 会话(与树的「新增 Agent 会话 → Worker」同一条路),并把所选诊断预填进输入框作为草稿(引导句 + 每条 `- [严重度] 路径:行:列 — 代码 消息`,最多 40 条,超出写"另有 n 条已略去");不自动发送,也不弹对话框。

超过 2000 条只列前 2000 条并明说已截断。

**顶部横幅与 Toast。** 随文件长期成立的状态(没有语言服务器、服务器起不来)是编辑器顶部的横幅(`LspBanner`,可关闭,关闭按"种类:语言"在本次运行内记住);一次性事件(改用配置的服务器、`languages.json` 有误)是 Toast(`EditorServices` 订阅 `ServerFellBack` 与 `LoadErrors`)。**启动工作区的语言表里没有一个在本机存在的服务程序、而根目录是代码项目时,启动即一条 Toast**(`LanguageServerStartupHint`,key `lsp-missing`):判据是**语言表里有没有哪个语言的服务命令在本机解析得到**(`LanguageServerProcess.ResolveExecutable`),不是"语言表里有没有语言写着服务器",也不是"发现结果是否为空"。内置 C# 条目无论装没装都写着服务器——那是编辑器知道该找什么的方式,所以按"写着服务器"判定会让这条提示在没装 roslyn 的默认机器上永不出现,正是它要覆盖的那台;反过来,用户自己在 `languages.json` 写的服务器并没有被"发现",却完全能用,`ServerOrigin` 也答不了。两条都只能问磁盘。**读的是哪个语言表**:`EditorServices` 合成的那一份——内置默认 + 全局 `languages.json` + **该工作区的 `.forge/languages.json`** + 发现的服务器,与编辑器、五个代码智能工具拿到的是同一张表;只读全局表会让按这条提示写好工作区配置的用户每次启动都再收到同一句假话。这一份**不经服务器池的缓存**取:池在首次使用后保存某工作区的表、只在关闭工作区时丢弃,提示若把它填上,用户按提示写好的配置要等到重启才生效——所以提示与池共用同一个合成函数,池负责缓存,提示不负责。**回退也算**:发现的那个起不来时,后面那个用户配置的服务器是 `LanguageDefinition.Fallback`,服务器池会用它启动,所以它解析得到就没有缺口——只数 `Server` 会把一台有可用回退的机器报成没有服务器。判定"项目文件"用 `RepoMapTool.IsBuildEntry` 同一张名单,只看工作区根目录一层——不为一条提示在启动时走整棵树;非项目目录不发,因为那种目录本来就不需要服务器。

**更多语言交互。** 签名提示(编辑器视图内的浮层——与悬停卡片同一个 `Canvas` 画布体系,`Popup` 的实现在本机不显示——按光标矩形贴在光标**上方**,夹在视图内,上方放不下才翻到下方;一次列出服务器给的全部重载,激活行用选中底色 + 2px 品牌色左条并展开该行文档,当前参数加粗加下划线;点击行或按 ↑/↓ 只移动高亮与文档,不改文本,`Esc` 关闭;行数超过 260px 才滚动)、符号高亮(`EditorDocumentHighlightRenderer`)、格式化(Shift+Alt+F 与菜单,有选区且服务器支持时只格式化选区,作为一次编辑应用)、工作区符号搜索(Ctrl+T:向本工作区所有支持的服务器请求,轮流取一行合并,全部失败而至少一台报错时状态行可见)、补全项的 `resolve` 预取与迟到的附加编辑;协议见 `forge-editor`「更多能力」,防抖与上限见 Docs/06。无能力时不发请求,自动发起的(签名提示、高亮)失败静默。

语言交互边界:原生补全窗口、诊断波浪线、悬停卡片(Markdown 渲染 + 转到定义/查找引用)、语义叠加、引用列表与 F12/Ctrl(或 Cmd)点击定义跳转。声明不支持 `insert/replace` 之外的 item defaults;异步结果须验证文档、版本、会话与绑定代次,分离视图取消请求;跨文件定义沿源文件的工作区与固定评审会话打开,显式无所属会话不得回退到活动会话。

**语言服务器来源。** 除 `languages.json` 显式配置外,启动时自动检测本机已装的语言服务器(`Forge.Editor.Languages.LanguageServerDiscovery`):PATH 上的已知命令、VS Code / Cursor 的扩展目录(含 C# 扩展里的 Roslyn LSP、`.roslyn` 同名片与 OmniSharp)与安装目录自带的 JSON/CSS/HTML 服务。检测有界且离线,不下载、不安装、不探测;命令表、层叠与"发现优先,用户配置兜底"见 `forge-editor`「自己装的语言服务器」「发现优先,用户配置兜底」。App 侧多这三条:
- 安装目录按三种布局展开(根、`resources/app`、`<版本>/resources/app`);每个扩展最多看 32 个版本(按版本号取最新),不存在的目录直接跳过。
- 带注释的 JSON 用独立的 `jsonc` 语言(`.jsonc`、`tsconfig.json`/`jsconfig.json`/`devcontainer.json`,以及 `.vscode` 目录下的任意 `.json`;判定顺序是精确文件名 → `.vscode` 路径段 → 最长扩展名),否则 JSON 服务器把注释当错误。TypeScript 带 `initializationOptions.tsserver.path`,来源依次是服务器同级的 npm 全局 `node_modules`、npm prefix、编辑器安装目录自带的 `typescript`;找不到就不带选项,让工作区自己的 TypeScript 生效。
- 不使用 Pylance。命中后静默使用,并在编辑器状态行写明"语言服务:<服务器名>(来源)"(启动器被隐藏时取实际被启动的文件名);仍找不到时提示里说明已查过 PATH、npm 全局安装目录与 VS Code 扩展/安装目录。

**诊断的两条来源与 Roslyn 的加载前提。** 推取两条链路、`window.workDoneProgress`/`workspace.diagnostics.refreshSupport` 的声明与 Roslyn 的 `solution/open`/`project/open` 见 `forge-editor`「诊断:推送与拉取」「客户端持有的服务器设置」(不发则 `.cs` 停在"杂项文件",没有诊断、悬停与跳转)。App 侧:支持拉取的服务器由编辑器在视图绑定、编辑防抖 500ms 与 `workspace/diagnostic/refresh` 时主动拉取,结果写回会话诊断存储后走与推送同一条渲染/重放链路;首次拉取可能早于项目加载被丢弃,打开后还有一次延时重拉;服务器用 `$/progress` 报告加载时状态行显示"正在加载项目"。

评论提交边界:草稿可基于未保存代码,发送前保存并验证锚点与内容仍一致。队列接受与数据库标记不是跨系统原子事务,不承诺 exactly-once 或崩溃恢复;接受后标记失败必须提示并在本次运行中阻止重复发送,后续提交或重载时重试。被撤回或所属会话关闭的未送达消息恢复为草稿,恢复失败须提示并阻止再次发送;标记与恢复按同一 ReviewStore 串行化,避免重试覆盖撤回状态。已交给运行时的消息不恢复,退出时异步恢复可能未完。保存草稿期间禁止取消释放其锚点。持久草稿不记基准提交,重载靠保存的文本锚点;唯一匹配重定位只搜 ≤20000 行的文件,超过时接受原位置精确匹配,失配不得发送。

### TODO 与计划面板

**TODO 面板(分组 + 步骤)。** 结构同 `todos`/`groups`:置顶输入行 → 进行中分组(组行 + 缩进步骤)→ 待排散项 → `完成` 区,历史压底。置顶行 = 计划按钮 + 无边框 `TextBox`(占位 `todo.addPlaceholder`)+ `＋`,在 `ScrollViewer` 外所以永远可见;计划按钮(`plan-open`,角标 `plan-awaits-approval`)是计划浮层唯一入口,无会话时禁用;`＋` 与回车同一条 `AddCommand`。加进来的是 `TodoOrigin.User` 待排散项(agent 接手时 `todo promote` 成组)。分组行 = 状态图标 + 标题(`FontSizeBase` + `Bold`)+ `已完成/总数`;未完成分组始终展开、无删除与折叠入口。步骤行缩一级,左侧 1px 引导线**居中在分组行状态图标那一列**(固定 30px)。
- **状态图标四态且不可点**:未开始空心圆 / 进行中品牌色点圈(`BrandActionBrush`)/ 暂停灰 `⏸` / 完成绿 √(`IconTodoPending`、`IconTodoInProgress`、`IconTodoPaused`、`IconTodoDone` 在 `Resources/Icons.axaml`,颜色走 `TextMutedBrush`、`BrandActionBrush`、`StatusSuccessBrush`);分组状态由步骤推导(全 done → ✓;有 in_progress → ⊙;否则有 paused → ⏸;否则 ○),从不存储。
- **面板里没有勾选框、也不能改任何状态**(只读展示 + 新建 / 删除 / 调序 / 失败步骤重试提交)。行尾 `×` 只在悬停或键盘聚焦时出现(`:pointerover`/`:focus` 切 `IsVisible`,行自身 `Focusable`),且**只在 `TodoOrigin.User` 的条目上**(计划里的散项、步骤和分组无删除入口,错条目由 agent 自己 `todo remove`);`完成` 区完全只读。判据 `TodoRowViewModel.CanRemove`。人工添加的行右端多一枚线框 `IconTodoUser`(灰,`todo.source.user` tooltip)。**拖拽调序**只对 `Pending` 行发起,传进程内 `TodoDragSource(Id, GroupId)`,落点先判同层(待排区之间 / 同一分组之间)再 `ITodoStore.MoveAsync`,存储把序号夹到本层;跨组、拖进拖出分组不做。`完成` 区里已完成分组收成一行 `› ✓ 标题 n 个步骤`,点整行展开自己的步骤(默认收起),已完成散项排在分组后。状态行只在没会话 / 清单为空 / 存储报错 / 交接回执时显示一行 11px 说明(`HasStatus`);视图模型四个集合:`Groups`(未全完成)/ `Loose`(未完成散项)/ `DoneGroups` / `DoneLoose`。
- **刷新是合并的、落点是就地的。** 一次 `ListAsync` + `ListGroupsAsync` 之后按下标 key 把现有分组与行 patch 成新读的状态,换了层的行(散项做完、分组做完、散项被 promote)在四个集合之间移动对象而不是重建;读期间再来的 `ITodoStore.Changed` 只置一次补读标志(`refreshing`/`refreshQueued`),一串写入结算成一次读。读失败落进状态行并写日志,下一次读成功时撤回;回执(交接、停止)不被后来的读清掉。计划面板与它同一套:`BackgroundRead` + 世代号丢弃被顶掉的读,结果回 UI 线程应用,面板关闭即退订。
- **新增即开工,删除即停。** 新条目写进清单后,若该会话**既没在跑回合、队列也为空**,面板把一句带条目 id 与标题的话交给 agent(`TodoPrompts.WorkItemPrompt`,与计划面板的交接同一条 `HandoffToAgent` 路径);输入框里有未发送草稿或附件时不覆盖、不夹带,改在状态行报一句。删掉的就是那条正在被处理的条目时,**先停下当前回合**(`SessionWorkspaceViewModel.Cancel`)再删除;该条目完成、晋升、移除或回合结束时清除记录,避免误停后续无关回合;删别的条目不动回合。

**计划面板。** TODO 面板输入行左侧的计划按钮(`plan-open`)打开**当前会话**的计划,再点一次、右上角关闭按钮、点遮罩或按 Esc 关掉;切换会话时自动关闭。面板是一张居中卡片(见「独立窗口与窗口级浮层」:壳的 `Frame="Overlay"`,最宽 1120、最高 760、右栏 320),正文是**计划摘要 + 步骤**,右栏是**下一步 + 审批 + 修订历史**,三个出口(复制 / 导出 / 从计划开 PR)在页脚带里。
- **摘要**是 agent 用 `todo` 的 `add`/`update` 的 `planSummary` 写的那段 Markdown,由 `MarkdownRenderer` 渲染(与 diff 预览共用 `Resources/MarkdownStyles.axaml`),文本变了才重建控件树。标题行是一条 `PanelTitleBarBrush` 底色带(`Padding="5,4"`,圆角 5);「步骤」那一行复用同一个 `Border.plan-title-row`。标题用 `FontSizeMd`(14) 常规字重——比右栏分区标题(`FontSizeSm` SemiBold)大一档、不加粗。标题右侧是 `更新于 MM-dd HH:mm`。没写过摘要时显示 `plan.summary.empty` 一行说明。
- **步骤**是一张扁平虚拟化 `ListBox`,行模型只有一种(`PlanRowViewModel`):分组行画成一条 band(状态图标 + 组名 + `已完成/总数`)。步骤行是**折叠的一行 + 可展开的收据**:收起时画状态图标、标题(下一步带强调色 `下一步` 小片)、该 commit 改动的文件数(`{0} 个文件`)和**一行摘要预览**(首行、180 字),行尾 chevron 切换。展开后落下 `Border.plan-receipt`:左列 44px 的两个标签「改动 / 执行结果」,右边分别是完整摘要(没写时一行说明)与**逐条执行结果**——verification 按行拆开(每条一枚盾形对勾)、评审结论、`sha · 提交说明`、提交失败原因(危险色)、note;块底的`交回 Agent`旁边是`评审这一步`(只在 `Done`/`InProgress` 行出现):经 `IPlanPanelHost` 落到该会话 runtime,调 Core 的 `AgentHost.StartReviewAsync`——**不起回合**、不写计划,用同一条 `ReviewRunner` 流水线,结果三态写进面板状态行(`Started` 报 agent id、`Busy` 说该目录已有一个评审在跑、`Refused` 原样给原因);只读会话不发起调用,子会话标签页暂不支持(无自己的 runtime)。**默认只展开「下一步」那一行**;用户点过的行记住开关(`expandedByUser`),刷新不改。分组顺序同 `PrBodyRenderer`(分组顺序 → 组内顺序 → 无分组散项归 `其他步骤`),行按 key 就地更新,刷新不把列表滚回顶部。
- **每步的文件数来自 git,不落库**:步骤行有 `commit_id` 时,一次读里用 `GitCli.GetCommitChangesAsync`(`git diff-tree --root -r --name-status -Z`)取该 commit 改了哪些文件,经 `IPlanPanelHost.StepCommitFileCountAsync` 交给面板;宿主按 `(worktree, sha)` 缓存(上限 256 条,满了整体重来),失败**不**缓存并在日志里留一行,没提交的步骤因此不显示数字。
- **面板不写计划本身,只写用户的批准记录**:没有勾选框、不改步骤状态、不写摘要(`SpecContractTests` 的 `The_plan_panel_writes_no_plan_content_or_step_state` 在 `PlanPanel*.cs` 里拦这些写 API)。除它之外的动作是把这一步**交回 agent** 与**评审这一步**(下一步卡片上的按钮 + 每个未完成步骤收据里的`交回 Agent`):把一句带步骤 id 的话写进该会话的输入框再发送——回合进行中则排队;输入框里有用户还没发的文字或附件时**不覆盖、不夹带**,改报一行提示;只读会话、正在交接、压缩中或门控中一律报 `不可用` 并清掉刚写进去的草稿。
- **每步一行评审结论(只读)**:步骤行在 verification 之后多一行 `评审:通过/要求修改/无结论[ · 已修改 N 轮][ · 2 条未解决]`,读自两份存储:`IStepReviewStore`(`reviews.db` 的 `step_review_verdicts`,即步骤完成门禁读的台账)给结论与轮数,`ReviewStore.OpenBlockingByStepAsync` 给未解决条数(口径同「按文件「完成」」;面板只认识会话,所以传空工作目录 = 该会话在所有工作目录下的意见);两者在同一趟后台读里各读一次。没有结论但仍有意见时写 `评审:未评审 · 2 条未解决`;两者都没有才不画这一行(`HasReview` 跟着 `ReviewText` 走,`HasResults` 也算未解决条数)。任一份读失败只丢这一行/这一段、不丢计划。台账写入不触发 `ITodoStore.Changed`,所以新结论在**下一次清单变化或手动刷新**时出现;意见的解决/驳回会发 `ReviewStore.Changed`。不显示"评审时的工作树指纹是否过期"(每次刷新要跑 `write-tree`,太重)。
- **计划批准(偏好 `planApprovalRequired` 开启时才画)。** 右栏「下一步」下方一块**审批**:状态行三态(没有摘要:`还没有可批准的内容` / 等批准 / `已批准 <时间>`)、`批准这个计划`、已批准时的`撤销批准`、一个理由输入框加`打回`。契约见 Core SPEC「计划批准」「批准闸门」,App 侧只负责:
  - **批准的是用户看到的那一版**:面板每次读计划都算好摘要哈希与步骤指纹并记下,批准时把这两个值交出去,库在同一事务内重算、不等就拒绝——面板报 `你阅读期间计划变了`、重新读、**不通知 Agent**。预览旧修订时批准不可点;无摘要时批准不可点;只读会话三个按钮都不可用。
  - **先写记录,后发消息;记录才是权威,消息只负责唤醒。** 三条命令都先改记录(写在线程池上,写成功后面板立即在本地改状态)再经 `HandoffToAgent` 给会话发一条用户消息(批准:继续;撤销:新开工与重开都会被挡,等下一条;打回:附理由,要求修订计划后再等批准)。消息没送达(输入框里有草稿、会话不可用)时记录**仍然保留**,状态行说明"已记录,但没能通知 Agent";打回的理由留在输入框里不丢。
  - 撤销与打回**不改任何步骤状态**:已在进行中的步骤可以做完,新开工与重开被闸门挡。
  - **面板计划按钮的角标**:偏好开启且当前会话有摘要、批准无效时,TODO 面板输入行里的计划按钮右上角一个提醒色圆点(`plan-awaits-approval`)。`MainWindowViewModel` 订阅 `ITodoStore.Changed`,只在改动属于当前会话时重读摘要与条目并算好转发给面板(`TodoListViewModel.RefreshPlanBadge`);会话切换时重读,窗口释放时退订;读在线程池上(`BackgroundRead`),UI 线程不等 `forge.db`。已知限制:偏好刚打开或关闭时,圆点要等到下一次清单变化或会话切换才变;已批准后 Agent 在批准间隙改了摘要时,闸门与角标可能读到旧值,下一次读自愈。
  - 已知限制:比较后写入成功与消息发出之间,Agent 恰好改了摘要,会多发一条"继续"、白起一个回合后在闸门处停下;每次点击至多一个回合,不会死锁。
- **下一步**取计划顺序里第一个 `in_progress`,否则第一个 `pending`;全做完时写 `没有未完成的步骤了`,此时自然的下一步就是右栏的开 PR。
- **修订历史**是 `plan_summary_revisions`(见 Core SPEC)的最近 50 条,新→旧:每行是 `MM-dd HH:mm` + 首行预览 + 复制按钮;点整行把该版本显示在左列摘要区(顶部一条 `正在看修订 · 该版本被替换于 …` 与`回到当前摘要`按钮),被存储裁掉的版本预览自行退出。顺序以存储为准(按记录先后,不按时间戳再排),历史没变的刷新不重建行。
- **三个出口**:`复制 Markdown`(=`PrBodyRenderer.Render(摘要, 步骤, 分组)`,与打开 PR 对话框的预填正文同一份文本)、`导出 Markdown…`(保存对话框,建议文件名 `<会话标题>-plan.md`,成功/失败都报一行)、`从计划开 PR…`(跑与 dock 的 `打开 PR…` 同一个 `GitSyncViewModel.ComposePullRequestCommand`,对话框与正文都由那条路径给出,可用性与该命令的 `CanExecute` 一致(含 git 行忙),面板打开期间随它的 `CanExecuteChanged` 刷新;禁用时 tooltip 说明条件)。
- **线程与刷新**:一次刷新在后台线程读四条(摘要、条目、分组、修订),用 `BackgroundRead` + 世代号丢弃被顶掉的读;读进行中再来 `ITodoStore.Changed` 只排队一次补读,不并行开第二份;结果回 UI 线程应用。面板打开时创建、关闭时 `Dispose`(退订存储与语言表),所以关掉的面板不会被下一次存储变化唤醒。语言切换只重解文案,不重读存储。左列状态行一行:读取中、读失败(`读不到这个计划: …`)、交接结果、导出结果——失败用危险色;读失败在下一次读成功时撤掉,交接/导出的回执不被刷新冲掉。

### 交互终端

**交互终端(`Terminal/**`)。** 终端是底部组里的选项卡(`TabKind.Terminal`,id 前缀 `terminal:`),可开多个,也可浮出。PTY 协议、1 MiB 输出窗口与丢弃路径见 `forge-extension-host`「交互终端(PTY)」,这里只留 App 侧。
- **VT 引擎(`Terminal/Vt/`)**:纯 BCL、不依赖 Avalonia,AOT 无警告。含 DEC ANSI 解析(UTF-8 跨分块续接,非法字节 U+FFFD)、主屏与备用屏、回滚环(偏好 `TerminalScrollbackLines`,1000–100000,默认 1000,并受每终端 `ScrollbackBudgetBytes`=32 MB 预算截断,宽终端保留行数少于设置值)、SGR 16/256/truecolor、DECSET/DECRST(含鼠标 1000/1002/1003/1006、2004 括号粘贴、2026 同步输出)、OSC 0/1/2 标题、OSC 8 链接、OSC 52 只写剪贴板、OSC 10/11 按主题回答,以及 xterm 按键与 SGR 鼠标编码、East Asian Width 宽字符。缩放时不重排行。**屏幕行数变少时只有顶部有内容的行进回滚区,空白行直接丢弃**——回滚区的空白是空洞;终端按 30 行起动、随后被布局改成实际行数,若连空白也推送,启动就塞进一屏空行。屏幕保留**底部**那一段(缩小后光标仍在屏内)。稳态滚动零分配。**已记录偏差**:在整屏顶行执行 `CSI M` 时被删的行会进回滚,为保证不丢内容。
- **线程**:每个终端一个后台泵,读 `Output`,持锁喂仿真器,置脏标志;UI 按帧合并刷新,UI 线程从不解析。键盘输入和泵线程产生的设备应答(DA/DSR 等)走**同一个有序通道**,由单个写任务送达 Host,保证管道内有序。
- **`TerminalControl`**:自绘,每行 `FormattedText` 按行版本号缓存。键盘与 IME 输入;复制粘贴 Ctrl+Shift+C/V(macOS Cmd);粘贴前去转义字符,启用 2004 时括号包裹。拖选、双击选词、三击选行;滚轮在开启上报时发给程序,备用屏发方向键,否则滚回滚区。Ctrl+点击 OSC 8 链接只放行 http/https。尺寸变化防抖 50 ms 后同步给 Host。视口锚定在回滚内容上,新输出不会把正在看的历史顶走。**锚点与行号空间**:回滚推送不动行号、丢弃整体下移,由视图补偿(选区跟着移,跌出最旧一行就消失);屏幕行数变少时被丢的空行只移动屏幕保留的行,视图判不出旧选区落在哪类行上,直接放开选区(`ScreenTrimmed` 一变就清),搜索在同一次尺寸变化后重新扫描。配色来自 `TerminalPalette`(亮暗各一套),字体跟随"代码字体"偏好(终端字体族/字号覆盖优先)。**缓冲区搜索**:终端聚焦时 Ctrl+F(精确修饰键,不发 ^F)开搜索条,查询防抖 150 ms 后后台扫描缓冲区(含 scrollback),世代号丢弃过期结果;匹配高亮与当前匹配强调,上/下跳定位,大小写开关,Esc 关闭;行锚定用 `LineBase = 行号 + 快照时 dropped`。
- **`TerminalViewModel`**:标题取 OSC 标题,没有时为"终端 n"。状态分启动中、运行、已退出(退出码)、失败(原因)。退出后标签保留,画面末尾附一行"进程已退出"。Host 未运行时直接显示失败状态,不抛异常。视图先于会话就绪布局时先记下尺寸,会话就绪后补发。**重启**:已退出/失败状态在状态行出「重启」按钮,同 request(shell/参数/工作目录)起新进程,仿真器不重置、画面与回滚保留,新输出接在旧画面下;运行中不显示。
- **`TerminalWorkbench` 协调器**:按会话 id 持有终端。新建时取会话的 `WorkDir` 和偏好里的 shell 与参数(参数按空格切分,双引号分组)。切换会话时,其它会话**停靠在任意组**里的终端标签被移出、但不结束,切回时放回底部组;浮出的标签留在自己的窗口里。会话归档时结束该会话的全部终端;App 退出时,先于组合根拆除结束全部终端,限时等待。关闭标签时如果有前台进程,不弹对话框,而是在终端视图里显示横幅,让用户选"结束并关闭"或"取消"。
- **工作台接线**:`WorkbenchLayout.TabCloseRequested` 是一个**单值** `Func<…, Task<bool>>` 属性,不是事件;`PanelTabStrip` 的关闭改走它。终端标签不写进 `open-tabs` 快照。入口有三个:Ctrl+`、窗口标题行的终端图标按钮(`terminal-open`)、底部组标题栏的"+"。文案表是 `Localization/Strings.Terminal.cs`(键名前缀 `terminal.`)。
- **终端设置只有一处**:五项终端偏好(字体族、字号、shell、参数、回滚行数)只由 `tools` 分区的终端组编辑;字体由 `TerminalControl` 消费(空=代码字体、0=代码字号)。
- **已知遗留**:浮出的终端标签仍会写进 `LayoutSnapshot.Floating`;关闭被否决时,浮出的标签不会提到最前。延后项:缩放重排行、OSC 133、重启后恢复、图片协议、双向文本、macOS 实机验证。搜索扫描在万行级缓冲下持锁逐行快照,与输出流并发时可能超一帧预算(待度量)。

### 对话设置与富文件查看器

**对话设置(`Settings/ChatSettingsSectionViewModel.cs`)。** 它作为 `AgentsSettingsSectionViewModel.Chat` 嵌进合并后的 `agents` 页(order 120,AGENT 组,标题"对话与子 Agent",`Composition/RuntimeSettingsComposition.cs` 注册;`SectionViewTemplate.Register<TViewModel>(...)` 显式工厂,不做按名反射)。该页三块:子 Agent 并发上限;评审与批准五项(`ReviewToolEnabled` 新会话生效、`StepReviewRequired`、`PlanApprovalRequired`(计划须经批准,默认关,契约见「计划面板」)与 `ReviewAutoFix`/`ReviewAutoFixMaxRounds` 立即生效,轮数框在关闭自动修复时禁用);对话块:缩略图长边与「把工具结果的图片发给模型」开关。两者都直接写 `AppPreferences`,下一次工具行完成与下一次模型请求各自读取,不需重启;说明行写明缩略图不重编码存下的图片、开关只改变模型收到什么。

**富文件查看器(`ViewModels/Preview/`、`Views/Preview/`)。** 文件标签先**分类再读**,分类是纯函数 `FilePreviewClassifier.Classify(path, firstBytes)`(无 IO,可单测),`LoadAsync` 只负责喂它前 512 字节。顺序有讲究:**Git LFS 指针最先**——被 LFS 管的 PNG 在磁盘上是文本指针,按扩展名会走错路;判据是内容以 `version https://git-lfs.github.com/spec/v1` 开头,不管扩展名。其后按扩展名:`.png/.jpg/.jpeg/.gif/.webp` → 图片;`.csv/.tsv` → 表格;`.ipynb` → 笔记本;`.pdf` → PDF 占位;其余(含 `.html/.htm`)走原有的文本路径,只有 `TextDocument.LoadAsync` 抛 `NotSupportedException`(二进制)时才改出二进制占位——超 `MaxFileBytes` 的仍是原来的“文件过大”错误。
  - **Markdown 文件在文件/产物标签里默认渲染预览**(`.md/.markdown/.mdx`,与改动页同一判据 `FileDiffViewModel.IsMarkdownPath`):它仍是编辑器文档,只是源码编辑器被渲染视图(`MarkdownTextView`,与聊天回复、diff 预览同一渲染器)盖住,工具栏的代码图标按钮在预览与源码间切换(按钮高亮 = 正在看源码,提示文字写切换后的模式)。切换状态只在换文件时复位为预览,同一文件被重载不改变;预览显示文档当前文本,不提供逐行评语(在源码里评)。预览与源码只把当前分支挂在可视树上(非当前分支连同该模式的渲染控件/复用池离树释放),预览态不保留编辑器桥与语言服务交互,切回源码再按缓存重建。
  - **富预览上可以评论一块区域。** 图片拖出矩形、表格点选单元格块、笔记本每个 cell 一个评论入口:三种都经同一个 `PreviewRegionReview` 写入 (`ReviewStore.AddAsync` 带 `Region`,行号 0),所以它是评审面板、`review_comments` 与门禁看到的同一种意见,只是位置换成了几何。锚点是文件字节的 SHA-256(`FilePreviewViewModel.ContentHashOf`,与预览同一次读),没有重定位:文件一变这条意见就是 outdated——矩形在一张换过的图里没有"原来那一块"可言。没有会话或哈希读不出时评论入口不画,不写一条谁也匹配不上的意见。**预览是只读的**:`HasDocument` 保持 false,编辑器与工具条上的换行/保存/复制/编辑菜单一起隐藏,`IsDirty`/`CanSave` 恒 false;标签始终显示路径,并常驻一个“用默认程序打开”按钮(`AutomationProperties.AutomationId="file-open-external"`,`Process.Start(UseShellExecute)`),这就是 PDF 不做内部渲染的兑现方式——能交给 OS 的不引渲染器。**网页不设占位**:HTML 在编辑器里就是可编辑源码(取不到 `TextDocument` 的二进制仍有占位卡),而同一个「打开」按钮对 `.html/.htm` 换成「在浏览器中打开」的说法(`files.preview.openInBrowser`;`ExternalOpenLabel` 按当前文件与界面语言现读),一键交给系统默认浏览器——既不在面板里渲染网页,也不为「看一眼源码」多要一次点击。
  - 图片预览在后台线程解码,先从头部读尺寸(`ImageHeader`:PNG/GIF/JPEG/WebP),长边超 4096 时**直接解码到 4096**,不先全尺寸解码——几十 MB 的截图展开是几百 MB 像素;头部读不出时才退回原尺寸解码后缩放并释放原图;小图从不放大(工具缩略图走同一个有界解码);解码函数可注入(`Create(imageDecoder:)`),无头测试不碰真实渲染。表格是真 RFC 4180 读取器:引号字段、成对引号、CRLF/LF、字段内换行、参差行补齐;TSV 用制表符且不认引号;超过行数上限的行照常流式读完,只计数(不建字符串)并于标题下说明跳过多少;单字段最多保留 4096 字符、单行最多 1024 列(防御上限:改名成 `.csv` 的二进制或单行巨型导出不能变成几 GB 字符串);读取过程可取消;列宽按前 200 行最宽单元格估算,行由 `TableView` 虚拟化(行容器与单元格一起回收),不把整张表画成一段等宽文本。
  - 笔记本读 `nbformat`:`stream`/`execute_result`/`display_data`/`error` 四种输出,每段输出按字符上限截断(截断点不落在代理对中间)并标出截断,`image/png` 输出按需用与图片预览相同的有界解码器解码、超过 5 MB 的直接不显示,坏 JSON 出提示不出异常;整个 `.ipynb` 以读取上限 8 MiB 把关(它按文本读,和编辑器文档同一条界限),否则一张带大截图的笔记本会把几百 MB 拉进内存。每个非文本预览都继承 `FilePreviewViewModel`(路径、名称、字节数、本地化标题、打开命令、失败提示),切换界面语言时由 `FileDocumentView` 在 `Loc.LanguageChanged` 上调用 `FileDocumentViewModel.RefreshText`,重发标签页与预览卡片的本地化属性(VM 自己不订阅全局事件,离屏标签重新挂上时补刷);`Release()` 释放已解码的位图并计数(`ReleaseCount`,重复调用无害);换文件、取消、被后续加载顶掉的三条路径都释放——竞赛失败那一份也要释放,否则位图跟着看不见的 VM 一起活到 GC,这条有专门的并发测试(两个加载重叠,输的那份恰好释放一次、赢的那份只在关闭文档时释放一次)。分类、CSV/笔记本/LFS 解析都是纯逻辑,单测覆盖;真实解码与文件选择器在无头测试中不覆盖。

**`files` 是 `editor` 分区末尾的一块(`Settings/FilesSettingsSectionViewModel.cs`,经 `EditorSettingsSectionViewModel` 挂上)。** 编辑器分区的视图由本模块注册(`EditorSettingsSectionView`),三项文件预览限制都用登记的偏好原单位编辑,控件范围直接取自偏好的夹取常量:CSV/TSV 预览行数(`FilesCsvMaxRows`,100–100000,默认 1000)、`.ipynb` 单段输出(`FilesNotebookOutputKilobytes`,1–1024 KB,默认 20 KB)、图片预览上限(`FilesImagePreviewMaxMegabytes`,1–256 MB,默认 20 MB)。`FilePreviewSettings`(与 `EditorSettings` 同一种投影)把偏好透给查看器,单位换算只在它一处:KB→字符、MB→字节。
