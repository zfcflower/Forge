---
id: forge-app-localization
type: submodule-design
title: 本地化:构建期生成的稠密表
parent: forge-app
---

# 本地化:构建期生成的稠密表

所有用户可见文案来自构建期生成的稠密表:一个语言一个 resx,编译成 `string[]`,运行期按整数 id 取。**新增一种语言 =
新建一个语言文件**,不改 C#。

## Rules

- **R1** 用户可见文案只来自字符串表:`src/Forge.App` 的 C# 字面量与 XAML 文本不含 CJK。
- **R2** 中性语言 `en.resx` 是 key 全集的唯一事实源,其文案不含 CJK。
- **R3** 每个 key 都被显示它的代码或 XAML 绑定点名。
- **R4** key 只经生成的常量或访问器交给表,调用点不写字符串字面量。
- **R5** 表在构建期生成、运行期不注册;resx 不编进 `EmbeddedResource`,产物不含 `.resources`。

## 数据文件与目录

```
src/Forge.App/Localization/en.resx        中性语言:key 全集的唯一事实源
src/Forge.App/Localization/<tag>.resx     其他语言;文件基名即 BCP-47 标签
```

- 标准 resx,`<data name="key" feature="<功能>">`。`feature` 决定生成的类名(`diff` → `DiffStrings`),同一语言文件里
  可以有任意多个功能。
- `<value>` 是文案;`<comment>` 写给译者(占位符含义、显示位置),迁移时没有现成说明的留空。
- 保留键描述语言自己,**不带** `feature`,不进 key 表:

| key | 含义 | 缺省 |
|---|---|---|
| `language.endonym` | 语言自称,设置页显示,不随界面语言变化 | 必填 |
| `language.fallback` | 本语言缺翻译时先退到哪种标签 | `en` |
| `language.plural` | 复数规则 id,见「复数」 | 必填 |
| `language.complete` | `true` = 缺任何 key 都是编译错误 | `false` |
| `format.number.group` / `format.number.decimal` | 千分位与小数分隔符 | `,` / `.` |
| `format.time.clock` / `format.time.shortStamp` | 钟点与月日时分模式 | `HH:mm:ss` / `MM-dd HH:mm` |

- resx 只作为 `AdditionalFiles` 喂给生成器,不得编进 `EmbeddedResource`;产物里没有任何 `.resources`
  (由 `SpecContractTests` 的 `The_app_ships_no_resource_payload` 拦)。
- 时间模式只允许数字类说明符(`d M H h m s f F y`;`MM`/`dd` 至多两位,更长的 `M`/`d` 是月份或星期名),因为运行期把它
  直接交给 `DateTimeOffset.ToString`。

## key 与生成成员

- key 语法 `[a-z][A-Za-z0-9]*(\.[a-z0-9][A-Za-z0-9]*)*`,全局唯一,不按文件强制前缀。
- 生成成员名 = 各段首字母大写后拼接(`settings.path.file` → `SettingsPathFile`),不做前缀裁剪;撞名是编译错误。
- 复数组:`<base>.<category>`,`category ∈ {zero, one, two, few, many, other}`。这六个后缀只能出现在复数组里。
- 每个普通 key 在 `<Feature>Strings` 里产出 `Keys.<Name>`(const,给字符串数据通道)、0 个占位符时的
  `public static string <Name> { get; }` 或 n 个占位符时的 `<Name>(object? arg0, …)`,以及
  `<Name>Text(…)`(存起来以后再显示的 `LocText`)。
- 每个复数组产出 `<Name>(long count, …)` 与 `<Name>Text(long count, …)`;`{0}` 永远是 `TextFormat.Number(count)`,
  其余参数从 `{1}` 起。
- 生成的类是 `internal static partial class`;确实含逻辑的辅助成员留在手写的 `Localization/<Feature>Strings.cs`,不得含
  文案字面量。

## id 与运行期

两套稠密 id:

- **文本 id**:`0..Keys.Length-1` 是普通 key,其后每个复数组占六个槽位,
  `Keys.Length + groupId * 6 + (int)PluralCategory`。
- **复数组 id**:基键单独编号。

