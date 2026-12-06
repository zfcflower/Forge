---
id: forge-app-ui
type: submodule-design
title: Forge.App 工作台外壳
parent: forge-app
---

# Forge.App 工作台外壳

窗口外壳、面板与浮层的共用几何、标签与布局快照;视图只声明位置,不重写外观。

## Rules

- **R1** 独立窗口、窗口级卡片与弹层菜单只由共享外壳和样式表构建,视图不重写几何与颜色。(manual)
- **R2** 卡片不压暗工作台;菜单卡片与菜单行只来自菜单样式表。(manual)
- **R3** 面板内边距只有两档刻度:转录 12,其余主体 8;内层列表不再各留一边。(manual)
- **R4** 布局快照只记 id、比率与最小化状态,不记视图对象。(manual)

## 关键决策

### 外壳、标识与设置底座

**面板滚动边界。** 工作台的区域和面板按最终分配的宽高测量与排列,滚动视口不得沿用整窗口或整区域的高度。分割、抽屉、最大化/恢复及窗口缩放后,`ScrollViewer` 与虚拟化 `ListBox` 滚到末端应能完整看到最后一行;不可用底部留白或滚动事件补偿掩盖布局错误。仍可见的面板不得在排列前临时排到零尺寸,以免改变滚动偏移。

**应用标识。** 标题栏 logo 是 `Assets/forge.png`,18×18 DIP(256 px 母版的 1/14,按 `BitmapInterpolationMode=HighQuality` 采样)。PNG 与多尺寸 ICO 保留源图透明通道,不合成灰色或主题色背景。**logo 的颜色不烘进单一份资产**:同一图形存亮暗两份 256 px PNG(`Assets/forge.png` / `Assets/forge-dark.png`,取 `BrandActionBrush` 的两个值,见 [forge-app-tokens](../Tokens/SPEC.md)),`MainWindow` 在 `ActualThemeVariantChanged` 时换 `Image.Source`,logo 与紧邻的字标永远同色。**刻意不用「alpha 蒙版 + 品牌色铺底」**:分数缩放会让蒙版图层相对元素错开一个设备像素。

**图标与启动窗口。** PNG 全幅单色加透明度,缩小不会在边缘混出第三色(桌面图标取亮色那份)。同源 `Assets/forge.ico` 含 16/20/24/32/40/48/64/96/128/256 像素图层,每档由母版单独重采样(16–64 px 对 alpha 做按尺寸递增的边缘硬化;每档 RGB 写成品牌色),经 `ApplicationIcon` 嵌入 Windows 可执行文件,并复制到发布目录供安装打包引用。系统图标不能跟随主题,`.ico` 固定用亮色主题的可读品牌色。所有窗口共用该图标;窗口标题保留 Forge。主窗口启动居中于所在屏幕的 `WorkingArea`,不占任务栏,按桌面缩放换算尺寸并计入原生窗口边框;可用区域小于通常最小尺寸时降低最小尺寸;打开后校正一次,不在用户移动或调整尺寸时重新居中。

**偏好、文案与设置分区。** 界面语言、字体、终端、Git/PR、扩展与审批五个功能共用的底座。

- **偏好。** `Preferences/AppPreferences.cs` 的 setter 就是校验器(空字体族回退默认值,字号夹到 9–28);`PreferencesStore` 读写 `settings.json` 的 `preferences` 段:先把整份文件读成 `JsonNode`,只替换 `preferences` 节点,再用 `Forge.IO.AtomicFile` 原子替换,`provider` 段(仍由 `ProviderStore` 读)与未知字段原样保留。读写都在线程池(`LoadAsync`/`SaveAsync` 内部 `Task.Run`),UI 线程不碰文件;`LoadAsync` 只读不写、不发通知(加载早于窗口绑定,语言由组合根推给 `Loc`)。只有用户改偏好才写:每次修改重启 500 ms 防抖,结束时在线程池写一次,`DisposeAsync` 强制落盘。文件损坏或 `preferences` 段无效时用默认值并填 `LoadProblem`,不因加载覆盖文件;首次写入前把原文件复制成 `settings.json.bak`,只备份一次。源生成 JSON 走 `PreferencesJsonContext`。
- **文案。** 一律走 [forge-app-localization](Localization/SPEC.md):一个语言一个 `Localization/<tag>.resx`,构建期编成稠密表,运行期按整数 id 取;XAML 写 `{Binding [Key], Source={x:Static loc:Loc.Instance}}`,C# 调生成的访问器。新增语言只新建语言文件;复数规则、诊断、回退、格式包、语言解析顺序、偏好取值与旧值映射都在那份 SPEC。
  - **“跟随系统”的解析顺序与平台订阅。** `SystemLanguageDetector.Resolve` 是纯函数,输入显式传入;**`IPlatformSettings.PreferredApplicationLanguage` 排第一**——平台直接读系统,`InvariantGlobalization` 下仍有值(Win32 走 WinRT `GlobalizationPreferences`)。组合根订阅 `IPlatformSettings.PreferredApplicationLanguageChanged`,系统换首选语言且偏好是「跟随系统」时立即重解析并刷新界面(`DisposeAsync` 里摘订阅)。
  - 通知按订阅者逐个 try/catch:某个订阅者抛错不能中断整批刷新(Avalonia 对同一 INPC 源只挂一个弱事件订阅,其内部某个绑定抛错仍会截断其后的绑定,见下方 headless 测试)。
- **设置分区。** `Preferences/SettingsSection.cs` 的 `SettingsSections` 是分区注册表:`Add` 按 `Order` 升序插入(同序保持加入顺序),id 重复抛异常;分区标题是 `Loc` key,`SettingsSection.Title` 在 `Loc.LanguageChanged` 时由设置视图模型重新抬一次。注册表由组合根创建并暴露成 `AppComposition.Settings`。
  - 核心功能在 `AppComposition.Create()` 里注册,并直接在 `App.axaml` 写一个按视图模型类型的 `DataTemplate`;后加波次在自己的 `Composition/<Feature>Composition.cs` 里 `Settings.Add(...)`,用 `Views/SectionViewTemplate.Register<TViewModel>(factory)` 挂视图(`SectionViewTemplate` 排在 `App.axaml` 的应用级模板之前被匹配),`FeatureComposition.RegisterAll` 一次性调用。运行期服务(会话运行时、自动化、提供商设置)的接线仍在 `AppComposition.Create`:模块只拿到已建好的 `AppComposition`,拿不到 `AgentRuntimeServices` 与 `AutomationService` 的构造实参,所以按波次在 `Create` 里各占一行(见缺口计划 行记录的实际越界清单);都不碰设置页本身。
  - **窗口。** 设置是独立窗口(`Settings/SettingsWindow`,1040×760,最小 720×480,`BorderOnly` + `WindowShell` 的 40px 标题行):左侧导航按 `AGENT` / `界面` / `系统` 三组排(`SettingsGroups`,图标来自 `Resources/Icons.axaml` 的 key),右侧正文按选中分区 `ViewModel` 给 `ContentControl`,默认选中 `provider`。**左栏没有收起档**:恒为 240 DIP(`SidebarWidth="240"`,主题默认 280 留给别的宿主),图标与名字一起显示。导航用 `Button` + `Click` 而不是 `ListBox`(分组标题不可选中)。
  - **分区清单。** `provider`、`paths` 两个分区,顺序来自 `SettingsSectionIds`,内容与行为不变。
- **git 分区与评审开关。** `git` 分区:拉取策略 `ff-only`/`rebase`/`merge` 与网络超时 10–600 秒(偏好在 `AppPreferences` 里同名属性,setter 即校验器,存 `preferences` 段)。**评审方式**(`reviewMode`,`subagent`(默认)/`manual`)与**步骤提交后自动评审**(`reviewAfterStepCommit`,默认关)两行:选择器把 token 直接写进偏好(`GitReviewModeOption`,语言切换时重建标签列表,与拉取策略同一手法),开关直写布尔;两者每次使用时现读。视图在 `Views/GitSettingsSectionView.axaml`,由组合根用 `SectionViewTemplate.Register<GitSettingsSectionViewModel>` 挂上(`SectionViewTemplate` 排在 `App.axaml` 的应用级模板之前被匹配)。
  - **PR 检查(同在 `git` 分区)。** 四项时序:轮询间隔 `GitChecksPollSeconds`(默认 30,夹到 10–300)、最长等待 `GitChecksMaxWaitMinutes`(默认 30,夹到 1–180)、「无检查」确认次数 `GitChecksNoChecksConfirmations`(默认 3,夹到 1–10,交给 `PrChecksPollerOptions`)、失败日志尾行数 `GitChecksFailureLogTailLines`(默认 200,夹到 20–2000)。「托管平台」几行见「托管平台绑定与设置」。
  - **评审包上限(同在 `git` 分区)。** 四个数值框,`Git/GitSettingsSectionViewModel` 的 `ReviewDiffMaxChars`/`ReviewMaxCommits`/`ReviewMaxFiles`/`ReviewFieldMaxChars` 直接写偏好 `GitReviewDiffMaxChars`(默认 48000,夹到 1000–500000)、`GitReviewMaxCommits`(默认 50,夹到 5–500)、`GitReviewMaxFiles`(默认 200,夹到 20–2000)、`GitReviewFieldMaxChars`(默认 2000,夹到 200–20000):`GitToolPreferences.ReviewLimits` 把它们投成 Core 的 `ReviewPackageLimits`,组合根把 `() => ReviewLimits(preferences.Current)` 交给 `AgentRuntimeServices.ReviewLimits` → `AgentHostOptions.ReviewLimits`,每次评审现读。未跟踪文件 8000 字节探测(`ReviewChangeSetSource.UntrackedProbeBytes`)保持内部常量。
  - 以上全部每次使用时从实时偏好读取:`gh` 路径在加载偏好之后才有值,所以组合根传给 PR 工具与 Git panel 的是 `ConfiguredGh`/`ConfiguredPrPlatform`(每次调用取当前路径,路径没变就复用同一个 `GhCli`),轮询时间由 `GitToolPreferences.ChecksOptions` 每次现算。设置页自身的文案(面板标题、两个分区标题、路径行标签、两个按钮)注册在 `Localization/CoreStrings.cs`,随 `LanguageChanged` 刷新。
  - **计数与管理分区。** 输入框上条的四枚计数各开一个分区:`approvals`(审批库记录:插件 id、版本、状态、更新时间,库不可读时说“不可读”)、`skills`(技能页:按来源分组的卡片、总开关与行末集合 chip(常规会话 / 主 Agent / 各 Agent 种类)、加入/移除技能目录,见「设置分区细节」的技能页与「技能来源与门禁」)、`mcp`(`mcp.json` 的服务器:名称、状态、启用与否、最近错误;本身就是管理页:增删改、启停、测试、导入)、`tools`(产品的工具目录加一行扩展宿主的插件/工具/命令总数;带内置工具的实时开关,与是否打开会话无关)。细节见「MCP 服务器管理」与「工具目录与开关」。`approvals` 的视图模型在 `ViewModels/Settings/InstrumentSettingsSections.cs`,用 `Views/InstrumentSectionView.axaml`,正文在分区被选中或页面打开时才读源(审批库走线程池),语言切换重建行,分区只读;`skills` 有独立的视图模型与视图;「提供商:…」那一行在 `provider` 分区。
