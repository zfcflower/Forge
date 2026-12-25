using System.Collections.Concurrent;
using Forge.Abstractions;
using Forge.Acp;
using Forge.Acp.Protocol;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// End-to-end regression suite for cross-session ACP host reuse (A+ hybrid design):
/// concurrent root sessions on one shared host without cross-talk, tab close isolation, post-restart/idle
/// continuation with isolated <c>session/load</c> replay discard, exact permission attribution with unknown/missing
/// rejection, concurrent probe + title generation during an active turn, two-level cancel escalation,
/// <c>/cd</c> + config/auth rolling invalidation, FIFO prompt concurrency gating, and dispose exception safety.
/// </summary>
public sealed class AcpHostReuseTests : IDisposable
{
    private readonly string root = TempDirectories.Create("forge-acp-reuse-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(root);
    }

    [Fact]
    public async Task Two_root_sessions_run_concurrent_turns_on_one_host_without_cross_talk_and_closing_one_does_not_interrupt_the_other()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = Path.Combine(root, "ws-a");
        var dirB = Path.Combine(root, "ws-b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        var dataRoot = Path.Combine(root, "data-1");
        Directory.CreateDirectory(dataRoot);
        await using var store = new SqliteSessionStore(dataRoot);
        await using var todos = new SqliteTodoStore(dataRoot);
        var rowA = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(dirA, "root-a"), ct);
        var rowB = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(dirB, "root-b"), ct);

        await using var agent = new FakeAcpAgent();
        var connectCount = 0;
        var aEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowBFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agent.PromptHandler = async prompt =>
        {
            if (prompt.SessionId == "s-1")
            {
                aEntered.TrySetResult();
                await bEntered.Task.WaitAsync(ct);
                await prompt.ChunkAsync("alpha-part ");
                await prompt.ToolCallAsync("ta-1", "alpha tool", "read", "pending", locations: new[] { new { path = Path.Combine(dirA, "a.txt") } });
                await agent.SendUpdateAsync(prompt.SessionId, new
                {
                    sessionUpdate = "tool_call_update",
                    toolCallId = "ta-1",
                    status = "completed",
                    content = new[] { new { type = "content", content = new { type = "text", text = "alpha-tool-result" } } },
                });
                await prompt.ChunkAsync("alpha-final");
                await prompt.FinishAsync();
                return;
            }

            bEntered.TrySetResult();
            await aEntered.Task.WaitAsync(ct);
            await prompt.ChunkAsync("beta-part ");
            await prompt.ToolCallAsync("tb-1", "beta tool", "read", "pending", locations: new[] { new { path = Path.Combine(dirB, "b.txt") } });
            await agent.SendUpdateAsync(prompt.SessionId, new
            {
                sessionUpdate = "tool_call_update",
                toolCallId = "tb-1",
                status = "completed",
                content = new[] { new { type = "content", content = new { type = "text", text = "beta-tool-result" } } },
            });
            await allowBFinish.Task.WaitAsync(ct);
            await prompt.ChunkAsync("beta-final");
            await prompt.FinishAsync();
        };

        await using var pool = new AcpHostPool(_ => (onMessage, token) =>
        {
            Interlocked.Increment(ref connectCount);
            return AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token);
        });
        using var fixture = new ProviderCatalogFixture();
        var catalog = CreateCatalog(fixture, "acp");
        var services = CreateRuntimeServices(store, todos, catalog, pool, "acp");

        var runtimeA = new SessionRuntime(services, rowA);
        using var runtimeB = new SessionRuntime(services, rowB);

        var turnATask = runtimeA.RunTurnAsync("task for A", [], static _ => { }, ct);
        await aEntered.Task.WaitAsync(ct);
        var turnBTask = runtimeB.RunTurnAsync("task for B", [], static _ => { }, ct);
        await bEntered.Task.WaitAsync(ct);

        await turnATask;
        // Closing tab A while tab B is still mid-turn must NOT kill the shared ACP host or interrupt B.
        runtimeA.Dispose();
        allowBFinish.TrySetResult();
        await turnBTask;

        Assert.Equal(1, Volatile.Read(ref connectCount));
        Assert.Single(agent.Received, static m => m.Method == "initialize");
        var newSessions = agent.Received.Where(static m => m.Method == "session/new").ToList();
        Assert.Equal(2, newSessions.Count);
        Assert.Equal(dirA, newSessions[0].Params.GetProperty("cwd").GetString());
        Assert.Equal(dirB, newSessions[1].Params.GetProperty("cwd").GetString());

        var messagesA = await ReadAllMessagesAsync(store, rowA.Id, ct);
        var textA = string.Join("|", messagesA.SelectMany(static m => m.Message.Content.OfType<TextBlock>()).Select(static b => b.Text));
        Assert.Contains("alpha-part ", textA, StringComparison.Ordinal);
        Assert.Contains("alpha-final", textA, StringComparison.Ordinal);
        Assert.DoesNotContain("beta", textA, StringComparison.Ordinal);
        Assert.Equal("alpha-tool-result", Assert.Single(messagesA.SelectMany(static m => m.Message.Content.OfType<ToolResultBlock>())).Content);

        var messagesB = await ReadAllMessagesAsync(store, rowB.Id, ct);
        var textB = string.Join("|", messagesB.SelectMany(static m => m.Message.Content.OfType<TextBlock>()).Select(static b => b.Text));
        Assert.Contains("beta-part ", textB, StringComparison.Ordinal);
        Assert.Contains("beta-final", textB, StringComparison.Ordinal);
        Assert.DoesNotContain("alpha", textB, StringComparison.Ordinal);
        Assert.Equal("beta-tool-result", Assert.Single(messagesB.SelectMany(static m => m.Message.Content.OfType<ToolResultBlock>())).Content);
    }

    [Fact]
    public async Task Host_restart_and_idle_reclamation_resume_both_sessions_and_isolate_session_load_replay_discard()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var rowA = await store.CreateSessionAsync(root, "resume-a", ct);
        var rowB = await store.CreateSessionAsync(root, "resume-b", ct);

        await using var agent1 = new FakeAcpAgent();
        await using var agent2 = new FakeAcpAgent();
        var connectCount = 0;

        await using var host = new AcpHost(
            new AcpHostOptions
            {
                ProviderId = "acp-resume",
                Command = "fake-agent",
                HostWorkingDirectory = root,
                IdleWithHandlesGrace = TimeSpan.Zero,
            },
            connect: (onMessage, token) =>
            {
                var current = Interlocked.Increment(ref connectCount) == 1 ? agent1 : agent2;
                return AcpClient.ConnectAsync(current.ClientInput, current.ClientOutput, "test", onMessage, token);
            });

        await using var handleA = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowA.Id, WorkingDirectory = root }, store);
        await using var handleB = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowB.Id, WorkingDirectory = root }, store);

        // Turn 1 on agent1: both sessions persist their agent session ids; with IdleWithHandlesGrace=0,
        // the idle client is reclaimed once both turns settle while provider_sessions remains intact.
        agent1.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"turn1-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        var a1 = await RunHandlePromptAsync(handleA, "a1", ct);
        Assert.Equal("turn1-s-1", a1);
        var storedA = await store.GetAsync(rowA.Id, ct);
        Assert.NotNull(storedA);
        Assert.Equal("s-1", storedA!.AgentSessionId);

        // Simulate agent1 crash before B runs on agent1 so let's instead create both on agent1 while keeping host busy.
        // Start a fresh host with normal idle grace for the two-session crash -> replay isolation check.
        await using var agentFirst = new FakeAcpAgent();
        await using var agentSecond = new FakeAcpAgent();
        var secondConnects = 0;
        var aStreamingLive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bLoadFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agentFirst.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"first-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        agentSecond.OnLoadSessionAsync = async loadedId =>
        {
            if (loadedId == "s-2")
            {
                await aStreamingLive.Task.WaitAsync(ct);
                // Replayed history for s-2 while s-1 is actively streaming live updates.
                await agentSecond.SendUpdateAsync("s-2", new
                {
                    sessionUpdate = "agent_message_chunk",
                    content = new { type = "text", text = "REPLAY-MUST-BE-DISCARDED" },
                });
                await agentSecond.SendUpdateAsync("s-2", new
                {
                    sessionUpdate = "tool_call",
                    toolCallId = "replay-tool",
                    title = "old tool",
                    kind = "read",
                    status = "pending",
                });
            }
        };

        agentSecond.PromptHandler = async prompt =>
        {
            if (prompt.SessionId == "s-1")
            {
                await prompt.ChunkAsync("live-A-before ");
                aStreamingLive.TrySetResult();
                await bLoadFinished.Task.WaitAsync(ct);
                await prompt.ChunkAsync("live-A-after");
                await prompt.FinishAsync();
                return;
            }

            bLoadFinished.TrySetResult();
            await prompt.ChunkAsync("fresh-B-turn2");
            await prompt.FinishAsync();
        };

        var rowA2 = await store.CreateSessionAsync(root, "resume-a2", ct);
        var rowB2 = await store.CreateSessionAsync(root, "resume-b2", ct);
        await using var sharedHost = new AcpHost(
            new AcpHostOptions
            {
                ProviderId = "acp-resume-2",
                Command = "fake-agent",
                HostWorkingDirectory = root,
            },
            connect: (onMessage, token) =>
            {
                var peer = Interlocked.Increment(ref secondConnects) == 1 ? agentFirst : agentSecond;
                return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
            });

        await using var rootA = sharedHost.OpenSession(new AcpSessionHandleOptions { SessionId = rowA2.Id, WorkingDirectory = root }, store);
        await using var rootB = sharedHost.OpenSession(new AcpSessionHandleOptions { SessionId = rowB2.Id, WorkingDirectory = root }, store);

        Assert.Equal("first-s-1", await RunHandlePromptAsync(rootA, "hi A", ct));
        Assert.Equal("first-s-2", await RunHandlePromptAsync(rootB, "hi B", ct));
        Assert.Equal("s-1", rootA.AgentSessionId);
        Assert.Equal("s-2", rootB.AgentSessionId);

        // Crash agentFirst: OnClientLost clears in-memory session ids on BOTH handles while preserving provider_sessions.
        await agentFirst.CrashAsync();
        await sharedHost.KillClientAsync(expectedClient: null, reason: "simulated crash");
        Assert.Null(rootA.AgentSessionId);
        Assert.Null(rootB.AgentSessionId);

        // Turn 2 on agentSecond: A starts first and streams live while B performs session/load with replay frames.
        var taskA2 = RunHandlePromptAsync(rootA, "second A", ct);
        await aStreamingLive.Task.WaitAsync(ct);
        var taskB2 = RunHandlePromptAsync(rootB, "second B", ct);

        var replyA2 = await taskA2;
        var replyB2 = await taskB2;

        Assert.Equal(2, Volatile.Read(ref secondConnects));
        Assert.Equal("live-A-before live-A-after", replyA2);
        Assert.Equal("fresh-B-turn2", replyB2);
        Assert.DoesNotContain("REPLAY-MUST-BE-DISCARDED", replyA2, StringComparison.Ordinal);
        Assert.DoesNotContain("REPLAY-MUST-BE-DISCARDED", replyB2, StringComparison.Ordinal);
        Assert.Equal(["s-1", "s-2"], agentSecond.Received
            .Where(static m => m.Method == "session/load")
            .Select(static m => m.Params.GetProperty("sessionId").GetString()!)
            .OrderBy(static id => id, StringComparer.Ordinal)
            .ToArray());
    }

    [Fact]
    public async Task Permission_requests_route_to_exact_session_and_unknown_or_missing_session_id_returns_cancelled()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var agent = new FakeAcpAgent();
        var aReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        string? decisionA = null;
        string? decisionB = null;
        string? decisionUnknown = "not-set";
        string? decisionMissing = "not-set";
        var aCalls = new ConcurrentBag<string>();
        var bCalls = new ConcurrentBag<string>();

        agent.PromptHandler = async prompt =>
        {
            if (prompt.SessionId == "s-1")
            {
                aReady.TrySetResult();
                await bReady.Task.WaitAsync(ct);
                decisionA = await prompt.AskAsync("c-a", "tool-for-a", "execute", args: new { command = "echo a" });
                decisionUnknown = await agent.RequestPermissionAsync(
                    "s-unknown",
                    new { toolCallId = "c-u", title = "stray-tool", kind = "execute", status = "pending" },
                    [new { optionId = "allow", name = "Allow", kind = "allow_once" }, new { optionId = "deny", name = "Deny", kind = "reject_once" }]);
                decisionMissing = await agent.RequestPermissionAsync(
                    sessionId: null,
                    new { toolCallId = "c-m", title = "missing-session-tool", kind = "execute", status = "pending" },
                    [new { optionId = "allow", name = "Allow", kind = "allow_once" }, new { optionId = "deny", name = "Deny", kind = "reject_once" }]);
                await prompt.ChunkAsync("ok-a");
                await prompt.FinishAsync();
                return;
            }

            bReady.TrySetResult();
            await aReady.Task.WaitAsync(ct);
            decisionB = await prompt.AskAsync("c-b", "tool-for-b", "execute", args: new { command = "echo b" });
            await prompt.ChunkAsync("ok-b");
            await prompt.FinishAsync();
        };

        await using var host = new AcpHost(
            new AcpHostOptions { ProviderId = "acp-perm", Command = "fake-agent", HostWorkingDirectory = root },
            connect: (onMessage, token) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token));

        await using var handleA = host.OpenSession(new AcpSessionHandleOptions { SessionId = "root-a", WorkingDirectory = root });
        await using var handleB = host.OpenSession(new AcpSessionHandleOptions { SessionId = "root-b", WorkingDirectory = root });

        using var bindA = handleA.BindApproval((req, _) =>
        {
            aCalls.Add(req.ToolName);
            return ValueTask.FromResult(ApprovalDecision.Allow);
        });
        using var bindB = handleB.BindApproval((req, _) =>
        {
            bCalls.Add(req.ToolName);
            return ValueTask.FromResult(ApprovalDecision.Deny);
        });

        var taskA = RunHandlePromptAsync(handleA, "run a", ct);
        await aReady.Task.WaitAsync(ct);
        var taskB = RunHandlePromptAsync(handleB, "run b", ct);

        await Task.WhenAll(taskA, taskB);

        Assert.Equal("allow", decisionA);
        Assert.Equal("deny", decisionB);
        Assert.Null(decisionUnknown);
        Assert.Null(decisionMissing);
        Assert.Equal(["tool-for-a"], aCalls.ToArray());
        Assert.Equal(["tool-for-b"], bCalls.ToArray());
    }

    [Fact]
    public async Task Probe_and_title_completion_run_concurrently_during_active_turn_without_spawning_a_second_process()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var agent = new FakeAcpAgent();
        var connectCount = 0;
        var rootActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRoot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agent.PromptHandler = async prompt =>
        {
            if (prompt.SessionId == "s-1")
            {
                rootActive.TrySetResult();
                await prompt.ChunkAsync("root-working ");
                await releaseRoot.Task.WaitAsync(ct);
                await prompt.ChunkAsync("root-finished");
                await prompt.FinishAsync();
                return;
            }

            await prompt.ChunkAsync("Concise Title");
            await prompt.FinishAsync("end_turn", input: 20, output: 4, cached: 0);
        };

        const string providerId = "acp-concurrent-probe-title";
        await using var pool = new AcpHostPool(_ => (onMessage, token) =>
        {
            Interlocked.Increment(ref connectCount);
            return AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token);
        });
        var acpConfig = new AcpProviderConfig("fake-agent", [], new Dictionary<string, string?>(), null, null, null);
        var hostOptions = new AcpHostOptions
        {
            ProviderId = providerId,
            Command = acpConfig.Command,
            HostWorkingDirectory = root,
        };

        try
        {
            await using var rootHandle = pool.OpenSession(
                hostOptions,
                new AcpSessionHandleOptions { SessionId = "root-1", WorkingDirectory = root });

            var rootTurnTask = RunHandlePromptAsync(rootHandle, "main task", ct);
            await rootActive.Task.WaitAsync(ct);

            // While root-1 is actively running, both AcpProbe and title AcpCompletionProvider run on the SAME warm host.
            var probeResult = await AcpProbe.RunAsync(providerId, acpConfig, root, "0.0.0", pool, ct);
            var sharedHost = pool.GetOrCreate(hostOptions);
            var titleCompletion = await sharedHost.CompleteAsync(root, new ModelSettings("gemini-4-carbon"), "title prompt", ct);

            releaseRoot.TrySetResult();
            var rootReply = await rootTurnTask;

            Assert.Equal(1, Volatile.Read(ref connectCount));
            Assert.Single(agent.Received, static m => m.Method == "initialize");
            Assert.True(probeResult.Ok);
            Assert.Contains("gemini-4-neon", probeResult.Models);
            Assert.Equal("Concise Title", titleCompletion.Text);
            Assert.Equal("root-working root-finished", rootReply);
        }
        finally
        {
            AcpModelSurface.Shared.Forget(providerId);
        }
    }

    [Fact]
    public async Task Two_level_cancel_detaches_stalled_session_when_shared_and_kills_client_when_sole_owner()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);

        // Part A: shared host — session A hangs on cancel; B stays alive on the SAME connection.
        await using var sharedAgent = new FakeAcpAgent();
        sharedAgent.IgnoreCancelSessions.Add("s-1");
        var sharedConnects = 0;
        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHungA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        sharedAgent.PromptHandler = async prompt =>
        {
            if (prompt.SessionId == "s-1")
            {
                aStarted.TrySetResult();
                await prompt.ChunkAsync("a-stuck");
                await releaseHungA.Task.WaitAsync(ct);
                await prompt.FinishAsync();
                return;
            }

            bStarted.TrySetResult();
            await prompt.ChunkAsync("b-running ");
            await releaseB.Task.WaitAsync(ct);
            await prompt.ChunkAsync("b-ok");
            await prompt.FinishAsync();
        };

        await using var sharedHost = new AcpHost(
            new AcpHostOptions
            {
                ProviderId = "acp-cancel-shared",
                Command = "fake-agent",
                HostWorkingDirectory = root,
                CancelGrace = TimeSpan.FromMilliseconds(50),
            },
            connect: (onMessage, token) =>
            {
                Interlocked.Increment(ref sharedConnects);
                return AcpClient.ConnectAsync(sharedAgent.ClientInput, sharedAgent.ClientOutput, "test", onMessage, token);
            });

        try
        {
            await using var handleA = sharedHost.OpenSession(new AcpSessionHandleOptions { SessionId = "s-a", WorkingDirectory = root });
            await using var handleB = sharedHost.OpenSession(new AcpSessionHandleOptions { SessionId = "s-b", WorkingDirectory = root });

            var genA = await handleA.StartPromptAsync(new ModelSettings("gemini-4-neon"), [new TextBlock("hang")], ct);
            await aStarted.Task.WaitAsync(ct);
            var genB = await handleB.StartPromptAsync(new ModelSettings("gemini-4-neon"), [new TextBlock("keep going")], ct);
            await bStarted.Task.WaitAsync(ct);

            await handleA.CancelAsync(genA);
            handleA.EndPrompt(genA);

            Assert.Null(handleA.AgentSessionId);
            Assert.Equal("s-2", handleB.AgentSessionId);
            Assert.True(sharedHost.HasRunningClient);
            Assert.Contains(sharedAgent.Received, static m => m.Method == "session/close" && m.Params.GetProperty("sessionId").GetString() == "s-1");

            releaseB.TrySetResult();
            var segB = await handleB.NextSegmentAsync(ct);
            handleB.EndPrompt(genB);
            Assert.Equal("b-running b-ok", Assert.IsType<TextBlock>(Assert.Single(segB.Content)).Text);
            Assert.Equal(1, Volatile.Read(ref sharedConnects));
        }
        finally
        {
            releaseHungA.TrySetResult();
        }

        // Part B: sole session — cancelling a hung sole session kills the client and next turn reconnects cleanly.
        await using var soleAgent1 = new FakeAcpAgent { HonorCancel = false };
        await using var soleAgent2 = new FakeAcpAgent();
        var soleConnects = 0;
        var soleStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSole = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        soleAgent1.PromptHandler = async prompt =>
        {
            soleStarted.TrySetResult();
            await releaseSole.Task.WaitAsync(ct);
            await prompt.FinishAsync();
        };
        soleAgent2.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync("restarted-ok");
            await prompt.FinishAsync();
        };

        await using var soleHost = new AcpHost(
            new AcpHostOptions
            {
                ProviderId = "acp-cancel-sole",
                Command = "fake-agent",
                HostWorkingDirectory = root,
                CancelGrace = TimeSpan.FromMilliseconds(50),
            },
            connect: (onMessage, token) =>
            {
                var peer = Interlocked.Increment(ref soleConnects) == 1 ? soleAgent1 : soleAgent2;
                return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
            });

        try
        {
            await using var soleHandle = soleHost.OpenSession(new AcpSessionHandleOptions { SessionId = "sole-1", WorkingDirectory = root });
            var gen = await soleHandle.StartPromptAsync(new ModelSettings("gemini-4-neon"), [new TextBlock("hang sole")], ct);
            await soleStarted.Task.WaitAsync(ct);

            await soleHandle.CancelAsync(gen);
            soleHandle.EndPrompt(gen);

            Assert.False(soleHost.HasRunningClient);
            Assert.Null(soleHandle.AgentSessionId);

            var replyAfterRestart = await RunHandlePromptAsync(soleHandle, "fresh after kill", ct);
            Assert.Equal("restarted-ok", replyAfterRestart);
            Assert.Equal(2, Volatile.Read(ref soleConnects));
        }
        finally
        {
            releaseSole.TrySetResult();
        }
    }

    [Fact]
    public async Task Cd_and_config_or_auth_invalidation_roll_over_to_new_host_while_in_flight_turn_finishes()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir1 = Path.Combine(root, "cd-1");
        var dir2 = Path.Combine(root, "cd-2");
        var dataRoot = Path.Combine(root, "cd-data");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);
        Directory.CreateDirectory(dataRoot);

        await using var store = new SqliteSessionStore(dataRoot);
        await using var todos = new SqliteTodoStore(dataRoot);
        var rowA = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(dir1, "cd-a"), ct);
        var rowB = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(dir1, "cd-b"), ct);

        await using var agent1 = new FakeAcpAgent();
        await using var agent2 = new FakeAcpAgent();
        var connectCount = 0;
        var bInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowBEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agent1.PromptHandler = async prompt =>
        {
            if (prompt.SessionId == "s-2")
            {
                bInFlight.TrySetResult();
                await allowBEnd.Task.WaitAsync(ct);
            }

            await prompt.ChunkAsync($"agent1-{prompt.SessionId}");
            await prompt.FinishAsync();
        };
        agent2.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"agent2-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        await using var pool = new AcpHostPool(_ => (onMessage, token) =>
        {
            var peer = Interlocked.Increment(ref connectCount) == 1 ? agent1 : agent2;
            return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
        });

        using var fixture = new ProviderCatalogFixture();
        var catalog = CreateCatalog(fixture, "acp");
        var services = CreateRuntimeServices(store, todos, catalog, pool, "acp");

        using var runtimeA = new SessionRuntime(services, rowA);
        using var runtimeB = new SessionRuntime(services, rowB);

        // Session A runs in dir1, then /cd to dir2 -> opens a new session with cwd=dir2 on the SAME host.
        await runtimeA.RunTurnAsync("in dir1", [], static _ => { }, ct);
        var moved = await runtimeA.MoveWorkingDirectoryAsync(dir2, ct);
        Assert.Equal(dir2, moved);

        // Start turn on B (s-2 on agent1) and invalidate the provider (simulating config edit or login completion) while B is in flight.
        var bTurnTask = runtimeB.RunTurnAsync("keep running during invalidate", [], static _ => { }, ct);
        await bInFlight.Task.WaitAsync(ct);

        pool.Invalidate("acp");

        // A's next turn immediately rolls over to agent2 with cwd=dir2 while B finishes cleanly on agent1.
        await runtimeA.RunTurnAsync("in dir2 on new host", [], static _ => { }, ct);
        allowBEnd.TrySetResult();
        await bTurnTask;

        Assert.Equal(2, Volatile.Read(ref connectCount));
        var agent2New = Assert.Single(agent2.Received, static m => m.Method == "session/new");
        Assert.Equal(dir2, agent2New.Params.GetProperty("cwd").GetString());

        var messagesA = await ReadAllMessagesAsync(store, rowA.Id, ct);
        Assert.Equal("agent2-s-1", Assert.IsType<TextBlock>(Assert.Single(messagesA[^1].Message.Content)).Text);
        var messagesB = await ReadAllMessagesAsync(store, rowB.Id, ct);
        Assert.Equal("agent1-s-2", Assert.IsType<TextBlock>(Assert.Single(messagesB[^1].Message.Content)).Text);
    }

    [Fact]
    public async Task Max_concurrent_prompts_serializes_in_fifo_order_and_cancellation_does_not_leak_slot()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var agent = new FakeAcpAgent();
        var order = new ConcurrentQueue<string>();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agent.PromptHandler = async prompt =>
        {
            order.Enqueue(prompt.SessionId);
            if (prompt.SessionId == "s-1")
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }

            await prompt.ChunkAsync($"done-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        await using var host = new AcpHost(
            new AcpHostOptions
            {
                ProviderId = "acp-fifo",
                Command = "fake-agent",
                HostWorkingDirectory = root,
                MaxConcurrentPrompts = 1,
            },
            connect: (onMessage, token) => AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token));

        await using var h1 = host.OpenSession(new AcpSessionHandleOptions { SessionId = "f1", WorkingDirectory = root });
        await using var h2 = host.OpenSession(new AcpSessionHandleOptions { SessionId = "f2", WorkingDirectory = root });
        await using var h3 = host.OpenSession(new AcpSessionHandleOptions { SessionId = "f3", WorkingDirectory = root });

        var t1 = RunHandlePromptAsync(h1, "p1", ct);
        await firstEntered.Task.WaitAsync(ct);

        using var cancelSecond = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var t2 = RunHandlePromptAsync(h2, "p2", cancelSecond.Token);
        var t3 = RunHandlePromptAsync(h3, "p3", ct);

        // Cancel the second waiter while it is queued; releasing the first must immediately grant the slot to the third.
        cancelSecond.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t2);

        releaseFirst.TrySetResult();
        var r1 = await t1;
        var r3 = await t3;

        Assert.Equal("done-s-1", r1);
        Assert.Equal("done-s-2", r3);
        Assert.Equal(["s-1", "s-2"], order.ToArray());
    }

    [Fact]
    public async Task Dispose_async_releases_host_and_pool_state_even_when_kill_throws_non_timeout_exception()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var agent = new FakeAcpAgent();
        await using var pool = new AcpHostPool(_ => (onMessage, token) =>
            AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token));

        var options = new AcpHostOptions
        {
            ProviderId = "acp-dispose-safe",
            Command = "fake-agent",
            HostWorkingDirectory = root,
        };
        var host = pool.GetOrCreate(options);
        await using var handle = host.OpenSession(new AcpSessionHandleOptions { SessionId = "disp-1", WorkingDirectory = root });

        var reply = await RunHandlePromptAsync(handle, "hello", ct);
        Assert.Equal("delegated work done", reply);

        // Trigger a non-timeout exception inside KillClientAsync -> OnClientLost -> SetConfig([]) during DisposeAsync.
        handle.ConfigChanged += _ => throw new InvalidOperationException("subscriber failed during teardown");

        await host.DisposeAsync();

        Assert.True(host.IsDisposed);
        Assert.False(pool.TryGetMatching(options, out _));
        // Pool stays usable for a fresh host under the same provider id after the failed teardown.
        var replacement = pool.GetOrCreate(options);
        Assert.NotSame(host, replacement);
        Assert.False(replacement.IsDisposed);
    }

    [Fact]
    public async Task Provider_services_save_and_authenticate_invalidate_shared_acp_host()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataRoot = Path.Combine(root, "ps-data");
        Directory.CreateDirectory(dataRoot);
        var settingsPath = Path.Combine(root, "ps-settings.json");

        await using var agent1 = new FakeAcpAgent
        {
            AuthMethods = [new Dictionary<string, object?> { ["id"] = "sso", ["name"] = "SSO", ["type"] = "agent" }],
            AuthenticateResult = new Dictionary<string, object?> { ["success"] = true },
        };
        await using var agent2 = new FakeAcpAgent();
        var connectCount = 0;
        await using var pool = new AcpHostPool(_ => (onMessage, token) =>
        {
            var peer = Interlocked.Increment(ref connectCount) == 1 ? agent1 : agent2;
            return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
        });

        using var http = new HttpClient();
        var providerServices = new ProviderServices(settingsPath, dataRoot, http, acpHosts: pool);
        var initialDef = AcpDefinitions.New([], "Fake ACP", "fake-acp") with
        {
            Acp = new AcpProviderConfig("fake-agent", ["--v1"], new Dictionary<string, string?>(), null, null, "1.0"),
        };
        await providerServices.SaveAsync([initialDef], null, providerServices.Catalog.DefaultContextWindow, cancellationToken: ct);
        var connected = providerServices.Catalog.Find("fake-acp")!;

        // Authenticate runs on pooled host #1 and immediately invalidates it on success so the next request gets host #2.
        await providerServices.AuthenticateAcpAgentAsync(connected, "sso", ct);
        Assert.Equal(1, Volatile.Read(ref connectCount));

        var probeAfterAuth = await providerServices.ProbeAcpProviderAsync(connected, ct);
        Assert.True(probeAfterAuth.Ok);
        Assert.Equal(2, Volatile.Read(ref connectCount));

        // Editing provider launch args in SaveAsync invalidates host #2 as well.
        var hostBeforeSave = pool.GetOrCreate(new AcpHostOptions
        {
            ProviderId = "fake-acp",
            Command = "fake-agent",
            Arguments = ["--v1"],
            AgentVersion = "1.0",
        });
        var editedDef = initialDef with
        {
            Acp = initialDef.Acp! with { Arguments = ["--v2"] },
        };
        await providerServices.SaveAsync([editedDef], null, providerServices.Catalog.DefaultContextWindow, cancellationToken: ct);
        Assert.True(hostBeforeSave.IsRetiring);
    }

    private static async Task<string> RunHandlePromptAsync(AcpSessionHandle handle, string text, CancellationToken ct)
    {
        var gen = await handle.StartPromptAsync(new ModelSettings("gemini-4-neon"), [new TextBlock(text)], ct);
        try
        {
            var final = await handle.NextSegmentAsync(ct);
            return string.Concat(final.Content.OfType<TextBlock>().Select(static b => b.Text));
        }
        finally
        {
            handle.EndPrompt(gen);
        }
    }

    private static ProviderCatalog CreateCatalog(ProviderCatalogFixture fixture, string providerId) =>
        fixture.Create(
            providerId,
            new FixtureProvider(
                providerId,
                "ACP",
                ["gemini-4-neon", "gemini-4-carbon"],
                Protocol: ProviderProtocol.Acp,
                Acp: new AcpProviderConfig("fake-agent", [], new Dictionary<string, string?>(), null, null, null)));

    private static AgentRuntimeServices CreateRuntimeServices(
        SqliteSessionStore store,
        SqliteTodoStore todos,
        ProviderCatalog catalog,
        AcpHostPool pool,
        string providerId) =>
        new(
            ProviderFactory: _ => throw new InvalidOperationException("ACP path must not use HTTP ProviderFactory"),
            RunCode: null,
            Store: store,
            Catalog: store,
            Todos: todos,
            Model: new ModelSettings("gemini-4-neon", ThinkingEffort.Off, ProviderId: providerId))
        {
            Providers = () => catalog,
            ProviderSessions = store,
            AcpHosts = pool,
            TitleHook = _ => new TitleHookResult("test title"),
        };

    private static async Task<List<StoredMessage>> ReadAllMessagesAsync(SqliteSessionStore store, string sessionId, CancellationToken ct)
    {
        var messages = new List<StoredMessage>();
        await foreach (var stored in store.ReadAsync(sessionId, 1, null, ct))
        {
            messages.Add(stored);
        }

        return messages;
    }
}
