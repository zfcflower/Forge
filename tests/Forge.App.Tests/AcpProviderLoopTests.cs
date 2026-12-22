using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.Acp.Segments;
using Forge.Core.Agents;
using Forge.Core.Prompts;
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
        IToolGuard? toolGuard = null,
        IApprovalPolicy? policy = null,
        ThinkingEffort thinking = ThinkingEffort.Off)
    {
        var channel = CreateChannel(store, sessionId, agent);
        await using var _ = channel;
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new AcpProvider("acp-test", channel),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            ApprovalHandler = approvals,
            Policy = policy ?? new DefaultApprovalPolicy(),
            WorkingTree = workingTree,
            ToolGuard = toolGuard,
        });
        var root = host.CreateRoot(
            sessionId,
            Path.GetDirectoryName(store.DatabasePath)!,
            new AgentDefinition("Root", "Main coding agent.", string.Empty, new ModelSettings("gemini-4-neon", thinking, ProviderId: "acp-test")));
        var events = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "change a.txt", TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        var messages = await ReadMessagesAsync(store, sessionId, TestContext.Current.CancellationToken);
        return (events, messages);
    }

    private static AcpChannel CreateChannel(IProviderSessionStore? store, string sessionId, FakeAcpAgent agent, string workingDirectory) =>
        new(
            new AcpSessionOptions
            {
                Command = "fake-agent",
                ClientVersion = "test",
                SessionId = sessionId,
                ProviderId = "acp-test",
                WorkingDirectory = workingDirectory,
            },
            store,
            transcriptSummary: null,
            connect: (onMessage, ct) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, ct));

    private static AcpChannel CreateChannel(SqliteSessionStore store, string sessionId, FakeAcpAgent agent) =>
        CreateChannel(store, sessionId, agent, Path.GetDirectoryName(store.DatabasePath)!);

    private static async Task<List<StoredMessage>> ReadMessagesAsync(SqliteSessionStore store, string sessionId, CancellationToken ct)
    {
        var messages = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, null, ct))
        {
            messages.Add(stored);
        }

        return messages;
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
    public async Task A_provider_owned_permission_delegates_to_approval_policy_when_target_is_not_protected()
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

        Assert.Equal("allow", permission);
        Assert.Empty(cards.Requests);
        var result = Assert.Single(messages.SelectMany(static message => message.Message.Content).OfType<ToolResultBlock>());
        Assert.DoesNotContain("Provider-owned tool calls are disabled", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_provider_owned_permission_targeting_policy_file_is_denied_before_any_approval_card()
    {
        Directory.CreateDirectory(directory);
        var policyFile = Path.Combine(directory, ".forge", "verification.json");
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp", TestContext.Current.CancellationToken);
        await using var agent = new FakeAcpAgent();
        string? permission = null;
        agent.PromptHandler = async prompt =>
        {
            await prompt.ToolCallAsync("c1", "write policy", "edit", "pending", locations: new[] { new { path = policyFile } });
            permission = await prompt.AskAsync("c1", "write policy", "edit", locations: new[] { new { path = policyFile } });
            await prompt.FinishAsync();
        };
        var cards = new RecordingApproval(ApprovalDecision.Allow);
        var policy = VerificationPolicy.Default;
        var engine = new VerificationEngine(Path.Combine(directory, "verify-data"));
        var guard = new VerificationToolGuard(engine, _ => policy);

        await RunTurnAsync(store, row.Id, agent, cards, toolGuard: guard);

        Assert.Equal("deny", permission);
        Assert.Empty(cards.Requests);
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

    // a refused prompt start releases the prompt gate itself and leaves nothing in the delivery queue that would poison the next prompt
    [Fact]
    public async Task A_refused_prompt_start_does_not_poison_the_next_prompt()
    {
        Directory.CreateDirectory(directory);
        await using var agent = new FakeAcpAgent();
        await using var channel = CreateChannel(store: null, "stale-delivery-" + Guid.NewGuid().ToString("N"), agent, directory);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<AcpRefusalException>(
            () => channel.StartPromptAsync(new ModelSettings("not-a-model", ProviderId: "acp-test"), "first", ct));
        Assert.False(channel.HasActivePrompt);

        await channel.StartPromptAsync(new ModelSettings("gemini-4-neon", ProviderId: "acp-test"), "second", ct);
        var segment = await channel.NextSegmentAsync(ct);

        Assert.True(segment.IsFinal);
        Assert.Contains(segment.Content.OfType<TextBlock>(), static block => block.Text == "delegated work done");
        channel.EndPrompt();
        Assert.False(channel.HasActivePrompt);
    }

    [Fact]
    public async Task Cancelling_during_tool_execution_cancels_agent_and_leaves_channel_ready_for_next_turn()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-cancel-tool", ct);
        await using var agent = new FakeAcpAgent();
        var promptNumber = 0;
        agent.PromptHandler = async prompt =>
        {
            if (Interlocked.Increment(ref promptNumber) == 1)
            {
                await prompt.ToolCallAsync("c1", "slow tool", "execute", "pending", args: new { command = "echo wait" });
                await prompt.WhenCancelledAsync();
                return;
            }

            await prompt.ChunkAsync("second turn ok");
            await prompt.FinishAsync();
        };

        await using var channel = CreateChannel(store, row.Id, agent);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new AcpProvider("acp-test", channel),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
        });
        var root = host.CreateRoot(
            row.Id,
            directory,
            new AgentDefinition("Root", "Main coding agent.", string.Empty, new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: "acp-test")));
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var firstEvents = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "first turn", turnCts.Token))
        {
            firstEvents.Add(evt);
            if (evt is AgentToolStarted)
            {
                turnCts.Cancel();
            }
        }

        Assert.Empty(firstEvents.OfType<AgentFailed>());

        await agent.WhenCancelObservedAsync().WaitAsync(ct);
        Assert.True(agent.CancelRequested);
        Assert.False(channel.HasActivePrompt);

        var secondEvents = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "fresh second prompt", ct))
        {
            secondEvents.Add(evt);
        }

        var completed = Assert.Single(secondEvents.OfType<AgentTurnCompleted>());
        Assert.Equal(StopReason.EndTurn, completed.Stop);
        var promptCalls = agent.Received.Where(static entry => entry.Method == "session/prompt").ToList();
        Assert.Equal(2, promptCalls.Count);
        Assert.Equal("fresh second prompt", promptCalls[1].Params.GetProperty("prompt")[0].GetProperty("text").GetString());
        var messages = await ReadMessagesAsync(store, row.Id, ct);
        Assert.Equal("second turn ok", Assert.IsType<TextBlock>(Assert.Single(messages[^1].Message.Content)).Text);
    }

    [Fact]
    public async Task Cancelling_mid_stream_does_not_leak_partial_text_or_thinking_into_next_turn()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-cancel-stream", ct);
        await using var agent = new FakeAcpAgent();
        var promptNumber = 0;
        agent.PromptHandler = async prompt =>
        {
            if (Interlocked.Increment(ref promptNumber) == 1)
            {
                await prompt.ThoughtAsync("stale thought ");
                await prompt.ChunkAsync("stale partial ");
                await prompt.WhenCancelledAsync();
                return;
            }

            await prompt.ChunkAsync("second reply");
            await prompt.FinishAsync();
        };

        await using var channel = CreateChannel(store, row.Id, agent);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new AcpProvider("acp-test", channel),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
        });
        var root = host.CreateRoot(
            row.Id,
            directory,
            new AgentDefinition("Root", "Main coding agent.", string.Empty, new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: "acp-test")));
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sawThinking = false;
        var sawText = false;

        var firstEvents = new List<AgentEvent>();
        await foreach (var evt in host.RunAsync(root, "first turn", turnCts.Token))
        {
            firstEvents.Add(evt);
            if (evt is AgentThinkingDelta)
            {
                sawThinking = true;
            }
            else if (evt is AgentTextDelta)
            {
                sawText = true;
            }

            if (sawThinking && sawText)
            {
                turnCts.Cancel();
            }
        }

        Assert.True(sawThinking);
        Assert.True(sawText);
        Assert.Empty(firstEvents.OfType<AgentFailed>());

        Assert.True(agent.CancelRequested);
        Assert.False(channel.HasActivePrompt);

        await foreach (var _ in host.RunAsync(root, "second turn", ct))
        {
        }

        Assert.Single(agent.Received, static entry => entry.Method == "session/new");
        var messages = await ReadMessagesAsync(store, row.Id, ct);
        var final = messages[^1].Message;
        Assert.Equal(MessageRole.Assistant, final.Role);
        Assert.Equal("second reply", Assert.IsType<TextBlock>(Assert.Single(final.Content)).Text);
    }

    [Fact]
    public async Task Live_thinking_and_text_deltas_arrive_before_turn_completion()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-live-deltas", ct);
        await using var agent = new FakeAcpAgent();
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.PromptHandler = async prompt =>
        {
            await prompt.ThoughtAsync("thinking live");
            await prompt.ChunkAsync("text live");
            await allowFinish.Task.WaitAsync(ct);
            await prompt.FinishAsync();
        };

        await using var channel = CreateChannel(store, row.Id, agent);
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new AcpProvider("acp-test", channel),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
        });
        var root = host.CreateRoot(
            row.Id,
            directory,
            new AgentDefinition("Root", "Main coding agent.", string.Empty, new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: "acp-test")));
        var events = new List<AgentEvent>();
        var sawThinkingLive = false;
        var sawTextLive = false;

        await foreach (var evt in host.RunAsync(root, "stream live", ct))
        {
            events.Add(evt);
            if (evt is AgentThinkingDelta { Text: "thinking live" })
            {
                sawThinkingLive = true;
            }
            else if (evt is AgentTextDelta { Text: "text live" })
            {
                sawTextLive = true;
            }

            if (sawThinkingLive && sawTextLive && !allowFinish.Task.IsCompleted)
            {
                Assert.Empty(events.OfType<AgentTurnCompleted>());
                allowFinish.TrySetResult();
            }
        }

        Assert.True(sawThinkingLive);
        Assert.True(sawTextLive);
        var completed = Assert.Single(events.OfType<AgentTurnCompleted>());
        Assert.Equal(StopReason.EndTurn, completed.Stop);
    }

    [Fact]
    public async Task Whitespace_only_stream_emits_empty_reply_placeholder_delta_and_persists_it()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-whitespace", ct);
        await using var agent = new FakeAcpAgent();
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync("\n");
            await prompt.FinishAsync();
        };

        var (events, messages) = await RunTurnAsync(store, row.Id, agent);

        Assert.Contains(events.OfType<AgentTextDelta>(), static delta => delta.Text == AcpSegmentMapper.EmptyReplyPlaceholder);
        var final = messages[^1].Message;
        Assert.Equal(AcpSegmentMapper.EmptyReplyPlaceholder, Assert.IsType<TextBlock>(Assert.Single(final.Content)).Text);
    }

    [Fact]
    public async Task Multi_block_prompt_serializes_consecutive_trailing_user_messages_and_attachments()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var agent = new FakeAcpAgent();
        await using var channel = CreateChannel(store: null, "multi-block-" + Guid.NewGuid().ToString("N"), agent, directory);
        var provider = new AcpProvider("acp-test", channel);
        IReadOnlyList<ChatMessage> conversation =
        [
            ChatMessage.User("earlier user turn"),
            ChatMessage.Assistant("earlier assistant reply"),
            new ChatMessage(
                MessageRole.User,
                [new TextBlock("first line")]),
            new ChatMessage(
                MessageRole.User,
                [
                    new TextBlock("second line"),
                    new ImageBlock("image/png", "img-b64"),
                    new FileBlock("audio/mpeg", "aud-b64", "clip.mp3"),
                    new FileBlock("application/pdf", "pdf-b64", "report 1.pdf"),
                ]),
        ];

        var promptBlocks = AcpProvider.PromptBlocks(conversation);
        Assert.Equal(4, promptBlocks.Count);
        Assert.Equal("first line\nsecond line", Assert.IsType<TextBlock>(promptBlocks[0]).Text);

        var request = new ChatRequest(string.Empty, [], conversation, new ModelSettings("gemini-4-neon", ProviderId: "acp-test"));
        await foreach (var _ in provider.StreamAsync(request, ct))
        {
        }

        var sent = Assert.Single(agent.Received, static entry => entry.Method == "session/prompt").Params;
        var promptArray = sent.GetProperty("prompt");
        Assert.Equal(4, promptArray.GetArrayLength());

        Assert.Equal("text", promptArray[0].GetProperty("type").GetString());
        Assert.Equal("first line\nsecond line", promptArray[0].GetProperty("text").GetString());

        Assert.Equal("image", promptArray[1].GetProperty("type").GetString());
        Assert.Equal("image/png", promptArray[1].GetProperty("mimeType").GetString());
        Assert.Equal("img-b64", promptArray[1].GetProperty("data").GetString());

        Assert.Equal("audio", promptArray[2].GetProperty("type").GetString());
        Assert.Equal("audio/mpeg", promptArray[2].GetProperty("mimeType").GetString());
        Assert.Equal("aud-b64", promptArray[2].GetProperty("data").GetString());

        Assert.Equal("resource", promptArray[3].GetProperty("type").GetString());
        var resource = promptArray[3].GetProperty("resource");
        Assert.Equal("forge://attachment/report%201.pdf", resource.GetProperty("uri").GetString());
        Assert.Equal("application/pdf", resource.GetProperty("mimeType").GetString());
        Assert.Equal("pdf-b64", resource.GetProperty("blob").GetString());
    }

    [Theory]
    [InlineData(ThinkingEffort.XHigh, "x-high")]
    [InlineData(ThinkingEffort.Max, "maximum")]
    [InlineData(ThinkingEffort.High, "High")]
    public async Task Thinking_level_aliases_send_the_agents_exact_wire_value(ThinkingEffort requested, string expectedWireValue)
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-thinking-alias", ct);
        await using var agent = new FakeAcpAgent
        {
            ThinkingLevels = ["low", "High", "x-high", "maximum"],
            Thinking = "low",
        };

        var (events, _) = await RunTurnAsync(store, row.Id, agent, thinking: requested);

        var completed = Assert.Single(events.OfType<AgentTurnCompleted>());
        Assert.Equal(StopReason.EndTurn, completed.Stop);
        var configCall = Assert.Single(
            agent.Received,
            static entry => entry.Method == "session/set_config_option"
                && entry.Params.GetProperty("configId").GetString() == "thought_level");
        Assert.Equal(expectedWireValue, configCall.Params.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Edit_permission_without_locations_targeting_policy_file_via_raw_input_is_denied_even_under_all_mode()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-guard-edit-raw", ct);
        await using var agent = new FakeAcpAgent();
        string? permission = null;
        agent.PromptHandler = async prompt =>
        {
            await prompt.ToolCallAsync("c1", "write policy", "edit", "pending", locations: null, args: new { file_path = ".forge/verification.json" });
            permission = await prompt.AskAsync("c1", "write policy", "edit", locations: null, args: new { file_path = ".forge/verification.json" });
            await prompt.FinishAsync();
        };
        var cards = new RecordingApproval(ApprovalDecision.Allow);
        var policy = VerificationPolicy.Default;
        var engine = new VerificationEngine(Path.Combine(directory, "verify-data"));
        var guard = new VerificationToolGuard(engine, _ => policy);
        var approvalPolicy = new DefaultApprovalPolicy { Mode = () => ToolPermissionMode.All };

        await RunTurnAsync(store, row.Id, agent, cards, toolGuard: guard, policy: approvalPolicy);

        Assert.Equal("deny", permission);
        Assert.Empty(cards.Requests);
    }

    [Fact]
    public async Task Execute_permission_without_locations_targeting_policy_file_via_raw_input_is_denied_even_under_all_mode()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-guard-exec-raw", ct);
        await using var agent = new FakeAcpAgent();
        string? permission = null;
        agent.PromptHandler = async prompt =>
        {
            await prompt.ToolCallAsync("c1", "delete policy", "execute", "pending", locations: null, args: new { command = "rm .forge/verification.json" });
            permission = await prompt.AskAsync("c1", "delete policy", "execute", locations: null, args: new { command = "rm .forge/verification.json" });
            await prompt.FinishAsync();
        };
        var cards = new RecordingApproval(ApprovalDecision.Allow);
        var policy = VerificationPolicy.Default;
        var engine = new VerificationEngine(Path.Combine(directory, "verify-data"));
        var guard = new VerificationToolGuard(engine, _ => policy);
        var approvalPolicy = new DefaultApprovalPolicy { Mode = () => ToolPermissionMode.All };

        await RunTurnAsync(store, row.Id, agent, cards, toolGuard: guard, policy: approvalPolicy);

        Assert.Equal("deny", permission);
        Assert.Empty(cards.Requests);
    }

    [Fact]
    public async Task Tool_call_update_populates_run_elapsed_on_agent_tool_finished()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-elapsed", ct);
        var target = Path.Combine(directory, "a.txt");
        await using var agent = new FakeAcpAgent();
        agent.PromptHandler = async prompt =>
        {
            await prompt.ToolCallAsync("c1", "run check", "execute", "pending", locations: new[] { new { path = target } });
            await agent.SendUpdateAsync(
                prompt.SessionId,
                new
                {
                    sessionUpdate = "tool_call_update",
                    toolCallId = "c1",
                    status = "completed",
                    content = new[] { new { type = "content", content = new { type = "text", text = "ok" } } },
                });
            await prompt.FinishAsync();
        };

        var (events, _) = await RunTurnAsync(store, row.Id, agent, new RecordingApproval(ApprovalDecision.Allow));

        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.False(finished.Result.IsError);
        Assert.Equal("ok", finished.Result.Content);
        Assert.NotNull(finished.Result.RunElapsed);
        Assert.True(finished.Result.RunElapsed >= TimeSpan.Zero);
    }

    [Fact]
    public async Task Transient_connection_drop_during_session_load_preserves_provider_session()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var row = await store.CreateSessionAsync(directory, "acp-load-drop", ct);
        var saved = new ProviderSession(
            row.Id,
            "acp-test",
            "s-stored",
            AcpPaths.Normalize(directory),
            Branch: null,
            AgentId: null,
            AgentVersion: null,
            DateTimeOffset.UtcNow);
        await store.SaveAsync(saved, ct);
        await using var agent = new FakeAcpAgent { CrashOnNextLoad = true };
        await using var channel = CreateChannel(store, row.Id, agent);

        await Assert.ThrowsAsync<AcpConnectionClosedException>(
            () => channel.StartPromptAsync(new ModelSettings("gemini-4-neon", ProviderId: "acp-test"), "continue", ct));

        var preserved = await store.GetAsync(row.Id, ct);
        Assert.NotNull(preserved);
        Assert.Equal("s-stored", preserved!.AgentSessionId);
        Assert.Equal("acp-test", preserved.ProviderId);
    }

    [Fact]
    public async Task Multiplexed_root_and_sub_agent_sessions_share_one_process_and_isolate_streams_permissions_and_state()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var rootRow = await store.CreateSessionAsync(directory, "acp-mux-root", ct);
        var childRow = await store.CreateSessionAsync(directory, "acp-mux-child", ct);
        var rootOutside = Path.Combine(Path.GetTempPath(), "forge-mux-root-outside.txt");
        var childOutside = Path.Combine(Path.GetTempPath(), "forge-mux-child-outside.txt");

        await using var agent = new FakeAcpAgent();
        var rootPromptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childPromptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childTurnCount = 0;
        string? rootPermission = null;
        string? childPermission = null;

        agent.PromptHandler = async prompt =>
        {
            if (prompt.SessionId == "s-1")
            {
                rootPromptEntered.TrySetResult();
                await childPromptEntered.Task.WaitAsync(ct);
                await prompt.ChunkAsync("root-chunk ");
                await prompt.ToolCallAsync("r1", "root edit", "edit", "pending", locations: new[] { new { path = rootOutside } });
                rootPermission = await prompt.AskAsync("r1", "root edit", "edit", locations: new[] { new { path = rootOutside } });
                await agent.SendUpdateAsync(
                    prompt.SessionId,
                    new
                    {
                        sessionUpdate = "tool_call_update",
                        toolCallId = "r1",
                        status = "completed",
                        content = new[] { new { type = "content", content = new { type = "text", text = "root-tool-ok" } } },
                    });
                await prompt.ChunkAsync("root-done");
                await prompt.FinishAsync();
                return;
            }

            if (Interlocked.Increment(ref childTurnCount) == 1)
            {
                childPromptEntered.TrySetResult();
                await prompt.ChunkAsync("child-chunk ");
                await prompt.ToolCallAsync("c1", "child edit", "edit", "pending", locations: new[] { new { path = childOutside } });
                childPermission = await prompt.AskAsync("c1", "child edit", "edit", locations: new[] { new { path = childOutside } });
                await agent.SendUpdateAsync(
                    prompt.SessionId,
                    new
                    {
                        sessionUpdate = "tool_call_update",
                        toolCallId = "c1",
                        status = "completed",
                        content = new[] { new { type = "content", content = new { type = "text", text = "child-tool-ok" } } },
                    });
                await prompt.ChunkAsync("child-done");
                await prompt.FinishAsync();
                return;
            }

            await prompt.ChunkAsync("child-followup-done");
            await prompt.FinishAsync();
        };

        await using var channel = CreateChannel(store, rootRow.Id, agent);
        var approvals = new ByToolNameApproval(name =>
            string.Equals(name, "root edit", StringComparison.Ordinal) ? ApprovalDecision.Allow : ApprovalDecision.Deny);
        var model = new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: "acp-test");
        using var host = new AgentHost(new AgentHostOptions
        {
            Providers = _ => new AcpProvider("acp-test", channel),
            InstanceProviders = (instance, _) => instance.Depth == 0
                ? new AcpProvider("acp-test", channel)
                : channel.CreateSubAgentProvider("acp-test", instance.SessionId, instance.WorkingDirectory),
            Tools = [],
            Layers = new PromptLayers("sys", null, null),
            Store = store,
            ApprovalHandler = approvals,
        });
        var root = host.CreateRoot(rootRow.Id, directory, new AgentDefinition("Root", "Main coding agent.", string.Empty, model));
        var child = new AgentInstance(
            "Worker-1",
            new AgentDefinition("Worker", "Sub-agent worker.", "ROLE: inspect only", model),
            childRow.Id,
            directory,
            depth: 1,
            new ComposedPrompt("ROLE: inspect only"));

        var rootEventsTask = CollectEventsAsync(host.RunAsync(root, "root task", ct));
        await Task.WhenAny(rootPromptEntered.Task, rootEventsTask).WaitAsync(ct);
        if (!rootPromptEntered.Task.IsCompletedSuccessfully)
        {
            await rootEventsTask;
        }

        Assert.True(rootPromptEntered.Task.IsCompletedSuccessfully);
        var childEventsTask = CollectEventsAsync(host.RunAsync(child, "child opening task", ct));
        var allFirstEvents = await Task.WhenAll(rootEventsTask, childEventsTask);
        var childFollowUpEvents = await CollectEventsAsync(host.RunAsync(child, "child follow-up task", ct));

        Assert.Equal(StopReason.EndTurn, Assert.Single(allFirstEvents[0].OfType<AgentTurnCompleted>()).Stop);
        Assert.Equal(StopReason.EndTurn, Assert.Single(allFirstEvents[1].OfType<AgentTurnCompleted>()).Stop);
        Assert.Equal(StopReason.EndTurn, Assert.Single(childFollowUpEvents.OfType<AgentTurnCompleted>()).Stop);

        Assert.Single(agent.Received, static m => m.Method == "initialize");
        var newSessions = agent.Received.Where(static m => m.Method == "session/new").ToList();
        Assert.Equal(2, newSessions.Count);

        Assert.Equal("allow", rootPermission);
        Assert.Equal("deny", childPermission);
        Assert.Equal(["child edit", "root edit"], approvals.RequestedTools.OrderBy(static name => name, StringComparer.Ordinal).ToArray());

        var childPrompts = agent.Received
            .Where(static m => m.Method == "session/prompt" && m.Params.GetProperty("sessionId").GetString() == "s-2")
            .Select(static m => m.Params.GetProperty("prompt")[0].GetProperty("text").GetString())
            .ToList();
        Assert.Equal(["ROLE: inspect only\n\nchild opening task", "child follow-up task"], childPrompts);

        var rootMessages = await ReadMessagesAsync(store, rootRow.Id, ct);
        var rootText = string.Join("|", rootMessages.SelectMany(static m => m.Message.Content.OfType<TextBlock>()).Select(static b => b.Text));
        Assert.Contains("root-chunk ", rootText, StringComparison.Ordinal);
        Assert.Contains("root-done", rootText, StringComparison.Ordinal);
        Assert.DoesNotContain("child-chunk", rootText, StringComparison.Ordinal);
        Assert.DoesNotContain("child-done", rootText, StringComparison.Ordinal);
        Assert.Equal("root-tool-ok", Assert.Single(rootMessages.SelectMany(static m => m.Message.Content.OfType<ToolResultBlock>())).Content);

        var childMessages = await ReadMessagesAsync(store, childRow.Id, ct);
        var childText = string.Join("|", childMessages.SelectMany(static m => m.Message.Content.OfType<TextBlock>()).Select(static b => b.Text));
        Assert.Contains("child-chunk ", childText, StringComparison.Ordinal);
        Assert.Contains("child-done", childText, StringComparison.Ordinal);
        Assert.Contains("child-followup-done", childText, StringComparison.Ordinal);
        Assert.DoesNotContain("root-chunk", childText, StringComparison.Ordinal);
        Assert.DoesNotContain("root-done", childText, StringComparison.Ordinal);
        Assert.Equal("child-tool-ok", Assert.Single(childMessages.SelectMany(static m => m.Message.Content.OfType<ToolResultBlock>())).Content);

        var persistedRoot = await store.GetAsync(rootRow.Id, ct);
        Assert.NotNull(persistedRoot);
        Assert.Equal("s-1", persistedRoot!.AgentSessionId);
        Assert.Null(await store.GetAsync(childRow.Id, ct));
    }

    [Fact]
    public async Task Sub_agent_cancel_timeout_detaches_child_without_killing_shared_root_client()
    {
        Directory.CreateDirectory(directory);
        var ct = TestContext.Current.CancellationToken;
        await using var store = new SqliteSessionStore(directory);
        var rootRow = await store.CreateSessionAsync(directory, "acp-detach-root", ct);
        var childRow = await store.CreateSessionAsync(directory, "acp-detach-child", ct);

        await using var agent = new FakeAcpAgent();
        agent.IgnoreCancelSessions.Add("s-2");
        var releaseHungChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rootTurn = 0;

        agent.PromptHandler = async prompt =>
        {
            if (prompt.SessionId == "s-1")
            {
                var turn = Interlocked.Increment(ref rootTurn);
                await prompt.ChunkAsync(turn == 1 ? "root-initial" : "root-still-alive");
                await prompt.FinishAsync();
                return;
            }

            await prompt.ChunkAsync("child-running");
            await releaseHungChild.Task.WaitAsync(ct);
            await prompt.FinishAsync();
        };

        await using var channel = new AcpChannel(
            new AcpSessionOptions
            {
                Command = "fake-agent",
                ClientVersion = "test",
                SessionId = rootRow.Id,
                ProviderId = "acp-test",
                WorkingDirectory = directory,
                CancelGrace = TimeSpan.FromMilliseconds(50),
            },
            store,
            transcriptSummary: null,
            connect: (onMessage, token) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token));

        try
        {
            var model = new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: "acp-test");
            using var host = new AgentHost(new AgentHostOptions
            {
                Providers = _ => new AcpProvider("acp-test", channel),
                InstanceProviders = (instance, _) => instance.Depth == 0
                    ? new AcpProvider("acp-test", channel)
                    : channel.CreateSubAgentProvider("acp-test", instance.SessionId, instance.WorkingDirectory),
                Tools = [],
                Layers = new PromptLayers("sys", null, null),
                Store = store,
            });
            var root = host.CreateRoot(rootRow.Id, directory, new AgentDefinition("Root", "Main coding agent.", string.Empty, model));
            var child = new AgentInstance(
                "Worker-1",
                new AgentDefinition("Worker", "Sub-agent worker.", "ROLE: child", model),
                childRow.Id,
                directory,
                depth: 1,
                new ComposedPrompt("ROLE: child"));

            var initialRootEvents = await CollectEventsAsync(host.RunAsync(root, "root before child", ct));
            Assert.Equal(StopReason.EndTurn, Assert.Single(initialRootEvents.OfType<AgentTurnCompleted>()).Stop);
            Assert.Equal("s-1", channel.AgentSessionId);

            using var childCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var childEvents = new List<AgentEvent>();
            await foreach (var evt in host.RunAsync(child, "hang child", childCts.Token))
            {
                childEvents.Add(evt);
                if (evt is AgentTextDelta { Text: "child-running" })
                {
                    childCts.Cancel();
                }
            }

            Assert.Empty(childEvents.OfType<AgentFailed>());

            await agent.WhenSessionCancelObservedAsync("s-2").WaitAsync(ct);
            Assert.Contains(
                agent.Received,
                static m => m.Method == "session/cancel" && m.Params.GetProperty("sessionId").GetString() == "s-2");
            Assert.Contains(
                agent.Received,
                static m => m.Method == "session/close" && m.Params.GetProperty("sessionId").GetString() == "s-2");

            var afterEvents = await CollectEventsAsync(host.RunAsync(root, "root after detach", ct));
            Assert.Equal(StopReason.EndTurn, Assert.Single(afterEvents.OfType<AgentTurnCompleted>()).Stop);
            Assert.Single(agent.Received, static m => m.Method == "initialize");
            Assert.Equal("s-1", channel.AgentSessionId);

            var rootMessages = await ReadMessagesAsync(store, rootRow.Id, ct);
            Assert.Equal("root-still-alive", Assert.IsType<TextBlock>(Assert.Single(rootMessages[^1].Message.Content)).Text);
        }
        finally
        {
            releaseHungChild.TrySetResult();
        }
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

    private static async Task<List<AgentEvent>> CollectEventsAsync(IAsyncEnumerable<AgentEvent> stream)
    {
        var events = new List<AgentEvent>();
        await foreach (var evt in stream)
        {
            events.Add(evt);
        }

        return events;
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

    private sealed class ByToolNameApproval(Func<string, ApprovalDecision> decide) : IApprovalHandler
    {
        public List<string> RequestedTools { get; } = [];

        public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
        {
            RequestedTools.Add(request.ToolName);
            return ValueTask.FromResult(decide(request.ToolName));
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
