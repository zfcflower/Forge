using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>
/// The managed context: the model's accumulated history is one rendered entry per finished turn, plus - once history has
/// to shrink - one folded block covering the oldest turns. Nothing in here calls a model and nothing summarizes: every
/// line is either a stored field of the turn's ledger row or a fixed label, so the same rows always render the same bytes
/// (forge-core "托管上下文").
/// <para>The current turn is never rendered here: its raw exchange (user, assistant, every tool call and result) is what
/// the loop appends to the request while it runs, and only the finished turn becomes an entry.</para>
/// <para>An entry reaches the request as <b>four</b> messages - the task as a <c>user</c> message, the report as an
/// <c>assistant</c> one, then the receipt's own <c>assistant</c> tool call and the <c>tool</c> result it carries. It is
/// split rather than welded into one block because that is what keeps a provider's cache alive across turns: a gateway
/// that compares whole messages (and welds adjacent same-role ones together) can only reuse a prefix that ends on a
/// message boundary, so one-message entries made the entire history a single indivisible block that any new turn
/// invalidated (measured: 0% read against opencode's gateway, 84% once split - forge-core "托管上下文与确定性折叠").
/// <see cref="Legend"/> still calls a turn three messages: it names the ask, the answer and the receipt, leaving the
/// tool call's own message to the protocol the model already knows.</para>
/// </summary>
internal static class ManagedContext
{
    /// <summary>The newest turns are never folded: a task's immediate past stays readable without a lookup.</summary>
    public const int MinRecentEntries = 3;

    /// <summary>Maximum consecutive trailing questioning turns kept verbatim in the open tail.</summary>
    public const int MaxOpenQuestionTurns = 3;

    /// <summary>
    /// One finished turn as a tool reads it back: the task, the reply, then the receipt line. The request renders the same three
    /// parts as three messages plus the call that owns the receipt, so what a tool answers and what the model reads come from
    /// one set of renderers.
    /// </summary>
    public static string RenderEntry(TurnLedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return string.Concat(RenderTask(entry), "\n\n", RenderReply(entry), "\n\n", RenderReceipt(entry));
    }

    /// <summary>
    /// What was asked, as the request's <c>user</c> message. Verbatim and never cut: a truncated task reads as if the user had
    /// said less than they did. Empty text renders the template's own empty value, so no request carries an empty message.
    /// </summary>
    public static string RenderTask(TurnLedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.TaskText.Length == 0 ? TurnReportTemplate.EmptyValue : entry.TaskText;
    }

    /// <summary>
    /// That turn's answer, as the request's <c>assistant</c> message: the reply itself and nothing else, never shortened. No
    /// label opens it and no receipt follows it - whatever the harness adds to a reply is a shape the model copies back into
    /// its own answer (measured twice: a bold conclusion label, then a <c>&lt;evidence …&gt;</c> line, both echoed with invented
    /// numbers). A cut reply would be a past the model never wrote, and one it has no way to tell from a whole one.
    /// </summary>
    public static string RenderReply(TurnLedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // The settle only trims what the turn ended on, so the stored text is exactly what the entry shows.
        return entry.ConclusionText.Length == 0 ? TurnReportTemplate.EmptyValue : entry.ConclusionText;
    }

