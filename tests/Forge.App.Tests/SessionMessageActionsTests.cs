using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The optimistic Stop and the user-message hover actions, matching OpenCode Desktop: Stop leaves running on the press,
/// sends the button back to Send, removes the working state and lets the waiting queue resume; a stop the run does not
/// confirm in time puts the run back with a warning. A user bubble's footer copies the message, forks the settled history
/// before it into a new root session with the prompt restored, and rewinds to it with an Undo toast; the rewound tail is
/// removed from the store and the next model context on the next send, its worktree file changes are restored from the turn
/// snapshots, and Undo puts those files back too.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SessionMessageActionsTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-message-actions-");
    private readonly HttpClient http = new();

    public void Dispose()
    {
        http.Dispose();
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task Stop_leaves_running_at_once_and_resumes_the_waiting_queue_when_the_run_ends() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("stop queue", [
            ("first question", "first answer"),
        ]);
        var provider = new StopProvider();
        var (runtime, tab) = NewTab(store, root, provider);
        try
        {
            var completions = 0;
            var allDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ =>
            {
                if (Interlocked.Increment(ref completions) == 2)
                {
                    allDone.TrySetResult();
                }
            };

            tab.Draft = "running question";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.True(tab.IsRunning);
            Assert.True(tab.TryQueueMessage("queued after stop"));
            Assert.Single(tab.Queued);

            var card = tab.Transcript.Current!;
            Assert.True(card.IsWorking);
            Assert.Contains(tab.Transcript.FlatRows(), static row => row is TurnWorkingViewModel);

            tab.Cancel();

            // On the press, in the same UI turn: the tab is no longer running, Stop is Send again, the working row and
            // live line are gone, and the queue has not been paused.
            Assert.False(tab.IsRunning);
            Assert.True(tab.IsIdle);
            Assert.False(tab.CanStop);
            Assert.False(tab.CancelCommand.CanExecute(null));
            Assert.True(card.IsStopping);
            Assert.False(card.IsWorking);
            Assert.DoesNotContain(tab.Transcript.FlatRows(), static row => row is TurnWorkingViewModel);
            Assert.False(tab.QueuePaused);
            Assert.Single(tab.Queued);

            await allDone.Task.WaitAsync(TimeSpan.FromMinutes(1));
            await provider.FirstCancelled.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal(2, provider.Calls);
            Assert.Equal(2, Volatile.Read(ref completions));
            Assert.False(tab.IsRunning);
            Assert.Empty(tab.Queued);
            Assert.Contains(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "queued after stop");
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Stop_not_confirmed_in_time_puts_the_run_back_and_warns() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("stop timeout", []);
        var provider = new UncancellableProvider();
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, provider, notifications);
        tab.StopConfirmTimeout = TimeSpan.FromMilliseconds(20);
        try
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Draft = "ignores cancellation";
            tab.SendCommand.Execute(null);
            await provider.Entered.Task.WaitAsync(TimeSpan.FromMinutes(1));
            var card = tab.Transcript.Current!;
            Assert.True(card.IsWorking);

            var next = notifications.Next();
            tab.Cancel();
            Assert.False(tab.IsRunning);
            Assert.True(card.IsStopping);
            Assert.DoesNotContain(tab.Transcript.FlatRows(), static row => row is TurnWorkingViewModel);

            var warned = await next.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal(NotificationLevel.Warning, warned.Level);
            Assert.Equal(SessionStrings.SessionStopUnconfirmedTitleText().Resolve(), warned.Title.Resolve());
            Assert.Equal(SessionStrings.SessionStopUnconfirmedBodyText().Resolve(), warned.Body.Resolve());

            // The run shows again with its working row and Stop button.
            Assert.True(tab.IsRunning);
            Assert.True(tab.CanStop);
            Assert.True(tab.CancelCommand.CanExecute(null));
            Assert.False(card.IsStopping);
            Assert.True(card.IsWorking);
            Assert.Contains(tab.Transcript.FlatRows(), static row => row is TurnWorkingViewModel);

            provider.Release();
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.False(tab.IsRunning);
        }
        finally
        {
            provider.Release();
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Stopping_before_the_model_answers_takes_the_prompt_back_and_drops_it_from_history() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("stop takeback", [
            ("first question", "first answer"),
        ]);
        var provider = new TakeBackProvider();
        var (runtime, tab) = NewTab(store, root, provider);
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Composer.SelectedOrchestration = Assert.Single(
                tab.Composer.Orchestrations,
                static option => option.Choice == OrchestrationChoice.Direct);

            tab.Draft = "reword this prompt";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.True(tab.IsRunning);

            tab.Cancel();
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.False(tab.IsRunning);
            Assert.True(tab.LastTurnFailed);
            Assert.Equal("reword this prompt", tab.Draft);
            Assert.Equal(OrchestrationChoice.Direct, tab.Composer.SelectedOrchestration.Choice);
            tab.Composer.SelectedOrchestration = Assert.Single(
                tab.Composer.Orchestrations,
                static option => option.Choice == OrchestrationChoice.Auto);
            Assert.DoesNotContain(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "reword this prompt");
            Assert.Equal(
                ["first question"],
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Select(static message => message.Text));
            Assert.Equal(
                ["first question", "first answer"],
                (await ReadAllAsync(store, root.Id)).Select(static stored => TextOf(stored.Message)));

            // The next turn runs on a context rebuilt from the truncated store, without the taken-back prompt.
            completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Draft = "reworded";
            tab.SendCommand.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            var requests = provider.Requests;
            Assert.Equal(2, requests.Count);
            var history = string.Join("\n", requests[1].Select(TextOf));
            Assert.DoesNotContain("reword this prompt", history, StringComparison.Ordinal);
            Assert.Contains("reworded", history, StringComparison.Ordinal);
            Assert.Equal(
                ["first question", "first answer", "reworded", "new answer"],
                (await ReadAllAsync(store, root.Id)).Select(static stored => TextOf(stored.Message)));
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Stopping_after_the_model_answered_keeps_the_turn_and_leaves_the_composer_alone() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("stop answered", []);
        var provider = new AnsweringStopProvider();
        var (runtime, tab) = NewTab(store, root, provider);
        try
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Draft = "keep this turn";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));

            tab.Cancel();
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal(string.Empty, tab.Draft);
            Assert.Contains(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "keep this turn");
            Assert.Equal(
                ["keep this turn"],
                (await ReadAllAsync(store, root.Id)).Select(static stored => TextOf(stored.Message)));
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Stopping_while_a_draft_exists_keeps_the_turn_and_does_not_overwrite_the_draft() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("stop draft", []);
        var provider = new StopProvider();
        var (runtime, tab) = NewTab(store, root, provider);
        try
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Draft = "running question";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
            tab.Draft = "follow-up draft";

            tab.Cancel();
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal("follow-up draft", tab.Draft);
            Assert.Contains(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "running question");
            Assert.Equal(
                ["running question"],
                (await ReadAllAsync(store, root.Id)).Select(static stored => TextOf(stored.Message)));
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Stopping_after_a_persisted_tool_call_keeps_the_turn() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("stop tool call", []);
        var provider = new ToolCallStopProvider();
        var (runtime, tab) = NewTab(store, root, provider);
        try
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Draft = "call a missing tool";
            tab.SendCommand.Execute(null);
            await provider.SecondRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));

            tab.Cancel();
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal(string.Empty, tab.Draft);
            Assert.Contains(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "call a missing tool");
            var stored = await ReadAllAsync(store, root.Id);
            Assert.Contains(stored, static item => item.Message.Role == MessageRole.User && TextOf(item.Message) == "call a missing tool");
            Assert.Contains(stored, static item => item.Message.Role == MessageRole.Assistant);
            Assert.Contains(stored, static item => item.Message.Role == MessageRole.Tool);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Remote_stop_does_not_take_the_prompt_back() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("remote stop", []);
        var provider = new StopProvider();
        var (runtime, tab) = NewTab(store, root, provider);
        try
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Draft = "stopped remotely";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));

            var stopped = tab.StopFromRemote("all");
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.True(stopped.Interrupted);
            Assert.Equal(string.Empty, tab.Draft);
            Assert.Contains(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "stopped remotely");
            Assert.Equal(
                ["stopped remotely"],
                (await ReadAllAsync(store, root.Id)).Select(static stored => TextOf(stored.Message)));
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Forking_from_a_message_copies_the_history_before_it_and_restores_the_prompt() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("Original title", [
            ("first question", "first answer"),
            ("second question", "second answer"),
            ("third question", "third answer"),
        ]);
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, new NeverUsedProvider(), notifications);
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var messages = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().ToArray();
            Assert.Equal([1L, 3L, 5L], messages.Select(static message => message.Seq));
            Assert.All(messages, static message => Assert.True(message.HasActions && message.CanCopy && message.CanFork && message.CanRevert));
            Assert.Equal(SessionStrings.SessionMessageUndo, messages[2].RevertLabel);
            Assert.Equal(SessionStrings.SessionMessageRevert, messages[1].RevertLabel);

            var opened = new List<(SessionInfo Info, ComposerPrompt? Prompt)>();
            tab.OpenForkedSession = (info, prompt) =>
            {
                opened.Add((info, prompt));
                return Task.CompletedTask;
            };

            await tab.Transcript.ForkMessage!(messages[1]);

            var first = Assert.Single(opened);
            Assert.Equal("Original title (fork #1)", first.Info.Title);
            Assert.Equal(SessionTitleSource.User, first.Info.TitleSource);
            Assert.Equal(directory, first.Info.WorkspacePath);
            Assert.NotEqual(root.Id, first.Info.Id);
            Assert.Equal(root.Id, first.Info.ForkSessionId);
            Assert.Equal(messages[1].Seq, first.Info.ForkBoundarySeq);
            var firstPrompt = Assert.IsType<ComposerPrompt>(first.Prompt);
            Assert.Equal("second question", firstPrompt.Text);
            Assert.Empty(firstPrompt.Attachments);

            var stored = await ReadAllAsync(store, first.Info.Id);
            Assert.Equal([1L, 2L], stored.Select(static message => message.Seq));
            Assert.Equal([MessageRole.User, MessageRole.Assistant], stored.Select(static message => message.Message.Role));
            Assert.Equal(
                ["first question", "first answer"],
                stored.Select(static message => TextOf(message.Message)));
            var row = Assert.Single(
                await ((ISessionCatalog)store).QueryAsync(new SessionQuery(), CancellationToken.None),
                session => session.Id == first.Info.Id);
            Assert.Equal("Original title (fork #1)", row.Title);
            Assert.Equal(SessionTitleSource.User, row.TitleSource);
            Assert.Equal(root.Id, row.ForkSessionId);
            Assert.Equal(3, row.ForkBoundarySeq);

            // Forking again copies only what precedes the boundary (nothing for the first prompt), and a title that already
            // carries the suffix increments it.
            await tab.Transcript.ForkMessage!(messages[0]);
            Assert.Equal(2, opened.Count);
            Assert.Equal("Original title (fork #1)", opened[1].Info.Title);
            Assert.Equal("first question", Assert.IsType<ComposerPrompt>(opened[1].Prompt).Text);
            Assert.Empty(await ReadAllAsync(store, opened[1].Info.Id));
            Assert.Equal(6, (await ReadAllAsync(store, root.Id)).Count);
            Assert.Equal("Original title (fork #2)", SessionWorkspaceViewModel.ForkTitle("Original title (fork #1)"));
            Assert.Equal(SessionStrings.SessionMessageUntitled + " (fork #1)", SessionWorkspaceViewModel.ForkTitle("  "));

            // Opening the fork is part of creating it: a failed open removes the just-created session instead of leaving an
            // orphaned root behind.
            var sessionsBefore = (await ((ISessionCatalog)store).QueryAsync(new SessionQuery(), CancellationToken.None)).Count;
            tab.OpenForkedSession = (_, _) => throw new InvalidOperationException("open failed");
            await tab.Transcript.ForkMessage!(messages[1]);
            var failed = notifications.Items.Last();
            Assert.Equal(NotificationLevel.Error, failed.Level);
            Assert.Equal(SessionStrings.SessionMessageForkFailedTitleText().Resolve(), failed.Title.Resolve());
            Assert.Equal(
                sessionsBefore,
                (await ((ISessionCatalog)store).QueryAsync(new SessionQuery(), CancellationToken.None)).Count);
            Assert.Equal(6, (await ReadAllAsync(store, root.Id)).Count);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Forking_full_history_copies_every_turn_and_refuses_a_read_only_view() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("Full history", [
            ("first question", "first answer"),
            ("second question", "second answer"),
        ]);
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, new NeverUsedProvider(), notifications);
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var opened = new List<(SessionInfo Info, ComposerPrompt? Prompt)>();
            tab.OpenForkedSession = (info, prompt) =>
            {
                opened.Add((info, prompt));
                return Task.CompletedTask;
            };

            await tab.ForkFullHistoryAsync(CancellationToken.None);

            var fork = Assert.Single(opened);
            Assert.Null(fork.Prompt);
            Assert.Equal("Full history (fork #1)", fork.Info.Title);
            Assert.Equal(SessionTitleSource.User, fork.Info.TitleSource);
            Assert.Equal(root.Id, fork.Info.ForkSessionId);
            Assert.Equal(long.MaxValue, fork.Info.ForkBoundarySeq);
            var copied = await ReadAllAsync(store, fork.Info.Id);
            Assert.Equal(
                ["first question", "first answer", "second question", "second answer"],
                copied.Select(static message => TextOf(message.Message)));
            var row = Assert.Single(
                await ((ISessionCatalog)store).QueryAsync(new SessionQuery(), CancellationToken.None),
                session => session.Id == fork.Info.Id);
            Assert.Equal(root.Id, row.ForkSessionId);
            Assert.Equal(long.MaxValue, row.ForkBoundarySeq);

            // A read-only history view may not fork: its guard leaves the list of forks untouched.
            tab.EnterReadOnly(root);
            await tab.ForkFullHistoryAsync(CancellationToken.None);
            Assert.Single(opened);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Rewinding_to_a_message_can_be_undone_and_the_next_send_commits_it() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("rewind", [
            ("first question", "first answer"),
            ("second question", "second answer"),
            ("third question", "third answer"),
        ]);
        var provider = new AnswerProvider();
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, provider, notifications);
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var third = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Single(static message => message.Text == "third question");
            Assert.Equal(5, third.Seq);
            tab.Draft = "unsent draft";

            await tab.Transcript.RevertMessage!(third);

            Assert.Equal("third question", tab.Draft);
            Assert.DoesNotContain(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "third question");
            Assert.Equal(2, tab.Transcript.Rounds.Count(static round => round.Card is not null));
            var shown = Assert.Single(notifications.Items, static item => item.Action is not null);
            Assert.Equal(NotificationLevel.Success, shown.Level);
            Assert.Equal(SessionStrings.SessionMessageRevertedText().Resolve(), shown.Title.Resolve());
            Assert.Equal(SessionStrings.SessionMessageUndo, shown.Action!.Label.Resolve());
            Assert.True(shown.Action.Persistent);
            // Staged, not deleted until a prompt is sent.
            Assert.Equal(6, (await ReadAllAsync(store, root.Id)).Count);

            shown.Action.Invoke();
            await notifications.WaitForDismiss(shown.Key!).WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal("unsent draft", tab.Draft);
            var restored = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().ToArray();
            Assert.Contains(restored, static message => message.Text == "third question");
            Assert.Equal(3, restored.Length);
            Assert.Contains(shown.Key!, notifications.Dismissed);
            Assert.Equal(6, (await ReadAllAsync(store, root.Id)).Count);

            // Rewind again and send a new prompt: the staged tail is deleted from the store, the loaded root context is
            // rebuilt without it, and the new turn is numbered after the remaining turns.
            third = restored.Single(static message => message.Text == "third question");
            await tab.Transcript.RevertMessage!(third);
            var secondShown = notifications.Items.Last(static item => item.Action is not null);
            tab.Draft = "fourth question";
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.SendCommand.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            var messages = await ReadAllAsync(store, root.Id);
            Assert.Equal(
                ["first question", "first answer", "second question", "second answer", "fourth question", "new answer"],
                messages.Select(static stored => TextOf(stored.Message)));
            Assert.Contains(secondShown.Key!, notifications.Dismissed);
            var request = Assert.Single(provider.Requests);
            var promptTexts = request.Messages
                .Where(static message => message.Role is MessageRole.User or MessageRole.Assistant)
                .Select(TextOf)
                .ToArray();
            Assert.DoesNotContain(promptTexts, static text => text.Contains("third question", StringComparison.Ordinal));
            Assert.DoesNotContain(promptTexts, static text => text.Contains("third answer", StringComparison.Ordinal));
            Assert.Equal("fourth question", promptTexts[^1]);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Rewinding_while_running_stops_the_turn_and_clears_the_queue() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("rewind running", [
            ("first question", "first answer"),
            ("second question", "second answer"),
        ]);
        var provider = new StopProvider();
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, provider, notifications);
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var first = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().First();
            tab.Draft = "running question";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.True(tab.IsRunning);
            Assert.True(tab.TryQueueMessage("queued behind running"));
            Assert.Single(tab.Queued);

            await tab.Transcript.RevertMessage!(first);

            Assert.False(tab.IsRunning);
            Assert.Equal("first question", tab.Draft);
            Assert.Empty(tab.Queued);
            Assert.Empty(tab.Transcript.FlatRows().OfType<UserMessageViewModel>());
            await provider.FirstCancelled.Task.WaitAsync(TimeSpan.FromMinutes(1));
            var shown = Assert.Single(notifications.Items, static item => item.Action is not null);
            Assert.Equal(NotificationLevel.Success, shown.Level);

            // Undo puts back the transcript, the previous draft and the message that was waiting behind the stopped run.
            shown.Action!.Invoke();
            await notifications.WaitForDismiss(shown.Key!).WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal(string.Empty, tab.Draft);
            Assert.Contains(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "running question");
            var queued = Assert.Single(tab.Queued);
            Assert.Equal("queued behind running", queued.Text);
            Assert.False(tab.IsRunning);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Rewinding_during_the_turn_start_gate_cancels_the_gate_and_restores_the_prompt() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("gate rewind", [("first question", "first answer")]);
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, new NeverUsedProvider(), notifications);
        var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tab.TurnGate = async _ =>
        {
            gateEntered.TrySetResult();
            await gateRelease.Task;
            return TurnRejection.None;
        };
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var first = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Single();
            tab.Draft = "blocked during gate";
            tab.SendCommand.Execute(null);
            await gateEntered.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Assert.True(tab.HasActiveTurn);

            await tab.Transcript.RevertMessage!(first).WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal("first question", tab.Draft);
            Assert.Empty(tab.Transcript.FlatRows().OfType<UserMessageViewModel>());
            Assert.False(tab.HasActiveTurn);
            Assert.Equal(2, (await ReadAllAsync(store, root.Id)).Count);
            var shown = Assert.Single(notifications.Items, static item => item.Action is not null);
            shown.Action!.Invoke();
            await notifications.WaitForDismiss(shown.Key!).WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Equal("blocked during gate", tab.Draft);
            Assert.Contains(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "first question");
        }
        finally
        {
            gateRelease.TrySetResult();
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task A_refused_send_keeps_the_staged_rewind_and_its_undo() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("refused rewind", [
            ("first question", "first answer"),
            ("second question", "second answer"),
            ("third question", "third answer"),
        ]);
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, new AnswerProvider(), notifications);
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var third = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Single(static message => message.Text == "third question");
            await tab.Transcript.RevertMessage!(third);
            var shown = Assert.Single(notifications.Items, static item => item.Action is not null);

            var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnGate = _ =>
            {
                rejected.TrySetResult();
                return Task.FromResult(TurnRejection.MergeConflict);
            };
            tab.Draft = "fourth question";
            tab.SendCommand.Execute(null);
            await rejected.Task.WaitAsync(TimeSpan.FromMinutes(1));
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("fourth question", tab.Draft);
            Assert.DoesNotContain(shown.Key!, notifications.Dismissed);
            Assert.Equal(6, (await ReadAllAsync(store, root.Id)).Count);
            Assert.DoesNotContain(
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>(),
                static message => message.Text == "third question");
            Assert.True(tab.HasPendingRevert);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Rewinding_a_running_turn_restores_its_undelivered_interjection_once_on_undo() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("rewind interjection", [("first question", "first answer")]);
        var provider = new StopProvider();
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, provider, notifications);
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var first = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Single();
            tab.Draft = "running question";
            tab.SendCommand.Execute(null);
            await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
            tab.Draft = "steer";
            tab.InterjectCommand.Execute(null);
            Assert.True(Assert.Single(tab.Queued).IsInterjection);

            await tab.Transcript.RevertMessage!(first).WaitAsync(TimeSpan.FromMinutes(1));
            Assert.Empty(tab.Queued);
            var shown = Assert.Single(notifications.Items, static item => item.Action is not null);
            shown.Action!.Invoke();
            await notifications.WaitForDismiss(shown.Key!).WaitAsync(TimeSpan.FromMinutes(1));

            var restored = Assert.Single(tab.Queued);
            Assert.Equal("steer", restored.Text);
            Assert.False(restored.IsInterjection);
            Assert.Equal(
                ["first question", "running question"],
                tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Select(static message => message.Text));
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public void Undoing_a_rewind_after_prepending_an_older_page_keeps_the_round_order()
    {
        var now = DateTimeOffset.Now;
        var transcript = new TranscriptViewModel(collapseOlderTurns: false);
        transcript.AddUserMessage("first", now);
        transcript.BeginTurn(now).AppendText("first answer");
        var second = transcript.AddUserMessage("second", now);
        transcript.BeginTurn(now).AppendText("second answer");
        var removed = transcript.TakeRoundsFrom(second);
        Assert.NotNull(removed);

        var older = new TranscriptViewModel(collapseOlderTurns: false);
        older.AddUserMessage("older", now);
        older.BeginTurn(now).AppendText("older answer");
        transcript.PrependRounds(older);
        transcript.RestoreRounds(removed!);

        Assert.Equal(
            ["older", "first", "second"],
            transcript.FlatRows().OfType<UserMessageViewModel>().Select(static message => message.Text));
    }

    [Fact]
    public Task Rewinding_restores_files_changed_by_the_reverted_turns_and_undo_puts_them_back() => SharedUi.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        var repo = Path.Combine(directory, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "nested"));
        var git = new GitCli();
        await GitAsync(git, repo, "init", "-q");
        await GitAsync(git, repo, "config", "user.email", "t@t");
        await GitAsync(git, repo, "config", "user.name", "t");
        await GitAsync(git, repo, "config", "core.autocrlf", "false");
        await GitAsync(git, repo, "config", "commit.gpgsign", "false");
        var a = Path.Combine(repo, "a.txt");
        var b = Path.Combine(repo, "b.txt");
        var keep = Path.Combine(repo, "nested", "keep.txt");
        var created = Path.Combine(repo, "nested", "created.txt");
        var topNew = Path.Combine(repo, "top-new.txt");
        var user = Path.Combine(repo, "user.txt");
        File.WriteAllText(a, "a0\n");
        File.WriteAllText(b, "b0\n");
        File.WriteAllText(keep, "keep0\n");
        await GitAsync(git, repo, "add", "-A");
        await GitAsync(git, repo, "commit", "-q", "-m", "init");

        using var store = new SqliteSessionStore(directory);
        using var metrics = new SqliteTurnMetricsStore(directory);
        using var checkpointStore = new SqliteTurnCheckpointStore(directory);
        var checkpoints = new TurnCheckpointService(git, checkpointStore, metrics);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(repo, "rewind files") { WorktreePath = repo },
            ct);
        await store.AppendAsync(root.Id, ChatMessage.User("first turn"), null, ct);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("first answer"), null, ct);
        await store.AppendAsync(root.Id, ChatMessage.User("second turn"), null, ct);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("second answer"), null, ct);

        await checkpoints.BeginAsync(root.Id, 1, repo, ct);
        File.WriteAllText(a, "a1\n");
        File.WriteAllText(created, "c1\n");
        File.Delete(b);
        await checkpoints.CompleteAsync(root.Id, 1, repo, ct);

        await checkpoints.BeginAsync(root.Id, 2, repo, ct);
        File.WriteAllText(a, "a2\n");
        File.WriteAllText(created, "c2\n");
        File.WriteAllText(topNew, "n2\n");
        File.Delete(keep);
        await checkpoints.CompleteAsync(root.Id, 2, repo, ct);
        File.WriteAllText(user, "user\n");

        var provider = new AnswerProvider();
        var notifications = new RecordingNotifications();
        var (runtime, tab) = NewTab(store, root, provider, notifications, checkpoints);
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var second = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Single(static message => message.Text == "second turn");
            Assert.Equal(2, second.Round);
            tab.Draft = "draft before";

            await tab.Transcript.RevertMessage!(second);

            Assert.Equal("a1\n", File.ReadAllText(a));
            Assert.Equal("c1\n", File.ReadAllText(created));
            Assert.Equal("keep0\n", File.ReadAllText(keep));
            Assert.False(File.Exists(b));
            Assert.False(File.Exists(topNew));
            Assert.Equal("user\n", File.ReadAllText(user));
            Assert.Equal("second turn", tab.Draft);
            var shown = Assert.Single(notifications.Items, static item => item.Action is not null);
            Assert.Equal(NotificationLevel.Success, shown.Level);

            shown.Action!.Invoke();
            await notifications.WaitForDismiss(shown.Key!).WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal("a2\n", File.ReadAllText(a));
            Assert.Equal("c2\n", File.ReadAllText(created));
            Assert.Equal("n2\n", File.ReadAllText(topNew));
            Assert.False(File.Exists(keep));
            Assert.False(File.Exists(b));
            Assert.Equal("user\n", File.ReadAllText(user));
            Assert.Equal("draft before", tab.Draft);
            Assert.Equal(2, tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Count());

            // Reverting again and sending a new prompt commits the rewind: the files stay restored and the new turn starts
            // from the remaining history.
            second = tab.Transcript.FlatRows().OfType<UserMessageViewModel>().Single(static message => message.Text == "second turn");
            await tab.Transcript.RevertMessage!(second);
            tab.Draft = "third turn";
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.SendCommand.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));

            Assert.Equal("a1\n", File.ReadAllText(a));
            Assert.Equal("c1\n", File.ReadAllText(created));
            Assert.Equal("keep0\n", File.ReadAllText(keep));
            Assert.False(File.Exists(topNew));
            Assert.False(File.Exists(b));
            Assert.Equal("user\n", File.ReadAllText(user));
            Assert.Equal(
                ["first turn", "first answer", "third turn", "new answer"],
                (await ReadAllAsync(store, root.Id)).Select(static stored => TextOf(stored.Message)));
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    [Fact]
    public Task Hovering_a_user_bubble_reveals_copy_fork_and_revert_actions() => SharedUi.RunAsync(async () =>
    {
        var (store, root) = await SeedAsync("hover actions", [("hover this message", "ok")]);
        var (runtime, tab) = NewTab(store, root, new NeverUsedProvider());
        Window? window = null;
        try
        {
            await tab.LoadHistoryAsync(CancellationToken.None);
            var message = Assert.Single(tab.Transcript.FlatRows().OfType<UserMessageViewModel>());
            Assert.True(message.HasActions && message.CanCopy && message.CanFork && message.CanRevert);
            var forked = new TaskCompletionSource<UserMessageViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reverted = new TaskCompletionSource<UserMessageViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.Transcript.ForkMessage = candidate =>
            {
                forked.TrySetResult(candidate);
                return Task.CompletedTask;
            };
            tab.Transcript.RevertMessage = candidate =>
            {
                reverted.TrySetResult(candidate);
                return Task.CompletedTask;
            };

            window = new Window { Width = 900, Height = 640, Content = new SessionView { DataContext = tab } };
            window.Show();
            SharedUi.Settle(window);

            var actions = window.GetVisualDescendants().OfType<UserMessageActions>().Single();
            Assert.Equal(0, actions.Opacity);
            Assert.False(actions.IsHitTestVisible);
            var copy = ActionButton(actions, "message-copy");
            var fork = ActionButton(actions, "message-fork");
            var revert = ActionButton(actions, "message-revert");
            Assert.Equal(new Size(20, 20), copy.Bounds.Size);
            Assert.Equal(new Size(20, 20), fork.Bounds.Size);
            Assert.Equal(new Size(20, 20), revert.Bounds.Size);

            var bubble = window.GetVisualDescendants().OfType<SelectableCard>().Single(card => card.Classes.Contains("user-bubble"));
            window.MouseMove(Centre(bubble, window));
            SharedUi.Settle(window);
            Assert.Equal(1, actions.Opacity);
            Assert.True(actions.IsHitTestVisible);
            Assert.True(bubble.IsPointerOver);

            // The footer sits under the bubble at its right edge, with the footer rail clear to its left.
            var bubbleBottom = bubble.TranslatePoint(new Point(0, bubble.Bounds.Height), window)!.Value;
            var bubbleRight = bubble.TranslatePoint(new Point(bubble.Bounds.Width, 0), window)!.Value.X;
            var actionsTop = actions.TranslatePoint(default, window)!.Value.Y;
            var actionsLeft = actions.TranslatePoint(default, window)!.Value.X;
            var actionsRight = actions.TranslatePoint(new Point(actions.Bounds.Width, 0), window)!.Value.X;
            Assert.True(actionsTop >= bubbleBottom.Y, $"the actions start at {actionsTop}, above the bubble bottom {bubbleBottom.Y}");
            Assert.True(Math.Abs(actionsRight - bubbleRight) <= 1, $"the actions end at {actionsRight}, the bubble at {bubbleRight}");
            var footer = Assert.IsType<Grid>(actions.GetVisualParent());
            var footerRail = Assert.Single(footer.GetVisualChildren().OfType<Border>(), border => border.Classes.Contains("rail"));
            var railRight = footerRail.TranslatePoint(new Point(footerRail.Bounds.Width, 0), window)!.Value.X;
            Assert.True(actionsLeft > railRight, $"the actions start at {actionsLeft}, covering the rail ending at {railRight}");

            // Moving off the bubble into the footer's hover surface (the gap before the buttons) keeps the actions open.
            window.MouseMove(new Point(bubbleRight - 8, (bubbleBottom.Y + actionsTop) / 2));
            SharedUi.Settle(window);
            Assert.Equal(1, actions.Opacity);
            Assert.True(actions.IsHitTestVisible);

            // The pointer can leave the bubble for the footer and press Copy: the clipboard gets the message text whole,
            // and the button flips to its check for the copy tick.
            window.MouseMove(Centre(copy, window));
            SharedUi.Settle(window);
            Assert.Equal(1, actions.Opacity);
            Assert.True(copy.IsPointerOver);
            window.MouseDown(Centre(copy, window), MouseButton.Left);
            window.MouseUp(Centre(copy, window), MouseButton.Left);
            SharedUi.Settle(window);
            Assert.Equal("hover this message", await window.Clipboard!.TryGetTextAsync());
            Assert.True(message.IsCopied);
            Assert.Equal(SessionStrings.SessionMessageCopied, message.CopyLabel);
            Assert.Equal(SessionStrings.SessionMessageCopied, AutomationProperties.GetName(copy));

            Click(window, fork);
            Assert.Same(message, await forked.Task.WaitAsync(TimeSpan.FromMinutes(1)));
            Click(window, revert);
            Assert.Same(message, await reverted.Task.WaitAsync(TimeSpan.FromMinutes(1)));

            // Moving off the message hides the footer again.
            window.MouseMove(new Point(window.ClientSize.Width - 4, window.ClientSize.Height - 4));
            SharedUi.Settle(window);
            Assert.Equal(0, actions.Opacity);
            Assert.False(actions.IsHitTestVisible);
        }
        finally
        {
            window?.Close();
            tab.Dispose();
            runtime.Dispose();
            store.Dispose();
        }
    });

    private static Button ActionButton(Visual root, string automationId) =>
        root.GetVisualDescendants().OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == automationId);

    private static Point Centre(Visual control, Visual root) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), root)!.Value;

    private static void Click(Window window, Control control)
    {
        var point = Centre(control, window);
        window.MouseMove(point);
        SharedUi.Settle(window);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        SharedUi.Settle(window);
    }

    private static async Task GitAsync(GitCli git, string repo, params string[] arguments)
    {
        var result = await git.RunAsync(repo, arguments, TestContext.Current.CancellationToken);
        Assert.True(result.Success, $"git {string.Join(' ', arguments)} failed: {result.StandardError}");
    }

    private static string TextOf(ChatMessage message) =>
        string.Join("\n", message.Content.OfType<Forge.Abstractions.TextBlock>().Select(static block => block.Text));

    private static async Task<List<StoredMessage>> ReadAllAsync(ISessionStore store, string sessionId)
    {
        var messages = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, long.MaxValue, CancellationToken.None))
        {
            messages.Add(stored);
        }

        return messages;
    }

    private async Task<(SqliteSessionStore Store, SessionInfo Root)> SeedAsync(
        string title,
        IReadOnlyList<(string User, string Assistant)> turns)
    {
        Directory.CreateDirectory(directory);
        var store = new SqliteSessionStore(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, title),
            CancellationToken.None);
        foreach (var (user, assistant) in turns)
        {
            await store.AppendAsync(root.Id, ChatMessage.User(user), null, CancellationToken.None);
            await store.AppendAsync(root.Id, ChatMessage.Assistant(assistant), null, CancellationToken.None);
        }

        return (store, root);
    }

    private (SessionRuntime Runtime, SessionWorkspaceViewModel Tab) NewTab(
        SqliteSessionStore store,
        SessionInfo root,
        IChatProvider provider,
        INotifications? notifications = null,
        TurnCheckpointService? checkpoints = null)
    {
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                RunCode: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model"))
            {
                SessionMessages = () => NoOpEndpoint.Instance,
            },
            root);
        var tab = new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: checkpoints,
            store,
            TestProviders.Configure(new ProviderServices(Path.Combine(directory, "settings.json"), directory, http)),
            notifications: notifications)
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
        return (runtime, tab);
    }

    private sealed class RecordingNotifications : INotifications
    {
        private readonly List<(int After, TaskCompletionSource<Shown> Signal)> waits = [];
        private readonly List<(string Key, TaskCompletionSource Signal)> dismissWaits = [];

        public sealed record Shown(NotificationLevel Level, LocText Title, LocText Body, string? Key, NotificationAction? Action);

        public List<Shown> Items { get; } = [];

        public List<string> Dismissed { get; } = [];

        public Task<Shown> Next()
        {
            var signal = new TaskCompletionSource<Shown>(TaskCreationOptions.RunContinuationsAsynchronously);
            waits.Add((Items.Count, signal));
            return signal.Task;
        }

        public Task WaitForDismiss(string key)
        {
            if (Dismissed.Contains(key))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dismissWaits.Add((key, signal));
            return signal.Task;
        }

        public Task NotifyAsync(
            NotificationLevel level,
            LocText title,
            LocText body,
            string? key = null,
            NotificationAction? action = null,
            bool sound = false,
            CancellationToken ct = default)
        {
            var shown = new Shown(level, title, body, key, action);
            Items.Add(shown);
            foreach (var (after, signal) in waits.Where(wait => Items.Count > wait.After).ToArray())
            {
                waits.Remove((after, signal));
                signal.TrySetResult(Items[after]);
            }

            return Task.CompletedTask;
        }

        public void Dismiss(string key)
        {
            Dismissed.Add(key);
            foreach (var (waited, signal) in dismissWaits.Where(wait => wait.Key == key).ToArray())
            {
                dismissWaits.Remove((waited, signal));
                signal.TrySetResult();
            }
        }
    }

    private sealed class NoOpEndpoint : ISessionMessageEndpoint
    {
        public static NoOpEndpoint Instance { get; } = new();

        public bool IsBusy(string sessionId) => false;

        public Task<SessionTurnOutcome?> RunSessionTurnAsync(SessionTurnRequest request, CancellationToken ct) =>
            Task.FromResult<SessionTurnOutcome?>(null);

        public Task<bool> DeliverReceiptAsync(string initiatorSessionId, ChatMessage message, string? fromSessionId) =>
            Task.FromResult(false);
    }

    private sealed class NeverUsedProvider : IChatProvider
    {
        public string Id => "never";

        public IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("no model call belongs to this test");
    }

    private sealed class AnswerProvider : IChatProvider
    {
        private readonly List<ChatRequest> requests = [];

        public string Id => "answer";

        public List<ChatRequest> Requests
        {
            get
            {
                lock (requests)
                {
                    return [.. requests];
                }
            }
        }

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (requests)
            {
                requests.Add(request);
            }

            await Task.CompletedTask;
            yield return new TextDelta("new answer");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new Forge.Abstractions.TextBlock("new answer")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class TakeBackProvider : IChatProvider
    {
        private int calls;

        public string Id => "takeback";

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<IReadOnlyList<ChatMessage>> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            lock (Requests)
            {
                Requests.Add([.. request.Messages]);
            }

            if (Interlocked.Increment(ref calls) == 1)
            {
                FirstRequest.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                yield break;
            }

            await Task.CompletedTask;
            yield return new TextDelta("new answer");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new Forge.Abstractions.TextBlock("new answer")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class AnsweringStopProvider : IChatProvider
    {
        public string Id => "answer-stop";

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new TextDelta("partial answer");
            FirstRequest.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
    }

    private sealed class ToolCallStopProvider : IChatProvider
    {
        private int calls;

        public string Id => "tool-call-stop";

        public TaskCompletionSource SecondRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                yield return new MessageCompleted(
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock("missing-1", "no_such_tool", "{}")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse);
                yield break;
            }

            await Task.CompletedTask;
            SecondRequest.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
    }

    private sealed class StopProvider : IChatProvider
    {
        private int calls;

        public string Id => "stop";

        public int Calls => Volatile.Read(ref calls);

        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                FirstRequest.TrySetResult();
                await WaitForCancellationAsync(ct).ConfigureAwait(false);
                yield break;
            }

            yield return new TextDelta("second answer");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new Forge.Abstractions.TextBlock("second answer")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }

        private async Task WaitForCancellationAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                FirstCancelled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class UncancellableProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "uncancellable";

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            _ = ct;
            Entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
            yield return new TextDelta("late answer");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new Forge.Abstractions.TextBlock("late answer")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
