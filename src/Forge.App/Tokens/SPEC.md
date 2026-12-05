---
id: forge-app-tokens
type: submodule-design
title: Forge.App 配色与令牌
parent: forge-app
---

# Forge.App 配色与令牌

工作台的全部颜色与尺寸令牌:表是唯一权威,`Resources/Tokens.axaml` 是它的实装。

## Rules

- **R1** 颜色与尺寸令牌只在 `Resources/Tokens.axaml` 定义,Light/Dark 键集相同。(manual)
- **R2** 视图、样式与 `.cs` 不写颜色字面量;`Brushes.X` 这类框架兜底不算。(manual)
- **R3** 每个令牌都有消费者,`Tokens.axaml` 里不留没有视图读的键。(manual)

## 风格与配色

这一节的表是 Forge 全部颜色的**唯一权威**,`Resources/Tokens.axaml` 是它的实装:表里一行与文件里一行不一致就是缺陷,不是微调。品牌主色是 Forge Blue `#0069CC`,中性色承担主要面积,品牌色只用于识别与交互。

### 硬规矩

- Light / Dark 两个 `ThemeDictionary` 必须定义**完全相同**的键集(`SolidColorBrush` token、指向 Forge 令牌的 `StaticResource` 别名与 Fluent 系统色 `Color` 键);少一个只在切主题之后才暴露。
- 控件一律经 `{DynamicResource}` 取色;视图与样式里不写十六进制(浮层遮罩也走 `BackdropScrimBrush`)。`{StaticResource}` 只允许用于字体、间距、圆角、阴影这些非颜色令牌。
- 颜色只在 `Tokens.axaml` 定义,`.cs` 里不写十六进制字面量。`.cs` 侧取色一律走 `EditorOptionsApplier.Brush` / `TryFindResource` / `WorkbenchResources.Link` 的字符串键,键名必须真实存在——Avalonia 把缺失键解析成 `UnsetValue` 而不抛异常,写错键的后果是"那块地方透明",构建和测试都不会报。`Brushes.X` 这类框架兜底不算字面量。
- 上述规矩只有三处例外,都是"资源还取不到""第三方调色板"或"不是颜色"的场合,不得再扩大:①`Terminal/TerminalPalette.cs` 的 16 色 ANSI 表与 `Services/MermaidPalette.cs` 的 fallback 是第三方调色板的拷贝,Mermaid 那份必须与它读的 token 同值;②`Terminal/TerminalControl.cs` 的 `Color.Parse` 是视图挂树前的初值,挂树后由 `UpdateTheme` 换成 token(包括 `BrandPrimaryBrush` 驱动的选区底色);③`Services/MermaidSvgColors.cs` 的全透明 `#00000000`:Svg.Skia 的填充没有 `none`,"无色"只能写成这个值。
- 本节的键集一致、十六进制与常量颜色(`Color.FromArgb`/`FromRgb`/`FromUInt32`/`new Color` 全常量实参,含内联阴影)由 `SpecContractTests` 扫描。
- 悬停、选中、聚焦、禁用各有独立 token,不靠同一个颜色加透明度凑档。

### 品牌色

| Token | Light | Dark | 用在哪 |
|---|---|---|---|
| `BrandPrimaryBrush` | `#0069CC` | `#3994BC` | 品牌识别基准色;终端选区与搜索命中的半透明底 |
| `BrandInteractiveBrush` | `#0069CC` | `#3994BC` | 非文本交互:边框、指示线、量规描边(3:1 够用) |
| `BrandActionBrush` | `#0063C1` | `#6FBCDF` | **可读**品牌色:可点文本与图标、品牌实心底、运行中状态、时间轴活动节点、量规常态 |
| `BrandHoverBrush` | `#00549E` | `#8ACBE8` | 品牌实心元素与可读元素的悬停档 |
| `BrandPressedBrush` | `#003A75` | `#57AAD0` | 品牌实心按钮的按下档(比悬停再深一档) |
| `BrandFillBrush` | `#0069CC` | `#297AA0` | `Button.primary` 的底(承载白字) |
| `BrandFillHoverBrush` | `#0063C1` | `#2B7DA3` | 主按钮的悬停底 |
| `BrandFillPressedBrush` | `#00549E` | `#21678A` | 主按钮的按下底 |
| `BrandFillEdgeBrush` | `#002448` | `#16445C` | 主按钮的 1px 深边(对底 2.89 / 2.18) |
| `TextOnBrandFillBrush` | `#FFFFFF` | `#FFFFFF` | 主按钮上的字(5.39 / 4.79) |
| `BrandSoftBrush` | `#A8CBF0` | `#1E3A4C` | 品牌实心元素的禁用底 |
| `OnBrandSoftBrush` | `#0A2540` | `#9FC0D6` | 禁用品牌底上的字(9.22 / 6.22) |
| `BrandTintBrush` | `#EDF4FB` | `#16262E` | 品牌浅底:用户气泡、来源徽标、tab 选中、**可编辑单元格**、表格行按下、拖放浮层底 |
| `BrandTintStrongBrush` | `#E3EFFA` | `#1B3340` | 浅底二档:用户自己设的那个值用的更强浅底(与一档亮色只差 1.05,见下) |
| `BrandTintHoverBrush` | `#E6F1FA` | `#1A2F3B` | `Button.tinted` 的悬停/按下底 |
| `BrandTintBorderBrush` | `#BBD7F2` | `#25414E` | 品牌浅底卡片的描边:比浅底深一档,不用中性灰线 |
| `BrandDisplayBrush` | `#00549E` | `#6FBCDF` | 展示字号的品牌字(首页字标 44px):比 `BrandActionBrush` 深一档,大字号下与 logo 同重(暗色两档同值) |

**品牌蓝同时承担识别与交互,不再有第二种蓝。** `BrandPrimaryBrush` 是识别基准,`BrandInteractiveBrush` 接非文本交互(3:1 够用),`BrandActionBrush` 是可读档;浅色的 `Button.tinted` 与表格状态一律落到 `BrandTint*` / `SurfaceSelected*` 两族浅底上,"这一格能改 / 这一行正在被操作"由浅底的深浅表达,不由第二种色相。Fluent 的 `TableViewRowBackgroundPressed` / `…Selected` / `…SelectedPointerOver` / `…SelectedPressed` 四个键在 `Tokens.axaml` 里**别名**到 `BrandTintBrush` / `SurfaceSelectedBrush` / `SurfaceSelectedStrongBrush`(不抄色值),悬停仍留中性灰——指针扫过还没做选择。

**浅底四档的间距不是一个色阶,不要按色阶去"修"它。** `BrandTintBrush` / `BrandTintStrongBrush` / `SurfaceSelectedBrush` / `SurfaceSelectedStrongBrush` 两两只差 1.01–1.12(暗色 1.05–1.24),这四档是**四个不同的语义**,不是一条四级的明度梯:可编辑格、用户自己的值、选中行、选中+指向,靠位置、字色(`TextSecondaryBrush` 与 `TextPrimaryBrush` 差 2.59)与 1px 线一起读出来。把它们拉开成明显色阶会破坏浅底"安静"的观感,也不在本表的取舍范围内。

**可读档比识别色深一档,这是全表唯一一处。** 纯品牌蓝 `#0069CC` 落在品牌浅底(`BrandTintBrush` 4.86)、二档(`BrandTintStrongBrush` 4.62)、浅底悬停(4.71)、选中(4.67)与行悬停底(4.53)都**刚过** 4.5:1,而真正低于它的是选中+指向(`SurfaceSelectedStrongBrush` 4.33)、计数徽标(`CountBadgeBrush` 4.45)、图标按钮悬停(`IconButtonHoverBrush` 4.21)、新增底(`DiffAddBrush` 4.44)与删除底(`DiffRemoveBrush` 4.41)。所以可读档 `BrandActionBrush` 取更深的 `#0063C1`,在上述浅底上 4.96–5.33:1。**不要改回与 `BrandPrimaryBrush` 同值。** 暗色识别档是 `#3994BC`(白字只有 3.42,不能承字),可读档是 `#6FBCDF`(面板底 8.80、品牌浅底 7.35)。

### 表面色

