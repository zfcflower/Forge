using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.Core.Prompts;
using Forge.App.Services;
using Forge.Core.Storage;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The artifacts folder the prompt points at: it is seeded before it is needed, it keeps itself out of git, and the write
/// path refuses the one destination that loses a file for good (a temporary folder). The negative case matters as much as
/// the positive one - every test workspace is itself created under the temp root, so a guard that ignored the workspace
/// boundary would make ordinary writes fail.
/// </summary>
public sealed class WorkspaceArtifactsTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-artifacts-");

    public void Dispose() => TempDirectories.Delete(workspace);

    private string Context => WorkspaceLayout.ContextPath(workspace);

    private static ToolContext ContextOf(string workspace, bool outside = false) =>
        new("session", workspace) { OutOfWorkspaceAllowed = outside };

    private static ValueTask<ToolResult> WriteAsync(ToolContext context, string path) =>
        new WriteTool().InvokeAsync(
            new ToolCall("call", "write", JsonSerializer.Serialize(new { path, content = "text" })),
            context,
            TestContext.Current.CancellationToken);

    [Fact]
    public void Seeding_creates_the_context_tree_and_a_gitignore_that_ignores_everything()
    {
        Assert.True(WorkspaceSeed.EnsureArtifacts(workspace));

        foreach (var folder in WorkspaceLayout.ContextFolders)
        {
            Assert.True(Directory.Exists(Path.Combine(Context, folder)), folder);
        }

        // The ignore file is what makes "it stays out of the repository" true without touching the repository's own
        // .gitignore: everything below the context folder, nothing above it.
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(Context, WorkspaceLayout.IgnoreFileName)));
    }

    [Fact]
    public void Seeding_again_leaves_an_edited_ignore_file_alone()
    {
        Assert.True(WorkspaceSeed.EnsureArtifacts(workspace));
        var ignore = Path.Combine(Context, WorkspaceLayout.IgnoreFileName);
        File.WriteAllText(ignore, "*\n!keep-me.md\n");

        Assert.True(WorkspaceSeed.EnsureArtifacts(workspace));

        // A user's exception in the seeded file is theirs; a second seed must not overwrite it.
        Assert.Equal("*\n!keep-me.md\n", File.ReadAllText(ignore));
    }

    [Fact]
    public void Seeding_gives_up_when_the_context_path_is_a_file()
    {
        Directory.CreateDirectory(Path.Combine(workspace, WorkspaceLayout.ForgeDirectory));
        File.WriteAllText(Context, "not a folder");

        Assert.False(WorkspaceSeed.EnsureArtifacts(workspace));
        Assert.True(File.Exists(Context));
    }

    [Fact]
    public async Task A_write_into_a_temporary_folder_outside_the_workspace_is_refused_and_says_where_to_go()
    {
        var target = Path.Combine(Path.GetTempPath(), $"forge-temp-{Guid.NewGuid():n}.md");

        // Outside the workspace the call needs the user's approval; the guard is what makes the approved call still refuse the
        // one destination whose file disappears.
        var result = await WriteAsync(ContextOf(workspace, outside: true), target);

        Assert.True(result.IsError, result.Content);
        Assert.Contains(WorkspaceLayout.ContextDirectory, result.Content, StringComparison.Ordinal);
        Assert.False(File.Exists(target), "the guard must refuse before writing");
    }

    [Fact]
    public async Task A_workspace_that_lives_under_the_temporary_folder_still_writes_inside_itself()
    {
        // Every test workspace is a temp subdirectory: the guard keys on the workspace boundary, not on the temp root alone.
        var result = await WriteAsync(ContextOf(workspace), "notes.md");

        Assert.False(result.IsError, result.Content);
        Assert.Equal("text", File.ReadAllText(Path.Combine(workspace, "notes.md")));
    }

    [Fact]
    public async Task Deleting_a_file_in_a_temporary_folder_is_refused()
    {
        var target = Path.Combine(Path.GetTempPath(), $"forge-delete-{Guid.NewGuid():n}.md");
        await File.WriteAllTextAsync(target, "not read yet", TestContext.Current.CancellationToken);
        try
        {
            var result = await new DeleteTool().InvokeAsync(
                new ToolCall("call", "delete", JsonSerializer.Serialize(new { path = target })),
                ContextOf(workspace, outside: true),
                TestContext.Current.CancellationToken);

            // The destroying side takes the same rule as the writing side: a file deleted out of temp is gone before anyone
            // read it. (Taking a file *out* of temp stays allowed - see the copy test below.)
            Assert.True(result.IsError, result.Content);
            Assert.Contains(WorkspaceLayout.ContextDirectory, result.Content, StringComparison.Ordinal);
            Assert.True(File.Exists(target), "the guard must refuse before deleting");
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public async Task Copying_a_file_out_of_a_temporary_folder_is_allowed()
    {
        var source = Path.Combine(Path.GetTempPath(), $"forge-rescue-{Guid.NewGuid():n}.md");
        await File.WriteAllTextAsync(source, "rescued", TestContext.Current.CancellationToken);
        try
        {
            var result = await new CopyTool().InvokeAsync(
                new ToolCall("call", "copy", JsonSerializer.Serialize(new { from = source, to = "rescued.md" })),
                ContextOf(workspace, outside: true),
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError, result.Content);
            Assert.Equal("rescued", File.ReadAllText(Path.Combine(workspace, "rescued.md")));
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public void The_artifacts_section_names_the_per_session_scratch_and_the_temp_variables_that_point_at_it()
    {
        // The redirect is only useful if the model knows about it: a command's own temporary files land in the workspace, and
        // the model must look for them there instead of in the OS temp folder the write tools refuse.
        var scratch = $"{WorkspaceLayout.ContextDirectory}/{WorkspaceLayout.ScratchFolder}/<session-id>";

        Assert.Contains(scratch, BuildInPromptsArtifacts, StringComparison.Ordinal);
        Assert.Contains("$TMPDIR", BuildInPromptsArtifacts, StringComparison.Ordinal);
        Assert.Contains("%TEMP%", BuildInPromptsArtifacts, StringComparison.Ordinal);
    }

    [Fact]
    public void The_composed_prompt_carries_the_artifacts_section_between_the_system_layer_and_the_agent_layers()
    {
        var prefix = new PromptComposer()
            .Compose(new PromptLayers("system text", "global text", "project text"))
            .StablePrefix;

        var artifacts = prefix.IndexOf(PromptComposer.ArtifactsHeading, StringComparison.Ordinal);
        Assert.True(artifacts > 0, "the artifacts section is missing");
        Assert.True(prefix.IndexOf(PromptComposer.SystemHeading, StringComparison.Ordinal) < artifacts);
        Assert.True(prefix.IndexOf(PromptComposer.GlobalAgentHeading, StringComparison.Ordinal) > artifacts);
        Assert.Contains(WorkspaceLayout.PromptPath(WorkspaceLayout.ReportsFolder), prefix, StringComparison.Ordinal);

        // It is its own section precisely so that a replaced `system` slot cannot drop it.
        Assert.Contains(BuildInPromptsArtifacts, prefix, StringComparison.Ordinal);
    }

    [Fact]
    public void The_read_only_profile_uses_the_compact_system_and_skips_artifacts_but_keeps_agent_layers()
    {
        var prefix = new PromptComposer()
            .Compose(new PromptInput(
                new PromptLayers(BuiltInPrompts.System, "global text", "project text"),
                BuiltInAgents.Scout.Prompt,
                PromptProfiles.Of(BuiltInAgents.Scout)))
            .StablePrefix;

        Assert.Contains(BuiltInPrompts.ReadOnlySystem, prefix, StringComparison.Ordinal);
        Assert.DoesNotContain(BuiltInPrompts.System, prefix, StringComparison.Ordinal);
        Assert.DoesNotContain(PromptComposer.ArtifactsHeading, prefix, StringComparison.Ordinal);
        Assert.Contains("global text", prefix, StringComparison.Ordinal);
        Assert.Contains("project text", prefix, StringComparison.Ordinal);
        Assert.Contains(BuiltInAgents.Scout.Prompt, prefix, StringComparison.Ordinal);
    }

    [Fact]
    public void The_artifacts_section_does_not_restate_the_ground_rules()
    {
        // The section exists to say where output goes; the rules it must not repeat live in BuiltInPrompts.System and would
        // double in the prompt (and double in the cache prefix) if copied here.
        Assert.DoesNotContain("Lead with the conclusion", BuildInPromptsArtifacts, StringComparison.Ordinal);
        Assert.DoesNotContain("Never claim work you did not do", BuildInPromptsArtifacts, StringComparison.Ordinal);
        Assert.DoesNotContain("Run the project's own checks", BuildInPromptsArtifacts, StringComparison.Ordinal);
        Assert.DoesNotContain("smallest change", BuildInPromptsArtifacts, StringComparison.Ordinal);
    }

    [Fact]
    public void An_attachments_copy_lands_in_the_workspace_under_the_artifacts_folder()
    {
        WorkspaceSeed.EnsureArtifacts(workspace);
        var block = (ContentBlock)TextAttachment.Create("notes.md", "# hi");

        var path = AttachmentFiles.Materialize(block, workspace);

        Assert.NotNull(path);
        Assert.Equal(
            Path.Combine(WorkspaceLayout.ContextPath(workspace), WorkspaceLayout.AttachmentsFolder),
            Path.GetDirectoryName(path));
        Assert.Contains("# hi", File.ReadAllText(path!), StringComparison.Ordinal);
        // Named by content plus the attachment's own name, so the user can tell two files apart.
        Assert.EndsWith("-notes.md", path, StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_materialize_reuses_the_same_workspace_file_instead_of_writing_again()
    {
        WorkspaceSeed.EnsureArtifacts(workspace);
        var block = (ContentBlock)TextAttachment.Create("notes.md", "# hi");

        var first = AttachmentFiles.Materialize(block, workspace);
        Assert.NotNull(first);
        // A user edit stands: the copy is only written once per content, and it is the user's file now.
        File.WriteAllText(first!, "edited by the user");

        var second = AttachmentFiles.Materialize(block, workspace);

        Assert.Equal(first, second);
        Assert.Equal("edited by the user", File.ReadAllText(first!));
    }

    [Theory]
    [InlineData("/tmp/notes.md")]
    [InlineData("cp report.md /tmp/report.md")]
    [InlineData("echo hi > $TEMP/hi.txt")]
    [InlineData(@"echo hi > %TEMP%\\hi.txt")]
    [InlineData("tar -C /var/tmp -xf a.tar")]
    [InlineData("code --user-data-dir $TMPDIR/x .")]
    [InlineData("${TMPDIR}/x")]
    [InlineData("echo /tmpfoo > /tmp/a.txt")]
    [InlineData("echo $TEMPERATURE > $TEMP/a.txt")]
    [InlineData("echo hi >/tmp/a.txt")]
    [InlineData("echo hi > /tmp\necho done")]
    public async Task A_shell_command_that_names_a_temporary_path_is_refused_before_it_runs(string command)
    {
        var runner = new RecordingRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());

        var result = await shell.InvokeAsync(Call(command), ContextOf(workspace), TestContext.Current.CancellationToken);

        Assert.True(result.IsError, result.Content);
        Assert.Contains(WorkspaceLayout.ContextDirectory, result.Content, StringComparison.Ordinal);
        // Refused before it starts: a shell that ran and then complained would already have written the file.
        Assert.Empty(runner.Requests);
    }

    [Theory]
    [InlineData("dotnet build src/Forge.Core")]
    [InlineData("node --version")]
    [InlineData("echo hi > report.txt")]
    [InlineData("echo $TEMPERATURE")]
    [InlineData(@"echo percent > %UNRELATED%\\x.txt")]
    [InlineData("echo src/tmp/x")]
    [InlineData("echo ./tmp/x")]
    [InlineData(@"Get-ChildItem | Where-Object { -not $_.FullName.Contains('\tmp') }")]
    [InlineData("Get-ChildItem | Where-Object { $_.FullName -notlike '*/tmp*' }")]
    [InlineData("echo AppData/Local/Temporary/x")]
    public async Task A_shell_command_that_does_not_name_a_temporary_path_still_runs(string command)
    {
        var runner = new RecordingRunner();
        var shell = new ShellTool(runner, static () => ToolOptions.Default, new ExecutionGate());

        var result = await shell.InvokeAsync(Call(command), ContextOf(workspace), TestContext.Current.CancellationToken);

        Assert.False(result.IsError, result.Content);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task Editing_a_file_in_a_temporary_folder_is_refused()
    {
        var target = Path.Combine(Path.GetTempPath(), $"forge-edit-{Guid.NewGuid():n}.md");
        await File.WriteAllTextAsync(target, "old", TestContext.Current.CancellationToken);
        try
        {
            var result = await new EditTool().InvokeAsync(
                new ToolCall("call", "edit", JsonSerializer.Serialize(new { path = target, oldString = "old", newString = "new" })),
                ContextOf(workspace, outside: true),
                TestContext.Current.CancellationToken);

            Assert.True(result.IsError, result.Content);
            Assert.Equal("old", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(target);
        }
    }

    [Fact]
    public async Task Copying_and_moving_into_a_temporary_folder_are_refused()
    {
        await File.WriteAllTextAsync(Path.Combine(workspace, "a.md"), "text", TestContext.Current.CancellationToken);
        var target = Path.Combine(Path.GetTempPath(), $"forge-copy-{Guid.NewGuid():n}.md");

        var copied = await new CopyTool().InvokeAsync(
            new ToolCall("call", "copy", JsonSerializer.Serialize(new { from = "a.md", to = target })),
            ContextOf(workspace, outside: true),
            TestContext.Current.CancellationToken);
        var moved = await new MoveTool().InvokeAsync(
            new ToolCall("call", "move", JsonSerializer.Serialize(new { from = "a.md", to = target })),
            ContextOf(workspace, outside: true),
            TestContext.Current.CancellationToken);

        Assert.True(copied.IsError, copied.Content);
        Assert.True(moved.IsError, moved.Content);
        Assert.False(File.Exists(target));
        Assert.True(File.Exists(Path.Combine(workspace, "a.md")));
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<ProcessRequest> Requests { get; } = [];

        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, 0, 0, false, false, ProcessEndReason.Exited, TimeSpan.FromMilliseconds(1)));
        }
    }

    private static ToolCall Call(string command) =>
        new("call", "shell", JsonSerializer.Serialize(new Dictionary<string, string> { ["command"] = command }));

    private static string BuildInPromptsArtifacts =>
        BuiltInPrompts.Artifacts.Replace("\r\n", "\n", StringComparison.Ordinal);

    [Fact]
    public async Task Writing_into_context_lazily_creates_gitignore_and_building_runtime_does_not_seed_workspace()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(workspace);
        var session = await store.CreateAsync(new SessionCreate(workspace, "ReadOnly"), ct);
        var services = new AgentRuntimeServices(
            ProviderFactory: _ => new StaticOkProvider(),
            RunCode: null,
            Store: store,
            Catalog: store,
            Todos: TempDirectories.Todos(workspace),
            Model: new ModelSettings("test-model"));
        using (var runtime = new SessionRuntime(services, session))
        {
            await runtime.RunTurnAsync("hi", static _ => { }, ct);
            Assert.False(Directory.Exists(Path.Combine(workspace, WorkspaceLayout.ForgeDirectory)));
        }

        var written = await WriteAsync(ContextOf(workspace), ".forge/context/reports/summary.md");
        Assert.False(written.IsError, written.Content);
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(Context, WorkspaceLayout.IgnoreFileName)));
        Assert.False(Directory.Exists(Path.Combine(Context, WorkspaceLayout.MockupsFolder)));
    }

    [Fact]
    public async Task Concurrent_ensure_context_ignore_succeeds_without_sharing_violations()
    {
        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => WorkspaceSeed.EnsureContextIgnore(workspace)))
            .ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.All(results, Assert.True);
        Assert.Equal("*\n", File.ReadAllText(Path.Combine(Context, WorkspaceLayout.IgnoreFileName)));
    }

    private sealed class StaticOkProvider : IChatProvider
    {
        public string Id => "static-ok";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield return new MessageCompleted(ChatMessage.Assistant("ok"), new TokenUsage(0, 0), StopReason.EndTurn);
        }
    }
}
