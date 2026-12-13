# 托管上下文与确定性折叠（用户可读版）

> 本文是 `src/Forge.Core/Loop/SPEC.md`「托管上下文与确定性折叠」的用户向说明：模型到底看到多少历史、为什么会被折叠、原始内容去哪了、怎么找回来。实现与本文同源（`ManagedContext` / `AgentLoop.FoldAsync` / `SqliteTurnLedgerStore`），代码改动时同步本文。

**一句话**：模型的历史区不是原始对话流水，而是**每轮一条 entry** 的累加；历史过长时，最旧的 entry 被换成一段**指针块**——全程零模型调用、零摘要，原文一条不删，随时能按指针查回来。

---

## 一、模型看到的历史是什么样

一次请求的形状（与旧版相比只变历史区）：

```

[稳定前缀]  # System → # Artifacts → # 全局/项目 Agent → # Role
[工具定义]  固定段 → 条件段 → 外部段（字节稳定）
[图例]      <system-reminder>managed context: …</system-reminder>   ← 每请求一次，请求的第一条（不在视图里）
[历史区]    ← 每回合开头由 turn_ledger 重建；下面这些块字节稳定
    [--- compacted: turns 1–30 · seq 1–18640 · 30 turns · body not in context ---]  ← 折叠块（若有）：正文不在上下文里
    [--- retrieve: read_session {"scope":"turns","fromTurn":1,"toTurn":30} ---]
    [--- originals: read_session {"scope":"messages","fromSeq":1,"toSeq":18640} ---]

    user:      修复登录跳转                                ← 一轮 = 三条消息：任务（user）
    assistant: 修好了：401 现在会回跳到原页面。      ← 就是模型那一轮的回复，原样，不改写、不加标题、不裁剪
    assistant: (tool_call evidence_receipt {"turn":128})  ← harness 的记账调用（模型写不出这个角色）
    tool:      {"turn":128,"seq":"4201-4207","reads":["src/Auth/Login.cs"],"writes":["src/Auth/Guard.cs"],"failed_calls":1,"ctx":"42%"}
                                                        ← 收据：轮号、消息范围、读/改文件、spec、失败计数、轮末上下文水位
[本回合交换] user → assistant(+tool_calls) → 每个工具结果 → 插话/steering   ← 逐字完整
[承载]      (harness context follows)                                    ← 仅当有动态尾，固定 assistant 一行
[动态尾]    <forge-context>…</forge-context>                              ← 每请求临时，不落库（命名提示 / 轻量 Meter / 轮内钉选便签）
```

要点：

- **轮内基本不受影响**：本回合的每一次请求都带着本回合的真实交换（工具结果全在），不收据、不摘要；只有过回合内线时才收缩本轮（见第五节）。托管化只替换**已结束轮**的呈现。
- **轮末吸收与提问开放尾**：普通轮结束后，它的原始交换留在 `messages`（证据），进入累加上下文的只有那三条消息。但当模型停在向用户提问或等待计划审批（`awaiting_input`：`ask_user` 发起讨论或被忽略、`PlanApproval` 待批、或回复末尾向用户发问）时，这一轮（及最多连续 3 轮澄清）先留在开放尾保留完整调研工具结果与提问上下文，直到下一轮真正执行完毕（`settled`）才整体收拢成 entry；已结算 entry 的收据 `messages` 也会继续保留非跳过的 `ask_user` 选择摘要与 `seq` 指针。
- **折叠块固定三行**：第一行给轮区间、seq 区间与轮数，末尾写 `· body not in context`——**这些轮的正文已不在上下文里**，不要再凭印象复述；第二、三行（`retrieve:` 与 `originals:`）就是取回入口：前者按轮取回 entry 原文，后者按 seq 取回原始消息。
- **一条 entry 是三条消息**：任务发 `user`、回复发 `assistant`、收据发 `tool`（一个 synthetic 的 `evidence_receipt` 调用加它的结果）。这样历史区在**消息边界**上一段段可复用，而不是被拼成一整块（网关按消息块比对缓存，相邻同 role 会合并；实测同一网关下把 entry 拆开，跨轮首请求的缓存读取从 0% 升到 84%）。收据走 `tool` 是因为那是模型在协议上写不出来的角色——写在 assistant 消息里会被它照抄（实测两轮）。唯一重写历史中段的是折叠。

---

## 二、什么时候折叠、折多少

