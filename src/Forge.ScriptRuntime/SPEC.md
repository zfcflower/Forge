---
id: forge-script-runtime
type: module-design
title: Forge.ScriptRuntime
parent: forge-architecture
depends-on: [forge-plugin-sdk]
---

# Forge.ScriptRuntime

`run_code` 的脚本执行面、运行回路与产物校验。只依赖 SDK、BCL、`Forge.Abstractions`(带外标记词汇)与 MessagePack(线格式):不含 Roslyn、不含 Ipc、不含 P/Invoke,因此 Host(JIT)、编译服务与一次性执行器可共同引用它,而执行器部署闭包不会带进编译器。

## Rules

- **R1** 只依赖 SDK、BCL、`Forge.Abstractions`(标记词汇,BCL-only)与 MessagePack:不含 Roslyn、Ipc 与 P/Invoke,执行器部署闭包因此不带编译器。(manual)
- **R2** 每次运行重建 facade、log、globals 与令牌,工具名集合只来自本次 `ScriptRunSettings.Tools`。(manual)
- **R3** 预算结束只结束等待:宽限窗口内自行收尾按普通错误返回,窗口外仍在跑按放弃返回并置 `RequiresTermination`,文案明确“未停止、已被放弃”。(manual)
- **R4** 产物校验逐项拒绝后不装载:长度、SHA-256、globals MVID、运行时 major.minor、契约版本(逐字相等)与入口名形状任一不符即抛 `ScriptArtifactException`。(manual)
- **R5** 结果与日志共用**同一份** `MaxResultChars` 预算(合成后一次截断,日志优先保住),不另设更小的日志上限——进入对话的长度只由 agent loop 的转存决定。
- **R6** 24 个 `*Request` 结构体覆盖全部可调内置工具:类型名 = PascalCase(工具名)+`Request`,参数名/顺序与 schema **逐字相同**(`Copy`/`Move`/`Delete` 用 `StringOrArray`),未给的可选参数不发送;`Validate()` 零分配,可用性只由本次声明决定(64 位位掩码)。
- **R7** 有值才有 `[--- result ---]` 行;每次 `Log` 一块,头行对 `ToolResult` 与调用文本按调用号写 `call #<号>: <工具> <对象>`,否则 `expression: <实参源码>`(折一、120 字符截断);失败正文 `Error: <原因>`、默认值兜底 `Tool call failed.`;序列只读前 200 项并附 `first 200 items · more not read`;返回值整份;截断与上限皆单行事实(`forge-architecture`「带外标记」)。
- **R8** 唯一调用动词 `Tools.CallAsync`:`CallAsync(in request)` 与 `CallAsync(name, args?, ct)` 都返回 `ValueTask<ToolResult>`、**不抛**,共用一条非抛管道;`WhenAll` 只接 `ValueTask<ToolResult>` 批次(失败项保留);校验与可用性及同步路径零分配直写 UTF-8 至 `CallToolUtf8Async`,不建 DOM;无 `TryCall`/`Call<T>`/`Task<T>` 重载/抛出式 `Call`。
- **R9** `ToolResult` 非泛型 `readonly struct`(`IsSuccess`/`Value`/`Error`/`ValueOrThrow`);`Tools.Names` 与 `Describe(name)` 只读本次声明(`Describe` 未知抛 `ToolCallException`);`ParseJson`/`ParseJson<T>` 顶层同步;`internal Release()` 由 harness 调用。

## 责任

