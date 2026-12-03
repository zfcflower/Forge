# Forge.App 会话内存增长调查报告

日期：2026-12-03　范围：只做诊断，不改代码　对象：`src/Forge.App/bin/Debug/net11.0/Forge.App.exe`（Debug JIT 构建，Avalonia 12.2.0，.NET 11.0.0，工作站 GC）

## 1. 结论摘要

一次真实会话里，私有内存从启动时的 392 MB 涨到 1075 MB 峰值，工作集最高 1304 MB，复现了“运行会话后达到约 1200 MB”。增长**几乎全部发生在托管 GC 堆**，原生部分（Skia/JIT/映像等）始终稳定在约 230–260 MB。GC 堆的增长来自三处：

| # | 原因 | 性质 | 证据量级 |
|---|---|---|---|
| A | 转录区 UI 控件随会话线性增长：一轮（round）内的所有行都被实例化，且不虚拟化 | 真实存活对象，会话越长越多 | 存活对象 105 → 378 MB |
| B | 大对象堆（LOH）和 gen2 的高频短命分配造成碎片，GC 回收后也不归还内存 | 垃圾和碎片 | 900 MB 时点空闲碎片 249 MB（LOH 59%、SOH 33%） |
| C | git 子进程的 stdout/stderr 管道句柄**永久泄漏**（.NET 11 改为异步管道之后才触发） | 真泄漏，无上界 | File 句柄 1762 → 3143（5 分钟），进程句柄总数 1095 → 4572 |

A 和 B 决定内存曲线的高度，C 是无界的资源泄漏，长时间运行必然恶化。

## 2. 方法

- 后台每秒采样一次 Forge.App 的工作集、私有字节、句柄数和线程数（`samples.csv`）。私有字节越过 500/700/900 MB 时各自动抓一份 `dotnet-dump --type Heap`，另外在启动后立即抓了一份基线。
- 用 `dumpheap -stat` 和 `-live` 的差分区分存活对象与垃圾，用 `gcroot` 追根。
- 用 VirtualQueryEx 汇总地址空间，区分 GC 区域和原生分配；用 NtQuerySystemInformation 按内核对象类型统计句柄。
- 反编译 .NET 11 的 `System.Diagnostics.Process` 核对管道的创建和关闭语义。
- 运行时配置 `System.Diagnostics.Tracing.EventSource.IsSupported=false`，所以 `dotnet-counters` 和 EventPipe 计数器不可用，只能用转储加外部采样。

## 3. 时间线数据（PID 34672）

| 时点 | 私有 MB | 工作集 MB | 句柄 | GC 已提交 MB | GC 存活 MB | 空闲碎片 MB |
|---|---|---|---|---|---|---|
| 启动后基线 00:13:33 | 392 | 522 | 1095 | 218 | 105 | 19 |
| 500 转储 00:13:52 | 500 | 688 | ~1300 | 245 | ~135 | 42 |
| 700 转储 00:19:03 | 734 | 924 | 3340 | 367 | 211 | 49 |
| 900 转储 00:21:50 | 917 | 1131 | 4046 | 646 | 378 | 249 |
| 峰值 00:22:57 / 末次 00:23:33 | 1075 / 1061 | — / 1304 | 4572 | — | — | — |

地址空间（900 时点）：私有已提交 881 MB，其中 GC 区域 623 MB，其余约 258 MB；基线时其余部分约 232 MB，即非 GC 部分基本持平。

## 4. 发现详情

### A. 转录 UI 树随会话线性增长（主要的存活增长）