`Loc` 的读法:

- `Loc.Instance[key]` / `Format(string, …)`:key 作为数据流动时走这两条(复数文案不作为数据流动),唯一用到
  key→id 字典的地方,字典借类型初始化器惰性建立且只建一次。
- `Text(int)` / `Format(int, …)` / `Plural(int groupId, …)`:生成的访问器专用,一次数组索引。

不变量:

- 当前语言 = 一个 `string[]` 引用,`Volatile` 换、`Volatile` 读;切换是原子的,读者要么看到整张旧表要么看到整张新表。
  格式化(`Format`/`Plural`)从同一份语言快照取表与格式包,不会把一种语言的文本配上另一种语言的分隔符。
- 切换语言依次发 `PropertyChanged("Item[]")`、`PropertyChanged("Item")`、`PropertyChanged("NumberFormat")`,再发
  `LanguageChanged`。双通知的理由:Avalonia 的编译索引器绑定只认索引器属性名本身。
- 订阅者逐个 try/catch:一个失败(关闭窗口的控件、消失的 dispatcher)不得阻断其余刷新,也不得让切换抛给调用方。
- 未命中 key(只可能来自数据通道)返回 `[key]`,每个 key 只报一次 Warning。
- 切换只在 UI 线程发生(由组合根 `ApplyLanguage` 保证)。
- 格式化一律传当前语言的 `NumberFormat`(invariant 克隆后改两个分隔符,再设为只读);`TextFormat.Id` 不分组,
  价格固定美元。

## 构建期回退

按语言逐槽位解析,运行期没有回退逻辑:本语言有 → 用;否则沿 `language.fallback` 链;否则中性语言。复数组里某个类别在
该语言的规则下永远不会被选中时,该槽位填本语言该组的 `other` 文本(而不是中性语言的),因此槽位永远非空、无 `-1`。

## 复数

规则表在 `Localization/PluralRules.cs`,同一份文件既编进运行期也编进生成器(一个事实一处写)。本轮实现 `other`
(zh、ja、ko 一类)与 `one-other`(en 一类,整数 `count == 1` 为 `One`)。新语言用到新规则时依 CLDR 在这一个文件里加一条,
生成器自动跟上;选中的类别只可能落在该语言规则允许的集合里,所以运行期不需要再退 `other`。

## 语言解析

`LanguageMatcher.Match(string? candidate, IReadOnlyList<LanguageInfo> shipped) → string?` 是纯函数,比较一律忽略大小写:

1. 规范化:去首尾空白、去掉 POSIX 的 `.编码` 与 `@修饰` 后缀、`_` 换 `-`;空串、`C`、`POSIX` 视为「有值但不匹配」。
2. 与某个已发布标签完全相同 → 它。
3. 中文:显式脚本 `Hant`,或地区 `TW`/`HK`/`MO` → `zh-Hant`(若已发布);其余 → `zh-Hans`(若已发布)。
4. 主语言子标签相同的第一个已发布标签 → 它(`zh-Hant` 未发布时 `zh-TW` 落到 `zh-Hans`)。
5. 否则 `null`。

`SystemLanguageDetector.Resolve` 的输入链与顺序不变(平台首选语言 → 文化名 → Windows 注册表三项 → `LC_ALL` →
`LC_MESSAGES` → `LANG` → 中性语言),「某一步有值就由它决定」的语义也不变:有值但匹配不到任何已发布语言时取中性语言。
唯一例外:文化名这一步只在匹配成功时才决定(invariant 下它恒为空)。

`Loc.Apply(preference)`:`system` 调检测器,标签走 `Match`,匹配不到取中性语言。

## 偏好

`preferences.language` 取值 `system` 或已发布标签。读到旧值 `chinese`/`zh`/`zh-cn`/`zh-hans` → `zh-Hans`,
`english`/`en`/`en-us` → `en`(用户数据迁移,不是兼容层);其他匹配不到的填 `LoadProblem` 并按 `system` 处理。
存储仍只在用户改动后才写。