- **脚本可见表面。** `ScriptGlobals`(`Tools`/`Log` 两个重载/`Cancellation`/`ParseJson`/`ParseJson<T>`)、`ToolsFacade`(`Names`/`Describe(name)`/`CallAsync<TRequest>(in request, ct)`/`CallAsync(name, args?, ct)`/`WhenAll` 两个重载,`internal Release()` 由 harness 在运行结束后调用、被放弃的运行除外;不实现 `IDisposable`,也不带 24 个一行方法)、`ToolCallException`(只有 `ToolName`)及 `Forge.Scripting.Tools` 下的 `ToolResult`(非泛型)、`StringOrArray`、`IScriptToolRequest` 与 24 个 `*Request` 结构体。`ScriptGlobals` 不 `sealed`,`Log`/`Tools`/`Cancellation` 是脚本自己的成员。`Names`/`Describe` 只读本次运行的 `ToolDeclaration`、不发 IPC,是主程序提示不再逐工具列 schema 的另一半。
- **强类型请求与单一管道**:24 个 `*Request` 各自以该工具自己的参数名与 schema 顺序校验参数(`Validate()`)、`WriteArguments` 直写 UTF-8;它们是固定源码、不按声明生成,所以不进编译缓存键、不移诊断行号、`run_code` 描述字节稳定。`CallAsync(in request)` 与 `CallAsync(name, args?)` 共用一条内部管道(取许可、取消、宿主失败包装、`TextBounds.Truncate`、`CallRef` 归因、`CompleteResult`):动态参数经 `ScriptJsonBuffer.WriteObject`(反射、不建 DOM,非对象/不可序列化成 `Fail`),`null` 参数直接发 `{}`;`run_code` 自调/未声明/未持有在发 IPC 前返回 `Fail` 文案,`Describe` 对它们抛 `ToolCallException`。`CallAsync` 业务失败不抛(只以失败 `ToolResult` 返回),只有取消(预算到点)抛 `OperationCanceledException`。`ToolResult` 的 `Value` 成功非空、`Error` 失败非空(`[MemberNotNullWhen]`),`default` 的 `Error`/`ToString()` 兜底 `Tool call failed.`;`ValueOrThrow()` 用 internal `ToolName` 组异常。归因:每 run 一张「调用号 → `CallRef`」号表,`ToolResult.CallNumber > 0` 时 O(1) 得 `call #k: 工具 对象`(成功与失败都归因);`Value` 文本仍注册进 `ConditionalWeakTable` 供 `Log(文本)` 按引用归因。
- **运行回路。** `ScriptHarness.RunAsync(entry, host, settings, ct)`:每次运行新建 facade/log/令牌,在 `Task.Run` 上启动入口委托,`WaitAsync(runToken)` 收口预算,1 秒宽限后仍未停下即判"被放弃"并置 `RequiresTermination`;脚本返回 `Task` 时在同一预算下等待并解包 `Result`;**值与日志合成一份**再按 `MaxResultChars` 截断(先给日志留位、值让路,截断注记也计在这次预算里):两半各占一份上界会把整段日志推到尾部、被代理的护栏一次切掉。合成形状是返回值(有值才成段,见 R7) + 各日志块,每条 `Log` 一块、头行由 harness 写成 `[--- log <打印序> · call #<调用号>: <工具> <对象> ---]` 或 `[--- log <打印序> · expression: <实参源码> ---]`。日志正文只有一个公式:`ToolResult` 成功是工具原文、失败是 `Error: <原因>`;`Log(in ToolResult)` 直调 `ScriptOutput.FormatToolResult(in result)`(= `ToolResult.ToString()`)不经装箱,装箱路径 `Format` 的 `case ToolResult` 走同一函数。日志块与返回值走两个格式化入口:返回值要完整(它是这轮的答案),日志是过程证据、有**项上限**,否则 `Log(无界迭代器)` 会把一次日志变成枚举到预算耗尽的运行——代价由写日志的人决定,就不能让它在 `Log` 这一行上失控。
- **产物校验。** `ScriptArtifact`:格式版本、`MaxAssemblyBytes`(8 MiB)、`MaxLoadFrameBytes`(映像 + 描述 + 帧开销上界,用于证明仍低于 Ipc 16 MiB 帧)、`EnsureImageWithinBounds`、`ValidateDescriptor`/`Validate`、`GlobalsMvid`/`RuntimeVersion`/`Sha256`。globals MVID 不一致的文案**必须指出原因与恢复方式**:宿主编译脚本与执行器加载的是同一程序集的两份不同构建(Forge 运行中被重建或更新),需重启 Forge 再跑——两个 MVID 只是诊断,不是答复。
- **执行器协议形状。** `ScriptExecutorProtocol`(`executor.load`/`executor.run`/`executor.stop`)、`ScriptArtifactLoadRequest`(原始 PE 字节 + 描述)、`ScriptRunRequest` 均为 MessagePack 类型;内层工具调用复用 SDK 的 `ExtensionProtocol.HostToolCall` → `HostToolResult`(宿主侧再映射到自己的 `HostToolCallRequest` 线类型,那属 `Forge.Ipc.Protocol`)。

## 边界

- 不编译、不装载程序集、不做反射 Emit 或动态代码生成(结果解包仅用单处 `GetProperty("Result")`):入口委托由调用方交给本模块(编译器在同一进程内装载,或执行器用 `AssemblyLoadContext.LoadFromStream` 装载)。
- 不解析工具、不评估审批、不截断主程序结果:每次调用只经传入的 `IHostFacade` 离开进程;宿主拒绝(`IsError`)成为 `ToolResult` 的失败(`IsSuccess=false`,`Error` 为拒绝文本),脚本面拒绝(`run_code` 自调、未声明/未持有)同样成失败结果;只有 `ValueOrThrow()`/`Describe`/`ParseJson` 让脚本收到 `ToolCallException`。
- 不是沙箱:内存与 CPU 无法在进程内限制,空转靠上层杀进程收尾;`RequiresTermination` 是"必须终止承载进程"的通知,不是能力边界。
- 预算由调用方给,本模块只消费:`TimeoutMilliseconds` 是本次 `executor.run` 的剩余毫秒预算;Host 的总 deadline 已扣除排队、编译、启动与装载。**它是硬杀安全网,不是产品预算**:主程序发来的是「脚本预算 + 审批等待宽容(10 分钟)」,真正按运行时间计的是主程序侧(`RunBudget`),所以一张卡等了几分钟不会让这里先杀脚本。

## 关键决策

- **放弃而非停止。** 预算结束只结束**等待**,不结束脚本线程;放弃的运行有意保留线程与令牌源,免得其后回调撞上已释放对象。
- **探针式结果格式化。** `ScriptOutput` 依次处理 JSON 元素/节点、字符串原样、布尔小写、`char`,最后退回 `JsonSerializer`;异常描述过滤框架帧(含包装器自己的入口帧 `ForgeScriptEntry.Run(`——它带 `script.csx` 只因方法体被 `#line` 映射进去,报的行号是脚本从未写过的那一行),优先显示 `script.csx` 行号的脚本帧(最多 4 帧),没有脚本帧时才显示 2 帧。

## 验证约定

测试须经真实 Host 与一次性执行器覆盖值、日志、JSON、内层工具、错误、诊断、截断与运行期校验;失控循环只在可整体回收的子进程里跑,断言 `RequiresTermination`、`abandoned` 与预算秒数,不断言宿主能在进程内停下一个不合作的循环。
