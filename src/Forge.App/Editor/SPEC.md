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

## 全局搜索与命令面板

Cmd/Ctrl+P 三个入口之外没有第四种面板:一个覆盖层、五个来源、一份结果列表和一个预览栏。`PaletteView.axaml` 只做键盘路由(隧道期吃掉 Esc/↑/↓/Enter,焦点在查询行)与聚焦,状态全在 `PaletteViewModel`(三个分部:状态机、快照、预览),I/O 全在 `IPaletteHost` 后面——由 `MainWindowViewModel.Palette.cs` 实现,所以视图模型可以在没有窗口的测试里被驱动。

**入口。** `Ctrl+P` 文件、`Ctrl+Shift+P` 命令、`Ctrl+Shift+F` 工作区文本;同一个手势再按一次关闭(手势属于来源,不属于"打开"这个动作,重复按不会清掉已输入的查询)。标题栏的放大镜是同一个动作的按钮(`OpenPaletteCommand`,`AutomationId` 仍是 `shell-search`)。覆盖层的宿主是 `MainWindow.axaml` 里最后那个 `ContentControl Content="{Binding Palette}"`:关闭时属性为 null,视图不存在;打开时 `App.axaml` 按视图模型类型模板出 `PaletteView`,所以它画在审批卡与 toast 之上。来源内还接受首字符前缀 `>` 命令、`#` 内容、`:` 会话、`@` 符号,与点击来源条等价;前缀只在第一位生效,所以 `a>b` 仍是文件查询。切换前台会话即关闭面板(否则它列的是刚离开的那个工作区的文件)。

**五个来源。** 文件来自 `FileIndex`(仓库内 `git ls-files`,否则有界遍历,`.gitignore` 与构建目录一样遵守),匹配复用输入框 `@` 弹层的 `ComposerSuggestions.FilterFiles`,两处排序一致;内容来自 `GrepEngine`(字面量、大小写不敏感、`Limit` = 每来源上限),结果按路径与行号排序后取前 N;会话来自 `ISessionCatalog.QueryAsync` 的内存快照,标题为主、`项目 + 分支` 为次,子 Agent 会话与已删除(软删除)会话不入列,归档会话带徽标(打开为只读);命令是 `PaletteCommandCatalog` 的静态表,id 与 `MainWindowViewModel.RunPaletteCommand` 的 switch 一一对应,行里带手势;符号来自当前编辑器文档的语言服务器(`FileDocumentViewModel.Symbols.cs` 复用编辑器的请求闸门),位置取 `SelectionRange` 起点,上限 2000 个后再排序。

**刷新模型。** 每个来源是"快照 + 后台刷新":打开或切来源时先用上一次的快照立刻出列表,同时发起一次刷新,回来再重建;每次刷新带代号,换代(切来源、关面板、换会话)后到达的答案被丢弃。文件快照按工作区缓存在 `PaletteFileCache`(引用原子换出,读者只会看到旧数组或新数组),内容搜索 180 ms 去抖后一次只有一个在跑,前一次取消。UI 线程每敲一键只做一遍快照过滤(两万文件的列表也是一帧内),分配只在排好序的结果对和结果行(默认上限 50 行)。

**预览。** 命令与会话直接由行字段拼出;文件、匹配行、符号走 `PalettePreview`:最多保留 256 K 字符、首 40 行或命中行 ±12 行、带行号,解码在后台线程,最近一个文件留在缓存里,所以在同一文件的行之间移动不再读盘。读不到(文件没了、无权限)、空文件或二进制文件(首块含 NUL,与内容搜索同一判据)时给"没有可预览的内容",不留空白;位置落在字符预算截掉的部分时显示已读部分的末尾。

**空与失败。** 列表为空时说清原因:没有会话、没有打开的编辑器文件、没有语言服务器、搜索失败(带原因)、或首份快照还在读;这些都以一条不可打开的 notice 行呈现,Enter 对它无效。

**可配置项。** `preferences.palettePerSourceLimit`(默认 50,钳在 [10, 500])与 `preferences.paletteExcludeDirectories`(逗号/分号/换行分隔的目录名,任意层级整段匹配、大小写不敏感;留空表示只遵循 `.gitignore`)。两者都在设置页 `palette` 分区(界面组,`SettingsSectionIds.PaletteOrder`)里编辑,写穿到活偏好,下一次按键即生效;分区由 `Composition/PaletteComposition.cs` 注册视图模型与视图(`SectionViewTemplate`),不改 `App.axaml`。排除目录在结果侧过滤:`GrepEngine` 不接受排除钩子,所以配了排除目录时搜索向引擎要 4 倍上限的匹配行再丢掉排除目录下的行(否则匹配多半落在 `node_modules` 之类目录里的工作区会显示空列表),过滤后仍多于上限或引擎自己截断时状态行注明"只显示前 N 条";扫描成本仍由 `.gitignore` 与引擎的字节/行数上限压住。

## 关键决策

### 项目树、标签与区域

**树一律扁平虚拟化。** 项目树、文件树、规格树(含「已改动」树)都是扁平 `RangeObservableCollection` 行列表 + 虚拟化 `ListBox`;展开/折叠只对子树做区间插入/删除,展开状态跨刷新保留(按路径/id 记住);文件树与规格树刷新仍是整表 `ReplaceAll`,滚动位置会回到顶部(未改为按路径 diff 的区间更新);行模型负责缩进档数与引导线,视图不递归。后台计划只吃 UI 线程上快照好的不可变数据(会话运行集合、Agent 层级都归调度器所有)。

**树与图标。** 文件树、项目树、规格树同一套样式(参考用户 给的图):
- 标题栏/工具按钮的图标全部取自 Fluent System Icons 的 24px 系列(Regular = 空心态,Filled = 实心态),几何集中在 `Resources/Icons.axaml`。FIS 图形的最细处约 1.5 个网格单位——12–15px 渲染时低于这个尺寸就糊成点,所以树里的小箭头按 12px 画。设置按钮是六齿齿轮(`IconGear`):八齿在 13–15px 下读成一团星芒,六齿才看得出是齿轮。panel 工具图标 14px、设置 / 搜索 15px、窗口最小化/最大化 13px、关闭 12px。
- **行盒 26px、行距 26px。** 名称块(悬停/选中的 `Border.tree-row-content`)取 24px,上下各留 1px 间隙与相邻行分开;24+1+1 正好是行盒(`Border.tree-row`)的 26px,所以行距就是行盒高度、整棵树比 28px 那版每行矮 2px。行内任何固定高的东西必须 ≤24px,否则会把名称块撑回去、行距跟着变大:箭头按钮 `tree-chevron-button`、文件树的整行点击靶 `tree-row-hit`、项目树行尾那个 22px 的新建按钮(`Button.tree-plus`,不写它就会拿到 `Button.icon` 的 28px 下限)。左侧项目/会话行图标为 12px(`FluentIcon`,容器箱子与会话气泡同尺寸,比字号退后一档),Agent 行图标保持 14px;超长标题省略并在截断时显示全文 tooltip。
  - 活动会话行**的唯一底色来自 `IsActiveSession`**(行绑 `active-row`,`SurfaceSelectedBrush`),主区显示哪个会话,哪一行就有底色,标签一切换它就跟着移——`ListBoxItem:selected` 不再是第二个底色来源:活动会话变了,视图把选中移到那一行(`ProjectTree.ActiveRowKey` → `ProjectView.SelectActiveRow`),键盘光标因此也停在当前会话上,旧行的选中不留残余。子 Agent 行不铺选中底色(它的标记是实心图标),标题行(项目/worktree)也不铺;「已改动」文件树的 `active-row` 是同一套刷子的另一处,它标的是「编辑器里打开的那个文件」。Agent 会话行(`comment_mention`)与 Agent 行(`chat_arrow_back_down`/最深一级 `chat_lock`)在成为前台时同样换成各自的实心变体——与它标签页上那枚填实的图标是同一对 regular/filled,树与标题栏因此对“哪条会话在前”说法一致,气泡本身只用一枚 Regular 图形,靠颜色(次要色 → 主色)表达激活;标签条上激活标签则换成 Filled 气泡,两者不再共用“同一条几何 + 填充开关”。
  - 会话气泡是 Fluent `chat_sparkle`(标签与项目树同一枚),文件预览标签用的是文件树里那枚 `document`——两者都直接引用同一个几何对象,不各画一份。文件内审阅的“加一条评论”入口是 `comment_add`。文件/规格树用同一套 `FluentIcon`。文件夹分闭合/打开两种,展开时换成打开的;文件是带折角的纸张;规格节点用文件图标,有子节点的用文件夹图标。
- 项目树行尾工具只有一枚图标(22px 按钮):常规对话与 worktree 行是 14px 的 `chat_add`(新建会话),项目行是 16px 的 regular `organization_add`(新建工作区分支);会话行没有行尾按钮,整行本身就是打开入口,有子 Agent(direct 子件)的会话行在气泡前的箭头里展开,运行中会话的状态圆点与子 Agent 行的状态标记都画在同一个 22px 槽里(圆心距行右缘 11px,与分支行行尾按钮同心)。树列表右内边距比左侧多 6px(`8,8,14,8`),把滚动条让出来。
- 箭头是 Fluent `chevron_right`(`TreeChevronGeometry`,`PathIcon` 填充而非描边),折叠向右,展开时转 90°(由 `FluentIcon.Rotated` 画,理由见转录一节的展开标记);填充形内部的笔画只有约 1.5 个网格单位,8px 时会落到 1 像素以下、几乎看不见,所以按 12px 画、允许它在 10px 的槽里左右各溢出 1px——树里凡是填充图标都受这条约束。项目树的箭头列再往右让一个面板内边距(6px),使它离面板边缘的距离与面板自身的 padding 一致。
- 缩进:每级 `IndentMarks.Step` = 箭头槽宽(`ChevronSlot` 10px)+ 箭头与图标间距(`IconGap` 6px)= 16px,行首还统一让一个面板内边距(`RowInset` 6px)。没有箭头的 Agent 行按 `IndentMarks.IconIndent`(6 内边距 + 它留空的 10px 箭头槽 + 6 间距 = 22px)起算,所以子 Agent 行正好比它所属的会话行深一级,而不是和父级图标齐平。文件树同样用这套 Step。
- 引导线:文件树与规格树仍在每个展开的文件夹下面画一条 1px 竖线,对齐它的箭头中线,一直延伸到最后一个子孙行;竖线画在名称块之外的缩进列上、跟着 26px 的行盒拉伸,所以名称块上下各 1px 的间隙不会把它切断。项目树不再画(容器/会话/Agent 行统一用 `IndentMarks.Plain`:同样的 16px 进深节奏,但不带竖线,免得在窄 panel 里多出一条竞争视觉的列)。行模型维护“祖先展开”位掩码,`IndentMarks.ForMask` 返回缓存数组,模板不分配;折叠/展开时递归刷新子孙的掩码。
- 悬停/选中底是 6px 圆角,从本行箭头处开始铺到右边,不盖住左侧缩进区。
- 文件名用比例字体、正文色;规格树标题是链接样式(点击打开),状态以灰色小字跟在标题后。