设置分区 `language` 与首启向导共用 `LanguagePicker`:第一项「跟随系统(当前:<自称>)」——自称取检测器此刻解析出的语言,
与当前选中项无关,其后 `Loc.Languages` 每种语言用它
的自称显示;单选,选中即写偏好。

## 诊断(FLOC)

生成器 id 前缀 `FLOC`,只有 error 与 info(`TreatWarningsAsErrors` 下 warning 等于 error)。

| id | 级别 | 条件 |
|---|---|---|
| FLOC001 | error | 同一语言里 key 重复(跨文件也算) |
| FLOC002 | error | 非中性语言出现了中性语言没有的 key;复数条目按基键算,中性语言不用的类别(如 `few`)不算 |
| FLOC003 | error | 占位符索引集合与中性文本不同(允许顺序与重复不同);复数条目对照中性语言同类别,中性语言没有该类别时对照其 `other` |
| FLOC004 | error | key 语法非法,非保留键缺 `feature`、`feature` 不合 `[a-z][A-Za-z0-9]*`,或同一功能里两个 key 生成同一个成员名 |
| FLOC005 | error | XAML 的 `{Binding [key], Source={x:Static loc:Loc.Instance}}` 引用了未定义的 key |
| FLOC006 | error | 格式串不合法:花括号不配对,或数字占位符写成非数字 |
| FLOC007 | error | 复数组缺 `other`,或出现了该语言规则不允许的类别 |
| FLOC008 | error | 语言文件缺失元数据,或某个元数据值非法(复数规则未知、时间模式越界等) |
| FLOC009 | error | 文本为空或只有空白 |
| FLOC100 | info | 非 complete 语言缺翻译的条数 |
| FLOC101 | error | complete 语言缺翻译 |

FLOC006 的边界:成对但非数字的花括号组(`{session}`、`{}`)按字面显示,只有同一文本另含数字占位符时才报错——那样的文本
会被 `string.Format` 处理,原样保留会在运行时抛异常。这条规则让 `值里的 {session} 会替换…` 这类含示例的文案可以进表。

## 测试注意事项

headless 测试进程在模块初始化时 `Loc.Instance.Apply("zh-Hans")`,断言才不随机器语言变化(`TestUiLanguage`);它只改
`Loc`,不写偏好。测试里取文案一律走生成的访问器,不要写字面量 key——字面量 key 已由契约测试拦。

每个 key 都必须被代码或 XAML 点到:`en.resx` 的键要么以点分字面量出现在 XAML 的数据通道/代码里,要么由生成的成员(`Keys.<Name>`、访问器或其 `<Name>Text` 重载;复数组按 base key 计)命名;两者都不命中的键就是死字符串,连同一份翻译一起删除。守卫:`SpecContractTests.Every_string_table_key_is_named_by_the_code_that_shows_it`。

## 为何不用 ResX 的 ResourceManager

一次性探针,2,786 条真实文案,win-x64 Native AOT、`InvariantGlobalization=true`,每个变体各跑 3–5 个新进程:

| 方案 | 结果 | 启动 | 常驻堆 | 查找 |
|---|---|---|---|---|
| ResX,AOT + invariant | **中文静默回退成英文**(附属资源没被找到) | — | — | — |
| ResX,JIT + invariant | 只认 `zh-Hans`,`zh-CN` 不回退到父区域性 | — | — | — |
| ResX + ICU(关 invariant) | 正常 | 0.8 ms,每种语言首轮另需 ~1.1 ms | 678 KB,进程私有内存 +~1.1 MB | 47 ns |
| 生成稠密表 + 整数 id(本方案) | 正常 | 0.06 ms | ~22 KB/已加载语言 | 0.4 ns |

结论:在 Native AOT + invariant 下 `ResourceManager` 会静默给出错误语言,这条路不可用;要让它可用就得关掉
`InvariantGlobalization` 并引入 ICU,代价是启动、堆与 Linux 上的 ICU 依赖,收益只是少读一份 resx。绝对收益是亚毫秒、
百 KB 量级,所以本次重做的主要理由是**语言可扩展**与**删掉约一万二千行样板 C#**,性能要求是「不退化、有所改进」,用仓内
`tools/Forge.Bench` 的 `loc.*` 四项证明。
