using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An agent session's own name, end to end: a real store, a real runtime and one scripted model on the tab's own child instance.
/// The child's first turn may call <c>set_title</c> - the naming line rides that turn's requests and the name lands on the
/// child's row, so the tab reads as the task rather than as the root's title - and its second turn is refused, which is what
/// keeps the name settled.
/// </summary>
[Collection("forge-app-ui")]
public sealed class AgentSessionNamingTests : IDisposable
{
    private const string RootTitle = "根会话";
    private const string ChildTitle = "跑测试并汇总";
    private const string SecondName = "第二次改名";

    private readonly string directory = TempDirectories.Create("forge-agent-title-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task An_agent_session_names_its_own_row_in_its_first_turn_and_is_refused_afterwards() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, RootTitle), CancellationToken.None);
        var provider = new ScriptedProvider(
            new Script("set_title", $$"""{"title":"{{ChildTitle}}"}"""),
            new Script(),
            new Script("set_title", $$"""{"title":"{{SecondName}}"}"""),
            new Script());
        var runtime = Runtime(store, root, provider);
        using var http = new HttpClient();
        var tab = Draft(root, runtime, root, store, http);

        try
        {
            // A draft's label is the child's own name - never the root's.
            Assert.Equal("Worker 1", tab.Title);

            await SendAndWaitAsync(tab, "跑一遍测试");
            await FlushUiAsync();

            // The line that asks for a name rode the turn's first request, the model's name reached the tool, and it stopped
            // once the name landed: no second ask on that turn's next request.
            Assert.Contains("Session title", Suffix(provider.Captured[0]), StringComparison.Ordinal);
            Assert.Contains("Chat title set to", Results(provider.Captured[1]), StringComparison.Ordinal);
            Assert.DoesNotContain("Session title", Suffix(provider.Captured[1]), StringComparison.Ordinal);

            var childId = tab.AgentChildSessionId;
            Assert.NotNull(childId);
            var named = await store.GetSessionAsync(childId, CancellationToken.None);
            Assert.NotNull(named);
            Assert.Equal(ChildTitle + " · Worker", named.Title);
            Assert.Equal(SessionTitleSource.Agent, named.TitleSource);

            // The cards an approval or a question opens for this child read the runtime's own registry, which follows
            // the write.
            Assert.Equal(ChildTitle + " · Worker", ((IAgentSessionScope)runtime).ChildSessionTitle(childId));

            // Everything the shell shows reads the store's name: the label, its unread spelling, and the tip's full path.
            Assert.Equal(ChildTitle + " · Worker", tab.Title);
            Assert.Equal(ChildTitle + " · Worker", tab.TabTitle);
            Assert.Equal(RootTitle + " › " + ChildTitle + " · Worker", tab.AgentFullTitle);

            // The second turn is not its first: no line, and the model's attempt is answered by what the tab still shows.
            await SendAndWaitAsync(tab, "再跑一次");
            await FlushUiAsync();

            Assert.Equal(4, provider.Captured.Count);
            Assert.DoesNotContain("Session title", Suffix(provider.Captured[2]), StringComparison.Ordinal);
            Assert.Contains("Chat title kept: this chat's name is already settled.", Results(provider.Captured[3]), StringComparison.Ordinal);
            var afterSecond = await store.GetSessionAsync(childId, CancellationToken.None);
            Assert.NotNull(afterSecond);
            Assert.Equal(ChildTitle + " · Worker", afterSecond.Title);
            Assert.Equal(ChildTitle + " · Worker", tab.Title);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task A_draft_under_an_already_named_root_still_names_itself() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, RootTitle), CancellationToken.None);
        Assert.True(await ((ISessionCatalog)store).TryTitleAsync(root.Id, "已经命名过的根", SessionTitleSource.Agent, CancellationToken.None));

        // The shell hands the draft the root row it read from the store - the named one, title_source and all.
        root = (await store.GetSessionAsync(root.Id, CancellationToken.None))!;
        var provider = new ScriptedProvider(
            new Script("set_title", $$"""{"title":"{{ChildTitle}}"}"""),
            new Script());
        var runtime = Runtime(store, root, provider);
        using var http = new HttpClient();
        var tab = Draft(root, runtime, root, store, http);

        // What the tab's Info says the moment the run's start event materializes the row: the row is the child's own, so its
        // title_source is NULL - the root's settled name must not survive into it (a first turn stopped before writing a
        // message leaves the naming window open, and this is what that later turn reads).
        string? sourceAtMaterialization = "not materialized";
        tab.AgentSessionCreated += (_, _) => sourceAtMaterialization = tab.Info.TitleSource;