**Agent 树。** 会话与它的主 Agent 是同一个东西,所以只占一行:主 Agent 不再单独挂一行子项,它的子 Agent 直接接在会话行下(`PlanSessionAgents` 把主 Agent 的子行提上来),展开/折叠交给会话行前那个箭头——点箭头只展开,点标题打开的是主 Agent 会话;子 Agent 行按 `AgentSubAgentStarted` 的父 `AgentId` 继续嵌套到孙 Agent。点子 Agent 行等于在底部组的子 Agent 下拉里选它(`ProjectTreeViewModel.OpenSubAgent` → `MainWindowViewModel.OpenSubAgentTabAsync`):先把该会话带到主区前台(必要时加载),再展开底部组并打开该标签;历史会话里的那种走 `OpenFinished`(只读 + 从存储回放 transcript,重启后也有内容)。
  - 反过来,底部组当前选中的子 Agent 标签会让树里对应行拿到 `IsActiveAgent` 并换成实心图标(不铺底色,理由见「行盒 26px」)。这条标记属于主区正在显示的那个会话:主区换到别的会话时它一并撤掉(`SetActiveSession` 同时清 `IsActiveAgent` 与 `activeAgentId`),所以不会出现「主区显示 A、A 名下的子 Agent 还亮实心」——底组仍留着那张标签,只是它不再是树上的当前行。点子 Agent 行时先把该会话带到主区前台:标签已开就直接激活、不读库,标签被关掉或视图还没建就重新打开(`OpenSessionByIdAsync`),然后才开底组的标签,所以被标记的那一行一定挂在主区看得见的会话下。
 - 图标按**层级**选:一级子 Agent(根会话名下)用 `TreeIcons.ChatArrowBackDown`(Fluent `chat_arrow_back_down`,它还能再派生一层),最深一级(Agent 会话名下的子 Agent,`MaxSubAgentDepth` 那层)用 `TreeIcons.ChatLock`(Fluent `chat_lock`,不能再派生);行首只放图标,展开箭头跟在标题后面;状态不再是文字:标题右侧一个标记——排队/运行/失败/已停止/未知都是圆点(`Ellipse.status-dot` 的 `agent-*` 变体),只有正常完成是绿色对勾(`IconTodoDone` + `wc|FluentIcon.status-check`),原文案退到该行的 tooltip;**子 Agent 行的名字与它的标签同源**:实时名单的行取 `SubAgentViewModel.DisplayName`(活的是模型手里的 `Worker-3`,种类被 Core 净化成非字母 id 时退回「种类 · id」),从存储推出来的行取 `AgentKind`(没有种类写「子 Agent」);任务原文永远不当行名——它自带换行,直接当标题会把一行撑成一大块文本——任务仍由子 Agent 标签与面包屑的悬停 tooltip 承载(见「子 Agent 区」)。
 - 不画引导线,只靠缩进和图标区分层级。图标按状态上色(`AgentState`):运行中 `BrandActionBrush` 加透明度呼吸动画(1↔0.45,1.6s),排队/未知灰、完成绿、失败红、已停止橙。呼吸动画挂在 `wc|FluentIcon.tree-icon.agent-running` 上,无条件播放:用户要求把「减少动画」整组从设置里移除,`TreeMotion` 闸门与偏好 `reduceMotion` 一并删除(此前它只是手工开关,Avalonia 12.2.x 读不到系统的“减少动画”,而本模块不允许 P/Invoke)。
  - **子 Agent 行有两个来源。** 树自己查的是**全部**会话(不再只查 `ParentSessionId` 为空的根),于是每个会话的子 Agent 行可以按下 `parent_session_id` 从存储里直接推出来(`PlanStoredAgents`):没被打开的会话也有子行、也有展开箭头,重启后不必先点一次会话。会话一旦加载,就用会话 VM 的实时名单替换(`PlanSessionAgents`,带运行状态与层级图标);`RefreshAgentTrees` 对没有实时名单的会话继续用存储那份,不会把子行清空。启动时树的第一遍重建还没有会话(标签是其后才恢复的),所以 `InitializeAsync` 末尾仍补一次 `RefreshAgentTrees`;`LoadHistoryAsync` 回放完 finished 名单后发 `SubAgentsChanged`,让已加载会话的行从存储版切换成实时版。**回放每标签一次,两条入口共用同一道闸**:shell 打开会话时直接 `LoadHistoryAsync`(随后激活又调 `EnsureHistoryAsync`),恢复的标签则只在首个激活时经 `EnsureHistoryAsync` 回放;后到的请求等待已在路上的那一次而不是再跑一遍——否则转录会多一份同样的轮次、`finished` 会多一份同样的子 Agent 行,项目树就把每个子 Agent 画成两行。重启后层级靠递归查询 `parent_session_id` 还原;存储没有运行状态列,状态从最后几条存储消息推断(`Cancelled.` 结果=已停止、错误结果或悬空调用=失败、最终文本=完成),推不出显示中性"已结束",不把未知当成完成。

**已改动徽标。** 与"改动"面板同语义(对 HEAD 的整树差异、含未跟踪、路径按会话目录裁剪,`scratch/…` 下也有计数);二进制只显示状态字母,绝不显示 `+0 -0`;watcher 700 ms 一跳,补丁按"状态 + 每文件大小/修改时间"指纹缓存,无变化不重算。**watcher 只放过能改变面板的事件**(`Services/WorkingTreeEvents`):`.git` 内只认 `HEAD`、`index`、`packed-refs` 与 `refs/`,被忽略规则隐藏的路径不触发,改了 `.gitignore` 先重载规则再算一次触发。**文件索引只在列出的文件集合可能变了时重走**:新建、删除、改名、目录变化、`.gitignore` 变化(隐藏的集合变了)、`.git/index` 变化(跟踪的集合变了,如 `git add -f`、`git rm --cached`);只改内容的一跳沿用已有索引。**一跳只读一次状态**:文件树读到的仓库根与状态(`Git/WorkingTreeStatus`)交给改动面板(算指纹;指纹变了接着读 diff 时沿用同一根与 HEAD)和 Git 坞;Git 坞只接受同一目录、且开始于它最近一次写入或整读之后的读,否则自己读;文件树建树失败时 Git 坞照样得到通知。读根本身就是仓库判断,不另起 `rev-parse --git-dir`。**索引沿用且状态逐条不变时不替换树行**(已改动文件再写一次是 agent 工作时最常见的一跳)。**建树(池线程)恢复展开的文件夹时不发面板通知**:面板通知直达已绘制的控件,只能在 UI 线程上发。理由:每个 git 进程数十毫秒,agent 跑一次构建在忽略的 `bin/obj` 下就有数百个事件,它跑的 git 命令也在碰 `.git`;替换树行要整表重新布局和绘制(本仓库每次 80–100 ms、17–25 MB 分配)。守护:`tests/Forge.App.Tests/WorkingTreeEventsTests.cs`、`WatcherTickTests.cs`、`FileTreeViewTests.A_drawn_tree_with_an_open_folder_takes_a_new_file_on_refresh`。

**会话标签与归档。** 会话标签按会话 id 唯一:重开同一会话复用并重绑已有标签;归档先关闭其标签再释放运行时与视图模型。

**区域宽度分配。** 每区有最小宽度:项目/检视 200px、主 360px;首次布局的默认宽度是项目 336、检视 336、预览列 420,之后以保存的快照为准。拖动区域分隔条时:
- 分隔条另一侧紧邻的区域吸收全部增量。
- 被挤压的那一侧,主区先缩到最小宽度,其余区域再按离分隔条由近到远依次缩到最小宽度。
- 边栏缩到最小宽度后继续拖,越过最小宽度的一半(`CollapseOvershoot` = 0.5)才自动隐藏;这段粘滞是为了防止贴着最小宽度拖动时误隐藏。主区永不隐藏。
- 空间够但边栏总宽过大时(例如第一次 arrange 之前就打开了预览,检视区已经加上 `PreviewWidth`),也同样先把边栏按顺序缩到最小、再隐藏非 protected 的边栏,主区最后拿到 ≥360px;`protected` 区域只缩不藏。
- 窗口变窄时先缩主区,再缩检视区、项目区,仍不够就依次自动隐藏;变宽的增量给主区。

计算由纯函数 `RegionWidthSolver` 完成,拖动路径不分配内存,松手才写快照。不用 `GridSplitter`,因为它只能调相邻两列。零分配要算上挂着 UI 的整条同步事件链:`ObservableObject` 按属性名缓存 `PropertyChangedEventArgs`;控件只对影响自身的属性名刷新(宽度类属性只触发 arrange,不重算标题栏)。

**面板内边距。** 两档刻度:设置页、会话转录(`ChatTranscriptPadding`)与输入卡(`ChatComposerMargin`)**四边 12**、横幅(`ChatBannerMargin`)、子代理面包屑条、子代理底部状态条这一组取**上下 6、左右 12**;其余有面板标题栏的主体(项目、通用会话、文件、TODO、评审、规格树、问题、检查)**以及终端画面**(`TerminalView` 里 `TerminalControl` 的 `Margin`)**取四边 8**,内层列表不再各自留边距,否则会叠成 12/16。**这 8 只写一次**:正文就是列表时由列表的 `Padding` 承担(文件、问题),否则由正文容器承担(评审、规格树、TODO),两种写法不得叠加;行内再给内容的内缩属于行自身排版,不算第二层内边距。终端只给**画面**留这 8px:自绘终端的第一列字不压在左框上、第一行不顶着标签条;搜索条与底部状态条仍**通栏**——它们的分隔线本来就跑满面板,内缩成浮块读起来像被截断;而且 8px 落在终端自己的 `WindowBackgroundBrush` 上,所以它是边距而不是画框。全幅内容——编辑器、差分、图像/表格/笔记本预览——不加内边距,它们自己管边到边的排版;浮层(palette、计划面板、审批队列、onboarding、对话框)不在这套刻度内。滚动条不由本仓接管:沿用 Fluent 自带的浮层滚动条(悬停时 16px 的条带浮在内容右边缘之上),不替它预留列宽,也不给面板补滚动条专用留白(用户裁决;接管 `ScrollViewer` 模板可以让内容让位,代价是长期维护一份主题模板)。