| 时点 | 用哪条线 | 做什么 |
|---|---|---|
| 回合的第一个请求前 | 触发线 τ（默认 0.85·U） | 把除最新 N 轮外的已结算轮全部折进指针块（一次折到底） |
| 回合内后续请求 | 回合内线 ε（默认与 τ 相同） | 同上；仍在线上就收缩本轮（第五节） |
| 回合内被 provider 判超长 | 无 | 折到只留最新 1 轮、本轮按阶梯收缩，重发一遍；拒绝写明了窗口就记住它、只收到放得下为止，仍不够则按原错误失败 |
| `/compact` | 不看线 | 折叠到只剩最新 N 轮 entry（默认 3） |

- **永远保留最新 N 轮**不折叠（默认 3，设置页可调 1–10），最近的来龙去脉不需要查。
- **只折已结算的轮**：正在进行的那一轮没有 entry 可折。
- **折叠区间只增不减**：`turn_ledger.folded` 是单调标记，所以同一份数据永远折出同一个形状，重开标签与同一进程看到的历史一致。
- **没有第二级**：旧算法里"裁工具输出 → 模型总结成六段摘要"的两级都已删除。压缩不再调模型、不产生任何新文本。

---

## 三、原文去哪了、怎么查

| 你要什么 | 用什么 | 参数从哪来 |
|---|---|---|
| 某几轮的 **entry 原文**（托管上下文本身） | `read_session`（`scope: turns`） | 折叠块的 `retrieve:` 行直接给出 `fromTurn`/`toTurn`；一次最多 50 轮，装不下就按条目边界分页并在末尾给 `next` 指针 |
| 某轮的**原始消息与工具输出** | `read_session`（`scope: messages`，默认） | entry 收据里的 `seq` 字段、或折叠块的 `originals:` 行；头行回显轮号，按条目边界分页（budget 与转存阈值同值，默认 32,000 字符）并给 `next` 指针，一次回答硬上限 200,000 字符 |
| 按关键词找哪一轮说过什么 | `search_session`（`scope: turns`） | 查 `turn_ledger` 的 FTS 索引（task + 回复）；命中行是 `turn 3 · seq 7-9 · 0.83: 片段`，拿到轮号与 seq 就能接上面两个入口 |
| 按关键词找哪条原始消息 | `search_session`（`scope: messages`，默认） | 命中行给 seq、score 与片段，拿 seq 就能用 `read_session` 取回整条 |
| 单条超长工具输出（超过内联上限即转存，默认 32,000 字符；`read` 用同一上限自行分页） | `read_artifact` | 工具结果末尾的收据（artifact id + 直接可抄的下一步）；`offset` 是 1-based 行号（负数从末尾数），一次最多 `OutputBudget.ReadWindowChars` 个字符，单行超窗用 `column` 续读，只能读本会话的 artifact |

链子连起来是这样：

```
折叠块  --retrieve-->  read_session {"scope":"turns","fromTurn":…,"toTurn":…}  -->  那几轮的 entry 原文
entry   --seq-->       read_session {"scope":"messages","fromSeq":…,"toSeq":…}     -->  原始消息（user/assistant/tool）
工具结果 --artifact id--> read_artifact(id, offset 行, limit 行, column) -->  超长输出的全文（负数 offset 从末尾数；单行超窗时用 column 续读）
```

**为什么可以放心折**：折叠不删任何东西，只改变"这一次请求带多少历史"。折叠块里两样东西保证不失忆——轮区间（模型按轮思考，`retrieve:` 按它取回 entry）与 seq 区间（不可变指针，`originals:` 按它取回原始消息）。

**分页与取回的边界**：读工具按**条目边界**分页——一次装不下 budget 就在边界停下，末尾附一条可直接照抄的 `next` 指针（`next: read_session {"scope":"turns","fromTurn":N}` / `next: read_session {"scope":"messages","fromSeq":N}`），绝不静默截断，也绝不把一条 entry 切成两半。单条条目自身就超过 budget 时**整体返回该条并停下**，随后由循环转存成 artifact——所以任何内容都有路可取回，不存在"拒绝后取不回"的形态。

**三个量，同一种单位（字符）**：转存阈值是用户可配的 4,000–256,000（默认 32,000，设置页可调），也是 `read`/`grep` 分页与 `read_artifact` 窗口共用的 budget（`OutputBudget`）；`read_session` 另有一次回答 200,000 字符的硬上限。数字不可互换。