- **在 headless 测试里切换语言**:前一个 headless 会话的控件被 Avalonia 静态量(`XamlIlRuntimeHelpers` 的 `s_lastApplication`、合成器序列化队列)强引用,回收不掉;它们对 `Loc.Instance` 的绑定在下次切换时跨线程抛错,截断同一弱事件订阅里新窗口的绑定。因此即时切换测试要放在独立程序集,整个程序集共用一个 `HeadlessUnitTestSession`;与其它用例同程序集时不要写依赖 XAML 直绑 `Loc` 实时刷新的断言。所有 `LanguageChanged` 订阅者记下创建线程,收到别的线程的通知就忽略。
- **DispatcherTimer 与释放。** `DispatcherTimer.Stop()` 只是停用,调度器下次轮询才把它移出列表;不再泵的调度器会一直持有 `Tick` 目标。长生命周期所有者在 `Dispose` 里停止计时器并解开 `Tick`(`MainWindowViewModel`、`FilesPanelViewModel`);`AppComposition.DisposeAsync` 释放实现了 `IDisposable` 的设置分区视图模型。

### 工作台布局

**工作台布局。** 三个区域按角色命名,不按位置:项目区、主区、检视区。默认顺序 项目 | 主 | 检视,可拖拽互换,内容跟着角色走。
- 项目区:两个上下叠放的 docked panel(随区域钉住/自动隐藏/缩小),**项目在上、常规对话在下**;中间的 1px 线可拖,写 `WorkbenchLayout.ProjectSplitRatio`(随布局快照的 `projectSplit` 持久化,默认 0.5;迁移见「布局快照自管」),`Project` 面板取该比例、常规对话取剩余高度,任一侧不低于 `PanelMinHeight`。两块 panel 是「项目」(`WorkbenchIds.ProjectPanel`)与「常规对话」(`WorkbenchIds.GeneralPanel`,标题 `workbench.generalChats`),同一份 `ProjectTreeViewModel` 的两个实例,靠 `TreeScope`(`General`/`Projects`)各管自己那半,命令与标题栏工具各自拥有。
  - 常规对话 panel 的树就是那半的会话行(不套分组行),会话行里嵌子 Agent 行;归档会话收进各 worktree 的“历史 (n)”。项目 panel 标题栏右侧放“添加项目”与“刷新项目”(`Workbench.ProjectPanel.HeaderTools`,语言切换时原位重建):添加项目图标是品牌色 14px 的 `IconProjectNew`(`PanelToolButton.IsAccent`,与同排工具同尺寸),也是添加项目的唯一入口。常规对话 panel 标题栏只放“新建常规对话”(行来自本进程写的会话目录,不设刷新;重扫磁盘只留给项目 panel),“+”是该 panel 的主操作,与添加项目一样只换品牌墨色、不放大,都画在标题行最右(见「Panel 标题栏 › 主操作在最右」)。
  - panel 体内没有工具条,也没有主按钮——标题栏归 `PanelChrome`,体内只有状态文本和树。项目树整行可点(`TreeNodeViewModel.Activate`:会话行打开会话,行尾没有“打开”箭头;有子项的行展开/折叠;没有子项的项目/worktree 行新建会话;子 Agent 行把该会话带到主区前台(必要时加载)、展开底部组并选中该 Agent 标签,活的与已结束的都算),Enter/空格对选中行同样生效;点在行内按钮上只执行按钮本身。选中行跟随主区正在显示的会话:视图按 `TreeNodeViewModel.Key` 记住它,行集合改动后放回;主区换会话(`ProjectTree.ActiveRowKey` 变化)时视图把选中移过去,点空白或按 Esc 清除。
  - 树上同一时刻只有一处底色:主区正显示的会话行(随标签切换移动);子 Agent 行只用实心图标说“底组选的是它”,不铺底色。项目名称行用 Bold。**每个仓库项目的第一个子行是仓库根检出**(`IsMainCheckout`,复用 `TreeNodeKind.Worktree`:同样的展开、整行动作、右键菜单、“历史 (n)”与行尾“+”,图标 `TreeIcons.MainCheckout`/`IconHomeGarage`),标签取仓库 `HEAD` 的真实分支名(游离 HEAD 显示“游离 HEAD”,非仓库不出现该行、根目录会话仍按普通 worktree 分组),永远在、排在其它 worktree 分组之前,根目录会话挂在它下面;`HEAD` 每次刷新读一次(最多 4 个并发、读失败按“非仓库”处理)。行尾按钮:`TreeIcons.OrganizationAdd`(Fluent `organization_add` regular,16px,按钮 22px)在项目行新建 worktree 分支,`TreeIcons.ChatAdd`(Fluent `chat_add`,14px)在常规对话/worktree 行新建会话;常规对话与项目共用容器图标 `TreeIcons.Project`(24 网格上的开口箱子)。
- 项目区右侧是检视区,从上到下是预览组、**「文件 | 产物」选项卡组**与 TODO|评审|规格树 选项卡组(git 的内容在文件页底部,见下)。文件与产物是**同一个 `TabGroupModel`(`WorkbenchIds.InspectorFiles`,id 沿用旧文件面板的 `"files"`)里两枚不可关闭的固定页签**(`files-tab`/`artifacts`),页签由该组自己的 chrome 画在标题行上,正文里没有按钮条。检视区右列是一条可叠放多块 panel 的栈:**每两块相邻 panel 之间的 1px 线都能拖**(现在只有 组↔工具组 这一条)。文件 slot 的高度由持久化的 `InspectorSplitRatio` 决定;文件之下每块 panel 的高度按 panel id 存进布局快照的 `belowHeights`(px;缺省或从未拖过时取已拖过那些的均值,全都没有就平分),拖动只移动那一条线:上方 panel 的增量由紧邻的下方 panel 吸收,再往下的 panel 不动,两侧都不低于 `PanelMinHeight`(装不下两个最小值时线不动)。分配与夹紧由纯函数 `PanelStackSolver` 完成(`Distribute` 按权重分一段高度并抬起低于最小值的槽位,`ResizePair` 移动一条线)。最小化的 panel 只占自己的标题栏,两侧的线不可拖,让出的高度由剩余 panel 按原比例铺满。
- 主区:主选项卡组(只放会话标签)+ 底部组(子 Agent 选项卡组,命令行以后也放这里)。
  - **首页(`HomeViewModel`,`Views/HomeView`)。** 主选项卡组没有标签时正文显示首页:`PanelChrome` 对选项卡组取“激活标签的内容,没有标签时取组自己的 `Content`”,首页经 `WorkbenchLayout` 的 `home` 参数挂上。一列居中:logo + `FORGE` 字标(`BrandDisplayBrush`)、`DividerSubtleBrush` 细线、一排卡片;最多四张,每张按满排(1120px)的四分之一宽,卡片少时保持宽度居中。
  - **卡片。** 「添加项目」始终在(打开添加项目弹窗);另外三张只在有**当前项目**时出现,文案带项目名:「规格驱动开发」只在该项目没有规格时出现(按 `SpecGraph.ListAsync`)、「新建工作区」走项目行的新建工作区流程、「编写有效测试」。灰卡(`CardMutedBrush`)与品牌浅底卡(`BrandTintBrush` + `BrandTintBorderBrush`)隔张交替(规格卡不在时依次灰、灰、浅底)。
  - **当前项目。** 最近一次成为活动会话的会话所在项目,或项目树里最后点过的项目/工作区行所在项目(`ProjectTreeViewModel.ProjectFocused`),以后发生的为准;只认仓库项目,否则只有「添加项目」。只在内存里,不持久化;每次首页重新出现都重读项目表与规格,读不出来按没有项目处理。
  - **两张流程卡确认后直接开始。** 开一个新的**根会话**(不是 Agent 会话:Agent 会话不能改 git、不提交步骤、恒为直接执行,见 forge-core「Agent 会话」),以对应工作流(`brainstorming` / `hardening-tests`)发一段起始消息(`SessionWorkspace.StartFlowAsync`),不经输入框、不改编排 chip;点卡片或弹窗就是确认,不预填草稿;工作流指令不依赖技能扫描。落在哪里(`MainWindowViewModel.OpenHomeSessionAsync`):项目检出目录没有活动根会话时**直接**在那里建;已有时弹新建工作区对话框,多一个开关「是否新建工作区开始工作」(`NewBranchRequest.OfferCheckout`,默认是)——是:新建工作区的分支/起点/稀疏检出,建 worktree 与会话后直接打开;否:分支区收起,在检出目录新建根会话,走占用分支上“新根会话”同一条接手对话框。取消或接手保留原会话时不改任何会话。
- **产物页(`ArtifactsPanelViewModel`,`Views/ArtifactsToolView`)。** 「文件 | 产物」组的第二枚固定页签,列出工作区 `.forge/context`(见 `Forge.IO/SPEC.md`「工作区产物目录的 seed」)。**树与菜单复用文件页**(`FileNodeViewModel` 行、`FileTreeList`、`Resources/FileTree.axaml`、`FileRowMenu`),五类动作两页一致;索引由 `FileIndex.FromPaths` 从枚举路径建(`.forge` 被 gitignore,走不了 `git ls-files`),展开集合按 `FlatTree` 规则保留。
  - ①范围行两枚分段按钮「本次会话 | 所有会话」,与文件页范围行同一条带(`Border.band`,见「控件形态 › 带行」;`ArtifactsToolView` 因此也要 `StyleInclude` `ChromeStyles`),各带数量徽标 = 该范围会列出的条数:**本次会话 = 本会话回复点名过的文件**(交付给用户的那一份),**所有会话 = 项目里每个 worktree 整棵树**(按眼睛过滤后);树为空时那一位才写「还没有产物」;所有会话 = `<repo>.worktrees/*` 下每个 worktree 一行,行名是目录名、索引路径以它为前缀,两处 `reports/` 不会并成一行。
  - ②右端眼睛按钮(`HideUnnamed`)只在「所有会话」:隐藏没有任何助手回复点过的文件;判据是 assistant 消息文本包含该文件的 worktree 相对路径(`/` 分隔);图标是 Fluent `eye`/`eye off`(`IconEye`/`IconEyeHide`)的切换,`AutomationProperties.Name` **逐字**是 `Eye Tracking On`(已隐藏)/`Eye Tracking Off`(显示中),两种语言相同。
  - ③**没有刷新按钮**:`FileSystemWatcher` 盯每个被列出的 context 目录(含子目录),250 ms 合并后经捕获的 `SynchronizationContext` 回 UI 线程重建(无上下文当场重建),随 attach/Dispose 重建与释放;`PanelContext` 变化也重建,信号量串行。
  - 行右端的圆点是**「所有会话」视角的标记**:那一行**文件**被本会话某条回复点名过(`FileNodeViewModel.IsNamed`,目录行恒假;本次会话视角不画,文件页恒为假),判据是「回复文本**包含**该路径」。计数与空态文案走 `InspectorStrings.Artifacts*`。