**Panel 标题栏。** 28px 高(`PanelChrome.TitleBarHeight`,只用于工作台里的面板)。左侧是标题或选项卡条(只在本组内拖动排序,不跨组)。`StackPanel.Orientation` 是组件局部的布局责任：未指定时保持 Avalonia 竖向默认；确需横排的工具条/按钮行在自己的容器上声明 `Orientation="Horizontal"`。不得在 Window/App 范围的 StackPanel 类型样式中设置方向，否则任意嵌套的菜单与面板内容都会被横排。标题栏里的文字同一字号、两种字重:单块标题(`PART_Title`)与选项卡标签(`PART_Label`)都取正文档 `FontSizeBase`(默认 13px),标题用 `Bold`、标签用 `Normal`——左右面板的标题与标签条上的标签看起来是同一号字,层级只由字重表达。字重只取界面字体链上真实存在的两档(400 / 700):`SemiBold` 在中文侧没有对应字体面——默认链里只有 Segoe UI 带 600(`seguisb.ttf`),Microsoft YaHei 只有 400 / 700 / Light——600 在汉字上被匹配成 700,于是同一段文字拉丁停在 600、汉字跳到 700,中英混排的标签条上最刺眼。浮出窗口的标题行由 `WindowShell` 画(40 px 的标准标题行,见「独立窗口与窗口级浮层」),组的工具与停靠键在 `HeaderActions` 里:浮出的是一个独立窗口,不是一个面板。激活与未激活标签仍只靠颜色区分(次要色 → 主色),不靠字重。右侧图标按钮按能力显示:
- 自动隐藏/停靠:两边边栏 panel 有,作用于整个区域。一个按钮、一个名字:tooltip 恒为“自动隐藏”,实心图钉 = 已停靠(点击自动隐藏),线条空心图钉 = 已自动隐藏(点击停靠回来),所以图标本身就是状态。主区底部组没有这个图钉,也没有自己的一套“收起”形态:它的收起就是下一条的缩小(只剩 28px 标题栏,标签与工具都还在),由会话底部的“SubAgents · 收起/展开”开关、标题栏自己的还原按钮、以及开启终端时自动展开共同驱动,三处改的是同一个状态。**没有停靠标签就一律缩小**(与那三处并列的第四条驱动):只靠标题栏工具活着的组(只剩“SubAgents 历史 (n)”下拉与新建终端,子 Agent 一跑完它的标签就被收回)没有正文可展开,所以 `WorkbenchLayout.ApplyBottomMinimize` 让它停在标题栏,把高度还给转录区。**但它的缩小/还原按钮不因为没标签而失效**——用户自己按下还原时组会真的展开(见下条),这个手开的空态由 `bottomOpenWhileEmpty` 记着,一条标签停靠或会话意图被改写就失效。会话意图(`SubAgentsCollapsed` / 快照的 `bottomMinimized`)与渲染状态是两件事:折叠空组**不写回意图**,所以意图为“展开”的会话在点进项目树时只会为**真有活子 Agent 标签**的会话展开,下一条标签停靠时也照旧自动展开;手动收起过的会话则把新标签只放在标题栏标签条里。输入条的“SubAgents”chip 的强调色跟随真实状态(`WorkbenchLayout.IsBottomBodyOpen` → 会话 `SubAgentRegionOpen`),不跟意图,否则面板已缩起时 chip 仍亮。
- 缩小/还原:有可接收空间的展开同伴时显示(`IconMinimize` → 缩成标题条;`IconArrowMaximizeVertical` → 上下对开的 `arrow_maximize_vertical`,读作“撑开回来”,与窗口自身最大化/还原的 `square_multiple` 分开,免得两个“还原”在同一屏里撞图形——这枚图形与文件面版“全部展开”共用一个 key,不复制第二份);缩小仅保留 28px 标题栏,正文隐藏但不销毁。同区域的纵向同伴回收高度;预览组缩小为检视区顶部整宽标题条,文件与工具列回收其下空间。最后一个展开同伴消失时自动还原。缩小状态不持久化,不替代整个区域的自动隐藏。**唯一的例外是主区**:文档组与底部组随时可缩(不要求还有展开的同伴),两块都缩时两条 28px 标题栏上下摆,因为两边的还原按钮在任何状态下都画着且能用。**前提是两块都还在布局里**(`UpdateCanMinimize` 用 `visible > 1` 门):底部组因无标签也无已结束条目而退出布局时,文档组是主区唯一的面板,它既不能缩也会被自动还原——否则区域会把唯一的面板铺满整个正文,画出一张只剩 28px 标题栏的大空白卡片。详见底部组的缩小/还原条。
- 没有“放大”:panel 不提供“撑满所在区域、收起同区域其他 panel”的按钮,`PanelChrome`/`PanelModel` 都不带该能力;要局部放大用缩小同区域的同伴(上一条)或把标签浮出成独立窗口。
- 新窗口/停靠:只给可浮出的对象。
- **主操作在最右**:面板自己的工具里那一枚 `IsAccent`(品牌墨色)不跟其余工具同堆,而是画在**整行最后**——固定/缩小/浮出/关闭这些 chrome 键之后(`PanelChrome.AccentTools`;`HeaderTools` 拆成普通工具与主操作两组,模型里仍是一个集合,语言切换时的原位替换照样到达两边)。取舍:主操作因此坐在 chrome 键簇外面,但它本来就不是窗口控制,而是这个面板存在的动作(添加项目 / 新建常规对话),放在行的尽头才读作“这一行的主按钮”;另一条被否决的路是只把工具簇的顺序倒过来,那样常规对话 panel 只有一个工具,看着一点没变。
- 其他按需工具,如子 Agent 的“SubAgents 历史 (n)”:标题栏里是 20px 扁平按钮(“SubAgents 历史 (n)” + 小 chevron,文字 13px),点开 Flyout 按菜单式行列出子 Agent 的历史会话(单行截断 + 全文 tooltip + `SurfaceHoverBrush` 悬停底色,结局由行首圆点的颜色表述,行是共享的 `MenuRow`、整行一个命中区,见「控件形态」的「弹层一个样」);空列表时按钮禁用。

除预览组的关闭按钮外不放菜单和关闭按钮;预览组标题栏有 X 按钮,点击倒序关掉组内全部标签 → 组不再 docked-visible、借用宽度归还 Main,与关掉最后一个预览标签同终态。用户关闭经终端与文件内容守卫串行处理,取消即停止;关闭其他标签也逐个等待。选项卡自带关闭,右键菜单每个选项卡一份实例。选项卡视觉参考 VS 工具窗口标签:25px 高、贴标题栏底边;未激活透明、文字居中次要色 + `Normal` 的 `FontSizeBase`,悬停文字变主色;激活标签的轮廓由 `TabHeaderView` 自己画(`Render`,不是模板里的 `Border`),底色取所在页签条自带的那层表面色(panel 把正文色交给页签条,浮出窗口的预览列给窗口正文色;见 `forge-app-ui`「配色」),外轮廓上两角向内圆 5px,两条侧边到底边处**向外**拐出 5px 圆角(弯弧从侧边切出、在底边处贴平,竖入平出,不是往回收口的圆角),所以标签顺弯弧长回 panel 正文里;底边本身不画线、压在标签条下方那条 1px 分隔线上,标签与正文连成一片。
  - 边框是**一条填充的环**(外轮廓与它的垂直向内偏移拼成),不用描边路径。脚的弧是**凸弧**,内缘用**同一圆心、半径 R+1 的同心弧**,环厚沿脚弧保持 1px;同心内弧与底边上方 1px 那一行的交点在 x = r + R − 2√R。交点外侧保留约 2px 的短直段,再用一段两端切线分别匹配分隔线与内圆弧的三次贝塞尔曲线过渡；R=5 时曲线及直段都在 tab Bounds 外,不向 tab 内画横向边框,也不以锐角硬折进圆弧。正文底色覆盖 tab 下方的分隔线,脚边框只在外侧与露出的分隔线相接。
  - **外翻必须真正绘制在标签控件矩形之外**: Avalonia 的 `TemplatedControl` 默认 `ClipToBounds=True`,而弧脚左右各伸出 `Bounds` 5px,若不在 TabHeaderView 主题中显式设 `ClipToBounds=False`,整段外弧会被自身裁掉,连线在控件侧边处截断,看起来既没有圆弧又像断口;`PART_Tabs` 同样禁用子裁切并左右留 5px 安全区,最外层 `ScrollViewer` 仍负责按可视窗口裁切。上一轮只改弧形几何而漏了这一裁切约束,因此用户实测仍看不到效果。曾用“沿路径描 1px”的写法:描边在凹陷角上要么离开外轮廓留一道白缝、要么在拐角收口,缝就出在那里。模板里那个 `Border` 只能把角往内圆,所以它只留 1px 厚度占位、不再画底色和边框;键盘聚焦(`:focus-visible`)只换环的颜色为强调色,未激活但持有焦点时只画环不画底。
  - 可关闭标签始终预留 16px 关闭槽与 6px 间距,关闭 × 只在激活或悬停时可见、可点击,不改变标签与相邻标签的几何;标签前的那枚 14px 图标与项目树同一行完全一致(与关闭槽同属标签几何而非标题文字):根会话是气泡、Agent 会话是 `comment_mention`、子 Agent 按层级是 `chat_arrow_back_down` / 最深一级 `chat_lock`,判据是 `SubAgentViewModel.IsFirstLevel`(父链接为空或 `"root"` 即一级)——不看这一条就会让每一枚子 Agent 标签都戴最深一级的锁;未激活画线框、激活时换同名的实心变体,颜色跟标签文字走;图标不占位时(`IsIconVisible=false`,即其他类别标签)不预留宽度。不可关闭的标签(TODO / 评审 / 规格树)没有关闭槽,左右内边距对称(`12,0,12,0`),标签文字因此落在标签几何中心。
  - 标签放不下时,标签条右端出现 `…` 按钮(`PART_Overflow`,20px,独占 `Auto` 列,实心圆点 `IconEllipsisSolid`):点击列出所有被裁剪的标签标题(只列当前不在视口内的),点标题直接激活该标签并把它滚进可视区。**激活即现身**:激活标签一变(`TabGroupModel.ActiveTab` 变化经 `RefreshActive`),标签条就把新激活的那个滚进视口——被排到末尾、整块落在视口外的标签原本会让正文已经换了会话、屏幕上却没有任何激活标签;已经完整在视口里的标签不滚(重建、语言切换、后台开一个非活动标签都不会把用户自己滚开的标签条拽回来),滚动在下一趟布局之后执行(BringIntoView 要有 bounds),并复用溢出菜单那条滚动路径。按钮所在列在无溢出时因 `IsVisible=false` 宽度为 0,所以它只在标签条已经太窄之后才占宽;占宽只会让视口更窄、不会让标签重新变得完整,所以判定不会振荡。溢出判定在每次 layout 之后用 `ScrollViewer` 的 `Offset`/`Viewport` 与各标签 `Bounds` 比较,不分配内存,只在翻转时写 `HasOverflow`。滚轮横向滚动保留。

