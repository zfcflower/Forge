using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Forge.Abstractions;using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// An agent-session tab interjects into its own running turn, exactly like a root tab interjects into the root's: the message
/// reaches the instance that is running <em>this</em> session's turn. A turn that ends without reaching a tool batch does not
/// hand it back - it reads its inbox once more before it closes and answers in the same turn
/// (forge-core-loop「投递时机」).
/// <para>Driven through the composer's own commands on a real runtime (scripted provider, real store, real loop), so what is
/// asserted is the chip the user sees and the message the model receives - not the branch that decides between them.</para>
/// </summary>
[Collection("forge-app-ui")]
public sealed class AgentSessionInterjectTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-agent-interject-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task An_agent_session_interjects_into_its_own_run_and_the_turn_keeps_going_to_answer_it() =>
        SharedUi.RunAsync(async () =>
        {
            var store = TempDirectories.Sessions(directory);
            var root = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "root session"),
                CancellationToken.None);
            var provider = new GatedProvider();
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
                root with { Id = "draft-1", ParentSessionId = root.Id, ChildDriver = AgentSessionKinds.ChildDriverUser },
                runtime,
                checkpoints: null,
                store,
                new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
                agentSession: new AgentSessionLaunch(root, Ordinal: 1, IsDraft: true, Forge.Core.Prompts.BuiltInAgents.Worker))
            {
                // Nothing fires behind an assertion unless the case asks for it.
                AutoResumeDelay = TimeSpan.FromMinutes(5),
            };

            // What the strip showed at each turn end: nothing may be handed back for this turn.
            var atTurnEnd = new List<IReadOnlyList<(string Text, bool IsInterjection)>>();
            var turns = 0;
            var turnEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ =>
            {
                atTurnEnd.Add([.. tab.Queued.Select(static chip => (chip.Text, chip.IsInterjection))]);
                Interlocked.Increment(ref turns);
                turnEnded.TrySetResult();
            };

            // The tab learns its child session id through the dispatcher, so it can still be null when the first request arrives.
            var childCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.AgentSessionCreated += (_, _) => childCreated.TrySetResult();

            try
            {
                tab.Draft = "first message";
                tab.SendCommand.Execute(null);

                // The first request is in flight: the turn is running on this tab's own child instance, so Enter can interject.
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                if (tab.AgentChildSessionId is null)
                {
                    await childCreated.Task.WaitAsync(TimeSpan.FromMinutes(1));
                }

                Assert.True(tab.IsRunning);
                Assert.Equal("user", (await store.GetSessionAsync(tab.AgentChildSessionId!, CancellationToken.None))!.ChildDriver);

                tab.Draft = "hold on, do it the other way";
                Assert.True(tab.InterjectCommand.CanExecute(null));
                tab.InterjectCommand.Execute(null);

                var chip = Assert.Single(tab.Queued);
                Assert.True(chip.IsInterjection);
                Assert.Equal(SessionStrings.SessionComposerInterjecting, chip.Label);
                Assert.Empty(tab.Draft);

                // The answer ends the turn before any tool batch - which is exactly where the fallback reads the inbox: the
                // turn takes the message, runs one more round and answers inside itself instead of handing it back.
                provider.Release();
                await turnEnded.Task.WaitAsync(TimeSpan.FromMinutes(2));

                Assert.Equal(1, Volatile.Read(ref turns));
                // Nothing was handed back as a queued message: what the strip still shows is the chip of the message this very
                // turn took, which the delivered-interjection event removes.
                Assert.DoesNotContain(Assert.Single(atTurnEnd), static chip => !chip.IsInterjection);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);

                // That round carried it as a user message: what the model read, in the same turn. The request's tail (the
                // worktree notice the shell appends) sits after it, so the assertion does not lean on it being the last one.
                lock (provider.Captured)
                {
                    Assert.Equal(2, provider.Captured.Count);
                    Assert.DoesNotContain(provider.Captured[0], static message => Carries(message, "hold on, do it the other way"));
                    Assert.Contains(provider.Captured[1], static message => Carries(message, "hold on, do it the other way"));
                }

                // The chip went away when the loop took the message - nothing waits for a next turn any more.
                Assert.Empty(tab.Queued);
            }
            finally
            {
                // A failed assertion must not leave the gated request hanging: the turn is stopped and everything released here.
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    /// <summary>Whether one request message is the user message carrying exactly <paramref name="text"/>.</summary>
    private static bool Carries(ChatMessage message, string text) =>
        message.Role == MessageRole.User
        && message.Content.OfType<TextBlock>().Any(block => block.Text == text);

    /// <summary>
    /// Answers the first request only when the test lets it go, so the turn is genuinely in flight while the composer is driven.
    /// Requests after that answer at once, and every request's messages are kept: the case reads what the model was sent.
    /// </summary>
    private sealed class GatedProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;

        /// <summary>Completes when the first request arrived: the turn has started and is waiting for this answer.</summary>
        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<IReadOnlyList<ChatMessage>> Captured { get; } = [];

        public string Id => "gated";

        public void Release() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var index = Interlocked.Increment(ref calls);
            lock (Captured)
            {
                Captured.Add(request.Messages);
            }

            var text = index == 1 ? "working on it" : "done";
            if (index == 1)
            {
                FirstRequest.TrySetResult();
                await release.Task.WaitAsync(ct);
            }

            yield return new TextDelta(text);
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
