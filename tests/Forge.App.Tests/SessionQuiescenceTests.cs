using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// When a session counts as "all done" (forge-app turn-done notification): a turn's end is not the end of the work - a queued
/// next turn, a running sub-agent or a not-yet-started next turn keeps it going, and the shell is told once, after the last of
/// them is gone. Driven through the composer and the agent-event surface on a real runtime, like the idle-signal tests.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SessionQuiescenceTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-quiescence-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_turn_ending_with_nothing_behind_it_becomes_quiescent_only_after_the_run_unwinds() =>
        SharedUi.RunAsync(async () =>
        {
            var (store, provider, tab) = await NewTabAsync();
            try
            {
                var quiescent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var events = new List<string>();
                tab.TurnCompleted += _ =>
                {
                    events.Add("turn-completed:" + tab.IsQuiescent + ":" + tab.HasActiveTurn);
                };
                tab.BecameQuiescent += _ =>
                {
                    events.Add("quiescent");
                    quiescent.TrySetResult();
                };

                tab.Draft = "do the thing";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.False(tab.IsQuiescent);

                provider.Release();
                await quiescent.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // The edge is raised once the turn object is gone - not inside TurnCompleted, where HasActiveTurn still holds.
                Assert.Equal(["turn-completed:False:True", "quiescent"], events);
                Assert.True(tab.IsQuiescent);
                Assert.False(tab.HasActiveTurn);
            }
            finally
            {
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_queued_message_keeps_the_session_working_until_the_queue_has_drained() =>
        SharedUi.RunAsync(async () =>
        {
            var (store, provider, tab) = await NewTabAsync();
            try
            {
                var quiescent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var count = 0;
                var completedAt = new List<bool>();
                tab.TurnCompleted += _ => completedAt.Add(tab.IsQuiescent);
                tab.BecameQuiescent += _ =>
                {
                    Interlocked.Increment(ref count);
                    quiescent.TrySetResult();
                };

                tab.Draft = "first message";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                tab.Draft = "queued message";
                tab.QueueCommand.Execute(null);
                Assert.True(tab.HasQueued);
                Assert.False(tab.IsQuiescent);

                provider.Release();
                await quiescent.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // Two turns ran back to back and neither turn end was the end of the session's work; one edge, at the end.
                Assert.Equal([false, false], completedAt);
                Assert.Equal(1, count);
                Assert.True(tab.IsQuiescent);
                Assert.False(tab.HasQueued);
                Assert.False(tab.IsRunning);
            }
            finally
            {
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_running_sub_agent_holds_quiescence_until_it_finishes() =>
        SharedUi.RunAsync(async () =>
        {
            var (store, provider, tab) = await NewTabAsync();
            var at = DateTimeOffset.UtcNow;
            try
            {
                var quiescent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var count = 0;
                tab.BecameQuiescent += _ =>
                {
                    Interlocked.Increment(ref count);
                    quiescent.TrySetResult();
                };
                tab.TurnCompleted += _ => turnDone.TrySetResult();

                tab.Draft = "delegate something";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // A child still working when the root turn ends: the session has answered but the task has not finished.
                tab.OnAgentEvent(new AgentSubAgentStarted("root", "Worker-1", "Worker", "Do the thing.", "test-model", "Worker-1-session", at));
                Pump();
                provider.Release();
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));

                Assert.False(tab.IsRunning);
                Assert.False(tab.IsQuiescent);
                Assert.Equal(0, count);

                tab.OnAgentEvent(new AgentSubAgentFinished("Worker-1", SubAgentStatus.Completed, TokenUsage.Empty, TimeSpan.FromMinutes(1), null, at.AddMinutes(1)));
                Pump();
                await quiescent.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.Equal(1, count);
                Assert.True(tab.IsQuiescent);
            }
            finally
            {
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_fresh_tab_is_quiet_and_each_later_work_cycle_reports_its_own_edge() =>
        SharedUi.RunAsync(async () =>
        {
            var (store, provider, tab) = await NewTabAsync();
            try
            {
                var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var count = 0;
                tab.BecameQuiescent += _ =>
                {
                    var edge = Interlocked.Increment(ref count);
                    if (edge == 1)
                    {
                        first.TrySetResult();
                    }
                    else if (edge == 2)
                    {
                        second.TrySetResult();
                    }
                };

                // A tab built idle raises nothing: the first thing it can report is a real work cycle ending.
                Assert.True(tab.IsQuiescent);
                Assert.Equal(0, Volatile.Read(ref count));

                tab.Draft = "first";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                provider.Release();
                await first.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.Equal(1, Volatile.Read(ref count));

                tab.Draft = "second";
                tab.SendCommand.Execute(null);
                await second.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.Equal(2, Volatile.Read(ref count));
                Assert.True(tab.IsQuiescent);
            }
            finally
            {
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_background_job_keeps_the_session_busy_after_the_turn_and_settling_it_raises_the_edge() =>
        SharedUi.RunAsync(async () =>
        {
            var jobRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (store, _, runtime, tab) = await NewJobTabAsync(jobRelease);
            try
            {
                var quiescent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var count = 0;
                tab.BecameQuiescent += _ =>
                {
                    Interlocked.Increment(ref count);
                    quiescent.TrySetResult();
                };
                tab.TurnCompleted += _ => turnDone.TrySetResult();

                tab.Draft = "start a background job";
                tab.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // The turn has ended but the job it started has not: the session is not done and must not report an edge.
                Assert.False(tab.IsQuiescent);
                Assert.True(runtime.HasOutstandingBackgroundJobs);
                Assert.Equal(0, Volatile.Read(ref count));

                jobRelease.TrySetResult();
                await quiescent.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.False(runtime.HasOutstandingBackgroundJobs);
                Assert.True(tab.IsQuiescent);
                Assert.Equal(1, Volatile.Read(ref count));
            }
            finally
            {
                jobRelease.TrySetResult();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_tab_reopened_on_a_runtime_with_an_outstanding_job_starts_busy_and_reports_the_edge_when_it_settles() =>
        SharedUi.RunAsync(async () =>
        {
            var jobRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (store, root, runtime, first) = await NewJobTabAsync(jobRelease);
            SessionWorkspaceViewModel? reopened = null;
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                first.TurnCompleted += _ => turnDone.TrySetResult();
                first.Draft = "start a background job";
                first.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(runtime.HasOutstandingBackgroundJobs);
                first.Dispose();

                // Reopened onto the runtime that still holds the job: the fresh view must not read quiet from its empty roster.
                using var http = new HttpClient();
                reopened = new SessionWorkspaceViewModel(
                    root,
                    runtime,
                    checkpoints: null,
                    store,
                    ConfiguredProviders(http))
                {
                    AutoResumeDelay = TimeSpan.FromMinutes(5),
                };
                var quiescent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var count = 0;
                reopened.BecameQuiescent += _ =>
                {
                    Interlocked.Increment(ref count);
                    quiescent.TrySetResult();
                };
                Assert.False(reopened.IsQuiescent);
                Assert.Equal(0, Volatile.Read(ref count));

                jobRelease.TrySetResult();
                await quiescent.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(reopened.IsQuiescent);
                Assert.Equal(1, Volatile.Read(ref count));
            }
            finally
            {
                jobRelease.TrySetResult();
                reopened?.Dispose();
                first.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_real_spawned_child_holds_quiescence_until_its_report_and_a_reopened_tab_still_sees_it_busy() =>
        SharedUi.RunAsync(async () =>
        {
            var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var childRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (store, root, runtime, first) = await NewTabWithProviderAsync(new ParentChildProvider(childStarted, childRelease));
            SessionWorkspaceViewModel? reopened = null;
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                first.TurnCompleted += _ => turnDone.TrySetResult();
                first.Draft = "delegate the work to a child";
                first.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
                await childStarted.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // The root turn is over, but the run it spawned is live (and its report not handed over yet): not done.
                Assert.True(runtime.HasLiveSubAgents);
                Assert.False(first.IsQuiescent);
                first.Dispose();

                // Reopened onto that runtime mid-run: the scheduler's live run, not the fresh view's empty roster, says busy.
                reopened = await OpenTabAsync(store, root, runtime);
                var quiescent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var count = 0;
                reopened.BecameQuiescent += _ =>
                {
                    Interlocked.Increment(ref count);
                    quiescent.TrySetResult();
                };
                Assert.False(reopened.IsQuiescent);
                Assert.Equal(0, Volatile.Read(ref count));

                childRelease.TrySetResult();
                await quiescent.Task.WaitAsync(TimeSpan.FromMinutes(1));

                Assert.False(runtime.HasLiveSubAgents);
                Assert.True(reopened.IsQuiescent);
                Assert.Equal(1, Volatile.Read(ref count));
            }
            finally
            {
                childRelease.TrySetResult();
                reopened?.Dispose();
                first.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_blocking_child_spawned_outside_a_turn_keeps_the_session_busy_until_it_returns() =>
        SharedUi.RunAsync(async () =>
        {
            var provider = new GatedChildProvider();
            var (store, _, runtime, tab) = await NewTabWithProviderAsync(provider);
            try
            {
                var quiescent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var count = 0;
                tab.BecameQuiescent += _ =>
                {
                    Interlocked.Increment(ref count);
                    quiescent.TrySetResult();
                };

                var spawning = runtime.SpawnChildAsync("Worker", "child task", static _ => { }, CancellationToken.None);

                // The outside-child count goes up before the host is even resolved: the spawn is work before any run exists.
                Assert.True(runtime.HasLiveSubAgents);
                Assert.False(tab.IsQuiescent);
                Assert.Equal(0, Volatile.Read(ref count));

                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // Still busy while the child runs (a registered run now); no edge until the spawn returns.
                Assert.False(tab.IsQuiescent);
                Assert.Equal(0, Volatile.Read(ref count));

                provider.Release();
                await spawning.WaitAsync(TimeSpan.FromMinutes(1));
                await quiescent.Task.WaitAsync(TimeSpan.FromMinutes(1));

                Assert.True(tab.IsQuiescent);
                Assert.Equal(1, Volatile.Read(ref count));
            }
            finally
            {
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    /// <summary>The shell gates sending on a configured provider; this harness registers one so SendCommand runs.</summary>
    private ProviderServices ConfiguredProviders(HttpClient http)
    {
        var path = Path.Combine(directory, "settings.json");
        var providers = new ProviderServices(path, directory, http);
        providers.Store.Save(
            [
                new ProviderDefinition
                {
                    Id = "probe",
                    PresetId = "custom",
                    DisplayName = "Probe",
                    Protocol = ProviderProtocol.OpenAiCompatible,
                    BaseUrl = "https://example.invalid",
                    CredentialKind = ProviderCredentialKind.ApiKey,
                    Models = ["test-model"],
                    DefaultModel = "test-model",
                    Overrides = new Dictionary<string, ModelMetadata>(StringComparer.Ordinal),
                },
            ],
            "probe",
            ContextWindowDefault.Empty,
            providers.Catalog.ModelCatalogSourceUrl);
        providers.Reload();
        return providers;
    }
    /// <summary>One live tab on a provider that holds its answer until released; every later request answers at once.</summary>
    private async Task<(SqliteSessionStore Store, GatedProvider Provider, SessionWorkspaceViewModel Tab)> NewTabAsync()
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "root session"),
            CancellationToken.None);
        var provider = new GatedProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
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
            ConfiguredProviders(http))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };

        return (store, provider, tab);
    }

    /// <summary>One live tab on a scripted provider whose first call starts the background probe job and whose second answers.</summary>
    private async Task<(SqliteSessionStore Store, SessionInfo Root, SessionRuntime Runtime, SessionWorkspaceViewModel Tab)> NewJobTabAsync(
        TaskCompletionSource jobRelease)
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "root session"),
            CancellationToken.None);
        var provider = new ScriptedToolProvider();
        var services = new AgentRuntimeServices(
            ProviderFactory: _ => provider,
            RunCode: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(directory),
            Model: new ModelSettings("test-model"))
        {
            FileTools = [new BackgroundProbeTool(jobRelease)],
        };
        var runtime = new SessionRuntime(services, root);
        using var http = new HttpClient();
        var tab = new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            ConfiguredProviders(http))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };

        return (store, root, runtime, tab);
    }

    /// <summary>A job started through the shared tracker stays running until the test releases it.</summary>
    private sealed class BackgroundProbeTool(TaskCompletionSource release) : ITool
    {
        public ToolDefinition Definition { get; } = new("probe_bg", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            if (context.BackgroundJobs is not { } jobs)
            {
                return new ToolResult("no background jobs in this context", IsError: true);
            }

            var handle = await jobs.StartAsync(
                BackgroundJobKinds.Shell,
                "probe job",
                async token =>
                {
                    await release.Task.WaitAsync(token).ConfigureAwait(false);
                    return new BackgroundJobResult(false, "probe job done", Footer: null, SelfBounded: false);
                }).ConfigureAwait(false);
            return new ToolResult($"running in the background (shell ID: {handle.Id})");
        }
    }

    /// <summary>First request starts the probe tool, every later request ends the turn with plain text.</summary>
    private sealed class ScriptedToolProvider : IChatProvider
    {
        private int calls;

        public string Id => "scripted-tool";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var message = Interlocked.Increment(ref calls) == 1
                ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("call-bg", "probe_bg", "{}")])
                : new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.EndTurn);
        }
    }
    /// <summary>A fresh live tab/runtime pair on a provider the case supplies.</summary>
    private async Task<(SqliteSessionStore Store, SessionInfo Root, SessionRuntime Runtime, SessionWorkspaceViewModel Tab)> NewTabWithProviderAsync(
        IChatProvider provider)
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "root session"),
            CancellationToken.None);
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        return (store, root, runtime, await OpenTabAsync(store, root, runtime));
    }

    /// <summary>Another view of an existing runtime, the way reopening a closed session tab sees it.</summary>
    private async Task<SessionWorkspaceViewModel> OpenTabAsync(SqliteSessionStore store, SessionInfo root, SessionRuntime runtime)
    {
        await Task.Yield();
        using var http = new HttpClient();
        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            ConfiguredProviders(http))
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
    }

    /// <summary>Root delegates once; the child holds its answer until released, so its run and report are observable.</summary>
    private sealed class ParentChildProvider(TaskCompletionSource childStarted, TaskCompletionSource childRelease) : IChatProvider
    {
        public string Id => "parent-child";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ChatMessage message;
            if (request.Messages.Any(static item =>
                    item.Content.OfType<TextBlock>().Any(static block => block.Text.Contains("child task", StringComparison.Ordinal))))
            {
                childStarted.TrySetResult();
                await childRelease.Task.WaitAsync(ct);
                message = new ChatMessage(MessageRole.Assistant, [new TextBlock("child done")]);
            }
            else if (request.Messages.Any(static item =>
                         item.Role == MessageRole.Assistant && item.Content.OfType<ToolCallBlock>().Any()))
            {
                message = new ChatMessage(MessageRole.Assistant, [new TextBlock("delegated")]);
            }
            else if (request.Messages.Any(static item =>
                         item.Content.OfType<TextBlock>().Any(static block => block.Text.Contains("delegate", StringComparison.Ordinal))))
            {
                message = new ChatMessage(
                    MessageRole.Assistant,
                    [new ToolCallBlock("call-spawn", "spawn_agent", @"{""kind"":""Worker"",""task"":""child task""}")]);
            }
            else
            {
                message = new ChatMessage(MessageRole.Assistant, [new TextBlock("title")]);
            }

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(message, TokenUsage.Empty, StopReason.EndTurn);
        }
    }

    /// <summary>Answers one child request only when released.</summary>
    private sealed class GatedChildProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "gated-child";

        public void Release() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            FirstRequest.TrySetResult();
            await release.Task.WaitAsync(ct);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("child done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
    /// <summary>Drains the dispatcher, which the coalescer posts the queued agent events to.</summary>
    private static void Pump()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class GatedProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "gated";

        public void Release() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            FirstRequest.TrySetResult();
            await release.Task.WaitAsync(ct);
            yield return new TextDelta("done");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}