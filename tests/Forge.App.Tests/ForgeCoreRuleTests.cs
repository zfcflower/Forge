using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Net;
using Forge.Core.Storage;
using Forge.Core.Tools.Web;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The forge-core rules that had no automated test (forge-core "Rules"). Each one is stated as the thing an outside
/// reader can see: what Forge.Core's assembly references, what a turn does with a call nobody may approve, where the
/// per-turn text lives, what a cancelled tool batch leaves in the history, what the message store promises the moment it
/// answers with a seq, which timestamp text the database accepts, and which addresses <c>web_fetch</c> refuses.
/// </summary>
public sealed class ForgeCoreRuleTests : IDisposable
{
    /// <summary>The only shape a <c>forge.db</c> timestamp column may hold.</summary>
    private static readonly Regex CanonicalTimestamp = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}[+-][0-9]{2}:[0-9]{2}\z",
        RegexOptions.CultureInvariant);

    private readonly string directory = TempDirectories.Create("forge-core-rules-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Core depends on <c>Forge.Abstractions</c>, the shared <c>Forge.Logging</c> writer, the BCL and
    /// Microsoft.Data.Sqlite, and on nothing else - no UI, no git, no MCP, no plugin loading. The assembly's own
    /// reference table is the closure a compile creates, so a project reference added to Forge.Core.csproj shows up here
    /// even when no source file mentions it yet, and "the BCL" is settled by what the runtime itself ships rather than by
    /// a hand-copied list of its assembly names.
    /// </summary>
    [Fact]
    public void Core_references_only_abstractions_logging_the_framework_and_sqlite()
    {
        var references = typeof(AgentLoop).Assembly.GetReferencedAssemblies()
            .Select(static reference => reference.Name ?? "")
            .Order(StringComparer.Ordinal)
            .ToArray();

        var framework = Directory.EnumerateFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll")
            .Select(static path => Path.GetFileNameWithoutExtension(path))
            .ToHashSet(StringComparer.Ordinal);

        var outside = references
            .Where(name => !framework.Contains(name))
            .Where(static name => !string.Equals(name, "Forge.Abstractions", StringComparison.Ordinal))
            .Where(static name => !string.Equals(name, "Forge.Logging", StringComparison.Ordinal))
            .Where(static name => !name.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal))
            .ToArray();

        Assert.True(
            outside.Length == 0,
            $"forge-core references {string.Join(", ", outside)}, which is neither the BCL, Forge.Abstractions, Forge.Logging nor Microsoft.Data.Sqlite. The whole table: {string.Join(", ", references)}");

        // The allowed dependencies are really there: a filter that only rejects things would also pass an empty list.
        Assert.Contains("Forge.Abstractions", references);
        Assert.Contains("Forge.Logging", references);
        Assert.Contains(references, static name => name.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal));
    }

    /// <summary>
    /// with no <see cref="IApprovalHandler"/> installed, a call the policy answers <c>Ask</c> is denied -
    /// the tool never runs, the denied event is the call's terminal one, and the model is told so in its tool result.
    /// </summary>
    [Fact]
    public async Task A_call_that_needs_approval_is_denied_when_the_host_has_no_handler()
    {
        var tool = new RecordingTool();
        var provider = new ScriptedProvider("probe_write", """{"path":"../outside.txt"}""");
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [tool],
            Layers = new PromptLayers("sys", null, null),
        });
        var root = host.CreateRoot("session-without-an-approver", directory);

        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "write it", Ct))
        {
            events.Add(evt);
        }

        Assert.Equal(0, tool.Invocations);
        var denied = Assert.Single(events.OfType<AgentApprovalDenied>());
        Assert.Equal(new ToolCall("c1", "probe_write", """{"path":"../outside.txt"}"""), denied.Call);
        Assert.Empty(events.OfType<AgentToolFinished>());

        // The model got a visible denial and the turn went on: the answer is an error result on the call's own id.
        var toolMessage = Assert.Single(provider.Requests[1].Messages, static message => message.Role == MessageRole.Tool);
        var result = Assert.IsType<ToolResultBlock>(Assert.Single(toolMessage.Content));
        Assert.Equal("c1", result.CallId);
        Assert.True(result.IsError);
        Assert.Equal("<system-reminder>The user denied this tool call.</system-reminder>", result.Content);
    }

    /// <summary>
    /// Dynamic context is a chronological system update persisted with the rest of the history: both requests of the turn see
    /// the same update row, and the history and the store keep it. The old carrier and markers are gone.
    /// </summary>
    [Fact]
    public async Task The_dynamic_text_is_persisted_once_as_a_system_update()
    {
        const string Dynamic = "workspace: 3 files changed; time 12:00";
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "Root", Ct);

        var provider = new ScriptedProvider("no_such_tool", "{}");
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            DynamicContext = _ => Dynamic,
        });
        var root = host.CreateRoot(row.Id, row.WorkspacePath);

        await foreach (var _ in host.RunAsync(root, "go", Ct))
        {
        }

        // Two requests in one turn (the unregistered call, then the answer): the update is appended once after the input and
        // stays in history, so both requests project the same system-role row.
        Assert.Equal(2, provider.Requests.Count);
        foreach (var request in provider.Requests)
        {
            var update = Assert.Single(request.Messages, static message => message.Role == MessageRole.System);
            Assert.Equal(Dynamic, Assert.IsType<TextBlock>(Assert.Single(update.Content)).Text);
            Assert.DoesNotContain(
                request.Messages.SelectMany(static message => message.Content).OfType<TextBlock>(),
                static block => block.Text.Contains("<forge-context>", StringComparison.Ordinal));
        }

        // The persisted history and the store keep the same order: input, system update, assistant call, tool result, answer.
        Assert.Equal(
            [MessageRole.User, MessageRole.System, MessageRole.Assistant, MessageRole.Tool, MessageRole.Assistant],
            root.History.Select(static message => message.Role));
        Assert.Contains(
            root.History.SelectMany(static message => message.Content).OfType<TextBlock>(),
            static block => block.Text == Dynamic);

        var stored = await StoredAsync(store, row.Id);
        Assert.Equal(
            [MessageRole.User, MessageRole.System, MessageRole.Assistant, MessageRole.Tool, MessageRole.Assistant],
            stored.Select(static message => message.Message.Role));
        Assert.Contains(
            stored.SelectMany(static message => message.Message.Content).OfType<TextBlock>(),
            static block => block.Text == Dynamic);
        Assert.DoesNotContain(
            stored.SelectMany(static message => message.Message.Content).OfType<TextBlock>(),
            static block => block.Text.Contains("forge-context", StringComparison.Ordinal));
    }

    /// <summary>
    /// when the turn is cancelled mid-batch, every call of that assistant message still gets a result - the
    /// pending ones as a cancelled error - so the tool message pairs with the calls one for one and the history stays legal.
    /// </summary>
    [Fact]
    public async Task A_cancelled_tool_batch_leaves_a_cancelled_result_for_every_pending_call()
    {
        using var turn = new CancellationTokenSource();
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "Root", Ct);
        var provider = new ThreeCallsProvider("hold");
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new CancellingTool(turn)],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
        });
        var root = host.CreateRoot(row.Id, row.WorkspacePath);

        // The turn ends by cancellation, not by failure: the run completes and its cancellation is not reported as one.
        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "hold these", turn.Token))
        {
            events.Add(evt);
        }

        Assert.Empty(events.OfType<AgentFailed>());

        var stored = await StoredAsync(store, row.Id);
        var calls = Assert.Single(stored, static message => message.Message.Role == MessageRole.Assistant)
            .Message.Content.OfType<ToolCallBlock>()
            .ToArray();
        var results = Assert.Single(stored, static message => message.Message.Role == MessageRole.Tool)
            .Message.Content.OfType<ToolResultBlock>()
            .ToArray();

        Assert.Equal(["c1", "c2", "c3"], calls.Select(static call => call.Id));
        Assert.Equal(calls.Select(static call => call.Id), results.Select(static result => result.CallId));
        Assert.All(results, static result =>
        {
            Assert.True(result.IsError);
            Assert.Equal("Cancelled.", result.Content);
        });
    }

    /// <summary>
    /// SQLite is the only copy of a message, so the seq comes back after the row is committed - a separate
    /// connection to the file sees it, and a second store on the same directory reads it back; and a summary row is only
    /// ever appended, so writing a newer one leaves the older row exactly as it was.
    /// </summary>
    [Fact]
    public async Task A_returned_seq_is_already_on_disk_and_compactions_share_the_message_sequence()
    {
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "Root", Ct);
        var seq = await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, Ct);

        // Read the file itself, through its own connection: nothing is waiting in the store's write queue.
        await using (var direct = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=false"))
        {
            await direct.OpenAsync(Ct);
            await using var command = direct.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM messages WHERE session_id = $id AND seq = $seq AND content_json LIKE '%hello%'";
            command.Parameters.AddWithValue("$id", row.Id);
            command.Parameters.AddWithValue("$seq", seq);
            Assert.Equal(1L, await command.ExecuteScalarAsync(Ct));
        }

        // A fresh store on the same directory is the same source of truth - no second, in-memory log.
        await using var reopened = new SqliteSessionStore(directory);
        var stored = await StoredAsync(reopened, row.Id);
        Assert.Equal([seq], stored.Select(static message => message.Seq));
        Assert.Equal("hello", Assert.IsType<TextBlock>(Assert.Single(stored[0].Message.Content)).Text);

        // Compaction rows share the session's sequence stream, so the checkpoint stays ordered with the messages after it.
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var firstSeq = await store.AppendCompactionAsync(
            row.Id,
            new CompactionRecord(row.Id, 0, CompactionStatus.Completed, CompactionReason.Auto, "first", At: at),
            Ct);
        var secondSeq = await store.AppendCompactionAsync(
            row.Id,
            new CompactionRecord(row.Id, 0, CompactionStatus.Completed, CompactionReason.Manual, "second", At: at.AddMinutes(1)),
            Ct);

        Assert.Equal([seq + 1, seq + 2], [firstSeq, secondSeq]);
        var compactions = await store.GetCompactionsAsync(row.Id, Ct);
        Assert.Equal(["first", "second"], compactions.Select(static compaction => compaction.Summary));
        Assert.Equal([firstSeq, secondSeq], compactions.Select(static compaction => compaction.Seq));
        Assert.Equal([at, at.AddMinutes(1)], compactions.Select(static compaction => compaction.At));
        Assert.Equal(secondSeq, await store.LastSeqAsync(row.Id, Ct));
    }

    /// <summary>
    /// every <c>forge.db</c> timestamp column holds the <c>"O"</c> text and nothing else - the guard the
    /// schema installs refuses a foreign shape from any writer, and the reader refuses it rather than guess a zone.
    /// </summary>
    [Fact]
    public async Task Forge_db_timestamps_are_canonical_text_and_a_foreign_shape_is_refused()
    {
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "Root", Ct);
        await store.AppendAsync(row.Id, ChatMessage.User("hello"), null, Ct);

        await using var direct = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=false");
        await direct.OpenAsync(Ct);

        // What the store wrote is the round-trip shape, byte for byte, and the strict reader returns the same instant.
        var created = (string)(await ScalarAsync(direct, "SELECT created_at FROM sessions WHERE id = $id", ("$id", row.Id)))!;
        var at = (string)(await ScalarAsync(direct, "SELECT at FROM messages WHERE session_id = $id", ("$id", row.Id)))!;
        Assert.Matches(CanonicalTimestamp, created);
        Assert.Matches(CanonicalTimestamp, at);
        Assert.Equal(at, StorageDb.FormatTimestamp(StorageDb.ParseCanonicalTimestamp(at, "messages.at", store.DatabasePath, row.Id)));

        // A writer that bypasses the store - a script, an older build - cannot put another shape in the column at all.
        var refused = Assert.Throws<SqliteException>(() => InsertMessage(direct, row.Id, "2026-01-02T03:04:05.123456Z"));
        Assert.Contains(
            "messages.at must hold the canonical forge.db timestamp (yyyy-MM-ddTHH:mm:ss.fffffff+HH:mm)",
            refused.Message,
            StringComparison.Ordinal);

        using (var insertJob = direct.CreateCommand())
        {
            insertJob.CommandText =
                "INSERT INTO background_jobs (id, session_id, owner_session_id, agent_id, kind, description, started_at) " +
                "VALUES ('job-1', $id, $id, NULL, 'shell', 'probe', '2026-01-02T03:04:05.123456Z')";
            insertJob.Parameters.AddWithValue("$id", row.Id);
            var refusedJob = Assert.Throws<SqliteException>(() => insertJob.ExecuteNonQuery());
            Assert.Contains(
                "background_jobs.started_at must hold the canonical forge.db timestamp (yyyy-MM-ddTHH:mm:ss.fffffff+HH:mm)",
                refusedJob.Message,
                StringComparison.Ordinal);
        }

        // And the read is strict: a six-fraction ISO text another tool once wrote is an error, not a near-enough instant.
        var unreadable = Assert.Throws<InvalidDataException>(
            () => StorageDb.ParseCanonicalTimestamp("2026-01-02T03:04:05.123456Z", "at", store.DatabasePath, "row"));
        Assert.Contains("'2026-01-02T03:04:05.123456Z' is not the offset-carrying round-trip timestamp", unreadable.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>web_fetch</c> refuses loopback, private and link-local addresses by default without dialling, and
    /// the client the app hands it - one the <see cref="NetworkStack"/> built - refuses the same address at connect time, so
    /// the check follows the address actually dialled rather than the name it came from.
    /// </summary>
    [Fact]
    public async Task Web_fetch_refuses_loopback_private_and_link_local_addresses_by_default()
    {
        var dialled = new RecordingHandler();
        using var http = new HttpClient(dialled);
        var tool = new WebFetchTool(
            http,
            (host, _) => Task.FromResult<IPAddress[]>(host switch
            {
                "internal.example" => [IPAddress.Parse("10.0.0.5")],
                _ => [IPAddress.Parse("93.184.216.34")],
            }));

        (string Url, string Host, string Address)[] refused =
        [
            ("http://127.0.0.1/", "127.0.0.1", "127.0.0.1"),
            ("http://[::1]/", "::1", "::1"),
            ("http://10.1.2.3/", "10.1.2.3", "10.1.2.3"),
            ("http://172.20.3.4/", "172.20.3.4", "172.20.3.4"),
            ("http://192.168.0.7/", "192.168.0.7", "192.168.0.7"),
            ("http://100.64.0.9/", "100.64.0.9", "100.64.0.9"),
            ("http://169.254.169.254/", "169.254.169.254", "169.254.169.254"),
            ("http://[fe80::1]/", "fe80::1", "fe80::1"),
            ("http://[fd12::3]/", "fd12::3", "fd12::3"),
            ("http://internal.example/", "internal.example", "10.0.0.5"),
        ];

        foreach (var (url, host, address) in refused)
        {
            var result = await tool.InvokeAsync(new ToolCall("call", "web_fetch", JsonSerializer.Serialize(new { url })), new ToolContext("session", directory), Ct);
            Assert.Equal(
                $"web_fetch failed: refused: host '{host}' resolves to a loopback, link-local or private address ({address}). Enable \"allow private network\" in the Web tools settings to fetch it.",
                result.Content);
            Assert.True(result.IsError);
        }

        // None of them reached the client: the refusal is the address, not a request that happened to fail.
        Assert.Equal(0, dialled.Attempts);

        // A public address passes the same gate and is really sent, so the refusals above are the address alone.
        var publicResult = await tool.InvokeAsync(
            new ToolCall("call", "web_fetch", """{"url":"http://example.com/page"}"""),
            new ToolContext("session", directory),
            Ct);
        Assert.Equal(1, dialled.Attempts);
        Assert.Contains("HTTP 503", publicResult.Content, StringComparison.Ordinal);

        // The app's own wiring (forge-app 「Web 工具」): the fetch client comes from NetworkStack with an address filter, and
        // web_fetch lets that filter decide at connect time. The refused address is never dialled - no socket is opened.
        using var stack = new NetworkStack();
        using var wiredHttp = new HttpClient(stack.CreateHandler(new NetworkHandlerOptions
        {
            AddressFilter = static address => !WebFetchTool.IsPrivate(address),
        }));
        var wired = new WebFetchTool(wiredHttp, options: new WebFetchOptions { ConnectsDirectly = stack.ConnectsDirectly });

        var atConnect = await wired.InvokeAsync(
            new ToolCall("call", "web_fetch", """{"url":"http://127.0.0.1/"}"""),
            new ToolContext("session", directory),
            Ct);

        Assert.Equal(
            "web_fetch failed: refused: host '127.0.0.1' resolves to a loopback, link-local or private address (127.0.0.1). Enable \"allow private network\" in the Web tools settings to fetch it.",
            atConnect.Content);
        Assert.True(atConnect.IsError);
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, (string Name, string Value) parameter)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static void InsertMessage(SqliteConnection connection, string sessionId, string timestamp)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO messages (session_id, seq, role, content_json, usage_json, at) VALUES ($id, 2, 'user', '{}', NULL, $at)";
        command.Parameters.AddWithValue("$id", sessionId);
        command.Parameters.AddWithValue("$at", timestamp);
        command.ExecuteNonQuery();
    }

    private static async Task<List<StoredMessage>> StoredAsync(ISessionStore store, string sessionId)
    {
        var messages = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, null, Ct))
        {
            messages.Add(stored);
        }

        return messages;
    }

    /// <summary>A write tool that records whether it ever ran, so a denial shows as a count of zero.</summary>
    private sealed class RecordingTool : ITool
    {
        public ToolDefinition Definition { get; } = new("probe_write", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public int Invocations { get; private set; }

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Invocations++;
            return ValueTask.FromResult(new ToolResult("written"));
        }
    }

    /// <summary>Cancels the turn the moment it is called, then answers with the cancellation the loop has to fill in for.</summary>
    private sealed class CancellingTool(CancellationTokenSource turn) : ITool
    {
        public ToolDefinition Definition { get; } = new("hold", "hold", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            turn.Cancel();
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new ToolResult("held"));
        }
    }

    /// <summary>Answers the first request with one tool call and every later one with a sentence, keeping each request.</summary>
    private sealed class ScriptedProvider(string tool, string arguments) : IChatProvider
    {
        private int calls;

        public string Id => "scripted";

        public List<ChatRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Requests.Add(request);
            var call = Interlocked.Increment(ref calls);
            yield return new MessageCompleted(
                call == 1
                    ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", tool, arguments)])
                    : new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                call == 1 ? StopReason.ToolUse : StopReason.EndTurn);
        }
    }

    /// <summary>Answers with three calls of one tool at once, so a batch is pending when the first one cancels the turn.</summary>
    private sealed class ThreeCallsProvider(string tool) : IChatProvider
    {
        private int calls;

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var call = Interlocked.Increment(ref calls);
            yield return call == 1
                ? new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", tool, "{}"), new ToolCallBlock("c2", tool, "{}"), new ToolCallBlock("c3", tool, "{}")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse)
                : new MessageCompleted(new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]), TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    /// <summary>Stands in for the transport, counting every request that reaches it; it answers 503 so nothing parses.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
