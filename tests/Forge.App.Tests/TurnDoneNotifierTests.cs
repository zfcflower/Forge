using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Notifications;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The shell side of the turn-done announcement: held while a session still works, dropped when the turn failed or the
/// user watched it, and delivered once when the session is finally quiet - with the title it had when the turn ended.
/// </summary>
[Collection("forge-app-ui")]
public sealed class TurnDoneNotifierTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-turn-done-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_background_job_holds_the_announcement_until_the_session_is_quiescent() =>
        SharedUi.RunAsync(async () =>
        {
            var jobRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (store, runtime, tab) = await NewJobTabAsync(jobRelease);
            var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = new List<(string Id, string Title, SessionWorkspaceViewModel? Session)>();
            var notifier = new TurnDoneNotifier(
                static _ => false,
                (id, title, session) =>
                {
                    if (session is not null)
                    {
                        session.HasUnread = true;
                    }

                    calls.Add((id, title, session));
                    announced.TrySetResult();
                });
            notifier.Attach(tab);
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.TurnCompleted += _ => turnDone.TrySetResult();
                tab.Draft = "start a background job";
                tab.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // The turn ended while its job still runs: nothing is announced or marked unread yet.
                Assert.True(runtime.HasOutstandingBackgroundJobs);
                Assert.True(notifier.HasPending(tab.SessionId));
                Assert.False(tab.HasUnread);
                Assert.Empty(calls);

                jobRelease.TrySetResult();
                await announced.Task.WaitAsync(TimeSpan.FromMinutes(1));

                var call = Assert.Single(calls);
                Assert.Equal(tab.SessionId, call.Id);
                Assert.Equal("root session", call.Title);
                Assert.Same(tab, call.Session);
                Assert.True(tab.HasUnread);
                Assert.False(notifier.HasPending(tab.SessionId));
            }
            finally
            {
                jobRelease.TrySetResult();
                notifier.Detach(tab);
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_turn_the_user_watched_end_still_announces_once_when_the_session_finishes_off_screen() =>
        SharedUi.RunAsync(async () =>
        {
            var jobRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (store, _, tab) = await NewJobTabAsync(jobRelease);
            var onScreen = true;
            var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = new List<string>();
            var notifier = new TurnDoneNotifier(
                _ => onScreen,
                (id, _, _) =>
                {
                    calls.Add(id);
                    announced.TrySetResult();
                });
            notifier.Attach(tab);
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.TurnCompleted += _ => turnDone.TrySetResult();
                tab.Draft = "start a background job";
                tab.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // The turn ended in front of the user while its job kept running: held, not dropped, so an answer the user
                // walked away from is still announced once the work is really over.
                Assert.True(notifier.HasPending(tab.SessionId));
                Assert.Empty(calls);

                onScreen = false;
                jobRelease.TrySetResult();
                await announced.Task.WaitAsync(TimeSpan.FromMinutes(1));

                Assert.Equal([tab.SessionId], calls);
                Assert.False(notifier.HasPending(tab.SessionId));
            }
            finally
            {
                jobRelease.TrySetResult();
                notifier.Detach(tab);
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_session_the_user_faces_until_its_last_piece_of_work_announces_nothing() =>
        SharedUi.RunAsync(async () =>
        {
            var jobRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (store, _, tab) = await NewJobTabAsync(jobRelease);
            var calls = new List<string>();
            var notifier = new TurnDoneNotifier(static _ => true, (id, _, _) => calls.Add(id));
            notifier.Attach(tab);
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var quiet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.TurnCompleted += _ => turnDone.TrySetResult();
                tab.BecameQuiescent += _ => quiet.TrySetResult();
                tab.Draft = "start a background job";
                tab.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(notifier.HasPending(tab.SessionId));

                jobRelease.TrySetResult();
                await quiet.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // The user faced the transcript when the last of the work finished: the answer landed in front of them.
                Assert.False(notifier.HasPending(tab.SessionId));
                Assert.Empty(calls);
            }
            finally
            {
                jobRelease.TrySetResult();
                notifier.Detach(tab);
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_turn_the_user_watches_and_a_stopped_turn_leave_nothing_pending() =>
        SharedUi.RunAsync(async () =>
        {
            // Watched turn: the answer lands in front of the user, so nothing is held.
            var (store, provider, tab) = await NewGatedTabAsync();
            var calls = new List<string>();
            var watcher = new TurnDoneNotifier(static _ => true, (id, _, _) => calls.Add(id));
            watcher.Attach(tab);
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.TurnCompleted += _ => turnDone.TrySetResult();
                tab.Draft = "watched turn";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                provider.Release();
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.False(watcher.HasPending(tab.SessionId));
                Assert.Empty(calls);

                // Stopped turn: failed, so no answer to announce even off screen.
                var stoppedDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.TurnCompleted += _ => stoppedDone.TrySetResult();
                provider.FirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var stopped = new TurnDoneNotifier(static _ => false, (id, _, _) => calls.Add(id));
                stopped.Attach(tab);
                tab.Draft = "stopped turn";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                tab.Cancel();
                await stoppedDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(tab.LastTurnFailed);
                Assert.False(stopped.HasPending(tab.SessionId));
                Assert.Empty(calls);
                stopped.Detach(tab);
            }
            finally
            {
                provider.Release();
                watcher.Detach(tab);
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_closed_tab_announces_with_the_title_recorded_when_the_turn_ended() =>
        SharedUi.RunAsync(async () =>
        {
            var jobRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (store, _, tab) = await NewJobTabAsync(jobRelease);
            var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = new List<(string Id, string Title, SessionWorkspaceViewModel? Session)>();
            var notifier = new TurnDoneNotifier(
                static _ => false,
                (id, title, session) =>
                {
                    if (session is not null)
                    {
                        session.HasUnread = true;
                    }

                    calls.Add((id, title, session));
                    announced.TrySetResult();
                });
            notifier.Attach(tab);
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.TurnCompleted += _ => turnDone.TrySetResult();
                tab.Draft = "start a background job";
                tab.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(notifier.HasPending(tab.SessionId));

                // The tab closes while the job runs; a title generated after the turn must not rename the announcement.
                notifier.Detach(tab);
                tab.Rename("renamed after the turn");
                var id = tab.SessionId;
                tab.Dispose();

                notifier.AnnouncePending(id);
                await announced.Task.WaitAsync(TimeSpan.FromMinutes(1));

                var call = Assert.Single(calls);
                Assert.Equal(id, call.Id);
                Assert.Equal("root session", call.Title);
                Assert.Null(call.Session);
                Assert.False(notifier.HasPending(id));
            }
            finally
            {
                jobRelease.TrySetResult();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task Closing_a_tab_with_only_a_running_child_defers_release_and_announcement_until_the_child_reports() =>
        SharedUi.RunAsync(async () =>
        {
            var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var childRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var store = TempDirectories.Sessions(directory);
            var root = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "root session"),
                CancellationToken.None);
            var runtime = new SessionRuntime(
                new AgentRuntimeServices(
                    ProviderFactory: _ => new ParentChildProvider(childStarted, childRelease),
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
            var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = new List<(string Id, string Title, SessionWorkspaceViewModel? Session)>();
            var notifier = new TurnDoneNotifier(
                static _ => false,
                (id, title, session) =>
                {
                    calls.Add((id, title, session));
                    announced.TrySetResult();
                });
            notifier.Attach(tab);
            var deferred = new DeferredRuntimeRelease(
                static _ => false,
                _ => released.TrySetResult(),
                notifier.AnnouncePending);
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.TurnCompleted += _ => turnDone.TrySetResult();
                tab.Draft = "delegate the work to a child";
                tab.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
                await childStarted.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(notifier.HasPending(tab.SessionId));

                // The tab closes with only the child running: the runtime must stay alive and nothing may be announced.
                notifier.Detach(tab);
                var id = tab.SessionId;
                deferred.Defer(id, runtime);
                tab.Dispose();
                Pump();
                Assert.Empty(calls);
                Assert.False(released.Task.IsCompleted);

                childRelease.TrySetResult();
                await announced.Task.WaitAsync(TimeSpan.FromMinutes(1));
                await released.Task.WaitAsync(TimeSpan.FromMinutes(1));

                var call = Assert.Single(calls);
                Assert.Equal(id, call.Id);
                Assert.Equal("root session", call.Title);
                Assert.Null(call.Session);
                Assert.False(notifier.HasPending(id));
            }
            finally
            {
                childRelease.TrySetResult();
                deferred.ClearAll();
                notifier.Detach(tab);
                tab.Dispose();
                store.Dispose();
            }
        });
    [Fact]
    public Task A_job_receipt_waking_an_idle_child_keeps_a_closed_tab_deferred_until_the_wake_reports() =>
        SharedUi.RunAsync(async () =>
        {
            var jobRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new WakingChildProvider();
            var (store, root, runtime, tab) = await NewWakingJobTabAsync(provider, new BackgroundProbeTool(jobRelease, jobStarted, "read"));
            var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = new List<(string Id, string Title, SessionWorkspaceViewModel? Session)>();
            var notifier = new TurnDoneNotifier(
                static _ => false,
                (id, title, session) =>
                {
                    calls.Add((id, title, session));
                    announced.TrySetResult();
                });
            notifier.Attach(tab);
            var deferred = new DeferredRuntimeRelease(
                static _ => false,
                _ => released.TrySetResult(),
                notifier.AnnouncePending);
            try
            {
                var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.TurnCompleted += _ => turnDone.TrySetResult();
                tab.Draft = "delegate the work to a child";
                tab.SendCommand.Execute(null);
                await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
                await jobStarted.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // Close the tab once the child's first run has finished and its background job is the only live work.
                var childIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void CheckIdle()
                {
                    if (!runtime.HasLiveSubAgents)
                    {
                        childIdle.TrySetResult();
                    }
                }

                runtime.LiveSubAgentsChanged += CheckIdle;
                CheckIdle();
                await childIdle.Task.WaitAsync(TimeSpan.FromMinutes(1));
                runtime.LiveSubAgentsChanged -= CheckIdle;
                Assert.True(runtime.HasOutstandingBackgroundJobs);
                Assert.True(notifier.HasPending(tab.SessionId));

                notifier.Detach(tab);
                var id = tab.SessionId;
                deferred.Defer(id, runtime);
                tab.Dispose();
                Pump();
                Assert.Empty(calls);
                Assert.False(released.Task.IsCompleted);

                // The job settles and its receipt wakes the idle child, whose wake round is held open on the provider.
                jobRelease.TrySetResult();
                await provider.WakeStarted.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Pump();
                Assert.Empty(calls);
                Assert.False(released.Task.IsCompleted);

                provider.WakeRelease.TrySetResult();
                await announced.Task.WaitAsync(TimeSpan.FromMinutes(1));
                await released.Task.WaitAsync(TimeSpan.FromMinutes(1));

                var call = Assert.Single(calls);
                Assert.Equal(id, call.Id);
                Assert.Equal("root session", call.Title);
                Assert.Null(call.Session);
                Assert.False(notifier.HasPending(id));
            }
            finally
            {
                jobRelease.TrySetResult();
                provider.WakeRelease.TrySetResult();
                deferred.ClearAll();
                notifier.Detach(tab);
                tab.Dispose();
                store.Dispose();
            }
        });
    /// <summary>The shell gates sending on a configured provider; this harness registers one so SendCommand runs.</summary>
    private ProviderServices ConfiguredProviders(HttpClient http) =>
        TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http));

    private async Task<(SqliteSessionStore Store, SessionRuntime Runtime, SessionWorkspaceViewModel Tab)> NewJobTabAsync(        TaskCompletionSource jobRelease)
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
        return (store, runtime, tab);
    }

    private async Task<(SqliteSessionStore Store, GatedProvider Provider, SessionWorkspaceViewModel Tab)> NewGatedTabAsync()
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

    /// <summary>Root delegates once; the child holds its answer until released, so the scheduler run stays live.</summary>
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

    /// <summary>Drains the dispatcher queued callbacks run on.</summary>
    private static void Pump()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    private async Task<(SqliteSessionStore Store, SessionInfo Root, SessionRuntime Runtime, SessionWorkspaceViewModel Tab)> NewWakingJobTabAsync(
        IChatProvider provider,
        ITool tool)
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
                Model: new ModelSettings("test-model"))
            {
                FileTools = [tool],
            },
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
        return (store, root, runtime, tab);
    }

    /// <summary>Root delegates to a Worker; the Worker's first run starts a background job and its wake round waits on the test.</summary>
    private sealed class WakingChildProvider : IChatProvider
    {
        private int childCalls;
        private int rootCalls;

        public TaskCompletionSource WakeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WakeRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "waking-child";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ChatMessage message;
            if (request.Messages.Any(static item =>
                    item.Content.OfType<TextBlock>().Any(static block => block.Text.Contains("child task", StringComparison.Ordinal))))
            {
                var call = Interlocked.Increment(ref childCalls);
                if (call == 1)
                {
                    message = new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("call-bg", "read", "{}")]);
                }
                else if (call == 2)
                {
                    message = new ChatMessage(MessageRole.Assistant, [new TextBlock("job started")]);
                }
                else
                {
                    WakeStarted.TrySetResult();
                    await WakeRelease.Task.WaitAsync(ct);
                    message = new ChatMessage(MessageRole.Assistant, [new TextBlock("woken done")]);
                }
            }
            else if (request.Messages.Any(static item =>
                         item.Content.OfType<TextBlock>().Any(static block => block.Text.Contains("delegate the work", StringComparison.Ordinal))))
            {
                var call = Interlocked.Increment(ref rootCalls);
                message = call == 1
                    ? new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock("call-spawn", "spawn_agent", @"{""kind"":""Worker"",""task"":""child task""}")])
                    : new ChatMessage(MessageRole.Assistant, [new TextBlock("delegated")]);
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

    private sealed class BackgroundProbeTool(TaskCompletionSource release, TaskCompletionSource? started = null, string name = "probe_bg") : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "probe", "{}");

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
            started?.TrySetResult();
            return new ToolResult($"running in the background (shell ID: {handle.Id})");
        }
    }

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

    private sealed class GatedProvider : IChatProvider
    {
        private TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstRequest { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "gated";

        public void Release()
        {
            release.TrySetResult();
            release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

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