| Token | Light | Dark | 用在哪 |
|---|---|---|---|
| `WindowBackgroundBrush` | `#FAFAFD` | `#191A1B` | 窗口画布、对话框底 |
| `SidebarBackgroundBrush` | `#FAFAFD` | `#1B1C1E` | 对话框的侧栏列、**边栏里不带页签条的普通 panel 正文**(项目 / 常用会话)、输入条上条与 chip 底、分组卡片与回复卡所借的柔和表面(暗色比窗口亮半档);带页签条的 panel 正文不用它(见下条) |
| `CardBackgroundBrush` | `#FFFFFF` | `#121314` | **带页签条的 panel 正文**(主区、预览与检视区的页签组同一色;边栏里的普通 panel 用 `SidebarBackgroundBrush`)、浮层卡片、编辑区底色(**暗色比窗口深**);激活标签取它作填色,所以它必须与 chrome 差一档 |
| `AssistantCardBrush` | `#FAFAFD` | `#1B1C1E` | 转录区回复卡(`Border.assistant-card`):与 `SidebarBackgroundBrush` 同值,回复卡与分组卡片读作同一种表面 |
| `CardMutedBrush` | `#F0F0F3` | `#202122` | panel 正文上可按的中性卡片(首页灰卡):与 `SurfaceSubtleBrush` 同值 |
| `SurfaceSubtleBrush` | `#F0F0F3` | `#202122` | 静态内嵌:代码块、表格头、分段控件外壳、徽标底(**行内代码不用它**,见 `forge-app-sessions`「行内代码只靠字体与字色」) |
| `PanelBandBrush` | `#ECECEC` | `#242526` | panel 内的横向带(文件面板的 git 区与范围分段行):亮色比 chrome 深、比 panel 正文深;暗色比 chrome 浅(1.04)、比 panel 正文浅(1.21) |
| `SurfaceHoverBrush` | `#EBEBEB` | `#323233` | 行/按钮悬停底 |
| `SurfaceSelectedBrush` | `#E5F0FA` | `#1E2C33` | 选中行、激活标签、开关打开态 |
| `SurfaceSelectedStrongBrush` | `#D9E8FA` | `#24363F` | 选中+悬停 / 选中+按下:选中面被指向时的那一档;也是改动树里 Ctrl/Shift 挑选行(`Border.tree-row-content.picked`)的底 |
| `SurfaceInputBrush` | `#FFFFFF` | `#191A1B` | 表单输入控件底(TextBox、ComboBox、NumericUpDown 的 Fluent 别名) |
| `SurfaceInputDisabledBrush` | `#F0F0F3` | `#15161A` | 禁用输入底 |

**暗色是凹进层次**:`CardBackgroundBrush`(`#121314`)比 `WindowBackgroundBrush`(`#191A1B`)深,边栏 `#1B1C1E` 比窗口略亮——与亮色"卡片比背景亮"的方向相反,所以"卡片亮、背景暗"的假设(投影、1px 线取舍)在暗色下都要重新看一遍。亮色的 chrome(`PanelTitleBarBrush`)与窗口同值 `#FAFAFD`,只靠 1px 线分层:那是刻意的,不要为亮暗对称给亮色硬造 chrome 档。

会话输入框的输入区不用 `SurfaceInputBrush`,而用转录区同一底色 `CardBackgroundBrush`(两主题都与转录区一致),只靠 1px 描边与圆角成形。**不允许**把静态内嵌的凹槽(code block、日志井、输出井、缩略图框)改成 `SurfaceInputBrush`——亮色下 `#FFFFFF` 压在 `#FFFFFF` 上会让凹槽彻底消失,那些位置一律用 `SurfaceSubtleBrush`。

### 文字色

| Token | Light | Dark | 用在哪 |
|---|---|---|---|
| `TextPrimaryBrush` | `#202020` | `#E2E2E2` | 正文、标题 |
| `TextSecondaryBrush` | `#606060` | `#BABBBE` | 标签、未激活标签、次要读数 |
| `TextMutedBrush` | `#63646B` | `#A6A8AB` | 提示、行号、仍然要读的辅助信息 |
| `TextDisabledBrush` | `#BBBBBB` | `#6E6F73` | 不可交互内容 |
| `TextOnBrandBrush` | `#FFFFFF` | `#0A2540` | 品牌底上的文字 |

`TextMutedBrush` 与 `TextDisabledBrush` 不是一档的两个明度:前者仍须满足 AA(`#63646B` 在 `#FFFFFF` 上 5.89:1、悬停底 4.94:1、带底 4.99:1),后者按 WCAG 豁免。`TextMutedBrush` **不是** VS Code 原值 `#8E8E90`——那在白底只有 3.27:1、压在悬停底上 2.74:1,不要调回去。`TextDisabledBrush` 只用在**没有自带 `Opacity` 的禁用样式**上,叠在已经半透明的容器里会变成两层衰减。

### 状态色

| Token | Light | Dark | 用在哪 |
|---|---|---|---|
| `StatusSuccessBrush` | `#2A7028` | `#73C991` | 完成、通过、新增 |
| `StatusWarningBrush` | `#895503` | `#E5BA7D` | 警告、需要留意、已停止 |
| `StatusErrorBrush` | `#AD0707` | `#F48771` | 失败、危险操作、删除 |
| `StatusInfoBrush` | `#0F5FA8` | `#5FB3D9` | 提示、information 级诊断 |
| `AccentWarmBrush` | `#9E6208` | `#D9A65A` | 暖色强调:自动化入口的闪电图标 |

四种状态色彼此独立,不借品牌色表达状态。"已停止"这类中性偏负面的状态用 `StatusWarningBrush`(白底 6.24:1),不用 `AccentWarmBrush`。亮色的成功(`#2A7028`,新增底 5.01)与暖强调(`#9E6208`,白底 4.99)都修到达标,所以暖强调**不再需要装饰位豁免**:它作为图标也满足 AA。`StatusInfoBrush` 取与品牌同色系的 `#0F5FA8`,不引第二套蓝。

### 交互色

| Token | Light | Dark | 用在哪 |
|---|---|---|---|
| `FocusRingBrush` | `#0069CC` | `#6FBCDF` | `:focus-visible` 的环、聚焦中的输入卡轮廓 |
| `SelectionBackgroundBrush` | `#3D0069CC` | `#4D3994BC` | 文本选区:品牌主色 24% / 30% alpha 的浅色透明底,选中文字保持自身颜色 |

**选区标准:一层浅色透明的品牌底色,文字不变色。** `SelectionBackgroundBrush` 是品牌主色(`BrandPrimaryBrush`,亮 `#0069CC` / 暗 `#3994BC`)24%(亮)/ 30%(暗)alpha 的半透明底;**不设选区前景色**(没有 `SelectionForegroundBrush`),选中文字保留块自身的 `Foreground`,正文色、语法色、占位色照原样透出。三处同源:`SelectableTextBlock` 的卡片选区直接用这个 brush;`TextBox` 的选区在 `Tokens.axaml` 里把 Fluent 的 `TextControlSelectionHighlightColor` 指向同一个 brush,所以 composer 输入区、搜索框与对话框输入框一致(`Controls.axaml` 仍不写 `TextBox` 类型选择器,它连模板子控件一起命中);代码编辑器的 `EditorSelectionBrush` 是它的别名,并与库默认的深底白字前景解耦。不透明选区底色(任何主题)一律不用,它会盖住选中内容本身的颜色。

**选区只有一个持有者。** `SelectableCard` 用一个静态字段记住当前持有选区的那张卡(点在别处、另一张卡接管时清空);卡片离开可视树时必须当场放弃持有并丢掉它收集的块引用与标出过的块。静态字段跨标签页持有会把已关闭会话的卡片、块控件与整条转录一直根住,直到用户碰巧按下另一张卡(`SelectableCard.OnDetachedFromVisualTree`)。守卫:`RetentionTests.A_card_that_leaves_the_window_lets_go_of_its_selection`。

### 使用原则

1. 不把高饱和品牌色大面积铺开(主色、面积与用途见本节开头)。
2. 品牌色、交互色、操作色、状态色职责分离;状态用独立语义色(`Success`、`Warning`、`Error`、`Info`)。
3. Light / Dark 保持相同语义 token,允许不同 hex。
4. Hover、Selected、Focus、Disabled 各有独立颜色(见「硬规矩」)。
5. Muted 用于仍需阅读的辅助信息,Disabled 用于不可交互内容。
6. 普通文本对比度满足 WCAG AA(至少 4.5:1),大号文字至少 3:1,重要非文本交互元素尽量满足 3:1。

