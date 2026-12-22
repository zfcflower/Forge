
# Forge 开发约定
 FORGE项目是基于 .NET 和 AvaloniaUI 开发的agent harness 编程助手。

## 规则约束
  - **以下情形必须事先征得用户同意**：变更业务行为或架构决策（含破坏公共协议、IPC/Schema、插件 SDK 契约）、新增三方 NuGet 包。提示词/工具描述文本的精简与纠错（行为、schema 与契约不变，且有测试守护）不属于业务行为或架构决策变更，直接改即可。
  - 代码越少越好，取舍一律朝“更少”决定；死代码当场删除，不留.注释版、不留旁路开关。
  - 重构直接、彻底、不留兼容层与旧路径；旧实现立即删除而非迁就保留。
  - 评审优先级：架构合规与正确性 > 性能和内存效率 > 代码质量
  - 代码审查、测试编写不能和实现的模型一样。

## 2. 工程约束
- 禁止静默吞异常： 禁止空 catch 或无处理地吞掉异常。必须根据场景正确处理、向上抛出，或使用项目统一的异常日志实现记录异常及上下文。禁止自行创建不一致的异常日志实现。
- 禁止用延迟掩盖问题： 禁止随意添加 Task.Delay 掩盖竞态条件、异步同步或生命周期问题。必须修复底层并发与时序问题。
- 禁止滥加防御性参数： 禁止为了掩盖错误假设或规避根因而随意增加可选参数、默认值、Fallback 和冗余兼容路径。只有 API 设计确实需要时才允许增加。
- 禁止绕过工程约束： 禁止使用 dynamic 绕过静态类型检查，禁止关闭编译器警告、削弱 Nullable 检查、禁用分析器或绕过集中式 NuGet 版本管理。必须修复根因并遵守项目既有规范。
- 禁止只消除表面错误： 不得仅为了消除报错、警告或测试失败而修改代码。必须解决根本原因，不得以降低正确性或削弱工程约束为代价。

## 3. 构建与进程锁

### 构建规范

- 默认使用项目原生 `bin/` 输出，不得为每次任务创建独立构建目录。
- 日常构建使用 `dotnet build`。
- 指定 Release 配置时使用 `-c Release`，默认使用 Debug。
- 不得无理由构建整个解决方案；优先构建本次修改涉及的项目。
- 不得默认添加 `-p:BaseOutputPath` 或重定向输出目录。

常用命令：

```powershell
# 构建项目
dotnet build <project>

# 构建解决方案
dotnet build Forge.slnx

# Release 构建
dotnet build <project> -c Release

# 发布 Native AOT（使用项目已配置的发布属性）
dotnet publish <project> -c Release
```

### PR CI 阶段

PR CI 目标为三阶段（尚未接线）：Build/Analyze/Cache Build → 在缓存构建上并行跑测试 + 覆盖率 → 覆盖率检查。

### 运行与进程锁

- `Forge.App` 必须通过 `FORGE_RUN=1` 启动，运行输出统一使用 `artifacts/run/`。

```powershell
$env:FORGE_RUN=1
dotnet run --project src/Forge.App
```

- `FORGE_RUN=1` 时**全部 `src/*` 项目**的 `bin/` 在 `artifacts/run/<项目名>/`（`src/Directory.Build.props`；`obj/` 仍在 `src/*/obj`，运行中的进程不加载它），所以运行中的 App 与它的 CLR worker 不会锁住主仓构建产物；不要在 `FORGE_RUN=1` 的 shell 里跑测试，也不要为躲锁另建整仓副本。
- 运行测试的 Shell 禁止设置 `FORGE_RUN`。
- 遇到 `MSB3027`、`MSB3026`，先检查 `Forge.App`、`dotnet` 宿主、`testhost`、`Forge.ClrWorker` 是否占用文件（按命令行匹配，不只按进程名）；确认孤儿进程后再清理，用户正在运行的进程报告阻塞，不擅自结束。
- 不得通过不断切换构建输出目录掩盖文件锁问题。
- 🧹 收工清理：删除可安全重建的缓存与本次构建产物（`bin/`、`obj/`、`artifacts/run/`），不删用户数据、用途不明的文件与 `publish` 产物；只结束自己拥有且仍在吃 CPU/内存的进程（含孤儿 `testhost`/`Forge.ClrWorker`），用户正在运行的进程按上一条报告阻塞。

## 4. 测试策略

测试以保护重要行为为目标，**只有高质量测试才能进仓。** 不达标的测试不写、不补、不“先合后修”。

### 入仓门槛