### 文件预览与编辑器

**文件预览与编辑。** 打开文本文件即进入 AvaloniaEdit 可编辑视图,默认不换行,可水平/垂直滚动到完整内容;20px 图标切换换行,支持选择、复制、撤销/重做与工具栏保存/Ctrl+S,不再切换着色预览与无着色编辑模式。文本与符号不得过滤或用显示占位字符替换。原生文档与撤销历史属于文件模型,切换标签或分离视图不销毁缓冲。着色使用 AvaloniaEdit.TextMate,不重建全文件行列表。**着色安装不在点击的路径上。** 一次打开要为这个文档新建一整套
TextMate 安装(`Installation` 的公开构造只收 `IRegistryOptions`,拿不到 `Registry` 实例),它自带文法表、文法与着色后那一轮
布局,实测 **74 ms(64 KiB C# 文件)且与文件大小无关——4 KiB 的文件同样贵**,其中 45 ms 是桥的同步安装。所以安装推到
`DispatcherPriority.Background`:点击那一趟只读文件、绑定文档、按纯文本排一次版(实测 74 → 30 ms,每次打开分配 24.4 → 13.2 MB),
颜色在随后的空闲趟补上(34–58 ms),`HighlightingInstalled` 事件、语义叠加的重新排序与 1 Mi 字符阈值仍按原时序生效。
文法的内置表(`RegistryOptions`)按主题在进程内共享一份,不再每个文档建两次。实测脚本:`tools/Forge.Bench -- editor.preview`。迁移期间原生文档增量镜像到 `Forge.Editor.TextDocument`,保存仍经其原子编码保存,保存中的后续编辑保持脏。镜像故障须可见,保留原生未保存文本并阻止错误保存,不能把同步故障当成已保存。文件读取/文本物化/保存在线程池;内容显示不等待 LSP 启动,后台打开语言会话,变更/保存/关闭沿既有同步泵发送,失败显示独立语言服务状态。绝对路径去重复用文件标签,避免同 URI 多份缓冲。未保存关闭/替换需确认,多文件确认全部通过且内容未变才允许继续,不伪造已保存状态;保存中禁止替换/关闭。归档不保存也不丢弃仍打开的编辑。加载取消、标签关闭取消在途加载和语言会话打开。

文件超过 8 MiB 明确拒绝,不再静默截取 20000 行;超过 1 Mi 字符跳过 TextMate,仍可显示、编辑和保存完整文本。预览/文件列之间拖动保持检视区总宽不变,在预览最小宽与文件侧栏最小宽之间分配,不沿用打开预览时向主区借宽的 setter。

**文件编辑与行评审。** 同一代码视图支持文本选择、行号选择、复制、撤销/重做和保存,语言服务沿现有 `Forge.Editor` 接入。选中文本或点击行号后显示评论图标,点击图标展开锚定所选末行的浮动评论框,显示行范围与“保存草稿 / 立即发送 / 取消”;草稿复用 `ReviewStore` 持久化,单条发送只包含该评论,批量发送将当前文件的草稿合成一次消息,队列接受成功后才标记已发送。浮层不推开后续代码、不向源文档插入占位文本,自身输入和复制不被编辑器截获。

**评审面板三段、可批量,发送按文件原子。** 段头顺序是草稿 / 未解决 / 已解决,草稿段置顶——它有动作。草稿段与已解决段各自全选与按 id 记的选择(刷新后只保留还在的行,切会话清空);未解决段不设批量,那里的动作每条语义不同。草稿段发 `发送所选 n` / `删除所选 n` / `发送全部`,已解决段发 `归档所选 n`;发送走 `ReviewSender`,按文件分组、每组一条消息且**只包含被勾选的草稿**(`ReviewDispatcher.BuildSelectedAsync`),队列接受后才标记已发送,一组失败或撤回只影响该组并把原因写进状态行。**评审面板是能操作的面板,不是只读列表。** 每行显示作者、严重度与状态,并按状态给出唯一一组动作:未解决给「解决 / 驳回 / 降级 / 标为阻塞」,`disputed` 给「接受驳回 / 维持」,`awaiting` 给「回答」;动作只写 `ReviewStore`,刷新一律由 `ReviewStore.Changed` 触发(面板、计划行、浮层各自按 workspace+session 过滤,跨线程经 UI 线程投递)。人写的草稿默认 `note`(不阻塞),「标为阻塞」是唯一让它拦步骤的入口。**浮层画全部状态,不只草稿。** 已发送(`disputed`/`awaiting` 也算)是实心标记,已解决与已驳回是浅色小点(仍标出"这行曾被评论"),同一行多条按 id 顺序错开不做叠死;任何一条点开只读弹层(正文可选中复制、行号用存档行号、状态行给出作者/严重度/状态,只有关闭键),它复用草稿那张卡片但不碰草稿状态机。重载时先比对整份读取结果(草稿按 id+正文、已存意见按 id 集合),内容没变就不重载,免得别的写入把正在打字的 composer 关掉——代价是别人对已显示评论的 resolve 要等下一次重载才折成小点。

以下交互边界已向用户提问,当前未获可用答复,暂采用默认项:常用 LSP 交互覆盖诊断、补全、悬停和跳转定义;发送目标固定为文件所属会话,忙时沿既有队列排队,不随当前活动会话切换;草稿允许基于未保存代码,发送前必须保存成功且内容仍对应评论锚点,失败保留草稿并提示;普通文件仍可编辑保存,无所属会话时不启用评审发送。编辑后评论锚点须跟随文本变化,无法重定位时明确显示失效,不把错误行号当成有效评审。

**diff 中的行评审。** 改动视图复用同一套评审浮层:`ReviewOverlay` 绑定 `IReviewSurface`,文件预览由 `FileReviewController`、diff 由 `DiffReviewController` 实现;diff 里的选区按行映射到 (文件, 新侧行号),跨文件或只落在删除/占位行上不出评论图标,拆分模式只在右侧(新)编辑器评;锚点用该文件的真实 `FileDiff`,发送不保存文件,存储与评审 panel 同 `ReviewStore`。草稿按新文件坐标存,被折叠时显示在折叠条上,文件折叠时显示在文件头上。

实现状态:原生 TextPresenter 原型不采纳。采用 AvaloniaEdit、浮层及原生 LSP 交互,删除旧文件预览行列表与着色控件;共享 Diff 的词法实现不随之删除。构建通过不替代真实编辑、评论提交、语言交互与 Native AOT 发布验证。

依赖与语言范围(已确认):AvaloniaEdit 的配套额外依赖进入白名单,允许使用其 TextMate 集成及语法包,不再要求仅接入自有词法实现。语言范围按所采用方案实际支持的语法提供;无可用语法的文本仍可编辑,明确使用纯文本,不删改源文字符。LSP 能力按已安装并配置的服务器提供,不把语法着色支持宣传为语言服务器已就绪。

**编辑器能力全集与入口。** 编辑器要把 AvaloniaEdit 自述的能力真正开出来,不只是行号与着色:

- 折叠:安装 `FoldingManager` 与 `FoldingMargin`,范围优先取语言服务器的 `textDocument/foldingRange`,服务器未声明 `foldingRangeProvider` 或无会话时回退到结构启发式(`Forge.Editor.Folding.StructuralFolding`),XML/HTML 类文件用库自带 `XmlFoldingStrategy`。文本变化后 250ms 防抖重算,结果按文档版本校验,过期结果丢弃。折叠状态属于控件,不写盘、不跨标签继承。超过 20000 行不折叠并在编辑器提示行说明,而不是卡顿。
- 显示与交互开关:行号、空白、制表符、行尾符、控制字符、文档末尾以下滚动、当前行高亮、超链接、自动折叠、缩进宽度、Tab 转空格、列标尺、着色主题(跟随界面/固定亮/固定暗)。全部落 `settings.json` 的 `preferences` 段(每项可选、缺失取默认),设置页“编辑器”分区给出默认值,改动立即套用到已打开的编辑器。
- 入口:编辑器工具栏 `⋯` 与编辑器右键菜单共用同一份**菜单构建逻辑**,但各自持有自己的实例——Avalonia 的 `ContextMenu` 只能在它挂接的那个控件上打开,工具栏按钮重新打开编辑器菜单会抛 `ArgumentException` 并终止进程,所以工具栏按钮用 `MenuFlyout`。菜单项无绑定:打开时读设置、点击时写设置,因此勾选状态不会说谎且 Native AOT 安全。内容:撤销/重做/剪切/复制/粘贴/全选、显示开关、折叠命令、转换命令(大小写四种、前导 Tab↔空格、缩进选区、删除行)、查找/替换。Ctrl+F / Ctrl+H 用库自带 `SearchPanel`;Ctrl+Shift+[ 折叠当前块、Ctrl+Alt+[ / ] 全部折叠/展开。
- 选区配色:编辑器遵守上面「交互色」的**选区标准**——`EditorSelectionBrush` 是 `SelectionBackgroundBrush` 的别名(品牌主色 24% / 30% alpha 的半透明底),并清掉库主题给的深底白字前景与边框,选中文字保留语法色;不透明的选区底色一律不用。搜索命中底色同理用半透明黄。
- 评审图标位置:评论图标挂在选中终点(或行号点击所在行的行首)的**右下角**,靠右边界放不下就翻到左下方,并始终夹在可视区内。
- 多光标:库 12.0.0 **没有实现**(README 宣称,源码只有单 `Caret` 与 `RectangleSelection`)。按用户确认改用矩形(列)选择:保持 `EnableRectangularSelection`,Alt+拖拽选出一列后输入/删除作用于整列,并在设置页与菜单里写明,不把多光标伪装成已实现。
- 行内 adornment:诊断行尾的按严重度着色圆点(零文档长度元素,不改文本与光标;悬停显示该行消息),以及折叠占位符本身。库 12.0.0 的行尾符生成器被注释、`ShowTabs` 无读取者,因此 `¶` 与 `→` 由 Forge 自己的零长度元素绘制;空格与控制字符框仍用库内置生成器。
- 超链接:只认 http/https/mailto,需 Ctrl/Cmd,交给系统默认程序(经 Avalonia `Launcher`);Forge 在编辑器层接管 `VisualLineLinkText.OpenUriEvent`,失败写编辑器提示行,不静默吞掉。
- 补全:按服务器声明的 `triggerCharacters` 自动触发,服务器支持补全时敲词首字符(ASCII 字母、`_`)在无列表时也自动请求(后续字母只在该请求未完成时把它顺延到停笔处,带防抖)——这种请求服务器无结果或失败则静默,不退回文档词表,也不写状态行;自动打开的弹窗只接管上下键(Home/End/PageUp/PageDown 与 Esc 仍归编辑器),过滤到空时关闭;弹窗交互(方向键/PageUp/PageDown/Home/End 在弹窗打开时由编辑器自己移动选中项;弹窗内的 `ListBoxItem` 用 `completion` 类拿回可见的选中背景——工作台的列表样式默认把选中背景清成透明,曾让弹窗“无法选择”),`isIncomplete` 在下一个字符后重试,`InsertTextFormat.Snippet` 的项按纯文本插入(`${1:name}`→`name`,占位符无默认值则不插入,选择项取首项,畸形片段整段消失,不做 Tab 占位符跳转);无会话或服务不支持时用文档词表补全(光标附近窗口、200 项上限)。

**语义 token 叠加。** 服务器声明 `semanticTokensProvider.full` 时,编辑器把它的分类叠在 TextMate 词法色之上:词法层给「看起来像什么」,语义层给「实际是什么」(属性、参数、方法、类型名等词法分不清的标识符)。叠加由 `SemanticTokenColorizer`(`DocumentColorizingTransformer`)完成,库只为**即将绘制的行**调它,因此只读可见行的按行索引,文档其余部分零工作。颜色取自编辑器自己的 `Syntax*Brush`——那套值就是 Dark+/Light+ 的调色板,与周围 TextMate 文字同源,所以语义叠加读起来是「更精确的分类」而不是「第二套主题」;取色按编辑器实际使用的主题变体解析(`EditorSettings.Theme` 固定主题时也一致)。请求时机:视图绑定、编辑防抖 400ms、服务器发 `workspace/semanticTokens/refresh`、以及打开后 2.5s 一次兜底(项目型服务器先分析再分类);`full/delta` 由客户端解码并应用,索引按行分桶,**只有服务器真的改了分类的行才重建数组**(`SemanticLineIndex.BuiltLines`/`ReusedLines` 可断言),映射在 UI 线程之外完成,结果带快照版本号。服务器对已变更文本作出的答案落地后,若版本已过期会立即再要一份,不留长期错位的叠加。

**查找引用。** Shift+F12 向服务器要 `textDocument/references`(含声明),结果按「本文件在前,然后路径、行、列」排序并去重(服务器常把同一位置报两次);远程 URI 丢弃。列表以 `Flyout` 贴在光标处(`Views/ReferenceListView`),行显示 文件名 · 目录 · 行:列,Enter 或双击跳转:本文件用 `RevealEditorPosition`,跨文件走与定义跳转同一条「沿源文件工作区打开并定位」的路径。空结果是真答案,在编辑器状态行写「没有找到引用」;服务器未声明 `referencesProvider` 时写「不支持查找引用」。请求绑定绑定代次、文档版本与编辑器实例,过期即丢。

**代码操作、重命名与内联提示。** 服务器声明 `codeActionProvider` 时,光标停下 300ms 后在光标处以零宽 range 要 `textDocument/codeAction`(`context.diagnostics` 本波留空,由服务器按范围自算),有结果就在行号与正文之间的 margin 画一枚灯泡;灯泡只在有操作时量出宽度,没有操作时宽度为 0,既不画也点不到。点击灯泡或 Ctrl+. 弹出列表(标题 + kind,`isPreferred` 排前,`disabled` 的项禁用并给原因 tooltip)。
  - 执行时只有 `data` 的动作先 `codeAction/resolve` 再应用;`WorkspaceEdit` 只认文本编辑(同一文件的多处编辑必须互不重叠),打开中的文件走编辑器文档、合并成一个撤销步,其它文件在线程池里读—映射—原子写回,单文件要么全应用要么整份丢弃,丢弃数写进状态行并通知一次,不假装完成;文件资源操作(create/rename/delete)与只带 `Command` 的动作不执行,只计数说明。`renameProvider` 声明时 F2 先 `textDocument/prepareRename`(服务器声明 `prepareProvider` 时)确认可改并取服务器占位符,输入框预填它(否则预填光标处标识符),Enter 走 `textDocument/rename` 的 `WorkspaceEdit`,与代码操作同一条应用路径;服务器不支持重命名时 F2 不弹框,只在状态行说明。
  - `inlayHintProvider` 声明时在视图绑定、编辑防抖(与诊断同一 500ms,后到的编辑重置窗口)与 `workspace/inlayHint/refresh` 时按整文件 range 拉 `textDocument/inlayHint`,空 label 的提示在 `resolveProvider` 下逐条 resolve(每次答案上限 32 条);提示是零文档长度元素,画在对应偏移,不改文本、不进光标与复制,渲染只读可见行的按行索引(`InlayHintLineIndex`),同偏移的第二条丢弃。开关在编辑器菜单「显示」里的「内联提示」,默认开,写穿偏好 `EditorShowInlayHints`(重启保留;编辑器设置分区的模板在冻结的 `App.axaml` 里,分区行待解冻)。

**问题面板。** 右侧工具组的 `问题` 固定标签(`ProblemsPanelView`)列出**当前工作区**（活动会话的工作目录）的诊断，而不只是当前打开的那一个文件；切会话就等于切工作区，没有活动会话时列表为空并写明。数据来自 `WorkspaceDiagnostics`:它订阅会话池的 `SessionStarted`/`SessionClosed` 与每个会话的 `Diagnostics.Changed`,只把变化冒泡成一次通知,面板再把通知合并成一次 UI 线程刷新,展平与排序在 UI 线程之外做,不轮询、闲置时零开销。

- **筛选带**与文件面板顶部的 `全部 / 已改动` 是同一条带（`Border.band`，28px，见「控件形态 › 带行」）：`全部 / 错误 / 警告 / 信息 / 提示` 五段**单选**（`Button.tab` + `Border.count-badge`），每段的徽标是该**未过滤**总数（四档各自计数 + 全部），所以切段不会改动数字；窄于约 340px 时整条带横向滚动，不换行、不改高度。**没有刷新按钮**：发布本身就是刷新信号，“只在被显示时刷新”由附加到可视树/`DataContext` 变化时的首刷承担，语言切换后按当前语言重建文案。
- **每行**：整行就是点击靶，竖线条带与行面上下各 1px 的间隙也在内。行面（`Border.tree-row-content`）占满面板正文的 8px 内框——左起与右止都是 8px，行内不再叠第二层 padding；行首 3px 严重度竖线（错误/警告/信息各一色，提示取弱色）是行面**内部**的行首标记，内缩 6px 与树的行首同一条刻度，行内容上下各 3px。第一行是文件名（14px 等宽主色）+ 目录（12px 弱色，相对工作区）+ 右侧位置（12px 次要色）与规则代码（11px 弱色），四段**共用一条基线**：每段各是一个取行字号 14px 的文本框，较小的字号挂在它内部的 run 上（文件名本身就是 14px，直接写文本）——不同字号的文本框只对齐中心、不对齐基线，把 11px 的规则代码摆在 12px 的位置旁就会低一截；第二行是消息，**一行**省略号，完整消息挂在该行的 tooltip 上。行面与已改动树同构（`Border.tree-row-content`）：悬停 `SurfaceHoverBrush`、选中 `SurfaceSelectedBrush`；列表自身的选中面不画。
- **选择与打开是同一个手势**：行内任意位置单击（或聚焦后 Enter/Space）打开文件并定位到诊断，同时**只选这一条**并成为锚点；`Shift+单击`从锚点到该行连选，`Ctrl/Cmd+单击`加减单行，两者在按下时决定并把焦点移到该行，`Shift+Space` 因此从同一个锚点扩展；`Ctrl/Cmd+Space` / `Shift+Space` 是键盘等价。诊断刷新后消失的行退出选择（按行对象对账，不按下标）。
- **交给 Worker**：列表下方满宽一枚 `Button.tinted`（与文件面板底部 git dock 同位），“修复所选 n 条”；未选或无活动根会话时禁用（45%），原因写 tooltip。点击 = 在**该工作区活动根会话**下新建一个 Worker Agent 会话（与树的「新增 Agent 会话 → Worker」同一条路），并把所选诊断预填进输入框作为草稿（引导句 + 每条 `- [严重度] 路径:行:列 — 代码 消息`，最多 40 条，超出写“另有 n 条已略去”，末尾一句要求）；不自动发送，也不弹对话框，用户读完自己发。

超过 2000 条只列前 2000 条并明说已截断(上限是内部实现细节,不进设置)。

**顶部横幅与 Toast 的分工。** 随文件长期成立的状态(这个文件没有语言服务器、配置的服务器起不来)是编辑器顶部的横幅(`LspBanner`,可关闭,关闭按"种类:语言"在本次运行内记住;会话状态变化——如服务器在打开文件之后放弃重启——会重算横幅与状态行);一次性事件(配置的服务器起不来而改用发现的、`languages.json` 有误)是 Toast(`EditorServices` 订阅 `ServerFellBack` 与 `LoadErrors`,同句重复折叠)。状态行显示会话实际所用服务器,不是语言表里写的那个。

**更多语言交互。** 签名提示(光标上方 Popup,当前参数加粗加下划线)、符号高亮(`EditorDocumentHighlightRenderer`)、格式化(Shift+Alt+F 与编辑器菜单,有选区且服务器支持时只格式化选区,作为一次编辑应用)、工作区符号搜索(Ctrl+T:向本工作区所有在运行且支持的服务器请求,与当前文件的语言无关,按服务器轮流取一行合并,一台答案再多也占不满 200 行;全部失败而至少一台报错时对用户可见于状态行,部分失败只记日志)、补全项的 `resolve` 预取与迟到的附加编辑;防抖与上限见 Docs/06。这些请求在服务器无能力时不发;自动发起的(签名提示、高亮)失败静默。弹窗被库在“接受”之前就关闭,所以未被接受的项要在这一轮结束后才能释放它们的请求。

语言交互边界:使用原生补全窗口、诊断波浪线、悬停文本、语义 token 叠加、查找引用列表与 F12/Ctrl(或 Cmd)点击定义跳转。补全由 Ctrl+Space、服务器声明的触发符或无会话时的词表提供;只跟随第一个定义目标,悬停以纯文本展示;声明不支持 `insert/replace` 之外的 item defaults,不把非法编辑映射为文件开头。异步结果须验证文档、版本、会话与绑定代次,分离视图取消请求。跨文件定义沿源文件的工作区与固定评审会话打开,显式无所属会话不得回退到活动会话;已打开目标保持自身归属。

**语言服务器来源。** 除 `languages.json` 显式配置外,启动时自动检测本机已装的语言服务器(`Forge.Editor.Languages.LanguageServerDiscovery`):先查 PATH 上的已知命令(C#、TS/JS、JSON、CSS、HTML、Python、Go、Rust、C/C++、Shell、YAML、Lua),再查 VS Code / Cursor 的扩展目录(含 C# 扩展里的 Roslyn LSP、`.roslyn` 同名片与 OmniSharp)与安装目录自带的服务(node 启动的 JSON/CSS/HTML);安装目录按三种布局展开(根、`resources/app`、`<版本>/resources/app`)。有界且离线:只做存在性检查、不下载、不安装、不执行探测命令;不存在的目录直接跳过,每个扩展最多看 32 个版本(按版本号取最新)。带注释的 JSON 用独立的 `jsonc` 语言(`.jsonc`、`tsconfig.json`/`jsconfig.json`/`devcontainer.json`,以及 `.vscode` 目录下的任意 `.json`;判定顺序是精确文件名 → `.vscode` 路径段 → 最长扩展名),否则 JSON 服务器会把注释当错误报。TypeScript 会带上 `initializationOptions.tsserver.path`,来源依次是服务器同级的 npm 全局 `node_modules`、npm prefix、编辑器安装目录自带的 `typescript`;找不到就不带选项,让工作区自己的 TypeScript 生效。合并规则:用户在 `languages.json` 里写了的优先,发现的服务器只补缺与兜底(层叠与回退规则见 Editor SPEC“用户配置优先”)。命中后静默使用,并在编辑器状态行写明“语言服务:<服务器名>(来源)”(启动器被隐藏时取实际被启动的文件名,不写成 dotnet/node);仍找不到时提示里说明已查过 PATH 与 VS Code 扩展/安装目录。不使用 Pylance(其许可只允许在 VS Code 内使用)。

**诊断的两条来源与 Roslyn 的加载前提。** 客户端同时声明推送诊断(`textDocument/publishDiagnostics`)与拉取诊断(`textDocument/diagnostic`,LSP 3.17)并从 `diagnosticProvider` 判断;支持拉取的服务器(JSON/CSS/HTML、Roslyn)由编辑器在视图绑定、编辑防抖 500ms、以及服务器发 `workspace/diagnostic/refresh` 时主动拉取,结果写回会话的诊断存储后走与推送同一条映射/渲染/重放链路(晚绑定的视图也能重放)。同时声明 `window.workDoneProgress` 与 `workspace.diagnostics.refreshSupport`,否则 Roslyn 既不开始加载项目也不通知重拉;Roslyn 连上后由会话发 `solution/open`/`project/open`(见 Editor SPEC“客户端持有的服务器设置”),否则 `.cs` 文件停在“杂项文件”里,永远不会有诊断、悬停与跳转。首次拉取可能早于项目加载而被服务器丢弃,所以打开后还有一次延时重拉兜底;服务器用 `$/progress` 报告自己在加载时,状态行改显示“正在加载项目”,因为这段时间里的 F12、悬停就是不会有回应,把它呈现成等待而不是坏掉。

评论提交边界:草稿可基于未保存代码,发送前保存并验证锚点与内容仍一致。队列接受与数据库标记不是跨系统原子事务,不承诺 exactly-once 或崩溃恢复;接受后标记失败必须提示并在本次运行中阻止重复发送,后续提交或重新加载时重试标记。尚未交给运行时的评论消息被用户撤回或所属会话关闭时,恢复为草稿;恢复失败须提示并阻止再次发送,后续提交或重新加载时重试恢复。标记和恢复按同一 ReviewStore 串行化,避免重试覆盖撤回状态。已交给运行时的消息不恢复;应用退出时异步恢复可能尚未完成,仍属于未提供持久队列与崩溃恢复的边界。保存草稿期间禁止取消释放其锚点,避免数据库留下不可见评论。持久草稿未记录基准提交,重载依赖保存的文本锚点;唯一匹配重定位只搜索不超过 20000 行的文件,超过时仍接受原位置精确匹配,失配不得发送。

### TODO 与计划面板

**TODO 面板(分组 + 步骤)。** 结构与 ThinkRail 的 `todos`/`groups` 一致:自上而下是**置顶输入行** → 进行中的**分组**(组行 + 缩进的步骤)→ **待排散项** → `完成` 区;历史压最底。置顶行是**计划按钮 + 无边框 `TextBox`(占位 `todo.addPlaceholder`)+ `＋` 按钮**,它在 `ScrollViewer` 之外所以永远可见;计划按钮(`plan-open`,角标 `plan-awaits-approval`)是计划浮层唯一的入口(标题栏不再有它),没有会话时禁用;`＋` 与回车同一条命令(`AddCommand`),点完把焦点交回输入框。加进来的是 `TodoOrigin.User` 的**待排散项**(不是分组:agent 述领时用 `todo promote` 把它变成分组)。分组行 = 状态图标 + 标题(`FontSizeBase` + `Bold`)+ 右侧 `已完成/总数`;未完成的分组始终展开、没有删除与折叠入口(分组只由 agent 建)。步骤行缩进一级,左侧一条 1px 引导线**居中在分组行状态图标那一列**(固定 30px = 8 内边距 + 14 图标 + 8 间距),所以线正好压在图标的垂直中线上。
  - **状态图标四态且不可点**:未开始空心圆 / 进行中品牌色点圈(`BrandActionBrush`)/ 暂停灰 `⏸` / 完成绿 √(`IconTodoPending`、`IconTodoInProgress`、`IconTodoPaused`、`IconTodoDone` 在 `Resources/Icons.axaml`,颜色分别走 `TextMutedBrush`、`BrandActionBrush`、`StatusSuccessBrush`);分组的状态由步骤推导(全 done → ✓;有 in_progress → ⊙;否则有 paused → ⏸;否则 ○),从不存储。
  - **面板里没有勾选框、也不能改任何状态**(只读展示 + 新建 / 删除 / 调序 / 失败步骤重试提交):改变状态与步骤提交只发生在 agent 的 `todo` 调用里。行尾 `×` 只在悬停或键盘聚焦时出现(`:pointerover`/`:focus`/`:focus-within` 切 `IsVisible`,行自身 `Focusable` 所以能 Tab 到),而且**只出现在 `TodoOrigin.User` 的条目上**:计划里的散项、步骤和分组没有删除入口,它们由 agent 收口(错条目由 agent 自己 `todo remove`);`完成` 区完全只读(无 `×`、无“清除已完成”按钮)。行模型上的判据是 `TodoRowViewModel.CanRemove`。人工添加的行右端多一枚线框 user 图标(`IconTodoUser`,灰,`todo.source.user` tooltip)。**拖拽调序**只对 `Pending` 行发起,传的是进程内 `TodoDragSource(Id, GroupId)` record,落点先判同层(待排区之间 / 同一分组之间)再 `ITodoStore.MoveAsync`,存储把序号夹到本层;跨组、拖进拖出分组不做。`完成` 区里已完成分组收成一行 `› ✓ 标题 n 个步骤`,点整行展开它自己的步骤(默认收起),已完成散项排在分组之后。状态行只在没会话 / 清单为空 / 存储报错 / 交接回执时显示一行 11px 说明(`HasStatus`),有内容时没有汇总行;视图模型是四个集合:`Groups`(未全完成)/ `Loose`(未完成散项)/ `DoneGroups` / `DoneLoose`。
  - **刷新是合并的、落点是就地的。** 一次 `ListAsync` + `ListGroupsAsync` 之后按下标 key 把现有分组与行 patch 成新读的状态(状态、标题、层、提交结果),换了层的行(散项做完、分组做完、散项被 promote)在四个集合之间移动对象而不是重建;读期间再来的 `ITodoStore.Changed` 只置一次补读标志(`refreshing`/`refreshQueued`),所以一串写入结算成一次读而不是一次写入一次读。读失败落进状态行并写日志(不再是一条被丢弃的 `Task`),下一次读成功时撤回。回执(交接、停止)不被后来的读清掉。
  - **新增即开工,删除即停。** 新条目写进清单后,若该会话**既没在跑回合、队列也为空**,面板把一句带条目 id 与标题的话交给 agent(`TodoPrompts.WorkItemPrompt`,与计划面板的交接同一条 `HandoffToAgent` 路径),于是它既进转录也算一次正常回合;输入框里有未发送草稿或附件时不覆盖、不夹带,改在状态行报一句。删掉的就是那条正在被处理的条目时,**先停下当前回合**(`SessionWorkspaceViewModel.Cancel`)再删除;删别的条目不动回合。

**计划面板。** TODO 面板输入行左侧的计划按钮(`plan-open`)打开**当前会话**的计划,再点一次、右上角关闭按钮、点遮罩或按 Esc 关掉;切换会话时自动关闭(面板读的是一个会话的计划,留着上一个会话的清单等于报错)。没有活动会话时按钮禁用。面板是一张居中卡片(见「独立窗口与窗口级浮层」:壳的 `Frame="Overlay"`,最宽 1120、最高 760、右栏 320),正文是**计划摘要 + 步骤**,右栏是**下一步 + 审批 + 修订历史**,三个出口(复制 / 导出 / 从计划开 PR)在页脚带里。

- **摘要**是 agent 用 `todo` 的 `add`/`update` 的 `text` 写的那段 Markdown,由 `MarkdownRenderer` 渲染(与 diff 预览共用 `Resources/MarkdownStyles.axaml`,两个宿主不再各存一份 `md-*` 样式),只在文本真的变了时重建控件树。标题行是一条 `PanelTitleBarBrush` 底色带(`Padding="5,4"`——左右各 5 的内边距、5 px 圆角,两档都是用户指定的,不并到 `Space1`/`RadiusSm`/`RadiusMd`);「步骤」那一行复用同一个 `Border.plan-title-row`。标题用 `FontSizeMd`(14) 常规字重——比右栏「下一步 / 审批 / 修订」的分区标题(`FontSizeSm` SemiBold)大一档、不加粗。标题右侧是 `更新于 MM-dd HH:mm`。没写过摘要时显示 `plan.summary.empty` 一行说明。
- **步骤**是一张扁平虚拟化 `ListBox`,行模型只有一种(`PlanRowViewModel`):分组行画成一条 band(状态图标 + 组名 + `已完成/总数`)。步骤行是**折叠的一行 + 可展开的收据**:收起时画状态图标、标题(下一步带一枚强调色 `下一步` 小片)、该 commit 改动的文件数(`{0} 个文件`,来自 git,见下条)和**一行的摘要预览**(摘要首行、空白折叠、180 字),行尾 chevron 切换。展开后落下 `Border.plan-receipt` 一块:左列 44px 的「改动 / 执行结果」两个标签,右边分别是完整摘要(没写时一行说明)与**逐条的执行结果**——verification 按行拆开(去掉列表符号,每条一枚盾形对勾)、评审结论、`sha · 提交说明`、提交失败原因(危险色)、note;块底是`交回 Agent`按钮。**默认只展开计划说"下一步"的那一行**(第一个 in_progress,否则第一个 pending);用户点过的行记住自己的开关(`expandedByUser`),刷新不会把它改回去。分组顺序同 `PrBodyRenderer`(分组顺序 → 组内顺序 → 无分组的散项归在 `其他步骤` 标题下;分组缺失的步骤落回散项而不是消失)。行按 key 就地更新(改动的字段才通知),所以 agent 干活期间刷新不会把列表滚回顶部。
- **每步的文件数来自 git,不落库**:步骤行有 `commit_id` 时,一次读里用 `GitCli.GetCommitChangesAsync`(`git diff-tree --root -r --name-status -Z`,一个进程)取该 commit 改了哪些文件,经 `IPlanPanelHost.StepCommitFileCountAsync` 交给面板;宿主按 `(worktree, sha)` 缓存(上限 256 条,满了整体重来),失败**不**缓存并在日志里留一行,没提交的步骤因此不显示数字。读不到就不显示,不阻塞计划本身的呈现。
- **收据存在的理由**:agent 写完一步的 summary / verification 就再也碰不到它,而用户要判断的是"这一步改了什么、验过没有、提交在哪"。把这三样放在行内可展开的收据里(而不是加一列或另开面板),长计划仍然一屏能扫完十几步;这一点与 ThinkRail 的任务摘要面板一致——那边同样是「标题 + 单行摘要 + 展开看文件/验证」。
- **面板不写计划本身,只写用户的批准记录**:没有勾选框、不改步骤状态、不写摘要(`SpecContractTests` 的 `The_plan_panel_writes_no_plan_content_or_step_state` 在 `PlanPanel*.cs` 里拦这些写 API);状态与步骤提交只由 agent 的 `todo` 调用产生。批准记录的写入见下条「计划批准」。除它之外的动作是**把这一步交回 agent**(下一步卡片上的按钮 + 每个未完成步骤收据里的`交回 Agent`):把一句带步骤 id 的话写进该会话的输入框再发送——回合进行中则排队;输入框里有用户还没发的文字或附件时**不覆盖、不夹带**(附件会随发送进交接消息),改为报一行提示;只读会话、正在交接、压缩中或门控中一律报 `不可用` 并清掉刚写进去的草稿。
- **每步一行评审结论(只读)**:步骤行在 verification 之后多一行 `评审:通过/要求修改/无结论[ · 已修改 N 轮]`,读自 `IStepReviewStore`(`reviews.db` 的 `step_review_verdicts`,即步骤完成门禁读的那份台账的落库);读失败只丢这一行、不丢计划。台账写入不触发 `ITodoStore.Changed`,所以新结论在**下一次清单变化或手动刷新**时出现(不新增跨层事件);不显示"评审时的工作树指纹是否过期"(每次刷新都要跑一次 `write-tree`,太重)。
- **计划批准(偏好 `planApprovalRequired` 开启时才画)。** 右栏「下一步」下方一块**审批**:状态行三态(没有摘要:`还没有可批准的内容` / 等批准 / `已批准 <时间>`)、`批准这个计划`、已批准时的`撤销批准`、一个理由输入框加`打回`。契约:
  - **批准的是用户看到的那一版**:面板每次读计划就算好摘要哈希与步骤指纹并记下,点批准时把这两个值交给 `SetPlanApprovalAsync`(Core SPEC「计划批准」),库里在同一事务内重算、不等就拒绝——面板报 `你阅读期间计划变了`、重新读、**不通知 Agent**。预览旧修订时批准不可点;无摘要时批准不可点;只读会话三个按钮都不可用。
  - **先写记录,后发消息;记录才是权威,消息只负责唤醒。** 批准、撤销、打回都先改记录(写在线程池上,写成功后面板立即在本地改状态,所以下一次点击已看到新状态,不会重复写、重复发)再经 `HandoffToAgent` 给会话发一条用户消息(批准:继续;撤销:新开工与重开都会被挡,等下一条;打回:附理由,要求修订计划后再等批准)——这条消息同时是人工介入的记录(进转录)。消息没送达(输入框里有草稿、会话不可用)时记录**仍然保留**,状态行说明"已记录,但没能通知 Agent",由用户自己补一条消息;打回的理由留在输入框里不丢。空闲时撤销也发消息(接受白起一个回合的代价,换转录里有记录)。
  - 撤销与打回**不改任何步骤状态**:已在进行中的步骤可以做完,新开工与重开被闸门挡。闸门是活跃的提醒(见 Core SPEC「批准闸门」):被挡住的步骤,agent 再试一次就放行,所以撤销不是一道上锁的门,而是一次必须被看见的打断。
  - **面板计划按钮的角标**:偏好开启且当前会话有摘要、批准无效时,TODO 面板输入行里的计划按钮右上角一个提醒色圆点(`plan-awaits-approval`)。`MainWindowViewModel` 订阅 `ITodoStore.Changed`,只在改动属于当前会话时重读摘要与条目(两次读)并现算,算完转发给面板(`TodoListViewModel.RefreshPlanBadge`);会话切换时重读,窗口释放时退订。两次读都在线程池上(`BackgroundRead`),UI 线程不等 `forge.db`。已知限制:偏好刚被打开或刚被关闭时,圆点要等到下一次清单变化或会话切换才出现或熄灭;已批准后 Agent 在批准间隙改了摘要,闸门与角标同一时刻读到的可能是旧值,下一次读自愈。
  - 已知限制:比较后写入成功与消息发出之间,Agent 恰好改了摘要,会多发一条"继续"、白起一个回合后在闸门处停下;每次点击至多一个回合,不会死锁。
- **下一步**取计划顺序里第一个 `in_progress`,否则第一个 `pending`;全做完时写 `没有未完成的步骤了`,此时自然的下一步就是右栏的开 PR。
- **修订历史**是 `plan_summary_revisions`(见 Core SPEC)的最近 50 条,新→旧:每行是 `MM-dd HH:mm` + 首行预览 + 复制按钮;点整行把该版本显示在左列摘要区(顶部一条 `正在看修订 · 该版本被替换于 …` 与`回到当前摘要`按钮),被存储裁掉的版本预览自行退出。顺序以存储为准(按记录先后,不按时间戳再排),历史没变的刷新不重建行。
- **三个出口**:`复制 Markdown`(=`PrBodyRenderer.Render(摘要, 步骤, 分组)`,与 `pr_create` 默认正文、打开 PR 对话框的预填正文同一份文本)、`导出 Markdown…`(保存对话框,建议文件名 `<会话标题>-plan.md`,成功/失败都报一行)、`从计划开 PR…`(跑与 dock 的 `打开 PR…` 同一个 `GitSyncViewModel.ComposePullRequestCommand`,对话框与正文都由那条路径给出,可用性与该命令的 `CanExecute` 一致(含 git 行忙),面板打开期间随它的 `CanExecuteChanged` 刷新;禁用时 tooltip 说明条件)。
- **线程与刷新**:一次刷新在后台线程读四条(摘要、条目、分组、修订),用 `BackgroundRead` + 世代号丢弃被顶掉的读;读进行中再来 `ITodoStore.Changed` 只排队一次补读,不并行开第二份;结果回 UI 线程应用。面板打开时创建、关闭时 `Dispose`(退订存储与语言表),所以关掉的面板不会被下一次存储变化唤醒。语言切换只重解文案,不重读存储。左列状态行一行:读取中、读失败(`读不到这个计划: …`)、交接结果、导出结果——失败用危险色;读失败在下一次读成功时撤掉,交接/导出的回执不被刷新冲掉。

### 交互终端

**交互终端(`Terminal/**`)。** 终端是底部组里的选项卡(`TabKind.Terminal`,id 前缀 `terminal:`),可开多个,也可浮出。工作目录取会话的 worktree。
- **VT 引擎(`Terminal/Vt/`)**:纯 BCL、不依赖 Avalonia,AOT 无警告。包括 DEC ANSI 解析器(UTF-8 跨分块续接,非法字节输出 U+FFFD)、主屏和备用屏、回滚环(偏好 `TerminalScrollbackLines`,1000–100000,默认 1000,并受每终端 `ScrollbackBudgetBytes`=32 MB 的预算截断,宽终端保留的行因此少于设置值)、SGR 16/256/truecolor、DECSET/DECRST(含鼠标 1000/1002/1003/1006、2004 括号粘贴、2026 同步输出)、OSC 0/1/2 标题、OSC 8 链接、OSC 52 只写剪贴板、OSC 10/11 按主题回答,以及 xterm 按键与 SGR 鼠标编码、East Asian Width 宽字符。缩放时不重排行。**屏幕行数变少时,只有顶部那些有内容的行进回滚区,空白行直接丢弃**——回滚区里的一行空白不是内容而是空洞,历史上会出现一段空白带让人以为丢了输出;这条尤其要紧,因为终端按 30 行起动、随后被布局改成实际行数,若连空白也推送,光启动一次就塞进一屏空行,此后每次面板变矮(开关搜索条、缩放窗口、关闭横幅)都会再加。屏幕保留的是**底部**那一段(缩小后光标仍在屏内),顶部那些有内容的行交给回滚区,内容不丢。实测吞吐约 99 MiB/s(20 MiB 混合文本),稳态滚动零分配。**已记录偏差**:在整屏顶行执行 `CSI M` 时,被删的行会进回滚(xterm 不会),这是为了保证不丢内容。
- **线程**:每个终端一个后台泵,读 `Output`,持锁喂仿真器,置脏标志;UI 按帧合并刷新,UI 线程从不解析。键盘输入和泵线程产生的设备应答(DA/DSR 等)走**同一个有序通道**,由单个写任务送达 Host,保证管道内有序。
- **`TerminalControl`**:自绘,每行生成 `FormattedText` 并按行版本号缓存。支持键盘与 IME 输入;复制粘贴为 Ctrl+Shift+C/V,macOS 用 Cmd;粘贴前去掉转义字符,启用 2004 时加括号包裹。支持拖选、双击选词、三击选行(开启鼠标上报时按住 Shift 仍是本地选择);滚轮在开启上报时发给程序,在备用屏发方向键,否则滚动回滚区。Ctrl+点击 OSC 8 链接只放行 http/https。尺寸变化防抖 50 ms 后同步给 Host。视口锚定在回滚内容上,新输出不会把正在查看的历史顶走。**锚点与行号空间**:回滚推送不动行号、丢弃整体下移,两种都由视图补偿(选区跟着移,跌出最旧一行就消失);而屏幕行数变少时被丢掉的空行**只移动屏幕保留的那些行**——视图无法判断旧选区落在哪一类行上,所以直接放开选区(`ScreenTrimmed` 一变就清),搜索则在同一次尺寸变化后重新扫描,不让高亮与跳转落在错的行上。配色来自 `TerminalPalette`(亮暗各一套),字体跟随“代码字体”偏好(终端字体族/字号覆盖优先)。**缓冲区搜索**:终端聚焦时 Ctrl+F(精确修饰键,不再发 ^F)开搜索条,查询防抖 150 ms 后后台扫描缓冲区(含 scrollback),世代号丢弃过期结果;匹配高亮与当前匹配强调,上/下跳定位,大小写开关,Esc 关闭;行锚定用 `LineBase = 行号 + 快照时 dropped`(推送不动索引、丢弃才移位;缩放丢掉空行时重新扫描);结果集变空也重绘清除旧高亮。
- **`TerminalViewModel`**:标题取 OSC 标题,没有时为“终端 n”。状态分启动中、运行、已退出(退出码)、失败(原因)。退出后标签保留,画面末尾附一行“进程已退出”。Host 未运行时直接显示失败状态,不抛异常。视图先于会话就绪布局时,先记下尺寸,会话就绪后补发。**重启**:已退出/失败状态在状态行出「重启」按钮,同 request(shell/参数/工作目录)起新进程,仿真器不重置、画面与回滚保留,新输出接在旧画面下;运行中不显示;失败走同一条本地化 Fail 路径。
- **`TerminalWorkbench` 协调器**:按会话 id 持有终端。新建时取会话的 `WorkDir` 和偏好里的 shell 与参数(参数按空格切分,双引号分组)。切换会话时,其它会话**停靠在任意组**里的终端标签被移出、但不结束,切回时放回底部组;浮出的标签留在自己的窗口里。会话归档时结束该会话的全部终端;App 退出时,先于组合根拆除结束全部终端,限时等待。关闭标签时如果有前台进程,不弹对话框,而是在终端视图里显示横幅,让用户选“结束并关闭”或“取消”。
- **工作台接线**:`WorkbenchLayout.TabCloseRequested` 是一个**单值** `Func<…, Task<bool>>` 属性,不是事件,因为多播委托只会留下最后一个返回值;`PanelTabStrip` 的关闭改走它。终端标签不写进 `open-tabs` 快照。入口有三个:Ctrl+`、窗口标题行的终端图标按钮(`terminal-open`,设置左边)、底部组标题栏的“+”。文案表是 `Localization/Strings.Terminal.cs`(键名前缀 `terminal.`)。
- **终端设置只有一处**:五项终端偏好(字体族、字号、shell、参数、回滚行数)只由 `tools` 分区的终端组编辑;字体由 `TerminalControl` 消费(空=代码字体、0=代码字号)。
- **已知遗留**:浮出的终端标签仍会写进 `LayoutSnapshot.Floating`(恢复时被丢弃,无副作用);关闭被否决时,浮出的标签不会提到最前。延后项:缩放重排行、OSC 133、重启后恢复、图片协议、双向文本、macOS 实机验证。搜索扫描在大缓冲(万行级)下持锁逐行快照,与输出流并发时可能超一帧预算(待度量,必要时分批持锁或增量快照)。

### 对话设置与富文件查看器

**对话设置(`Settings/ChatSettingsSectionViewModel.cs`)。** 不再是独立的 `chat` 分区:它作为 `AgentsSettingsSectionViewModel.Chat` 嵌进合并后的 `agents` 页(order 120,AGENT 组,标题“对话与子 Agent”,`Composition/RuntimeSettingsComposition.cs` 注册;`SectionViewTemplate.Register<TViewModel>(...)` 显式工厂,不做按名反射)。该页三块:子 Agent 并发上限;评审与批准五项(`ReviewToolEnabled` 新会话生效、`StepReviewRequired`、`PlanApprovalRequired`(计划须经批准,默认关,契约见「计划面板」)与 `ReviewAutoFix`/`ReviewAutoFixMaxRounds` 立即生效,轮数框在关闭自动修复时禁用),每项下带作用说明;对话块:缩略图长边(数字框,范围即偏好的夹取范围)与「把工具结果的图片发给模型」开关。两者都直接写 `AppPreferences`,下一次工具行完成与下一次模型请求各自读取,不需要重启;持久化由偏好存储的防抖写完成。说明行写明缩略图不重编码存下的图片、开关只改变模型收到什么。

**富文件查看器(`ViewModels/Preview/`、`Views/Preview/`)。** 文件标签先**分类再读**,分类是纯函数 `FilePreviewClassifier.Classify(path, firstBytes)`(无 IO,可单测),`LoadAsync` 只负责喂它前 512 字节。顺序有讲究:**Git LFS 指针最先**——被 LFS 管的 PNG 在磁盘上是文本指针,按扩展名会走错路;判据是内容以 `version https://git-lfs.github.com/spec/v1` 开头,不管扩展名。其后按扩展名:`.png/.jpg/.jpeg/.gif/.webp` → 图片;`.csv/.tsv` → 表格;`.ipynb` → 笔记本;`.pdf` → PDF 占位;其余(含 `.html/.htm`)走原有的文本路径,只有 `TextDocument.LoadAsync` 抛 `NotSupportedException`(二进制)时才改出二进制占位——超 `MaxFileBytes` 的仍是原来的“文件过大”错误。
  - **Markdown 文件在文件/产物标签里默认渲染预览**(`.md/.markdown/.mdx`,与改动页同一判据 `FileDiffViewModel.IsMarkdownPath`):它仍是编辑器文档,只是源码编辑器被渲染视图(`MarkdownTextView`,与聊天回复、diff 预览同一渲染器)盖住,工具栏的代码图标按钮在预览与源码间切换(按钮高亮 = 正在看源码,提示文字写切换后的模式)。切换状态只在换文件时复位为预览,同一文件被重载不改变;预览显示文档当前文本,不提供逐行评语(在源码里评)。
  - **预览是只读的**:`HasDocument` 保持 false,编辑器与工具条上的换行/保存/复制/编辑菜单一起隐藏,`IsDirty`/`CanSave` 恒 false;标签始终显示路径,并常驻一个“用默认程序打开”按钮(`AutomationProperties.AutomationId="file-open-external"`,`Process.Start(UseShellExecute)`),这就是 PDF 不做内部渲染的兑现方式——能交给 OS 的不引渲染器。**网页不设占位**:HTML 在编辑器里就是可编辑源码(取不到 `TextDocument` 的二进制仍有占位卡),而同一个「打开」按钮对 `.html/.htm` 换成「在浏览器中打开」的说法(`files.preview.openInBrowser`;`ExternalOpenLabel` 按当前文件与界面语言现读),一键交给系统默认浏览器——既不在面板里渲染网页,也不为「看一眼源码」多要一次点击。
  - 图片预览在后台线程解码,先从头部读尺寸(`ImageHeader`:PNG/GIF/JPEG/WebP),长边超 4096 时**直接解码到 4096**,不先全尺寸解码——几十 MB 的截图展开是几百 MB 像素;头部读不出时才退回原尺寸解码后缩放并释放原图;小图从不放大(工具缩略图走同一个有界解码);解码函数可注入(`Create(imageDecoder:)`),无头测试不碰真实渲染。表格是真 RFC 4180 读取器:引号字段、成对引号、CRLF/LF、字段内换行、参差行补齐;TSV 用制表符且不认引号;超过行数上限的行照常流式读完,只计数(不建字符串)并于标题下说明跳过多少;单字段最多保留 4096 字符、单行最多 1024 列(防御上限:改名成 `.csv` 的二进制或单行巨型导出不能变成几 GB 字符串);读取过程可取消;列宽按前 200 行最宽单元格估算,行由 `TableView` 虚拟化(行容器与单元格一起回收),不把整张表画成一段等宽文本。
  - 笔记本读 `nbformat`:`stream`/`execute_result`/`display_data`/`error` 四种输出,每段输出按字符上限截断(截断点不落在代理对中间)并标出截断,`image/png` 输出按需用与图片预览相同的有界解码器解码、超过 5 MB 的直接不显示,坏 JSON 出提示不出异常;整个 `.ipynb` 以读取上限 8 MiB 把关(它按文本读,和编辑器文档同一条界限),否则一张带大截图的笔记本会把几百 MB 拉进内存。每个非文本预览都继承 `FilePreviewViewModel`(路径、名称、字节数、本地化标题、打开命令、失败提示),切换界面语言时由 `FileDocumentView` 在 `Loc.LanguageChanged` 上调用 `FileDocumentViewModel.RefreshText`,重发标签页与预览卡片的本地化属性(VM 自己不订阅全局事件,离屏标签重新挂上时补刷);`Release()` 释放已解码的位图并计数(`ReleaseCount`,重复调用无害);换文件、取消、被后续加载顶掉的三条路径都释放——竞赛失败那一份也要释放,否则位图跟着看不见的 VM 一起活到 GC,这条有专门的并发测试(两个加载重叠,输的那份恰好释放一次、赢的那份只在关闭文档时释放一次)。分类、CSV/笔记本/LFS 解析都是纯逻辑,单测覆盖;真实解码与文件选择器在无头测试中不覆盖。

**`files` 设置分区(`Settings/FilesSettingsSectionViewModel.cs`,同一个模块注册)。** 界面组,order 360(`SettingsSectionIds.FilesOrder`, 分配),图标 `IconEye`,在编辑器分区之后、终端之前。三项都用 登记的偏好原单位编辑,控件范围也直接取自偏好的夹取常量(不再写死字面量):CSV/TSV 预览行数(`FilesCsvMaxRows`,100–100000,默认 1000)、`.ipynb` 单段输出(`FilesNotebookOutputKilobytes`,1–1024 KB,默认 20 KB)、图片预览上限(`FilesImagePreviewMaxMegabytes`,1–256 MB,默认 20 MB)。三者都直接写 `AppPreferences`,下一次预览即生效;`FilePreviewSettings`(与 `EditorSettings` 同一种投影,`Current` 由组合根绑定)把偏好透给查看器,单位换算只在它一处:KB→字符、MB→字节。