### Fluent 系统色

内置控件(TextBox、ComboBox、CheckBox、RadioButton、NumericUpDown、弹出层)读 Fluent 自己的颜色键,所以在两个主题字典里同时映射 `SystemAccentColor`、`SystemAccentColorLight1-3`、`SystemAccentColorDark1-3`、`SystemBase*`、`SystemChrome*`、`SystemAlt*`、`RegionColor`、`SystemListLowColor`。

`SystemAccentColor` **必须是当前主题下能承载白字的那一档**:Fluent 用它在选中的复选框里填底、勾画成 `#FFFFFF`。亮色取 `BrandFillBrush`(`#0069CC`,白字 5.39:1);暗色取 `#297AA0`(白字 4.79:1)——暗色品牌可读档 `#6FBCDF` 上的白勾只有 2.11:1,识别档 `#3994BC` 只有 3.42:1,都不能当基准色。

### 扩展 token

规范不描述 1px 分隔线、单一 chrome 底色、diff 浅底、编辑器调色板这类只属于某个 app 的东西。这些保留自有 token,值按上面同一套中性阶派生,免得同屏出现两种灰。

| Token | Light | Dark | 派生依据 |
|---|---|---|---|
| `BorderBrush` | `#E4E5E6` | `#2A2B2C` | 1px 分隔线 |
| `BorderStrongBrush` | `#D8D8D8` | `#3D3E42` | 控件轮廓、列标尺,再深一档 |
| `BorderPressedBrush` | `#C4C5C7` | `#4A4B50` | 描边按钮按下的边框(底色已是悬停灰,线要再深一档) |
| `DividerSubtleBrush` | `#EEEEF1` | `#26272A` | 同一表面内两部分之间的细线(首页字标下的分隔线);面板/区域之间仍用 `BorderBrush` |
| `FieldEdgeBrush` | `#606060` | `#A6A8AB` | 输入框静息态的底边:字段在一条墨线上收口,顶与侧仍是 `BorderBrush` |
| `PanelTitleBarBrush` | `#FAFAFD` | `#212225` | chrome 唯一底色;亮色与窗口同值(只靠 1px 线分层),暗色比面板亮一档 |
| `DockIndicatorIdleBrush` | `#4A8FD8` | `#93CFE8` | 停靠条 3px 指示条的常态——不是抽屉里正在显示的那个 panel;比选中用的 `BrandActionBrush` 浅一档,别处没有第二个蓝 |
| `CountBadgeBrush` | `#E9E9EC` | `#2C2D30` | 计数徽标底,介于表面与分隔线之间 |
| `IconButtonHoverBrush` | `#E3E3E5` | `#323233` | 图标按钮悬停底 |
| `IconButtonPressedBrush` | `#D6D6D6` | `#3D3E42` | 图标按钮按下底;暗色与 `BorderStrongBrush` 同值,亮色比它浅一档(1.02) |
| `BackdropScrimBrush` | `#5A000000` | `#5A000000` | 浮层遮罩 |
| `EditorSelectionBrush` | 同 `SelectionBackgroundBrush` | 同左 | 编辑器也走同一选区标准(别名,不再另存 hex) |
| `EditorSearchResultBrush` | `#59F5C542` | `#59B58B00` | 半透明黄 |
| `DiffAddBrush` | `#E6EBDB` | `#1B2A1C` | `StatusSuccessBrush` 的浅底 |
| `DiffRemoveBrush` | `#F6E4E6` | `#33201F` | `StatusErrorBrush` 的浅底 |
| `DiffHunkBrush` | `#F2F2F4` | `#232326` | 中性收口 |
| `ErrorBubbleBrush` | `#F6E4E6` | `#33201F` | 与 `DiffRemoveBrush` 同值:失败语义同档 |
| `SyntaxKeywordBrush` | `#0B4EA2` | `#569CD6` | 语法调色板是经过打磨的第三方产物,不从品牌阶派生;暗色**不用** 2026 Dark 的 `#79B8F0`——它与数字色同色相(208.2)且只差 1.09,`const` 与 `42` 会读成一蓝两深 |
| `SyntaxStringBrush` | `#0A3069` | `#A5D6FF` | 同上 |
| `SyntaxCommentBrush` | `#5C6570` | `#9BA6B2` | 同上 |
| `SyntaxNumberBrush` | `#0B6B6B` | `#79C0FF` | 同上;亮色取青色(hue 180),与 keyword 的蓝(213)差 33°、与 type 的绿(135)差 45° |
| `SyntaxTypeBrush` | `#0F5A22` | `#7EE787` | 同上 |
| `SyntaxFunctionBrush` | `#6A3BC0` | `#D2A8FF` | 同上 |
| `SyntaxVariableBrush` | `#7A3A00` | `#FFA657` | 同上 |
| `SyntaxPreprocessorBrush` | `#B01A26` | `#FF7B72` | 同上 |

阴影同样是令牌,写在 `Tokens.axaml` 且不分主题:`ShadowSm`(行内小件)、`ShadowMd`(浮层卡片)、`ShadowCard`(panel 内的卡片)、`ShadowPopover`(panel 内弹出的浮层)。视图一律 `{StaticResource Shadow*}` 引用,不写内联 `BoxShadow` 值。

### 每个 token 都有消费者

每个 brush 都有引用点,没有"定义了但没人用"的令牌:`BrandPrimaryBrush` 出现在终端选区与搜索命中的半透明底(按主题取,亮 `#0069CC` / 暗 `#3994BC`),`SurfaceSelectedStrongBrush` 出现在表格的 `…SelectedPointerOver` / `…SelectedPressed` 两个别名与改动树的 `.picked` 行上,`AccentWarmBrush` 出现在自动化入口的闪电图标。新增 token 时必须同时给出消费者,否则不进这张表。

### 消费点

- `:focus-visible` 一律用 `FocusRingBrush`(工作台图标按钮、标签页、会话输入卡)。
- 行与按钮的悬停用 `SurfaceHoverBrush`,选中/激活用 `SurfaceSelectedBrush`,两者不共用。
- 停靠条上只有抽屉里正在显示的那个 panel 的 3px 指示条用 `BrandActionBrush`,其余用 `DockIndicatorIdleBrush`(浅一档)。
- 表格的四个 `TableViewRowBackground*` 键是别名:`Pressed` → `BrandTintBrush`、`Selected` → `SurfaceSelectedBrush`、`SelectedPointerOver` / `SelectedPressed` → `SurfaceSelectedStrongBrush`;`SurfaceSelectedStrongBrush` 就是"选中面被指向"的那一档,别处不复制它的值。
- 会话输入带上条为 `SidebarBackgroundBrush`(与 chrome 同值,读作“输入框的标题带”),输入区为 `CardBackgroundBrush`(与转录区同底)、聚焦轮廓为 `FocusRingBrush`。
- 发送按钮:常态 `BrandActionBrush`,悬停 `BrandHoverBrush`,禁用 `BrandSoftBrush` + `OnBrandSoftBrush`。
- 自动化入口的闪电图标用 `AccentWarmBrush`(亮 4.99 / 暗 8.46,已达标)。
- 可编辑单元格、表格行按下、tab 选中、用户气泡与来源徽标用 `BrandTintBrush`;用户自己设的值用二档 `BrandTintStrongBrush`。

### 控件形态

**按钮。** 界面上只有**一个模板、四种配色、两个标准高度**:档位只由「有没有边框、有没有底色」决定,每一档都必须画齐常态 / 悬停 / 按下 / 禁用四态,状态只换底色、边框与字色——不改高度、不加阴影、不缩放。四档的颜色与状态**只存在于 `Resources/Buttons.axaml` 一个文件里**(一份 `ControlTheme` 一个档),视图只写 class。

*几何(两档,四色共用,两条令牌)*

| 档 | 高 | 内距 | 字号 | 圆角 | 用在哪 |
|---|---|---|---|---|---|
| 大 `ButtonHeightLarge` | 32px | `12,4` | `FontSizeMd`(14) | `ButtonCornerRadius` | 面板、对话框、设置页里的动作 |
| 小 `ButtonHeightSmall` | 28px | `8,2` | `FontSizeBase`(13) | `ButtonCornerRadius` | 卡片内、列表行内、弹层行与标题栏里的动作;28 与面板标题栏、作用域行、git 行同高,按钮与这些 chrome 天然齐平 |