一条测试必须同时满足以下全部条件，否则不得进入仓库：
- **有回归价值**：删掉它，某个真实缺陷会重新变成静默通过。只验证当前实现的测试不写。
- **断言到点**：断言具体期望值（算出的结果、完整行、完整对象），失败信息足以定位问题；无断言、恒真断言、宽泛 `catch` 与吞异常一律不得入仓。
- **确定性**：不依赖时间、时序、网络、随机与执行顺序，不以 `sleep`/轮询等异步完成；共享可变状态必须隔离。
- **只验证外部可观察行为**：不测私有方法、不绑定实现细节，不写正确重构就会变红的测试。
- **不重复**：同一行为已被覆盖时不再加一条“更细”的副本。
- **价值密度**：不测自动属性、简单 DTO 映射、纯转发层及第三方框架自身行为。
- **异步正确**：必须 `async Task` + `await`，禁止同步阻塞；漏 `await` 的断言属静默通过，按 Critical 处置。
- 评审按 `.github/skills/test-anti-patterns/SKILL.md` 做严重度排序：新增或修改的测试存在任何 Critical/High 即拒绝入仓，Medium 必须写明留下的理由。

### 细则

- 跑测试先按路径过滤，只跑与本次改动相关的测试；全量留给跨模块改动、提交前验收或过滤未命中目标测试时。
- 新测试默认写用例驱动的 E2E；只有无法从端到端稳定验证、确实需要隔离确定性时才写单测。
- 现有单测只保留仍在保护可观察契约的；绑定实现细节的按删除规则当场删除，不补同类新单测。
- 默认不主动新增测试；核心业务变更和 Bug 修复时评估测试必要性。
- Bug 修复优先增加能够复现问题的回归测试。
- 优先覆盖公共行为、重要边界、失败、取消、并发及错误状态。
- 优先复用现有测试和手写替身，禁止过度 Mock。
- 不得为了通过测试而削弱断言或迁就错误实现。
- 删除测试必须确认其不再保护重要契约，并说明理由。
- 测试命令固定为 xUnit v3 的 native MTP 形态（`global.json` 的 `test.runner`，测试项目 `tests/Forge.App.Tests`）：`dotnet test --project tests/Forge.App.Tests --filter-class "<命名空间.类>"`；单个方法用 `--filter-method "<类.方法>"`，已构建过加 `--no-build`。
- 本仓库验证相关测试工程：`tests/Forge.Verification.GoldenChecks`、`tests/Forge.Verification.FormalChecks`、`tests/Forge.Verification.EndToEndChecks`（普通 xUnit 测试，不绑定 Spec 规则）。
- 测试质量评审遵循 `.github/skills/test-anti-patterns/SKILL.md`，严重度口径不在本文件重复维护。

## 5. 性能要求

- 性能优先，但必须保证正确性、并发安全及资源生命周期。
- 统一使用仓内 `tools/Forge.Bench`，不得另建 BenchmarkDotNet 项目。
- 热路径改动必须提供改动前后的耗时和内存分配实测数据。
- 没有实测数据不得宣称性能提升。
- 优化应关注不必要的分配、重复计算、阻塞、锁竞争及进程启动开销。
- 性能实现与基准测试实践遵循 `.github/skills/blazing-fast-dotnet/SKILL.md`。

## 6. Skills 使用

- 实现、测试、构建排错或性能工作前，读取对应 Skill。
- 测试执行按 §4 的命令与过滤口径；新增或修改测试前先按 `.github/skills/test-anti-patterns/SKILL.md` 自审。
- 涉及 UI 或 Avalonia 控件行为的测试使用 Avalonia.Headless 宿主（`tests/Forge.App.Tests` 的 `SharedUi`）。
- 涉及性能或内存分配时，同时遵循 `.github/skills/blazing-fast-dotnet/SKILL.md`。

## 7. 最终验收

主 Agent 必须独立验证，不得仅凭 Worker 声称完成就验收。

完成任务前必须确认：

- [ ] 没有未经同意的架构偏差或第三方依赖。
- [ ] 修改范围符合任务分工。
- [ ] 构建成功。
- [ ] 测试按对应 Skill 执行，结果可信。
- [ ] 完整检查本次全部改动文件。
- [ ] 热路径改动提供前后性能数据。

验收深度按改动规模分级：纯文本/提示词/描述改动至少构建相关项目并跑守护它的测试类，机械可核对项交给测试与 CI；上述清单的其余项不因此省略，但按改动实际涉及的范围核对。

未完成的事项必须明确说明，不得将未验证或未执行的工作报告为完成。

## 8. 沟通与提交

- 回复要能简单不罗嗦精确表达意图，可以举例说明能让受众马上看懂。§7 的验收清单不受句数限制。
- 不得把自己写进 git commit 的 coauthor 字段。