- 检视区:「文件 | 产物」组在上,下面是 TODO | 评审 | 规格树 选项卡组(中间线可拖)。文件页工具条与组标题行同高,与 git 区同一条带(见「控件形态 › 带行」);两个带数量徽标的标签、右上角「全部折叠」(`IconArrowCollapseAll`,Fluent `arrow_collapse_all`;只在「全部」且有已展开目录时出现)。
  - 文件级右键菜单只有一份,由 `FileTreeList` 在 `ContextRequested` 时用 **`MenuFlyout`** 现开(不挂在列表或某一行上——`ContextMenu` 会被行重建关掉);菜单项由 `FileRowMenu` 从**指针下那一行**现建,绑定行自身的命令:打开、在新标签页打开、在文件管理器中打开、分隔线、复制路径、复制相对路径、分隔线、复制、粘贴、分隔线、删除(文字与垃圾桶图标取**警告色** `StatusWarningBrush`,图标放在 `MenuItem.Header`);目录行只少“在新标签页打开”;「复制/粘贴」两页都有(`FileClipboard`,粘贴落在该行所在文件夹、重名加 `- copyN`);删除项颜色走**资源绑定**(`WorkbenchResources.Link` → `StatusWarningBrush`),不在代码里 `FindResource`;菜单项用**字符串 header + `MenuItem.Icon`**。
  - 「已改动」下方另有自绘范围下拉(「全部改动」「未提交改动」,分隔线后列已完成轮次)与自绘基线分支下拉(本地/远端跟踪分支分组、横线分隔,不用 ComboBox;远程按远程名分组、组名不可选,`origin/HEAD` 不列出;选中项命令执行后才关闭);默认范围「未提交改动」(未确认是否应改默认),基线默认仓库默认分支;当前会话分支暂不列为候选(未确认)。
  - 每个标签自带中性数量徽标(`Border.count-badge`),标签后不跟汇总文字——全部 = 文件索引的文件数(不是可见行数)、已改动 = 当前范围内的改动文件数,0 也照常画 0,无会话时两个都是 0;数字同时进 `AutomationProperties.Name`。
  - **文件 panel 底部的 git 区。** 面板最下面是分支行与 dock,排在文件列表之后(无仓库时一起隐藏,agent 会话页签不显示 dock):分支行底色 `PanelBandBrush`、行高与 panel 标题栏相同(28px):上面是 `Border.git-dock`(见 Docs/04 §4.4:tinted 分体主按钮,动词随分支状态在 提交/推送/打开 PR/合并 间切换,▲ 里是推送/追加/储藏/丢弃与 PR 动作;提交与丢弃在原位展开),其下是 `Border.git-row`(分支名 + 抓取/拉取/推送 + 数字)。dock 只有一枚居中的分体按钮(`Button.tinted` 切成动词与 ▲,宽度同列表内容区,两侧各 8px;无自己的底色带与上边框),点击后在这一枚按钮上换状态与功能(提交、错误色的确认丢弃、提交中/推送中);没有可做的动作时动词走 45% 禁用,▲ 仍可点、同样 45%。
  - 「全部」树读工作树状态:文件名按状态取色(映射只在 `FileStatusMap`),字母占行右缘 12px 居中一列,含改动的文件夹名取 `StatusInfoBrush`;状态由 `FileStatusMap`(每趟刷新在池上与索引并发读一次 `git status`)喂给行,非仓库或读取失败时整棵树不标状态,不为已删除文件造行(未暂存的删除照常标 D)。「已改动」树:右侧 `+n −m` 加状态字母(未跟踪按 A),文件夹行右侧是下属已改动文件数;Ctrl/Shift+单击(`Border.tree-row-content.picked`)是 dock 提交/储藏/丢弃的范围,右键菜单作用于所选并可按「已查看」标记一次选出看过/没看过的文件;已查看的文件行首画 `IconEye`(`FluentIcon.viewed-eye`,`BrandActionBrush`)。
  - 分支名只在分支行出现一次;文字与图标一律 `FontSizeBase` 13px、Normal。分支行只讲本地 git:`GitSyncViewModel`(在 `Git/`,dock 在同一个 view model 的 `.Changes.cs` 分部)跟着活动会话,读 `GetBranchStatusAsync`、`GetRemotesAsync`、`GetConflictStateAsync` 与 `git status`(池上读、UI 线程整体应用、每 worktree 有界状态表、读随上下文取消、写跑完为止)。右缘停靠 `git-fetch`/`git-pull`/`git-push`(22×20,间距 2),剩下给分支名(13px mono Normal,省略号;tooltip `分支 · 推送到同名远端分支 · 上游 · HEAD`,不写具体 remote,`ResolvePushRemoteAsync` 才决定)。检视区缩到 200px 时先让位分支名,**动词永不裁剪**(`ClipToBounds` 只兜底);dock 的读数先让位,主按钮与 ▲ 保持完整。

**行里不写任何结果,一切结局都由一条 toast 说出。** 这条 28px 的带子只有分支名、三个动词与它们的超前/落后数字:每次写操作在**结束时**只报一条(`GitSyncViewModel.Announce`,`WriteOutcome` 就是它的载荷):成功是 `Success` toast,标题按动词(`notifications.title.gitFetched/gitPulled/gitPushed`,其它动作与 ship 用 `gitDone`)配 git 的原话(**动词是写操作自己的参数,不是 worktree 上那个标记**);失败是 `Error` toast(常驻、去重 key `git-op:<工作目录>`;真正跑完的 git 结果正文第一行是恢复提示 `git.hint.*`、其后是 git 的 stderr,git 没能启动时正文是 `Git failed: …` 一句)。**只报最后一句**:合并 PR 的「已合并 → 收尾 → 入队」三次记账只发最后一条,提交自己那条带 subject 的通知才是唯一回执。状态重读失败是 `Warning`(`notifications.title.gitRefreshFailed`,key `git-read:<工作目录>`,重复只累加 ×N)。

### Git dock 与 PR

**托管平台绑定与设置。** 一个项目只绑一个托管平台,换平台不改 Forge 的功能、流程与文案(契约见 forge-workspace「PR 托管平台契约」)。App 侧只有两处知道平台是谁,都在 `Git/ConfiguredGh.cs`:

- **绑定(`PrPlatformBinding.IsBound`)。** 由主远端(`origin`,否则第一个远端)的地址纯函数决定,只读 git 配置、不起进程:已知的其它公共平台主机(`gitlab.com`、`bitbucket.org`、`codeberg.org`、`gitea.com`、`dev.azure.com`、`ssh.dev.azure.com`)未绑定,本地路径未绑定,其余主机交给 GitHub 适配器(主机名分不出 GitHub Enterprise 与自建平台)。
- **工具准入。** `SessionRuntime` 只在「有远端且已绑定」时注册 `pr_*` 工具(`RepositoryRemotes.PrimaryRemoteUrl` + `IsBound`),不看可用性(会变的运行时状态,工具留着才能把修复提示交给 agent)。
- **未绑定时的 dock。** 不发平台调用;PR 状态是 `Unavailable`,菜单里建 PR、合并、标记可评审、检查、compare 各在位但禁用,原因统一是「此远端的托管平台暂不受支持」;本地 git(提交、推送、拉取、本地合并)照常。
- **设置页「托管平台」(`GitSettingsSectionViewModel`)。** 内容来自当前活动会话项目绑定的适配器:状态一行(未打开项目 / 没有托管平台上的远端 / 平台暂不受支持 / 检测中 / 未找到命令行工具 / 未登录 / 无法验证 / 检测失败 / 已登录 + 账号,账号取 `GetCurrentUserAsync`)、适配器的 `Detail` 一行(只在未就绪时出现)、「命令行工具路径」一行(占位符是 `ConfiguredGh.ToolName`;值存在适配器自己的偏好里,GitHub 适配器是 `GitGhPath`,默认空 = 从 PATH 查找)、三个按钮——重新检测、在终端中登录(`LoginCommand` 时出现)、安装说明(`SetupUrl` 时出现)。`LoginCommand` 是参数表,作为活动会话新开终端页签的**程序本身**直接启动(`TerminalWorkbench.OpenTerminal(program)`),不经 shell 解析;程序结束或启动失败后这一区自动重新检测,每次分区出现也重新检测。不提供登出与切换账号:命令行工具的登录属于这台机器、与其它工具共享。
- **单一实例。** 组合根只建一个 `ConfiguredGh`(`AppComposition.Gh`),PR 工具、dock、检查面板、设置页与项目配对共用。

**远程读数是文本,不是按钮**(对齐 ThinkRail 的 `shell.location.remote.*`):左侧那格一直回答“我在远端上吗”——`没有远程` / `未发布` / `{n} 个提交待推送` / `与 origin 同步` / `落后 origin {n} 个提交`。动词在主按钮与分支行,这格不会因误点而推送。

**描述预填与 compare 回退。** 打开 PR 的对话框正文一开始就是 `PrBodyRenderer.Render(计划摘要, 步骤, 分组)` 的结果——和 agent 的 `pr_create` 默认正文同一来源,不调模型;用户改完才创建。平台工具缺失/未登录时,菜单里有 `在浏览器打开 compare 页面`,地址由适配器的 `IPrPlatform.GetCompareUrl` 给出(纯函数;不认识的地址给 null,猜一个只会开 404)。可用条件是「远端已绑定、适配器给得出地址、读得到默认分支、平台没有报出这个分支的 PR 状态」,与分支是否已发布无关;不可用时按真实原因提示(已有 PR / 没有配置远程 / 读不到默认分支 / 平台暂不受支持 / 平台没有这个远端的 compare 页面)。

**合并队列。** 平台把合并请求放进队列时,合并调用成功返回但 PR 仍是 OPEN:结局报 `已加入合并队列 PR #n`,不谎报"已合并"。

**推进共享分支前必须确认。** 推送目标就是默认分支(base)、且确实有东西要推时,先弹一次 `推送到 {base}？`:这是唯一"推上去就没有 PR 先评审"的推送。推功能分支、以及"everything up to date"的空推送不问。

**两处刻意不做。** (1) `在本地合并` 不按"分支已包含在默认分支里"置灰——那要每次刷新多跑一次 `merge-base`,点击时如实回答"已经在 main 里了"即可。(2) 不加"移除工作区(保留分支)"菜单项:`RemovalFlow` 已拥有该动作。

那一行**不再有话要说**(所有结局都是通知,见「行里不写任何结果」):**数字直接跟在会改状态的两个动词后面**,`↓n` 只画在拉取上(警告色)、`↑n` 只画在推送上(强调色),0 不画,超 99 显示 `99+`,抓取不带数字——它是只读刷新,只让这两个数字变成真的。**数字是信息、不是开关**:`CanPull` 只要有仍存在的上游即成立,`CanPush` 只要有远程且不是分离 HEAD 即成立,ahead/behind 只反映上一次抓取;无上游时推送可用(首次即 `push -u`)。三个按钮都不带 force/lease(被拒就是被拒),失败由常驻 `Error` 通知给出按 `GitRemoteFailureKind` 选出的恢复提示。**rebase/merge 进行中**时树上方出现一条 `Border.git-banner`(唯一使用危险色竖条的地方):操作名、冲突文件(每行可点,打开到编辑器;同样的文件在「已改动」里按普通改动(A/M)出现)、继续/中止。随活动会话刷新(attach、每回合结束、每次操作后;不自动 fetch);超前落后数字只住在这一行,输入框上条不显示它。

**PR 表面只做"出货",不做"评审"。** dock 的 ▲ 菜单按状态列出:打开 PR(对话框填标题/正文/草稿 → `IPrPlatform.CreatePullRequestAsync`)、在本地合并到默认分支、合并 PR(`IPrPlatform.MergePullRequestAsync`,压缩/合并提交/变基,策略与"合并后删远端分支"开关都在对话框里,策略默认压缩、删除开关默认关)、标记可评审(`MarkPullRequestReadyAsync`,仅草稿可用,不必确认:它不删任何东西,已经可评审时按成功处理)、PR 检查…(打开检查面板,见下条)、在浏览器打开、删除远程分支(仅 PR 已合并或已关闭时可用,必确认)。**仍归 agent 的 `pr_*` 工具**:改标题正文、同步分支、看检查详情、评审线程的回复与解决。UI 从不自动合并、从不强推,任何破坏性动作(合并提交、删远端分支、PR 合并)都要一次确认。

**合并后自动收尾**:合并成功后在同一行里跑一次收尾——仓库根目录 `fetch --prune`,再当根检出正停在 **PR 自己的 base 分支**(`baseRefName`,不是仓库默认分支)且工作树干净时**仅快进**拉动它(不跟"拉取方式"设置,不经确认;base 上有本地提交时拒绝);根检出不在 base、有未提交改动或快进失败都不改写合并成功,收尾结果并进最后那条通知(提示仍是"清理工作区交给项目树的移除入口")。**出货菜单里的五个写走同一条写纪律**(`RunShipWriteAsync`:标记 writing、`busy`、第二次点击 no-op、刷新排队,结束时 `EndWork()` 释放并补跑排队刷新):`在本地合并`、`合并 PR`+收尾、`打开 PR`、`标记为可评审`、`删除远程分支`。只有成功才重读(标记可评审被拒时保留平台原话)。合并的根检出路径在弹窗与首个 await 之前捕获。收尾走 `GitCli` 已有方法(网络预算与手动 fetch/pull 同设置),不加新 git 原语、不强推、不删本地分支。