*配色与状态*(`Theme` 名在前,class 只是别名)

| 档位 | 主题 / class | 底色 | 边框 | 字色 | 悬停 | 按下 |
|---|---|---|---|---|---|---|
| 无边框、无底色 | `ForgeFlatButton` / `flat` | 透明 | 无 | `TextSecondaryBrush` | `SurfaceHoverBrush` | `IconButtonHoverBrush` |
| 有边框、有底色(浅色) | `ForgeOutlinedButton` / `ghost`(大) · `outline`(小) | `CardBackgroundBrush` | 1px `BorderBrush`,**四态都不消失** | `TextPrimaryBrush` | `SurfaceHoverBrush`,边框不变 | `IconButtonHoverBrush`,`BorderPressedBrush` |
| 有边框、有底色(主题色) | `ForgeTintedButton` / `tinted` | `BrandTintBrush` | 1px `BrandInteractiveBrush` | `BrandActionBrush` | `BrandTintHoverBrush`,边框不变 | `BrandTintHoverBrush`,边框与字 `BrandActionBrush` |
| 有边框、有底色(主题色) | `ForgePrimaryButton` / `primary` | `BrandFillBrush` | 1px `BrandFillEdgeBrush`(同色更深一档,浅 `#002448` / 深 `#16445C`) | `TextOnBrandFillBrush`(四态不变) | `BrandFillHoverBrush` | `BrandFillPressedBrush` |
| 危险 | `ForgeDangerButton` / 视图类 | `ErrorBubbleBrush` | 1px `StatusErrorBrush` | `StatusErrorBrush` | 实心 `StatusErrorBrush` + `TextOnBrandBrush` | 同悬停 |
| 开关 | `ForgeToggleButton` / `ToggleButton.outline` | 关 = 描边小档;开 = `BrandTintBrush` 底 + `BrandInteractiveBrush` 边 | 同左 | 关 = `TextPrimaryBrush`;开 = `BrandActionBrush` | 关 = 描边档的灰;开 = `BrandTintHoverBrush` | 关 = `BorderPressedBrush`;开 = 边 `BrandActionBrush` |

*规则*

- **选档顺序**:只读、展开/折叠、重置这类不改变状态的安静动作 → `flat`;普通动作用 `ghost`/`outline`(白底灰边,界面里的默认按钮;行内的普通动作按位置取小档 `outline`);品牌强调但不是这一屏的主操作 → `tinted`;一屏只有一个 `primary`,它是这一屏的主操作(决定、发送、保存)。破坏性动作不进 `primary`,用 `flat` 配 `StatusErrorBrush` 字或专用入口。
- **单主按钮**:同一个视图层级(一屏、一个对话框、一张卡片)里最多一个 `primary`;有两个时其中一个必须降档。
- **同一行不混档**:并排在同一行(一个横向容器,或一个 `Grid` 的同一行)的动作按钮取同一档几何——行里同时出现 32px 与 28px,读起来就是按钮一大一小。页级动作(保存、主操作)所在的行取中档;卡片内、行内、弹层行里的动作取小档。一行里既要页级 `primary`/`ghost` 又要有破坏性的安静动作(只有小档的 `flat`)时,**没有第五档可降**:把那一簇安静动作另起一行,不要把两档几何折进同一行。`icon`/`link`/`tab`/`breadcrumb` 有自己的几何,不参与这条。守卫:`SpecContractTests.A_row_of_buttons_is_one_geometry`。
- **为什么按钮有自己的模板**。Fluent 的 `:pointerover`/`:pressed`/`:disabled` 规则挂在它自己的内容层部件名上,会把那个部件的底色、边框**和字色**一起刷成 Fluent 那一套;按 class 补的样式只要漏写一态,那一态就露出 Fluent 的值(品牌档悬停时白字变近黑,旁边的 `FluentIcon` 从部件继承也跟着变黑——图标与文字一半白一半黑报的两张截图就是这么来的)。所以 `Buttons.axaml` 的模板把内容层命名为 `PART_Face`:名字不同,Fluent 那些规则**按构造命不中**,四档的每一态只在各自的 `ControlTheme` 里写一次(`^:pointerover` / `^:pressed` / `^:disabled` 配 `/template/ ContentPresenter#PART_Face`)。守卫:`ButtonTierInkTests.The_button_template_uses_its_own_part_name`、`A_button_state_that_paints_the_face_also_names_its_ink`、`A_disabled_button_names_its_own_fill_and_ink`。行类按钮(`tree-row-hit`、`plan-action`、`instrument-chip`…)不走主题(菜单行已不是按钮,见「弹层一个样」),所以那三条守卫继续对它们生效:悬停/按下改了底色或边框就必须写 `Foreground`,每个 `:disabled` 都必须有对应的 presenter 规则。
- **禁用**:任何档位都是 `Opacity 0.45` + 箭头光标,底色与边框不变——不发明“禁用灰”这一档。四档在自己的 `ControlTheme` 里写 `^:disabled`(只写 45% 与光标);部件是我们的,所以平时不必再抄一遍底色。仍戴 Fluent 模板的 `link` / `tab` 与行类按钮保留 `Button.<档>:disabled /template/ ContentPresenter#PART_ContentPresenter` 的回写,否则淡出的是 Fluent 的灰框。
- **档位字色也管按钮内的标签**:按钮内容是纯字符串时,`ContentPresenter` 会造一个 `TextBlock`,而全局 `TextBlock` 样式照样把它的字色写成 `TextPrimaryBrush`——所以**凡字色不等于正文色的档,都要给子元素声明字色**:`Button.primary TextBlock` → `TextOnBrandFillBrush`、`Button.tinted TextBlock` → `BrandActionBrush`、`Button.flat TextBlock` → `TextSecondaryBrush`(三条都在 `Resources/Buttons.axaml`),`Button.link TextBlock` → `BrandActionBrush`(`Resources/Controls.axaml`)。另外三档的字色就是正文色,不必写。图标不用另写:`PathIcon`/`FluentIcon` 的 `Foreground` 本来就从按钮继承(前提是上一段那三个态的字色写齐了)。
- **焦点**:一律由 Fluent 的 focus adorner 画在按钮外侧,四档都不自己描边、不改边框色。
- **品牌实心按钮的三档色阶**:`BrandFillBrush` → `BrandFillHoverBrush` → `BrandFillPressedBrush`。实心底座不能借灰底表达悬停,所以品牌色阶是唯一需要第三档按下色的地方;浅色档借的是 `SurfaceHoverBrush`/`IconButtonHoverBrush` 两档灰。这一对填充/字色(`BrandFill*` + `TextOnBrandFillBrush`)只给 `Button.primary`,与 `BrandAction*/TextOnBrandBrush` 分开的理由是两种主题无法共用一条规则:浅色主题两者的底同值(`#0069CC` 底 + 白字 5.39:1),深色主题的动作色是亮蓝 `#6FBCDF`,白字压上去只有 2.11:1(先前用近黑字,读起来就是黑字),所以深色把这一档的底压到 `#297AA0`(白字 4.79:1、对面板底 3.88:1)。图标/勾选方块/计数圆牌/composer 发送箭头那些"亮底配深色小图形"的地方继续用 `BrandActionBrush`/`TextOnBrandBrush`。
- **图标按钮**(`Button.icon`):28px 方框(与小档同高,同一行里与文字按钮齐平)、圆角 `RadiusSm`(4,方框小,不用按钮的 5)、无边框无底色、图标 14px(标题栏与工具条),悬停 `IconButtonHoverBrush`、按下 `IconButtonPressedBrush`,禁用同样 45%。带文字的按钮不能借图标按钮的几何。40px 高的自绘窗口标题行例外:那里的图标按钮盒是 30×26(标题行比面板高,盒也跟着宽一档;窗口控制键同盒,只有图形降到 13/12),由 `Button.title-box` 一个类给出——它把 `MinWidth`/`MinHeight` 清 0 再写 `30×26`,因为 `Button.icon` 的 `MinHeight`(28)压过显式 `Height`,`Height="26"` 写多少都会被抬回 28(那排按钮一度就是这样量出的 28);`MainWindow` 与 `SettingsWindow`两处标题行只挂这个类,不再各写一遍宽高。
- **带行（`Border.band`）。** 面板正文里的一条横向 chrome：文件面板的范围行与 git 范围行、产物面板的范围行、问题面板的严重度带，以及改动视图的顶栏。28px 高、`PanelBandBrush` 底、底部 1px `BorderBrush`、左右内距 8px。**行里每一个可点盒子都是 24px 并垂直居中（上下各余 1.5px——带底部那 1px 分隔线占掉 1px 内容高），不靠行去拉满它**：标签 `Button.tab` 固定 24px 高、内距 `8,0`、圆角 `ButtonCornerRadius`，未选中透明，悬停/按下给同样的 1px `BorderBrush` 发丝边（`SurfaceHoverBrush` / `IconButtonHoverBrush` 底），选中是抬起的白药丸（`CardBackgroundBrush` 底 + 1px `BorderBrush` 边 + `ShadowSm` + `BrandActionBrush` 字）——指针下出现的轮廓就是点下去留下的那块；徽标 `Border.count-badge`（18px 胶囊，边框常驻 1px、静息透明）在选中标签里翻成 `BrandTintBrush` 底 + `BrandActionBrush` 数字 + `BrandTintBorderBrush` 描边（白底药丸压在白药丸上等于没有边）。带内的图标按钮挂 `Button.band-icon`（清掉 `Button.icon` 的 28px 下限，写 24×24），开关挂 `ToggleButton.band-toggle`（关 = 普通图标，开 = 与选中标签同一枚药丸——带里“选中”只有一种样子），picker 由 `Border.band Button.change-picker` 收到 24px。**为什么钉死 24**：同一个 `Button.tab` 曾被范围行的 `Grid` 拉满到整行高、被问题面板那条的 `VerticalAlignment=Center` 收成 24px，三条带于是是三种节奏；盒子定死后，行高怎么排都不会再漂。
- **分组卡片（`Resources/GroupedCards.axaml`）。** 按来源或类型分组的列表只有这一种形状，由 `App.axaml` 全局挂载，页面直接用 class，不需要自己的 `StyleInclude`，**不得再写一套近似样式**；设置页的技能页是它的参考用法。四件套缺一不可：
  - 组标题 `TextBlock.group-title` 在卡片的**外面**、左上角，与卡片左边缘对齐；组标题不放进卡片。
 - 一组一张 `Border.group-card`：`GroupCardBrush` 底——它是 `SidebarBackgroundBrush` 的**别名**而不是复制的色值（用户 的决定：分组卡片借侧栏那层柔和表面，卡片靠 1px 描边而不是靠色阶分辨；两套主题都走这个别名，那个表面一旦变卡片跟着变，令牌在 `Tokens.axaml` 两套字典里都有）、1px `BorderBrush`、`RadiusLg` 圆角、`Padding=0`（内边距由行承担）、`ClipToBounds`（首末行不画出圆角）。
  - 卡内一行一个 `Border.group-row`，内距 `12,10`；相邻两行之间一根 `Border.group-divider`（`DividerSubtleBrush`、1px、左右各内缩 12），最后一行不画（元素留着，`IsVisible=false`，模板不必为末行分支）。
  - 行里放什么由页面决定；行级排版类只有这几个：`group-row-title`（`FontSizeMd`、SemiBold、正文色）、`group-row-description`（`FontSizeXs`、最多 3 行、`TextMutedBrush`）、`group-row-path`（`FontSizeXs`、省略号，完整路径放 tooltip；技能页把这串路径包进 `Button.path-link`，路径本身就是打开文件的链接）、`group-row-problem`（`StatusWarningBrush`、换行，冲突或缺失路径）、`group-badge`（+ `.accent`）、`group-row.off`（关闭态的行把标题与说明转次要色，不整卡半透明）。
  - 为什么是共享表而不是每页一份：同一套「标题在外、卡内分行」的排版一旦各写一份，就会出现三种内距、两种分隔线和对不齐的标题；新增分组列表先复用这四件，几何或颜色确实不够时才改这张表，并同步本节。
