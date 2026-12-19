using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Storage;
using Forge.IO;
using Forge.IO.Tools;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The composer's local producers: <c>/shell</c> stores a <see cref="MessageKind.Shell"/> message from the user's command,
/// and <c>/cd</c> persists the working directory and stores a <see cref="MessageKind.LocationSwitched"/> message.
/// </summary>
public sealed class LocalCommandProducerTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-local-commands-");
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task User_shell_command_runs_in_the_session_directory_and_stores_a_shell_message()
    {
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "shell command", ct);
        var runner = new RecordingRunner();
        using var runtime = Runtime(store, row, new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate()));

        var outcome = await runtime.RunUserShellCommandAsync("echo hi", ct);

        Assert.False(outcome.IsError);
        Assert.Contains("hello from the shell", outcome.Output, StringComparison.Ordinal);
        Assert.NotNull(runner.LastRequest);
        Assert.Equal(directory, runner.LastRequest!.WorkingDirectory);
        var message = Assert.Single(await MessagesAsync(store, row.Id));
        Assert.Equal(MessageKind.Shell, message.Kind);
        Assert.Equal("echo hi", message.ShellCommand);
        Assert.False(message.Background);
        Assert.Contains("hello from the shell", message.Content.OfType<TextBlock>().Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Change_directory_persists_the_working_directory_and_stores_a_location_switched_message()
    {
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "change directory", ct);
        var nested = Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        using var runtime = Runtime(store, row);

        var moved = await runtime.MoveWorkingDirectoryAsync("nested", ct);

        Assert.True(WorkspacePath.SamePath(nested, moved));
        Assert.True(WorkspacePath.SamePath(nested, runtime.WorkingDirectory));
        var runtimeDirectory = runtime.Session.WorkingDirectory;
        Assert.NotNull(runtimeDirectory);
        Assert.True(WorkspacePath.SamePath(nested, runtimeDirectory!));
        var stored = await store.GetSessionAsync(row.Id, ct);
        Assert.NotNull(stored);
        var storedDirectory = stored!.WorkingDirectory;
        Assert.NotNull(storedDirectory);
        Assert.True(WorkspacePath.SamePath(nested, storedDirectory!));
        var movedMessage = Assert.Single(await MessagesAsync(store, row.Id));
        Assert.Equal(MessageKind.LocationSwitched, movedMessage.Kind);
        var reportedDirectory = movedMessage.Directory;
        Assert.NotNull(reportedDirectory);
        Assert.True(WorkspacePath.SamePath(nested, reportedDirectory!));

        var back = await runtime.MoveWorkingDirectoryAsync("..", ct);

        Assert.True(WorkspacePath.SamePath(directory, back));
        Assert.True(WorkspacePath.SamePath(directory, runtime.WorkingDirectory));
        Assert.Null(runtime.Session.WorkingDirectory);
        stored = await store.GetSessionAsync(row.Id, ct);
        Assert.NotNull(stored);
        Assert.Null(stored!.WorkingDirectory);
        Assert.Equal(2, (await MessagesAsync(store, row.Id)).Count);
    }

    [Fact]
    public async Task Change_directory_to_the_current_directory_is_a_noop()
    {
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "same directory", ct);
        var nested = Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        using var runtime = Runtime(store, row);
        await runtime.MoveWorkingDirectoryAsync("nested", ct);
        var providerSession = new ProviderSession(
            row.Id,
            "acp-test",
            "agent-session-1",
            nested,
            "main",
            null,
            null,
            DateTimeOffset.UnixEpoch);
        await store.SaveAsync(providerSession, ct);
        var messagesBefore = await MessagesAsync(store, row.Id);

        var moved = await runtime.MoveWorkingDirectoryAsync(".", ct);

        Assert.True(WorkspacePath.SamePath(nested, moved));
        Assert.True(WorkspacePath.SamePath(nested, runtime.WorkingDirectory));
        Assert.Equal(messagesBefore.Count, (await MessagesAsync(store, row.Id)).Count);
        Assert.NotNull(await store.GetAsync(row.Id, ct));
    }

    private SessionRuntime Runtime(SqliteSessionStore store, SessionInfo row, params ITool[] tools)
    {
        var services = new AgentRuntimeServices(
            ProviderFactory: static _ => throw new InvalidOperationException("no turn is run here"),
            HostClient: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(directory),
            Model: new ModelSettings("test-model"));
        services.FileTools = tools;
        return new SessionRuntime(services, row);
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
}