**PR 检查面板。** 覆盖层(窗口的 `Checks` 槽位),从 dock 的 ▲ 菜单「PR 检查…」(或主按钮)打开,读当前会话分支的 PR:标题行「PR 检查 #N」加关闭按钮;判决行是 `PrChecksPoller.Verdict(读, 连续空读次数, 确认次数)` 的结论(通过/失败/等待/behind/dirty/blocked/draft/no CI/已关闭)加各桶计数,读失败时说明原因并**保留上一次读到的检查**;其下是检查列表,按 `PrCheckText.BucketRank` 排序(失败→取消→运行中→跳过→通过),每行是桶、名称、工作流、平台原始 state、描述(最多两行)、耗时(`TextFormat.Elapsed`)与详情、失败日志两个按钮(日志读 `gh run view --job --log-failed` 尾部,行数来自 `GitChecksFailureLogTailLines`,展开后跨刷新保留);底部是「在浏览器打开」「让 agent 修」「标记可评审」(仅草稿)、「刷新」与最近一次动作的结果与读取时间。轮询复用 `PrChecksPoller.ObserveAsync`(与 `pr_checks` 同一对平台调用),间隔是 git 分区的轮询设置;连续空读达到「无检查」确认次数才判 no CI,读到判决就停,「刷新」重开一轮;等待超过「最长等待」或连续 `PrChecksPoller.MaxConsecutiveFailures` 次读失败或 gh 缺失时停下并提示;面板关闭、活动会话切换或再次打开(旧面板先释放)时取消轮询与日志、「让 agent 修」「标记可评审」的平台调用;关闭后读完的日志不再交给 agent。字段只在 UI 线程写(`Dispatcher.UIThread.Post`,测试注入同步 `post`);每次轮询带世代号,迟到的旧结果丢弃。
**「让 agent 修」**:把失败检查的 digest(`PrCheckText.Snapshot`:判决 + 每条检查的 run/job id)+ 每个失败作业的日志尾(`TextTail.Keep`,每份 ≤4000 字符、合计 ≤20000,超出点名省略)+ 一句"改因、提交、推到当前分支上游;不要推 base、不要合并、不要无改动重跑"拼成英文消息(模型输入,不进文案表)交给当前会话:空闲时立即跑成一轮(转写带「PR 检查」来源行),忙时放进输入框等用户发送,从不中断回合、不排队第二次;交付失败时同样落回输入框;落回时接在已有草稿之后(空一行)。读不到的日志原因截到 500 字符。详情链接只打开 http/https。面板自身不发通知。

**交接入口(checks 与 Mermaid 共用)**:「让 agent 修」不自带交付逻辑,改走 `IAgentMessageHost.HandMessageAsync(消息, 来源)`(`SessionWorkspaceViewModel` 实现;Mermaid 块的"让模型修正"调同一个):会话关闭/被接管则不交付;空闲就跑成一轮并返回 true;忙、被撤回(回合被停止/会话中途不可用)、跑回合抛异常时都落回输入框并返回 false。落回草稿一律由 `ComposerDraft.Append` 拼接(接在已有草稿之后、空一行,空草稿则直接是消息),两处不再各写一份。

**PR 状态与默认分支随刷新读**(attach、每回合结束、每次操作后、手动刷新),但**只在已发布的分支上问平台**:没有上游的分支一次 gh 调用都不发;`gh 缺失/未登录/读取失败` 是独立态 `Unavailable`,不画成"没有 PR"。在文件页里点文件,会在检视区靠主区一侧打开**预览组**(选项卡组,做文件预览与逐行审阅)。**文件树一行整行是命中目标**(名称、图标、缩进区、行尾空白都算;点在行内按钮上只跑按钮)。预览列与文件列之间的分隔条命中带骑在 1px 缝隙上(`IsPreviewLeftOfFiles` 决定在预览列或文件列右缘);铺满主区时覆盖矩形用 `RegionPresenter.PreviewColumnWidth`,覆盖右缘落在文件列左缘。区域内每个 panel 在测量阶段按最终矩形测量,排列复用同一布局计算;预览经 `Forge.Editor` 的 `GrammarRegistry` 按扩展名选语法,用 `SyntaxTokenTextBlock` 渲染 token 颜色。边界与列间分隔条都可拖。原中区的“文件”“改动”两个标签都移进预览组:
  - “全部”里单击复用预览选项卡,右键才新建。“已改动”里点文件打开固定的“改动”选项卡并定位;列表与详情共用 `ChangesViewModel` 的差异文件集合。
  - 范围:「全部改动」(当前分支自基线共同祖先以来的已提交差异)、「未提交改动」(HEAD 到工作树,含未跟踪)、指定轮次(记录的前后树差异)、指定 commit(`commit^..commit`,根 commit 对空树);基线只影响「全部改动」与 commit 列表。**Commit 列表按 `base..HEAD` 两点范围读**(`GitCli.GetCommitsAsync`),基线越过 fork 点时可能含上游提交,与「全部改动」的 merge-base 范围不是同一集合;commit 详情按第一父提交读。「已改动」显示为目录树(单子目录链压缩、目录在前,行尾 `+x −y`,新增文件名绿色,二进制只显示状态字母),刷新在「已改动」时换成全部折叠/展开。范围下拉:全部改动、未提交改动(干净时灰显)、「上一轮 · N 个文件」、「Agent 轮次」组、「Commit」组;基线下拉:刷新、搜索框(包含过滤、不分大小写)、「远程」按远程名分子组与「本地」组,默认分支带「默认」;样式在 `Resources/ChangeMenuStyles.axaml`(`change-picker`),菜单用 `Resources/MenuStyles.axaml` 的 `menu-*`。**失败策略**:没有可选基线“没有可比较的分支”;不在分支上“当前工作区不在分支上,无法比较分支”;`GetMergeBaseAsync` 找不到共同历史“所选分支与当前分支没有共同历史”——保留当前范围、清空列表并显示原因,不自动切回「未提交改动」。
  - “改动”详情(`Views/ChangesView` + `Changes/DiffEditorView`):顶栏「范围 对比 基线 · N 个文件 · +x −y · 完成 a/N」、上/下一个文件、自动换行、「拆分|内联」「堆叠|单文件」单选;顶栏是检视区的带(见「控件形态 › 带行」),单选是带内 `Button.tab`,自动换行是 `ToggleButton.band-toggle`,底栏是 `Border.changes-bar`(同底色,4px 纵向内距);底栏进度条、「下一个未完成的 J」、跳过未解决意见的「全部完成」。范围/分支与拆分/堆叠模式都不写进快照或偏好(暂存内存,未确认)。
  - diff 用 AvaloniaEdit:一个只读 `TextEditor`(拆分时两个、行数对齐、垂直滚动同步),默认 3 行上下文,未读区是「N unmodified lines」折叠条;点开才按 `DiffSource` 以全上下文(`GitCli.FullContextLines`,pathspec `:(top)<路径>`)重读该文件,指纹与块数一致才换入,只展开被点那段;读失败或超上限保持折叠;Markdown 预览首次显示时按需整篇读(`LoadFullContextAsync`)。占位行由 `DiffPlaceholderGenerator` 生成,控件由覆盖层只给可见行放置并池化。行号是自定义 margin(删除行显示旧行号)。文件头:折叠箭头、状态字母、省略的路径、`+x −y`、`已保留 k/K`、撤销整文件、在编辑器中打开、⋯ 菜单、已查看勾选。
  - 改动块 = 连续非上下文行(`Forge.Workspace.DiffBlocks`),块上方「✓ 保留 ↶」:保留只标记接受、不改文件;撤销还原为基线侧(`ChangeBlockReverter`,纯文件编辑、保留换行与 BOM,用块前后最多 3 行上下文锚定,唯一匹配才撤销,否则报“文件已变化”),整文件撤销先确认(Modified 原子写回、Added 删除、Deleted 重建,重命名/二进制/截断禁用);只在新侧是工作区的范围(未提交改动、全部改动)提供。「已查看」「已保留」按会话存进 `reviews.db` 的 `review_marks`:已查看按文件 diff 指纹、已保留按块内容哈希(同内容块按出现序号区分),内容一变失效;写入串行,读排在写之后。
  - `.md`/`.markdown`/`.mdx` 文件头多「预览|Source」,默认预览:自写块级解析(`Changes/Markdown`,不引 Markdig),改动块绿色左条、删除块红底插回原位,连续未改动块折叠成「N 个未改动块 § 最近标题」;切回 Source 才能逐行评。
  - 预览组的“铺满主区”在抽屉里同样可用:抽屉扩到主区边缘,预览铺满中间区域(抽屉里只有文件列时不盖文件列)。
- `WorkbenchLayout` 是唯一的布局状态所有者,不依赖 Avalonia。视图模型只通过它开关选项卡,不碰控件树。
- 预览列的宽度只由一个状态驱动:检视区“当前是否含预览列”(= 「文件 | 产物」组停靠且预览组有停靠的选项卡)变化时才借或还 `PreviewWidth`。打开、关闭、浮出最后一个预览、浮出带预览列的那一页都走这一处,不在各操作里各自加减。

### 布局快照

**布局快照自管。** 两份快照,都用源生成 JSON 存在 `ui_state`:
- `LayoutSnapshot`(v5)存 `layout`:区域顺序、宽度、自动隐藏状态,底部组高度与**是否缩小**(`bottomMinimized` 存的是会话手动收起的**意图**——没有停靠标签时的折叠不写回),各区 panel 高度比例,预览组的开关与宽度,浮动窗口(装的对象 + 几何)。检视区右列每块 panel 的高度存成 `belowHeights`(`{ panel id: px }`,**可选追加字段**):缺省、缺某个 id 或旧版本读写都退化成平分,所以不升版本、不写迁移(「文件 | 产物」组沿用旧文件面板的 `"files"` 作 id,旧快照里的高度与浮动记录(`floating.id`)原样落回;`FloatingSnapshot.Id` 写被浮出的**页签 id**(`files-tab`/`artifacts`/`session:…`),遗留的 `"files"` 就是浮文件页)。v4→v5 把旧的 `bottomCollapsed` 读成 `bottomMinimized` 并停写旧字段;v3 另把左列 `projectSplit` 重置为默认;版本不认识的快照回默认布局。
- `OpenTabsSnapshot`(v2,增加预览选项卡路径)存 `open-tabs`。
- 拖动区域分隔条/panel 分隔条松手各触发一次 `LayoutChanged`(`EndPanelSplitterDrag`),配合 800ms 防抖快照写入,末次夹紧值也入快照。

