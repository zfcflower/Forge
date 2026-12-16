using System.Collections.Concurrent;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Approval;
using Forge.Core.Agents;
using Forge.IO;
using Forge.IO.Antigravity;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The Antigravity delegation end to end over a scripted ACP peer: what reaches Forge's approval policy, what a run answers,
/// and what happens when the agent is stopped or dies. The peer speaks the same newline-delimited JSON-RPC agy 1.5.28 does,
/// so the transport, the channel and the tool are the ones production uses.
/// </summary>
public sealed class AntigravityChannelTests : IDisposable
{
    private readonly string workspace = TempDirectories.Create("forge-antigravity-channel-");

    public void Dispose() => TempDirectories.Delete(workspace);

    // forge-io-antigravity/R3

    [Fact]
    public async Task A_run_answers_with_the_agents_report_its_usage_and_live_progress()
    {
        await using var harness = new Harness(workspace);
        var progress = new ConcurrentQueue<string>();

        var result = await harness.Channel.RunAsync(
            new AntigravityRunRequest("summarize the repository", null, null, Fresh: false),
            approve: InsideTheWorkspace,
            progress.Enqueue,
            TestContext.Current.CancellationToken);

        Assert.Equal("delegated work done", result.Text);
        Assert.Equal("end_turn", result.StopReason);
        Assert.Equal(120, result.Usage.InputTokens);
        Assert.Equal(8, result.Usage.OutputTokens);
        Assert.Equal(40, result.Usage.CachedReadTokens);
        Assert.Equal(0, result.Denied);
        Assert.Equal("gemini-4-neon", result.Model);
        Assert.Equal("high", result.Thinking);
        Assert.NotEmpty(progress);
        Assert.Contains(harness.Current.Received, message => message.Method == "session/prompt");
    }

    // forge-io-antigravity/R4

