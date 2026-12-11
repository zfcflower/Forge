---
id: forge-app-agents
type: submodule-design
title: Forge.App 代码智能工具
parent: forge-app
---

# Forge.App 代码智能工具

把 `Forge.Editor` 的语言服务器交给模型使用的五个工具。`Forge.Editor` 早就说协议、按(工作区, 语言)保持服务器、存诊断,但模型侧没有任何入口,于是一个回合用 `grep` 回答“谁调用了它”(同名误报),用整次 `dotnet build` 回答“这次改对了没有”。这五个工具补的就是这条边。

## Rules

- **R1** 五工具(`file_outline`/`find_symbol`/`goto_definition`/`find_references`/`diagnostics`)只读、免审批,全部经 `LanguageSessionPool` 回答;工作区语言表里没有带服务器的语言时不注册。
- **R2** 查询按需 `didOpen` 目标文件:编辑器已打开同一文件时复用它那份文档、不重发,否则开一个并在查询结束后关闭自己开的那个。
- **R3** 符号定位收 `path`+`line`+`symbol` 文本,列号由工具在该行求得;该行没有这个标识符即参数错误,绝不改问另一个 token。
- **R4** `diagnostics` 按握手声明的 `diagnosticProvider` 分流:pull 的答案就是该文件的全集,不与该文件的 push 记录合并;pull 未答成(非空集)时报失败本身,绝不回退到 push 记录。
- **R5** 每个内置 Agent 种类都持有这五个工具,名字只在 `CodeToolNames` 定义一次。
- **R6** 五工具在 `tools` 分区各占一行、可被用户关掉;关掉后会话不再注册它们。
- **R7** 五工具的单次答案预算读 `ToolOptions.ReadMaxChars`(用户编辑的那一个内联预算),不自带常量;裁剪处写明略去了多少条。
- **R8** `find_references` 按路径、再按行号与列号数值排序,不按渲染后的 `path:line:col` 字符串排;协议不标哪条是声明,答案不声称。

## 工具面

一个动词一个工具,输入形状就是路由:`file_outline` 吃文件、`find_symbol` 吃名字、两个位置工具吃 `path`+`line`+`symbol`。合并成两三个“按问题问”的工具会省下几百字节前缀,却让模型先读 schema 才知道能问什么——前缀是一次性的,用错参数的那次往返是每回合都能复发的。

- `file_outline` — 一个文件声明了什么:名字、种类、行号,按服务器的嵌套缩进。比整篇 `read` 便宜,且“哪个符号属于哪个类型”是词法扫描拿不回来的结构。
- `find_symbol` — 名字在哪声明,整仓范围,精确到种类与所属类型,不含注释与字符串里的同名文本。
- `goto_definition` — 这个位置上的符号定义在哪。“它从哪来”。
- `find_references` — 谁在用它,改动的影响面。“它被谁用”。输出按路径与行号排序(与 `grep` 一致),因为服务器不给哪一条是声明,声称“声明在最后”就是一句实现不了的话。
- `diagnostics` — 这个文件现在的编译错误与警告。这是把“我想修好了”变成“服务器同意”的那一半,过去每次都要整次构建。

五者都不在 `run_code` 的脚本候选里(`CodeModeTools.Collect` 不收),所以始终是直连工具:每次调用都是一次读取即终结的一问,不需要链式编排。

## 位置契约

模型手上只有 `read`/`grep` 打印的 1-based 行号,没有列号。所以它给 `path`+`line`+`symbol`,列号由工具在该行文本里找——这一行正是发给服务器的那一行,两者不可能不一致。给不了列号的代价是同一个标识符在一行出现两次时取第一个(`x = x + 1` 的第二处问不到);这条写在这里而不假装支持。

## 诊断

pull(3.17)回答“这个文档现在是什么样”,不支持 pull 的服务器对该请求回“没有”,它只留 push 的通知。两者是两条不相交的路:服务器声明了 `diagnosticProvider` 就只信 pull 的答案(空集也是答案),没声明才读该文件的 push 记录。合并两者会让改好的错误继续被报出来——正好是这工具存在目的的反面。

服务器在打开文件后异步发布结果,所以大改之后紧接着的一次空答案可能落后于编辑;`shell` 一次构建是权威答案。这条写在工具描述里,因为模型是唯一能据此决定要不要再问一次的一方。

## 注册与开关

注册条件是工作区的语言表里存在一个配了服务器的语言(`CodeIntelligenceTools.Available`,读已解析的注册表,不碰盘)。已配置但二进制缺失仍算可用:那是机器的事实,第一次调用会点名它,比一个模型根本看不见的工具更有用。

五个名字走 `ToolCatalog.Describe` 出现在 `tools` 分区,和其余内置工具一样可关(`ToolCatalog.CanDisable` 为真);关掉的名字经 `AgentHost.SetDisabledTools` 落到会话注册表。`SessionRuntime.ReservedScriptNames` 也收它们:插件工具同名时,会话里跑内置的那个、脚本面解析到插件那个,就会按内置的审批规则执行另一个工具。