恢复规则:
- 版本不符(含旧 Dock 时代的 v2)、缺 `version` 字段或解析失败,一律回落默认布局,不迁移。`Version` 缺省为 0、序列化时才写入当前版本,所以缺字段不会被当成当前版本。存储异常同样回落;取消照常抛出。
- 未知 id 丢弃;缺失项保持默认位置。
- 浮动窗口在它装的选项卡存在之后才应用;坐标落在所有屏幕之外时移回主窗口所在屏幕。
- 检视区宽度存的是不含预览列的宽度:恢复时预览选项卡重新打开会再借一次 `PreviewWidth`,按总宽存就会重复计入。
- 未放置过的浮动窗口不存坐标,恢复时居中于主窗口。
- **标签一次建齐,历史按页读。** 恢复不逐个 `await`:先把全部会话行并发读出(线程池),再在一个同步 UI 趟里建好每个标签,标签条一次性出现;只有快照里的活动会话重放历史,其余标签的历史连读都不发生。**历史分页**:首屏读 `ISessionStore.ReadTailAsync` 的最后一页(`HistoryPageMessages` = 100 条消息 ≈ 50 轮,是页的**下限**),`SessionPage.TurnsBefore` 是这一页之前的用户消息数,转录据此把轮号锚到会话自己的编号。**一页是整轮,两步对齐**:`ReadTailAsync` 先把边界回溯到其下方最近的存储 user 消息(多读一段,至多一轮);`TranscriptReplay.ReadPageAsync` 再用 `turn_metrics` 的位置把它推到**开这一轮**的 user 消息上(轮界是上一行 `last_seq` 之后到本行 `last_seq`,段内第一条 user 消息就是开场输入;推进同样多读一段、至多一轮),`HasMore` 与 `TurnsBefore` 按最终最老 seq 结算,行没有位置(`last_seq` 为空的老行)时退回 store 的边界。对齐后「本页轮数 = 本页 user 消息数」在页变大后仍成立。**更早的页由预取读、界面上不出现常驻控件**:`TranscriptFollower` 在 `ScrollChanged` 里判「距顶不足 4 屏且已武装」,向宿主请一页;`TranscriptViewModel.PrependRounds` 插到最前(旧页在独立转录里按 `TurnsBefore` 建好,已读的轮不重编号),面板从首个可见行起排、内容锚点兜底,读者位置不动。触发只挂 `ScrollChanged`(`LayoutUpdated` 归锚点)。
  - **一次一页,落地不重新武装**:规则是记住请求时的 offset/extent,读者再上滚满一屏、或 extent 长过一屏、或转录仍不足一屏时才允许下一页。前插不是「用户发了一条」——`TranscriptViewModel.Prepended` 是唯一判据,follower 收到就把 `following` 置 false 并重新武装。follower 的转录取自它 `ItemsSource` 的轮段集合(`TranscriptSegmentCollection` 带 owner,`Hook` 时订阅 `Prepended`),任何绑定 `Transcript.Segments` 的列表都自动拿到这条语义。
  - **静默的失败**:只有读失败时,转录上方出现一行红字「读不出更早的对话,点这里重试」(`transcript-load-older` 沿用,点击即重试,成功一次即消失);失败后不再自动重试,`OlderPageLoad.Failed` 让滚动行为停止请求。首屏还没重放时同一入口答 `NotReady`,不会被当成分页耗尽。
  - **每页成本 O(页)**:`TranscriptReplay.ReadPageAsync` 复用打开时读到的 `turn_metrics` 行,并把「页边界之上的轮数」交给 store(`ReadTailAsync` 的已知轮数重载),由 store 用「该轮数 − 本页用户消息数」编号;SQLite 的页面查询与 `EXISTS` 探测不变,前缀 `json_extract` 计数只在调用方没给轮数时执行。

### 记忆的标签与重放

**记忆的标签只在轮到它时重放历史。** 恢复**先开快照里那个活动会话**(它是唯一重放历史的标签),其余标签按存储里的行建出(标题、模型、状态、只读视图),**不激活也不读消息**;它们第一次被切到时才重放(`SessionWorkspaceViewModel.EnsureHistoryAsync`,一个标签只跑一次、永不抛),等待期间转录区显示旋转图标 +「历史信息加载中…」(`WaitingGlyph`,自持 `DispatcherTimer` 旋转,不用样式动画,否则 headless 里 `Window.Show` 会抛错),无消息的空会话态不画。**能跑回合的标签一律不等**:只读视图才延后(`info.Status != Active`);实测代价见 `tools/Forge.Bench -- startup.replay`。项目树不受影响:会话未加载时子 Agent 行从存储的 `parent_session_id` 推出来(`PlanStoredAgents`),加载后用实时名单替换。

**重开的会话回到它关掉时的模型与推理级别。** 两处来源,按顺序:

- **chip 的选择本身**(`SessionComposerStore`,`ui_state` 的 `composer:<会话id>` 一行,v1):模型、提供商、推理档在**每次变化时**写入(合并写,滑块拖动只落最后一档)。用户在最后一轮之后换了模型/档位就关掉、没发过消息,只有这条写能留住它。
- **Agent 会话标签同样两处都走**(`SessionWorkspace.AgentSession.cs`):它有自己的 chip 与自己的指标行(子会话按自己的会话 id 写 `turn_metrics`);`SelectAgentSessionKind` 只在构造时选种类,恢复在 `LoadHistoryAsync` 之后发生,所以最后一轮的模型/档位赢过种类默认。
- **最后一轮记录**(`turn_metrics`):没有上面那一行,或存下的模型已经没有已配置提供商在服务(提供商被删/改名)时,取**最后一条 Model 非空的指标行**,连它的 `effort` 一起。

两条都经 `ComposerViewModel.RestoreSessionModel` —— 与用户点选走同一条 `SwitchModel` + `Apply`,级别在模型之后套用并由 `Effort` 的钳制收到该模型接受的档,一条都取不到就保持默认。
- 切换选项卡会触发保存(预览组与工具组的活动选项卡要持久化);panel 没有“放大”状态可存。

### 主题、字体与文案

**主题。** 中性色承担主要面积,品牌蓝只作品牌识别与交互;亮暗两套调色板以「风格与配色」节为唯一权威(`Resources/Tokens.axaml` 实装,见 [forge-app-tokens](../Tokens/SPEC.md))。窗口的亮暗由偏好 `theme`(`system`|`light`|`dark`,默认 `system`)决定:`AppearanceApplier` 把它映射成 `Application.RequestedThemeVariant`(`ThemeVariant.Default` 跟随系统,另两个钉死),启动时随其余外观偏好应用一次、改动时立即应用;同时映射 Fluent 系统色。区域间分隔线、panel 间分隔线、上下堆叠 panel 间的空隙都是 1px,都用边框令牌;可拖热区 ≥6px(区域线骑在 1px 缝隙上,热区向两侧各溢 2.5px,不吃布局空间)。同一区域里上下堆叠的 panel(项目 | 常规对话)之间的 1px 空隙也画一条 `BorderBrush` 线。

  - **这条线只画一次**:被分割线覆盖的缝隙只由分割线自己画(`RegionPresenter.ArrangeStack` 跳过该缝隙的底色线)。堆叠排列按整像素分配(先 `Floor`,余数给最后一块)。
  - **表单几何只有一档。** 内置控件的几何集中在 `Resources/Tokens.axaml`,值与取舍见 `forge-app-tokens`「输入控件」;这里只留实装:`ControlContentThemeFontSize` 在运行期由 `AppearanceApplier` 按界面字号偏好整体替换;Avalonia 12.2.0 经 `DynamicResource` 把这些值读进各自的 ControlTheme,所以 `Resources/Controls.axaml` 没有 `TextBox`/`ComboBox`/`CheckBox` 的类型选择器,这三类模板由 `Resources/FieldStyles.axaml` 的三份 `ControlTheme` 提供;`ButtonPadding` 留给 Fluent。
  - **按钮的几何与字号走同一套键**(内置控件都不自带 `FontSize`),语义配色只属于 Forge 自有类:`Button.flat`/`ghost`/`outline`/`tinted`/`primary`/`icon`/`tab`/`link` 负责底色、前景与各态(见 `forge-app-tokens`「控件形态 › 按钮」),不留没有归属类的实心按钮。这几类 `CornerRadius` 绑 `ButtonCornerRadius`(5),`change-picker` 与 git 行动作按钮同绑;分段胶囊(`Views/SegmentPicker`,外观页主题开关与「添加项目」模式选择同款)外壳与选中段绑 `RadiusPill`(999),外壳有 `BrandTintBorderBrush` 1px 描边、**内距 1px、段间也 1px**,胶囊因此 28px 高;这两个数与 `Border.capsule`/`Button.capsule-segment` 规则写在控件 XAML 里,调用方只给 `Labels` 与 `SelectedIndex`;差分方角分段(`Border.segmented` + `Button.segment`)绑 `ControlCornerRadius`;换行浮层绑 `OverlayCornerRadius`。工作台面板标签(`TabHeaderView`)保持自绘:官方 `TabItem` 没有「上圆角 + 底部向外张开、与下方面板连杆」的轮廓;`RadiusSm`/`RadiusMd`/`RadiusLg` 留给表面。工具标签(`Button.tab`)同属这套外观,不迁到 `TabItem`。

