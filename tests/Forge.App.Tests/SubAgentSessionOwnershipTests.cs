using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The sub-agents an agent session spawns belong to that session: they never appear on the root's tab, and the root's model
/// cannot reuse or continue them. One <see cref="AgentHost"/> holds both trees, which is why the boundary has to be stated in
/// the code that routes events (forge-app-sessions/R6) and in the reuse pool (forge-core-sessions/R5).
/// </summary>
[Collection("forge-app-ui")]
public sealed class SubAgentSessionOwnershipTests : IDisposable
{
    private const string SharedFile = "src/Forge.App/Views/SubAgentView.axaml";

    private readonly string directory = TempDirectories.Create("forge-subagent-owner-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    /// <summary>
    /// The reported defect: a Worker spawned by an agent session was drawn under the root session as well, because the root
    /// tab's long-lived event sink received every child of the shared host. The second root turn is the ordering witness - the
    /// foreign start was queued long before it, and a later turn of this tab means the queue has been drained.
    /// </summary>
    [Fact]
    public Task A_child_of_an_agent_session_never_reaches_the_root_tab() =>
        SharedUi.RunAsync(async () =>
        {
            var store = TempDirectories.Sessions(directory);
            var root = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "sub-agent ownership"),
                CancellationToken.None);
            var provider = new OwnershipProvider();
            var runtime = new SessionRuntime(
                new AgentRuntimeServices(
                    ProviderFactory: _ => provider,
                    HostClient: null,
                    Store: store,
                    Catalog: store,
                    Todos: TempDirectories.Todos(directory),
                    Model: new ModelSettings("test-model")),
                root);
            using var http = new HttpClient();
            var tab = new SessionWorkspaceViewModel(
                root,
                runtime,
                checkpoints: null,
                store,
                new ProviderServices(Path.Combine(directory, "settings.json"), directory, http))
            {
                AutoResumeDelay = TimeSpan.FromMinutes(5),
            };

            var turns = 0;
            var firstTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ =>
            {
                if (Interlocked.Increment(ref turns) == 1)
                {
                    firstTurn.TrySetResult();
                }
                else
                {
                    secondTurn.TrySetResult();
                }
            };

            try
            {
                // The root's own turn first: this is what installs the tab's long-lived sink on the runtime.
                tab.Draft = "ROOT FIRST";
                tab.SendCommand.Execute(null);
                await firstTurn.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // An agent session under the same root spawns a Worker. Its own sink is the only place that child may land.
                var agentEvents = new List<AgentEvent>();
                var definition = new AgentDefinition("Worker", "a worker", "p", new ModelSettings("test-model"), ["read"]);
                var outcome = await runtime.StartUserChildAsync(
                    definition,
                    "AGENT SESSION TASK: map the call sites",
                    [],
                    "Worker 1",
                    value =>
                    {
                        lock (agentEvents)
                        {
                            agentEvents.Add(value);
                        }
                    },
                    CancellationToken.None);
                Assert.False(outcome.IsError, outcome.Text);

                AgentSubAgentStarted childStart;
                lock (agentEvents)
                {
                    // Exactly once: the session's funnel is now the only path for a spawned child (the turn that spawned it is
                    // not a second one), and the child is spawned by the session's own agent (session-1), not by the root.
                    childStart = Assert.Single(
                        agentEvents.OfType<AgentSubAgentStarted>(),
                        static start => string.Equals(start.ChildId, "Worker-1", StringComparison.Ordinal));
                }

                Assert.Equal("session-1", childStart.AgentId);
                Assert.NotEmpty(childStart.ChildSessionId);

                // One more root turn: by the time it ends, every event queued before it has been handled.
                tab.Draft = "ROOT TASK";
                tab.SendCommand.Execute(null);
                await secondTurn.Task.WaitAsync(TimeSpan.FromMinutes(1));

                Assert.Empty(tab.SubAgents);
                Assert.Empty(tab.AgentSnapshots());
                Assert.DoesNotContain(
                    "agent:",
                    string.Join(';', tab.SubAgents.Select(static agent => agent.AgentId)),
                    StringComparison.Ordinal);
            }
            finally
            {
                tab.Dispose();
                store.Dispose();
            }
        });

    /// <summary>
    /// The pool a spawn looks through is the caller's own tree. Both doors are covered: the task-scored automatic reuse and an
    /// explicit <c>resumeId</c>, in both directions, while the agent session itself keeps continuing its own child.
    /// </summary>
    [Fact]
    public async Task A_root_only_reuses_and_continues_the_children_it_spawned()
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"])]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            store: null,
            new AgentOptions { MaxSubAgentDepth = 2 })
        {
            RootSessionId = "root-session",
        };
        scheduler.Runner = static (instance, message, sink, ct) =>
        {
            instance.Add(message, 0);
            var answer = ChatMessage.Assistant("done.");
            instance.Add(answer, 1);
            return Task.FromResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
        };

        // Only a session's own top agent delegates: register the user-driven agent session so the scheduler holds it as one.
        var userSession = await scheduler.StartUserSessionAsync(
            new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"]),
            ChatMessage.User("open the agent session"),
            sessionTitle: "Agent session",
            rootSessionId: "root-session",
            workingDirectory: Directory.GetCurrentDirectory(),
            NoOpAgentEventSink.Instance,
            CancellationToken.None);
        Assert.False(userSession.IsError, userSession.Text);

        // One child of the agent session, then one of the root's own.
        var agentChild = await SpawnAsync(
            scheduler,
            parentId: userSession.AgentId,
            new ToolContext("agent-session", Directory.GetCurrentDirectory(), 1),
            $"Review {SharedFile} and report what it renders.");
        Assert.False(agentChild.IsError, agentChild.Text);
        Assert.Equal("Worker-1", agentChild.AgentId);

        var rootChild = await SpawnAsync(
            scheduler,
            parentId: "root",
            new ToolContext("root-session", Directory.GetCurrentDirectory(), 0),
            $"Also center the badge in {SharedFile}.");
        Assert.False(rootChild.IsError, rootChild.Text);

        // The root's task names the same file as the agent session's child, which is exactly the affinity that used to hand
        // that child's conversation to the root. It starts a child of its own instead.
        Assert.Equal("Worker-2", rootChild.AgentId);

        // By id, in both directions: another tree's agent answers like an unknown id.
        var acrossFromRoot = await SpawnAsync(
            scheduler,
            parentId: "root",
            new ToolContext("root-session", Directory.GetCurrentDirectory(), 0),
            "continue the review",
            resumeId: "Worker-1");
        Assert.True(acrossFromRoot.IsError);
        Assert.Contains("No sub-agent with id 'Worker-1' exists.", acrossFromRoot.Text, StringComparison.Ordinal);

        var acrossFromAgentSession = await SpawnAsync(
            scheduler,
            parentId: userSession.AgentId,
            new ToolContext("agent-session", Directory.GetCurrentDirectory(), 1),
            "continue the badge work",
            resumeId: "Worker-2");
        Assert.True(acrossFromAgentSession.IsError);
        Assert.Contains("No sub-agent with id 'Worker-2' exists.", acrossFromAgentSession.Text, StringComparison.Ordinal);

        // A model-spawned child is the bottom of the tree: a spawn from it is refused like any other refusal and no
        // grandchild is created for it.
        var grandchild = await scheduler.SpawnAsync(
            "Worker",
            "Count the sand grains.",
            resumeId: null,
            new ToolContext("grandchild-parent-session", Directory.GetCurrentDirectory(), 1),
            NoOpAgentEventSink.Instance,
            parentId: rootChild.AgentId,
            CancellationToken.None,
            reuse: false);
        Assert.True(grandchild.IsError);
        Assert.Contains("Sub-agents cannot spawn sub-agents", grandchild.Text, StringComparison.Ordinal);
        Assert.False(scheduler.TryGetInstance("Worker-3", out _));

        // Its own child is still a normal continuation: the boundary is the tree, not the host.
        var ownResume = await SpawnAsync(
            scheduler,
            parentId: userSession.AgentId,
            new ToolContext("agent-session", Directory.GetCurrentDirectory(), 1),
            "continue the review",
            resumeId: "Worker-1");
        Assert.False(ownResume.IsError, ownResume.Text);
        Assert.Equal("Worker-1", ownResume.AgentId);
    }

    /// <summary>
    /// The boundary survives a restart on the App side too, not only in Core's instance table. A reopened agent session knows
    /// its own session id before the run starts, so its own start event must still claim the session (and its funnel) for
    /// itself - keyed off "this start is the session's own child session", not off "this run did not know its id yet".
    /// (forge-app-sessions/R6)
    /// </summary>
    [Fact]
    public Task A_child_of_a_resumed_agent_session_lands_on_its_own_tab() => SharedUi.RunAsync(async () =>
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "resumed ownership"),
            CancellationToken.None);
        var provider = new OwnershipProvider();
        var definition = new AgentDefinition("Worker", "a worker", "p", new ModelSettings("test-model"), ["read"]);

        // First process: the agent session is opened under the root and says one thing, which creates its row.
        string agentSessionId;
        var first = new SessionRuntime(Services(provider, store), root);
        try
        {
            var opening = new List<AgentEvent>();
            await first.StartUserChildAsync(
                definition,
                "just start",
                [],
                "Worker 1",
                value =>
                {
                    lock (opening)
                    {
                        opening.Add(value);
                    }
                },
                CancellationToken.None);
            lock (opening)
            {
                agentSessionId = Assert.Single(opening.OfType<AgentSubAgentStarted>()).ChildSessionId;
            }
        }
        finally
        {
            first.Dispose();
        }

        // Second process: a fresh runtime over the same store, a root tab that has run a turn (so its funnel is registered),
        // then the stored agent session resumed the way a reopened tab resumes it.
        var restarted = new SessionRuntime(Services(provider, store), root);
        using var http = new HttpClient();
        var rootTab = new SessionWorkspaceViewModel(
            root,
            restarted,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };

        var firstTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rootTab.TurnCompleted += _ => firstTurn.TrySetResult();
        try
        {
            rootTab.Draft = "ROOT FIRST";
            rootTab.SendCommand.Execute(null);
            await firstTurn.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Empty(rootTab.SubAgents);

            var child = await restarted.ResumeUserChildAsync(agentSessionId, directory, definition, CancellationToken.None);
            var collected = new List<AgentEvent>();
            await restarted.RunUserChildTurnAsync(
                child,
                "AGENT SESSION TASK: map the call sites",
                [],
                value =>
                {
                    lock (collected)
                    {
                        collected.Add(value);
                    }
                },
                CancellationToken.None);

            AgentSubAgentStarted childStart;
            lock (collected)
            {
                // The session's own start names the ROOT as its parent; the start of what it spawned names the session's agent
                // id. Only the second one is the worker's.
                childStart = Assert.Single(
                    collected.OfType<AgentSubAgentStarted>(),
                    start => string.Equals(start.AgentId, child.Id, StringComparison.Ordinal)
                             && !string.Equals(start.ChildId, child.Id, StringComparison.Ordinal));
            }

            // The worker the resumed session spawned is its own: it reaches that tab's sink and never the root's roster.
            Assert.Equal("Worker-1", childStart.ChildId);
            Assert.NotEqual(agentSessionId, childStart.ChildSessionId);
            Assert.Empty(rootTab.SubAgents);
            Assert.Empty(rootTab.AgentSnapshots());
        }
        finally
        {
            rootTab.Dispose();
            restarted.Dispose();
            store.Dispose();
        }
    });

    /// <summary>
    /// A restart restores the same boundary: the walk from the root down the stored parent links gives each child the session
    /// whose tree it belongs to, so a restored child of an agent session is still not the root's to continue.
    /// </summary>
    [Fact]
    public async Task After_a_restart_a_child_still_belongs_to_the_session_that_spawned_it()
    {
        string rootId;
        string agentSessionId;
        await using (var store = new SqliteSessionStore(directory))
        {
            var root = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "restart ownership"),
                CancellationToken.None);
            rootId = root.Id;
            var agentSession = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "agent session")
                {
                    ParentSessionId = root.Id,
                    ChildDriver = "user",
                },
                CancellationToken.None);
            agentSessionId = agentSession.Id;

            var first = Scheduler(store);
            // The user-driven session has to be held by the scheduler as one: only a session's own top agent delegates.
            var userInstance = await first.ResumeUserSessionAsync(
                agentSessionId,
                directory,
                new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"]),
                CancellationToken.None);
            var spawned = await SpawnAsync(
                first,
                parentId: userInstance.Id,
                new ToolContext(agentSessionId, directory, 1),
                $"Review {SharedFile}.");
            Assert.False(spawned.IsError, spawned.Text);
            await store.DisposeAsync();
        }

        await using (var store = new SqliteSessionStore(directory))
        {
            var rebuilt = Scheduler(store);
            await rebuilt.RestoreAsync(rootId, CancellationToken.None);

            Assert.True(rebuilt.TryGetInstance("Worker-1", out var restored));
            Assert.Equal(agentSessionId, restored.OwningSession);

            var acrossFromRoot = await SpawnAsync(
                rebuilt,
                parentId: "root",
                new ToolContext(rootId, directory, 0),
                $"Also center the badge in {SharedFile}.",
                resumeId: "Worker-1");
            Assert.True(acrossFromRoot.IsError);
            Assert.Contains("No sub-agent with id 'Worker-1' exists.", acrossFromRoot.Text, StringComparison.Ordinal);

            var resumedUser = await rebuilt.ResumeUserSessionAsync(
                agentSessionId,
                directory,
                new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"]),
                CancellationToken.None);
            var ownResume = await SpawnAsync(
                rebuilt,
                parentId: resumedUser.Id,
                new ToolContext(agentSessionId, directory, 1),
                "continue the review",
                resumeId: "Worker-1");
            Assert.False(ownResume.IsError, ownResume.Text);
            Assert.Equal("Worker-1", ownResume.AgentId);
        }
    }

    private static SubAgentScheduler Scheduler(ISessionStore store)
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"])]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            store,
            new AgentOptions { MaxSubAgentDepth = 2 });
        scheduler.Runner = async (instance, message, sink, ct) =>
        {
            instance.Add(message, await store.AppendAsync(instance.SessionId, message, null, ct));
            var answer = ChatMessage.Assistant("done.");
            instance.Add(answer, await store.AppendAsync(instance.SessionId, answer, null, ct));
            return new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn);
        };
        return scheduler;
    }

    /// <summary>
    /// The root of a host may be given another agent id than <c>root</c> (<see cref="AgentHost.CreateRoot"/> takes one). It is not
    /// in the scheduler's instance table, so the id is what tells a calling root from an unknown caller - and the model's control
    /// tools have to keep reaching the tree the root derived under either name. (forge-core-sessions/R5)
    /// </summary>
    [Fact]
    public async Task A_root_with_its_own_agentId_still_reaches_the_children_it_spawned()
    {
        var scheduler = new SubAgentScheduler(
            new AgentCatalog([new AgentDefinition("Worker", "d", "p", new ModelSettings("m"), ["read"])]),
            new PromptLayers(string.Empty, null, null),
            new PromptComposer(),
            store: null,
            new AgentOptions { MaxSubAgentDepth = 2 })
        {
            RootSessionId = "root-session",
            RootAgentId = "agent-a",
        };
        scheduler.Runner = static (instance, message, sink, ct) =>
        {
            instance.Add(message, 0);
            var answer = ChatMessage.Assistant("done.");
            instance.Add(answer, 1);
            return Task.FromResult(new AgentRunResult("done.", TokenUsage.Empty, StopReason.EndTurn));
        };

        var child = await SpawnAsync(
            scheduler,
            parentId: "agent-a",
            new ToolContext("root-session", Directory.GetCurrentDirectory(), 0),
            $"Review {SharedFile}.");
        Assert.False(child.IsError, child.Text);

        var slots = new AgentSlotPool(2);
        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "agent-a", slots.TryAcquire()!))
        {
            // AlreadyFinished (not NotFound) is the proof the caller was recognised as this host's root.
            Assert.Equal(SubAgentControlResult.AlreadyFinished, scheduler.ModelControl.Stop(child.AgentId, "it is done"));
        }

        using (AgentScope.Enter(NoOpAgentEventSink.Instance, "session-9", slots.TryAcquire()!))
        {
            Assert.Equal(SubAgentControlResult.NotFound, scheduler.ModelControl.Stop(child.AgentId, "not yours"));
        }
    }

    private AgentRuntimeServices Services(IChatProvider provider, SqliteSessionStore store) =>
        new(
            ProviderFactory: _ => provider,
            HostClient: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(directory),
            Model: new ModelSettings("test-model"));

    private static Task<SubAgentOutcome> SpawnAsync(
        SubAgentScheduler scheduler,
        string parentId,
        ToolContext context,
        string task,
        string? resumeId = null) =>
        scheduler.SpawnAsync("Worker", task, resumeId, context, NoOpAgentEventSink.Instance, parentId, CancellationToken.None);

    /// <summary>
    /// The root answers both of its turns; the agent session's first turn spawns a Worker, which answers at once so nothing is
    /// still running when the tab is read.
    /// </summary>
    private sealed class OwnershipProvider : IChatProvider
    {
        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (TestRequests.Carries(request, "CHILD A TASK"))
            {
                await Task.Yield();
                yield return new TextDelta("child A done");
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("child A done")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
                yield break;
            }

            // One spawn per turn: the loop's next request carries the tool result, not the task text, so anything already
            // answered is answered with text. Scripting a second spawn here would spawn (or resume) a child twice and read as a
            // duplicate event.
            if (TestRequests.Carries(request, "AGENT SESSION TASK") && !HasToolResult(request))
            {
                var call = new ToolCallBlock(
                    "spawn-a",
                    "spawn_agent",
                    """{"kind":"Worker","task":"CHILD A TASK: map the call sites"}""");
                yield return new ToolCallStarted(call.Id, call.Name);
                yield return new ToolCallArgumentsDelta(call.Id, call.ArgumentsJson);
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [call]),
                    TokenUsage.Empty,
                    StopReason.ToolUse);
                yield break;
            }

            yield return new TextDelta("back at you");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("back at you")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }

        private static bool HasToolResult(ChatRequest request) =>
            request.Messages.Any(static message => message.Role == MessageRole.Tool);

    }
}
