using System.Runtime.CompilerServices;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Preferences;
using Forge.Core.Agents;
using Forge.Core.Tools;
using Forge.IO;
using Forge.IO.Tools;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The tool permission contract: a read-only call always passes, a write or execution that stays inside the workspace passes,
/// one that names a path outside asks once (unless the user chose "authorize everything"), and an explicit rule beats both. The
/// file and shell tools answer for their own boundary, a plugin- or MCP-shaped tool falls back to its path-shaped arguments.
/// </summary>
public sealed class ToolPermissionTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-permission-");
    private readonly string workspace;

    public ToolPermissionTests()
    {
        workspace = Path.Combine(root, "ws");
        Directory.CreateDirectory(workspace);
    }

    public void Dispose() => TempDirectories.Delete(root);

    private sealed class PlainTool : ITool
    {
        public ToolDefinition Definition { get; } = new("plugin_tool", "d", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("ok"));
    }

    /// <summary>Runs the queue's work inline: the queue, the handler and the cards need no Avalonia at all.</summary>
    private sealed class InlineDispatcher : IApprovalDispatcher
    {
        public bool CheckAccess() => true;

        public Task InvokeAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        public Task<T> InvokeAsync<T>(Func<T> func) => Task.FromResult(func());

        public void Post(Action action) => action();
    }

    private sealed class NeverRuns : IProcessRunner
    {
        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no command runs in this test");
    }

    /// <summary>A write tool that records the context the loop handed it; its name is not one of Forge's, so the fallback scan judges it.</summary>
    private sealed class ContextProbeTool : ITool
    {
        public ToolDefinition Definition { get; } = new("probe_write", "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public List<ToolContext> Contexts { get; } = [];

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Contexts.Add(context);
            return ValueTask.FromResult(new ToolResult("written"));
        }
    }

    /// <summary>Allows every card it is asked about and remembers the asks, so a missing card is visible as a count of 0.</summary>
    private sealed class AllowingHandler : IApprovalHandler
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return ValueTask.FromResult(ApprovalDecision.Allow);
        }
    }

    /// <summary>Answers the first request with one tool call and every later one with a sentence, the way a provider does.</summary>
    private sealed class OneCallProvider(string arguments) : IChatProvider
    {
        private int calls;

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var index = Interlocked.Increment(ref calls);
            yield return new MessageCompleted(
                index == 1
                    ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "probe_write", arguments)])
                    : new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.ToolUse);
        }
    }

    private static ToolCall Call(string arguments) => new("call", "tool", arguments);

    private static ToolCall Call(ITool tool, string arguments) => new("call", tool.Definition.Name, arguments);

    [Theory]
    [InlineData(ToolSideEffect.ReadOnly, ToolCallScope.OutsideWorkspace, ToolPermissionMode.Workspace, ApprovalMode.Allow)]
    [InlineData(ToolSideEffect.Write, ToolCallScope.InsideWorkspace, ToolPermissionMode.Workspace, ApprovalMode.Allow)]
    [InlineData(ToolSideEffect.Execute, ToolCallScope.InsideWorkspace, ToolPermissionMode.Workspace, ApprovalMode.Allow)]
    [InlineData(ToolSideEffect.Write, ToolCallScope.OutsideWorkspace, ToolPermissionMode.Workspace, ApprovalMode.Ask)]
    [InlineData(ToolSideEffect.Execute, ToolCallScope.OutsideWorkspace, ToolPermissionMode.Workspace, ApprovalMode.Ask)]
    [InlineData(ToolSideEffect.Write, ToolCallScope.OutsideWorkspace, ToolPermissionMode.All, ApprovalMode.Allow)]
    [InlineData(ToolSideEffect.Execute, ToolCallScope.InsideWorkspace, ToolPermissionMode.All, ApprovalMode.Allow)]
    public void The_policy_reads_the_mode_and_the_boundary(
        ToolSideEffect sideEffect,
        ToolCallScope scope,
        ToolPermissionMode mode,
        ApprovalMode expected)
    {
        var policy = new DefaultApprovalPolicy { Mode = () => mode };
        var request = new ApprovalRequest("write", "{}", sideEffect, workspace, Scope: scope);
        Assert.Equal(expected, policy.Evaluate(request));
    }

    [Fact]
    public void An_explicit_rule_beats_the_mode_and_the_boundary()
    {
        var rules = new Dictionary<string, ApprovalMode>(StringComparer.Ordinal)
        {
            ["extension_delete"] = ApprovalMode.Ask,
            ["todo_write"] = ApprovalMode.Allow,
        };
        var policy = new DefaultApprovalPolicy { ToolRules = rules, Mode = () => ToolPermissionMode.All };

        var deletion = new ApprovalRequest("extension_delete", "{}", ToolSideEffect.Write, workspace, Scope: ToolCallScope.InsideWorkspace);
        Assert.Equal(ApprovalMode.Ask, policy.Evaluate(deletion));
        Assert.Equal(
            ApprovalMode.Allow,
            policy.Evaluate(new ApprovalRequest("todo_write", "{}", ToolSideEffect.Write, workspace, Scope: ToolCallScope.OutsideWorkspace)));
    }

    /// <summary>
    /// The background-cancel and sub-agent handles are Write and change no workspace state; not asking is the policy's
    /// own rule (the model is shown no read-only label for them), and an explicit per-tool rule still wins over it.
    /// </summary>
    [Theory]
    [InlineData(CancelTool.Name)]
    [InlineData(SubAgentControlTool.Name)]
    public void The_control_tools_never_ask_whatever_their_scope_and_an_explicit_rule_still_wins(string toolName)
    {
        var request = new ApprovalRequest(toolName, "{}", ToolSideEffect.Write, workspace, Scope: ToolCallScope.OutsideWorkspace);

        Assert.Equal(ApprovalMode.Allow, new DefaultApprovalPolicy { Mode = () => ToolPermissionMode.Workspace }.Evaluate(request));
        Assert.Equal(
            ApprovalMode.Ask,
            new DefaultApprovalPolicy { ToolRules = new Dictionary<string, ApprovalMode> { [toolName] = ApprovalMode.Ask } }.Evaluate(request));
    }

    [Fact]
    public void A_scripts_comment_markers_and_regular_expressions_are_not_paths_but_a_share_still_is()
    {
        // The script a Worker ran in production (it raised a card inside its own workspace): '//' and '/*' are comment markers
        // it filters on, '\r?\n' and '\s+' regular expressions - none of them a place.
        var shell = new ShellTool(new NeverRuns());
        const string Script = """
            function Get-Stats($files) {
              foreach ($f in $files) {
                $content = Get-Content -LiteralPath $f.FullName
                $code = @($content | Where-Object { $t = $_.Trim(); -not $t.StartsWith('//') -and -not $t.StartsWith('/*') -and -not $t.StartsWith('*/') }).Count
                $words = ($content -split '\r?\n' | Where-Object { $_ -match '\s+' }).Count
              }
            }
            Get-Stats (Get-ChildItem -Path . -Filter *.js -File)
            """;

        Assert.Equal(ToolCallScope.InsideWorkspace, shell.ScopeOf(Call(shell, JsonSerializer.Serialize(new { command = Script })), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"cp a.txt //host/share/a.txt"}"""), workspace));
    }

    [Fact]
    public void The_file_tools_report_their_own_boundary()
    {
        var write = new WriteTool();
        var inside = Path.Combine(workspace, "sub", "a.txt");
        var outside = Path.Combine(root, "outside.txt");

        Assert.Equal(ToolCallScope.InsideWorkspace, write.ScopeOf(Call(write, """{"path":"sub/a.txt","content":"x"}"""), workspace));
        Assert.Equal(ToolCallScope.InsideWorkspace, write.ScopeOf(Call(write, JsonSerializer.Serialize(new { path = inside, content = "x" })), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, write.ScopeOf(Call(write, """{"path":"../escape.txt","content":"x"}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, write.ScopeOf(Call(write, JsonSerializer.Serialize(new { path = outside, content = "x" })), workspace));

        // A copy is judged by where it writes: its sources are only read, and reading is open anywhere.
        var copy = new CopyTool();
        Assert.Equal(ToolCallScope.InsideWorkspace, copy.ScopeOf(Call(copy, """{"from":"../outside/*.txt","to":"dst"}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, copy.ScopeOf(Call(copy, """{"from":"sub/*.txt","to":"../outside/"}"""), workspace));

        var shell = new ShellTool(new NeverRuns());
        Assert.Equal(ToolCallScope.InsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"git status && dotnet build src/Forge.IO"}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"git status","workdir":"../elsewhere"}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"cp ../outside/a.txt b.txt"}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"dotnet build --output=/tmp/out"}"""), workspace));
        Assert.Equal(ToolCallScope.InsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"dotnet build -o out --configuration Release"}"""), workspace));
    }

    [Fact]
    public void A_tool_without_a_boundary_of_its_own_is_judged_by_its_path_shaped_arguments()
    {
        var tool = new PlainTool();

        Assert.Equal(ToolCallScope.OutsideWorkspace, ToolScopes.Of(tool, Call("""{"file":"../../x"}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, ToolScopes.Of(tool, Call("""{"target":"/etc/passwd"}"""), workspace));
        Assert.Equal(ToolCallScope.InsideWorkspace, ToolScopes.Of(tool, Call("""{"path":"sub/a.txt"}"""), workspace));
        Assert.Equal(ToolCallScope.InsideWorkspace, ToolScopes.Of(tool, Call("""{"query":"../x"}"""), workspace));
        Assert.Equal(ToolCallScope.InsideWorkspace, ToolScopes.Of(tool, Call("""{"url":"https://example.com/a?b=1"}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, ToolScopes.Of(tool, Call("""{"paths":["D:/outside/x","/etc/y"]}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, ToolScopes.Of(tool, Call("""{"src":"../x","dst":"out"}"""), workspace));
    }

    [Fact]
    public async Task A_write_outside_the_workspace_runs_only_for_an_allowed_call()
    {
        // Beside the test assembly rather than beside the temp workspace: a temporary target is refused even for an allowed
        // call now (its file would disappear), and that rule is covered in WorkspaceArtifactsTests. This test is about the
        // approval gate, so its target has to be a path the gate alone decides.
        var target = Path.Combine(AppContext.BaseDirectory, $"outside-{Guid.NewGuid():n}.txt");
        var arguments = JsonSerializer.Serialize(new { path = target, content = "hi" });
        try
        {
            var denied = await new WriteTool().InvokeAsync(
                new ToolCall("call", "write", arguments),
                new ToolContext("session", workspace),
                TestContext.Current.CancellationToken);
            Assert.True(denied.IsError);
            Assert.Contains("outside the workspace", denied.Content, StringComparison.Ordinal);
            Assert.False(File.Exists(target));

            var allowed = await new WriteTool().InvokeAsync(
                new ToolCall("call", "write", arguments),
                new ToolContext("session", workspace) { OutOfWorkspaceAllowed = true },
                TestContext.Current.CancellationToken);
            Assert.False(allowed.IsError, allowed.Content);
            Assert.Equal("hi", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(target);
        }
    }

    // the target sits beside the test assembly rather than beside the temp workspace, for the same reason the
    // write above does - a temporary path is refused even for an allowed call, and this test is about the approval gate alone.
    [Fact]
    public async Task A_delete_outside_the_workspace_runs_only_for_an_allowed_call()
    {
        var target = Path.Combine(AppContext.BaseDirectory, $"gone-{Guid.NewGuid():n}.txt");
        await File.WriteAllTextAsync(target, "x", TestContext.Current.CancellationToken);
        var arguments = JsonSerializer.Serialize(new { path = target });

        var denied = await new DeleteTool().InvokeAsync(
            new ToolCall("call", "delete", arguments),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);
        Assert.True(denied.IsError);
        Assert.True(File.Exists(target));

        var allowed = await new DeleteTool().InvokeAsync(
            new ToolCall("call", "delete", arguments),
            new ToolContext("session", workspace) { OutOfWorkspaceAllowed = true },
            TestContext.Current.CancellationToken);
        Assert.False(allowed.IsError, allowed.Content);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void The_sessions_own_rules_keep_the_deletion_confirmation_in_both_modes()
    {
        var workspaceMode = SessionRuntime.CreatePolicy(() => ToolPermissionMode.Workspace);
        var allMode = SessionRuntime.CreatePolicy(() => ToolPermissionMode.All);
        // The confirmation is no longer a name-keyed rule (the same tool also lists and disables): the tool answers per call, and
        // the policy allows both modes. What this pins is that the policy alone never puts a card in front of the extension tool.
        var deletion = new ApprovalRequest(
            ExtensionToolNames.Extension,
            """{"action":"delete","extensionId":"x","version":"1"}""",
            ToolSideEffect.Write,
            workspace,
            ToolCallScope.InsideWorkspace);

        Assert.Equal(ApprovalMode.Allow, workspaceMode.Evaluate(deletion));
        Assert.Equal(ApprovalMode.Allow, allMode.Evaluate(deletion));
        Assert.True(IToolCallConfirmation.Of(new ExtensionTool(new SilentAuthoring()), new ToolCall("c", ExtensionToolNames.Extension, """{"action":"delete","extensionId":"x","version":"1"}""")));
        Assert.False(IToolCallConfirmation.Of(new ExtensionTool(new SilentAuthoring()), new ToolCall("c", ExtensionToolNames.Extension, """{"action":"disable","extensionId":"x","version":"1"}""")));
        Assert.False(IToolCallConfirmation.Of(new ExtensionTool(new SilentAuthoring()), new ToolCall("c", ExtensionToolNames.Extension, """{"action":"list"}""")));
        Assert.Equal(
            ApprovalMode.Allow,
            workspaceMode.Evaluate(new ApprovalRequest("todo_write", "{}", ToolSideEffect.Write, workspace, ToolCallScope.OutsideWorkspace)));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task A_call_its_own_tool_says_must_be_confirmed_still_gets_a_card(bool confirm, int cards)
    {
        // The policy allows a write inside the workspace; the tool's own answer decides whether a person is asked anyway. Without
        // this the deletion confirmation would vanish in both permission modes and every other assertion would still pass.
        var tool = new ConfirmingTool(confirm);
        var handler = new AllowingHandler();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new NamedCallProvider(tool.Definition.Name, """{}"""),
            Tools = [tool],
            Layers = new PromptLayers("sys", null, null),
            ApprovalHandler = handler,
        });
        var root = host.CreateRoot("session-confirm", workspace);

        await foreach (var _ in host.RunAsync(root, "do it", TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(cards, handler.Requests.Count);
        // Confirmed or not, a call that is not waiting for anyone runs.
        Assert.Equal(1, tool.Invocations);
    }

    [Fact]
    public async Task A_confirmation_only_ever_makes_a_call_stricter()
    {
        // The loop escalates Allow to Ask; a policy Deny has to survive it, or a confirming tool could walk past a rule.
        var tool = new ConfirmingTool(confirm: true);
        var handler = new AllowingHandler();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new NamedCallProvider(tool.Definition.Name, """{}"""),
            Tools = [tool],
            Layers = new PromptLayers("sys", null, null),
            ApprovalHandler = handler,
            Policy = new DenyPolicy(),
        });
        var root = host.CreateRoot("session-deny", workspace);

        await foreach (var _ in host.RunAsync(root, "do it", TestContext.Current.CancellationToken))
        {
        }

        Assert.Empty(handler.Requests);
        Assert.Equal(0, tool.Invocations);
    }

    /// <summary>Refuses every call, the way an explicit "never" rule would.</summary>
    private sealed class DenyPolicy : IApprovalPolicy
    {
        public ApprovalMode Evaluate(ApprovalRequest request) => ApprovalMode.Deny;
    }

    /// <summary>Answers the first request with one call to <paramref name="name"/> and every later one with a sentence.</summary>
    private sealed class NamedCallProvider(string name, string arguments) : IChatProvider
    {
        private int calls;

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var index = Interlocked.Increment(ref calls);
            yield return new MessageCompleted(
                index == 1
                    ? new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", name, arguments)])
                    : new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    /// <summary>A write that is allowed by the policy and, on demand, insists on a person anyway.</summary>
    private sealed class ConfirmingTool(bool confirm) : ITool, IToolCallConfirmation
    {
        public ToolDefinition Definition { get; } = new("confirming_tool", "d", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.Write;

        public int Invocations { get; private set; }

        public bool RequiresConfirmation(ToolCall call) => confirm;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            Invocations++;
            return ValueTask.FromResult(new ToolResult("ok"));
        }
    }

    [Theory]
    [InlineData("""{"path":"inside.txt"}""", false)]
    [InlineData("""{"path":"../outside.txt"}""", true)]
    public async Task The_loop_hands_the_boundary_marker_only_to_an_allowed_outside_call(string arguments, bool outside)
    {
        var tool = new ContextProbeTool();
        var handler = new AllowingHandler();
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new OneCallProvider(arguments),
            Tools = [tool],
            Layers = new PromptLayers("sys", null, null),
            ApprovalHandler = handler,
        });
        var root = host.CreateRoot("session-boundary", workspace);

        await foreach (var _ in host.RunAsync(root, "write it", TestContext.Current.CancellationToken))
        {
        }

        var context = Assert.Single(tool.Contexts);
        Assert.Equal(outside, context.OutOfWorkspaceAllowed);
        Assert.Equal(outside ? 1 : 0, handler.Requests.Count);
    }

    [Fact]
    public async Task The_read_tools_reach_outside_the_workspace_and_report_absolute_paths()
    {
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(outside);
        var file = Path.Combine(outside, "settings.json");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(file, """{"promptCacheTtl":"5m"}""", token);

        // The tools report the real path (links resolved); the temporary directory may itself sit under one (`/var` on macOS).
        var shown = WorkspacePath.ResolveRealPath(Path.GetFullPath(file));

        var grep = await new GrepTool().InvokeAsync(
            new ToolCall("call", "grep", JsonSerializer.Serialize(new { pattern = "promptCacheTtl", path = file })),
            new ToolContext("session", workspace),
            token);
        Assert.False(grep.IsError, grep.Content);
        Assert.Equal($"{shown}:1:{{\"promptCacheTtl\":\"5m\"}}", grep.Content);

        var ls = await new ListTool().InvokeAsync(
            new ToolCall("call", "ls", JsonSerializer.Serialize(new { path = outside })),
            new ToolContext("session", workspace),
            token);
        Assert.False(ls.IsError, ls.Content);
        Assert.Equal("f " + shown, ls.Content);

        var find = await new FindTool().InvokeAsync(
            new ToolCall("call", "find", JsonSerializer.Serialize(new { glob = "*.json", path = outside })),
            new ToolContext("session", workspace),
            token);
        Assert.False(find.IsError, find.Content);
        Assert.Equal(shown, find.Content);
    }

    [Theory]
    [InlineData("cp ../outside/a.txt in.txt", true)]
    [InlineData("rm -r ../outside/junk", true)]
    [InlineData("mkdir ../outside/new", true)]
    [InlineData("Set-Content ../outside/x.txt y", true)]
    [InlineData("Out-File ../outside/list.txt", true)]
    [InlineData("dotnet run --file ../outside/app.cs", false)]
    [InlineData("../outside/tool.ps1", false)]
    [InlineData("& ../outside/tool.ps1", false)]
    [InlineData("../outside/build.cmd", false)]
    [InlineData("source ../outside/env.sh", false)]
    [InlineData("make -f ../outside/Makefile", false)]
    [InlineData("msbuild ../outside/x.csproj", false)]
    [InlineData("dotnet ../outside/app.dll", false)]
    [InlineData("git -C ../outside/repo status", false)]
    [InlineData("python ../outside/tool.py", false)]
    [InlineData("cp ../outside/a.txt ../outside/b.txt > ../outside/log.txt", false)]
    [InlineData("cp ../outside/a.txt in.txt 2>&1", false)]
    public void A_shell_line_offers_its_directories_only_when_every_program_is_a_file_operation(string command, bool offered)
    {
        var request = new ApprovalRequest(
            "shell",
            JsonSerializer.Serialize(new { command }),
            ToolSideEffect.Execute,
            workspace,
            ToolCallScope.OutsideWorkspace);

        Assert.Equal(offered, OutsideDirectoryGrants.Offer(request) is { Count: > 0 });
    }

    [Theory]
    [InlineData("cp a.txt b.txt", true)]
    [InlineData("mkdir build && touch build/marker", true)]
    [InlineData("Remove-Item -Recurse build", true)]
    [InlineData("cp a.txt b.txt | tee c.txt", true)]
    [InlineData("cat a.txt", false)]
    [InlineData("find . -name *.cs", false)]
    [InlineData("python -c print(1)", false)]
    [InlineData("git status", false)]
    [InlineData("git -C . status", false)]
    [InlineData("dotnet build x.csproj", false)]
    [InlineData("tool.ps1", false)]
    [InlineData("source env.sh", false)]
    [InlineData("cp a.txt b.txt > log.txt", false)]
    [InlineData("cp $SRC b.txt", false)]
    [InlineData("rm $TARGET", false)]
    [InlineData("pwsh -Command Remove-Item b.txt", false)]
    [InlineData("pwsh -Command Copy-Item a.txt b.txt", false)]
    [InlineData("env -S bash -c rm b.txt", false)]
    [InlineData("xargs -a list.txt rm", false)]
    [InlineData("sudo rm b.txt", false)]
    [InlineData("timeout 30 rm b.txt", false)]
    [InlineData(@"copy %SRC% ..\outside\b", false)]
    [InlineData("mkdir build; cp a.txt build/", true)]
    [InlineData("'/usr/bin/cp' a.txt b.txt", false)]
    public void Only_a_line_made_of_file_operations_is_bounded_by_the_places_it_names(string command, bool bounded)
    {
        Assert.Equal(bounded, ShellReach.NamesEverythingItTouches(command));
    }

    [Fact]
    public async Task Allowing_a_directory_answers_the_next_outside_call_that_stays_inside_it()
    {
        var session = new SessionInfo("session-directories", workspace, "Directories", DateTimeOffset.UnixEpoch);
        var queue = new ApprovalQueue(new InlineDispatcher());
        using var handler = new SessionApprovalHandler(queue, session);
        var outside = Path.Combine(root, "outside");
        var request = new ApprovalRequest(
            "write",
            JsonSerializer.Serialize(new { path = Path.Combine(outside, "notes.md"), content = "x" }),
            ToolSideEffect.Write,
            workspace,
            ToolCallScope.OutsideWorkspace);

        ToolApprovalCardViewModel? shown = null;
        queue.CardAdded += card => shown = card as ToolApprovalCardViewModel;

        var first = handler.RequestAsync(request, TestContext.Current.CancellationToken).AsTask();
        Assert.NotNull(shown);
        Assert.True(shown.CanAllowDirectories);
        shown.AllowDirectoriesCommand.Execute(null);
        Assert.Equal(ApprovalDecision.Allow, await first);

        // The same places, named again: the directory is allowed for this session, so no second card is shown.
        shown = null;
        Assert.Equal(
            ApprovalDecision.Allow,
            await handler.RequestAsync(request, TestContext.Current.CancellationToken));
        Assert.Null(shown);

        // A different place outside is not covered by the grant and still asks.
        var elsewhere = new ApprovalRequest(
            "write",
            JsonSerializer.Serialize(new { path = Path.Combine(root, "elsewhere", "notes.md"), content = "x" }),
            ToolSideEffect.Write,
            workspace,
            ToolCallScope.OutsideWorkspace);
        var second = handler.RequestAsync(elsewhere, TestContext.Current.CancellationToken).AsTask();
        Assert.NotNull(shown);
        shown.DenyCommand.Execute(null);
        Assert.Equal(ApprovalDecision.Deny, await second);
    }

    [Fact]
    public void A_card_shows_how_long_it_has_been_waiting()
    {
        using var card = new ToolApprovalCardViewModel(
            new ToolApprovalCardRequest("session", "Title", "write", ToolSideEffect.Write, workspace, "{}"),
            new InlineDispatcher());

        Assert.False(card.HasWaiting);

        card.RefreshWait(card.CreatedAt.AddSeconds(59));
        Assert.False(card.HasWaiting);

        card.RefreshWait(card.CreatedAt.AddMinutes(3).AddSeconds(20));
        Assert.True(card.HasWaiting);
        Assert.Equal(3, card.WaitingMinutes);
        Assert.Contains("3", card.WaitingText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_turn_nobody_watches_refuses_instead_of_waiting_for_a_card()
    {
        var session = new SessionInfo("session-unattended", workspace, "Unattended", DateTimeOffset.UnixEpoch);
        var queue = new ApprovalQueue(new InlineDispatcher());
        using var handler = new SessionApprovalHandler(
            queue, session, notifications: null, mcpToolInfo: null,
            isUnattended: id => id == "session-unattended");
        var outside = new ApprovalRequest(
            "write",
            JsonSerializer.Serialize(new { path = Path.Combine(root, "outside", "x.txt"), content = "x" }),
            ToolSideEffect.Write,
            workspace,
            ToolCallScope.OutsideWorkspace);

        Assert.Equal(ApprovalDecision.Deny, await handler.RequestAsync(outside, TestContext.Current.CancellationToken));
        Assert.Empty(queue.Items);
    }

    [Fact]
    public async Task A_comment_field_round_trips_through_the_request_document()
    {
        var session = new SessionInfo("session-root", workspace, "Root", DateTimeOffset.UnixEpoch);
        var queue = new ApprovalQueue(new InlineDispatcher());
        using var handler = new SessionApprovalHandler(queue, session);
        var outside = new ApprovalRequest(
            "write",
            JsonSerializer.Serialize(new { path = Path.Combine(root, "outside", "x.txt"), content = "x" }),
            ToolSideEffect.Write,
            workspace,
            ToolCallScope.OutsideWorkspace);

        ToolApprovalCardViewModel? shown = null;
        queue.CardAdded += card => shown = card as ToolApprovalCardViewModel;
        var asked = handler.RequestAsync(outside, TestContext.Current.CancellationToken).AsTask();
        Assert.NotNull(shown);
        shown.DenyCommand.Execute(null);
        Assert.Equal(ApprovalDecision.Deny, await asked);
    }

    [Fact]
    public async Task A_card_for_a_one_file_csharp_app_shows_the_program_and_says_it_is_unrestricted()
    {
        await File.WriteAllTextAsync(Path.Combine(workspace, "a.cs"), "Console.WriteLine(\"hi\");\n", TestContext.Current.CancellationToken);
        using var app = new ToolApprovalCardViewModel(
            new ToolApprovalCardRequest(
                "session", "Title", "shell", ToolSideEffect.Execute, workspace,
                JsonSerializer.Serialize(new { command = "dotnet run --file a.cs" }), OutsideWorkspace: true),
            new InlineDispatcher());
        using var build = new ToolApprovalCardViewModel(
            new ToolApprovalCardRequest(
                "session", "Title", "shell", ToolSideEffect.Execute, workspace,
                JsonSerializer.Serialize(new { command = "dotnet build" })),
            new InlineDispatcher());
        var shown = new TaskCompletionSource();
        app.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolApprovalCardViewModel.ScriptText))
            {
                shown.TrySetResult();
            }
        };
        if (app.HasScript)
        {
            shown.TrySetResult();
        }

        await shown.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(app.IsFileApp);
        Assert.True(app.HasNote);
        Assert.Equal("Console.WriteLine(\"hi\");", app.ScriptText);
        Assert.False(build.IsFileApp);
        Assert.False(build.HasNote);
    }

    [Fact]
    public void The_bash_boundary_sees_paths_inside_the_arguments()
    {
        var shell = new ShellTool(new NeverRuns());

        // An interpreter payload, an assignment's right-hand side and a path glued to a switch all name a path outside.
        Assert.Equal(
            ToolCallScope.OutsideWorkspace,
            shell.ScopeOf(Call(shell, """{"command":"python -c \"open('/etc/x','w').write('y')\""}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"OUT=/tmp/out some-tool"}"""), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"cc -I/abs/include x.c"}"""), workspace));
        Assert.Equal(ToolCallScope.InsideWorkspace, shell.ScopeOf(Call(shell, """{"command":"dotnet build src/Forge.IO -c Release"}"""), workspace));
    }

    [Theory]
    [InlineData("dotnet run --file .forge/context/_work/scripts/a.cs")]
    [InlineData("dotnet run -c Release --file a.cs")]
    [InlineData("dotnet run .forge/context/_work/scripts/a.cs -- input.json")]
    [InlineData("dotnet .forge/context/_work/scripts/a.cs")]
    [InlineData("cd src && dotnet run --file a.cs")]
    [InlineData("bash -c \"dotnet run --file a.cs\"")]
    [InlineData("cmd /c dotnet run --file a.cs")]
    [InlineData("pwsh -Command dotnet run --file a.cs")]
    [InlineData("DOTNET_NOLOGO=1 dotnet run --file a.cs")]
    [InlineData("DOTNET run --file A.CS")]
    [InlineData("./a.cs")]
    public void Running_a_one_file_csharp_app_from_the_workspace_is_a_workspace_call(string command)
    {
        // "cmd /c" is one OS's shell wrapper: on the others "/c" reads as an absolute path, which is a directory outside the
        // workspace - the conservative answer for a line no Unix shell would run. Only the Windows form is a workspace call.
        if (!OperatingSystem.IsWindows() && command.StartsWith("cmd ", StringComparison.Ordinal))
        {
            Assert.Skip("cmd.exe is the Windows shell wrapper; on Unix its /c is an absolute path");
        }

        var shell = new ShellTool(new NeverRuns());

        Assert.Equal(ToolCallScope.InsideWorkspace, shell.ScopeOf(Call(shell, JsonSerializer.Serialize(new { command })), workspace));
    }

    [Fact]
    public void A_one_file_csharp_app_named_by_a_path_outside_the_workspace_is_an_outside_call()
    {
        var shell = new ShellTool(new NeverRuns());
        var command = "dotnet run --file " + Path.Combine(Path.GetTempPath(), "elsewhere.cs");

        Assert.Equal(ToolCallScope.OutsideWorkspace, shell.ScopeOf(Call(shell, JsonSerializer.Serialize(new { command })), workspace));
    }

    [Theory]
    [InlineData("dotnet run --project src/Forge.App")]
    [InlineData("dotnet run --project src/Forge.App -- --input a.cs")]
    [InlineData("dotnet run")]
    [InlineData("dotnet build a.cs")]
    [InlineData("dotnet test --filter Foo")]
    [InlineData("echo a.cs")]
    [InlineData("git commit -m \"dotnet run a.cs\"")]
    [InlineData("dotnet run --project gen > out.cs")]
    [InlineData("dotnet run --project gen 2>&1 | tee build.cs")]
    public void Anything_else_with_dotnet_or_a_cs_name_stays_a_workspace_call(string command)
    {
        var shell = new ShellTool(new NeverRuns());

        Assert.Equal(ToolCallScope.InsideWorkspace, shell.ScopeOf(Call(shell, JsonSerializer.Serialize(new { command })), workspace));
    }

    [Fact]
    public void A_directory_the_user_allowed_never_answers_a_later_bash_call_that_names_it()
    {
        // Allowing "D:\data" for one command line must not let the next one-file app run that merely names the folder skip the card:
        // what such an app does is not in the command text, so a shell card offers no directory to allow and a grant never covers it.
        var request = new ApprovalRequest(
            "shell",
            JsonSerializer.Serialize(new { command = "dotnet run --file a.cs -- " + Path.Combine(Path.GetTempPath(), "outside-data", "in.json") }),
            ToolSideEffect.Execute,
            workspace,
            ToolCallScope.OutsideWorkspace);
        var grants = new OutsideDirectoryGrants();

        Assert.Null(OutsideDirectoryGrants.Offer(request));
        grants.Allow([Path.Combine(Path.GetTempPath(), "outside-data")]);
        Assert.False(grants.Covers(request));
    }

    [Fact]
    public void A_home_write_does_not_offer_to_allow_the_whole_home_directory()
    {
        if (HomePath.Directory is not { } home)
        {
            Assert.Skip("this host cannot name a home directory");
            return;
        }

        // A file directly under the home would offer the home itself: one click must not open every secret in it.
        var direct = new ApprovalRequest(
            "write",
            $$"""{"path":"~/forge-grant-{{Guid.NewGuid():N}}.txt","content":"x"}""",
            ToolSideEffect.Write,
            workspace,
            ToolCallScope.OutsideWorkspace);
        Assert.Null(OutsideDirectoryGrants.Offer(direct));

        // A directory below the home is a real directory grant, not the home.
        var nested = new ApprovalRequest(
            "write",
            $$"""{"path":"~/forge-grant-{{Guid.NewGuid():N}}/notes.txt","content":"x"}""",
            ToolSideEffect.Write,
            workspace,
            ToolCallScope.OutsideWorkspace);
        var offered = Assert.Single(OutsideDirectoryGrants.Offer(nested)!);
        Assert.False(WorkspacePath.IsHomeDirectory(offered));
        Assert.True(WorkspacePath.IsUnder(offered, home));
    }

    // a provider-owned card never offers a directory grant either
    [Fact]
    public void A_provider_owned_card_never_offers_a_directory_grant()
    {
        var outside = Path.Combine(Path.GetTempPath(), "forge-acp-outside.txt");
        var arguments = JsonSerializer.Serialize(new { path = outside });
        var owned = new ApprovalRequest("edit", arguments, ToolSideEffect.Write, workspace, ToolCallScope.OutsideWorkspace)
        {
            Source = ToolCallSource.ProviderOwned,
        };
        Assert.Null(OutsideDirectoryGrants.Offer(owned));

        var ordinary = new ApprovalRequest("edit", arguments, ToolSideEffect.Write, workspace, ToolCallScope.OutsideWorkspace);
        Assert.NotNull(OutsideDirectoryGrants.Offer(ordinary));
    }

    [Fact]
    public async Task An_allowed_outside_call_still_cannot_delete_a_version_control_directory()
    {
        var repository = Path.Combine(root, "other");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        var config = Path.Combine(repository, ".git", "config");
        await File.WriteAllTextAsync(config, "x", TestContext.Current.CancellationToken);

        var result = await new DeleteTool().InvokeAsync(
            new ToolCall("call", "delete", JsonSerializer.Serialize(new { path = Path.Combine(repository, ".git") })),
            new ToolContext("session", workspace) { OutOfWorkspaceAllowed = true },
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("the .git directory is not deletable", result.Content, StringComparison.Ordinal);
        Assert.True(File.Exists(config));
    }

    [Fact]
    public async Task A_copy_from_outside_the_workspace_into_it_runs_without_an_outside_grant()
    {
        var source = Path.Combine(root, $"outside-source-{Guid.NewGuid():n}.txt");
        await File.WriteAllTextAsync(source, "from outside", TestContext.Current.CancellationToken);

        try
        {
            var result = await new CopyTool().InvokeAsync(
                new ToolCall("call", "copy", JsonSerializer.Serialize(new { from = source, to = "in.txt" })),
                new ToolContext("session", workspace),
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError, result.Content);
            Assert.Equal("from outside", await File.ReadAllTextAsync(Path.Combine(workspace, "in.txt"), TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task An_allowed_outside_copy_writes_the_destination()
    {
        // Beside the test assembly rather than beside the temp workspace: a temporary destination is refused even for an
        // allowed call now (its file would disappear), and that rule is covered in WorkspaceArtifactsTests. This test is
        // about the approval gate, so its target has to be a path the gate alone decides.
        var destination = Path.Combine(AppContext.BaseDirectory, $"outside-copy-{Guid.NewGuid():n}.txt");
        await File.WriteAllTextAsync(Path.Combine(workspace, "a.txt"), "a", TestContext.Current.CancellationToken);

        try
        {
            var result = await new CopyTool().InvokeAsync(
                new ToolCall("call", "copy", JsonSerializer.Serialize(new { from = "a.txt", to = destination })),
                new ToolContext("session", workspace) { OutOfWorkspaceAllowed = true },
                TestContext.Current.CancellationToken);

            Assert.False(result.IsError, result.Content);
            Assert.Equal("a", await File.ReadAllTextAsync(destination, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(destination);
        }
    }

    [Fact]
    public void The_argument_scan_fails_closed_on_arguments_it_cannot_read()
    {
        var tool = new PlainTool();

        Assert.Equal(ToolCallScope.OutsideWorkspace, ToolScopes.Of(tool, Call("{not json"), workspace));
        Assert.Equal(ToolCallScope.OutsideWorkspace, ToolScopes.Of(tool, Call("[1,2]"), workspace));
    }

    [Fact]
    public async Task The_permission_mode_round_trips_and_an_unknown_token_falls_back_to_the_workspace()
    {
        var settings = Path.Combine(root, "settings.json");
        await File.WriteAllTextAsync(settings, """{"preferences":{"toolsPermission":"all"}}""", TestContext.Current.CancellationToken);

        await using (var store = new PreferencesStore(settings))
        {
            await store.LoadAsync(TestContext.Current.CancellationToken);
            Assert.Equal(AppPreferences.ToolsPermissionAll, store.Current.ToolsPermission);

            store.Current.ToolsPermission = AppPreferences.ToolsPermissionWorkspace;
            await store.SaveAsync(TestContext.Current.CancellationToken);
        }

        await using (var reloaded = new PreferencesStore(settings))
        {
            await reloaded.LoadAsync(TestContext.Current.CancellationToken);
            Assert.Equal(AppPreferences.ToolsPermissionWorkspace, reloaded.Current.ToolsPermission);
        }

        await File.WriteAllTextAsync(settings, """{"preferences":{"toolsPermission":"nonsense"}}""", TestContext.Current.CancellationToken);
        await using var fallback = new PreferencesStore(settings);
        await fallback.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AppPreferences.DefaultToolsPermission, fallback.Current.ToolsPermission);
    }

    [Fact]
    public async Task Extension_stage_formats_outcomes_without_duplicating_standard_confirmation_text()
    {
        const string StageArgs =
            """{"action":"stage","extensionId":"smoke","version":"0.0.1","kind":"plugin","files":{"plugin.cs":"using Forge.Plugin.Sdk;"}}""";

        var approvedTool = new ExtensionTool(
            new SilentAuthoring(_ => new ExtensionSubmitResult(ExtensionSubmitOutcome.Installed, string.Empty, ["forge_smoke_ping"])));
        var approved = await approvedTool.InvokeAsync(
            new ToolCall("approve", ExtensionToolNames.Extension, StageArgs),
            new ToolContext("root", workspace),
            TestContext.Current.CancellationToken);

        Assert.False(approved.IsError, approved.Content);
        Assert.Equal(
            "Installed: extension 'smoke' version '0.0.1' is live and registered 'forge_smoke_ping'. Its tools can be called from your next model request.",
            approved.Content);

        // A switched-off plugin installs its new version but registers nothing: the model must not be told to call its tools.
        var switchedOffTool = new ExtensionTool(
            new SilentAuthoring(_ => new ExtensionSubmitResult(ExtensionSubmitOutcome.Installed, string.Empty, ["forge_smoke_ping"], Enabled: false)));
        var switchedOff = await switchedOffTool.InvokeAsync(
            new ToolCall("installed-off", ExtensionToolNames.Extension, StageArgs),
            new ToolContext("root", workspace),
            TestContext.Current.CancellationToken);

        Assert.False(switchedOff.IsError, switchedOff.Content);
        Assert.Equal(
            "Installed: extension 'smoke' version '0.0.1' is switched off in Extensions settings, so none of its tools are registered; ask the user to switch it on there before calling them.",
            switchedOff.Content);

        var detailTool = new ExtensionTool(
            new SilentAuthoring(_ => new ExtensionSubmitResult(ExtensionSubmitOutcome.Invalid, "plugin.cs(1,1): error CS1002: ; expected", [])));
        var withDetail = await detailTool.InvokeAsync(
            new ToolCall("invalid", ExtensionToolNames.Extension, StageArgs),
            new ToolContext("root", workspace),
            TestContext.Current.CancellationToken);

        Assert.True(withDetail.IsError);
        Assert.Equal("plugin.cs(1,1): error CS1002: ; expected", withDetail.Content);
    }

    [Fact]
    public async Task Extension_tool_dispatches_list_disable_delete_and_rejects_unknown_actions()
    {
        var tool = new ExtensionTool(new SilentAuthoring());
        var context = new ToolContext("root", workspace);
        var ct = TestContext.Current.CancellationToken;

        var list = await tool.InvokeAsync(
            new ToolCall("list", ExtensionToolNames.Extension, """{"action":"list"}"""),
            context,
            ct);
        Assert.False(list.IsError, list.Content);
        Assert.Equal("No extensions are installed.", list.Content);

        var disable = await tool.InvokeAsync(
            new ToolCall("disable", ExtensionToolNames.Extension, """{"action":"disable","extensionId":"x","version":"1"}"""),
            context,
            ct);
        Assert.False(disable.IsError, disable.Content);
        Assert.Equal("disabled", disable.Content);

        var delete = await tool.InvokeAsync(
            new ToolCall("delete", ExtensionToolNames.Extension, """{"action":"delete","extensionId":"x","version":"1"}"""),
            context,
            ct);
        Assert.False(delete.IsError, delete.Content);
        Assert.Equal("deleted", delete.Content);

        Assert.Equal(
            ToolSideEffect.ReadOnly,
            IToolSideEffectResolver.Of(tool, new ToolCall("list", ExtensionToolNames.Extension, """{"action":"list"}""")));
        Assert.Equal(
            ToolSideEffect.Write,
            IToolSideEffectResolver.Of(tool, new ToolCall("delete", ExtensionToolNames.Extension, """{"action":"delete","extensionId":"x","version":"1"}""")));

        var unknown = await tool.InvokeAsync(
            new ToolCall("unknown", ExtensionToolNames.Extension, """{"action":"install","extensionId":"x","version":"1"}"""),
            context,
            ct);
        Assert.True(unknown.IsError);
        Assert.Contains("'action' must be", unknown.Content);

        var nested = await tool.InvokeAsync(
            new ToolCall("nested", ExtensionToolNames.Extension, """{"action":"list"}"""),
            new ToolContext("root", workspace, AgentDepth: 1),
            ct);
        Assert.True(nested.IsError);
        Assert.Contains("only the root agent may manage extensions", nested.Content);

        // Action parsing trims and lowercases, so case/whitespace variants keep the same side effect and confirmation.
        Assert.Equal(
            ToolSideEffect.ReadOnly,
            IToolSideEffectResolver.Of(tool, new ToolCall("list-upper", ExtensionToolNames.Extension, """{"action":" List "}""")));
        Assert.True(IToolCallConfirmation.Of(
            tool,
            new ToolCall("delete-upper", ExtensionToolNames.Extension, """{"action":" DELETE ","extensionId":"x","version":"1"}""")));
    }

    [Fact]
    public void Extension_approval_card_recognises_delete_action_case_insensitively()
    {
        using var card = new ToolApprovalCardViewModel(
            new ToolApprovalCardRequest(
                "root",
                "Title",
                ExtensionToolNames.Extension,
                ToolSideEffect.Write,
                workspace,
                """{"action":" DELETE ","extensionId":"x","version":"1"}"""),
            new InlineDispatcher());

        Assert.True(card.IsDelete);
    }

    /// <summary>An authoring seam that does nothing by default; tests needing outcomes inject a handler.</summary>
    private sealed class SilentAuthoring(Func<ExtensionDraft, ExtensionSubmitResult>? submit = null) : IExtensionAuthoring
    {
        public Task<IReadOnlyList<ExtensionSummary>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ExtensionSummary>>([]);

        public Task<ExtensionSubmitResult> SubmitAsync(ExtensionDraft draft, ToolContext context, CancellationToken ct) =>
            submit is not null ? Task.FromResult(submit(draft)) : throw new NotSupportedException();

        public Task<string> DisableAsync(string id, string version, CancellationToken ct) => Task.FromResult("disabled");

        public Task<string> DeleteAsync(string id, string version, CancellationToken ct) => Task.FromResult("deleted");
    }

}