- **一行里的图标按钮是一个簇。** 并排在同一行(标题行、工具行、面板标题)的图标按钮**同宽、同高**,相邻两个之间**只有一个间距:2px**——不允许在同一簇里混两种盒宽或两种间距,否则同一行会读成两种节奏(原主窗口标题行的 18 / 12 / 2 与 30 / 34 混排就是这么来的)。簇与别的东西(文字、分段开关、勾选框、另一个簇)之间由那个元素自己的 `Margin` 给 8px(`Space2`),不靠改簇内间距腾位置;簇内可以有一条**分隔竖线**把两组按钮分开:宽 1 px、`BorderBrush`(与区域分隔线同色)、竖直居中、高 = 相邻图形 + 2 px(上下各高出 1 px),左右同样只吃这 2 px;它不是按钮,不占盒宽、不响应指针;窗口与面板左右两侧的边距(`12`/`8`/`4`)不属簇内间距,照常保留。适用处:两个自绘窗口标题行(主窗口六枚 30×26 加一条分隔竖线、设置窗口三枚 30×26)、面板标题的工具簇(`PanelIconButton` 20 盒,14px 图形 + 2px 内距)、浮出窗口标题、计划面板标题,以及内容区的工具行(改动工具栏的前/后/换行三枚、diff 文件头的撤销/在编辑器打开/更多三枚)。**同一簇只有一种墨色**:图标按钮的墨色来自 `ForgeIconButton`(正文色),簇里的某一枚不得自写 `Foreground`——主窗口标题行曾把搜索/重载/计划三枚写成 `TextMutedBrush`、终端与设置跟着按钮继承,一行里就出现了两种灰。守卫:`TitleBarIconSpacingTests.The_title_row_is_one_cluster_with_one_box_and_one_gap`(它同时比对工具图标的墨色)。
- **开关也穿一档**。`ToggleButton` 匹配 `Button` 的选择器,所以开关不另立一档:穿 `outline` 得到小档的底与边,「开」的样子是这套界面里已经有的「这就是选中」表面(`BrandTintBrush` 底 + `BrandActionBrush` 边 + 正文色字,与问题卡的选中卡片同一对颜色),快照自动用 `BrandTintHoverBrush`。每个状态都要在 `Resources/Buttons.axaml` 的 `ForgeToggleButton` 里写齐(`^:unchecked` / `^:checked` × 常态/悬停/按下)——关态的 presenter 底色必须自己写,否则露出 Fluent 的 `#33000000`;**`BorderThickness=1` 写在主题根上**(各状态只换底与边色):`TemplatedControl` 的默认框宽是 `0`,`ForgeToggleButton` 又顶掉了 Fluent 那份 theme,不写它就把边框色写齐了也画不出一根边(技能页的集合 chip 就是这么一直没有描边的)。**开关只能挂 `outline`**:`ToggleButton` 也匹配 `Button.*` 选择器,挂 `ghost`/`icon` 会拿到 Button 主题、丢掉 `:checked`,开关看起来永远一样。守卫:`ButtonTierInkTests.A_toggle_never_wears_a_button_only_tier`。界面上不留没挂档位的 Button/ToggleButton,守卫:`ButtonTierInkTests.Every_button_in_a_view_carries_a_class`。
- **不属这四档**:标签(`Button.tab`)、文本链接(`Button.link`)、面包屑(`Button.breadcrumb`)、chip 档(composer 的模型选择)、图标按钮(`ForgeIconButton`)、画布上的评审钉子(`Button.reviewIcon` 26×26、`Button.reviewMarker` 9×9,尺寸由代码行高决定)与行类/菜单类按钮各有自己的几何与状态,不得冒充四档按钮,也不因为长得像按钮就套 32px。**画布上的那两枚还要显式清零 `MinWidth`/`MinHeight`**(Fluent 的 Button 自带最小高,只写 `Width`/`Height` 会被它顶掉——钉子的 26 因此长期没有生效),这是与 `Button.title-box` 同一条陷阱。composer 的 chip 与工具条里的图标按钮另共用一档自己的浅色无边框底色(见「输入区」)。
- **实装位置**:四档与开关在 `Resources/Buttons.axaml`(模板 + 四配色 + 两个高度 + 危险态 + class 别名),`Resources/Controls.axaml` 只留不走主题的 `link` / `tab`;颜色只引 `Tokens.axaml` 的语义令牌,视图里不写十六进制。配色与几何是两个独立的轴,**几何按位置取、配色按角色取**:面板、对话框、设置页里的动作是中档,卡片内、列表行内、弹层行与标题栏里的动作是小档。实装里**配色与高度是两个轴**:`ForgeFlatButton` / `ForgeOutlinedButton` / `ForgeTintedButton` / `ForgePrimaryButton` 只写颜色与四态,`Forge*Large` / `Forge*Small` 两个尺寸叶子只写 `MinHeight` + `Padding` + `FontSize`;class 别名把今天用到的五个组合钉住(`ghost` = outlined 大、`outline` = outlined 小)。视图不再写 `Padding` / `FontSize` / `Height`。守卫:`ButtonTierInkTests.Every_button_in_a_view_carries_a_class`(XAML 里每个 Button/ToggleButton 都必须挂档)、`FormControlGeometryTests.A_button_has_two_geometries_and_four_palettes`。
- **代码手搭的弹窗也走这四档**:确认、单行输入、选项、列表选择、通知、工作区交接与分叉、安装确认、二次启动提示这些在代码里拼的窗口统一经 `Views/DialogFrame` 建窗——窗口内容是一个 `WindowShell`(见「独立窗口与浮层」),按钮取 `DialogFrame.Cancel`(`ghost`)与 `DialogFrame.Action`(`primary`),页脚行取 `DialogFrame.Row`(`footer-actions`);一个弹窗只有一个 `primary`,其余动词与取消同为 `ghost`。界面上不留没挂档位的 Fluent 默认按钮。
- **样式表的顺序就是优先级**:Avalonia 不做选择器权重比较,同属性由**后声明**的规则覆盖,所以一个类的默认几何块必须写在所有修饰规则之后(照这个规矩,`Button.icon` 的圆角写在共用的基础几何块之后才生效)。
**输入控件是一个体系,不是四个控件。** 一个字段 = **四个元素**(`frame` 底色 + 顶/侧 `1px` + 圆角 3;`content` 内距 + 文字/占位 + `InnerLeftContent`/`InnerRightContent` 钩子;`trailing` 下拉折角或数字步进;`edge` 独立的底边填色带)× **四个形态** × **六个状态**。一个 `Border` 只有一根 `BorderBrush`,逐边异色必须靠第二个元素——这是 `FieldStyles.axaml` 三份 `ControlTheme` 存在的全部理由,也是这套外观不可简化成"改 Fluent 的键"的原因。