    [Fact]
    public async Task An_action_inside_the_workspace_is_allowed_and_leaves_no_denial()
    {
        await using var harness = new Harness(workspace);
        string? answer = null;
        harness.Next().PromptHandler = async prompt =>
        {
            await prompt.ToolCallAsync("call-1", "dotnet build", "execute", status: "in_progress", args: new { CommandLine = "dotnet build" });
            answer = await prompt.AskAsync("call-1", "dotnet build", "execute", args: new { CommandLine = "dotnet build" });
            await prompt.FinishAsync();
        };

        var result = await harness.Channel.RunAsync(
            new AntigravityRunRequest("build it", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken);

        Assert.Equal("allow", answer);
        Assert.Equal(0, result.Denied);
    }

    // forge-io-antigravity/R4

    [Fact]
    public async Task An_edit_outside_the_workspace_asks_and_a_denial_is_reported_in_the_footnote_data()
    {
        await using var harness = new Harness(workspace);
        var outside = Path.Combine(Path.GetTempPath(), "forge-antigravity-outside.txt");
        string? answer = null;
        harness.Next().PromptHandler = async prompt =>
        {
            answer = await prompt.AskAsync("call-2", "Write outside", "edit", locations: new[] { new { path = outside } });
            await prompt.FinishAsync();
        };

        var result = await harness.Channel.RunAsync(
            new AntigravityRunRequest("write it", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken);

        Assert.Equal("deny", answer);
        Assert.Equal(1, result.Denied);
        Assert.Equal("end_turn", result.StopReason);
    }

    // forge-io-antigravity/R5

    [Fact]
    public async Task A_command_that_names_an_outside_place_is_treated_as_outside_work()
    {
        await using var harness = new Harness(workspace);
        var outside = Path.Combine(Path.GetTempPath(), "forge-antigravity-secret.txt");
        AntigravityPermissionRequest? seen = null;
        harness.Next().PromptHandler = async prompt =>
        {
            await prompt.AskAsync("call-3", "Read a file", "execute", args: new { CommandLine = "cat " + outside });
            await prompt.FinishAsync();
        };

        await harness.Channel.RunAsync(
            new AntigravityRunRequest("read it", null, null, Fresh: false),
            (request, _) =>
            {
                seen = request;
                return ValueTask.FromResult(false);
            },
            progress: null,
            TestContext.Current.CancellationToken);

        Assert.NotNull(seen);
        Assert.Equal(ToolCallScope.OutsideWorkspace, seen!.Scope);
        Assert.Equal(ToolSideEffect.Execute, seen.SideEffect);
    }

    // forge-io-antigravity/R6

    [Fact]
    public async Task An_unknown_model_is_refused_with_the_values_the_session_offers()
    {
        await using var harness = new Harness(workspace);

        var error = await Assert.ThrowsAsync<AntigravityRefusalException>(() => harness.Channel.RunAsync(
            new AntigravityRunRequest("work", "gpt-9", null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken));

        Assert.Contains("gemini-4-neon", error.Message);
        Assert.DoesNotContain(harness.Current.Received, message => message.Method == "session/prompt");
    }

    // forge-io-antigravity/R6

    [Fact]
    public async Task A_combined_model_id_applies_for_this_run_and_the_sessions_model_comes_back()
    {
        await using var harness = new Harness(workspace);

        var result = await harness.Channel.RunAsync(
            new AntigravityRunRequest("work", "gemini-4-carbon-high", null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken);

        Assert.Equal("gemini-4-carbon", result.Model);
        Assert.Equal("high", result.Thinking);

        var applied = harness.Current.Received
            .Where(message => message.Method == "session/set_config_option")
            .Select(message => (Config: message.Params.GetProperty("configId").GetString(), Value: message.Params.GetProperty("value").GetString()))
            .ToList();
        Assert.Equal(
            new (string? Config, string? Value)[] { ("model", "gemini-4-carbon"), ("model", "gemini-4-neon") },
            applied);
    }

    // forge-io-antigravity/R6

    [Fact]
    public async Task A_thinking_level_the_model_does_not_offer_comes_back_as_a_refusal_and_the_model_is_restored()
    {
        await using var harness = new Harness(workspace);

        var error = await Assert.ThrowsAsync<AntigravityRefusalException>(() => harness.Channel.RunAsync(
            new AntigravityRunRequest("work", "gemini-4-carbon-xhigh", null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken));

        Assert.Contains("xhigh", error.Message);
        var restored = harness.Current.Received
            .Where(message => message.Method == "session/set_config_option")
            .Select(message => message.Params.GetProperty("value").GetString())
            .ToList();
        Assert.Equal("gemini-4-neon", restored[^1]);
        Assert.Equal("gemini-4-neon", harness.Current.Model);
    }

    // forge-io-antigravity/R3

    [Fact]
    public async Task A_fresh_run_closes_this_sessions_conversation_and_opens_a_new_one()
    {
        await using var harness = new Harness(workspace);
        var request = new AntigravityRunRequest("work", null, null, Fresh: false);

        await harness.Channel.RunAsync(request, InsideTheWorkspace, progress: null, TestContext.Current.CancellationToken);
        await harness.Channel.RunAsync(request with { Fresh = true }, InsideTheWorkspace, progress: null, TestContext.Current.CancellationToken);

        Assert.Equal(2, harness.Current.Received.Count(message => message.Method == "session/new"));
        Assert.Equal(1, harness.Current.Received.Count(message => message.Method == "session/close"));
    }

    // forge-io-antigravity/R7

    [Fact]
    public async Task Cancelling_the_turn_cancels_the_prompt_on_the_wire_and_the_session_survives()
    {
        await using var harness = new Harness(workspace);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Next().PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync("working");
            started.TrySetResult();
            await prompt.WhenCancelledAsync();
        };

        using var cancellation = new CancellationTokenSource();
        var run = harness.Channel.RunAsync(
            new AntigravityRunRequest("work", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            cancellation.Token);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await harness.Current.WhenCancelObservedAsync().WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(harness.Current.CancelRequested);

        // The cancelled turn leaves the conversation usable: the next run continues the same ACP session.
        harness.Current.PromptHandler = null;
        var again = await harness.Channel.RunAsync(
            new AntigravityRunRequest("work again", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken);
        Assert.Equal("delegated work done", again.Text);
        Assert.Equal(1, harness.Current.Received.Count(message => message.Method == "session/new"));
    }

    // forge-io-antigravity/R3
    [Fact]
    public async Task A_fresh_session_that_fails_to_open_is_reopened_by_the_next_run()
    {
        await using var harness = new Harness(workspace);
        await harness.Channel.RunAsync(
            new AntigravityRunRequest("first", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken);
        var agent = harness.Current;
        agent.FailNextNewSession = true;

        await Assert.ThrowsAsync<AcpJsonRpcException>(() => harness.Channel.RunAsync(
            new AntigravityRunRequest("fresh", null, null, Fresh: true),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken));

        // The failed fresh left a live connection without a session; the next ordinary run opens one instead of refusing.
        var again = await harness.Channel.RunAsync(
            new AntigravityRunRequest("next", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken);
        Assert.Equal("delegated work done", again.Text);
        Assert.Equal(3, agent.Received.Count(message => message.Method == "session/new"));
    }

    // forge-io-antigravity/R4
    // forge-io-antigravity/R7
    [Fact]
    public async Task Stopping_a_run_withdraws_the_approval_request_it_was_waiting_on()
    {
        await using var harness = new Harness(workspace);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outside = Path.Combine(Path.GetTempPath(), "forge-antigravity-outside-card.txt");
        var agent = harness.Next();
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync("working");
            started.TrySetResult();
            await prompt.AskAsync("call-1", "Write outside", "edit", locations: new[] { new { path = outside } });
        };

        using var cancellation = new CancellationTokenSource();
        var run = harness.Channel.RunAsync(
            new AntigravityRunRequest("write it", null, null, Fresh: false),
            (request, token) =>
            {
                asked.TrySetResult();
                var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                token.Register(() =>
                {
                    withdrawn.TrySetResult();
                    decision.TrySetCanceled(token);
                });
                return new ValueTask<bool>(decision.Task);
            },
            progress: null,
            cancellation.Token);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await asked.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        await withdrawn.Task.WaitAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    // forge-io-antigravity/R4
    [Fact]
    public void An_antigravity_card_never_offers_a_directory_grant()
    {
        var outside = Path.Combine(Path.GetTempPath(), "forge-antigravity-outside.txt");
        var arguments = JsonSerializer.Serialize(new { path = outside });
        var delegated = new ApprovalRequest(AntigravityTool.Name, arguments, ToolSideEffect.Write, workspace, ToolCallScope.OutsideWorkspace);
        Assert.Null(OutsideDirectoryGrants.Offer(delegated));

        // The same card shape for a tool whose reach its arguments do bound still offers the directory.
        var ordinary = new ApprovalRequest("write", arguments, ToolSideEffect.Write, workspace, ToolCallScope.OutsideWorkspace);
        Assert.NotNull(OutsideDirectoryGrants.Offer(ordinary));
    }

    // forge-acp/R6: a provider-owned card never offers a directory grant either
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

    // forge-io-antigravity/R9
    [Fact]
    public async Task The_quota_reading_is_single_flight_throttled_and_a_failure_keeps_the_old_one()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var succeed = true;
        var processes = new ScriptedProcesses(_ => succeed
            ? release.Task.ContinueWith(_ => UsageResult(), TaskContinuationOptions.RunContinuationsAsynchronously)
            : Task.FromResult(new ProcessResult(1, string.Empty, "failed", 0, 6, false, false, ProcessEndReason.Exited, TimeSpan.Zero)));
        await using var harness = new Harness(workspace, runner: processes);

        var first = harness.Channel.RequestQuotaRefreshAsync(TestContext.Current.CancellationToken);
        var second = harness.Channel.RequestQuotaRefreshAsync(TestContext.Current.CancellationToken);
        await second;
        Assert.Null(harness.Channel.Quota);
        release.TrySetResult();
        await first;
        var reading = harness.Channel.Quota;
        Assert.NotNull(reading);
        Assert.Equal(1, processes.Calls);

        // Inside the throttle: the reading stands and no second process runs.
        await harness.Channel.RequestQuotaRefreshAsync(TestContext.Current.CancellationToken);
        Assert.Same(reading, harness.Channel.Quota);
        Assert.Equal(1, processes.Calls);

        // A forced read runs again; when it fails the previous reading is kept rather than cleared.
        succeed = false;
        Assert.Same(reading, await harness.Channel.ReadQuotaNowAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, processes.Calls);
    }

    // forge-io-antigravity/R7

    [Fact]
    public async Task An_agent_that_ignores_cancel_has_its_process_tree_stopped_and_the_next_run_reconnects()
    {
        await using var harness = new Harness(workspace, new AntigravityOptions
        {
            Executable = "agy",
            ClientVersion = "test",
            CancelGrace = TimeSpan.FromMilliseconds(300),
        });
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = harness.Next();
        agent.HonorCancel = false;
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync("working");
            started.TrySetResult();
            await prompt.WhenCancelledAsync();
        };

        using var cancellation = new CancellationTokenSource();
        var run = harness.Channel.RunAsync(
            new AntigravityRunRequest("work", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            cancellation.Token);
        await started.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        // The grace ran out, so the tree was killed: the next run starts a new process instead of reusing a dead one.
        var again = await harness.Channel.RunAsync(
            new AntigravityRunRequest("work again", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken);
        Assert.Equal("delegated work done", again.Text);
        Assert.Equal(2, harness.Agents.Count);
    }

    // forge-io-antigravity/R3

    [Fact]
    public async Task An_agent_that_dies_mid_prompt_fails_the_run_and_the_next_run_starts_a_new_one()
    {
        await using var harness = new Harness(workspace);
        harness.Next().CrashOnNextPrompt = true;

        await Assert.ThrowsAsync<AcpConnectionClosedException>(() => harness.Channel.RunAsync(
            new AntigravityRunRequest("work", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken));

        var result = await harness.Channel.RunAsync(
            new AntigravityRunRequest("work again", null, null, Fresh: false),
            InsideTheWorkspace,
            progress: null,
            TestContext.Current.CancellationToken);

        Assert.Equal("delegated work done", result.Text);
        Assert.Equal(2, harness.Agents.Count);
    }

    // forge-io-antigravity/R3

    [Fact]
    public async Task The_tool_answers_with_the_report_and_a_footnote_that_carries_the_usage()
    {
        await using var harness = new Harness(workspace);
        var tool = new AntigravityTool(harness.Channel, new DefaultApprovalPolicy(), approvals: null, defaults: null);

        var result = await tool.InvokeAsync(
            new ToolCall("call-1", AntigravityTool.Name, """{"task":"do the work"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.StartsWith("delegated work done", result.Text);
        Assert.Contains("[antigravity: gemini-4-neon high · end_turn · 120 in / 8 out (40 cached) · ", result.Text);
    }

    // forge-io-antigravity/R6

    [Fact]
    public async Task The_tool_turns_a_refused_model_into_an_error_the_model_can_act_on()
    {
        await using var harness = new Harness(workspace);
        var tool = new AntigravityTool(harness.Channel, new DefaultApprovalPolicy(), approvals: null, defaults: null);

        var result = await tool.InvokeAsync(
            new ToolCall("call-1", AntigravityTool.Name, """{"task":"do the work","model":"gpt-9"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("Unknown model 'gpt-9'", result.Text);
        Assert.Contains("gemini-4-neon", result.Text);
    }

    // forge-io-antigravity/R4

    [Fact]
    public async Task The_tool_puts_an_outside_action_on_the_sessions_card_and_reports_the_denial()
    {
        await using var harness = new Harness(workspace);
        var outside = Path.Combine(Path.GetTempPath(), "forge-antigravity-outside-edit.txt");
        var handler = new RecordingApprovalHandler(ApprovalDecision.Deny);
        var tool = new AntigravityTool(harness.Channel, new DefaultApprovalPolicy(), handler, defaults: null);
        harness.Next().PromptHandler = async prompt =>
        {
            await prompt.AskAsync("call-2", "Write outside", "edit", locations: new[] { new { path = outside } });
            await prompt.FinishAsync();
        };

        var result = await tool.InvokeAsync(
            new ToolCall("call-1", AntigravityTool.Name, """{"task":"write outside"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);

        Assert.Single(handler.Requests);
        Assert.Equal(AntigravityTool.Name, handler.Requests[0].ToolName);
        Assert.Equal(ToolCallScope.OutsideWorkspace, handler.Requests[0].Scope);
        Assert.Equal(ToolSideEffect.Write, handler.Requests[0].SideEffect);
        Assert.Contains("1 denied", result.Text);
    }

    // forge-io-antigravity/R4

    [Fact]
    public async Task The_tool_never_asks_about_work_inside_the_workspace()
    {
        await using var harness = new Harness(workspace);
        var handler = new RecordingApprovalHandler(ApprovalDecision.Allow);
        var tool = new AntigravityTool(harness.Channel, new DefaultApprovalPolicy(), handler, defaults: null);
        harness.Next().PromptHandler = async prompt =>
        {
            await prompt.AskAsync("call-1", "dotnet build", "execute", args: new { CommandLine = "dotnet build" });
            await prompt.FinishAsync();
        };

        await tool.InvokeAsync(
            new ToolCall("call-1", AntigravityTool.Name, """{"task":"build it"}"""),
            new ToolContext("session", workspace),
            TestContext.Current.CancellationToken);

        Assert.Empty(handler.Requests);
    }

    private static ValueTask<bool> InsideTheWorkspace(AntigravityPermissionRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(request.Scope == ToolCallScope.InsideWorkspace);

    /// <summary>One channel over its own scripted agents: every connection the channel opens gets a fresh peer.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        public Harness(string workspace, AntigravityOptions? options = null, IProcessRunner? runner = null)
        {
            Channel = new AntigravityChannel(
                options ?? new AntigravityOptions { Executable = "agy", ClientVersion = "test" },
                runner ?? new IdleProcesses(),
                workspace,
                (onMessage, _, cancellationToken) =>
                {
                    var agent = prepared.Count > 0 ? prepared.Dequeue() : new FakeAcpAgent();
                    Agents.Add(agent);
                    return AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, cancellationToken);
                });
        }

        private readonly Queue<FakeAcpAgent> prepared = new();

        public List<FakeAcpAgent> Agents { get; } = [];

        public AntigravityChannel Channel { get; }

        public FakeAcpAgent Current => Agents[^1];

        /// <summary>The peer the next connection gets, so a test can script it before the channel opens anything.</summary>
        public FakeAcpAgent Next()
        {
            var agent = new FakeAcpAgent();
            prepared.Enqueue(agent);
            return agent;
        }

        public async ValueTask DisposeAsync()
        {
            await Channel.DisposeAsync();
            foreach (var agent in Agents)
            {
                await agent.DisposeAsync();
            }

            while (prepared.Count > 0)
            {
                await prepared.Dequeue().DisposeAsync();
            }
        }
    }

    /// <summary>A process runner that answers <c>agy usage</c> the way the CLI does, counting the runs.</summary>
    private sealed class ScriptedProcesses(Func<ProcessRequest, Task<ProcessResult>> handler) : IProcessRunner
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return handler(request);
        }
    }

    private static ProcessResult UsageResult()
    {
        var json = AntigravityProtocolTests.UsageJson;
        return new ProcessResult(0, json, string.Empty, json.Length, 0, false, false, ProcessEndReason.Exited, TimeSpan.FromSeconds(6));
    }

    /// <summary>
    /// The process runner a channel gets when a test never wants one: <c>agy usage</c> answers "not started", which the quota
    /// reader turns into "no reading" without touching the network or the disk.
    /// </summary>
    private sealed class IdleProcesses : IProcessRunner
    {
        public Task<ProcessResult> ExecuteAsync(ProcessRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new ProcessResult(-1, string.Empty, "not started", 0, 0, false, false, ProcessEndReason.NotStarted, TimeSpan.Zero));
    }

    private sealed class RecordingApprovalHandler(ApprovalDecision decision) : IApprovalHandler
    {
        public List<ApprovalRequest> Requests { get; } = [];

        public ValueTask<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return ValueTask.FromResult(decision);
        }
    }
}