**字体。** 用户可分别改界面字体族与字号、代码字体族与字号,即时生效,重启后保持(偏好 `UiFontFamily`/`UiFontSize`/`CodeFontFamily`/`CodeFontSize`,字号 9–28 步进 1)。
- **令牌即契约**:字体只经资源键传递,控件不订阅偏好。`FontUi`/`FontMono`(`FontFamily`)、`FontSizeXs/Sm/Base/Md/Lg/Xl`(界面字号等比缩放,`FontScale.Compute`:比例 = 字号/13,`Math.Round(默认值×比例, AwayFromZero)`,默认 13 时等于 11/12/13/14/18/22;`Base` 是正文默认字号,也是面板标题栏与选项卡标签共用的那一档)、`FontSizeCode`(代码字号原值,默认 13)。`Tokens.axaml` 保留静态默认值供设计器与无应用器的测试(跨平台通用回退链,与 `AppPreferences` 的按平台默认链**故意不同**);使用处一律 `DynamicResource`,不写 `{StaticResource FontSize*}`/`{StaticResource FontMono}` 或写死字号。`:is(TextBlock).mono`(含 `SelectableTextBlock` 的工具参数/结果)用 `FontMono` + `FontSizeCode`。界面字体经 `Appearance/AppearanceStyles.axaml` 的 `:is(Window)` 样式继承到树、标签、聊天、按钮。默认字体族**按平台各给两条**(`AppPreferences.DefaultUiFontFamily`/`DefaultCodeFontFamily`,启动时按 `OperatingSystem.Is*` 选):Windows 界面 `Segoe UI, Microsoft YaHei`、代码 `Consolas, Cascadia Mono`;macOS 界面 `PingFang SC, Helvetica Neue`、代码 `Menlo, Monaco`;其余(含 Linux)界面 `Noto Sans, DejaVu Sans`、代码 `DejaVu Sans Mono, Noto Sans Mono`。**字体一律来自系统**:`Forge.App` 不带字体资源(无 `Avalonia.Fonts.Inter`、无 `WithInterFont()`、无 `.ttf`/`.otf`),设置里能选的族只有系统已装字体(`SystemFontCatalog`),**没有手输入口**(旧值里解析不到的族以虚线标签保留,可删不可加)。
- **链按顺序生效**:逗号分隔的族在 Avalonia 12 里是一个 composite family(`FontFamily` 在段数 > 1 时构造 `CompositeFontFamilyKey`,每个纯名走 `systemfont:`),排版用链上第一个装了的族画正文,它缺的码位再按链顺序往后找,最后落系统兜底。解析入口只有 `Appearance/FontFamilyChain`(应用器、终端、设置预览共用)。
- **应用器** `Appearance/AppearanceApplier`(UI 线程):在 `Application.Current.Resources` 里合并一个自有子字典,每次应用新建并整体替换;只在四个字体属性变化且值变了时替换;同时覆盖 Fluent 的 `ContentControlThemeFontFamily`/`ControlContentThemeFontSize`,使内置控件与弹出层跟随。族名解析失败保留上一个有效值,没有上一个时回退默认回退链,同一非法文本只 Trace 一次,不抛。
- **时序**:组合根(`AppComposition.AppearanceFeature`)创建时按默认偏好应用一次(只在 `Application` 存在且就是当前线程时才创建应用器,否则只有设置分区);偏好加载不发通知,`InitializeWorkbenchAsync` 加载后在 UI 线程同时**重同步设置分区编辑框**(`AppearanceSettingsViewModel.SyncAll`)并重新应用;拆除时先释放应用器与分区。
- **系统字体目录** `Appearance/SystemFontCatalog`:首次请求时在线程池枚举 `FontManager.Current.SystemFonts` 族名,去重、序数忽略大小写排序,同一 `Task` 缓存;枚举失败返回空列表并 Trace,本组仍可「恢复默认」,终端分区仍可手输族名。
- **设置分区 `appearance`**(`AppearanceSettingsViewModel` + `AppearanceSettingsView.axaml` + `Views/TagField`,编译绑定):**第一组是主题**——标题「主题模式」,左侧 `Views/SegmentPicker`(三段:系统 / 浅色 / 深色):选中段填充 `BrandActionBrush`、字 `TextOnBrandBrush`、**字重与另两段相同**;视图模型只留 `ThemeLabels` 与 `ThemeIndex`(`ThemeOrder` 数组双向映射段序与 `ThemeMode`),写偏好 `theme` 后由 `AppearanceApplier` 落到 `RequestedThemeVariant`。之后是界面、代码两组,各有**字体 tags 字段 + 字号 `NumericUpDown`(整数,小数四舍五入)+ 本组预览 + 只重置本组的“恢复默认”**。
  - **字体字段 = combobox with tags**(`Views/TagField`,与「对话」块的 Mermaid 图类型字段共用):有序标签(`BrandTintBrush` 底、`BrandTintBorderBrush` 边、`BrandActionBrush` 字),✕ 删除、点字段或 Enter/Space/↓ 展开;下拉列 `SystemFontCatalog` 的本机已装字体(已选项标 ①②,顶部过滤框,Enter 取第一条),最多 100 行(`FontGroupViewModel.MaxOptions`,页脚写“显示前 100 个,共 N 个;输入以筛选”),**虚拟化 + 回收容器**(`TagOptionsList`(`ItemsControl` 子类)的 `NeedsContainer`、`Views/TagOptionTemplate` 的 `IRecyclingDataTemplate`、`TagOptionRow`),页高由 `menu-body` 的 `MenuMaxHeight` 定。标签与选项行都用界面字体,`ITagItem` 不带 `FontFamily`,`FontFamilyItem` 不建字体对象;选中即追加到链尾并写偏好,点已选中行取消,顺序不做重排;下方一行说实际生效的族。下拉弹层用同一张 flyout 卡片(`CardBackgroundBrush` + `ButtonCornerRadius` + `ShadowMd`),箭头 `IconDropdownChevron`(2048 网格,`PathIcon` 拉伸)12×12、距右边框 8px(`PathIcon.Bounds` 与字段 `Padding` 是唯一来源),展开时转 `ComboBoxDropDownGlyphForegroundFocused`。**一条链最多 6 个族**(`FontGroupViewModel.MaxFamilies`),满了点击无效(`Pick` 在 `CanAdd` 为假时返回)、页脚「先删一个再加」。
  - **链上本机没有的族不丢弃**:标签画成虚线、字降为弱色,并提示会被跳过。**空链**合法:表示跟随系统默认字体(`FontFamilyChain.Parse` 映射到 `FontFamily.Default`),偏好文本允许空串(只有缺失键才回落到默认链)。
  - 文案在 `Localization/*.resx` 里 `feature="appearance"` 那一组(`appearance.`),访问器由构建期生成(`AppearanceStrings`,见 `forge-app-localization`)。
- 终端的 `TerminalControl` 自己读代码字体偏好。推迟:行高、字重、连字、按语言区分字体、整段样例。
- 文件与 shell 工具的三项偏好(shell 路径、ripgrep 路径、`bash` 默认超时)没有设置页,只能手改 `settings.json` 的 `preferences` 段,值非法时回退默认。推迟:这三项与终端分区一起做一个“工具”设置分区。

**字符串与自动化。** 界面语言中文 / English,切换即时生效。用户可见文案全部来自构建期生成的稠密表:一个语言一个 `Localization/<tag>.resx`(`en.resx` 是 key 全集的事实源),`feature` 决定生成的 `<Feature>Strings` 类(`appearance` → `AppearanceStrings`,`timeline` → `TimelineStrings`),运行期按整数 id 取。机制、key 语法与访问器形态的唯一权威是 `Localization/SPEC.md`(`forge-app-localization`);本节只写使用规则:
- 每张表暴露类型化访问器(无参是属性,带参数是方法);同一句话在两个区域出现时各注册各的键,不跨表引用。英文需要变形的名词用 `.one`/`.other` 两条键,由 `LocText.Plural` 选键;键名其它地方不得以 `.one`/`.other` 结尾。
- 格式:句式随语言,数字与时间不随区域——`TextFormat.Number` 千分位一律 `,`,标识符(进程号、行号)用 `TextFormat.Id` 不分组,时间一律 `HH:mm:ss`,耗时“4.2 秒 / 3 分 05 秒”与“4.2s / 3m 05s”;数字参数先格式化成字符串再传入。
- 刷新:XAML 静态文案绑 `{Binding [key], Source={x:Static loc:Loc.Instance}}`;视图模型文本在 getter 里现算,只有带 `Dispose` 的长生命周期所有者订阅 `Loc.LanguageChanged` 并向下调 `RefreshText()`,逐行逐卡不订阅静态事件;存下来再显示的文本(启动诊断、提供商状态、通知、轮次脚注)存成 `LocText`;代码建的控件挂树时订阅、离树退订,菜单打开时取文本;工作台固定 panel/选项卡记标题键。
- 不翻译:模型输出、用户输入、文件内容与路径、插件文案、会话标题(默认标题按创建时的语言生成并存库)、开发者才看得到的异常文本(英文)。
- 防回归:`src/Forge.App/Localization/*.resx` 之外,能显示出来的文本——C# 字符串与字符字面量、`.axaml` 的属性值与文本——不得有中日韩字符(含全角标点);注释不受限。确需例外写成“文件 + 原文”精确匹配并注明原因,现有一处:`Agents/SessionTitles.cs` 切分标题用的全角标点(解析数据,不显示)。由 `SpecContractTests` 扫描;表完整性(中英齐全、英文无中日韩字符、占位符一致、XAML 与 C# 用到的键都已注册);格式样例;系统语言检测分支矩阵。即时切换在独立程序集里跑。

UI 自动化只认 `AutomationProperties.AutomationId`,它不随语言变。

### 通知

**通知(窗口内 Toast 与系统通知)。** 全部在 `src/Forge.App/Notifications/`,唯一入口是 `INotifications.NotifyAsync(level, LocText title, LocText body, key?, ct)`:开关关掉就什么都不做;`IsBackground` 为真走 `SystemNotifier`(桌面通知);否则在窗口顶部居中弹一条 Toast。

**后续任何界面功能要告诉用户“某件事发生了”,一律走这个入口。** 不许自建 toast、自绘横幅、`MessageBox` 式弹窗,也不许绕过它直接调 `ISystemNotifier`:开关(偏好 `notifications`)、前后台分流、去重与计数、停留计时、语言切换重解析只在这一处成立。接线按生命周期选:会话级对象持可空 `INotifications`(`NotificationExtensions.Notify` 即发即忘、不抛不阻塞),服务级由组合根注入,叶子视图与窗口 code-behind 读 `NotificationCenter.Current`。只有两种情况不用它:失败当场可见(内联错误、审批卡、对话框),以及纯回执。

**可通知的状态只有四种(`NotificationLevel`),不新增。** 选等级只看“用户是否需要为它做点什么”,不看语气;等级同时决定颜色和停留时长:

- `Info`(提示,4 秒)——事情发生了,但不需要任何动作。
- `Success`(成功,4 秒)——用户发起的工作按预期完成。
- `Warning`(警告,6 秒)——工作完成了,但结果里有用户可能想看的东西。
- `Error`(错误,**不自动关闭**)——工作失败或被拒绝;一直留在窗口顶部,直到用户点卡片右上角的 ×。常驻只属于 `Error`,不给调用点加开关。

两行文本:标题一句话说清“发生了什么”,正文给“哪一次/为什么”;两条都是 `LocText`,文案进 `Localization/Strings.Notifications.cs`(`notifications.*`),不写死在调用点。去重 key 要稳定地指“同一件事”(如 `approval:<session>:<tool>`),缺省 key 是"等级 + 标题 + 正文",只适合天然幂等的句子。新增接线必须补一条用例,钉住“哪条路径会通知、用哪个等级、key 是什么”。**扩展宿主报告插件问题**(`plugin.problem`):`ExtensionHostSupervisor` 抬成 `Warning`、key `plugin:problem:<pluginId>`(同一插件反复出问题是一条 toast);已知代号 `workflow-terminated`/`worker-disabled` 翻成本地化句子(`notifications.body.plugin*`)并带上插件 id 与数字,未知代号显示宿主英文句子。

`NotificationCenter.Current` 是窗口浮层的取用点(与 `ApprovalServices.Current` 同一套接缝),组合根在窗口之前创建它、拆除时最后释放。Toast:最新的在最上面、最多 5 条,同 key 命中就合并成一条并计数 `×N`(重复到来会重启计时,已被判退出的条目会被召回);停留时长按等级(4/4/6 秒/常驻,`NotificationCenter.StayOf` 是唯一来源,`null` 即常驻),到时先标 `IsLeaving` 走淡出 + 下滑,`ExitDelay`(180 ms)之后才从集合里移除。常驻的 `Error` 没有停留计时(`StartVisibilityTimer` 直接返回),只能由卡片上的 × 结束:× 就是 `NotificationItemViewModel.DismissCommand`,中心按 key 找到那一条走同一条 `BeginLeave` + 移除。
  - 动画不用 `RenderTransform` 的样式动画(headless 里没有对应动画器,会让 `Window.Show` 抛错):样式只管透明度,位移由 `Notifications/ToastStackPanel` 把“附加属性动画 → `TranslateTransform.Y`”镜像出来,新条目从 -6px 滑入、离开的卡片在 `IsLeaving` 翻转时下滑 6px。计时用 `TimeProvider` 的 `ITimer`(测试注入假时钟),集合与计时只在 UI 线程动,`NotifyAsync` 可从任意线程调用(经 `post` 缝合,默认 `UiThreadDispatcher.Instance.Post`)。
  - 视图 `Views/NotificationOverlay` 在主窗口工作区行顶部居中。浮层与目录面板不带底色,不接收指针;**只有常驻(`Error`)卡片是 `IsHitTestVisible`**,其余是纯展示。常驻卡片头部一枚 ×(`notifications.dismiss`),正文四行被截断时悬停给出全文(`ToolTip.Tip` = 正文)。它挂到窗口后盯着主窗口 `WindowState` 与所有 Forge 窗口的 `IsActive`,只把“最小化或没有 Forge 窗口在前台”写进 `IsBackground`。开关是偏好 `notifications`(默认开,旧 `gitNotifications` 只读兼容、不再写回),设置分区 `notifications`(order 550)只有这一个复选框。
  - **释放**:组合根在 `ConfigureAwait(false)` 之后拆除,`Dispose` 可能落在池线程,所以用 `Interlocked` 幂等、就地停计时器与字典、只在 UI 线程清空绑定的 toast 集合(否则走 `post`),并把 `disposed` 作为排队动作与计时器回调的第一道闸;三条用例钉住池线程释放不清集合、释放前排队的 toast 被丢弃、释放后的通知既不显示也不发桌面。

