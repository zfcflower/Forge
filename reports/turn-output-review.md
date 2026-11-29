# 会话轮内工具输出与回复：实现评审

范围：`Forge.Core/Agents`（AgentLoop、ManagedContext、ManagedTools、TurnLedgerEvidence、RetrievalTools）、`Forge.Abstractions/TurnLedger.cs`、`Forge.IO/Tools` 的有界输出，对照 `Docs/02`、`Docs/16`。只读评审：未跑 dotnet、未做新测量，耗时数字全部取自 Docs/16 §五。

## 结论

设计方向合理：轮内逐字、轮末吸收、折叠单调且确定、收据走 tool 角色防模仿、消息边界对缓存友好、`ContextTokens` 用真实 usage 加增量估算。问题集中在三处：**轮内没有兜底**、**回复/收据的几处实现与 SPEC 自述不符**、**每轮重建读全表**。

## 按优先级的发现

### P1 正确性

**1. 回复提取会静默丢内容** — `TurnLedger.cs:174-180`
`UnwrapConclusion` 取"最后一个独占一行的 `**Conclusion**:`"之后的文本，之前全部丢弃；还会从任意位置删除 `<evidence…>` / `<!-- evidence`。收据已移到 tool 角色，harness 不再写这两种标记，这是前两版形态的遗留，且与 SPEC "回复原样、不改写"矛盾。模型自然写出 `**Conclusion**:` 行（总结类回答很常见）时，前文被丢；回复里讨论 `<evidence>` 标签时被改写。
**建议**：整体删除 `UnwrapConclusion`/`ConclusionLabel`/`LastOwnLine`/`StripReceipts`，settle 直接 `Trim()`；同步删 `Core/SPEC.md`、`App/SPEC.md` 里对应句子；加一条回归：含 `**Conclusion**:` 行的回复原样入账。（AGENTS §1 死代码当场删。）

**2. 中断轮与完成轮在上下文里不可区分，且两种口径** — `AgentLoop.cs:221,299,360,378,1222`
- 正常结束：entry 回复 = 最后一条 assistant 文本。
- 取消/失败/轮上限/无进展：entry 回复 = `RunText`，即所有请求的 delta **直接拼接**（无分隔，"我先读文件。好，现在改…"粘连），并作为 assistant 的"答案"进入后续每一轮。账本状态只有 `Pending/Settled`，模型看不出那是半截话。
**建议**：收据加 `"end":"cancelled|failed|limit|stalled"`（正常省略，正常轮字节不变）；异常轮同样只取最后一条 assistant 消息，或按请求边界用 `\n\n` 拼。`NoEvidenceText` 已有 `[stopped: …]` 先例。**改收据 schema，需先征得同意。**

**3. 轮内没有兜底：预算是软渐缩，不是上限** — `AgentLoop.cs:1606-1627,1042-1054`
`InlineAllowance` 有 4000 字符地板；一个批次 N 个并行调用各拿 ≥4000，`MaxTurns=100`，预算花完后每次请求仍在增长。紧急折叠只折**已结算轮**，"本回合自身超窗口"直接按原错误失败。长 agent 轮（正是 Forge 的主场景）没有最后一道闸。
**建议**：在紧急线 ε 上加一级确定性的"轮内结果收回"：从本轮最旧的 tool result 起，替换成 `[result moved: read_history(from_seq=a, to_seq=b)]` 指针（原文已在 store，零模型调用，与"只留指针、不摘要"一致），保留最新 K 条；只在 ε 或 overflow 重发前触发，一次性破缓存。**这改变"轮内逐字不裁剪"的契约，需先征得同意并更新 SPEC。**

### P2 预算失准

**4. 预算按字符、不按 token** — `AgentOptions.cs:75`
64,000 字符对拉丁文约 16k token，对中文约 40k token（Docs/02 §2.11 自己用的就是 4 vs 1.6 字符/token 的加权）。
**建议**：用现有 `ITokenCounter` 的字符类别加权估算，预算改成窗口比例（如 `U` 的 15%）而不是常量。

**5. `read_artifact` 绕过预算，且比被收回的结果更大** — `RetrievalTools.cs:29`、`AgentLoop.cs:1633-1654`
`read_artifact` 不计预算、不读 `InlineBudgetChars`，固定 32k 窗口；而 `read` 预算耗尽后只给 4k。spill 说明又把模型指向 `read_artifact offset 1`。预算耗尽后的路径是"2k 预览 + 一次 32k 读回"，比直接内联还大。`AddedChars` 也只算 `TextBlock`，工具图片不计。
**建议**：`read_artifact` 的窗口取 `min(32k, InlineBudgetChars)`（下限 4k）；图片按估算 token 计入。

### P2 效率