        try
        {
            await SendAndWaitAsync(tab, "跑一遍测试");
            await FlushUiAsync();

            Assert.Null(sourceAtMaterialization);

            // The root's settled name is not the child's: its first turn is still the one that may name it.
            Assert.Contains("Session title", Suffix(provider.Captured[0]), StringComparison.Ordinal);
            var childId = tab.AgentChildSessionId;
            Assert.NotNull(childId);
            var named = await store.GetSessionAsync(childId, CancellationToken.None);
            Assert.NotNull(named);
            Assert.Equal(ChildTitle + " · Worker", named.Title);
            Assert.Equal(SessionTitleSource.Agent, named.TitleSource);
            Assert.Equal(ChildTitle + " · Worker", tab.Title);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task A_draft_rehomed_onto_another_roots_runtime_keeps_its_naming_wiring() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var oldRoot = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "旧根"), CancellationToken.None);
        // The same branch hands over to a successor: a child row that the promotion makes the root, so only one root ever holds
        // the workspace. The view's move is what this case is about.
        var newRoot = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "新根")
            {
                ParentSessionId = oldRoot.Id,
                ChildDriver = AgentSessionKinds.ChildDriverUser,
                AgentKind = "Worker",
            },
            CancellationToken.None);
        var provider = new ScriptedProvider(
            new Script("set_title", $$"""{"title":"{{ChildTitle}}"}"""),
            new Script());
        var oldRuntime = Runtime(store, oldRoot, provider);
        var newRuntime = Runtime(store, newRoot, provider);
        using var http = new HttpClient();
        var tab = Draft(oldRoot, oldRuntime, oldRoot, store, http);

        try
        {
            // A promotion re-homes the draft before its first message: from here on the tab runs on the new root's runtime,
            // and the naming line it is served has to come from that one - the old runtime's hook would answer nothing.
            tab.RehomeTo(newRoot, newRuntime);
            await SendAndWaitAsync(tab, "跑一遍测试");
            await FlushUiAsync();

            Assert.Contains("Session title", Suffix(provider.Captured[0]), StringComparison.Ordinal);
            var childId = tab.AgentChildSessionId;
            Assert.NotNull(childId);
            var named = await store.GetSessionAsync(childId, CancellationToken.None);
            Assert.NotNull(named);
            Assert.Equal(ChildTitle + " · Worker", named.Title);
            Assert.Equal(newRoot.Id, named.ParentSessionId);
            // The name came back through the new runtime's TitleNamed, so the tab and its tree row show it.
            Assert.Equal(ChildTitle + " · Worker", tab.Title);
        }
        finally
        {
            tab.Dispose();
            oldRuntime.Dispose();
            newRuntime.Dispose();
            store.Dispose();
        }
    });

    /// <summary>Sends one message and waits for that turn to end, so the next assertion reads a settled tab.</summary>
    private static async Task SendAndWaitAsync(SessionWorkspaceViewModel tab, string text)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnTurnCompleted(SessionWorkspaceViewModel _) => ended.TrySetResult();
        tab.TurnCompleted += OnTurnCompleted;
        try
        {
            tab.Draft = text;
            tab.SendCommand.Execute(null);
            await ended.Task.WaitAsync(TimeSpan.FromMinutes(1));
        }
        finally
        {
            tab.TurnCompleted -= OnTurnCompleted;
        }
    }

    /// <summary>
    /// Drains what the turn posted to the UI thread - the model's name reaches the tab through it - before the tab is read.
    /// </summary>
    private static Task FlushUiAsync() =>
        Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background).GetTask();

    /// <summary>One runtime for a root row, hosting whatever this test's scripted model says.</summary>
    private SessionRuntime Runtime(SqliteSessionStore store, SessionInfo root, IChatProvider provider) =>
        new(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                HostClient: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);

    /// <summary>
    /// A draft agent-session tab the way the shell builds one: the root's row with the draft's own id and parent link, so the
    /// <c>title_source</c> it carries is the root's - which the naming window must not read as the child's.
    /// </summary>
    private SessionWorkspaceViewModel Draft(
        SessionInfo root,
        SessionRuntime runtime,
        SessionInfo source,
        ISessionStore store,
        HttpClient http) =>
        new(
            source with
            {
                Id = "draft-" + Guid.NewGuid().ToString("n")[..8],
                ParentSessionId = root.Id,
                ChildDriver = AgentSessionKinds.ChildDriverUser,
            },
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
            agentSession: new AgentSessionLaunch(root, Ordinal: 1, IsDraft: true, Forge.Core.Prompts.BuiltInAgents.Worker));

    /// <summary>The trailing dynamic suffix of a request - the last user message, which is where the naming line rides.</summary>
    private static string Suffix(IReadOnlyList<ChatMessage> messages) =>
        messages[^1].Content.OfType<TextBlock>().Aggregate(string.Empty, (text, block) => text + block.Text);

    /// <summary>Every tool result the request carries, which is where the model reads set_title's own answer.</summary>
    private static string Results(IReadOnlyList<ChatMessage> messages) =>
        string.Join(
            '\n',
            messages
                .SelectMany(message => message.Content)
                .OfType<ToolResultBlock>()
                .SelectMany(result => result.Blocks)
                .OfType<TextBlock>()
                .Select(block => block.Text));

    private sealed record Script(string? CallName = null, string? ArgumentsJson = null);

    /// <summary>Answers one script entry per request: a tool call, or the end of the turn.</summary>
    private sealed class ScriptedProvider(params Script[] scripts) : IChatProvider
    {
        private int calls;

        public string Id => "scripted";

        public List<IReadOnlyList<ChatMessage>> Captured { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            lock (Captured)
            {
                Captured.Add([.. request.Messages]);
            }

            if (scripts[calls] is { CallName: { } name } script)
            {
                var index = Interlocked.Increment(ref calls);
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new ToolCallBlock($"c{index}", name, script.ArgumentsJson ?? "{}")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse);
                yield break;
            }

            Interlocked.Increment(ref calls);
            yield return new MessageCompleted(ChatMessage.Assistant("done"), TokenUsage.Empty, StopReason.EndTurn);
        }
    }
}
