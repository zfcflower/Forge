using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Providers;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.IO.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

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

    private static SessionRuntime Runtime(
        SqliteSessionStore store,
        SessionInfo row,
        Func<ModelSettings, IChatProvider> providerFactory,
        params ITool[] tools)
    {
        var services = new AgentRuntimeServices(
            ProviderFactory: providerFactory,
            RunCode: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(Path.GetDirectoryName(store.DatabasePath)!),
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