- 本次会话只有 12 个 round，但到 900 时点共有 846 个 `TimelineGutter` 行，此前的计数是 27 → 142 → 312 → 846。同一区间里 `ScrollViewer` 为 33 → 99 → 280 → 580，`MarkdownTextBlock` 为 16 → 56 → 186，`CompositionDrawListVisual` 为 2.3K → 3.8K → 11K → 34K，`DynamicResourceExpression` 达 108K 个（15.6 MB）。
- 机制：`TranscriptStackPanel`（`VirtualizingStackPanel`）只按 **round** 虚拟化，而 round 内的行由 `PooledItemsControl`（`src/Forge.App/Views/PooledItemsControl.cs`，普通 `ItemsControl`）承载，不虚拟化。一次 agentic 长回合里，一条用户消息会带出上百个工具组和思考块，于是这一整轮的所有行都常驻视觉树。
- 折叠的思考块照样把完整内容建出来：`App.axaml` 中 `TurnThinkingViewModel` 模板的 `SelectableCard`/`ScrollViewer`/`SelectableBlock` 只用 `IsVisible="{Binding IsExpanded}"` 隐藏，控件已经实例化。并且 `Text="{Binding Text}"` 一直有效，每到一个流式片段，`TurnThinkingViewModel.Append` 都会触发 `Text` 变更，`Text` 再对全文做一次 `Collapse(text.ToString())`，产生 O(n²) 的字符串分配。这一点是静态阅读得出的，没有单独计量。
- 量级：存活对象从 105 MB 涨到 378 MB，绝大部分是 Avalonia 控件、样式、合成视觉对象，折合每行约 300 KB。

### B. LOH/gen2 碎片：高频大块短命分配

- 700 时点有 347 个已死的 `char[65536]`（每个 131,096 B，约 45 MB），内容是 `git status --porcelain=v2` 的输出。来源是 `src/Forge.Workspace/Git/GitCli.cs` 的 `PumpAsync`：`new StringBuilder(Math.Min(limit, 64 * 1024))` 会为**每次 git 调用的每个流**预分配一个 128 KB 的 LOH 块。git 的输出通常只有几百字节。
- 启动时还有一组按倍数增长的死数组（1、2、4、8、16 MB，合计约 31 MB），内容是 JsonDocument 的元数据表，与模型目录 JSON 的解析相吻合。
- 其他已知的大块搅动：provider 请求体先写进 `ArrayBufferWriter`，按倍数扩容后再 `ToArray`（`ProviderJson.Write`），每次请求复制一份全量上下文；有个别死 `char[]` 里装着完整的请求 JSON；700 时点有 14K 个已死的 `Forge.App.Services.FileEntry`，说明文件列表被反复整表重建。
- 后果：LOH 默认不压缩，短命的大块和长寿的 UI 对象交错占用区域。900 时点 gen2 刚做过回收（死对象已所剩无几），但 SOH 仍有 33%、LOH 有 59% 是空闲碎片，合计 249 MB，没有还给操作系统。

### C. git 子进程管道句柄永久泄漏（真泄漏）

- 现象：句柄按每秒约 4–6 个的速度单调增长，新增的几乎全是 File 类型（管道）。转储里有 399 个存活的 `SafeFileHandle`，`_path` 均为空，说明是包装原始句柄得到的。每个都挂着一个 `OverlappedValueTaskSource`，`_bufferSize=16384`，与 `GitCli.ByteBufferSize = 16 * 1024` 吻合；GC 根是 `ThreadPoolBoundHandleOverlapped` 上的 **strong handle**。
- 机制（核对过反编译源码）：
  1. .NET 11 在 Windows 上把重定向的 stdout/stderr 建成**异步**匿名管道：`SafeFileHandle.CreateAnonymousPipe(..., asyncRead: OperatingSystem.IsWindows())`。
  2. `Process.Close()` 只在读取模式为 `AsyncMode` 或 `Undefined` 时才关闭 `_standardOutput`/`_standardError`。代码一旦访问 `process.StandardOutput.BaseStream`，模式就变为 `SyncMode`，`using var process` 释放时**不会关闭这两个流**。
  3. 以前留给终结器回收即可，现在不行：异步读取过一次之后，`SafeFileHandle` 缓存的 `OverlappedValueTaskSource` 持有 `PreAllocatedOverlapped` 的强 GC 句柄，形成“强句柄 → overlapped → SafeFileHandle”的自引用根，所以**永远不会被回收或终结**，OS 句柄也就永不关闭。
