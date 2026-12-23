using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.App.Views;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.IO.Tools;
using Microsoft.Data.Sqlite;
using Xunit;
using TextBlock = Forge.Abstractions.TextBlock;

namespace Forge.App.Tests;

/// <summary>
/// The composer's local producers end to end: <c>/cd</c> and <c>/shell</c> run as standalone local commands from the
/// workspace tab, and <c>/skill-name args</c> starts a normal turn whose stored input keeps the skill kind and display text.
/// </summary>
[Collection("forge-app-ui")]
public sealed class LocalCommandRoutingTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-local-command-routing-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task Slash_cd_updates_the_tab_and_stores_a_location_switched_message() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var nested = Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "cd", ct);
        using var http = new HttpClient();
        var runtime = Runtime(store, root, static _ => throw new InvalidOperationException("no turn is run here"));
        using var tab = Tab(root, runtime, store, http);
        try
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.WorkspaceDirectoryChanged += _ => changed.TrySetResult();

            tab.Draft = "/cd nested";
            tab.SendCommand.Execute(null);
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.True(WorkspacePath.SamePath(nested, tab.WorkDir));
            var stored = await store.GetSessionAsync(root.Id, ct);
            Assert.NotNull(stored);
            var storedDirectory = stored!.WorkingDirectory;
            Assert.NotNull(storedDirectory);
            Assert.True(WorkspacePath.SamePath(nested, storedDirectory!));
            var message = Assert.Single(await MessagesAsync(store, root.Id));
            Assert.Equal(MessageKind.LocationSwitched, message.Kind);
            var reported = message.Directory;
            Assert.NotNull(reported);
            Assert.True(WorkspacePath.SamePath(nested, reported!));
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Slash_shell_runs_through_the_composer_and_stores_a_shell_message() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "shell", ct);
        using var http = new HttpClient();
        var runner = new RecordingRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var runtime = Runtime(store, root, static _ => throw new InvalidOperationException("no turn is run here"), shell);
        using var tab = Tab(root, runtime, store, http);
        try
        {
            var added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ((INotifyCollectionChanged)tab.Transcript.Rounds).CollectionChanged += (_, _) => added.TrySetResult();

            tab.Draft = "/shell echo hi";
            tab.SendCommand.Execute(null);
            await added.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal(directory, runner.LastRequest!.WorkingDirectory);
            var message = Assert.Single(await MessagesAsync(store, root.Id));
            Assert.Equal(MessageKind.Shell, message.Kind);
            Assert.Equal("echo hi", message.ShellCommand);
            Assert.Contains("hello from the shell", message.Content.OfType<TextBlock>().Single().Text, StringComparison.Ordinal);
            var notice = Assert.Single(tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<NoticeViewModel>());
            Assert.Contains("hello from the shell", notice.Text, StringComparison.Ordinal);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Slash_skill_sends_a_skill_message_and_keeps_the_composer_display_text() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var skill = Path.Combine(directory, ".forge", "skills", "sample-skill");
        Directory.CreateDirectory(skill);
        File.WriteAllText(
            Path.Combine(skill, "SKILL.md"),
            "---\nname: sample-skill\ndescription: Sample skill\n---\nFollow these steps.\n");
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "skill", ct);
        using var http = new HttpClient();
        var provider = new EndTurnProvider();
        var runtime = Runtime(store, root, _ => provider);
        using var tab = Tab(root, runtime, store, http);
        try
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();

            tab.Draft = "/sample-skill fix the bug";
            tab.SendCommand.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);

            var messages = await MessagesAsync(store, root.Id);
            var skillMessage = messages[0];
            Assert.Equal(MessageKind.Skill, skillMessage.Kind);
            Assert.Equal("sample-skill", skillMessage.SkillName);
            Assert.Equal("/sample-skill fix the bug", skillMessage.Description);
            var text = Assert.IsType<TextBlock>(Assert.Single(skillMessage.Content)).Text;
            Assert.StartsWith("---\nname: sample-skill\n", text, StringComparison.Ordinal);
            Assert.Contains("Follow these steps.", text, StringComparison.Ordinal);
            Assert.EndsWith("\n\nfix the bug", text, StringComparison.Ordinal);
            Assert.Equal(MessageRole.Assistant, messages[1].Role);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Hand_typed_agent_slash_text_is_sent_as_an_ordinary_message() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "agent", ct);
        using var http = new HttpClient();
        var provider = new CapturingProvider();
        var runtime = Runtime(store, root, _ => provider);
        using var tab = Tab(root, runtime, store, http);
        try
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Draft = "/worker fix the bug";
            tab.SendCommand.Execute(null);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);

            Assert.Null(tab.Composer.ActiveAgentName);
            var messages = await MessagesAsync(store, root.Id);
            Assert.Equal(2, messages.Count);
            Assert.Equal(MessageKind.Standard, messages[0].Kind);
            Assert.Equal("/worker fix the bug", Assert.IsType<TextBlock>(Assert.Single(messages[0].Content)).Text);
            Assert.DoesNotContain("You are Worker", provider.Requests[^1].SystemPrompt, StringComparison.Ordinal);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Picking_an_agent_row_keeps_the_command_text_in_the_input_box() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "agent view", ct);
        using var http = new HttpClient();
        var provider = new CapturingProvider();
        var runtime = Runtime(store, root, _ => provider);
        using var tab = Tab(root, runtime, store, http);
        var window = new Window { Width = 900, Height = 640, Content = new SessionView { DataContext = tab } };
        window.Show();
        SharedUi.Settle(window);
        try
        {
            var input = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "Input");
            input.Focus();
            input.Text = "/worker";
            input.CaretIndex = input.Text.Length;
            SharedUi.Settle(window);
            Assert.True(tab.Composer.IsSuggestionOpen);

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            SharedUi.Settle(window);

            Assert.Equal("/Worker ", input.Text);
            Assert.Equal("Worker", tab.Composer.ActiveAgentName);
            Assert.False(tab.Composer.IsSuggestionOpen);
            Assert.Empty(provider.Requests);

            input.Text = "/Worker fix the bug";
            input.CaretIndex = input.Text.Length;
            SharedUi.Settle(window);
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            SharedUi.Settle(window);

            Assert.Equal(string.Empty, input.Text);
            var messages = await MessagesAsync(store, root.Id);
            Assert.Equal(2, messages.Count);
            Assert.Equal(MessageKind.Standard, messages[0].Kind);
            Assert.Equal("fix the bug", Assert.IsType<TextBlock>(Assert.Single(messages[0].Content)).Text);
            Assert.Contains("You are Worker", provider.Requests[^1].SystemPrompt, StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }

        tab.Dispose();
        runtime.Dispose();
    });

    [Fact]
    public Task Queued_message_waits_for_the_running_local_shell_command() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "queue", ct);
        using var http = new HttpClient();
        var runner = new DeferredRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var provider = new RecordingProvider();
        var runtime = Runtime(store, root, _ => provider, shell);
        using var tab = Tab(root, runtime, store, http);
        try
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();

            tab.Draft = "/shell echo hi";
            tab.SendCommand.Execute(null);
            await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.True(tab.TryQueueMessage("queued follow-up"));
            Dispatcher.UIThread.RunJobs();
            Assert.False(tab.IsRunning);
            Assert.Equal(0, provider.CallCount);

            runner.Complete("hello from the shell\n");
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);

            Assert.Equal(1, provider.CallCount);
            var messages = await MessagesAsync(store, root.Id);
            Assert.Equal(3, messages.Count);
            Assert.Equal(MessageKind.Shell, messages[0].Kind);
            var queuedText = Assert.IsType<TextBlock>(Assert.Single(messages[1].Content)).Text;
            Assert.Equal("queued follow-up", queuedText);
            Assert.Equal(MessageRole.Assistant, messages[2].Role);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Stop_cancels_the_running_local_shell_command() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "stop shell", ct);
        using var http = new HttpClient();
        var runner = new BlockingRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var runtime = Runtime(store, root, static _ => throw new InvalidOperationException("no turn is run here"), shell);
        using var tab = Tab(root, runtime, store, http);
        try
        {
            tab.Draft = "/shell sleep 600";
            tab.SendCommand.Execute(null);
            await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(tab.CanStop);
            Assert.True(tab.CancelCommand.CanExecute(null));
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(SessionWorkspaceViewModel.CanStop) && !tab.CanStop)
                {
                    stopped.TrySetResult();
                }
            };

            tab.CancelCommand.Execute(null);
            await runner.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.False(tab.CanStop);
            var notice = Assert.Single(tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<NoticeViewModel>());
            Assert.Equal(SessionStrings.SessionStoppedText().Resolve(), notice.Text);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Closing_the_tab_cancels_the_running_local_shell_command() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "close shell", ct);
        using var http = new HttpClient();
        var runner = new BlockingRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var runtime = Runtime(store, root, static _ => throw new InvalidOperationException("no turn is run here"), shell);
        var tab = Tab(root, runtime, store, http);
        try
        {
            tab.Draft = "/shell sleep 600";
            tab.SendCommand.Execute(null);
            await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            tab.Dispose();
            await runner.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Refused_local_commands_keep_the_typed_draft() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "refusal", ct);
        using var http = new HttpClient();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingProvider(release);
        var runtime = Runtime(store, root, _ => provider);
        using var tab = Tab(root, runtime, store, http);
        try
        {
            tab.Draft = "/cd";
            tab.SendCommand.Execute(null);
            Assert.Equal("/cd", tab.Draft);
            Assert.Contains(
                tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<NoticeViewModel>(),
                notice => notice.IsError && notice.Text == SessionStrings.SessionLocalCommandMissingArgumentText().Resolve());

            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();
            tab.Draft = "start a turn";
            tab.SendCommand.Execute(null);
            await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            tab.Draft = "/cd nested";
            Assert.True(tab.QueueCommand.CanExecute(null));
            tab.QueueCommand.Execute(null);
            Assert.Equal("/cd nested", tab.Draft);
            Assert.Contains(
                tab.Transcript.Rounds.SelectMany(static round => round.Rows).OfType<NoticeViewModel>(),
                notice => notice.IsError && notice.Text == SessionStrings.SessionLocalCommandBusyText().Resolve());

            release.SetResult();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        finally
        {
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Background_job_survives_local_commands_prompt_reload_and_tab_close() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        var nested = Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "background lifecycle", ct);
        using var http = new HttpClient();
        var runner = new BackgroundGatedRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var provider = new BackgroundJobProvider();
        var runtime = Runtime(store, root, _ => provider, shell);
        var tab = Tab(root, runtime, store, http);
        SessionWorkspaceViewModel? reopened = null;
        try
        {
            var firstTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var secondTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var turnCount = 0;
            tab.TurnCompleted += _ =>
            {
                switch (Interlocked.Increment(ref turnCount))
                {
                    case 1:
                        firstTurn.TrySetResult();
                        break;
                    case 2:
                        secondTurn.TrySetResult();
                        break;
                }
            };
            var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.BackgroundJobsChanged += () =>
            {
                if (tab.BackgroundJobs.Count > 0)
                {
                    jobStarted.TrySetResult();
                }
            };

            tab.Draft = "run the command in the background";
            tab.SendCommand.Execute(null);
            await firstTurn.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            await jobStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await runner.OutputReported.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Dispatcher.UIThread.RunJobs();

            var job = Assert.Single(tab.BackgroundJobs);
            Assert.True(job.IsRunning);
            Assert.Equal("live line", job.OutputText);
            Assert.False(tab.IsRunning);
            Assert.True(runtime.HasOutstandingBackgroundJobs);
            Assert.True(runtime.CanHotReload);

            // A background job neither blocks prompt reload nor the next turn that rebuilds the host.
            Assert.True(runtime.HotReloadPrompts());
            tab.Draft = "continue while the job runs";
            tab.SendCommand.Execute(null);
            await secondTurn.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            Dispatcher.UIThread.RunJobs();

            Assert.Same(job, Assert.Single(tab.BackgroundJobs));
            Assert.True(job.IsRunning);
            Assert.Equal(job.Id, Assert.Single(runtime.RunningBackgroundJobs()).Id);
            Assert.DoesNotContain(
                await MessagesAsync(store, root.Id),
                static message => message.Kind == MessageKind.Synthetic && message.Source == SyntheticSources.Shell);

            // Closing the view leaves the job running; reopening the session seeds it from the runtime snapshot.
            tab.Dispose();
            Assert.True(runtime.HasOutstandingBackgroundJobs);
            Assert.Equal(job.Id, Assert.Single(runtime.RunningBackgroundJobs()).Id);
            reopened = Tab(root, runtime, store, http);
            var seeded = Assert.Single(reopened.BackgroundJobs);
            Assert.Equal(job.Id, seeded.Id);
            Assert.True(seeded.IsRunning);
            Assert.Equal("live line", seeded.OutputText);

            // A local composer command runs while the job is still live.
            var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reopened.WorkspaceDirectoryChanged += _ => moved.TrySetResult();
            reopened.Draft = "/cd nested";
            reopened.SendCommand.Execute(null);
            await moved.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(WorkspacePath.SamePath(nested, reopened.WorkDir));
            Assert.True(seeded.IsRunning);

            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action settledHandler = () =>
            {
                if (!runtime.HasOutstandingBackgroundJobs)
                {
                    settled.TrySetResult();
                }
            };
            runtime.BackgroundJobsChanged += settledHandler;
            try
            {
                runner.Release();
                await settled.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }
            finally
            {
                runtime.BackgroundJobsChanged -= settledHandler;
            }

            Dispatcher.UIThread.RunJobs();
            Assert.True(seeded.IsFinished);
            Assert.Equal(BackgroundJobState.Completed, seeded.State);
            Assert.Contains("background done", seeded.OutputText, StringComparison.Ordinal);
            var receipt = Assert.Single(
                await MessagesAsync(store, root.Id),
                static message => message.Kind == MessageKind.Synthetic && message.Source == SyntheticSources.Shell);
            var receiptText = string.Join("\n", receipt.Content.OfType<TextBlock>().Select(static block => block.Text));
            Assert.Contains("state=\"completed\"", receiptText, StringComparison.Ordinal);
            Assert.Contains("background done", receiptText, StringComparison.Ordinal);
        }
        finally
        {
            runner.Release();
            reopened?.Dispose();
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Entering_read_only_cancels_the_views_live_background_jobs_without_awaiting_events() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "background read only", ct);
        using var http = new HttpClient();
        var runner = new BackgroundGatedRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var provider = new BackgroundJobProvider();
        var runtime = Runtime(store, root, _ => provider, shell);
        var tab = Tab(root, runtime, store, http);
        try
        {
            var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.BackgroundJobsChanged += () =>
            {
                if (tab.BackgroundJobs.Count > 0)
                {
                    jobStarted.TrySetResult();
                }
            };
            tab.Draft = "run in background";
            tab.SendCommand.Execute(null);
            await jobStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            Dispatcher.UIThread.RunJobs();
            var job = Assert.Single(tab.BackgroundJobs);
            Assert.True(job.IsRunning);

            tab.EnterReadOnly(root with { Status = SessionStatus.Archived });
            Assert.True(tab.IsReadOnlyView);
            Assert.True(job.IsFinished);
            Assert.Equal(BackgroundJobState.Cancelled, job.State);
            Assert.False(job.CanCancel);
            Assert.Equal(0, tab.BackgroundJobsPanel.RunningCount);
        }
        finally
        {
            runner.Release();
            tab.Dispose();
            runtime.Dispose();
        }
    });

    [Fact]
    public Task Reopening_a_tab_seeds_a_settled_job_whose_receipt_is_still_pending() => SharedUi.RunAsync(async () =>
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var root = await store.CreateSessionAsync(directory, "settled reopen", ct);
        using var http = new HttpClient();
        var runner = new BackgroundGatedRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());
        var provider = new BackgroundJobProvider();
        var gated = new GatedReceiptStore(store);
        var runtime = Runtime(store, gated, root, _ => provider, shell);
        var tab = Tab(root, runtime, store, http);
        SessionWorkspaceViewModel? reopened = null;
        try
        {
            var firstTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => firstTurn.TrySetResult();
            var jobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.BackgroundJobsChanged += () =>
            {
                if (tab.BackgroundJobs.Count > 0)
                {
                    jobStarted.TrySetResult();
                }
            };
            tab.Draft = "run the command in the background";
            tab.SendCommand.Execute(null);
            await firstTurn.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            await jobStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Dispatcher.UIThread.RunJobs();
            var job = Assert.Single(tab.BackgroundJobs);
            Assert.True(job.IsRunning);
            tab.Dispose();

            runner.Release();
            await gated.ReceiptEntered.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            Assert.True(runtime.HasOutstandingBackgroundJobs);
            var settled = Assert.Single(runtime.TrackedBackgroundJobs());
            Assert.Equal(job.Id, settled.Id);
            Assert.Equal(BackgroundJobState.Completed, settled.State);
            Assert.Contains("background done", settled.Body, StringComparison.Ordinal);

            reopened = Tab(root, runtime, store, http);
            var seeded = Assert.Single(reopened.BackgroundJobs);
            Assert.Equal(job.Id, seeded.Id);
            Assert.True(seeded.IsFinished);
            Assert.Equal(BackgroundJobState.Completed, seeded.State);
            Assert.Contains("background done", seeded.OutputText, StringComparison.Ordinal);
            Assert.Equal(0, reopened.BackgroundJobsPanel.RunningCount);

            var releaseDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Action released = () =>
            {
                if (!runtime.HasOutstandingBackgroundJobs)
                {
                    releaseDone.TrySetResult();
                }
            };
            runtime.BackgroundJobsChanged += released;
            try
            {
                gated.Release();
                await releaseDone.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            finally
            {
                runtime.BackgroundJobsChanged -= released;
            }
        }
        finally
        {
            gated.Release();
            runner.Release();
            reopened?.Dispose();
            tab.Dispose();
            runtime.Dispose();
        }
    });

    private static SessionRuntime Runtime(
        SqliteSessionStore store,
        SessionInfo row,
        Func<ModelSettings, IChatProvider> providerFactory,
        params ITool[] tools) =>
        Runtime(store, store, row, providerFactory, tools);

    private static SessionRuntime Runtime(
        SqliteSessionStore catalog,
        ISessionStore store,
        SessionInfo row,
        Func<ModelSettings, IChatProvider> providerFactory,
        params ITool[] tools)
    {
        var services = new AgentRuntimeServices(
            ProviderFactory: providerFactory,
            RunCode: null,
            Store: store,
            Catalog: catalog,
            Todos: TempDirectories.Todos(Path.GetDirectoryName(catalog.DatabasePath)!),
            Model: new ModelSettings("test-model"));
        services.FileTools = tools;
        return new SessionRuntime(services, row);
    }

    private static SessionWorkspaceViewModel Tab(
        SessionInfo root,
        SessionRuntime runtime,
        SqliteSessionStore store,
        HttpClient http)
    {
        var dataDirectory = Path.GetDirectoryName(store.DatabasePath)!;
        var providers = new ProviderServices(Path.Combine(dataDirectory, "settings.json"), dataDirectory, http);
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
        return new SessionWorkspaceViewModel(
            root,
            runtime,
            checkpoints: null,
            store,
            providers)
        {
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };
    }

    private static async Task<List<ChatMessage>> MessagesAsync(SqliteSessionStore store, string sessionId)
    {
        var messages = new List<ChatMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, null, CancellationToken.None))
        {
            messages.Add(stored.Message);
        }

        return messages;
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public ProcessRequest? LastRequest { get; private set; }

        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            const string output = "hello from the shell\n";
            return Task.FromResult(new ProcessResult(
                0,
                output,
                string.Empty,
                output.Length,
                0,
                false,
                false,
                ProcessEndReason.Exited,
                TimeSpan.FromMilliseconds(1)));
        }
    }

    private sealed class DeferredRunner : IProcessRunner
    {
        private readonly TaskCompletionSource<ProcessResult> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            return release.Task.WaitAsync(cancellationToken);
        }

        public void Complete(string output) => release.TrySetResult(Success(output));
    }

    private sealed class BlockingRunner : IProcessRunner
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }

            throw new InvalidOperationException("The blocking runner was not cancelled.");
        }
    }

    private sealed class CapturingProvider : IChatProvider
    {
        private readonly List<ChatRequest> requests = [];

        public IReadOnlyList<ChatRequest> Requests
        {
            get { lock (requests) { return [.. requests]; } }
        }

        public string Id => "capturing";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (!request.SystemPrompt.Contains("You name conversations", StringComparison.Ordinal))
            {
                lock (requests)
                {
                    requests.Add(request);
                }
            }

            await Task.CompletedTask;
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class RecordingProvider(TaskCompletionSource? release = null) : IChatProvider
    {
        private int calls;

        public int CallCount => Volatile.Read(ref calls);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "recording";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (request.SystemPrompt.Contains("You name conversations", StringComparison.Ordinal))
            {
                await Task.CompletedTask;
                ct.ThrowIfCancellationRequested();
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("title")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
                yield break;
            }

            Interlocked.Increment(ref calls);
            Entered.TrySetResult();
            if (release is not null)
            {
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private static ProcessResult Success(string output) =>
        new(
            0,
            output,
            string.Empty,
            output.Length,
            0,
            false,
            false,
            ProcessEndReason.Exited,
            TimeSpan.FromMilliseconds(1));

    private sealed class GatedReceiptStore(ISessionStore inner) : ForwardingSessionStore(inner)
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReceiptEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => release.TrySetResult();

        public override async Task<long> AppendAsync(
            string sessionId,
            ChatMessage message,
            TokenUsage? usage,
            CancellationToken ct,
            string? modelKey = null)
        {
            if (message.Kind == MessageKind.Synthetic
                && string.Equals(message.Source, SyntheticSources.Shell, StringComparison.Ordinal))
            {
                ReceiptEntered.TrySetResult();
                await release.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            return await base.AppendAsync(sessionId, message, usage, ct, modelKey).ConfigureAwait(false);
        }
    }

    private sealed class BackgroundGatedRunner : IProcessRunner
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource OutputReported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => release.TrySetResult();

        public async Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            request.OnOutput?.Invoke("live line");
            OutputReported.TrySetResult();
            await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            const string output = "live line\nbackground done\n";
            return new ProcessResult(
                0,
                output,
                string.Empty,
                output.Length,
                0,
                false,
                false,
                ProcessEndReason.Exited,
                TimeSpan.FromMilliseconds(1));
        }
    }

    private sealed class BackgroundJobProvider : IChatProvider
    {
        private int calls;

        public string Id => "background-sequence";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (request.SystemPrompt.Contains("You name conversations", StringComparison.Ordinal))
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                yield return new MessageCompleted(
                    new ChatMessage(MessageRole.Assistant, [new TextBlock("title")]),
                    TokenUsage.Empty,
                    StopReason.EndTurn);
                yield break;
            }

            var callNumber = Interlocked.Increment(ref calls);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            if (callNumber == 1)
            {
                yield return new MessageCompleted(
                    new ChatMessage(
                        MessageRole.Assistant,
                        [new ToolCallBlock("bg-call", "shell", """{"command":"echo bg","background":true}""")]),
                    TokenUsage.Empty,
                    StopReason.ToolUse);
                yield break;
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class EndTurnProvider : IChatProvider
    {
        public string Id => "end-turn";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }
}
