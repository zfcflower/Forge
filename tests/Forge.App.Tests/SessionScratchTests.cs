using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The per-session scratch folder (design §5.3): the workspace's answer to the OS temp folder. <c>shell</c> children get their
/// <c>TMPDIR</c>/<c>TMP</c>/<c>TEMP</c> pointed at it, so what a compiler, a package manager or <c>mktemp</c> writes there is a
/// file inside the workspace — readable by the agent and deleted with the session instead of lost with the process.
/// </summary>
public sealed class SessionScratchTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-session-scratch-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private string Scratch(string sessionId) => WorkspaceLayout.SessionScratchPath(workspace, sessionId);

    private static ToolCall Call(string command) =>
        new("call", "shell", JsonSerializer.Serialize(new Dictionary<string, string> { ["command"] = command }));

    private static ToolContext Context(string workspace, string? scratch) =>
        new("session", workspace) { ScratchDirectory = scratch };

    /// <summary>Answers without starting anything, so the request a tool built can be inspected.</summary>
    private sealed class RecordingRunner : IProcessRunner
    {
        public List<ProcessRequest> Requests { get; } = [];

        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(
                new ProcessResult(0, string.Empty, string.Empty, 0, 0, false, false, ProcessEndReason.Exited, TimeSpan.FromMilliseconds(1)));
        }
    }

    // forge-io/R17
    [Fact]
    public async Task The_child_environment_points_every_temp_variable_at_the_session_scratch()
    {
        var scratch = Scratch("session-1");
        var runner = new RecordingRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());

        var result = await shell.InvokeAsync(Call("printenv TMPDIR"), Context(workspace, scratch), TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        var environment = Assert.Single(runner.Requests).Environment;
        Assert.NotNull(environment);
        Assert.Equal(scratch, environment["TMPDIR"]);
        Assert.Equal(scratch, environment["TMP"]);
        Assert.Equal(scratch, environment["TEMP"]);
        // The rest of the environment policy is unchanged: the pager and colour variables still come with it.
        Assert.Equal("cat", environment["PAGER"]);
        Assert.Equal("1", environment["NO_COLOR"]);
        // The folder exists before the child could need it.
        Assert.True(Directory.Exists(scratch));
    }

    // forge-io/R17
    [Fact]
    public async Task A_shell_command_writes_through_its_temp_variable_into_the_workspace_and_read_returns_the_text()
    {
        var scratch = Scratch(Guid.NewGuid().ToString("n"));
        var shell = ShellResolver.Resolve(null);
        if (shell.Dialect == ShellDialect.Cmd)
        {
            // The cmd fallback cannot carry the quoting this command needs (its dialect notes say so); nothing to prove here
            // that the pwsh and POSIX branches do not already prove.
            Assert.Skip("cmd.exe is the fallback shell on this machine");
        }

        var command = shell.Dialect == ShellDialect.Pwsh
            ? "[IO.File]::WriteAllText((Join-Path $env:TEMP 'notes.txt'), 'written through temp')"
            : "printf 'written through temp' > \"$TMPDIR/notes.txt\"";
        var tool = new ShellTool(new ProcessRunner(), static () => ToolOptions.Default, new ExecutionGate());

        var written = await tool.InvokeAsync(Call(command), Context(workspace, scratch), TestContext.Current.CancellationToken);
        Assert.False(written.IsError, written.Content);

        // What the child wrote lies inside the workspace, at the path its own temp variable named.
        var file = Path.Combine(scratch, "notes.txt");
        Assert.True(File.Exists(file), written.Content);
        var read = await new ReadTool().InvokeAsync(
            new ToolCall("call", "read", JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["path"] = Path.Combine(WorkspaceLayout.ContextPath(workspace), WorkspaceLayout.ScratchFolder, Path.GetFileName(scratch), "notes.txt")
                    .Replace('\\', '/'),
            })),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);

        Assert.False(read.IsError, read.Content);
        Assert.Equal("written through temp", read.Content);
    }

    // forge-io/R17
    [Fact]
    public async Task Naming_the_os_temp_folder_itself_is_still_refused_with_a_scratch_folder_in_place()
    {
        var scratch = Scratch("session-2");
        var runner = new RecordingRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());

        var result = await shell.InvokeAsync(Call("echo hi > /tmp/refused.txt"), Context(workspace, scratch), TestContext.Current.CancellationToken);

        // The redirect makes the variables harmless, not the OS temp folder itself: a literal path there is still a file
        // nobody will read.
        Assert.True(result.IsError, result.Content);
        Assert.Empty(runner.Requests);
    }

    // forge-io/R17
    [Fact]
    public async Task Releasing_the_session_removes_its_scratch_folder()
    {
        await using var store = new SqliteSessionStore(workspace);
        var session = await store.CreateAsync(new SessionCreate(workspace, "Session"), TestContext.Current.CancellationToken);
        var services = new AgentRuntimeServices(
            ProviderFactory: _ => throw new InvalidOperationException("this test never runs a turn"),
            HostClient: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(workspace),
            Model: new ModelSettings("test-model"));

        var runtime = new SessionRuntime(services, session);
        var scratch = WorkspaceLayout.SessionScratchPath(workspace, session.Id);
        Assert.True(SessionScratch.Ensure(scratch));
        File.WriteAllText(Path.Combine(scratch, "left-behind.txt"), "residue");

        runtime.Dispose();

        // What a compiler or a package manager left there is what nobody reads again: the folder goes with the session.
        Assert.False(Directory.Exists(scratch));
    }

    // forge-io/R17
    [Fact]
    public void The_scratch_helper_is_idempotent_both_ways_and_removes_the_tree()
    {
        var scratch = Scratch("session-3");
        Assert.True(SessionScratch.Ensure(scratch));
        Assert.True(SessionScratch.Ensure(scratch));
        File.WriteAllText(Path.Combine(scratch, "left-behind.txt"), "residue");

        Assert.True(SessionScratch.Remove(scratch));
        Assert.False(Directory.Exists(scratch));
        // Removing what is already gone is a success: the release path runs for every session, seeded or not.
        Assert.True(SessionScratch.Remove(scratch));
        Assert.False(SessionScratch.Ensure(null));
    }

    [Fact]
    public void Ensuring_session_scratch_lazily_creates_context_gitignore_without_empty_artifact_folders()
    {
        var scratch = Scratch("session-lazy");

        Assert.True(SessionScratch.Ensure(scratch));
        Assert.True(Directory.Exists(scratch));
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(WorkspaceLayout.ContextPath(workspace), WorkspaceLayout.IgnoreFileName)));
        Assert.False(Directory.Exists(Path.Combine(WorkspaceLayout.ContextPath(workspace), WorkspaceLayout.ReportsFolder)));
        Assert.False(Directory.Exists(Path.Combine(WorkspaceLayout.ContextPath(workspace), WorkspaceLayout.AttachmentsFolder)));
    }
}