**通知权限引导(14f)。** 平台把通知关掉时,`SystemNotifier` 的失败原先只有一个 `[notify]` trace:新增 `Notifications/NotificationPermissionGuide.cs` 的 `INotificationPermissionGuide`(状态 + 两个动作)。`NotificationPermissionState` 四个值:`NotApplicable`(平台上没有可用的通知工具)、`Unknown`(平台问不出来,也还没试过)、`Granted`/`Denied`(真发了一条测试通知的结果)。配置分区用的宽面是 `INotificationPermissionSection : INotificationPermissionGuide`(加同步的 `State`、`CanOpenSettings` 与 `SendTestAsync`),不往已调用的冻结接口上加成员。
  - `SystemNotificationPermissionGuide` 的初值按平台定(无工具→`NotApplicable`,否则 `Unknown`),`SendTestAsync` 发一条真通知并用 `ISystemNotifier.TryNotifyAsync` 的返回值把状态落成 `Granted`/`Denied`(volatile 字段,进程内记住)。探测用“真发一条”而不是查权限:未打包程序在受支持的平台上查不到通知权限。
  - `OpenSettingsAsync` 用平台自己的页面(Windows `ms-settings:notifications`、macOS `x-apple.systempreferences:com.apple.preference.notifications`),Linux/`NotApplicable` 返回 `false`;opener 失败或超 5 秒只 trace 并返回 `false`。
  - `ISystemNotifier` 增 `Task<bool> TryNotifyAsync(...)`(是否交给了平台),`NotifyAsync` 委托给它。设置分区 `notification-permission`(order 560):状态文案、“发送测试通知”(运行中禁用并换成进行中文案,结果回填状态)、“打开系统通知设置”(仅 `CanOpenSettings` 时显示)、`notificationPermissionReprompt` 开关;文案键 `notifications.permission.*`。组合根持有单例并暴露成 `AppComposition.NotificationPermissionGuide`,首启向导只调冻结接口。

调用方(每条带稳定去重 key,重复只累加 `×N`):会话侧——回合失败/发送失败、提供商未配置、检查点失败、子 Agent 失败或被停止、会话回复到货(Info,key `session-reply:<会话 id>`)、附件与图片被拒、非 UTF-8、读文件失败与上限、换模型后附件阻塞;Git 侧——步骤提交被拒、fetch/pull/push 与 ship 的结果、状态重读失败、自动评审没能交给会话(key `step-review:<步骤 id>`);环境侧——扩展宿主、MCP、模型列表、`settings.json` 回落、启动或数据库初始化、项目列表、移除会话的收尾重试、终端非零退出、文件保存、LSP、评审存储失败,以及审批卡开始等待用户。Git 侧的结局都不写在分支行上(见「行里不写任何结果」)。等级按"用户是否为它动手"选,不看是不是失败:需要用户处理、否则无从察觉的失败与被拒是 `Error`(常驻:回合/发送失败、步骤提交被拒、文件保存失败、启动或数据库初始化失败);能自行回落或继续的失败是 `Warning`(检查点失败、MCP 服务器失败、模型列表拉取失败、LSP 回退、Git 状态重读失败、审批卡开始等待用户);用户发起的工作按预期完成是 `Success`;只需知道的是 `Info`(会话回复到货)。接线方式:会话级经可空的 `INotifications`(`SessionWorkspaceViewModel` 及其转交的 `ComposerViewModel`、`StepCommitter`、`GitSyncViewModel` 的尾参),服务侧(宿主、MCP、审批、步骤提交)由组合根注入,叶子视图(编辑器、终端、评审控制器、窗口 code-behind)读 `NotificationCenter.Current`。**不接**:生命周期对话框(fork/交接/合并/删除)里当场就能看到的失败、上下文压缩、插话/排队回执、折叠与高亮降级、语言/模型切换、TODO 步骤提交成功——都有常驻内联提示。

### 面板外观

**停靠条与自动隐藏。** 以区域为单位。仅自动隐藏的边栏在其所在窗口边缘显示 32px 停靠条(`AutoHideStrip`,底色 `PanelTitleBarBrush`,内侧 1px 分隔线);停靠状态不显示停靠条,宽度也不占布局,只为自动隐藏区域按边缘计入 `RegionWidthSolver`;两个自动隐藏边栏在同一侧时并排。条上每个 panel 一个竖排标签(文字旋转 90°,从上往下读,Bold),**标签格子宽度 = 条宽 − 内侧分隔线 − 指示条 − 指示条两侧边距**,标签两端的内距与指示条两端的内距**同源**(`AutoHideStrip.LabelInset`)。标签外侧一条 3px 指示条:只有抽屉里正在显示的那个 panel 是 `BrandActionBrush`,其余是 `DockIndicatorIdleBrush`。
  - 点标签 = 把**那一个 panel** 浮进抽屉,不是整个区域——再点同一条收起,点同区域的另一条直接换成它,处于缩小态的面板先还原(`WorkbenchLayout.DrawerPanel` 记的是 panel 不是区域,`RegionPresenter.SoloPanel` 只把那一个排满抽屉)。**抽屉宽度按列给**:预览组用钉住时那一列的宽度(`max(PreviewMinWidth, PreviewWidth)`);**铺满主区**时抽屉扩到主区左缘/右缘,与钉住时那个覆盖矩形同范围。「文件 | 产物」组用侧边区域默认宽(336),预览组只要有停靠标签就把它的列带到文件列左侧(中间 1px 线),抽屉跟着变宽。项目/检视工具组这类单列面板取所在区域那档默认宽度,不跟区域上一次被拖到的宽度。
  - 抽屉宽度只在它打开、或有列加入/离开时量一次,**拖中间的线不改抽屉宽度**:拖动只改预览列宽、文件列拿剩下的——`PanelSplitter` 按自己的 `TrackLength` 夹紧,`WorkbenchLayout.ResizePreviewColumn` 只保底 `PreviewMinWidth`。抽屉里的 panel 不显示缩小按钮(预览列同样不给),但预览的“铺满主区”一直在:在文件抽屉里按它,抽屉扩到主区边缘、预览铺满覆盖区,**而文件列保持自己的宽度**——覆盖区在文件列左缘停住(`RegionPresenter.Covered` 把“覆盖矩形 ∪ 预览列”在文件列那侧剪掉);单独打开预览抽屉时覆盖区就是主区 + 它自己那一列。抽屉贴着停靠条内侧弹出,朝主区那条边有 1px `BorderBrush` 边框且面板正文让出这一列,覆盖在主区上方,点外部或按 Esc 收起。**抽屉只取消它自己盖到的那几条区域线**:分隔条是否重排到区域缝隙上,看它那条 gaps 的 x 是否落在抽屉矩形/覆盖矩形里。底部组没有单独的按钮条:它缩小成标题栏。

**区域置换。** 按住任一 panel 标题栏的空白处横向拖,出现三个落点,放下后两区互换,宽度跟着区域走。自动隐藏中的区域不能拖。按钮条位置、抽屉方向、预览组的“靠主区一侧”都由“角色 + 当前顺序”推导。

**配色。** 取值见 [forge-app-tokens](../Tokens/SPEC.md)「风格与配色」,这里只定分层:窗口画布 `WindowBackgroundBrush`、带页签条的 panel 正文 `CardBackgroundBrush`(主区、预览与检视区的页签组同一色,边栏里的视图根背景透明)、边栏里**不带页签条**的普通 panel(项目 / 常用会话)用 `SidebarBackgroundBrush`、chrome 一色 `PanelTitleBarBrush`、分隔线 `BorderBrush`。只有页签组需要一块给激活标签贴的正文色;普通 panel 没有标签可贴,留侧栏底。层次方向随主题相反(暗色面板比窗口深、侧栏比窗口略亮,浮层卡片靠 1px `BorderBrush` 读出来)。品牌色只出现在识别与交互处,不做大面积底。

**图标:单一来源、单一渲染处。** 图标只来自 Fluent System Icons 的 24px 系列,只内化真正用到的图形:新图标把对应 `_24_regular`/`_24_filled` 的 `<path d>` 抄进 `Resources/Icons.axaml`,仓库里不存 SVG、不引图标包、不整体导入。
  - 图标只在 `Resources/Icons.axaml` 定义,只用 `Workbench/Controls/FluentIcon`(内置 `PathIcon` 的子类,以 `Foreground` 填充几何)渲染;不得出现另一种图标控件(自己拿 `DrawingContext` 描边),也不得在视图里手写 `d`。同一含义的空心态/实心态用同一图标的 Regular/Filled 两个 key。`FluentIcon` 把固定的 24×24 网格等比缩放进盒子并居中(缩放网格而非墨迹外框)。不覆盖内置 `PathIcon` 的主题;它自己画而不用模板(模板让每个图标多出四个参与全局样式匹配的元素)。
  - **尺寸只有两档:** 面板标题栏与面板内工具栏的图标一律 14px(`PanelIconButton` 的尺寸只在主题里写一次,`PanelToolButton` 没有第二档;主操作只换墨色——`IsAccent` 画品牌蓝——不放大),行内微标记(展开箭头、行内删除、标签里的下拉箭头)一律 12px(行尾“+”例外:分支行 14px、项目行 16px)。图标全部取自 FIS,没有一枚自绘(唯一例外是缩放:`panel_bottom` 只有 20 网格版本,按 24/20 放大到 24 网格)。
  - 几处专用图形:铺满窗口 = `arrow_autofit_width`;打开改动文档 = `document_bullet_list_clock`;文件预览路径行的「用系统程序打开」= `desktop_toolbox`;改动文件头的「在编辑器中打开」= `code_block`;输入区附件 = `attach`、会话记录 = `chat_history`、保存为指令 = `comment_note`、定位到消息 = `arrow_up_right`;终端 = `panel_bottom`(filled);返回主窗口 = `window_new_rotate_180`;面板从“只剩标题条”还原 = `arrow_maximize_vertical`(与文件面板“全部展开”同一枚图形),窗口自身最大化/还原仍用 `square_multiple`。运行期按尺寸或状态生成的几何(标签剪影、评审字形、LSP 诊断点)不走这条。取材与许可证见 `src/Forge.App/THIRD_PARTY_NOTICES.md`。边栏里未自行设定换行的 `TextBlock` 单行按字符省略,被截断时由 `TrimmedTextToolTip` 自动挂全文 tooltip。
  - **tip 的字与版式只由 `Views/ToolTipText` 决定。** tip 不是样式作用域:宿主按钮的档位字色规则照样命中 tip 文字,`ToolTip` 自己的 `Foreground` 也治不了。**本地值胜过任何样式**,`ToolTipText.Install()` 在初始化时装一次,对每个 `ToolTip` 的 `Loaded` 给其中每个 `TextBlock` 写本地绑定(`TextPrimaryBrush` + `FontSizeSm`、`MaxLines=0`、`TextTrimming=None`)。**这就是全部契约**:视图只写 `ToolTip.Tip`(一行用字符串,两段用一个 `Panel`),不设字色、字号、宽度或换行;要在指针停留期间改写的调用者用 `ToolTipText.Wrap(...)` 取一个 `TextBlock` 改其 `Text`。守卫:`ToolTipInkTests`(八个宿主档位 × 两个主题只允许一种字色与字号)与 `SpecContractTests.A_view_states_what_a_tip_says_and_never_how_it_looks`(markup 里不得给 `ToolTip.Tip` 的内容写 `Foreground`/`FontSize`/`MaxWidth`/`TextWrapping`/`TextTrimming`/`MaxLines`)。tip 自己有宽度上限(Fluent `MaxWidth` = 320),`Wrap` 返回的块宽 300,写更大的 `MaxWidth` 会被夹到 320;tip 挂在 `TextBlock` 上时 owner 的 `MaxLines=1` 与 `TextTrimming` 会压过去,`Loaded` 那一步统一设回 `0`/`None`,所以全文提示**优先挂在不带文本属性的祖先**上(行 `Border`、面板标签挂 `TabHeaderView`),只有拆不掉的自动提示(`TrimmedTextToolTip`)才靠这一步救回来。