- **四个形态**:字段(`TextBox`)、长文本(`TextBox.multiline`)、选择(`ComboBox`)、数字(`NumericUpDown`)。**尺寸只有一档**:高 28(`TextControlThemeMinHeight` / `ComboBoxMinHeight`)、圆角 3(`ControlCornerRadius`)、字号 13(`ControlContentThemeFontSize`)、内距 `10,4` / `12,4,0,4`(下拉尾端让出折角)/ `8,10`(多行)、框厚 `FieldFrameThickness` = `1,1,1,0`、底边 `FieldEdgeCornerRadius` = `0,0,3,3`(填色带 `Height` 1、激活 2、左右各内缩 1px——单边描边两端是方的,而 1–2px 高的形状承载不了 3px 半径、绘制会按高度压缩,所以它向内缩一个像素并按半径收口)。底 `SurfaceInputBrush`、字 `TextPrimaryBrush`、占位 `TextMutedBrush`。
- **多行框只有两档**:`.multiline`(最小高 64、内距 `8,10`、`AcceptsReturn`、`TextWrapping=Wrap`、内容顶对齐)与 `.multiline.tall`(最小 120、最大 240)。类带上开行与换行,**因为"这是个 textarea"不是两个数字**;比 240 更高的一次性编辑器在类之上再写 `Height`。整行只有一个单元格的封顶(`MaxHeight`)留在调用点上。
- **高度是字段自己的,不是所在行的**。四个形态都钉 `VerticalAlignment=Center`,因为 `MinHeight` 只是下限:默认的 `Stretch` 会让字段去填 `Grid` 行的高度,于是一行里出现 32px 按钮时,28px 的输入就跟着长成 32px——模型目录的地址框和默认上下文窗口那两个框就是这么变高的,而视图里每个属性都合法。这条由 `FormControlGeometryTests.A_field_is_28_high_even_beside_a_taller_sibling` 钉住(拿掉定高断言就从 28 变 32)。**推论:一行里既有字段又有行内动作时,那个按钮取 28px 的小档(`outline` / `tinted` / `flat`),让整行本来就是 28**;`primary` 与 `ghost` 是 32px 的大档,属于页面级动作,不和字段凑一行(页面级动作与字段同排时,字段保持 28 居中,不动按钮的档次——按钮一行一档由 `A_row_of_buttons_is_one_geometry` 另行钉住)。
- **宽度是角色的默认值,不是调用点的数字**:数字框 `MinWidth` 120、选择框 170,两者都靠左;字段本身不设(跟列 `Stretch`)。**行宽、`MinWidth`、`Margin`、`HorizontalAlignment` 是所在行的布局决定**(路径字段宽过端口字段),仍留在调用点。
- **数字一律是这一个控件、箭头不关**:任何要输入数字的地方都用 `NumericUpDown` 并保留步进箭头(有箭头才一眼看出是数字框)。`FormatString` 默认 `0`(47 个数字框里 43 个是整数),价格那 4 处写 `0.######`;`Increment` 是 Avalonia 的默认 1,不再写出来。范围仍由 `Minimum`/`Maximum` 表达,`Value=null` 表示空;**空字段上的箭头什么也不做**(控件原生会把空值步进到自己的 `Maximum`,按一下 ▼ 就得到 79228162514264337593543950335)。**它只进数字**:数字、当前区域的小数分隔符、范围含负数时的前导负号,其余字符在键入、粘贴、拖放每条路径上都进不去——实装只有 `Views/NumberField.cs` 一处,`App.Initialize` 里装一次,对所有 `NumericUpDown` 的内层文本框生效;末尾的小数点这类"还没打完"的状态照常放行。
- **表格里的数字格是 `.cell-field`**:`MinWidth 0` + `Stretch` + 内距 `6,4`,压掉 Fluent 的 130px 下限;静息态是文本,点一下(或聚焦后回车/F2)才在该格里建出控件,失焦、回车、Esc 或**用户自己滚动**时收回(只认 offset 移动、而表格尺寸没跟着动的那一次:`ScrollChanged` 里 extent 或 viewport 同时变了就不算滚动);打开输入框会让所在行变高、非法格的红框也会让行厚 1px,表格把这一下变成它自己的 offset 调整——把这种 offset 移动当滚动,输入框会刚开就自己关掉并撤掉引起它的那次增高,之后每次点击都重复同一次开关(headless 回归 `ModelMetadataWindowTests.A_field_opened_at_the_bottom_of_a_long_table_stays_open` / `An_invalid_number_keeps_the_field_it_was_typed_into` 钉住这一条)——一屏近百个常驻输入框正是模型元数据表 275–390 ms 的打开成本(见模型元数据段)。
- **四个具名的"不是字段"变体**,各有唯一理由:`.row-input`(TODO 新增行:行本身就是框;它占满所在行的 24px 带并把内容垂直居中——`VerticalContentAlignment` 留在默认值时那一行字贴在带顶,而旁边的 24px 图标按钮把字形居中,输入框和图标就错开约 2px,这正是它曾经的样子)、`.composer-input`(会话输入条:无框、最小 44、最大 180、正文级大输入区)、`.output-well`(只读日志井:为可选中复制才用 `TextBox`,无框无底边、字号 `FontSizeXs`;**它自己不带高度**,封顶与滚动条属于外面那层 `ScrollViewer`——`MaxHeight` 写在井上会先把它截住,外面那层就再也滚不动,日志只剩下第一屏)、`.cell-field`(表格格)。**类只带"长什么样";位置与宽度留在调用点。** 调色板查询框与各选择器的检索框**不是**这些变体:它们是普通字段,只是用 `InnerLeftContent` 装了个放大镜。
- **六个状态**(声明顺序即优先级,Avalonia 不比较选择器权重,后声明者赢,顺序固定 `静息 → 悬停 → 激活 → 禁用 → 非法`):

  | 状态 | 触发 | 框线 | 底边 | 底色 | 字色 |
  |---|---|---|---|---|---|
  | 静息 | — | `BorderBrush` | `FieldEdgeBrush` 1px | `SurfaceInputBrush` | `TextPrimaryBrush` |
  | 悬停 | `:pointerover` | `TextControlBorderBrushPointerOver` | 不变 | 不变 | 不变 |
  | 激活 | `:focus` / `:focus-within` | `BorderBrush` | `TextControlBorderBrushFocused` **2px** | 不变 | 不变 |
  | 禁用 | `:disabled` | `TextControlBorderBrushDisabled` | 同色 1px | `SurfaceInputDisabledBrush` | `TextDisabledBrush` |

  下拉框的禁用态读的是它自己那套 Fluent 键名(`ComboBoxBackgroundDisabled` / `ComboBoxForegroundDisabled` / `ComboBoxDropDownGlyphForegroundDisabled`),但同样别名到这两个令牌——四个形态的禁用外观因此是同一种灰,不是「文本框跟着主题、下拉框跟着 Fluent」。
  | 非法 | `.invalid` | `StatusErrorBrush` 四边 | `StatusErrorBrush` | 不变 | 不变 |
  | 只读 | `IsReadOnly` | 与静息完全一致 | 同左 | 同左 | 同左 |

  **尺寸不是状态**:六个状态换的是线与底,高度恒为 28(`.multiline` 64 起、`.multiline.tall` 120 起)——状态与所在行都不改它。

  **激活语言四态统一**:下拉框不再借 Fluent 的整圈 1px 品牌环(那个 `HighlightBackground` 元素与 `ComboBoxBackgroundBorderBrushFocused` 已随之删除),它的激活就是另三个形态的那条 2px 底边。**错误只有 `.invalid` 一条路**:`:error` 伪类需要 `DataValidationErrors` 的数据源,而全仓没有 `INotifyDataErrorInfo`——永不命中的规则不是状态,是债,已删。
