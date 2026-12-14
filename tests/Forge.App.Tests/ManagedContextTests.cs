using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The managed context: what the model's history is made of once the ledger has rows. One test per promise - one entry per
/// finished turn, raw tool traffic gone from the next turn, folding that only ever absorbs older turns, and the two tools
/// that lead back to a folded range.
/// </summary>
public sealed class ManagedContextTests : IDisposable
{
    private const string Answered = "The task is done.";

    private readonly string workspace = TempDirectories.Create("forge-managed-");

    public void Dispose() => TempDirectories.Delete(workspace);

    /// <summary>A ledger the loop can read back: rows are created by begin/settle, folding flips the flag, search is exact-prefix.</summary>
    private sealed class SeededLedger : ITurnLedgerStore
    {
        public List<TurnLedgerEntry> Rows { get; } = [];

        public int Folds { get; private set; }

        public Task<long> BeginAsync(TurnLedgerBegin begin, CancellationToken ct)
        {
            var turn = begin.TurnSequence ?? (Rows.Count == 0 ? 1 : Rows.Max(row => row.TurnSequence) + 1);
            if (Rows.All(row => row.TurnSequence != turn))
            {
                Rows.Add(new TurnLedgerEntry(
                    begin.SessionId, turn, TurnLedgerStatus.Pending,
                    begin.TaskText, string.Empty, [], [], [], [],
                    begin.FromSeq, 0, 0, begin.ProviderId, begin.Model, begin.AgentKind, begin.AgentDepth, false,
                    begin.StartedAt, begin.StartedAt));
            }

            return Task.FromResult(turn);
        }

        public Task CompleteAsync(TurnLedgerCompletion completion, CancellationToken ct)
        {
            var turn = completion.TurnSequence ?? (Rows.Count == 0 ? 1 : Rows.Max(row => row.TurnSequence) + 1);
            var index = Rows.FindIndex(row => row.TurnSequence == turn);
            var opened = completion.Opened;
            var row = new TurnLedgerEntry(
                completion.SessionId,
                turn,
                completion.Status,
                index >= 0 ? Rows[index].TaskText : opened?.TaskText ?? string.Empty,
                completion.ConclusionText,
                completion.Evidence.ReadFiles,
                completion.Evidence.ChangedFiles,
                completion.Evidence.Specs,
                completion.Evidence.Messages,
                completion.Evidence.FromSeq,
                completion.Evidence.ToSeq,
                completion.AnswerSeq,
                opened?.ProviderId,
                opened?.Model,
                opened?.AgentKind,
                opened?.AgentDepth ?? 0,
                index >= 0 && Rows[index].Folded,
                completion.EndedAt,
                completion.EndedAt,
                completion.Evidence.FailedCalls,
                completion.ContextPercent);
            if (index >= 0)
            {
                Rows[index] = row;
            }
            else
            {
                Rows.Add(row);
            }

            return Task.CompletedTask;
        }

        // Like the real store: a folded row keeps its numbers and loses its text.
        public Task<IReadOnlyList<TurnLedgerEntry>> ListLiveAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnLedgerEntry>>(
                [.. Rows.Where(row => row.SessionId == sessionId).OrderBy(row => row.TurnSequence)
                    .Select(static row => row.Folded
                        ? row with { TaskText = string.Empty, ConclusionText = string.Empty, ReadFiles = [], ChangedFiles = [], Specs = [], Messages = [] }
                        : row)]);

        public Task<IReadOnlyList<TurnLedgerEntry>> ListRangeAsync(string sessionId, long fromTurn, long? toTurn, int maxTurns, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnLedgerEntry>>(
                [.. Rows
                    .Where(row => row.SessionId == sessionId && row.TurnSequence >= fromTurn && row.TurnSequence <= (toTurn ?? long.MaxValue))
                    .OrderBy(row => row.TurnSequence)
                    .Take(maxTurns)]);

        public Task<TurnLedgerEntry?> GetAsync(string sessionId, long turnSequence, CancellationToken ct) =>
            Task.FromResult(Rows.FirstOrDefault(row => row.SessionId == sessionId && row.TurnSequence == turnSequence));

        public Task<TurnLedgerPage> ListPageAsync(string sessionId, long beforeTurnSequence, int maxTurns, CancellationToken ct)
        {
            var all = Rows.Where(row => row.SessionId == sessionId).OrderBy(row => row.TurnSequence).ToArray();
            var below = all.Where(row => row.TurnSequence < beforeTurnSequence).ToArray();
            var page = below.TakeLast(maxTurns).ToArray();
            return Task.FromResult(new TurnLedgerPage(page, below.Length > page.Length, all.Length));
        }

        public Task<IReadOnlyList<TurnLedgerHit>> SearchAsync(string sessionId, string query, int limit, CancellationToken ct)
        {
            var hits = Rows
                .Where(row => row.SessionId == sessionId && row.ConclusionText.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(limit)
                .Select(row => new TurnLedgerHit(row.TurnSequence, 1, row.ConclusionText))
                .ToArray();
            return Task.FromResult<IReadOnlyList<TurnLedgerHit>>(hits);
        }

        public Task<IReadOnlyList<TurnRange>> ListRangesAsync(string sessionId, long fromSeq, long toSeq, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TurnRange>>([]);

        public Task MarkFoldedAsync(string sessionId, long throughTurn, CancellationToken ct)
        {
            Folds++;
            for (var index = 0; index < Rows.Count; index++)
            {
                if (Rows[index].SessionId == sessionId && Rows[index].TurnSequence <= throughTurn && !Rows[index].Folded)
                {
                    Rows[index] = Rows[index] with { Folded = true };
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>A finished turn of this session, ready to be folded or read back.</summary>
        public void Seed(string sessionId, long turn, string task, string conclusion, long fromSeq, long toSeq)
        {
            Rows.Add(new TurnLedgerEntry(
                sessionId, turn, TurnLedgerStatus.Settled,
                task, conclusion, [$"src/File{turn}.cs"], [$"src/Edited{turn}.cs"], ["forge-core"], [], fromSeq, toSeq, toSeq,
                "test", "test-model", "Root", 0, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        }
    }

    /// <summary>A session store that numbers messages like the real one, so "seq past the last settled turn" is testable.</summary>
    private sealed class NumberedStore : ISessionStore
    {
        private readonly List<(long Seq, ChatMessage Message)> messages = [];
        private long next = 100;

        public long Append(string sessionId, ChatMessage message)
        {
            var seq = next++;
            messages.Add((seq, message));
            return seq;
        }

        public Task<long> AppendAsync(string sessionId, ChatMessage message, TokenUsage? usage, CancellationToken ct) =>
            Task.FromResult(Append(sessionId, message));

        public async IAsyncEnumerable<StoredMessage> ReadAsync(
            string sessionId,
            long fromSeq,
            long? toSeq,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            foreach (var (seq, message) in messages.ToArray())
            {
                if (seq >= fromSeq && (toSeq is not { } end || seq <= end))
                {
                    yield return new StoredMessage(seq, message, null, DateTimeOffset.UnixEpoch);
                }
            }
        }

        public Task<long> LastSeqAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(messages.Count == 0 ? 0 : messages[^1].Seq);

        public Task<SessionInfo> CreateSessionAsync(string workspacePath, string title, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct) => Task.FromResult<SessionInfo?>(null);

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string? workspacePath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionInfo>>([]);

        public Task PutSummaryAsync(SummaryRecord summary, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<SummaryRecord>> GetSummariesAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SummaryRecord>>([]);

        public Task<IReadOnlyList<SearchHit>> SearchAsync(string sessionId, string query, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SearchHit>>([]);
    }

    /// <summary>Answers each request with the scripted message and records what it was handed. `promptTokens` is what the fake
    /// reply reports as its prompt size: a compaction measures the context against the last real prompt first, so a test that
    /// cares about a measured shrinkage has to report a realistic one.</summary>
    private sealed class ScriptedProvider(Func<int, ChatMessage> script, int promptTokens = 10) : IChatProvider
    {
        private int calls;

        public List<ChatRequest> Requests { get; } = [];

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var message = script(Interlocked.Increment(ref calls));
            foreach (var block in message.Content)
            {
                if (block is TextBlock text)
                {
                    yield return new TextDelta(text.Text);
                }
            }

            yield return new MessageCompleted(message, new TokenUsage(promptTokens, 5), StopReason.EndTurn);
        }
    }

    private static ChatRequest RequestOf(ScriptedProvider provider, int index) => provider.Requests[index];

    /// <summary>Refuses the first request the way a provider does when the prompt is too long (413), then answers.</summary>
    private sealed class OverflowOnceProvider : IChatProvider
    {
        private int calls;

        public List<ChatRequest> Requests { get; } = [];

        public string Id => "overflow-once";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new ProviderException("prompt is too long", retryable: false, statusCode: 413);
            }

            var message = Says("Answered.");
            foreach (var block in message.Content.OfType<TextBlock>())
            {
                yield return new TextDelta(block.Text);
            }

            yield return new MessageCompleted(message, new TokenUsage(10, 5), StopReason.EndTurn);
        }
    }

    private static string Flat(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));

    /// <summary>A message's text whichever block carries it: a reply is text, a receipt is a tool result.</summary>
    private static string FlatWithBlocks(ChatMessage message) =>
        string.Join("\n", message.Content.Select(static block => block switch
        {
            TextBlock text => text.Text,
            ToolResultBlock result => result.Content,
            ToolCallBlock call => call.ArgumentsJson,
            _ => string.Empty,
        }));

    [Fact]
    public void An_entry_is_the_task_the_reply_and_a_receipt_the_model_cannot_write()
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "fix the redirect", "Redirect fixed.", 11, 40);

        var row = Assert.Single(ledger.Rows);

        Assert.Equal("fix the redirect", ManagedContext.RenderTask(row));
        Assert.Equal("Redirect fixed.", ManagedContext.RenderReply(row));
        Assert.Equal(
            """{"turn":1,"seq":"11-40","reads":["src/File1.cs"],"writes":["src/Edited1.cs"],"specs":["forge-core"]}""",
            ManagedContext.RenderReceipt(row));
        // The receipt travels as a tool result - the one role a model cannot produce - so it can never be copied into its
        // own answer the way a label inside the assistant message was.
        Assert.Equal(
            "fix the redirect\n\nRedirect fixed.\n\n" + ManagedContext.RenderReceipt(row),
            ManagedContext.RenderEntry(row));
    }

    [Fact]
    public void A_long_task_reaches_the_model_whole()
    {
        // The task is the user's own words in the request, so cutting it would put words in their mouth: the entry carries it
        // verbatim however long it is (the reply is not cut either - a finished turn reaches the request as it was written).
        var ledger = new SeededLedger();
        var task = string.Concat(Enumerable.Repeat("rewrite the importer so it streams; ", 400));
        ledger.Seed("s1", 1, task, "done", 1, 10);

        Assert.Equal(task, ManagedContext.RenderTask(Assert.Single(ledger.Rows)));
    }

    [Fact]
    public void The_fold_block_names_its_range_and_gives_both_lookups()
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "task one", "done one", 1, 10);
        ledger.Seed("s1", 2, "task two", "done two", 11, 20);
        ledger.Seed("s1", 30, "task thirty", "done thirty", 201, 210);
        var folded = ledger.Rows.Where(row => row.TurnSequence <= 2).ToArray();

        var text = ManagedContext.RenderFold(folded);

        Assert.Equal(
            """
            [--- compacted: turns 1–2 · seq 1–20 · 2 turns · body not in context ---]
            [--- retrieve: read_session {"scope":"turns","fromTurn":1,"toTurn":2} ---]
            [--- originals: read_session {"scope":"messages","fromSeq":1,"toSeq":20} ---]
            """,
            text);
    }

    [Fact]
    public void The_managed_view_puts_the_fold_block_first_then_one_task_and_one_report_per_unfolded_turn()
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "old task", "old conclusion", 1, 10);
        ledger.Seed("s1", 2, "new task", "new conclusion", 11, 20);
        ledger.Rows[0] = ledger.Rows[0] with { Folded = true };