**图标按钮的悬停底色。** `IconButtonHoverBrush` / `IconButtonPressedBrush` 的取值与理由见 `forge-app-tokens`「扩展 token」:图标按钮坐在 chrome 或 panel 正文上。面板标题栏(`PanelIconButton`)、停靠条标签(`AutoHideButton`)、窗口标题行与对话框的 `Button.ghost` / `Button.icon` 都用这两个令牌,不借 `BorderBrush` 当按下底色。带行里的标签(`Button.tab`)例外:它坐在带上,悬停取 `SurfaceHoverBrush`,按下仍取 `IconButtonHoverBrush`。Fluent 内置控件自己的边框不走这两个令牌。

**一种 chrome 底色。** 窗口顶部标题行、每个 panel 的标题栏(含画在上面的标签条)、停靠条、浮出窗口自绘标题条,统一用 `PanelTitleBarBrush`(取值见 `forge-app-tokens`):同一横线上不得再出现第二种灰。页签组的正文是 `CardBackgroundBrush`,激活标签取**页签条自带的那层表面色**贴上去(`PanelChrome` 模板把自己的正文色交给 `PanelTabStrip.Background`;浮出窗口的预览列没有 panel,自己给窗口正文色),**前提是页签组的正文比 chrome 差一档**。守卫:`TabPlateContrastTests.Every_region_paints_its_active_tab_off_the_chrome` 与 `A_preview_tab_in_the_floating_window_fills_with_the_windows_body`。

### 浮动窗口与窗口顶部

**浮动窗口。** 只允许浮出选项卡(任意组的任意选项卡,含 TODO/评审/规格与文件/产物两页);panel 本身不能浮出。
- **浮出单位是一页**:文件页与产物页各自浮进自己的窗口,互不影响(按钮、页签右键「在新窗口打开」与拖出页签三条路径同一个动作)。浮出的页仍留在组的集合里(只标记浮动),停靠回组时仍占原来的页签位。
- **预览组跟着页走**(`FloatingItem.PreviewTabs`):它是这一页旁边的那一列,带它进同一个窗口、回位一起回;同一时刻只有一个窗口能装预览组,先浮出的页拿走它,第二页再浮就只浮自己。
- 两页都浮出时组里没有停靠页,整组离开布局(不留空页签条);图标、pin 与高度快照按组算。
- 文件页给出的是会话相对路径;打开前按活动会话工作目录解析成绝对路径,`open-tabs` 里也存绝对路径,恢复时不依赖当时的活动会话。产物页给出的是绝对路径。
- 一个对象一个 `FloatingPanelWindow`,用同一视图模型重新套数据模板(视图内的滚动等临时状态不保留)。
- 浮动默认尺寸 900×640;带预览列的一页是 757×420(`FloatingFilesWidth = DefaultPreviewWidth + DefaultInspectorWidth + PanelSplitterWidth`),窗口不够宽会把预览列挤到最小宽度。这类窗口的标题行是页码名称 + 组的 `HeaderTools` + 停靠按钮。最小化期间不写回几何(否则存下 -32000 坐标)。
- 带预览列的窗口里,**预览列与页之间那条线就是钉住时用的同一个 `PanelSplitter(Kind=Preview)`,可以拖**:它自己画 1px 线、拖拽写同一份 `WorkbenchLayout.PreviewWidth`,两个宿主不可能对列宽给出两个答案;它排在两列之后、居中于 1px 列,6px 命中带跨在两列上而不把两列撑开(`PreviewOnLeft` 由所在宿主告知:钉住时看顺序,浮动窗口里预览永远在左)。**预览列的页签条自己带一层窗口正文色**(`PanelTabStrip.Background`),激活标签照样贴进去。
- 关停:主窗口确认真正关闭后才置 `IsShuttingDown`(关闭被取消就复位),之后关浮动窗口不回位,浮动项照常进快照。
- 浮出窗口的标题行可拖动窗口、双击最大化/还原:热区是壳的 40 px 标题行,按在工具按钮/停靠按钮/输入框上不拖动;三键里只有最大化与关闭——窗口没有任务栏入口(`ShowInTaskbar=False`),最小化会变成一个回不来的窗口。左侧预览组的选项卡条仍归选项卡手势。最大化沿用 `FloatGeometry.IsMaximized` 持久化。

**独立窗口与窗口级浮层(`Workbench/Controls/WindowShell`)。** 每个独立窗口(含主窗口与浮出面板)、计划面板、命令面板、首次引导与三个弹层,都建在同一个壳上;主题在 `Resources/WindowStyles.axaml`、挂应用级(窗口不再各自 `StyleInclude`):视图只填槽位——`HeaderLeading`、`HeaderTitle`、`HeaderSubtitle`、`HeaderActions`、`Sidebar`、`Body`、`Footer`(外加 `HideBody` 折叠、`BodyBleed` 全出血、`CompactHeader` / `SidebarOnRight` 两个形态开关),颜色、内边距、滚动留白、拖动与窗口三键都由壳给。度量只写在主题里:

| 部位 | 标准 |
|---|---|
| 外框 | 窗口**不画边框**(圆角、阴影与缩放边归 DWM);卡片画全:1px `BorderBrush` + `RadiusMd`(8,与 Win11 窗口圆角同档) + 一枚 `ShadowMd`,边框与阴影都在**裁剪层外** |
| 标题行 | 高 40(窗口与卡片)/32(弹层,`CompactHeader="True"`)、`PanelTitleBarBrush`、下 1px `BorderBrush`、内边距 `14,0,14,0`(左右相等;空槽位不吃间距);标题 `FontSizeMd` SemiBold(弹层 `FontSizeBase`),副标题 `FontSizeSm` 次要色、间距 8 |
| 动作簇 | 盒 30×26(`Button.icon.title-box`;32 px 弹层里是 26×24)、间距 2、图形 15;窗口三键同盒,最小化/最大化 13、关闭 12 |
| 正文 | `CardBackgroundBrush`、内边距 16(`BodyBleed` 时为 0,工作台画布用它);滚动条侧 = 条留 4 + 内容留 12 = 16,出血优先于滚动留白 |
| 边栏 | 宽 `SidebarWidth`(主题默认 280)、`SidebarBackgroundBrush` + 一条 1px 分界(`SidebarOnRight` 决定在哪边)、内边距 `16,12`、滚动同样 4+12 |
| 页脚 | 上 1px `BorderBrush`、内边距 `16,12`、动作行 `StackPanel.footer-actions`(右对齐、间距 8) |

- **标题只出现一次**:壳画标题,正文不得再写一遍。
- **默认可拖动**:每个独立窗口(含对话框与浮出面板)的标题行都是拖动区。卡片不成为窗口,也不拖出宿主:它在宿主窗口里平移(`RenderTransform`)并夹在宿主范围内。窗口走 `WindowCaption.Handle`,双击在 `CanMaximize` 时最大化;`CanMinimize`/`CanMaximize` 为假时对应键不画、双击只移动。
- **对话框**:`SizeToContent=Height` 的窗口宽只有 460/520/560 三档,`MaxHeight` = `WindowShell.DialogMaxHeight`(720),超出由正文滚动;页脚最多一个 `primary`,取消是 `IsCancel`、主操作是 `IsDefault`。
- **卡片**:`Frame="Overlay"`,同一解剖、同一条 1px 边,只多一枚 `ShadowMd`,**不压暗背景**——背后是一层透明命中层,点它关闭(计划/命令面板)或吞掉(引导/队列);标题行不拖动,✕ 执行 `CloseCommand`,`CanClose="False"` 时(引导)没有 ✕。尺寸是调用点的放置决定:计划 ≤1120×760(右栏 320)、命令面板 ≤920×600 且贴顶、引导 560 宽。
- **弹层用 32 px 的标题**:审批队列、PR 检查、PR 评论是 `CompactHeader="True"` 的卡片——标题行 32 px、动作盒 26×24、标题 `FontSizeBase`,其余与窗口一致;审批队列收起时 `HideBody` 让卡片只剩标题行。
- **未上壳的卡片**:只剩 toast 不上壳,但外框与卡片同一标准(`RadiusMd`(8)、1 px `BorderBrush`、一枚 `ShadowMd`);描边与阴影在裁剪层外,裁剪层是同半径的第二层 `Border`(`Border.toast-clip`),贴满左缘的 3 px 等级条只被圆角裁一次。
- **守卫**:`SpecContractTests` 的 `A_window_is_built_on_the_shell`、`A_window_writes_no_chrome_geometry_or_colour`、`A_window_hides_the_system_title_bar`、`A_code_built_window_hides_the_system_title_bar`、`A_content_sized_window_takes_one_of_the_three_widths`、`A_window_footer_button_carries_a_tier`、`A_window_level_card_is_built_on_the_shell`、`No_card_dims_the_workbench`。树上每个 `<Window>` 都在壳上。

**窗口顶部。** `WindowDecorations="BorderOnly"` + `ExtendClientAreaToDecorationsHint="True"` + `ExtendClientAreaTitleBarHeightHint="-1"`:保留系统可缩放边框、去掉系统标题栏,客户区铺到窗口上边缘(不设扩展提示时 Windows 会在顶部留一条系统框高的白带)。标题行由 `WindowShell` 画;窗口自身 `Background` 仍是 `WindowBackgroundBrush`,由应用级 `:is(Window)` 样式给。
  - 标题行 40 px,品牌锁定位(logo + 字标 + 宿主读数 + 自动化入口)进 `HeaderLeading`,应用工具进 `HeaderActions`、壳的三键跟在后面;左侧先是 Forge 图标(会话标题与分支不再重复显示;`ActiveSessionTitle`/`ActiveBranchText` 仍在视图模型上,只是不再绑定);字标右侧是**“● 扩展宿主”读数**——圆点复用 `status-dot` 类,tooltip 用 `Status.HostTooltip`(状态 + 进程 id、失败原因),文字只写“扩展宿主”;它与入口相邻、不进右侧图标簇(各 16 px);右邻是 **“自动化任务”入口**(`automations-open`,`Button.flat`,28px 高;闪电图标 + 文字;徽标 `automations-running` 只计执行中与等待中,0 时隐藏;点击打开设置页“自动化”分区);靠右是一整簇图标按钮(`Spacing=2`,全部 30×26,几何见表):放大镜(命令面板,`AutomationId` 仍叫 `shell-search`)、**终端**(`terminal-open`,`IconTerminal`=`panel_bottom` 20 filled 放大到 24 网格)、设置,然后**间隔竖线**(`window-controls-separator`),最后最小化、最大化、关闭。
  - 提供商状态进设置页 `provider` 分区;插件/工具/命令清单进 `tools` 分区;MCP、审批与工具计数进输入框上条;窗口没有底部应用状态栏。标题行可拖动、双击最大化,与浮出窗口共用 `Workbench/Controls/WindowCaption.cs` 的按下分类(`CaptionPress`:按钮/输入框上的按下不拖动,双击最大化,其余左键按下移动;三连击按移动处理);`MainWindow` 与 `FloatingPanelWindow` 只转调它,`ToggleMaximize` 同路。

### 降级

**降级。** 提供商未配置 / Host 未找到降级为明确的 UI 状态,绝不抛异常或伪造模型调用。审批:只读自动放行,`todo`/`set_title` 工具显式放行(写会话清单/会话自己的标签而非工作区);其余写/执行按 `tools` 分区的档位与本次调用的边界判定——工作区档下工作区内的调用直接放行,命名了域外路径的一次才出卡,被允许后工具才越过边界;全部授权档下无卡(见“审批队列与 Agent 扩展”)。拒绝时轮次卡显示“已拒绝”。
