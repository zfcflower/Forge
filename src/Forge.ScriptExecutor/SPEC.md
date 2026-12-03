---
id: forge-script-executor
type: module-design
title: Forge.ScriptExecutor
parent: forge-architecture
depends-on: [forge-ipc, forge-plugin-sdk, forge-script-runtime]
---

# Forge.ScriptExecutor

`run_code` 的一次性 JIT 执行器:每次调用一个全新进程,装载**一个**已验证产物、**运行一次**,随后由 Host 杀掉并等待其整棵进程树。它不编译、不缓存、不装载插件——没有可继承的静态状态,也没有“这次能不能复用”的判定。

## Rules

- **R1** 一次性是构造性的:第二次 `load`/`run` 是协议错误(`already_loaded`/`already_ran`),进程用完即弃。(manual)
- **R2** 只依赖 Ipc、Ipc.Protocol、Plugin.Sdk、ScriptRuntime:发布闭包里没有 Roslyn 与 `Forge.Scripting`。(manual)
- **R3** 无 P/Invoke;不写临时 DLL/PDB,映像只以内存流装载,不用 `Assembly.Load`/`Assembly.LoadFrom`。(manual)
- **R4** 不校验通过就不装载:描述与字节不符、或来自另一份 globals/运行时的产物一律拒收。(manual)
- **R5** 未 `load` 的 `run` 以 `not_loaded` 拒绝,缺 context/runId 以 `invalid_arguments` 拒绝,插件与其余操作以 `unsupported_operation` 拒绝。(manual)

## 责任

- 连接 Host 提供的具名管道(`--pipe <name>`),服务 `executor.load`/`executor.run`/`executor.stop`;其它操作一律 `unsupported_operation`。另接受 `--data <dir>`(Host 总是传),只用来写这个一次性进程的 `forge-executor-*.log`。
- `executor.load`:`ScriptArtifact.EnsureImageWithinBounds`(原始 PE 字节,MessagePack `bin`)→ `ScriptArtifact.Validate`(长度/SHA-256/globals MVID/运行时/契约版本必须等于运行中的 `ScriptArtifact.ContractVersion`/入口名)→ `AssemblyLoadContext.LoadFromStream` → 反射取入口(`ForgeScriptEntry.Run`)绑成 `ScriptEntryPoint` 委托 → 应答 `IpcEmpty`;第二次 load 以 `already_loaded` 拒绝。
- `executor.run`:`ScriptHarness.RunAsync` 在 `ScriptRunRequest` 给的工具/选项/剩余预算下运行一次,返回 `CodeExecutionResult`;未 load 以 `not_loaded` 拒绝,第二次 run 以 `already_ran` 拒绝,缺 context/runId 以 `invalid_arguments` 拒绝。
- 内层工具调用经 `host.tool_call` 以 `HostToolCallRequest`(`RunId`、`Name`、原始 JSON 参数)回 Host,由 Host 按 active-run 表补身份后转主程序;执行器不做权限检查,也不自报 session/工作目录/深度。

## 边界

- 只依赖 Ipc、Ipc.Protocol、Plugin.Sdk、ScriptRuntime,不引用 Scripting/Roslyn:发布闭包里没有 `Microsoft.CodeAnalysis*`,也没有 `Forge.Scripting`(见验证约定)。
- 无 P/Invoke:进程归属(Windows Job Object / POSIX 进程组)由 Host 的 `WorkerProcessOwnership` 负责,执行器自身只被杀。
- 不写临时 DLL/PDB:映像只以内存流装载;`Assembly.Load`、磁盘探测、`Assembly.LoadFrom` 一概不用。
- 不信任自身收到的字节:不校验通过就不装载;描述与字节不符、或来自另一份 globals/运行时构建的产物一律拒收。

## 关键决策

- **一次性是构造性的。** 复用与否不靠“线程/静态状态/句柄污染检测”判定,而是进程用完即弃:第二次 load/run 是协议错误,不是可选项。
- **上限。** 帧在解码前已受 `IpcProtocol.MaxFrameBytes`(16 MiB)约束;映像另受 `MaxAssemblyBytes`(8 MiB)约束,映像、描述上限与帧开销之和(`MaxLoadFrameBytes`)低于帧上限。
- **产物完整性 = 字节,缓存身份 = 键。** `PeSha256` 只用于字节校验,`CacheKey`/`SourceHash` 只用于身份,两者不互相顶替;globals 程序集 MVID、运行时 major.minor 与产物契约版本(`ScriptArtifact.ContractVersion`,逐字比较,不是“非空即过”)也参与校验——换一份 ScriptRuntime 构建、换运行时大版本或换产物契约都不会“装载成功却语义错位”。
- **管道无默认期限。** 运行自带预算,硬期限与杀进程树归 Host;执行器只负责尽快返回,超时后由 Host 收拾。
- 退出码:0 正常/Host 关闭,1 连接或协议失败,2 命令行错误。

## 验证约定

- 直接对真实执行器进程验证:插件操作(`worker.load/execute/command/prompt`)被 `unsupported_operation` 拒绝、未 load 的 run 被 `not_loaded` 拒绝、第二次 load/run 被 `already_loaded`/`already_ran` 拒绝、缺 context 被 `invalid_arguments` 拒绝。
- 发布闭包无 Roslyn 由 csproj ProjectReference 闭包核对 + 测试查 `deps.json` 证明(`dotnet publish` 后 grep 目录不可行,测试已放弃该法);源码 grep 证明无 `DllImport`/`LibraryImport` 与 `Assembly.Load`。
- 端到端经真实 Host:成功、放弃、超时、取消、崩溃后目标 pid 必须消失;并发调用互不污染。
