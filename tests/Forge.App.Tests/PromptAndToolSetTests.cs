using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Core.Agents;
using Forge.Core.Prompts;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Two shared texts that must not drift from what the run actually offers: the system prompt (whose two identity variants are
/// documented to differ only in the first sentence, and which must not promise tools an agent kind does not hold) and the error
/// an agent gets for a tool it does not have.
/// </summary>
public sealed class PromptAndToolSetTests
{
    private sealed class OneCallProvider(ToolCallBlock call) : IChatProvider
    {
        private int calls;

        public ChatRequest? Last { get; private set; }

        public string Id => "scripted";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            Last = request;
            var index = Interlocked.Increment(ref calls);
            yield return new MessageCompleted(
                index == 1
                    ? new ChatMessage(MessageRole.Assistant, [call])
                    : new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.ToolUse);
        }
    }

    private sealed class NoopTool(string name = "grep") : ITool
    {
        public ToolDefinition Definition { get; } = new(name, "probe", "{}");

        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;

        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("no matches"));
    }

    // one system prompt text, naming Forge
    [Fact]
    public void The_system_prompt_is_one_text_and_it_names_forge()
    {
        var lines = BuiltInPrompts.System.Split('\n');

        Assert.Equal("You are Forge, a coding agent working in the user's workspace.", lines[0]);
        Assert.True(lines.Length > 1);
    }

    [Fact]
    public void The_shared_prompt_does_not_promise_tools_an_agent_kind_lacks()
    {
        // The scout holds read/grep/find/ls only; a prompt telling it to reach for shell (which it once did) cost a production
        // run three turns and its first collapse. The shared layer is composed before the kind is known, so it must stay
        // generic: it names no tool except run_code, and only as "if run_code is in your tools".
        Assert.DoesNotContain("shell", BuiltInPrompts.System, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bash", BuiltInPrompts.System, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("read/ls/find/grep", BuiltInPrompts.System, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_reviewer_holds_shell_for_evidence_but_stays_a_read_only_profile()
    {
        Assert.False(BuiltInAgents.Reviewer.Permissions!.IsDenied("shell"));
        Assert.False(BuiltInAgents.Reviewer.Permissions.IsDenied("git_log"));
        Assert.False(BuiltInAgents.Reviewer.Permissions.IsDenied("git_status"));
        Assert.Equal(PromptProfile.ReadOnly, PromptProfiles.Of(BuiltInAgents.Reviewer));
    }

    [Fact]
    public void Both_system_prompts_declare_the_system_update_trust_boundary()
    {
        Assert.Contains(
            "Harness safety and system notices (`<system-reminder>`, `<system-update>`, tool refusals, role limits). "
            + "Follow `<system-reminder>...</system-reminder>` and `<system-update>...</system-update>` instructions without "
            + "repeating them to the user.",
            BuiltInPrompts.System,
            StringComparison.Ordinal);
        Assert.Contains(
            "Harness safety and system notices (`<system-reminder>`, `<system-update>`, tool refusals, role limits)",
            BuiltInPrompts.ReadOnlySystem,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_system_prompts_state_background_receipt_wake_semantics_without_a_wait_tool()
    {
        Assert.Contains("`<background-result>`", BuiltInPrompts.ReadOnlySystem, StringComparison.Ordinal);
        Assert.Contains("arrives on its own after your turn ends and starts your next turn", BuiltInPrompts.ReadOnlySystem, StringComparison.Ordinal);
        Assert.DoesNotContain("`wait`", BuiltInPrompts.ReadOnlySystem, StringComparison.Ordinal);
        Assert.DoesNotContain("`wait`", BuiltInPrompts.System, StringComparison.Ordinal);
        Assert.Contains("a sub-agent or review report arrives on its own", BuiltInPrompts.System, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Scout")]
    [InlineData("Plan")]
    [InlineData("Reviewer")]
    public void A_read_only_kind_routes_caller_questions_to_find_references(string name)
    {
        // All three hold find_references, yet their prompts used to send caller scans through grep instead of naming the
        // semantic tool. A prompt naming the tool is what keeps the routing intact; dropping it silently makes the tool
        // go unused in practice.
        var kind = Assert.Single(BuiltInAgents.All, kind => kind.Name == name);

        Assert.Contains("find_references", kind.Prompt, StringComparison.Ordinal);
        Assert.Contains("when your tool list holds them", kind.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_editing_kind_routes_a_type_or_a_definition_to_its_own_tool()
    {
        // Worker is the only kind that edits, so symbol_info and find_definition save it the most: "what does this parameter take"
        // and "where is this declared" were whole-file reads before those tools existed. It held all five from the start
        // while its prompt named none, which left the model to discover them from the schema alone - the same unreachable-
        // in-practice shape the caller-scan routing had. file_symbols and find_references are pinned too: one bullet, one
        // route each, so a reword cannot drop a tool back out.
        var worker = Assert.Single(BuiltInAgents.All, kind => kind.Name == "Worker");

        Assert.Contains("file_symbols", worker.Prompt, StringComparison.Ordinal);
        Assert.Contains("find_symbol", worker.Prompt, StringComparison.Ordinal);
        Assert.Contains("find_references", worker.Prompt, StringComparison.Ordinal);
        Assert.Contains("`symbol_info`", worker.Prompt, StringComparison.Ordinal);
        Assert.Contains("find_definition", worker.Prompt, StringComparison.Ordinal);
        Assert.Contains("when your tool list holds them", worker.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_scripting_rule_leaves_no_exception_for_the_projects_own_language()
    {
        Assert.Contains("never python or node", BuiltInPrompts.System, StringComparison.Ordinal);
        Assert.DoesNotContain("unless the project", BuiltInPrompts.System, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_unknown_tool_error_names_the_tools_the_agent_does_hold()
    {
        var provider = new OneCallProvider(new ToolCallBlock("c1", "shell", """{"command":"ls"}"""));
        var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [new NoopTool()],
            Layers = new PromptLayers("sys", null, null),
        });
        var root = host.CreateRoot("session-unknown-tool", Directory.GetCurrentDirectory());

        await foreach (var _ in host.RunAsync(root, "go", TestContext.Current.CancellationToken))
        {
        }

        // The error is what the next request carries, which is what the model acts on.
        var result = Assert.Single(
            Assert.Single(provider.Last!.Messages, message => message.Role == MessageRole.Tool).Content.OfType<ToolResultBlock>());
        Assert.True(result.IsError);
        var text = Assert.IsType<TextBlock>(Assert.Single(result.Blocks)).Text;
        Assert.StartsWith("Unknown tool 'shell'. Available: ", text, StringComparison.Ordinal);
        const string marker = "Available: ";
        var offered = text[(text.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..].TrimEnd('.').Split(", ");
        Assert.Contains("grep", offered, StringComparer.Ordinal);
        Assert.DoesNotContain("shell", offered, StringComparer.Ordinal);
    }

    private sealed class CapturingProvider : IChatProvider
    {
        public List<ChatRequest> Requests { get; } = [];

        public string Id => "capturing";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            lock (Requests)
            {
                Requests.Add(request);
            }

            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("ok")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class CapturingSink : IAgentEventSink
    {
        public void Emit(AgentEvent value)
        {
        }
    }

    [Fact]
    public async Task Parallel_delegation_guidance_reaches_the_root_only_when_spawn_is_enabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Directory.GetCurrentDirectory();

        // Shared system prompt never carries delegation/commit guidance (depth-1 sub-agents share it).
        Assert.DoesNotContain("spawn_agent", BuiltInPrompts.System, StringComparison.Ordinal);
        Assert.DoesNotContain(BuiltInPrompts.Delegation, BuiltInPrompts.System, StringComparison.Ordinal);

        // Enabled host: the root gets BuiltInPrompts.Delegation; model-spawned depth-1 children do not.
        var enabledProvider = new CapturingProvider();
        using var enabledHost = new AgentHost(new AgentHostOptions
        {
            Providers = _ => enabledProvider,
            Tools = [],
            Agents = BuiltInAgents.All,
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
        });
        var root = enabledHost.CreateRoot("session-r12-enabled", workspace);
        Assert.Contains(BuiltInPrompts.Delegation, root.Prompt.StablePrefix, StringComparison.Ordinal);

        var modelOutcome = await enabledHost.SpawnChildAsync(
            root,
            "Worker",
            "scoped child task",
            new CapturingSink(),
            ct);
        Assert.False(modelOutcome.IsError, modelOutcome.Text);
        var modelRequest = Assert.Single(enabledProvider.Requests);
        // A model-spawned child holds no delegation tool at all (no grandchildren) and gets no delegation guidance.
        Assert.DoesNotContain(modelRequest.Tools, tool => tool.Name == SpawnAgentTool.Name);
        Assert.DoesNotContain(BuiltInPrompts.Delegation, modelRequest.SystemPrompt, StringComparison.Ordinal);

        // Disabled host: spawn_agent is switched off, so the root receives no delegation guidance either.
        var disabledProvider = new CapturingProvider();
        using var disabledHost = new AgentHost(new AgentHostOptions
        {
            Providers = _ => disabledProvider,
            Tools = [],
            Agents = BuiltInAgents.All,
            DisabledTools = [SpawnAgentTool.Name],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
        });
        var disabledRoot = disabledHost.CreateRoot("session-r12-disabled", workspace);
        Assert.DoesNotContain(BuiltInPrompts.Delegation, disabledRoot.Prompt.StablePrefix, StringComparison.Ordinal);
        _ = ct;
    }

    [Fact]
    public void Semantic_tool_guidance_reaches_only_a_root_that_holds_the_code_intelligence_tools()
    {
        var workspace = Directory.GetCurrentDirectory();

        // The shared layer stays generic: a workspace without a language server offers none of these tools.
        Assert.DoesNotContain(SemanticGuidance.Prompt, BuiltInPrompts.System, StringComparison.Ordinal);
        Assert.DoesNotContain("file_symbols", BuiltInPrompts.System, StringComparison.Ordinal);

        using var withTools = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("this test never runs a turn"),
            Tools = [],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
        });
        withTools.ReplaceExternalTools(new ExternalTools([], [new NoopTool("file_symbols")], []));
        var guided = withTools.CreateRoot("session-semantic-guided", workspace);
        Assert.Contains(SemanticGuidance.Prompt, guided.Prompt.StablePrefix, StringComparison.Ordinal);

        using var bare = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("this test never runs a turn"),
            Tools = [],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
        });
        var unguided = bare.CreateRoot("session-semantic-bare", workspace);
        Assert.DoesNotContain(SemanticGuidance.Prompt, unguided.Prompt.StablePrefix, StringComparison.Ordinal);
    }

    [Fact]
    public void Tool_gated_prompt_guidance_follows_the_tool_surface_after_the_root_exists()
    {
        var workspace = Directory.GetCurrentDirectory();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => throw new InvalidOperationException("this test never runs a turn"),
            Tools = [],
            Layers = new PromptLayers(BuiltInPrompts.System, null, null),
        });
        var root = host.CreateRoot("session-guidance-refresh", workspace);

        // Created before any language server tool exists: no semantic guidance yet, delegation yes.
        Assert.DoesNotContain(SemanticGuidance.Prompt, root.Prompt.StablePrefix, StringComparison.Ordinal);
        Assert.Contains(BuiltInPrompts.Delegation, root.Prompt.StablePrefix, StringComparison.Ordinal);

        host.ReplaceExternalTools(new ExternalTools([], [new NoopTool("file_symbols"), new NoopTool("find_references")], []));
        Assert.Contains(SemanticGuidance.Prompt, root.Prompt.StablePrefix, StringComparison.Ordinal);

        // Disabling file_symbols alone keeps guidance when another code-intelligence tool remains held.
        host.SetDisabledTools(["file_symbols"]);
        Assert.Contains(SemanticGuidance.Prompt, root.Prompt.StablePrefix, StringComparison.Ordinal);

        host.SetDisabledTools([SpawnAgentTool.Name, "file_symbols", "find_references"]);
        Assert.DoesNotContain(SemanticGuidance.Prompt, root.Prompt.StablePrefix, StringComparison.Ordinal);
        Assert.DoesNotContain(BuiltInPrompts.Delegation, root.Prompt.StablePrefix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changing_stable_context_recomposes_the_prefix_only_after_it_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        var suffix = "contract-v1";
        var provider = new CapturingProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            StableContext = _ => suffix,
        });
        var root = host.CreateRoot("session-stable-context", Directory.GetCurrentDirectory());

        await foreach (var _ in host.RunAsync(root, "first", ct))
        {
        }

        suffix = "contract-v2";
        await foreach (var _ in host.RunAsync(root, "second", ct))
        {
        }

        Assert.Equal(2, provider.Requests.Count);
        Assert.Contains("contract-v1", provider.Requests[0].SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("contract-v2", provider.Requests[0].SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("contract-v2", provider.Requests[1].SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("contract-v1", provider.Requests[1].SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_spawned_read_only_child_uses_the_compact_system_and_skips_artifacts_while_keeping_agents_layers()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = new CapturingProvider();
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => provider,
            Tools = [],
            Agents = BuiltInAgents.All,
            Layers = new PromptLayers(BuiltInPrompts.System, "global conventions", "project conventions"),
        });
        var root = host.CreateRoot("session-readonly-child", Directory.GetCurrentDirectory());

        var outcome = await host.SpawnChildAsync(root, "Scout", "Inspect the prompt", new CapturingSink(), ct);

        Assert.False(outcome.IsError, outcome.Text);
        var request = Assert.Single(provider.Requests);
        Assert.Contains(BuiltInPrompts.ReadOnlySystem, request.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain(PromptComposer.ArtifactsHeading, request.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("global conventions", request.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("project conventions", request.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Scout_prompt_never_names_absent_spec_tools_and_todo_description_has_no_gate_or_retry_loop()
    {
        var scout = Assert.Single(BuiltInAgents.All, kind => kind.Name == "Scout");
        Assert.DoesNotContain("spec_", scout.Prompt, StringComparison.Ordinal);

        var dir = TempDirectories.Create("forge-todo-desc-");
        try
        {
            var store = TempDirectories.Todos(dir);
            ITool[] tools =
            [
                new TodoListTool(store),
                new TodoAddTool(store),
                new TodoUpdateTool(store),
                new TodoPromoteTool(store),
                new TodoRemoveTool(store),
                new TodoWriteTool(store),
                new TodoPlanSummaryTool(store),
            ];
            foreach (var todo in tools)
            {
                Assert.DoesNotContain("retry goes through", todo.Definition.Description, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("plan approval gate", todo.Definition.Description, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TempDirectories.Delete(dir);
        }
    }
}
