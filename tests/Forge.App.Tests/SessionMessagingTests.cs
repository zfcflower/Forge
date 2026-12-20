using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Session-to-session delivery in the multi-main-session model: a root agent may message another Active main session of the
/// same workspace; the target runs one turn through the app's endpoint and posts a receipt back. A delivery whose initiator
/// left Active is dropped when its turn comes up, with no turn and no receipt.
/// </summary>
public sealed class SessionMessagingTests : IDisposable
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(10);
    private readonly string directory = TempDirectories.Create("forge-session-messaging-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Delivery_runs_on_another_active_main_session_and_returns_its_receipt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await Harness.CreateAsync(directory, ct);
        var target = await harness.AddSessionAsync("Worker", ct);
        var sent = await harness.SendAsync("Worker", "inspect the change", ct);
        Assert.False(sent.IsError, sent.Text);

        var receipt = await harness.Endpoint.FirstReceipt.Task.WaitAsync(Watchdog, ct);
        var request = Assert.Single(harness.Endpoint.Requests);
        Assert.Equal(target.Id, request.SessionId);
        Assert.Equal("inspect the change", request.Message);
        Assert.Equal(harness.Root.Id, request.FromSessionId);
        Assert.Equal("Root", request.FromName);
        Assert.Equal(harness.Root.Id, harness.Endpoint.Receipts[0].Initiator);
        Assert.Equal(target.Id, harness.Endpoint.Receipts[0].From);
        Assert.Contains("Worker", receipt, StringComparison.Ordinal);
        Assert.Contains("turn report", receipt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_report_past_the_receipt_caps_is_saved_to_a_retained_file_and_named_in_the_receipt()
    {
        var ct = TestContext.Current.CancellationToken;
        var outputDirectory = Path.Combine(directory, FileToolOutputStore.FolderName);
        var outputs = new FileToolOutputStore(outputDirectory);
        await using var harness = await Harness.CreateAsync(directory, ct, outputs);
        await harness.AddSessionAsync("Worker", ct);
        var report = string.Join('\n', Enumerable.Range(1, 400).Select(static line => "report line " + line + " " + new string('r', 40)));
        harness.Endpoint.OnRun = (_, _) => Task.FromResult<SessionTurnOutcome?>(
            new SessionTurnOutcome(report, SessionReplyStatus.Completed, null));

        Assert.False((await harness.SendAsync("Worker", "summarize", ct)).IsError);
        var receipt = await harness.Endpoint.FirstReceipt.Task.WaitAsync(Watchdog, ct);

        var path = Assert.Single(Directory.GetFiles(outputDirectory));
        Assert.Contains("full report saved to " + path, receipt, StringComparison.Ordinal);
        Assert.DoesNotContain("read_artifact", receipt, StringComparison.Ordinal);
        Assert.Equal(report, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Target_resolution_rejects_self_missing_archived_ambiguous_and_cross_workspace_sessions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await Harness.CreateAsync(directory, ct);

        var self = await harness.SendAsync("Root", "message", ct);
        Assert.True(self.IsError);
        Assert.Contains("no other active session", self.Text, StringComparison.OrdinalIgnoreCase);

        var missing = await harness.SendAsync("Nobody", "message", ct);
        Assert.True(missing.IsError);
        Assert.Contains("no other active session", missing.Text, StringComparison.OrdinalIgnoreCase);

        var gone = await harness.AddSessionAsync("Gone", ct);
        Assert.True(await harness.Store.SetStatusAsync(gone.Id, SessionStatus.Archived, ct));
        var archived = await harness.SendAsync("Gone", "message", ct);
        Assert.True(archived.IsError);
        Assert.Contains("no longer active", archived.Text, StringComparison.OrdinalIgnoreCase);

        await harness.AddSessionAsync("Dup", ct);
        await harness.AddSessionAsync("Dup", ct);
        var ambiguous = await harness.SendAsync("Dup", "message", ct);
        Assert.True(ambiguous.IsError);
        Assert.Contains("ambiguous", ambiguous.Text, StringComparison.OrdinalIgnoreCase);

        var otherWorkspace = Path.Combine(directory, "elsewhere");
        Directory.CreateDirectory(otherWorkspace);
        await harness.Store.CreateAsync(new SessionCreate(otherWorkspace, "Far"), ct);
        var far = await harness.SendAsync("Far", "message", ct);
        Assert.True(far.IsError);
        Assert.Empty(harness.Endpoint.Requests);
    }

    [Fact]
    public async Task A_delivery_whose_initiator_left_active_is_dropped_without_a_turn_or_receipt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await Harness.CreateAsync(directory, ct);
        await harness.AddSessionAsync("Worker", ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Endpoint.OnRun = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return new SessionTurnOutcome("first report", SessionReplyStatus.Completed, null);
        };

        var first = await harness.SendAsync("Worker", "first message", ct);
        Assert.False(first.IsError, first.Text);
        await entered.Task.WaitAsync(Watchdog, ct);
        var second = await harness.SendAsync("Worker", "second message", ct);
        Assert.False(second.IsError, second.Text);

        var dropped = new DropWatcher(harness.Root.Id);
        using var logging = ForgeLog.Use(dropped);
        Assert.True(await harness.Store.SetStatusAsync(harness.Root.Id, SessionStatus.Archived, ct));
        release.TrySetResult();

        await harness.Endpoint.FirstReceipt.Task.WaitAsync(Watchdog, ct);
        await dropped.Dropped.Task.WaitAsync(Watchdog, ct);

        var request = Assert.Single(harness.Endpoint.Requests);
        Assert.Equal("first message", request.Message);
        Assert.DoesNotContain(harness.Endpoint.Receipts, receipt => receipt.Text.Contains("second message", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_delivery_with_no_live_target_view_ends_in_a_failed_receipt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await Harness.CreateAsync(directory, ct);
        await harness.AddSessionAsync("Worker", ct);
        harness.Endpoint.OnRun = static (_, _) => Task.FromResult<SessionTurnOutcome?>(null);

        var sent = await harness.SendAsync("Worker", "hello", ct);
        Assert.False(sent.IsError, sent.Text);
        var receipt = await harness.Endpoint.FirstReceipt.Task.WaitAsync(Watchdog, ct);
        Assert.Contains(SessionReplies.Marker, receipt, StringComparison.Ordinal);
        Assert.Contains("no open view", receipt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelling_pending_deliveries_stops_the_running_turn_and_answers_the_queued_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await Harness.CreateAsync(directory, ct);
        await harness.AddSessionAsync("Worker", ct);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Endpoint.OnRun = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new SessionTurnOutcome("unreachable", SessionReplyStatus.Completed, null);
        };

        Assert.False((await harness.SendAsync("Worker", "running", ct)).IsError);
        await entered.Task.WaitAsync(Watchdog, ct);
        Assert.False((await harness.SendAsync("Worker", "queued", ct)).IsError);

        var stopped = harness.Host.SessionMessaging.CancelPending("user stop");
        Assert.Equal(2, stopped);

        await harness.Endpoint.WaitForReceiptCountAsync(2, ct);
        Assert.Single(harness.Endpoint.Requests);
        Assert.Contains(harness.Endpoint.Receipts, entry => entry.Text.Contains("user stop", StringComparison.Ordinal));
        Assert.All(harness.Endpoint.Receipts, entry =>
        {
            Assert.Contains(SessionReplies.Marker, entry.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("unreachable", entry.Text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Only_the_root_surface_holds_message_session()
    {
        await using var store = TempDirectories.Sessions(directory);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("no provider is built in this test"),
            Tools = [],
            Store = store,
            Layers = new PromptLayers("sys", null, null),
        });

        var root = host.SelectTools(null, depth: 0);
        var childTools = new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ToolPermissions.FromAllowList(["read"]));
        var child = host.SelectTools(childTools, depth: 1);
        Assert.Contains(MessageSessionTool.Name, root.Definitions.Select(static definition => definition.Name));
        Assert.DoesNotContain(MessageSessionTool.Name, child.Definitions.Select(static definition => definition.Name));
    }

    private sealed class FakeEndpoint : ISessionMessageEndpoint
    {
        private readonly Lock gate = new();
        private readonly List<SessionTurnRequest> requests = [];
        private readonly List<(string Initiator, string Text, string? From)> receipts = [];

        public TaskCompletionSource<string> FirstReceipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<SessionTurnRequest, CancellationToken, Task<SessionTurnOutcome?>>? OnRun { get; set; }

        public TaskCompletionSource ReceiptCountReached { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<SessionTurnRequest> Requests
        {
            get
            {
                lock (gate)
                {
                    return [.. requests];
                }
            }
        }

        public IReadOnlyList<(string Initiator, string Text, string? From)> Receipts
        {
            get
            {
                lock (gate)
                {
                    return [.. receipts];
                }
            }
        }

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct)
        {
            lock (gate)
            {
                requests.Add(request);
            }

            return OnRun is { } run
                ? run(request, ct)
                : Task.FromResult<SessionTurnOutcome?>(new SessionTurnOutcome("turn report", SessionReplyStatus.Completed, null));
        }

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId)
        {
            var text = string.Join("\n", message.Content.OfType<TextBlock>().Select(static block => block.Text));
            lock (gate)
            {
                receipts.Add((initiatorSessionId, text, fromSessionId));
                ReceiptCountReached.TrySetResult();
            }

            FirstReceipt.TrySetResult(text);
            return Task.FromResult(true);
        }

        public async Task WaitForReceiptCountAsync(int count, CancellationToken ct)
        {
            while (true)
            {
                Task next;
                lock (gate)
                {
                    if (receipts.Count >= count)
                    {
                        return;
                    }

                    ReceiptCountReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    next = ReceiptCountReached.Task;
                }

                await next.WaitAsync(Watchdog, ct);
            }
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private Harness(SqliteSessionStore store, AgentHost host, SessionInfo root, FakeEndpoint endpoint)
        {
            Store = store;
            Host = host;
            Root = root;
            Endpoint = endpoint;
        }

        public SqliteSessionStore Store { get; }

        public AgentHost Host { get; }

        public SessionInfo Root { get; }

        public FakeEndpoint Endpoint { get; }

        public static async Task<Harness> CreateAsync(string directory, CancellationToken ct, IToolOutputStore? outputs = null)
        {
            Directory.CreateDirectory(directory);
            var store = TempDirectories.Sessions(directory);
            var root = await store.CreateAsync(new SessionCreate(directory, "Root"), ct);
            var endpoint = new FakeEndpoint();
            var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => throw new InvalidOperationException("this test never runs a model turn"),
                Tools = [],
                Layers = new PromptLayers("sys", null, null),
                Store = store,
                SessionMessages = () => endpoint,
                ToolOutputs = outputs,
            });
            _ = host.CreateRoot(root.Id, root.WorkspacePath);
            return new Harness(store, host, root, endpoint);
        }

        public Task<SessionInfo> AddSessionAsync(string title, CancellationToken ct) =>
            Store.CreateAsync(new SessionCreate(Root.WorkspacePath, title), ct);

        public Task<ToolResult> SendAsync(string target, string message, CancellationToken ct) =>
            Host.SessionMessaging.SendAsync(
                new ToolContext(Root.Id, Root.WorkspacePath) { MessageSeq = 7 },
                target,
                message,
                ct);

        public async ValueTask DisposeAsync()
        {
            Host.Dispose();
            await Store.DisposeAsync().ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
        }
    }

    private sealed class DropWatcher(string initiator) : ILoggerFactory
    {
        private readonly string initiatorSessionId = initiator;

        public TaskCompletionSource Dropped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => new Watcher(this);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class Watcher(DropWatcher owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var text = formatter(state, exception);
                if (text.Contains("delivery dropped", StringComparison.Ordinal)
                    && text.Contains(owner.initiatorSessionId, StringComparison.Ordinal))
                {
                    owner.Dropped.TrySetResult();
                }
            }
        }
    }
}