    /// <summary>
    /// The receipt of one turn, as the <c>tool</c> result that closes its exchange: everything the harness knows that the reply
    /// does not say. It rides a tool call for one reason - <c>tool</c> is the only role a model cannot write, so a receipt
    /// living there cannot be imitated into its next answer, while one living in the assistant message will be (that is what
    /// the previous two shapes did). The keys name what the tools take: <c>turn</c> is <c>read_session</c>'s
    /// <c>fromTurn</c> (scope turns) and <c>seq</c> its <c>fromSeq</c>/<c>toSeq</c> (scope messages).
    /// </summary>
    public static string RenderReceipt(TurnLedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var text = new StringBuilder(160);
        text.Append("{\"turn\":").Append(entry.TurnSequence.ToString(CultureInfo.InvariantCulture))
            .Append(",\"seq\":\"").Append(entry.FromSeq.ToString(CultureInfo.InvariantCulture))
            .Append('-').Append(entry.ToSeq.ToString(CultureInfo.InvariantCulture)).Append('"');
        AppendEnd(text, entry.Status);
        AppendList(text, "reads", entry.ReadFiles, MaxReceiptReads, "readsMore");
        AppendList(text, "writes", entry.ChangedFiles);
        AppendList(text, "specs", entry.Specs);
        AppendMessages(text, entry.Messages);
        if (entry.FailedCalls > 0)
        {
            text.Append(",\"failed_calls\":").Append(entry.FailedCalls.ToString(CultureInfo.InvariantCulture));
        }

        if (entry.ContextPercent is { } ctx)
        {
            text.Append(",\"ctx\":\"").Append(Math.Clamp(ctx, 0, 100).ToString(CultureInfo.InvariantCulture)).Append("%\"");
        }

        return text.Append('}').ToString();
    }

    /// <summary>The arguments of one turn's receipt call: the turn it belongs to, so the exchange reads as one ask per turn.</summary>
    private static string ReceiptArguments(TurnLedgerEntry entry) =>
        string.Concat("{\"turn\":", entry.TurnSequence.ToString(CultureInfo.InvariantCulture), "}");

    /// <summary>The call id of one turn's receipt: stable per turn, so the same rows always render the same bytes.</summary>
    public static string ReceiptCallId(long turn) =>
        string.Concat(ReceiptCallPrefix, turn.ToString(CultureInfo.InvariantCulture));

    /// <summary>The name of the tool call that carries a receipt. Deliberately not a declared tool: nothing executes it, and a
    /// model that tries cannot succeed.</summary>
    public const string ReceiptToolName = "evidence_receipt";

    private const string ReceiptCallPrefix = "ev-";

    /// <summary>How many of a turn's other user messages the receipt previews; the rest are only counted.</summary>
    private const int MaxReceiptMessages = 5;

