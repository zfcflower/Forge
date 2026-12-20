using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Verification;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The ACP provider end to end over a scripted in-memory peer: the agent loop drives an <see cref="AcpProvider"/>, gets the
/// agent's segments, executes its tool calls through the bridge, asks the approval policy through the one bound delegate and
/// sees the prompt's own end as the turn's end.
/// </summary>
public sealed class AcpProviderLoopTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-acp-loop-");

    public void Dispose() => TempDirectories.Delete(directory);

    private static async Task<(List<AgentEvent> Events, List<StoredMessage> Messages)> RunTurnAsync(
        SqliteSessionStore store,
        string sessionId,
        FakeAcpAgent agent,
        IApprovalHandler? approvals = null,
        IWorkingTreeChanges? workingTree = null,
        IToolGuard? toolGuard = null)
    {
        var channel = new AcpChannel(
            new AcpSessionOptions
            {
                Command = "fake-agent",
                ClientVersion = "test",
                SessionId = sessionId,
                ProviderId = "acp-test",
                WorkingDirectory = Path.GetDirectoryName(store.DatabasePath)!,
            },
            store,
            transcriptSummary: null,
            connect: (onMessage, ct) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, ct));
        await using var _ = channel;
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new AcpProvider("acp-test", channel),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            ApprovalHandler = approvals,
            WorkingTree = workingTree,
            ToolGuard = toolGuard,
        });
        var root = host.CreateRoot(
            sessionId,
            Path.GetDirectoryName(store.DatabasePath)!,
            new AgentDefinition("Root", "Main coding agent.", string.Empty, new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: "acp-test")));
        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "change a.txt", TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        var messages = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, null, TestContext.Current.CancellationToken))
        {
            messages.Add(stored);
        }

        return (events, messages);
    }

    [Fact]
    public async Task An_acp_turn_runs_the_agents_tool_through_the_bridge_and_ends_on_the_prompts_own_end()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp", TestContext.Current.CancellationToken);
        var target = Path.Combine(directory, "a.txt");
        await using var agent = new FakeAcpAgent();
        string? permission = null;
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync("working on it");
            await prompt.ToolCallAsync("c1", "edit a.txt", "edit", "pending", locations: new[] { new { path = target } }, args: new { path = target });
            permission = await prompt.AskAsync("c1", "edit a.txt", "edit", locations: new[] { new { path = target } });
            await agent.SendUpdateAsync(
                prompt.SessionId,
                new
                {
                    sessionUpdate = "tool_call_update",
                    toolCallId = "c1",
                    status = "completed",
                    content = new[] { new { type = "content", content = new { type = "text", text = "wrote 3 bytes" } } },
                });
            await prompt.ChunkAsync("done");
            await prompt.FinishAsync();
        };
        var cards = new RecordingApproval(ApprovalDecision.Allow);

        var (events, messages) = await RunTurnAsync(store, row.Id, agent, cards);

        // The workspace action was allowed by the policy without a card; the option answered is the agent's allow_once.
        Assert.Equal("allow", permission);
        Assert.Empty(cards.Requests);

        // The segment with the call, the tool result the agent reported, and the final no-tool segment: three assistant/tool
        // messages after the user's.
        Assert.Equal(4, messages.Count);
        Assert.Contains(messages[1].Message.Content, static block => block is ToolCallBlock { Id: "c1", Name: "edit a.txt" });
        var result = Assert.Single(messages[2].Message.Content.OfType<ToolResultBlock>());
        Assert.Equal("c1", result.CallId);
        Assert.Equal("wrote 3 bytes", result.Content);
        Assert.False(result.IsError);
        var final = messages[3].Message;
        Assert.Equal(MessageRole.Assistant, final.Role);
        Assert.Equal("done", Assert.IsType<TextBlock>(Assert.Single(final.Content)).Text);

        var completed = Assert.Single(events.OfType<AgentTurnCompleted>());
        Assert.Equal(StopReason.EndTurn, completed.Stop);

        // The agent session the turn ran in is stored for the next turn to continue.
        var state = await store.GetAsync(row.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(state);
        Assert.Equal("s-1", state!.AgentSessionId);
        Assert.Equal("acp-test", state.ProviderId);
        Assert.Equal(AcpPaths.Normalize(directory), state.Cwd);
    }

    [Fact]
    public async Task A_provider_owned_permission_is_denied_by_the_verification_guard_before_any_approval_card()
    {
        Directory.CreateDirectory(directory);
        var specDirectory = Path.Combine(directory, "src", "Demo");
        Directory.CreateDirectory(specDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(specDirectory, "SPEC.md"),
            """
            ---
            id: demo
            type: module-design
            title: Demo
            status: active
            ---

            ## Rules

            - `demo-1` [manual] Human check.
            """,
            TestContext.Current.CancellationToken);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp", TestContext.Current.CancellationToken);
        var target = Path.Combine(directory, "a.txt");
        await using var agent = new FakeAcpAgent();
        string? permission = null;
        agent.PromptHandler = async prompt =>
        {
            await prompt.ToolCallAsync("c1", "write a.txt", "edit", "pending", locations: new[] { new { path = target } }, args: new { path = target });
            permission = await prompt.AskAsync("c1", "write a.txt", "edit", locations: new[] { new { path = target } });
            await prompt.FinishAsync();
        };
        var cards = new RecordingApproval(ApprovalDecision.Allow);
        var policy = VerificationPolicy.Default;
        var engine = new VerificationEngine(Path.Combine(directory, "verify-data"));
        var guard = new VerificationToolGuard(engine, _ => policy);

        var (_, messages) = await RunTurnAsync(store, row.Id, agent, cards, toolGuard: guard);

        Assert.Equal("deny", permission);
        Assert.Empty(cards.Requests);
        var result = Assert.Single(messages.SelectMany(static message => message.Message.Content).OfType<ToolResultBlock>());
        Assert.True(result.IsError);
        Assert.Contains("Provider-owned tool calls are disabled", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_action_outside_the_workspace_goes_through_the_loops_approval_gate_and_the_denial_reaches_the_agent()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp", TestContext.Current.CancellationToken);
        var outside = Path.Combine(Path.GetTempPath(), "forge-acp-outside.txt");
        await using var agent = new FakeAcpAgent();
        string? permission = null;
        agent.PromptHandler = async prompt =>
        {
            await prompt.ToolCallAsync("c1", "write outside", "edit", "pending", locations: new[] { new { path = outside } });
            permission = await prompt.AskAsync("c1", "write outside", "edit", locations: new[] { new { path = outside } });
            await prompt.FinishAsync();
        };
        var cards = new RecordingApproval(ApprovalDecision.Deny);

        var (_, messages) = await RunTurnAsync(store, row.Id, agent, cards);

        Assert.Equal("deny", permission);
        var asked = Assert.Single(cards.Requests);
        Assert.Equal(ToolCallSource.ProviderOwned, asked.Source);
        Assert.Equal(ToolCallScope.OutsideWorkspace, asked.Scope);
        Assert.Equal(ToolSideEffect.Write, asked.SideEffect);

        // The prompt's end without text still produced a segment for the loop, so the turn ended normally.
        Assert.Contains(messages, static message => message.Message.Content.OfType<TextBlock>()
            .Any(static block => block.Text == Forge.Acp.Segments.AcpSegmentMapper.EmptyReplyPlaceholder));
    }

    // a refused prompt start leaves nothing in the delivery queue that would poison the next prompt
    [Fact]
    public async Task A_refused_prompt_start_does_not_poison_the_next_prompt()
    {
        Directory.CreateDirectory(directory);
        await using var agent = new FakeAcpAgent();
        await using var channel = new AcpChannel(
            new AcpSessionOptions
            {
                Command = "fake-agent",
                ClientVersion = "test",
                SessionId = "stale-delivery-" + Guid.NewGuid().ToString("N"),
                ProviderId = "acp-test",
                WorkingDirectory = directory,
            },
            store: null,
            transcriptSummary: null,
            connect: (onMessage, ct) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, ct));
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<AcpRefusalException>(
            () => channel.StartPromptAsync(new ModelSettings("not-a-model", ProviderId: "acp-test"), "first", ct));
        channel.EndPrompt();

        await channel.StartPromptAsync(new ModelSettings("gemini-4-neon", ProviderId: "acp-test"), "second", ct);
        var segment = await channel.NextSegmentAsync(ct);

        Assert.True(segment.IsFinal);
        Assert.Contains(segment.Content.OfType<TextBlock>(), static block => block.Text == "delegated work done");
        channel.EndPrompt();
    }

    [Fact]
    public async Task A_provider_owned_call_pins_what_the_agent_changed_as_the_turns_evidence()
    {
        Directory.CreateDirectory(directory);
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp", TestContext.Current.CancellationToken);
        var target = Path.Combine(directory, "a.txt");
        await using var agent = new FakeAcpAgent();
        agent.PromptHandler = async prompt =>
        {
            await prompt.ToolCallAsync("c1", "edit a.txt", "edit", "pending", locations: new[] { new { path = target } }, args: new { path = target });
            await prompt.AskAsync("c1", "edit a.txt", "edit", locations: new[] { new { path = target } });
            await agent.SendUpdateAsync(
                prompt.SessionId,
                new
                {
                    sessionUpdate = "tool_call_update",
                    toolCallId = "c1",
                    status = "completed",
                    content = new[] { new { type = "content", content = new { type = "text", text = "wrote 3 bytes" } } },
                });
            await prompt.FinishAsync();
        };
        var tree = new SnapshotsInOrder(
            new() { ["a.txt"] = new FileVersion(1, 1) },
            new() { ["a.txt"] = new FileVersion(2, 2), ["gen/b.txt"] = new FileVersion(5, 5) });

        var (_, messages) = await RunTurnAsync(
            store,
            row.Id,
            agent,
            new RecordingApproval(ApprovalDecision.Allow),
            workingTree: tree);

        var result = Assert.Single(messages[2].Message.Content.OfType<ToolResultBlock>());
        Assert.Equal("wrote 3 bytes\n\n[--- changed 2 files ---]\n- a.txt\n- gen/b.txt", result.Content);
    }

    private sealed class RecordingApproval(ApprovalDecision decision) : IApprovalHandler
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return ValueTask.FromResult(decision);
        }
    }

    /// <summary>Answers the snapshots the loop asks for in order: the tree before the agent's call, then after it.</summary>
    private sealed class SnapshotsInOrder(params Dictionary<string, FileVersion>[] snapshots) : IWorkingTreeChanges
    {
        private int next;

        public Task<IReadOnlyDictionary<string, FileVersion>?> SnapshotAsync(string workingDirectory, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, FileVersion>?>(snapshots[Interlocked.Increment(ref next) - 1]);
    }
}