        var messages = ManagedContext.Build(ledger.Rows);

        // The view is the history and nothing else: the fold block, then per turn its task (user), its reply (assistant) and
        // the receipt exchange (an assistant call and the tool result it answers). The legend that explains those fields is
        // the request's own first line, not part of the view - so a session's very first turn still leads with it.
        Assert.Equal(5, messages.Count);
        Assert.StartsWith("[--- compacted: turns 1–1", Flat(messages[0]), StringComparison.Ordinal);
        Assert.Equal(MessageRole.User, messages[1].Role);
        Assert.Equal("new task", Flat(messages[1]));
        Assert.Equal(MessageRole.Assistant, messages[2].Role);
        Assert.Equal("new conclusion", Flat(messages[2]));
        Assert.Equal(MessageRole.Assistant, messages[3].Role);
        Assert.Equal(
            ManagedContext.ReceiptCallId(2),
            Assert.IsType<ToolCallBlock>(Assert.Single(messages[3].Content)).Id);
        Assert.Equal(MessageRole.Tool, messages[4].Role);
        Assert.Equal(
            ManagedContext.ReceiptCallId(2),
            Assert.IsType<ToolResultBlock>(Assert.Single(messages[4].Content)).CallId);
    }

    [Fact]
    public async Task The_next_turn_reads_the_previous_entry_and_none_of_its_tool_traffic()
    {
        var ledger = new SeededLedger();
        var provider = new ScriptedProvider(index => index == 1
            ? WithCall("read", """{"path":"src/A.cs"}""")
            : Says(Answered));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = null,
        });
        var root = host.CreateRoot("s1", workspace);

        await RunTurnAsync(host, root, "first turn");
        await RunTurnAsync(host, root, "second turn");

        var second = RequestOf(provider, 2);
        // The only tool results a managed request carries are the harness's receipts: the previous turn's own tool traffic
        // (its read call and the file it returned) is represented by the entry, not replayed.
        Assert.All(
            second.Messages.Where(message => message.Role == MessageRole.Tool),
            message => Assert.IsType<ToolResultBlock>(Assert.Single(message.Content)).CallId.StartsWith("ev-", StringComparison.Ordinal));
        // Every managed request leads with the legend, the session's first turn included.
        Assert.Equal(ManagedContext.Legend, Flat(second.Messages[0]));
        Assert.Equal(ManagedContext.Legend, Flat(RequestOf(provider, 0).Messages[0]));
        // And it says the two things the block cannot: intermediate tool exchanges are removed once settled, and older turns fold.
        // Comparing the legend with its own constant would keep passing if those sentences were deleted.
        Assert.Contains("Intermediate tool calls and raw outputs are removed after the turn settles", Flat(second.Messages[0]), StringComparison.Ordinal);
        Assert.Contains("older turns fold into", Flat(second.Messages[0]), StringComparison.Ordinal);
        var managed = second.Messages.TakeWhile(message => message.Role != MessageRole.User || Flat(message) != "second turn").ToArray();
        // The previous turn is two messages now: its task as the user's own words, then its report as the assistant's.
        Assert.Contains(managed, message => message.Role == MessageRole.User && Flat(message) == "first turn");
        Assert.Contains(
            managed,
            message => message.Role == MessageRole.Assistant && Flat(message).StartsWith("The task is done.", StringComparison.Ordinal));
        Assert.DoesNotContain(managed, message => Flat(message).Contains("tool says hi", StringComparison.Ordinal));
        // The opening message of the turn being run is still the user's own words, last in the list: this host adds no
        // dynamic tail, so the turn's question closes the request.
        Assert.Equal("second turn", Flat(second.Messages[^1]));
    }

    [Fact]
    public async Task A_context_over_the_line_folds_the_oldest_turns_and_keeps_the_newest_entries()
    {
        var ledger = new SeededLedger();
        for (var turn = 1; turn <= 6; turn++)
        {
            ledger.Seed("s1", turn, $"task {turn}", $"conclusion {turn}", turn * 10, turn * 10 + 5);
        }

        var provider = new ScriptedProvider(_ => Says(Answered));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Options = new AgentOptions
            {
                // A window small enough that the six seeded entries are over the trigger line on the turn's first request.
                Compaction = new CompactionPolicy
                {
                    ContextWindow = _ => 900,
                    TriggerRatio = 0.5,
                    EmergencyRatio = 0.9,
                },
            },
        });
        var root = host.CreateRoot("s1", workspace);

        await RunTurnAsync(host, root, "seventh turn");

        Assert.True(ledger.Folds >= 1, "the ledger was asked to fold");
        var first = RequestOf(provider, 0);
        var managed = first.Messages.Select(FlatWithBlocks).ToArray();
        Assert.Contains(managed, text => text.StartsWith("[--- compacted: turns 1–", StringComparison.Ordinal));
        // The newest entries stay verbatim, and the newest of them is the one right before this turn.
        Assert.Contains(managed, text => text.Contains("\"turn\":6,", StringComparison.Ordinal));
        Assert.DoesNotContain(managed, text => text.Contains("\"turn\":1,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_kept_turn_count_is_what_decides_where_a_fold_stops()
    {
        // The same six settled turns and the same trigger line, twice: only the configured count differs, and it is the count
        // - not a token budget - that decides how many turns survive verbatim.
        async Task<string[]> FoldedAsync(int keepTurns)
        {
            var ledger = new SeededLedger();
            for (var turn = 1; turn <= 6; turn++)
            {
                ledger.Seed("s1", turn, $"task {turn}", $"conclusion {turn}", turn * 10, turn * 10 + 5);
            }

            var provider = new ScriptedProvider(_ => Says(Answered));
            var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => provider,
                Tools = [],
                Layers = new PromptLayers("sys", null, null),
                TurnLedger = ledger,
                Options = new AgentOptions
                {
                    Compaction = new CompactionPolicy
                    {
                        ContextWindow = _ => 900,
                        TriggerRatio = 0.5,
                            EmergencyRatio = 0.9,
                        KeepRecentTurns = keepTurns,
                    },
                },
            });
            // The class's own temp workspace: a test must never delete a directory it did not create - an earlier version
            // of this one swept the shared temp root and took other tests' repositories with it.
            var root = host.CreateRoot("s1", workspace);
            await RunTurnAsync(host, root, "seventh turn");

            return provider.Requests[0].Messages
                .Where(message => message.Content.OfType<ToolResultBlock>().Any(block => block.CallId.StartsWith("ev-", StringComparison.Ordinal)))
                .Select(message => Assert.IsType<ToolResultBlock>(Assert.Single(message.Content)).Content)
                .ToArray();
        }

        // Five kept: only turn 1 is folded, so turns 2..6 still carry their receipts.
        var wide = await FoldedAsync(keepTurns: 5);
        Assert.Equal(5, wide.Length);
        Assert.DoesNotContain(wide, receipt => receipt.Contains("\"turn\":1,", StringComparison.Ordinal));
        Assert.Contains(wide, receipt => receipt.Contains("\"turn\":2,", StringComparison.Ordinal));
        Assert.Contains(wide, receipt => receipt.Contains("\"turn\":6,", StringComparison.Ordinal));

        // One kept: everything but the newest turn is folded.
        var narrow = await FoldedAsync(keepTurns: 1);
        Assert.Contains("\"turn\":6,", Assert.Single(narrow), StringComparison.Ordinal);
    }

    [Fact]
    public void Rendering_the_same_rows_twice_yields_the_same_bytes()
    {
        // The entry text is re-rendered from the store at the start of every turn, so its bytes are what the prompt cache
        // sees. Any nondeterminism here - a hash order, a culture-formatted number, a volatile field - would invalidate the
        // whole history prefix on every request without anything failing. Two renders of the same rows must be identical,
        // and so must two rows built from the same values (a rebuilt instance renders what the live one rendered).
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "first task", "first conclusion", 1, 10);
        ledger.Seed("s1", 2, "second task", "second conclusion", 11, 20);
        ledger.Seed("s1", 3, "third task", "third conclusion", 21, 30);
        ledger.Rows[0] = ledger.Rows[0] with { Folded = true };
        ledger.Rows[1] = ledger.Rows[1] with { Folded = true };

        var first = ManagedContext.Build(ledger.Rows);
        var second = ManagedContext.Build([.. ledger.Rows]);

        Assert.Equal(first.Count, second.Count);
        for (var index = 0; index < first.Count; index++)
        {
            Assert.Equal(Flat(first[index]), Flat(second[index]));
        }

        // The folded block in particular: its full range and lookup lines are deterministic, not just its prefix.
        const string expectedFold = """
            [--- compacted: turns 1–2 · seq 1–20 · 2 turns · body not in context ---]
            [--- retrieve: read_session {"scope":"turns","fromTurn":1,"toTurn":2} ---]
            [--- originals: read_session {"scope":"messages","fromSeq":1,"toSeq":20} ---]
            """;
        Assert.Equal(expectedFold, Flat(first[0]));
        Assert.Equal(expectedFold, Flat(second[0]));
    }

    [Fact]
    public async Task A_fold_in_the_middle_of_a_turn_keeps_that_turn_s_exchange_verbatim()
    {
        // The emergency line can fire on a request inside a turn. Folding then must not touch what the turn has already
        // produced: the opening message, its tool call and the result are what the model is working with, and a fold that
        // wiped them would leave it re-running the same calls.
        var ledger = new SeededLedger();
        for (var turn = 1; turn <= 5; turn++)
        {
            ledger.Seed("s1", turn, $"task {turn}", $"conclusion {turn}", turn * 10, turn * 10 + 5);
        }

        var provider = new ScriptedProvider(index => index == 1
            ? WithCall("read", """{"path":"src/A.cs"}""")
            : Says(Answered));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = new NumberedStore(),
            Options = new AgentOptions
            {
                // Small enough that the second request of the turn is over the emergency line and folds.
                Compaction = new CompactionPolicy
                {
                    ContextWindow = _ => 900,
                    TriggerRatio = 0.5,
                    EmergencyRatio = 0.6,
                },
            },
        });
        var root = host.CreateRoot("s1", workspace);

        await RunTurnAsync(host, root, "sixth turn");

        var second = RequestOf(provider, 1);
        var texts = second.Messages.Select(Flat).ToArray();
        Assert.Contains("sixth turn", texts);
        // A tool result is a ToolResultBlock, not a TextBlock: the exchange has to be checked where it really lives.
        Assert.Contains(
            second.Messages.SelectMany(message => message.Content.OfType<ToolResultBlock>()),
            result => result.Content.Contains("tool says hi from the raw exchange", StringComparison.Ordinal));
        Assert.Contains(second.Messages, message => message.Content.OfType<ToolCallBlock>().Any(call => call.Name == "read"));
        Assert.True(ledger.Folds >= 1, "the fold happened");
    }

    /// <summary>The call of batch <paramref name="index"/>; the first two carry a long input, the way a long script does.</summary>
    private static ChatMessage DumpCall(int index, string? signature = null) => new(
        MessageRole.Assistant,
        [new ToolCallBlock(
            $"call_{index}",
            SequencedDumpTool.Name,
            index <= 2 ? $"{{\"n\":{index},\"pad\":\"{new string('y', 4_000)}\"}}" : $"{{\"n\":{index}}}",
            signature)]);

    [Fact]
    public async Task A_turn_over_the_line_moves_its_old_results_and_inputs_out_and_keeps_the_newest_batches_and_the_store_whole()
    {
        // One turn, six different batches of 20,000 characters each, in a window whose line sits between four and five of them:
        // no finished turn exists to fold, so the turn shrinks itself. The oldest results become a first line and the call that
        // reads them back, the oldest long inputs a JSON note naming the same call; the newest four batches are what the model is
        // working from and stay as they were. The provider reports no prompt size, so the loop measures the history itself - the
        // way it does for a model whose usage it has not seen yet - instead of trusting the 10 tokens the other fakes report.
        var store = new NumberedStore();
        var provider = new ScriptedProvider(
            index => index <= 6 ? DumpCall(index, $"sig-{index}") : Says(Answered),
            promptTokens: 0);
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new SequencedDumpTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = new SeededLedger(),
            Store = store,
            Options = new AgentOptions { Compaction = new CompactionPolicy { ContextWindow = _ => 36_800 } },
        });
        var root = host.CreateRoot("s1", workspace);
        var events = new List<AgentEvent>();

        await foreach (var evt in host.RunAsync(root, "dig through everything", TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        var last = RequestOf(provider, 6).Messages;
        var results = last
            .Where(static message => message.Role == MessageRole.Tool)
            .Select(static message => Assert.IsType<ToolResultBlock>(Assert.Single(message.Content)).Content)
            .ToArray();
        Assert.Equal(6, results.Length);
        Assert.Contains(events, static evt => evt is AgentCompacted);
        Assert.DoesNotContain(last, static message => Flat(message).Contains("earlier part of this turn", StringComparison.Ordinal));
        foreach (var index in new[] { 0, 1 })
        {
            Assert.StartsWith($"batch-{index + 1} xxx", results[index], StringComparison.Ordinal);
            Assert.Contains("\n[--- result moved out of context · 20,000 characters · read_session {\"scope\":\"messages\",\"fromSeq\":", results[index], StringComparison.Ordinal);
            Assert.True(results[index].Length < 500, $"result {index + 1} was kept at {results[index].Length} characters");
        }

        Assert.Equal(
            Enumerable.Range(3, 4).Select(static number => SequencedDumpTool.Text(number)),
            results.Skip(2));

        // A moved input is still a call with its id and name - its result answers it - and its arguments are valid JSON.
        var calls = last.SelectMany(static message => message.Content.OfType<ToolCallBlock>()).ToArray();
        Assert.Equal(["call_1", "call_2", "call_3", "call_4", "call_5", "call_6"], calls.Select(static call => call.Id));
        foreach (var call in calls.Take(2))
        {
            using var note = System.Text.Json.JsonDocument.Parse(call.ArgumentsJson);
            Assert.Matches(
                "^4,0\\d\\d characters of input · read_session \\{\"scope\":\"messages\",\"fromSeq\":\\d+,\"toSeq\":\\d+\\}$",
                note.RootElement.GetProperty("moved_out_of_context").GetString());
        }

        Assert.Equal("{\"n\":3}", calls[2].ArgumentsJson);

        // forge-core-providers/R5: a rewritten input is not the call the provider signed, so its receipt goes with the original text and the replay
        // falls back to the placeholder; every call still sent as it was keeps the signature it came with.
        Assert.Null(calls[0].Signature);
        Assert.Null(calls[1].Signature);
        Assert.Equal(["sig-3", "sig-4", "sig-5", "sig-6"], calls.Skip(2).Select(static call => call.Signature));

        // The note's call is a real one: the seq it names reads the original back, byte for byte, from the store.
        var stored = await ReadBackAsync(store, results[0]);
        Assert.Equal(SequencedDumpTool.Text(1), Assert.IsType<ToolResultBlock>(Assert.Single(Assert.Single(stored).Message.Content)).Content);
    }

    [Fact]
    public async Task A_turn_whose_newest_four_batches_are_over_the_line_keeps_two_verbatim_and_moves_its_oldest_steps_out_as_a_range()
    {
        // The same six batches in a window where even the newest four do not fit under the line: the oldest steps leave as a
        // whole - their calls and results become one note naming the seq range that reads them back - and when that is still
        // not enough, the ladder keeps two batches verbatim instead of four, and stops there because two fit. The task the
        // user gave stays: it says what the work is for.
        var store = new NumberedStore();
        var provider = new ScriptedProvider(index => index <= 6 ? DumpCall(index) : Says(Answered), promptTokens: 0);
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new SequencedDumpTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = new SeededLedger(),
            Store = store,
            Options = new AgentOptions { Compaction = new CompactionPolicy { ContextWindow = _ => 20_000 } },
        });

        await RunTurnAsync(host, host.CreateRoot("s1", workspace), "dig through everything");

        var last = RequestOf(provider, 6).Messages;
        Assert.Single(last, static message => message.Role == MessageRole.User && Flat(message) == "dig through everything");
        AssertKeptVerbatim(last, movedOut: [3, 4], verbatim: [5, 6]);
        Assert.Equal(
            ["call_3", "call_4", "call_5", "call_6"],
            last.SelectMany(static message => message.Content.OfType<ToolCallBlock>()).Select(static call => call.Id));

        // The turn collapsed twice (once per request past the fifth batch) and still carries one note: it names the whole range,
        // and reading that range back returns both steps whole.
        var note = Assert.Single(CollapseNotes(last));
        Assert.StartsWith("[--- earlier part of this turn moved out of context · 4 tool-call and result messages · ", note, StringComparison.Ordinal);
        Assert.Equal(
            [SequencedDumpTool.Text(1), SequencedDumpTool.Text(2)],
            (await ReadBackAsync(store, note)).SelectMany(static message => message.Message.Content.OfType<ToolResultBlock>()).Select(static result => result.Content));
    }

    [Fact]
    public async Task A_reload_keeps_what_the_turn_already_collapsed_instead_of_collapsing_it_again()
    {
        // The same collapsing turn, cut off by a provider failure, so the next turn reloads it from the store as its open tail.
        // The store holds every step; the reload must not bring the collapsed ones back for the next request to move out again
        // - that would be one more compaction and one more rewrite of the request prefix for nothing.
        var provider = new ScriptedProvider(index => index switch
        {
            <= 6 => DumpCall(index),
            7 => throw new InvalidOperationException("provider down"),
            _ => Says(Answered),
        }, promptTokens: 0);
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new SequencedDumpTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = new SeededLedger(),
            Store = new NumberedStore(),
            Options = new AgentOptions { Compaction = new CompactionPolicy { ContextWindow = _ => 20_000 } },
        });
        var root = host.CreateRoot("s1", workspace);

        await RunTurnAsync(host, root, "dig through everything");
        var next = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "go on", TestContext.Current.CancellationToken))
        {
            next.Add(evt);
        }

        var cutOff = RequestOf(provider, 6).Messages;
        var continued = RequestOf(provider, 7).Messages;
        Assert.DoesNotContain(next, static evt => evt is AgentCompacted);
        Assert.Equal(CollapseNotes(cutOff), CollapseNotes(continued));
        Assert.Equal(
            ["call_3", "call_4", "call_5", "call_6"],
            continued.SelectMany(static message => message.Content.OfType<ToolCallBlock>()).Select(static call => call.Id));
    }

    [Fact]
    public async Task An_overflow_that_states_the_window_shrinks_the_turn_only_until_it_fits_and_holds_the_turn_to_that_window()
    {
        // A catalog window far too large, so nothing shrinks on its own, until the provider refuses the seventh request and says
        // how big the window is and how big it counted the prompt. Scaled into the loop's own estimate, that window fits two of
        // the six batches: the resend keeps the newest two verbatim - not one, which is all a refusal without numbers leaves -
        // and every later request of the turn is held to the stated window without being refused again.
        var provider = new ScriptedProvider(index => index switch
        {
            <= 6 => DumpCall(index),
            7 => throw new ProviderException(
                "This model's maximum context length is 130000 tokens. However, your messages resulted in 200000 tokens.",
                retryable: false,
                statusCode: 400),
            8 or 9 => DumpCall(index - 1),
            _ => Says(Answered),
        }, promptTokens: 0);
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new SequencedDumpTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = new SeededLedger(),
            Store = new NumberedStore(),
            Options = new AgentOptions { Compaction = new CompactionPolicy { ContextWindow = _ => 10_000_000 } },
        });

        await RunTurnAsync(host, host.CreateRoot("s1", workspace), "dig through everything");

        Assert.Equal(10, provider.Requests.Count);
        AssertKeptVerbatim(RequestOf(provider, 6).Messages, movedOut: [], verbatim: [1, 2, 3, 4, 5, 6]);
        AssertKeptVerbatim(RequestOf(provider, 7).Messages, movedOut: [3, 4], verbatim: [5, 6]);
        AssertKeptVerbatim(RequestOf(provider, 8).Messages, movedOut: [4, 5], verbatim: [6, 7]);
    }

    [Fact]
    public async Task An_overflow_that_states_no_window_leaves_only_the_newest_batch_verbatim()
    {
        // The refusal names no numbers, so how far over the request was is unknown and the estimate is exactly what proved wrong:
        // the one resend goes out with everything the ladder can move moved - six steps, reported to the card as one compaction.
        var provider = new ScriptedProvider(index => index switch
        {
            <= 6 => DumpCall(index),
            7 => throw new ProviderException("prompt is too long", retryable: false, statusCode: 413),
            _ => Says(Answered),
        }, promptTokens: 0);
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new SequencedDumpTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = new SeededLedger(),
            Store = new NumberedStore(),
            Options = new AgentOptions { Compaction = new CompactionPolicy { ContextWindow = _ => 10_000_000 } },
        });

        var events = await RunTurnEventsAsync(host, host.CreateRoot("s1", workspace), "dig through everything");

        Assert.Equal(8, provider.Requests.Count);
        Assert.Single(events.OfType<AgentCompacted>());
        AssertKeptVerbatim(RequestOf(provider, 7).Messages, movedOut: [], verbatim: [6]);
        Assert.StartsWith(
            "[--- earlier part of this turn moved out of context · 10 tool-call and result messages · ",
            Assert.Single(CollapseNotes(RequestOf(provider, 7).Messages)),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stated_window_smaller_than_the_output_reserve_leaves_the_catalog_budget_in_force()
    {
        // The refusal states a window the request's own output cap does not fit in. No budget can be computed from it, and taking
        // it anyway would switch automatic folding and the context gauge off for the rest of the instance's life: the catalog's
        // window stands, and the resend shrinks as far as it goes, the way it does for a refusal without numbers.
        var provider = new ScriptedProvider(index => index switch
        {
            <= 2 => DumpCall(index),
            3 => throw new ProviderException(
                "This model's maximum context length is 50000 tokens. However, your messages resulted in 60000 tokens.",
                retryable: false,
                statusCode: 400),
            _ => Says(Answered),
        }, promptTokens: 0);
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new SequencedDumpTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = new SeededLedger(),
            Store = new NumberedStore(),
            Options = new AgentOptions
            {
                Compaction = new CompactionPolicy { ContextWindow = _ => 10_000_000, WireMaxOutputTokens = _ => 64_000 },
            },
        });

        var events = await RunTurnEventsAsync(host, host.CreateRoot("s1", workspace), "dig through everything");

        Assert.Equal(4, provider.Requests.Count);
        AssertKeptVerbatim(RequestOf(provider, 3).Messages, movedOut: [], verbatim: [2]);
        Assert.Equal(10_000_000 - 64_000, events.OfType<AgentContextMeasured>().Last().UsableTokens);
    }

    private static async Task<List<AgentEvent>> RunTurnEventsAsync(AgentHost host, AgentInstance root, string task)
    {
        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, task, CancellationToken.None))
        {
            events.Add(evt);
        }

        return events;
    }

    /// <summary>
    /// The tool results a request still carries, oldest first: <paramref name="movedOut"/> as notes that name their batch and
    /// how to read it back, then <paramref name="verbatim"/> whole. Batches before both are in the collapse note, not here.
    /// </summary>
    private static void AssertKeptVerbatim(IReadOnlyList<ChatMessage> request, int[] movedOut, int[] verbatim)
    {
        var results = request
            .Where(static message => message.Role == MessageRole.Tool)
            .Select(static message => Assert.IsType<ToolResultBlock>(Assert.Single(message.Content)).Content)
            .ToArray();
        Assert.Equal(movedOut.Length + verbatim.Length, results.Length);
        for (var index = 0; index < movedOut.Length; index++)
        {
            Assert.StartsWith($"batch-{movedOut[index]} xxx", results[index], StringComparison.Ordinal);
            Assert.Contains("\n[--- result moved out of context · 20,000 characters · read_session {\"scope\":\"messages\",\"fromSeq\":", results[index], StringComparison.Ordinal);
        }

        Assert.Equal(verbatim.Select(static number => SequencedDumpTool.Text(number)), results.Skip(movedOut.Length));
    }

    private static string[] CollapseNotes(IEnumerable<ChatMessage> messages) =>
        [.. messages.Select(Flat).Where(static text => text.StartsWith("[--- earlier part of this turn moved out of context · ", StringComparison.Ordinal))];

    /// <summary>The stored messages the first <c>read_session {"scope":"messages","fromSeq":A,"toSeq":B}</c> in <paramref name="note"/> names.</summary>
    private static async Task<List<StoredMessage>> ReadBackAsync(NumberedStore store, string note)
    {
        const string FromMark = "\"fromSeq\":";
        const string ToMark = "\"toSeq\":";
        var from = note.IndexOf(FromMark, StringComparison.Ordinal) + FromMark.Length;
        var to = note.IndexOf(ToMark, from, StringComparison.Ordinal) + ToMark.Length;
        var fromSeq = long.Parse(note[from..note.IndexOf(',', from)], System.Globalization.CultureInfo.InvariantCulture);
        var toSeq = long.Parse(note[to..note.IndexOf('}', to)], System.Globalization.CultureInfo.InvariantCulture);
        var read = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync("s1", fromSeq, toSeq, TestContext.Current.CancellationToken))
        {
            read.Add(stored);
        }

        return read;
    }

    [Fact]
    public async Task A_turn_that_fits_its_window_keeps_every_result_it_has_produced()
    {
        // The same six batches in a window of a million tokens: nothing is over any line, so nothing moves.
        var tool = new SequencedDumpTool();
        var provider = new ScriptedProvider(index => index <= 6
            ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock($"call_{index}", SequencedDumpTool.Name, $"{{\"n\":{index}}}")])
            : Says(Answered), promptTokens: 0);
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = new SeededLedger(),
            Store = new NumberedStore(),
            Options = new AgentOptions { Compaction = new CompactionPolicy { ContextWindow = _ => 1_000_000 } },
        });

        await RunTurnAsync(host, host.CreateRoot("s1", workspace), "dig through everything");

        Assert.Equal(
            Enumerable.Range(1, 6).Select(static number => SequencedDumpTool.Text(number)),
            RequestOf(provider, 6).Messages
                .Where(static message => message.Role == MessageRole.Tool)
                .Select(static message => Assert.IsType<ToolResultBlock>(Assert.Single(message.Content)).Content));
    }

    [Fact]
    public async Task A_message_delivered_between_turns_survives_the_rebuild_and_is_read_by_the_model()
    {
        // A receipt delivered while the session is idle is stored as a user message and appended to the instance. The managed
        // rebuild at the next turn must keep it, or the model never reads a child's report.
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "first task", "first conclusion", 1, 10);

        var provider = new ScriptedProvider(_ => Says(Answered));
        var store = new NumberedStore();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = store,
        });
        var root = host.CreateRoot("s1", workspace);
        // The delivery the idle branch writes: a user message in the store, and the same message on the instance.
        var delivered = ChatMessage.User("[会话回复] the child finished its task");
        root.Add(delivered, store.Append("s1", delivered));

        await RunTurnAsync(host, root, "second turn");

        var texts = RequestOf(provider, 0).Messages.Select(Flat).ToArray();
        Assert.Contains(texts, text => text.Contains("the child finished its task", StringComparison.Ordinal));
        Assert.Equal("second turn", texts[^1]);

        // The delivery sits between the settled turn and this one, so the new turn's range reaches back over it and its
        // receipt previews it: after the rebuild that drops it from the history, this is what still names it.
        var row = Assert.Single(ledger.Rows, row => row.TurnSequence == 2);
        Assert.Equal(11, row.FromSeq);
        Assert.Equal([new TurnMessage(100, "[会话回复] the child finished its task")], row.Messages);
    }

    [Fact]
    public async Task What_a_crashed_turn_left_past_the_last_settled_one_never_reaches_the_next_request()
    {
        // A turn that died mid-run leaves an assistant tool call whose result never landed. Reloading the history at the next
        // turn must keep only what a reopened tab keeps (user messages): a dangling call is a request a provider refuses.
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "first task", "first conclusion", 1, 10);
        var store = new NumberedStore();
        store.Append("s1", ChatMessage.User("crashed task"));
        store.Append("s1", new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("orphan", "read", "{}")]));

        var provider = new ScriptedProvider(_ => Says(Answered));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = store,
        });
        var root = host.CreateRoot("s1", workspace);

        await RunTurnAsync(host, root, "next task");

        var sent = RequestOf(provider, 0).Messages;
        Assert.DoesNotContain(sent, message => message.Content.OfType<ToolCallBlock>().Any(call => call.Id == "orphan"));
        Assert.Contains(sent, message => Flat(message) == "crashed task");
    }

    /// <summary>
    /// A turn the harness cut off (here: the provider failed mid-work) is continued, not restarted: the next turn reads
    /// its tool results, not just the file list its entry would carry - a model that only sees the entry redoes the work. Once a
    /// later turn ends on its own, the cut-off turn closes into an entry like any other and its raw traffic leaves the request.
    /// </summary>
    [Fact]
    public async Task A_cut_off_turn_is_continued_with_its_tool_results_and_closes_into_an_entry_after_the_next_finished_turn()
    {
        var ledger = new SeededLedger();
        var provider = new ScriptedProvider(index => index switch
        {
            <= 2 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock($"c{index}", "read", $$"""{"path":"src/F{{index}}.cs"}""")]),
            3 => throw new InvalidOperationException("provider down"),
            _ => Says(Answered),
        });
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = new NumberedStore(),
        });
        var root = host.CreateRoot("s1", workspace);

        await RunTurnAsync(host, root, "first turn");
        await RunTurnAsync(host, root, "continue");
        await RunTurnAsync(host, root, "third turn");

        Assert.Equal(TurnLedgerStatus.Failed, ledger.Rows[0].Status);
        var continued = RequestOf(provider, 3).Messages;
        Assert.Equal(
            ["c1", "c2"],
            continued.SelectMany(static message => message.Content.OfType<ToolResultBlock>()).Select(static result => result.CallId));
        Assert.Single(continued, message => message.Role == MessageRole.User && Flat(message) == "first turn");

        var after = RequestOf(provider, 4).Messages;
        Assert.All(
            after.SelectMany(static message => message.Content.OfType<ToolResultBlock>()),
            result => Assert.StartsWith("ev-", result.CallId, StringComparison.Ordinal));
        Assert.Single(after, message => message.Role == MessageRole.User && Flat(message) == "first turn");
        Assert.DoesNotContain(after, message => FlatWithBlocks(message).Contains("tool says hi", StringComparison.Ordinal));
    }

    [Fact]
    public void A_receipt_previews_five_messages_and_counts_the_rest()
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "task", "done", 1, 30);
        var row = ledger.Rows[0] with
        {
            Messages = [.. Enumerable.Range(1, 7).Select(index => new TurnMessage(index * 2, $"steer \"{index}\""))],
        };

        using var parsed = System.Text.Json.JsonDocument.Parse(ManagedContext.RenderReceipt(row));

        var shown = parsed.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(5, shown.Length);
        Assert.Equal(2, shown[0].GetProperty("seq").GetInt64());
        Assert.Equal("steer \"1\"", shown[0].GetProperty("text").GetString());
        Assert.Equal(2, parsed.RootElement.GetProperty("more").GetInt32());
    }

    [Theory]
    [InlineData(TurnLedgerStatus.Settled, null)]
    [InlineData(TurnLedgerStatus.AwaitingInput, null)]
    [InlineData(TurnLedgerStatus.Cancelled, "cancelled")]
    [InlineData(TurnLedgerStatus.Failed, "failed")]
    [InlineData(TurnLedgerStatus.Limit, "limit")]
    [InlineData(TurnLedgerStatus.Stalled, "stalled")]
    public void A_receipt_says_how_a_cut_off_turn_ended_and_says_nothing_for_a_finished_one(TurnLedgerStatus status, string? end)
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "task", "I will now update the", 1, 10);
        var row = ledger.Rows[0] with { Status = status };

        using var parsed = System.Text.Json.JsonDocument.Parse(ManagedContext.RenderReceipt(row));

        Assert.Equal(end, parsed.RootElement.TryGetProperty("end", out var value) ? value.GetString() : null);
    }

    [Fact]
    public void A_receipt_names_ten_reads_and_counts_the_rest_but_never_cuts_the_writes()
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "task", "done", 1, 10);
        var row = ledger.Rows[0] with
        {
            ReadFiles = [.. Enumerable.Range(1, 13).Select(index => $"src/R{index}.cs")],
            ChangedFiles = [.. Enumerable.Range(1, 13).Select(index => $"src/W{index}.cs")],
        };

        using var parsed = System.Text.Json.JsonDocument.Parse(ManagedContext.RenderReceipt(row));

        var reads = parsed.RootElement.GetProperty("reads").EnumerateArray().Select(static value => value.GetString()).ToArray();
        Assert.Equal(Enumerable.Range(1, 10).Select(index => $"src/R{index}.cs"), reads);
        Assert.Equal(3, parsed.RootElement.GetProperty("readsMore").GetInt32());
        Assert.Equal(13, parsed.RootElement.GetProperty("writes").GetArrayLength());
        Assert.False(parsed.RootElement.TryGetProperty("writesMore", out _));
    }

    [Fact]
    public void A_receipt_stays_valid_json_for_windows_paths_and_quotes()
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "task", "done", 1, 10);
        var row = ledger.Rows[0] with { ChangedFiles = ["D:\\repo\\a \"b\".cs"], ReadFiles = [], Specs = [] };

        using var parsed = System.Text.Json.JsonDocument.Parse(ManagedContext.RenderReceipt(row));

        Assert.Equal(
            "D:\\repo\\a \"b\".cs",
            Assert.Single(parsed.RootElement.GetProperty("writes").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task The_receipt_tool_answers_the_turn_it_was_asked_for_and_is_never_offered_to_the_model()
    {
        // The receipt exchange sits in the model's history, so a call it copies must resolve - and resolve with the real
        // numbers, not with "unknown tool". It is dispatch-only: the request's tool list never names it.
        var ledger = new SeededLedger();
        ledger.Seed("s1", 1, "first task", "first conclusion", 1, 10);
        ledger.Seed("s1", 2, "second task", "second conclusion", 11, 20);
        var tool = new EvidenceReceiptTool(ledger);
        var context = new ToolContext("s1", workspace, 0);

        var first = await tool.InvokeAsync(new ToolCall("c1", EvidenceReceiptTool.Name, """{"turn":1}"""), context, TestContext.Current.CancellationToken);
        Assert.False(first.IsError);
        Assert.Equal("""{"turn":1,"seq":"1-10","reads":["src/File1.cs"],"writes":["src/Edited1.cs"],"specs":["forge-core"]}""", first.Content);

        // No turn named: the newest finished one.
        var newest = await tool.InvokeAsync(new ToolCall("c2", EvidenceReceiptTool.Name, "{}"), context, TestContext.Current.CancellationToken);
        Assert.Equal("""{"turn":2,"seq":"11-20","reads":["src/File2.cs"],"writes":["src/Edited2.cs"],"specs":["forge-core"]}""", newest.Content);

        var missing = await tool.InvokeAsync(new ToolCall("c3", EvidenceReceiptTool.Name, """{"turn":9}"""), context, TestContext.Current.CancellationToken);
        Assert.True(missing.IsError);
        Assert.Contains("No finished turn #9", missing.Content, StringComparison.Ordinal);

        // Dispatch-only: a registry that resolves it never offers it.
        var registry = new ToolRegistry(System.Array.Empty<ITool>(), [tool], preserveOrder: true);
        Assert.Empty(registry.Definitions);
        Assert.True(registry.TryGet(EvidenceReceiptTool.Name, out var resolved));
        Assert.Same(tool, resolved);
    }

    [Fact]
    public async Task Read_context_answers_the_folded_range_from_the_entries()
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 3, "third task", "third conclusion", 31, 40);
        var tool = new ReadSessionTool(null, ledger, 16_000);

        var result = await tool.InvokeAsync(
            new ToolCall("c1", ReadSessionTool.Name, """{"scope":"turns","fromTurn":3,"toTurn":3}"""),
            new ToolContext("s1", workspace, 0),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("""
            {"turn":3,"seq":"31-40","reads":["src/File3.cs"],"writes":["src/Edited3.cs"],"specs":["forge-core"]}
            """, result.Content, StringComparison.Ordinal);
        Assert.Contains("third conclusion", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_context_finds_a_turn_by_a_word_only_in_its_conclusion()
    {
        var ledger = new SeededLedger();
        ledger.Seed("s1", 7, "some task", "the executor pool is warm now", 71, 80);
        var tool = new SearchSessionTool(null, ledger);

        var result = await tool.InvokeAsync(
            new ToolCall("c1", SearchSessionTool.Name, """{"query":"executor","scope":"turns"}"""),
            new ToolContext("s1", workspace, 0),
            CancellationToken.None);

        Assert.False(result.IsError);
        Assert.Contains("turn 7", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_reply_reaches_the_request_view_whole()
    {
        // The reply is the model's own words in its own history: a cut entry would be a past it never wrote, and one it
        // cannot tell from a whole one - a model fills that gap instead of reading the turn back. Both paths that render an
        // entry have to carry every character of it, so this asserts the request view itself and read_session, not the helper
        // they share.
        var ledger = new SeededLedger();
        var reply = string.Concat(new string('h', 800), new string('m', 400), new string('t', 800));
        ledger.Seed("s1", 1, "long task", reply, 1, 10);

        var view = ManagedContext.Build(ledger.Rows);
        Assert.Equal(MessageRole.Assistant, view[1].Role);
        Assert.Equal(reply, Flat(view[1]));

        var read = await new ReadSessionTool(null, ledger, 16_000).InvokeAsync(
            new ToolCall("c1", ReadSessionTool.Name, """{"scope":"turns","fromTurn":1}"""),
            new ToolContext("s1", workspace, 0),
            CancellationToken.None);

        Assert.False(read.IsError);
        Assert.Contains(reply, read.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_overflowed_request_folds_down_to_the_newest_turn_alone()
    {
        var ledger = new SeededLedger();
        for (var turn = 1; turn <= 6; turn++)
        {
            ledger.Seed("s1", turn, $"task {turn}", $"conclusion {turn}", turn * 10, turn * 10 + 5);
        }

        var provider = new OverflowOnceProvider();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = null,
            Options = new AgentOptions
            {
                // A window far larger than the context: nothing folds on its own, so the fold below is the overflow's doing.
                Compaction = new CompactionPolicy
                {
                    ContextWindow = _ => 10_000_000,
                    TriggerRatio = 0.99,
                    EmergencyRatio = 1,
                },
            },
        });
        var root = host.CreateRoot("s1", workspace);

        await RunTurnAsync(host, root, "seventh turn");

        // KeepRecentTurns stays at its default of three, yet an overflow keeps only the newest turn: this is the one fold that
        // has to free as much as it can, the dropped turns stay readable through read_session, and the alternative is a
        // refused request. The resend happens once, on the same turn.
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, ledger.Rows.Where(row => row.Folded).Select(row => row.TurnSequence).Order().ToArray());
        Assert.Equal(2, provider.Requests.Count);
    }

    [Fact]
    public async Task Manual_compaction_keeps_the_configured_count_and_not_just_the_newest_turn()
    {
        // The overflow fold goes down to one turn because it must free everything it can; /compact is the user asking for a
        // fold, not for the most aggressive one, so it keeps the configured count. The two depths share one code path and are
        // told apart only by the count they pass, which is exactly what a careless edit collapses.
        var ledger = new SeededLedger();
        for (var turn = 1; turn <= 6; turn++)
        {
            ledger.Seed("s1", turn, $"task {turn}", $"conclusion {turn}", turn * 10, turn * 10 + 5);
        }

        var host = new AgentHost(new AgentHostOptions
        {
            // A prompt size the fake reply reports: the manual fold measures the context against it, and a 10-token one would
            // make the fold look like it grew the context.
            Providers = _ => new ScriptedProvider(_ => Says(Answered), promptTokens: 5_000),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = null,
        });
        var root = host.CreateRoot("s1", workspace);

        // One turn first: the instance carries no history until a run reads the ledger, so compacting a fresh one would have
        // nothing to fold (and measures nothing).
        await RunTurnAsync(host, root, "seventh turn");

        var result = await host.CompactAsync(root, null, CancellationToken.None);

        // Seven settled turns, three kept: 1..4 fold, 5..7 stay verbatim.
        Assert.Equal(new long[] { 1, 2, 3, 4 }, ledger.Rows.Where(row => row.Folded).Select(row => row.TurnSequence).Order().ToArray());
        Assert.NotNull(result);
    }

    [Fact]
    public async Task Three_turns_and_reload_produce_byte_identical_prefix_messages_with_failed_calls_and_ctx()
    {
        var store = TempDirectories.Sessions(workspace);
        var ledger = TempDirectories.Own(workspace, new Forge.Core.Storage.SqliteTurnLedgerStore(workspace));
        var session = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(workspace, "cache determinism"), CancellationToken.None);

        var step = 0;
        var provider = new ScriptedProvider(_ => (++step) switch
        {
            1 => new ChatMessage(MessageRole.Assistant,
            [
                new ToolCallBlock("f1", "failing_tool", "{}"),
                new ToolCallBlock("s1", "shell", """{"command":"false"}"""),
            ]),
            2 => Says("Turn 1 resolved after two failures."),
            3 => WithCall("read", """{"path":"src/A.cs"}"""),
            4 => Says("Turn 2 read complete."),
            5 => Says("Turn 3 complete."),
            _ => Says("Turn 4 complete."),
        }, promptTokens: 200);

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new FailingTool(), new FailingShellStubTool(), new StubReadTool()],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            TurnLedger = ledger,
            Options = new AgentOptions
            {
                Compaction = new CompactionPolicy
                {
                    ContextWindow = _ => 40_000,
                    TriggerRatio = 0.95,
                    EmergencyRatio = 0.95,
                },
            },
        });
        var root = host.CreateRoot(session.Id, workspace);

        await RunTurnAsync(host, root, "turn one ask");
        await RunTurnAsync(host, root, "turn two ask");
        await RunTurnAsync(host, root, "turn three ask");
        var turn3ReqIndex = provider.Requests.Count - 1;
        var turn3Messages = provider.Requests[turn3ReqIndex].Messages;

        // Reload via SessionHistory and run turn 4; the prefix covering Legend + Turn 1 + Turn 2 (9 messages)
        // must remain byte-for-byte identical when serialized to JSON.
        var reloaded = await SessionHistory.LoadAsync(store, session.Id, CancellationToken.None, ledger);
        await RunTurnAsync(host, root, "turn four ask");
        var turn4Messages = provider.Requests[^1].Messages;

        Assert.Equal(ManagedContext.Legend, Flat(turn3Messages[0]));
        Assert.Equal(ManagedContext.Legend, Flat(turn4Messages[0]));

        // 9 prefix messages: Legend + Turn 1 (4 msgs) + Turn 2 (4 msgs).
        Assert.True(turn3Messages.Count >= 10);
        Assert.True(turn4Messages.Count >= 14);
        for (var i = 0; i < 9; i++)
        {
            var expectedBytes = System.Text.Json.JsonSerializer.Serialize(turn3Messages[i]);
            var actualBytes = System.Text.Json.JsonSerializer.Serialize(turn4Messages[i]);
            Assert.Equal(expectedBytes, actualBytes);
        }

        // SessionHistory.LoadAsync renders the same managed entries (Turns 1..3 = 12 messages) deterministically.
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal(
                System.Text.Json.JsonSerializer.Serialize(turn3Messages[i + 1]),
                System.Text.Json.JsonSerializer.Serialize(reloaded[i].Message));
        }

        // Verify Turn 1's receipt persisted failed_calls=2 and static ctx percentage.
        var turn1Receipt = Assert.IsType<ToolResultBlock>(Assert.Single(turn3Messages[4].Content)).Content;
        using var receiptDoc = System.Text.Json.JsonDocument.Parse(turn1Receipt);
        Assert.Equal(2, receiptDoc.RootElement.GetProperty("failed_calls").GetInt32());
        Assert.Matches(@"^\d{1,3}%$", receiptDoc.RootElement.GetProperty("ctx").GetString());
        Assert.Contains("## Session Timeline & Memory Contract", ManagedContext.Legend, StringComparison.Ordinal);

        // Turn 2 had zero failed calls, so failed_calls must be omitted.
        var turn2Receipt = Assert.IsType<ToolResultBlock>(Assert.Single(turn3Messages[8].Content)).Content;
        using var receipt2Doc = System.Text.Json.JsonDocument.Parse(turn2Receipt);
        Assert.False(receipt2Doc.RootElement.TryGetProperty("failed_calls", out _));
        Assert.Matches(@"^\d{1,3}%$", receipt2Doc.RootElement.GetProperty("ctx").GetString());
    }

    [Fact]
    public async Task Ask_user_discussion_keeps_open_tail_across_turns_and_preserves_qa_summary_once_settled()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        const string askArgs = """
            {"questions":[
              {"id":"q1","header":"Auth","question":"Which auth?","about":"Pick auth","options":[{"label":"JWT","description":"Stateless tokens"},{"label":"Session"}]},
              {"id":"q2","header":"Cache","question":"Which cache?","about":"Pick cache","options":[{"label":"Memory"},{"label":"Redis"}]}
            ]}
            """;
        var questionHandler = new StubQuestionHandler(new UserQuestionResponse(
            UserQuestionOutcome.Answered,
            [
                new UserQuestionAnswer("q1", ["JWT"], null, false, Notes: [new UserQuestionOptionNote("JWT", "RS256")]),
                new UserQuestionAnswer("q2", [], null, false, Discussion: new UserQuestionDiscussion(UserQuestionDiscussReason.NeedsContext, "Need latency numbers")),
            ]));
        var provider = new ScriptedProvider(step => step switch
        {
            1 => WithCall("read", """{"path":"src/Auth.cs"}"""),
            2 => WithCall(AskUserTool.Name, askArgs),
            3 => Says("Memory cache is in-process (sub-ms); Redis adds a network hop."),
            4 => Says("Implemented JWT with Memory cache."),
            _ => Says("All done."),
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool()],
            Store = store,
            TurnLedger = ledger,
            QuestionHandler = questionHandler,
            Layers = new PromptLayers("system", null, null),
        });
        var root = host.CreateRoot("s-ask-discuss", workspace);

        // Turn 1: reads src/Auth.cs, asks user, user picks JWT + requests discussion on Cache → model explains without ending with '?'.
        await RunTurnAsync(host, root, "configure auth and cache");
        Assert.Equal(TurnLedgerStatus.AwaitingInput, ledger.Rows[0].Status);

        // Turn 2: user replies to the discussion; Turn 1 must remain verbatim in the open tail (read result + ask_user result intact).
        await RunTurnAsync(host, root, "use Memory cache then");
        var turn2Messages = RequestOf(provider, 3).Messages;
        Assert.Contains(turn2Messages, static m => FlatWithBlocks(m).Contains("tool says hi from the raw exchange", StringComparison.Ordinal));
        Assert.Contains(turn2Messages, static m => FlatWithBlocks(m).Contains("Auth: JWT", StringComparison.Ordinal));
        Assert.Equal(TurnLedgerStatus.Settled, ledger.Rows[1].Status);

        // Turn 3: both Turn 1 and Turn 2 are now closed into entries; Turn 1's receipt retains the ask_user decision summary.
        await RunTurnAsync(host, root, "summarize");
        var turn3Messages = RequestOf(provider, 4).Messages;
        Assert.DoesNotContain(turn3Messages, static m => FlatWithBlocks(m).Contains("tool says hi from the raw exchange", StringComparison.Ordinal));
        var receipt1Text = Assert.IsType<ToolResultBlock>(Assert.Single(turn3Messages[4].Content)).Content;
        using var receipt1 = System.Text.Json.JsonDocument.Parse(receipt1Text);
        var qa = Assert.Single(receipt1.RootElement.GetProperty("messages").EnumerateArray());
        Assert.Equal(
            "ask_user: Auth (Which auth?): JWT (Stateless tokens); note JWT: RS256; Cache (Which cache?): (discussion requested, reason: the user needs more context) Need latency numbers",
            qa.GetProperty("text").GetString());
        Assert.True(qa.GetProperty("seq").GetInt64() > 0);
    }

    [Fact]
    public async Task Plain_text_questions_stay_in_open_tail_up_to_cap_survive_reload_and_close_after_settlement()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        var provider = new ScriptedProvider(step => step switch
        {
            1 => WithCall("read", """{"path":"src/Config.cs"}"""),
            2 => Says("Which database driver should I target?"),
            3 => Says("Should pooling be enabled by default？"),
            4 => Says("Use TLS in local dev too?"),
            5 => Says("Need a custom timeout?"),
            6 => Says("Configured PostgreSQL with pooling."),
            _ => Says("Checked."),
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool()],
            Store = store,
            TurnLedger = ledger,
            Layers = new PromptLayers("system", null, null),
        });
        var root = host.CreateRoot("s-plain-q", workspace);

        // 4 consecutive plain-text questions: during Turn 4 only 3 prior rows exist so Turn 1 is still open;
        // once Turn 4 settles, ClosedCount caps trailing open questions at 3, closing Turn 1.
        await RunTurnAsync(host, root, "t1");
        await RunTurnAsync(host, root, "t2");
        await RunTurnAsync(host, root, "t3");
        await RunTurnAsync(host, root, "t4");
        Assert.All(ledger.Rows, static row => Assert.Equal(TurnLedgerStatus.AwaitingInput, row.Status));
        Assert.Equal(1, ManagedContext.ClosedCount(ledger.Rows));
        Assert.Contains(RequestOf(provider, 4).Messages, static m => FlatWithBlocks(m).Contains("tool says hi from the raw exchange", StringComparison.Ordinal));

        // After Turn 4 settles, both SessionHistory.LoadAsync and live Turn 5 see Turn 1 closed and Turns 2..4 open.
        var reloaded = await SessionHistory.LoadAsync(store, "s-plain-q", TestContext.Current.CancellationToken, ledger);
        Assert.DoesNotContain(reloaded, static m => FlatWithBlocks(m.Message).Contains("tool says hi from the raw exchange", StringComparison.Ordinal));
        Assert.Contains(reloaded, static m => Flat(m.Message) == "Should pooling be enabled by default？");

        // Turn 5 settles normally -> Turn 6 sees all 5 prior turns closed into compact entries.
        await RunTurnAsync(host, root, "t5 go");
        var turn5Live = RequestOf(provider, 5).Messages;
        Assert.DoesNotContain(turn5Live, static m => FlatWithBlocks(m).Contains("tool says hi from the raw exchange", StringComparison.Ordinal));
        Assert.Contains(turn5Live, static m => Flat(m) == "Should pooling be enabled by default？");
        Assert.Equal(TurnLedgerStatus.Settled, ledger.Rows[4].Status);
        await RunTurnAsync(host, root, "t6");
        var turn6Messages = RequestOf(provider, 6).Messages;
        Assert.Equal(22, turn6Messages.Count);
        Assert.Equal("Need a custom timeout?", Flat(turn6Messages[14]));
        Assert.Contains("\"turn\":4", FlatWithBlocks(turn6Messages[16]), StringComparison.Ordinal);
        Assert.Equal(5, ManagedContext.ClosedCount(ledger.Rows[..5]));
    }

    [Fact]
    public async Task Dismissed_and_discussed_ask_user_await_input_unless_followed_by_non_readonly_work()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        const string askArgs = """
            {"questions":[{"id":"q1","header":"Mode","question":"Pick mode","about":"Choose","options":[{"label":"Fast"},{"label":"Safe"}]}]}
            """;
        var responses = new Queue<UserQuestionResponse>([
            UserQuestionResponse.Declined,
            UserQuestionResponse.Declined,
            new UserQuestionResponse(
                UserQuestionOutcome.Answered,
                [new UserQuestionAnswer("q1", [], null, false, Discussion: new UserQuestionDiscussion(UserQuestionDiscussReason.NeedsContext, "explain"))]),
        ]);
        var provider = new ScriptedProvider(step => step switch
        {
            1 => WithCall("read", """{"path":"src/Mode.cs"}"""),
            2 => WithCall(AskUserTool.Name, askArgs),
            3 => Says("Please tell me which mode you prefer."),
            4 => WithCall(AskUserTool.Name, askArgs),
            5 => WithCall("write_stub", "{}"),
            6 => Says("Applied fallback mode."),
            7 => WithCall(AskUserTool.Name, askArgs),
            8 => WithCall("write_stub", "{}"),
            _ => Says("Implemented after discussion."),
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool(), new StubWriteTool()],
            ApprovalHandler = new AllowAllApprovalHandler(),
            Store = store,
            TurnLedger = ledger,
            QuestionHandler = new QueueQuestionHandler(responses),
            Layers = new PromptLayers("system", null, null),
        });
        var root = host.CreateRoot("s-dismiss-await", workspace);

        // Turn 1: declined ask_user + read-only tool + declarative reply -> AwaitingInput.
        await RunTurnAsync(host, root, "turn 1");
        Assert.Equal(TurnLedgerStatus.AwaitingInput, ledger.Rows[0].Status);

        // Turn 2: Turn 1 read remains verbatim; declined ask_user followed by write_stub -> Settled.
        await RunTurnAsync(host, root, "turn 2");
        Assert.Contains(RequestOf(provider, 3).Messages, static m => FlatWithBlocks(m).Contains("tool says hi from the raw exchange", StringComparison.Ordinal));
        Assert.Equal(TurnLedgerStatus.Settled, ledger.Rows[1].Status);

        // Turn 3: ask_user discussion followed by write_stub in the same turn clears awaiting -> Settled.
        await RunTurnAsync(host, root, "turn 3");
        Assert.Equal(TurnLedgerStatus.Settled, ledger.Rows[2].Status);
    }

    [Fact]
    public async Task Plan_approval_waiting_paths_and_write_or_approval_clearing_behave_per_spec()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        using var todos = new Forge.Core.Storage.SqliteTodoStore(workspace);
        var todoTool = new TodoTool(todos, planApprovalRequired: () => true);

        const string summary1 = "## Summary\nRefactor";
        const string summary2 = "## Summary\nRefactor v2";
        var summary1Json = System.Text.Json.JsonSerializer.Serialize(summary1);
        var summary2Json = System.Text.Json.JsonSerializer.Serialize(summary2);
        var provider = new ScriptedProvider(step => step switch
        {
            1 => WithCall("read", """{"path":"src/Plan.cs"}"""),
            2 => WithCall(TodoTool.Name, """{"operation":"list"}"""),
            3 => WithCall(TodoTool.Name, $$"""{"operation":"add","title":"Step 1","group":"Plan","planSummary":{{summary1Json}}}"""),
            4 => Says("Plan written and waiting in plan panel."),
            5 => WithCall(TodoTool.Name, """{"operation":"list"}"""),
            6 => WithCall(TodoTool.Name, $$"""{"operation":"update","planSummary":{{summary2Json}}}"""),
            7 => Says("Updated plan summary; waiting for approval."),
            8 => WithCall(TodoTool.Name, """{"operation":"list"}"""),
            9 => Says("Approved; starting now."),
            _ => Says("Finished."),
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool(), todoTool],
            ApprovalHandler = new AllowAllApprovalHandler(),
            Store = store,
            TurnLedger = ledger,
            Layers = new PromptLayers("system", null, null),
        });
        var root = host.CreateRoot("s-plan-await", workspace);

        // Turn 1: todo list (NoSummary) + todo add with planSummary + declarative reply -> AwaitingInput.
        await RunTurnAsync(host, root, "lay out plan");
        Assert.Equal(TurnLedgerStatus.AwaitingInput, ledger.Rows[0].Status);

        // Approve summary1 in store, then Turn 2 checks todo list (Approved -> sets planApprovalRequiredSeen),
        // rewrites planSummary (invalidating approval -> sets planApprovalAwaiting) -> AwaitingInput, keeping Turn 1's read!
        var items = await todos.ListAsync("s-plan-await", ct);
        Assert.True(await todos.SetPlanApprovalAsync("s-plan-await", PlanApproval.TextHash(summary1), PlanApproval.StepsFingerprint(items), ct));
        await RunTurnAsync(host, root, "revise plan");
        Assert.Contains(RequestOf(provider, 4).Messages, static m => FlatWithBlocks(m).Contains("tool says hi from the raw exchange", StringComparison.Ordinal));
        Assert.Equal(TurnLedgerStatus.AwaitingInput, ledger.Rows[1].Status);

        // Approve summary2, then Turn 3 sees Approved -> settles Settled.
        Assert.True(await todos.SetPlanApprovalAsync("s-plan-await", PlanApproval.TextHash(summary2), PlanApproval.StepsFingerprint(items), ct));
        await RunTurnAsync(host, root, "approved");
        Assert.Equal(TurnLedgerStatus.Settled, ledger.Rows[2].Status);
    }

    [Fact]
    public async Task Plan_approval_refusal_stays_open_alone_and_clears_when_write_tool_follows_in_same_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        using var todos = new Forge.Core.Storage.SqliteTodoStore(workspace);
        var todoTool = new TodoTool(todos, planApprovalRequired: () => true);
        var group = await todos.FindOrCreateGroupAsync("s-plan-refusal", "Plan", ct);
        await todos.SetPlanSummaryAsync("s-plan-refusal", "## Summary\nWork", ct);
        var stepItem = await todos.AddAsync(new TodoAddRequest("s-plan-refusal", "Step 1", null, null, group.Id, TodoOrigin.Agent), ct);

        var provider = new ScriptedProvider(step => step switch
        {
            1 => WithCall(TodoTool.Name, $$"""{"operation":"update","id":"{{stepItem.Id}}","status":"in_progress"}"""),
            2 => Says("Waiting for your approval in the plan panel."),
            3 => WithCall(TodoTool.Name, $$"""{"operation":"update","id":"{{stepItem.Id}}","status":"in_progress"}"""),
            4 => WithCall("write_stub", "{}"),
            _ => Says("Forced execution complete."),
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [todoTool, new StubWriteTool()],
            ApprovalHandler = new AllowAllApprovalHandler(),
            Store = store,
            TurnLedger = ledger,
            Layers = new PromptLayers("system", null, null),
        });
        var root = host.CreateRoot("s-plan-refusal", workspace);

        // Turn 1: TodoTool refuses once -> planApprovalAwaiting stays true -> AwaitingInput.
        await RunTurnAsync(host, root, "turn 1");
        Assert.Equal(TurnLedgerStatus.AwaitingInput, ledger.Rows[0].Status);

        // Turn 2: fresh instance call hits refusal again or starts; if refused, write_stub in same turn clears planApprovalAwaiting -> Settled.
        // Force a second refused step by adding another pending step so PlanApproval.Refusal definitely fires in Turn 2 before write_stub.
        var step2 = await todos.AddAsync(new TodoAddRequest("s-plan-refusal", "Step 2", null, null, group.Id, TodoOrigin.Agent), ct);
        var store2 = new NumberedStore();
        var ledger2 = new SeededLedger();
        var provider2 = new ScriptedProvider(step => step switch
        {
            1 => WithCall(TodoTool.Name, $$"""{"operation":"update","id":"{{step2.Id}}","status":"in_progress"}"""),
            2 => WithCall("write_stub", "{}"),
            _ => Says("Executed despite refusal."),
        });
        using var host2 = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider2,
            Tools = [todoTool, new StubWriteTool()],
            ApprovalHandler = new AllowAllApprovalHandler(),
            Store = store2,
            TurnLedger = ledger2,
            Layers = new PromptLayers("system", null, null),
        });
        await RunTurnAsync(host2, host2.CreateRoot("s-plan-refusal", workspace), "turn with refusal then write");
        Assert.Equal(TurnLedgerStatus.Settled, ledger2.Rows[0].Status);
    }

    [Fact]
    public async Task Mid_turn_interjection_and_same_turn_ask_user_resolution_clear_awaiting_state()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        const string askArgs = """
            {"questions":[{"id":"q1","header":"Auth","question":"JWT or Session?","about":"Auth mode","options":[{"label":"JWT"},{"label":"Session"}]}]}
            """;
        AgentInstance? activeRoot = null;
        var calls = 0;
        var handler = new DelegateQuestionHandler(() =>
        {
            calls++;
            if (calls == 1)
            {
                activeRoot!.Interject("skip discussion and continue");
                return new UserQuestionResponse(
                    UserQuestionOutcome.Answered,
                    [new UserQuestionAnswer("q1", [], null, false, Discussion: new UserQuestionDiscussion(UserQuestionDiscussReason.NeedsContext, "explain"))]);
            }

            if (calls == 2)
            {
                return new UserQuestionResponse(
                    UserQuestionOutcome.Answered,
                    [new UserQuestionAnswer("q1", [], null, false, Discussion: new UserQuestionDiscussion(UserQuestionDiscussReason.NeedsContext, "explain"))]);
            }

            return new UserQuestionResponse(
                UserQuestionOutcome.Answered,
                [new UserQuestionAnswer("q1", ["JWT"])]);
        });
        var provider = new ScriptedProvider(step => step switch
        {
            1 => WithCall(AskUserTool.Name, askArgs),
            2 => Says("Understood, continuing with JWT."),
            3 => WithCall(AskUserTool.Name, askArgs),
            4 => WithCall(AskUserTool.Name, askArgs),
            _ => Says("Configured JWT auth."),
        });

        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Store = store,
            TurnLedger = ledger,
            QuestionHandler = handler,
            Layers = new PromptLayers("system", null, null),
        });
        activeRoot = host.CreateRoot("s-clear-await", workspace);

        // Turn 1: discussion ask_user followed by mid-turn user interjection -> clears askUserDiscussionAwaiting -> Settled.
        await RunTurnAsync(host, activeRoot, "turn 1");
        Assert.Equal(TurnLedgerStatus.Settled, ledger.Rows[0].Status);

        // Turn 2: first ask_user returns discussion, second ask_user returns answered option -> clears awaiting -> Settled.
        await RunTurnAsync(host, activeRoot, "turn 2");
        Assert.Equal(TurnLedgerStatus.Settled, ledger.Rows[1].Status);
    }

    [Theory]
    [InlineData(new[] { TurnLedgerStatus.AwaitingInput, TurnLedgerStatus.Cancelled }, 0)]
    [InlineData(new[] { TurnLedgerStatus.AwaitingInput, TurnLedgerStatus.AwaitingInput, TurnLedgerStatus.Cancelled }, 0)]
    [InlineData(new[] { TurnLedgerStatus.AwaitingInput, TurnLedgerStatus.Stalled }, 2)]
    [InlineData(new[] { TurnLedgerStatus.Cancelled, TurnLedgerStatus.AwaitingInput }, 1)]
    public void ClosedCount_handles_awaiting_input_combined_with_cancelled_and_stalled_boundaries(
        TurnLedgerStatus[] statuses,
        int expectedClosed)
    {
        var ledger = new SeededLedger();
        for (var i = 0; i < statuses.Length; i++)
        {
            ledger.Seed("s-bound", i + 1, $"task {i + 1}", $"reply {i + 1}", (i * 10) + 1, (i + 1) * 10);
            ledger.Rows[i] = ledger.Rows[i] with { Status = statuses[i] };
        }

        Assert.Equal(expectedClosed, ManagedContext.ClosedCount(ledger.Rows));
    }

    [Theory]
    [InlineData("Should we proceed with option A?", true)]
    [InlineData("请确认是否继续？", true)]
    [InlineData("**需要我继续吗？**", true)]
    [InlineData("Proceed now? (Y/N)", false)]
    [InlineData("(Are you ready?)", true)]
    [InlineData("Use `?` as the placeholder", false)]
    [InlineData("Check this:\n```\nvar x = ok ? 1 : 0;\n```", false)]
    [InlineData("Example:\n```\nisReady?", false)]
    [InlineData("Should we keep this?\n```\nvar x = 1;\n```", false)]
    [InlineData("~~~\nvar x = ok?\n~~~", false)]
    [InlineData("```csharp\nvar x = 1;\n```\nReady?", true)]
    [InlineData("The placeholder is `?`", false)]
    [InlineData("Use `?`?", true)]
    [InlineData("Done.\n\nReady to commit?", true)]
    public void EndsWithQuestion_distinguishes_prose_questions_from_code_blocks_and_inline_code(string text, bool expected)
    {
        Assert.Equal(expected, AgentLoop.EndsWithQuestion(text));
    }

    private sealed class AllowAllApprovalHandler : IApprovalHandler
    {
        public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct) =>
            ValueTask.FromResult(ApprovalDecision.Allow);
    }

    private sealed class StubQuestionHandler(UserQuestionResponse response) : IUserQuestionHandler
    {
        public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct) =>
            ValueTask.FromResult(response);
    }

    private sealed class QueueQuestionHandler(Queue<UserQuestionResponse> responses) : IUserQuestionHandler
    {
        public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct) =>
            ValueTask.FromResult(responses.Dequeue());
    }

    private sealed class DelegateQuestionHandler(Func<UserQuestionResponse> next) : IUserQuestionHandler
    {
        public ValueTask<UserQuestionResponse> AskAsync(UserQuestionRequest request, CancellationToken ct) =>
            ValueTask.FromResult(next());
    }

    private sealed class StubWriteTool : ITool
    {
        public ToolDefinition Definition { get; } = new("write_stub", "writes a change", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("wrote"));
    }

    private sealed class FailingTool : ITool
    {
        public ToolDefinition Definition { get; } = new("failing_tool", "returns an error", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("boom", IsError: true));
    }

    private sealed class FailingShellStubTool : ITool
    {
        public ToolDefinition Definition { get; } = new("shell", "shell stub", """{"type":"object","properties":{"command":{"type":"string"}}}""");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("[--- exit: 1 · duration: 10ms ---]\nfailed"));
    }

    private static ChatMessage Says(string text) => new(MessageRole.Assistant, [new TextBlock(text)]);

    private static ChatMessage WithCall(string name, string arguments) =>
        new(MessageRole.Assistant, [new ToolCallBlock("call_1", name, arguments)]);

    private static async Task RunTurnAsync(AgentHost host, AgentInstance root, string task)
    {
        await foreach (var _ in host.RunAsync(root, task, CancellationToken.None))
        {
        }
    }

    /// <summary>A tool whose n-th answer is 20,000 characters that open with its own number, so a result can be told apart and measured.</summary>
    private sealed class SequencedDumpTool : ITool
    {
        public const string Name = "dump";

        private int calls;

        public static string Text(int number) => $"batch-{number} ".PadRight(20_000, 'x');

        public ToolDefinition Definition { get; } = new(Name, "answers a long text", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult(Text(Interlocked.Increment(ref calls))));
    }

    /// <summary>Answers one call with a marker the next turn must no longer see once the turn became an entry.</summary>
    private sealed class StubReadTool : ITool
    {
        public ToolDefinition Definition { get; } = new(
            "read",
            "read a file",
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("tool says hi from the raw exchange"));
    }

    [Fact]
    public async Task Orphan_pending_turn_with_no_assistant_output_is_reconciled_and_never_duplicates_next_turn_prompt()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        const string prompt = "目前 @.gitignore 内忽略了哪些文件";
        var seq1 = await store.AppendAsync("s-orphan-empty", ChatMessage.User(prompt), null, TestContext.Current.CancellationToken);
        await ledger.BeginAsync(
            new TurnLedgerBegin("s-orphan-empty", 1, prompt, "p", "m", "main", 0, seq1, DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        var provider = new ScriptedProvider(_ => Says(Answered));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = store,
        });
        var root = host.CreateRoot("s-orphan-empty", workspace);

        await RunTurnAsync(host, root, prompt);
        await RunTurnAsync(host, root, "say hi");

        Assert.Equal(TurnLedgerStatus.Failed, ledger.Rows[0].Status);
        Assert.Equal(seq1, ledger.Rows[0].ToSeq);
        Assert.Equal(TurnLedgerStatus.Settled, ledger.Rows[1].Status);

        var turn2Msgs = RequestOf(provider, 0).Messages;
        Assert.Equal(2, turn2Msgs.Count);
        Assert.Equal(prompt, Flat(turn2Msgs[1]));

        var turn3Msgs = RequestOf(provider, 1).Messages;
        Assert.Equal(prompt, Flat(turn3Msgs[1]));
        var receipt = Assert.IsType<ToolResultBlock>(Assert.Single(turn3Msgs[4].Content)).Content;
        Assert.Contains("\"turn\":2", receipt, StringComparison.Ordinal);
        Assert.DoesNotContain("\"turn\":1", receipt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Orphan_pending_turn_with_partial_tool_exchange_reconciles_to_failed_and_preserves_open_tail()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        var s1 = await store.AppendAsync("s-orphan-tools", ChatMessage.User("first ask"), null, TestContext.Current.CancellationToken);
        await ledger.BeginAsync(
            new TurnLedgerBegin("s-orphan-tools", 1, "first ask", "p", "m", "main", 0, s1, DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        var s2 = await store.AppendAsync("s-orphan-tools", new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", """{"path":"src/A.cs"}""")]), null, TestContext.Current.CancellationToken);
        var s3 = await store.AppendAsync("s-orphan-tools", new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "file body")]), null, TestContext.Current.CancellationToken);

        var provider = new ScriptedProvider(_ => Says(Answered));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = store,
        });
        var root = host.CreateRoot("s-orphan-tools", workspace);

        await RunTurnAsync(host, root, "continue");
        await RunTurnAsync(host, root, "third");

        Assert.Equal(TurnLedgerStatus.Failed, ledger.Rows[0].Status);
        Assert.Equal(s3, ledger.Rows[0].ToSeq);
        Assert.Equal(s2, ledger.Rows[0].AnswerSeq);

        var continued = RequestOf(provider, 0).Messages;
        Assert.Contains(continued, m => m.Role == MessageRole.Tool && FlatWithBlocks(m).Contains("file body", StringComparison.Ordinal));
        Assert.Single(continued, m => m.Role == MessageRole.User && Flat(m) == "first ask");

        var after = RequestOf(provider, 1).Messages;
        Assert.DoesNotContain(after, m => FlatWithBlocks(m).Contains("file body", StringComparison.Ordinal));
        Assert.Single(after, m => m.Role == MessageRole.User && Flat(m) == "first ask");
        Assert.Contains("src/A.cs", ledger.Rows[0].ReadFiles);
    }

    [Fact]
    public async Task Awaiting_input_followed_by_empty_cutoff_keeps_awaiting_open_and_excludes_orphaned_prompt()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        var s1 = await store.AppendAsync("s-await-empty", ChatMessage.User("investigate"), null, TestContext.Current.CancellationToken);
        await store.AppendAsync("s-await-empty", new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "read", """{"path":"src/A.cs"}""")]), null, TestContext.Current.CancellationToken);
        var s3 = await store.AppendAsync("s-await-empty", new ChatMessage(MessageRole.Tool, [new ToolResultBlock("c1", "raw-read-output")]), null, TestContext.Current.CancellationToken);
        var s4 = await store.AppendAsync("s-await-empty", Says("Proceed?"), null, TestContext.Current.CancellationToken);
        ledger.Seed("s-await-empty", 1, "investigate", "Proceed?", s1, s4);
        ledger.Rows[0] = ledger.Rows[0] with { Status = TurnLedgerStatus.AwaitingInput, AnswerSeq = s4 };

        var s5 = await store.AppendAsync("s-await-empty", ChatMessage.User("orphaned ask"), null, TestContext.Current.CancellationToken);
        ledger.Seed("s-await-empty", 2, "orphaned ask", string.Empty, s5, s5);
        ledger.Rows[1] = ledger.Rows[1] with { Status = TurnLedgerStatus.Failed, AnswerSeq = 0 };

        Assert.Equal(0, ManagedContext.ClosedCount(ledger.Rows));
        Assert.False(ManagedContext.HasFolded(ledger.Rows));

        var reloaded = await SessionHistory.LoadAsync(store, "s-await-empty", TestContext.Current.CancellationToken, ledger);
        Assert.Contains(reloaded, m => m.Message.Role == MessageRole.Tool && FlatWithBlocks(m.Message).Contains("raw-read-output", StringComparison.Ordinal));
        Assert.DoesNotContain(reloaded, m => m.Message.Role == MessageRole.User && Flat(m.Message) == "orphaned ask");

        var provider = new ScriptedProvider(_ => Says(Answered));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new StubReadTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = store,
        });
        var root = host.CreateRoot("s-await-empty", workspace);

        await RunTurnAsync(host, root, "yes proceed");

        var sent = RequestOf(provider, 0).Messages;
        Assert.Contains(sent, m => m.Role == MessageRole.Tool && FlatWithBlocks(m).Contains("raw-read-output", StringComparison.Ordinal));
        Assert.DoesNotContain(sent, m => m.Role == MessageRole.User && Flat(m) == "orphaned ask");
    }

    [Fact]
    public async Task Empty_cutoff_rows_do_not_consume_keep_recent_slots_or_emit_empty_fold_blocks()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        ledger.Seed("s-fold-empty", 1, "t1", "a1", 1, 2);
        ledger.Seed("s-fold-empty", 2, "empty", string.Empty, 3, 3);
        ledger.Rows[1] = ledger.Rows[1] with { Status = TurnLedgerStatus.Failed, AnswerSeq = 0, Folded = true };
        ledger.Seed("s-fold-empty", 3, "t3", "a3", 4, 5);
        ledger.Seed("s-fold-empty", 4, "t4", "a4", 6, 7);

        Assert.False(ManagedContext.HasFolded(ledger.Rows));
        var built = ManagedContext.Build(ledger.Rows);
        Assert.DoesNotContain(built, m => Flat(m).Contains("compacted:", StringComparison.Ordinal));

        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new ScriptedProvider(_ => Says(Answered)),
            Tools = [new StubReadTool()],
            Layers = new PromptLayers("sys", null, null),
            TurnLedger = ledger,
            Store = store,
            Options = new AgentOptions { Compaction = new CompactionPolicy { KeepRecentTurns = 3 } },
        });
        var root = host.CreateRoot("s-fold-empty", workspace);
        root.ReplaceHistory((await SessionHistory.LoadAsync(store, "s-fold-empty", TestContext.Current.CancellationToken, ledger)).ToList());

        var compacted = await host.CompactAsync(root, null, TestContext.Current.CancellationToken);
        Assert.Null(compacted);
        Assert.False(ledger.Rows[0].Folded);
    }

    [Fact]
    public async Task SessionHistory_load_excludes_empty_orphan_pending_row_consistently_with_loop()
    {
        var store = new NumberedStore();
        var ledger = new SeededLedger();
        var s1 = await store.AppendAsync("s-hist-pending", ChatMessage.User("q1"), null, TestContext.Current.CancellationToken);
        var s2 = await store.AppendAsync("s-hist-pending", Says("a1"), null, TestContext.Current.CancellationToken);
        ledger.Seed("s-hist-pending", 1, "q1", "a1", s1, s2);
        var s3 = await store.AppendAsync("s-hist-pending", ChatMessage.User("crashed q2"), null, TestContext.Current.CancellationToken);
        await ledger.BeginAsync(
            new TurnLedgerBegin("s-hist-pending", 2, "crashed q2", "p", "m", "main", 0, s3, DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);

        var reloaded = await SessionHistory.LoadAsync(store, "s-hist-pending", TestContext.Current.CancellationToken, ledger);

        Assert.DoesNotContain(reloaded, m => m.Message.Role == MessageRole.User && Flat(m.Message) == "crashed q2");
        Assert.Equal(4, reloaded.Count);
    }
}