- 受影响位置：`GitCli.cs` 中所有 `using var process = Start(...)` 之后读 `process.StandardOutput.BaseStream`/`StandardError.BaseStream` 的路径，转储已确认。`src/Forge.IO/Process/ProcessRunner.cs` 是同一模式（`using (process)` 加 `StandardOutput.BaseStream`），按同一机制推断也会泄漏，但本次转储里没有观察到它的 64 KB 特征，未实测确认。
- 量级：每次 git 调用泄漏 2 个句柄，外加少量托管对象和原生 `NativeOverlapped`。启动阶段就泄漏了 235 个（约 120 次 git 调用）；会话中按句柄增速推算，约每秒 2 次 git 调用。单个句柄的内存很小，但数量无上界，并占用内核非分页池。

### D. 固定成本（不是累积，但抬高了基线）

- CJK 字体：Avalonia 把 glyf 表整表读进托管 `byte[]`（18.6 MB、15.8 MB、4.7 MB 等），约 40 MB 常驻。
- 启动时解析模型目录产生约 31 MB 垃圾；目录本身常驻 9.6K 个 `ModelCatalogModel`，约 3 MB。
- 本次测的是 Debug JIT 构建，JIT 代码和映像都比 Release AOT 大。累积机制与构建方式无关，但基线数值会更低。

### 已排除

`RowControlPool`（有上限，归还时清空 DataContext）、`FileVersionLedger`（只存长度和时间戳）、代码块高亮（共享 TextMate 上下文）、原生/Skia 内存（全程持平）、大字符串常驻（大于 20K 字符的存活字符串仅约 16 MB，主要是 SpecGraph 的设计内缓存）。

## 5. 修复建议（调查时的原始建议，按收益排序；实施状态见 5.1）

1. **C（P0，泄漏）**：在 `GitCli`、`ProcessRunner` 以及其他所有读取 `StandardOutput.BaseStream` 的 `Process.Start` 调用点，显式 `Dispose` `StandardOutput`/`StandardError`，或者在读取泵结束后关闭底层流。回归测试：连续执行 N 次 git 命令后，`Process.GetCurrentProcess().HandleCount` 不随 N 增长。
2. **A（P0，主要的存活增长）**：让行级虚拟化覆盖 round 内的行（例如把行压平进外层的虚拟化列表），或者至少让折叠内容按需构建。具体做法：思考块展开时才创建正文控件，折叠时不绑定 `Text`，这样也消除了流式阶段的 O(n²) 字符串分配。这属于 UI 架构调整，需要按 SPEC 流程决策。
3. **B（P1，碎片）**：`GitCli.PumpAsync` 的 `StringBuilder` 不要预分配 64K 字符；provider 请求体直接流式写入 `HttpContent`，或改用池化缓冲；排查每秒约 2 次的 git 调用和反复重建 `FileEntry` 的触发源（文件监视去抖与合并）。
4. **B（P2，运行时配置）**：可以评估在回合结束、进入空闲时按需做一次 LOH 压缩，或者开启 `GCConserveMemory`。这属于运行时策略决策，应在 1–3 实施并重新测量之后再定。

## 5.1 修复状态（2026-12-03）