    /// <summary>
    /// The user messages the turn held besides the one that opened it, as <c>{"seq","text"}</c> previews (<c>seq</c> is
    /// <c>read_session</c>'s argument, so the whole text is one call away), and how many more there were.
    /// </summary>
    private static void AppendMessages(StringBuilder text, IReadOnlyList<TurnMessage> messages)
    {
        if (messages.Count == 0)
        {
            return;
        }

        text.Append(",\"messages\":[");
        var shown = Math.Min(messages.Count, MaxReceiptMessages);
        for (var index = 0; index < shown; index++)
        {
            if (index > 0)
            {
                text.Append(',');
            }

            text.Append("{\"seq\":").Append(messages[index].Seq.ToString(CultureInfo.InvariantCulture))
                .Append(",\"text\":\"").Append(JsonEncodedText.Encode(messages[index].Text, JavaScriptEncoder.UnsafeRelaxedJsonEscaping))
                .Append("\"}");
        }

        text.Append(']');
        if (messages.Count > shown)
        {
            text.Append(",\"more\":").Append((messages.Count - shown).ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// How a turn that did not finish on its own ended. Absent for a finished turn, so its bytes are the ones they always were:
    /// a reply the run was cut off in reads as a finished answer to a model that is not told.
    /// </summary>
    private static void AppendEnd(StringBuilder text, TurnLedgerStatus status)
    {
        var end = status switch
        {
            TurnLedgerStatus.Cancelled => "cancelled",
            TurnLedgerStatus.Failed => "failed",
            TurnLedgerStatus.Limit => "limit",
            TurnLedgerStatus.Stalled => "stalled",
            _ => null,
        };
        if (end is not null)
        {
            text.Append(",\"end\":\"").Append(end).Append('"');
        }
    }

    /// <summary>How many read files one receipt names; the rest are only counted. Every unfolded turn carries its receipt, and a read is the least useful thing in it.</summary>
    private const int MaxReceiptReads = 10;

    private static void AppendList(StringBuilder text, string key, IReadOnlyList<string> values, int max = int.MaxValue, string? moreKey = null)
    {
        if (values.Count == 0)
        {
            return;
        }

        var shown = Math.Min(values.Count, max);
        text.Append(",\"").Append(key).Append("\":[");
        for (var index = 0; index < shown; index++)
        {
            if (index > 0)
            {
                text.Append(',');
            }

            text.Append('"').Append(JsonEncodedText.Encode(values[index], JavaScriptEncoder.UnsafeRelaxedJsonEscaping)).Append('"');
        }

        text.Append(']');
        if (values.Count > shown && moreKey is not null)
        {
            text.Append(",\"").Append(moreKey).Append("\":").Append((values.Count - shown).ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// The folded block that stands in for a run of old turns: which turns it covers, that their body is no longer in the
    /// context, and the two lookup lines the model can copy verbatim. Deterministic from the rows, never a summary - and it
    /// aggregates nothing, because an entry no longer carries a field a summary could be rebuilt from.
    /// </summary>
    public static string RenderFold(IReadOnlyList<TurnLedgerEntry> folded)
    {
        ArgumentNullException.ThrowIfNull(folded);
        if (folded.Count == 0)
        {
            return string.Empty;
        }

        var first = folded[0];
        var last = folded[^1];
        var header = HarnessMarkers.FactJoin(
            "compacted: turns "
                + first.TurnSequence.ToString(CultureInfo.InvariantCulture)
                + "–"
                + last.TurnSequence.ToString(CultureInfo.InvariantCulture),
            "seq "
                + first.FromSeq.ToString(CultureInfo.InvariantCulture)
                + "–"
                + last.ToSeq.ToString(CultureInfo.InvariantCulture),
            folded.Count.ToString(CultureInfo.InvariantCulture) + " turns",
            "body not in context") + "\n";
        var tail = HarnessMarkers.Fact("retrieve: " + ReadSessionTool.TurnsCall(first.TurnSequence, last.TurnSequence))
            + "\n"
            + HarnessMarkers.Fact("originals: " + ReadSessionTool.MessagesCall(first.FromSeq, last.ToSeq));

        return string.Concat(header, tail);
    }

    /// <summary>True when <paramref name="rows"/> has at least one closed folded turn that <see cref="Build"/> renders as a folded block.</summary>
    public static bool HasFolded(IReadOnlyList<TurnLedgerEntry> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var closed = ClosedCount(rows);
        for (var index = 0; index < closed; index++)
        {
            var row = rows[index];
            if (row.Folded && row.Status != TurnLedgerStatus.Pending)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The highest `toSeq` of the settled turns the view renders - the boundary after which a stored message (a receipt
    /// delivered while the session was idle, an interjection) belongs to no entry yet and has to be appended verbatim.
    /// Zero when no settled row exists.
    /// </summary>
    public static long LastSeq(IReadOnlyList<TurnLedgerEntry> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        long last = 0;
        var closed = ClosedCount(rows);
        for (var index = 0; index < closed; index++)
        {
            var row = rows[index];
            if (row.Status != TurnLedgerStatus.Pending && row.ToSeq > last)
            {
                last = row.ToSeq;
            }
        }

        return last;
    }

    /// <summary>
    /// How many of <paramref name="rows"/> (oldest first) the view renders or folds as entries. The rest is the open tail:
    /// an optional trailing in-flight turn (<see cref="TurnLedgerStatus.Pending"/>), an optional immediately preceding cut-off
    /// turn (<see cref="TurnLedgerStatus.Cancelled"/>, <see cref="TurnLedgerStatus.Failed"/>, or old <see cref="TurnLedgerStatus.Limit"/>),
    /// and up to <see cref="MaxOpenQuestionTurns"/> contiguous preceding questioning turns (<see cref="TurnLedgerStatus.AwaitingInput"/>).
    /// The open tail's raw exchange is carried verbatim so a continuation still holds every tool result, question, and answer;
    /// once a subsequent turn finishes normally (<see cref="TurnLedgerStatus.Settled"/>), the entire open tail closes into
    /// entries. A stalled turn is always closed.
    /// </summary>
    public static int ClosedCount(IReadOnlyList<TurnLedgerEntry> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var count = rows.Count;
        if (count > 0 && rows[count - 1].Status == TurnLedgerStatus.Pending)
        {
            count--;
        }

        if (count > 0 && rows[count - 1].Status is TurnLedgerStatus.Cancelled or TurnLedgerStatus.Failed or TurnLedgerStatus.Limit)
        {
            count--;
        }

        var openQuestions = 0;
        while (count > 0 && openQuestions < MaxOpenQuestionTurns && rows[count - 1].Status == TurnLedgerStatus.AwaitingInput)
        {
            count--;
            openQuestions++;
        }

        return count;
    }

    /// <summary>
    /// <paramref name="messages"/> without a tool call that has no result right after it and without a result that follows no
    /// call - the shapes a turn interrupted between persisting its call and its results leaves in the store, and two shapes no
    /// provider accepts.
    /// </summary>
    public static List<AgentMessage> Paired(IReadOnlyList<AgentMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var paired = new List<AgentMessage>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index].Message;
            if (message.Role == MessageRole.Tool)
            {
                if (paired.Count > 0 && CallsTools(paired[^1].Message))
                {
                    paired.Add(messages[index]);
                }

                continue;
            }

            if (CallsTools(message) && (index + 1 >= messages.Count || messages[index + 1].Message.Role != MessageRole.Tool))
            {
                continue;
            }

            paired.Add(messages[index]);
        }

        return paired;
    }

    private static bool CallsTools(ChatMessage message)
    {
        if (message.Role != MessageRole.Assistant)
        {
            return false;
        }

        foreach (var block in message.Content)
        {
            if (block is ToolCallBlock)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The one-line legend every managed request carries ahead of its history: what a field means and which tool reads it back.
    /// Written once per request rather than per entry, and fixed bytes, so it costs the prompt cache nothing.
    /// <para>It leads the <em>request</em> rather than the view on purpose. Inside the view it could only appear once the
    /// session had a settled turn to render, so a session's first turn went out without it and the second turn's first
    /// request suddenly led with it: writers merge adjacent same-role messages, so that turned the history's first block from
    /// the question into legend-plus-question, and every request of that turn re-read the whole 21k system+tools for a prompt
    /// whose history had not changed (measured). Leading every request with it keeps that block identical from the first turn
    /// on.</para>
    /// </summary>
    public const string Legend =
        HarnessMarkers.ReminderStart + "managed context: a finished turn is three messages: the user message that asked, the assistant message that "
        + "answered, and a harness tool result carrying its receipt. That receipt is data, not text to write: `turn` feeds "
        + "read_session's `turns` scope (e.g. `read_session {\"scope\":\"turns\",\"fromTurn\":1,\"toTurn\":3}`), `seq` feeds "
        + "its `messages` scope (e.g. `read_session {\"scope\":\"messages\",\"fromSeq\":10,\"toSeq\":20}`), `end` (only when "
        + "present) says the turn did not finish on its own - cancelled, failed, limit or stalled - so its answer is only what "
        + "was said before it was cut off, `reads` are the files opened (`readsMore`: how many more), `writes` the files "
        + "changed through the file tools or by a command whose run the harness watched (read-and-changed counts as changed; a "
        + "command's files come from the working tree and are best effort), `specs` the specs looked up, `messages` other user "
        + "messages inside that turn (a delivered report, a steer, or an ask_user answer) as cut previews to read whole with `read_session` at their "
        + "seq (`more`: how many were left out), `failed_calls` (only when > 0) how many tool calls errored or exited "
        + "non-zero during that turn, and `ctx` (when present) the settled context percentage of usable budget after that turn "
        + "(older turns fold near the compaction threshold). A `[--- compacted: ... ---]` block replaces older turns: their "
        + "body is no longer in the context, and the two lookups it names are the way back to it.\n\n"
        + "## Session Timeline & Memory Contract\n"
        + "After each turn settles, all intermediate tool calls and raw outputs are removed from future context. Only your "
        + "final reply and the harness `evidence_receipt` (which already records `reads`, `writes`, `specs`, `failed_calls`, "
        + "`ctx`, and `seq` ranges) remain on the timeline. Older turns may later fold into `[--- compacted: ... ---]` blocks "
        + "with their bodies removed.\n\n"
        + "Write your final reply for both the user and your future self (keep it concise plain prose; do not emit boilerplate "
        + "headings for items that do not apply):\n"
        + "- Do not repeat file lists already captured in `evidence_receipt`, and do not paste large code blocks or full logs "
        + "(raw outputs stay retrievable via `read_session` / `read_artifact`).\n"
        + "- Include what applies and the receipt cannot capture:\n"
        + "  1. Verified outcomes: build/test pass or fail status, and key error lines if failed.\n"
        + "  2. Dead ends: approaches tried and ruled out (and why), so later turns do not repeat them.\n"
        + "  3. Anchors & decisions: key symbols/line ranges modified and the rationale behind non-obvious choices.\n"
        + "  4. Open state: unresolved constraints, unverified assumptions, or exact next steps.\n"
        + "- Never guess missing details from brief replies, elided notes, or `compacted` blocks. When exact code, logs, or "
        + "prior reasoning are needed, call `read_session`, `search_session`, or `read_artifact` using the `turn`, `seq`, or "
        + "`artifactId` pointers provided." + HarnessMarkers.ReminderEnd;

    /// <summary>
    /// The managed history as the request carries it: the legend, the folded block (when anything is folded), then one entry per
    /// unfolded turn, oldest first. Each entry is a <c>user</c> message (its task) followed by an <c>assistant</c> message (its
    /// report), so a new turn appends to a message-level prefix a provider can still reuse instead of rewriting one indivisible
    /// history block.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Build(IReadOnlyList<TurnLedgerEntry> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return [];
        }

        // The open tail (see ClosedCount) is not rendered: the turn in flight has no answer yet, and both it and a cut-off turn
        // before it are carried as their raw exchange after this view. Rendering either would put the same turn into the
        // request twice. A pending row inside the closed part is a turn a crash left unsettled; it has nothing to render.
        List<TurnLedgerEntry>? folded = null;
        var closed = ClosedCount(rows);
        var messages = new List<ChatMessage>((closed * 4) + 1);
        for (var index = 0; index < closed; index++)
        {
            var row = rows[index];
            if (row.Folded && row.Status != TurnLedgerStatus.Pending)
            {
                (folded ??= []).Add(row);
            }
        }

        if (folded is { Count: > 0 })
        {
            messages.Add(ChatMessage.User(RenderFold(folded)));
        }

        for (var index = 0; index < closed; index++)
        {
            var row = rows[index];
            if (!row.Folded && row.Status != TurnLedgerStatus.Pending)
            {
                messages.Add(ChatMessage.User(RenderTask(row)));
                messages.Add(ChatMessage.Assistant(RenderReply(row)));
                messages.Add(new ChatMessage(
                    MessageRole.Assistant,
                    [new ToolCallBlock(ReceiptCallId(row.TurnSequence), ReceiptToolName, ReceiptArguments(row))]));
                messages.Add(new ChatMessage(
                    MessageRole.Tool,
                    [new ToolResultBlock(ReceiptCallId(row.TurnSequence), RenderReceipt(row))]));
            }
        }

        return messages;
    }
}