- **作用域是应用级**(`App.axaml`)。这张表只有 `TextBox`/`ComboBox`/`ButtonSpinner` 三个控件类型选择器、没有任何转录行会穿的类选择器,所以全局化让这三类控件各多一次匹配、换掉一个真实的失效模式:视图忘了 include 就在 Fluent 原生文本框上跑,而且没人发现(调色板、计划面板与 TODO 队列都曾如此;`tools/Forge.Bench` 的 `scoped-sheets` 守卫只查类选择器,不受影响)。**唯一的例外是代码编辑器的查找/替换框**(`TextBox#PART_searchTextBox` / `#PART_replaceTextBox`):`AvaloniaEdit` 自己按 `SearchPanelFontSize` 定尺寸并塞在一行工具条里,28px 下限与 2px 底边只会裁字,所以它们显式拿回框架自己的主题。
- **三条硬约束**,第一条由 `tests/Forge.App.Tests/SpecContractTests.cs` 的 `A_view_writes_no_field_geometry_or_colour` 扫描全部 `.axaml` 守住:①视图里不得出现字段的几何与颜色(`Height`/`MinHeight`/`MaxHeight`/`Padding`/`CornerRadius`/`BorderThickness`/`FontSize`/`FontFamily`/`Background`/`Foreground`/`BorderBrush`/`CaretBrush`/`SelectionBrush`/`VerticalContentAlignment`),除非该控件带上面某个具名变体;②数字只有 `NumericUpDown` 一条路;③形状只有四个、变体只有四个、状态只有六个——新增第五种外观必须改本节并写明理由。
- **整数是对数值框的约束,不是控件的开关**。Fluent 的 `NumericUpDown` 没有"只许整数"这一档:它的 `FormatString` 只管**显示**,所以键入 `85.7` 会画出 `86` 而值仍是 `85.7`——屏幕与落盘各说各话,这是数字框唯一不能犯的错。所以**凡是整数语义的字段,视图模型的 setter 一律过 `ViewModels/IntegerField.Of`**(`decimal.Round` 半程远离零,与 `FormatString="0"` 同一套舍入),现用 6 处:压缩设置的触发线/保留轮次/应急线、自动化的间期/分钟、提供商的最大输出。**MCP 超时不是整数**(秒可以有小数,`FormatString="0.###"`),不过这个函数。
- **范围之上只剩跨字段规则**。控件管得住自己的 `Minimum`/`Maximum` 与空值,管不住"应急线必须高于触发线"这类关系,那是视图模型的:`ProvidersSettingsView` 的压缩块保留 `.invalid` 与逐条错误文案,而提供商最大输出与 MCP 超时那两个字段的范围完全由控件表达,因此它们的错误态、错误文案与随之而来的 `HasXError` 属性一并删除——不是被藏起来,是它们不再可能成立。

**表单文字(标签与输入的字号)。** 字号只有两级,分组标题与字段标签各占一级,标签不靠加粗或加号来分层:

| 用处 | 类 / 键 | 字号 | 字重 | 字色 |
|---|---|---|---|---|
| 分组标题(设置分区、对话框标题) | `TextBlock.h2` | `FontSizeMd`(14) | Bold | `TextPrimaryBrush` |
| 字段标签(输入框、下拉、数值框上方的名字) | `TextBlock.label` | `FontSizeBase`(13) | Normal | `TextSecondaryBrush` |
| 输入框里的文字 | `ControlContentThemeFontSize` | 13 | Normal | `TextControlForeground`(= `TextPrimaryBrush`) |
| 占位符 | Fluent `PlaceholderForeground` | 13 | Normal | `TextControlPlaceholderForeground`(= `TextMutedBrush`) |
| 字段下面的说明/错误提示 | `TextBlock.caption` | `FontSizeXs`(11) | Normal | `TextMutedBrush`(错误时 `StatusErrorBrush`) |
| 等宽值(路径、模型名) | `.mono` | `FontSizeCode`(13) | Normal | 随所处位置 |

- **标签与输入同号**:13 对 13,层级由「次要色 vs 主色」和位置(字段正上方)表达;把标签做成 14 粗体会让每个字段看起来像一个小标题。
- **单行**:标签 `TextWrapping=NoWrap` + 省略号,不换行、不把字段挤下去;标签与字段之间 4px(Fluent 的表头间距),同一组字段之间 8–12px。
- **随字号偏好缩放**:标签、输入、说明都经资源键(`FontSizeBase`/`FontSizeXs`/`ControlContentThemeFontSize`),不写死像素;用户调大界面字号时三者按同一比例长大。
- **分组标题 ≠ 字段标签**:一屏里只在真正的分组上用 `h2`,字段名一律 `label`;两者都不加下划线、不加底色。标题只有这一个类:设置分区、子窗口与设置页里的分组一律 `TextBlock.h2`,不存在第二个标题类,字段名也不靠加粗冒充标题。

实装只有一处:`Tokens.axaml` 的每个主题字典里用 `<StaticResource>` 别名把 `TextControlBorderBrush` / `...PointerOver` / `...Focused` / `...Disabled`、`TextControlBackground` / `...PointerOver` / `...Focused` / `...Disabled`、`TextControlForeground` / `...PointerOver` / `...Focused` / `...Disabled`、`TextControlPlaceholderForeground`(含两个同前缀的悬停/激活键)、`ComboBoxBorderBrush` / `...PointerOver` / `...Pressed` / `...Disabled`、`ComboBoxBackground` / `...PointerOver` / `ComboBoxForeground` / `...Focused` / `ComboBoxPlaceholderForeground` / `ComboBoxDropDownGlyphForeground` / `...Focused`与 `SystemControlErrorTextForegroundBrush` 指到上表的令牌,别名不复制颜色,所以输入框与它旁边的分隔线、按钮永远不会漂开。`ButtonPadding` 仍归 Fluent(清除按钮由它定尺寸)。
**自定义控件的属性一律用源生成器声明。** 自绘控件(`PanelChrome`、`TabHeaderView`、`TimelineGutter`、`TerminalControl` 等)的属性写成 `[GeneratedStyledProperty] public partial T Name { get; set; }`,由 Avalonia 12.2 的生成器补出 `NameProperty` 与 `GetValue`/`SetValue` 存取器——静态字段名不变,所以 `NameProperty.Changed.AddClassHandler(...)`、`AffectsRender<T>(NameProperty)` 与 XAML 绑定都不用改。手写 `AvaloniaProperty.Register` + 属性体只保留生成器表达不了的三种:注册带 `DefaultValue` 的(`MarkdownCommentBody.Markdown`、`ToolCardPanel.Columns`、`MenuRow.IsAvailable`)、`private set` 的(`TimelineGutter.ShowNode`/`ShowTopLine`/`ShowBottomLine`,生成器会报 AVP2101 说非公开 setter 只是 CLR 限制)、以及 attached property(`FluentIcon` 等 8 处,形状是静态 Get/Set)。**不要**为了一致性把前两种硬改成生成器:前者要把默认值搬进属性特性、后者要换成 `GeneratedDirectProperty` 才成立,两者都是行为改动。