---

## 四、和旧算法的区别（一眼看清）

| | 旧（已删除） | 现在 |
|---|---|---|
| 历史区内容 | 原始消息全量 | 每轮三条消息（任务 user + 回复 assistant + 收据 tool） |
| 压缩手段 | ①裁旧工具输出成收据 ②模型总结成六段摘要 | 只折叠 entry 成指针块 |
| 是否调模型 | 摘要级要调一次（还会分批） | **永不** |
| 失败形态 | 摘要被拒 → 整次压缩失败、白烧一次请求 | 折叠是本地 SQLite UPDATE + 重渲染，无外部依赖 |
| 原文去向 | `summaries` + 原文 | 原文不动；`summaries` 只被旧会话读 |
| 找回方式 | `read_history` / `search_history`（旧版） | 合并成 `read_session` / `search_session`，用 `scope` 选按轮还是按消息 |

---

## 五、代价与边界

- **一轮一个问题**：现在模型读历史是按轮的 entry，不是逐条消息。需要过程细节时必须显式 `read_session`（`messages` scope）——这是设计意图（先看结论再决定要不要回原文），但意味着"随手翻旧消息"要两次调用。
- **长回答在请求视图里也是完整的**：回复不再被裁剪——剪短的 assistant 消息是模型**没写过的过去**，它分不出哪条残缺，只会按首尾把中间补完并当真。篇幅由生成侧管（结论先行、文档型产出落 `reports/`、正文不再粘一遍），历史预算由折叠管（按轮折、折叠块只留指针），`read_session`（`turns` scope）仍是折掉那一轮的取回入口。代价：一条超长回复会在它未折叠的每一轮里实打实地占着它的字节（不再有“每轮省几百字符”那笔账）。
- **长回合靠轮内收缩、钉选与 Meter 留在窗口里**：一轮没有请求数上限，折叠又够不着正在进行的这一轮。过回合内线（或提供商判超长）时，先优先收回**确定已过期**的旧大结果（已被改写/重读的 `read`、同命令重跑前的失败 `shell`），仍在线上再把其余旧大结果与大调用参数换成「指针」（`shell`/`grep` 注记保留命令、退出码、尾行或模式/行数摘要），最后才把最早的若干步整体换成一条 `read_session` 区间注记；最新的批次（先保 4 批，4 批本身放不下再降到 2、1）、`ask_user` 问答与纯文本回复以及存储里的原文都不动，零模型调用。模型可用 `pin_context` 在本轮内钉选关键便签（入动态尾，总计 ≤ 8,000 字符）或按 `seq`/`callId` 豁免指定结果免于收缩（≤ 24,000 字符，硬溢出时可突破以保窗），轮末自动清空不落库；步数 ≥ 10、上下文达可用预算 50% 或已发生收缩时，动态尾还会附一行轻量 Meter 反馈水位、步数与耗时。提供商拒绝时若写明了窗口，这个 Agent 实例此后按它算预算，不再撞同一堵墙（只在内存里，重开会话后重新从目录窗口开始）。规则见 forge-core-loop「轮内收缩」「轮内钉选」「轮内轻量 Meter」「轮内溢出」。
- **撞窗口时折得更狠**：回合内被 provider 判超长时，折叠降到**只留最新 1 轮**（普通折叠仍按设置的 N 轮），折完重发一次；折不动才以原错误失败。
- **每轮一次重建**：回合开始时一次 `turn_ledger.ListLiveAsync` + 渲染（已折叠的行不读文本列；`Forge.Bench` 的 `turnledger.reload`，500 轮、490 轮已折叠：改前 p50 25.6 ms、3.79 MB/次，改后 5.7 ms、0.52 MB/次，同一台机器同一次会话内先后测；`agentloop.dynamic` 只覆盖请求构造路径）。换来的是"同进程与重开标签看到同一份历史"。
- **旧会话**：功能上线前的库没有 ledger 行，继续走 `summaries` 摘要视图 + 原始尾部；新会话不再写摘要。
- **规则**：折叠块不聚合任何内容，只留范围与两个指针——聚合"做完了什么"会变成变相摘要，是这条设计明确拒绝的东西。entry 也不承载"每轮记忆字段"：折叠块不聚合、不摘要，要留下的持久信息由那一轮的回复本身与仓库（SPEC / TODO / `reports/`）承担。