**6. 每轮 `ListAsync` 读全表全列，含已折叠行全文** — `SqliteTurnLedgerStore.cs:206-225`、`AgentLoop.cs:948,993`
Docs/16 实测 500 轮、490 轮已折叠：读库 7.7 ms / 3.8 MB，随总轮数线性增长。折叠块只需要 `MIN/MAX(turn_sequence, from_seq, to_seq)` 与 `COUNT`。一次触发折叠的轮次要读 3 次（FoldIfNeeded→FoldAsync、ReloadManaged 两次）。`read_context` 也是读全表再内存过滤出 ≤50 轮。
**建议**：`ListLiveAsync` = 未折叠行全列 + 折叠行聚合一条；`ListRangeAsync(from,to)` 给 `read_context`；`FoldAsync` 用 COUNT/聚合判断。改动前后用 `Forge.Bench` 的 `turnledger.reload` 出数据（AGENTS §6）。

**7. 收据里 `reads` 价值低、占字节，而 `writes` 会漏报** — `TurnLedgerEvidence.cs:20-95`、`ManagedContext.cs:78-81`
- `reads` 最多 50 路径/轮，在每个未折叠轮里重复背；超 50 的静默丢弃，不像 `messages` 有 `more` 计数。
- `move` 只记目标，源路径的消失不记；`bash` 造成的改动（`sed -i`、格式化、`git checkout`）完全不在 `writes` 里，而模型把它当权威。
**建议**：`reads` 封顶约 10 加 `"readsMore":n`；`writes` 计入 `move` 的源；本轮跑过非只读 `bash` 时收据加 `"shell":n`，提示可能有未列出的改动。

### P3

**8. spill 断崖**：31,999 字符全文内联，32,001 字符只留 2,000 预览（`ArtifactThresholdChars=32000`）。可把默认降到约 16k，需基准数据后再定，非必须。

**9. 轮中叙述不进 entry**（带 tool call 的 assistant 文本）：这是取舍，正确；前提是最终回复自包含关键发现，近期"结论先行"的提示词改动已覆盖，不建议改代码。

## 建议顺序

1（删遗留，最小改动）→ 6（有实测依据）→ 5 + 4（预算对齐）→ 7 → 2（待同意）→ 3（待同意）。

## 需要先征得同意的项（AGENTS §1）

- #2 收据 schema 加字段。
- #3 改变"轮内逐字不裁剪"的 SPEC 契约。

## 实施结果

| # | 状态 | 说明 |
|---|---|---|
| 1 | 完成 | 删除 `UnwrapConclusion` 及其标签/收据剥离；settle 只 `Trim()`；加回归测试 |
| 6 | 完成 | `ListLiveAsync`（折叠行不读文本）+ `ListRangeAsync`（`read_context`）；`turnledger.reload` p50 25.6 → 5.7 ms，3.79 → 0.52 MB/次（同机先后测）。`agentloop.dynamic` 的 1 KiB 验收在 HEAD 上就是 MISS（1,362 B/请求），改后 1,249 B/请求，未恶化 |
| 5 | 完成 | `read_artifact` 窗口取 `min(32k, 额度)`；仍不计入用量（沿用原设计） |
| 4 | 完成 | 预算改为 token（`TurnToolOutputTokens` 默认 16,000）；图片按固定成本计入 |
| 7 | 完成（与原建议有出入） | `reads` 封顶 10 + `readsMore`；`move` 源路径计入 `writes`。**没有**加 `bash` 计数键：需要改表结构，改为在图例里写明“bash 改的文件不在 writes 里” |
| 2 | 完成 | 状态扩为 `cancelled/failed/limit/stalled`（文本列，无需迁移），收据 `end` 键；异常轮回复与正常轮同口径（最后一个说过话的请求），不再首尾拼接；顺带修了无进展收尾把同一段话存两遍 |
| 3 | 完成 | `TurnResultElision`：紧急线 / 超长重发时把本回合最旧的大结果换成“首行 + read_history 指针”，最新 4 批不动，存储不动 |
| 8 | 完成 | 不自限长度工具的转存阈值 32k → 16k（自限工具仍 32k 分页）。依据与局限见 `Core/SPEC.md`「转存阈值」：186 条真实工具结果重放，最优阈值随读回概率 p 从 4k 移到 32k，无处处最优；最小最大遗憾是 12k，取 16k 为折中；p 未测量，待 `turn tools` 日志积累后复估 |

验证：`Forge.App.Tests` 全量 975 通过（在 `forge-work/work4` 的副本里跑，副本已删）。主仓库里未跟踪的 `tests/Forge.App.Tests/FileTreeViewTests.cs` 缺 `using Avalonia;`（`Point` 解析不了），会让主仓库的测试项目编不过——不是本次改动，没动它。