- **tooltip 挂在控件上,不跟指针。** Fluent 的默认是 `Placement=Pointer` + 20px 下偏移:tip 锚在指针那一个点上,靠近窗口左右边缘时位置器只能把它推开去装下,推开后的 tip 可以离指针一整个 tip 宽——读者找不到它在解释什么。`Views/ToolTipPlacement` 在应用初始化时装一次,对所有 `ToolTipOpening` 改写成自定义放置,并自己选边(位置器只保留滑动与缩放,翻转会推翻这个选择):**放得下就挂在控件正下方、水平居中、间距 6px**(tip 向左向右等分长出);下方放不下就挂到**控件正上方,同样居中**;上下都放不下(tip 比两头剩余高度都高)时才离开纵轴,从**控件侧边长出**——右侧空间不小于左侧时贴控件右缘向右长,否则贴左缘向左长,两个侧边情形都**竖直居中**在控件上。所以换边只改变 tip 相对窗口的位置,不改变它与控件(也就是指针所在处)的距离。唯一例外是编辑器的悬停提示(`FileDocumentView.Lsp` 用 `ToolTipPlacement.FollowPointer` 显式声明):它回答的是指针下那个词,必须继续跟着指针。
- **弹层一个样。** 所有 flyout 菜单用同一张卡片:底 `CardBackgroundBrush`、1px `BorderBrush`、圆角 `ButtonCornerRadius`、内距 4。框架菜单的内距由 `FlyoutBorderThemePadding` 给(两个 presenter 的模板都用它撑开卡片根 Border,`MenuFlyoutPresenter` **不消费自己的 `Padding`**,只写后者会让卡片内距停在 0、行贴着边框),手绘卡片由样式表给;两种路径同一个数。**卡片与行只由 `Resources/MenuStyles.axaml` 画**:视图不得给 `FlyoutPresenter`/`MenuFlyoutPresenter`/`ContextMenu` 设背景、边框、圆角、阴影或内距,也不得用 `FlyoutPresenterClasses` 先抹平 presenter 再自绘;该表在 `App.axaml` 里**排在最后**:等优先级的样式按表序解析,而弹层内容是打开它的按钮的逻辑子节点,`Button.tinted TextBlock` 这类按钮档字色规则否则会把菜单文字染成按钮的颜色(git dock 的截图就是这个)。tooltip 不是菜单,仍是同一张卡片(`FontSizeSm`、`TextPrimaryBrush`)。**菜单行只有两种**:命令、层级、勾选开关、快捷键与右键菜单用框架 `MenuItem`;需要搜索框、分组、两行条目、行内动作按钮,或列表上千行时用 `MenuRow`(装饰器,自带 Click/Command/键盘/自动化 Invoke 与 `:pressed`;每行 ≈0.04 ms vs 带模板的按钮 ≈0.3 ms,见「输入条的三个选择器与弹出性能」)。**不得用 `Button` 当菜单行。** 行几何 `MenuRowMinHeight` 28 / `MenuRowPadding` `8,3` / 圆角 `RadiusSm`、行间无空隙;悬停 `SurfaceHoverBrush`、按下 `IconButtonHoverBrush`;单选菜单的当前项叠 `SurfaceSelectedBrush` 并在 18px 勾选列画 12px `BrandActionBrush` 勾号,多选开关只画勾号不铺底。**模型弹层的模型行是例外**:它的选中由行首那条 2px 标带表达(见下一节),不画勾号、也不留勾选列。**禁用有两种,但都不能点。** 真正不可用的行用 `IsEnabled=false`:完全不被命中,没有悬停,字取 `TextDisabledBrush`。**还要解释自己为什么不能用的行**(git dock 的出货动作,每行下面写着原因)用 `IsAvailable=false`:仍然命中——悬停底照出、tooltip 照给——但 `MenuRow.Activate` 在入口就拒绝,命令不执行、`Click` 不触发,字同样取禁用色(伪类 `:unavailable`)。菜单里没有第三种"看着禁用却能点"的形态。行内文字用 `TextBlock.menu-label`,备注与尾随读数用 `menu-hint`(`FontSizeSm`、`TextMutedBrush`、最多两行)。**一条文字左沿** `12 + 18 × 图标列数`,同一菜单内所有行同列数(不需要图标的菜单一列都不留)。**分组标题不是可折叠的组**:标题是 `menu-group`(`FontSizeBase`、Bold、`TextPrimaryBrush`、内距 `8,6,8,2`、不加字距),不可点;可折叠的组本身就是一枚普通行(名称 + 计数 + 箭头 + 悬停底),上一层带灰时另加 `menu-band`(带灰 `SurfaceHoverBrush`、底部 1px 间距、悬停越过带灰到 `IconButtonHoverBrush`);行的底色由宿主(包着它们的那一层)画时另加 `menu-plain`——它们自己的底色在平常/悬停/按下三态都是透明，否则两个点击半会盖掉宿主那个圆角的悬停底;行只是一枚图标的行内动作(模型行右端的钉住与复制)另加 `menu-icon-action`—— 24×24 盒、RadiusSm、悬停 `IconButtonHoverBrush`、按下 `IconButtonPressedBrush`，就是主窗口图标按钮那两档灰；组内的下一级名字用 `menu-subgroup`(`FontSizeXs`、`TextSecondaryBrush`),卡片级说明与空态用 `menu-note`(`FontSizeXs`、`TextMutedBrush`)。**滚动只有一档,且不留冗余。** 菜单体一律 `ScrollViewer.menu-body`:高度 `MenuMaxHeight`(360;与固定下半区共享卡片的菜单用 `MenuMaxHeightCompact` 220)并与窗口剩余高度取小,横向滚动一律禁用,**右侧不预留任何滚动条空间**——滚动条是浮层,只在滚动时出现,预留一列会让每个短菜单右边空一条。只有行右端是成组的可点内容(模型行的钉住按钮、会话记录的定位/保存)时,菜单体再加 `menu-gutter`,把那一条让给滚动条,免得浮层盖住按钮。**行铺满菜单宽**(`menu-row` 的 `Stretch`):不写则短标签右侧的空白既不高亮也点不到。**面板不是菜单,但同一张卡片。** 读数面板(用量、额度)与选择器面板(模型、编排)用卡片 4 + 内容自带 8 = **12** 的内距:它们只是失去自绘卡片的权利,不跟着行几何走。子菜单弹层是 `MenuItem` 模板里的 Border,圆角是模板值(3),样式改不动,所以二级菜单的圆角保持 3——一级卡片才是 5。窗口的 popup 画在窗口自己的 overlay 层(`Win32PlatformOptions.OverlayPopups`,换来模型选择器首开不再是“一个 HWND + 一份渲染目标”),所以弹层**不可能超出窗口**:比窗口高的弹层必须把可滚动部分按剩余高度夹住,否则短窗口会把它切掉——新建工作区对话框的“基于分支”在 `Flyout.Opening` 时把分支列表夹到窗口剩下(或上方)的空间,列表自己滚动。窗口内的非原生浮层(`PickerPopup`、palette)同样画在这一层,一样越不出窗口,只有真窗口(`FloatingPanelWindow`)与原生 `Popup` 能。**Avalonia 没有按弹层选 overlay / 原生的开关**,所以这是个全局取舍的裁决是保持 overlay(不为某个下拉切掉全局的弹层开销),要让下拉飘出窗口就得切到原生弹层,并同时删掉上面那段 clamp 与强制选边。