| 项 | 状态 | 改动 | 实测 |
|---|---|---|---|
| C 管道句柄泄漏 | 已修 | `GitCli`（4 处）、`GhCli`、`ProcessRunner`、`ScreenshotShell`、`WindowsRecycleBinTrash`、`ClaudeCliProbe`、`GitLocator` 显式 `using` 释放 stdout/stderr；`LanguageServerProcess`、MCP `StdioTransport`、`HostProcess` 在拆除时释放。不变量写入 `src/Forge.IO/SPEC.md`。 | 回归测试 `ProcessPipeHandleTests`：修复前 32 次运行多出 66/67 个句柄，修复后通过。真实应用空闲 90 秒，句柄稳定在约 800，File 句柄 156（修复前 3 分钟时 1762，且持续增长）。 |
| B git 捕获预分配 | 已修 | `GitCli`/`GhCli` 的 `PumpAsync` 不再 `new StringBuilder(64K)` | `git status` ×100（Release）：每次分配 410.7 → 171.2 KB，gen2 GC 8 → 0，耗时不变（约 24 ms） |
| A 思考块折叠时仍建正文 | 已修 | 思考行改用 `ExpandedBody` 按需建（与工具行同一模式），SPEC 已同步 | Forge.Bench `transcript.frame.rowcost`（Release，每类 40 行）：思考行 0.7 ms / 211.7 KB → 0.6 ms / 183.2 KB；`rowcost-composer` 1.1 ms / 247.3 KB → 0.7 ms / 209.5 KB |
| A 轮内行不虚拟化 | 已修（经用户同意改架构） | 列表 item 由“轮”改为“轮段”：`TranscriptViewModel.Segments` 把每轮切成至多 4 行的连续段（N 取 1/4/8/16/32 扫过，4 与逐行持平）（`ViewModels/TranscriptSegments.cs`），轮仍是模型单位；轴线跨段连续（`ContinuesAbove/Below`），面板按段内行定价，跟随/吸顶/历史定位改按段。SPEC（forge-app 转录逐轮容器一节）已同步 | 新增 `transcript.pinned.long.*`（3 轮×约 300 行，Release）：打开 9371 → 760 visual、视图堆 91.2 → 5.8 MB、首次布局 541 → 21 ms；8 次跳转 3747 → 176 ms、分配 875 → 59 MB。短轮场景不变。回归测试 `TranscriptSegmentsTests`（变异验证：一轮一段时 182/182 行全实现即失败） |
| A 关掉的转录列表整棵留在内存 | 已修 | `SelectableCard` 在挂树时记下挂过处理器的顶层、摘树时从同一个顶层摘（摘树时 `TopLevel.GetTopLevel` 已经是 null，处理器原先永远留在窗口上，拽住行→列表→转录）；`TranscriptListBox` 离树时清空 `RowControlPool`（`Border` 摘树后不清 `_borderVisual`，池里的控件会拽住旧列表的合成树）。SPEC 已同步 | Forge.Bench 进程内存：修复前单调涨到 3.5 GB 以上（用户见到 13 GB），修复后在 0.4–1.5 GB 之间回落。回归测试 `TranscriptReleaseTests`（开着池；两处修复分别做过变异，任一撤回即失败） |
| B 文件监视风暴 | 已修 | 文件面板的监视事件先过 `WorkingTreeEvents`：`.git` 内只认 `HEAD`/`index`/`packed-refs`/`refs/`，被忽略的路径（`bin/`、`obj/`）不刷新，`.gitignore` 变了就重载规则；只改内容的事件保留现有文件索引，不再重走 `git ls-files` | 一次 `dotnet build`：239 个事件触发 3 次整面板刷新（每次 `ls-files` 约 50 ms + 两次 `status` 约 52 ms + 重建索引）→ 0 次。回归测试 `WorkingTreeEventsTests` |
| A 工具卡行太重 | 已修 | 卡片内容改为一个自绘控件 `ToolCardFace`（图标、名字、状态标、正文），按钮外壳保留；运行中的转圈仍是 `WaitingGlyph`，第一次运行时才建。像素对比与旧模板一致（长名字改为省略号） | `transcript.frame.rowcost-composer`（每行 6 张卡）：每行 6.1 → 1.7 ms、2076 → 613 KB；像素守卫 `pool-pixels` 通过。`ToolStatusTests`/`ToolApprovalLifecycleTests` 改为断言画出来的状态标（变异：状态变化不重绘即 3 条失败） |
| B 请求体 `ToArray` | 已修 | 请求体写进 80 KiB 的块（`ChunkedBuffer`，低于 LOH 阈值），按块发出并带 `Content-Length`；不进数组池（响应先于请求体发完时连接仍可能在读它） | 新增 `provider.request.1MiB`：每次请求分配 3.71 → 1.36 MB、gen2 回收 26 → 0、p50 0.58 → 0.19 ms。回归测试 `ProviderBodyTests`（约 2 MB、含超块大值；变异：丢一个块即失败） |
| D 模型目录解析 | 已修 | 上游与缓存两个读取都改为 `Utf8JsonReader` 前向读，不建 `JsonDocument`；下载按块读、按分段序列解析；推理档位改为位集合并共享列表 | 新增 `catalog.fetch`/`catalog.cache`（5.7 MB 上游、9.6K 模型）：每次刷新 29.3 → 8.6 MB、p50 100 → 43 ms；每次启动读缓存 11.6 → 2.7 MB。回归测试 `ModelCatalogReadTests`（先在旧实现上通过、锁定行为后再重写） |
| A 每行的 `DynamicResource` 表达式 | 不做 | 行里剩下的动态资源都是画刷与字体，主题切换和外观设置都会在运行时改它们，改成 `StaticResource` 就是功能回退；非画刷、非字体的动态资源只出现在外壳控件，不在行里。数量随已实现的行线性变化，分段和自绘卡面已经把它降了一个量级 | — |
| P2 扩展宿主增长 | 不做 | 探针在同一进程里连续编译 80 个不同脚本：私有内存 1 次后 51 MB、80 次后 69 MB 封顶，GC 堆只有 8 MB；`GCConserveMemory=7` 与每次编译后强制压缩都没有改善。增长是 Roslyn 的元数据与 JIT 代码，不是 GC 能回收的东西 | — |
| P2 CJK 字体 | 不做 | 界面本身就是中文，回退字体必须加载；约 40 MB 是 Avalonia 整表读入 glyf 的设计，仓内无法改变 | — |
| P2 GC 配置（LOH 压缩、`GCConserveMemory`） | 待真实会话 A/B | LOH 的主要来源（请求体、git 捕获、目录解析）已经去掉；进程内 bench 的峰值差只有约 10 MB，量不出碎片效应，只能在真实长会话里对比 | — |
| P2 Release AOT 基线 | 未测 | 只是测量，不是优化；建议与上一项一起在真实会话里测 | — |
| B 监视一跳的 git 进程与树重建 | 已修 | 文件树读到的根与状态交给改动面板和 Git 坞，读根兼作仓库判断；改动面板的 diff 沿用指纹时读到的根与 HEAD；保留索引且状态未变时不替换树行。顺带修了一个既有缺陷：有展开文件夹时，池线程上恢复展开会触发绑定控件的通知而抛异常，树从此不再刷新。独立评审后补：`.gitignore` 与 `.git/index` 变化也重走索引；Git 坞不收开始于它自己写入之前的读；建树失败时 Git 坞照样得到通知 | 一次内容编辑的一跳 git 进程 15 → 6（`status` 3 → 1）；状态不变的一跳省 80–100 ms 布局绘制与 17–25 MB 分配（本仓库，20/557 行）。回归测试 `WatcherTickTests`、`FileTreeViewTests.A_drawn_tree_with_an_open_folder_takes_a_new_file_on_refresh`（均做过变异） |

全量测试 1556/1556 通过（Debug）。守卫 bench：`transcript.anchor.`、`prefetch.prepend` 全过；`transcript.frame.` 除 `scoped-sheets` 外全过（该项因应用级 `Button.primary`/`Button.tab` 样式失败，修复前就存在，与本次改动无关）。

## 6. 尚未确认的事项

- 每秒约 2 次 git 调用的具体触发者（文件面板刷新、Git 同步面板、步骤探针等候选都有），需要加日志或用 ETW 进程事件归因。
- `ProcessRunner` 是否在 Forge.App 进程内被高频调用，以及它的实际泄漏量。
- Release AOT 构建下的基线与峰值，以及修复后真实长会话的峰值（需要用户复现同一场景）。

原始数据（转储约 3 GB、采样 CSV、统计文本）含会话内容，调查结束后已删除，未入库。
