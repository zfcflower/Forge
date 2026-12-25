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
/// concurrent root sessions on one shared host without cross-talk, tab close isolation, automatic disconnect
/// observation and reconnect serialization, tiered idle reclamation, isolated <c>session/load</c> replay discard,
/// mid-start handle disposal safety, exact permission attribution with unknown/missing rejection, concurrent probe +
/// title generation during an active turn, two-level cancel escalation, <c>/cd</c> + config/auth rolling invalidation,
/// FIFO prompt concurrency gating, and teardown exception isolation.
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

        SessionRuntime? runtimeA = new SessionRuntime(services, rowA);
        using var runtimeB = new SessionRuntime(services, rowB);
        try
        {
            var turnATask = runtimeA.RunTurnAsync("task for A", [], static _ => { }, ct);
            await aEntered.Task.WaitAsync(ct);
            var turnBTask = runtimeB.RunTurnAsync("task for B", [], static _ => { }, ct);
            await bEntered.Task.WaitAsync(ct);

            await turnATask;
            // Closing tab A while tab B is still mid-turn must NOT kill the shared ACP host or interrupt B.
            runtimeA.Dispose();
            runtimeA = null;
            allowBFinish.TrySetResult();
            await turnBTask;
        }
        finally
        {
            runtimeA?.Dispose();
        }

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
    public async Task Unexpected_client_disconnect_automatically_clears_handles_and_both_sessions_resume_on_reconnect()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var rowA = await store.CreateSessionAsync(root, "disconnect-a", ct);
        var rowB = await store.CreateSessionAsync(root, "disconnect-b", ct);

        await using var agent1 = new FakeAcpAgent();
        await using var agent2 = new FakeAcpAgent();
        var connectCount = 0;
        agent1.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"agent1-{prompt.SessionId}");
            await prompt.FinishAsync();
        };
        agent2.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"agent2-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        await using var host = new AcpHost(
            new AcpHostOptions { ProviderId = "acp-auto-disconnect", Command = "fake-agent", HostWorkingDirectory = root },
            connect: (onMessage, token) =>
            {
                var peer = Interlocked.Increment(ref connectCount) == 1 ? agent1 : agent2;
                return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
            });

        await using var handleA = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowA.Id, WorkingDirectory = root }, store);
        await using var handleB = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowB.Id, WorkingDirectory = root }, store);

        Assert.Equal("agent1-s-1", await RunHandlePromptAsync(handleA, "turn 1 A", ct));
        Assert.Equal("agent1-s-2", await RunHandlePromptAsync(handleB, "turn 1 B", ct));
        Assert.Equal("s-1", handleA.AgentSessionId);
        Assert.Equal("s-2", handleB.AgentSessionId);

        var aLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handleA.ConfigChanged += updated => { if (updated.Count == 0) aLost.TrySetResult(); };
        handleB.ConfigChanged += updated => { if (updated.Count == 0) bLost.TrySetResult(); };

        // Crash agent1 without calling KillClientAsync directly; ObserveClientClosedAsync must observe and clean up both handles.
        await agent1.CrashAsync();
        await Task.WhenAll(aLost.Task, bLost.Task).WaitAsync(ct);

        Assert.False(host.HasRunningClient);
        Assert.Null(handleA.AgentSessionId);
        Assert.Null(handleB.AgentSessionId);

        Assert.Equal("agent2-s-1", await RunHandlePromptAsync(handleA, "turn 2 A", ct));
        Assert.Equal("agent2-s-2", await RunHandlePromptAsync(handleB, "turn 2 B", ct));
        Assert.Equal(2, Volatile.Read(ref connectCount));
        Assert.Equal(
            ["s-1", "s-2"],
            agent2.Received
                .Where(static m => m.Method == "session/load")
                .Select(static m => m.Params.GetProperty("sessionId").GetString()!)
                .OrderBy(static id => id, StringComparer.Ordinal)
                .ToArray());
    }

    [Fact]
    public async Task Idle_reclamation_stops_process_while_preserving_provider_sessions_for_next_turn_resume()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var row = await store.CreateSessionAsync(root, "idle-reclaim", ct);

        await using var agent1 = new FakeAcpAgent();
        await using var agent2 = new FakeAcpAgent();
        var connectCount = 0;
        agent1.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"turn1-{prompt.SessionId}");
            await prompt.FinishAsync();
        };
        agent2.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"turn2-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        await using var host = new AcpHost(
            new AcpHostOptions
            {
                ProviderId = "acp-idle-reclaim",
                Command = "fake-agent",
                HostWorkingDirectory = root,
                IdleWithHandlesGrace = TimeSpan.Zero,
            },
            connect: (onMessage, token) =>
            {
                var peer = Interlocked.Increment(ref connectCount) == 1 ? agent1 : agent2;
                return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
            });

        await using var handle = host.OpenSession(new AcpSessionHandleOptions { SessionId = row.Id, WorkingDirectory = root }, store);
        var reclaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = false;
        handle.ConfigChanged += updated =>
        {
            if (updated.Count > 0)
            {
                Volatile.Write(ref armed, true);
            }
            else if (Volatile.Read(ref armed))
            {
                reclaimed.TrySetResult();
            }
        };

        Assert.Equal("turn1-s-1", await RunHandlePromptAsync(handle, "first", ct));
        await reclaimed.Task.WaitAsync(ct);

        Assert.False(host.HasRunningClient);
        Assert.Null(handle.AgentSessionId);
        var persisted = await store.GetAsync(row.Id, ct);
        Assert.NotNull(persisted);
        Assert.Equal("s-1", persisted!.AgentSessionId);

        var gen2 = await handle.StartPromptAsync(new ModelSettings("gemini-4-neon"), [new TextBlock("second")], ct);
        string reply2;
        try
        {
            var seg2 = await handle.NextSegmentAsync(ct);
            reply2 = string.Concat(seg2.Content.OfType<TextBlock>().Select(static b => b.Text));
            Assert.Equal("s-1", handle.AgentSessionId);
        }
        finally
        {
            handle.EndPrompt(gen2);
        }

        Assert.Equal("turn2-s-1", reply2);
        Assert.Equal(2, Volatile.Read(ref connectCount));
        var load = Assert.Single(agent2.Received, static m => m.Method == "session/load");
        Assert.Equal("s-1", load.Params.GetProperty("sessionId").GetString());
    }

    [Fact]
    public async Task Session_load_replay_discard_is_isolated_to_loading_handle_without_polluting_sibling_live_stream()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var rowA = await store.CreateSessionAsync(root, "replay-a", ct);
        var rowB = await store.CreateSessionAsync(root, "replay-b", ct);

        await using var agent1 = new FakeAcpAgent();
        await using var agent2 = new FakeAcpAgent();
        var connectCount = 0;
        var aStreamingLive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bLoadFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agent1.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"first-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        agent2.OnLoadSessionAsync = async loadedId =>
        {
            if (loadedId == "s-2")
            {
                await aStreamingLive.Task.WaitAsync(ct);
                await agent2.SendUpdateAsync("s-2", new
                {
                    sessionUpdate = "agent_message_chunk",
                    content = new { type = "text", text = "REPLAY-MUST-BE-DISCARDED" },
                });
                await agent2.SendUpdateAsync("s-2", new
                {
                    sessionUpdate = "tool_call",
                    toolCallId = "replay-tool",
                    title = "old tool",
                    kind = "read",
                    status = "pending",
                });
            }
        };

        agent2.PromptHandler = async prompt =>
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

        await using var host = new AcpHost(
            new AcpHostOptions { ProviderId = "acp-replay-iso", Command = "fake-agent", HostWorkingDirectory = root },
            connect: (onMessage, token) =>
            {
                var peer = Interlocked.Increment(ref connectCount) == 1 ? agent1 : agent2;
                return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
            });

        await using var rootA = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowA.Id, WorkingDirectory = root }, store);
        await using var rootB = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowB.Id, WorkingDirectory = root }, store);

        Assert.Equal("first-s-1", await RunHandlePromptAsync(rootA, "hi A", ct));
        Assert.Equal("first-s-2", await RunHandlePromptAsync(rootB, "hi B", ct));

        var aLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rootA.ConfigChanged += updated => { if (updated.Count == 0) aLost.TrySetResult(); };
        rootB.ConfigChanged += updated => { if (updated.Count == 0) bLost.TrySetResult(); };

        await agent1.CrashAsync();
        await Task.WhenAll(aLost.Task, bLost.Task).WaitAsync(ct);

        var taskA2 = RunHandlePromptAsync(rootA, "second A", ct);
        await aStreamingLive.Task.WaitAsync(ct);
        var taskB2 = RunHandlePromptAsync(rootB, "second B", ct);

        var replyA2 = await taskA2;
        var replyB2 = await taskB2;

        Assert.Equal(2, Volatile.Read(ref connectCount));
        Assert.Equal("live-A-before live-A-after", replyA2);
        Assert.Equal("fresh-B-turn2", replyB2);
        Assert.DoesNotContain("REPLAY-MUST-BE-DISCARDED", replyA2, StringComparison.Ordinal);
        Assert.DoesNotContain("REPLAY-MUST-BE-DISCARDED", replyB2, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Observe_client_closed_and_concurrent_reconnect_do_not_wipe_new_client_routes_or_session_id()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var rowA = await store.CreateSessionAsync(root, "race-a", ct);
        var rowB = await store.CreateSessionAsync(root, "race-b", ct);

        await using var agent1 = new FakeAcpAgent();
        await using var agent2 = new FakeAcpAgent();
        await using var agent3 = new FakeAcpAgent();
        var connectCount = 0;
        var connect2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connect3Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agent1.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"a1-{prompt.SessionId}");
            await prompt.FinishAsync();
        };
        agent2.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"a2-{prompt.SessionId}");
            await prompt.FinishAsync();
        };
        agent3.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"a3-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        AcpClient? client2 = null;
        await using var host = new AcpHost(
            new AcpHostOptions { ProviderId = "acp-disconnect-race", Command = "fake-agent", HostWorkingDirectory = root },
            connect: async (onMessage, token) =>
            {
                var attempt = Interlocked.Increment(ref connectCount);
                if (attempt == 1)
                {
                    return await AcpClient.ConnectAsync(agent1.ClientInput, agent1.ClientOutput, "test", onMessage, token);
                }

                if (attempt == 2)
                {
                    connect2Started.TrySetResult();
                    client2 = await AcpClient.ConnectAsync(agent2.ClientInput, agent2.ClientOutput, "test", onMessage, token);
                    return client2;
                }

                connect3Entered.TrySetResult();
                await releaseConnect3.Task.WaitAsync(token);
                return await AcpClient.ConnectAsync(agent3.ClientInput, agent3.ClientOutput, "test", onMessage, token);
            });

        await using var handleA = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowA.Id, WorkingDirectory = root }, store);
        await using var handleB = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowB.Id, WorkingDirectory = root }, store);

        Assert.Equal("a1-s-1", await RunHandlePromptAsync(handleA, "p1", ct));
        Assert.Equal("a1-s-2", await RunHandlePromptAsync(handleB, "p2", ct));

        // Interleaving 1: ObserveClientClosedAsync holds clientGate while notifying handleA; concurrent StartPromptAsync on
        // handleB must wait behind clientGate rather than creating client2 before old cleanup finishes.
        using var inClientLost = new ManualResetEventSlim(false);
        using var releaseClientLost = new ManualResetEventSlim(false);
        var pauseNextLoss = 1;
        handleA.ConfigChanged += updated =>
        {
            if (updated.Count == 0 && Interlocked.Exchange(ref pauseNextLoss, 0) == 1)
            {
                inClientLost.Set();
                releaseClientLost.Wait(ct);
            }
        };

        await agent1.CrashAsync();
        Assert.True(inClientLost.Wait(TimeSpan.FromSeconds(5), ct));

        var bReconnectTask = RunHandlePromptAsync(handleB, "b-after-agent1", ct);
        Assert.False(connect2Started.Task.IsCompleted);

        releaseClientLost.Set();
        var replyB2 = await bReconnectTask;
        Assert.Equal("a2-s-2", replyB2);
        Assert.Equal("s-2", handleB.AgentSessionId);

        // Interleaving 2: client2 drops, and handleB enters EnsureClientAsync for client3 while client2's
        // ObserveClientClosedAsync races behind clientGate. Old teardown must not wipe client3's route or session id.
        await agent2.CrashAsync();
        await client2!.Completion.WaitAsync(ct);

        var bThirdTask = RunHandlePromptAsync(handleB, "b-on-agent3", ct);
        await connect3Entered.Task.WaitAsync(ct);
        releaseConnect3.TrySetResult();

        var replyB3 = await bThirdTask;
        Assert.Equal("a3-s-2", replyB3);
        Assert.Equal("s-2", handleB.AgentSessionId);
        Assert.Equal(3, Volatile.Read(ref connectCount));
    }

    [Fact]
    public async Task Disposing_handle_mid_start_prompt_cancels_cleanly_without_leaving_orphan_route_or_session()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var rowA = await store.CreateSessionAsync(root, "mid-dispose-a", ct);
        var rowB = await store.CreateSessionAsync(root, "mid-dispose-b", ct);

        await using var agent = new FakeAcpAgent();
        var connectCount = 0;
        var secondNewSessionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondNewSession = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        agent.OnNewSessionAsync = async createdId =>
        {
            if (createdId == "s-2")
            {
                secondNewSessionEntered.TrySetResult();
                await releaseSecondNewSession.Task.WaitAsync(ct);
            }
        };
        agent.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"reply-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        await using var host = new AcpHost(
            new AcpHostOptions { ProviderId = "acp-mid-dispose", Command = "fake-agent", HostWorkingDirectory = root },
            connect: (onMessage, token) =>
            {
                Interlocked.Increment(ref connectCount);
                return AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token);
            });

        await using var handleA = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowA.Id, WorkingDirectory = root }, store);
        var handleB = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowB.Id, WorkingDirectory = root }, store);

        // Warm up host with handleA (s-1).
        Assert.Equal("reply-s-1", await RunHandlePromptAsync(handleA, "warm", ct));

        // Start prompt on handleB; pause deterministically while session/new for s-2 is in flight, then dispose handleB.
        var startBTask = handleB.StartPromptAsync(new ModelSettings("gemini-4-neon"), "will be disposed", ct);
        await secondNewSessionEntered.Task.WaitAsync(ct);

        await handleB.DisposeAsync();
        releaseSecondNewSession.TrySetResult();

        var startException = await Assert.ThrowsAnyAsync<Exception>(() => startBTask);
        Assert.True(
            startException is ObjectDisposedException or OperationCanceledException,
            $"Expected ObjectDisposedException or OperationCanceledException, got {startException.GetType().Name}: {startException.Message}");
        Assert.Null(handleB.AgentSessionId);
        Assert.True(handleB.IsDisposed);
        Assert.Equal(1, host.HandleCount);
        Assert.Null(await store.GetAsync(rowB.Id, ct));

        // Externally verify no orphan route for s-2 exists on the shared host: a permission request for s-2 must be cancelled.
        var orphanDecision = await agent.RequestPermissionAsync(
            "s-2",
            new { toolCallId = "orphan-1", title = "orphan edit", kind = "edit", status = "pending" },
            [new { optionId = "allow", name = "Allow", kind = "allow_once" }, new { optionId = "deny", name = "Deny", kind = "reject_once" }]);
        Assert.Null(orphanDecision);

        // Sibling handleA stays healthy on the same shared connection.
        Assert.Equal("reply-s-1", await RunHandlePromptAsync(handleA, "still healthy", ct));
        Assert.Equal(1, Volatile.Read(ref connectCount));
    }

    [Fact]
    public async Task Stale_client_session_load_cannot_commit_after_host_reconnects_and_next_turn_recovers_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var rowA = await store.CreateSessionAsync(root, "stale-load-a", ct);
        var rowB = await store.CreateSessionAsync(root, "stale-load-b", ct);
        await store.SaveAsync(
            new ProviderSession(rowA.Id, "acp-stale-load", "s-stored-a", AcpPaths.Normalize(root), null, null, null, DateTimeOffset.UtcNow),
            ct);

        await using var agent1 = new FakeAcpAgent();
        await using var agent2 = new FakeAcpAgent();
        var connectCount = 0;
        agent1.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"agent1-{prompt.SessionId}");
            await prompt.FinishAsync();
        };
        agent2.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"agent2-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        await using var host = new AcpHost(
            new AcpHostOptions { ProviderId = "acp-stale-load", Command = "fake-agent", HostWorkingDirectory = root },
            connect: (onMessage, token) =>
            {
                var peer = Interlocked.Increment(ref connectCount) == 1 ? agent1 : agent2;
                return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
            });

        await using var handleA = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowA.Id, WorkingDirectory = root }, store);
        await using var handleB = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowB.Id, WorkingDirectory = root }, store);

        // Warm agent1 with handleB (s-1).
        Assert.Equal("agent1-s-1", await RunHandlePromptAsync(handleB, "warm B", ct));

        // Pause handleA right after LoadSessionAsync("s-stored-a") adopts config on agent1, right before EnsureSessionAsync
        // commits agentSessionId and registers the route for agent1.
        using var pausedBeforeCommit = new ManualResetEventSlim(false);
        using var releaseCommit = new ManualResetEventSlim(false);
        var pauseOnce = 1;
        handleA.ConfigChanged += updated =>
        {
            if (updated.Count > 0 && Interlocked.Exchange(ref pauseOnce, 0) == 1)
            {
                pausedBeforeCommit.Set();
                releaseCommit.Wait(ct);
            }
        };

        var bLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handleB.ConfigChanged += updated => { if (updated.Count == 0) bLost.TrySetResult(); };

        var staleStartTask = handleA.StartPromptAsync(new ModelSettings("gemini-4-neon"), "prompt on dying client", ct);
        Assert.True(pausedBeforeCommit.Wait(TimeSpan.FromSeconds(5), ct));

        // While handleA is paused mid-session-commit, agent1 crashes and handleB reconnects the host to healthy agent2.
        await agent1.CrashAsync();
        await bLost.Task.WaitAsync(ct);
        Assert.Equal("agent2-s-1", await RunHandlePromptAsync(handleB, "reconnect B", ct));
        Assert.Equal(2, Volatile.Read(ref connectCount));

        // Release handleA; committing stale agent1's loaded session onto agent2 must fail without polluting agent2.
        releaseCommit.Set();
        await Assert.ThrowsAsync<AcpConnectionClosedException>(() => staleStartTask);
        Assert.Null(handleA.AgentSessionId);

        // Externally verify no stale route for s-stored-a was registered on agent2.
        var stalePermDecision = await agent2.RequestPermissionAsync(
            "s-stored-a",
            new { toolCallId = "stale-perm-1", title = "stale edit", kind = "edit", status = "pending" },
            [new { optionId = "allow", name = "Allow", kind = "allow_once" }, new { optionId = "deny", name = "Deny", kind = "reject_once" }]);
        Assert.Null(stalePermDecision);

        // Next turn on handleA must cleanly load s-stored-a onto healthy agent2 and succeed without disturbing handleB.
        Assert.Equal("agent2-s-stored-a", await RunHandlePromptAsync(handleA, "recovered A", ct));
        Assert.Equal("s-stored-a", handleA.AgentSessionId);
        Assert.Contains(agent2.Received, static m => m.Method == "session/load" && m.Params.GetProperty("sessionId").GetString() == "s-stored-a");
        Assert.Equal("agent2-s-1", await RunHandlePromptAsync(handleB, "still healthy B", ct));
        Assert.Equal(2, Volatile.Read(ref connectCount));
    }

    [Fact]
    public async Task Stale_client_session_new_cannot_persist_or_poison_handle_after_host_reconnects()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var store = new SqliteSessionStore(root);
        var rowA = await store.CreateSessionAsync(root, "stale-new-a", ct);
        var rowB = await store.CreateSessionAsync(root, "stale-new-b", ct);

        await using var agent1 = new FakeAcpAgent();
        await using var agent2 = new FakeAcpAgent();
        var connectCount = 0;
        agent1.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"agent1-{prompt.SessionId}");
            await prompt.FinishAsync();
        };
        agent2.PromptHandler = async prompt =>
        {
            await prompt.ChunkAsync($"agent2-{prompt.SessionId}");
            await prompt.FinishAsync();
        };

        await using var host = new AcpHost(
            new AcpHostOptions { ProviderId = "acp-stale-new", Command = "fake-agent", HostWorkingDirectory = root },
            connect: (onMessage, token) =>
            {
                var peer = Interlocked.Increment(ref connectCount) == 1 ? agent1 : agent2;
                return AcpClient.ConnectAsync(peer.ClientInput, peer.ClientOutput, "test", onMessage, token);
            });

        await using var handleA = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowA.Id, WorkingDirectory = root }, store);
        await using var handleB = host.OpenSession(new AcpSessionHandleOptions { SessionId = rowB.Id, WorkingDirectory = root }, store);

        // Warm agent1 with handleB (s-1).
        Assert.Equal("agent1-s-1", await RunHandlePromptAsync(handleB, "warm B", ct));

        // Pause handleA right after NewSessionAsync creates s-2 on agent1 (before SaveStateAsync).
        using var pausedBeforeSave = new ManualResetEventSlim(false);
        using var releaseSave = new ManualResetEventSlim(false);
        var pauseOnce = 1;
        handleA.ConfigChanged += updated =>
        {
            if (updated.Count > 0 && Interlocked.Exchange(ref pauseOnce, 0) == 1)
            {
                pausedBeforeSave.Set();
                releaseSave.Wait(ct);
            }
        };

        var bLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handleB.ConfigChanged += updated => { if (updated.Count == 0) bLost.TrySetResult(); };

        var staleStartTask = handleA.StartPromptAsync(new ModelSettings("gemini-4-neon"), "new session on dying client", ct);
        Assert.True(pausedBeforeSave.Wait(TimeSpan.FromSeconds(5), ct));

        // Crash agent1 and reconnect handleB onto healthy agent2 before handleA finishes StartNewSessionAsync.
        await agent1.CrashAsync();
        await bLost.Task.WaitAsync(ct);
        Assert.Equal("agent2-s-1", await RunHandlePromptAsync(handleB, "reconnect B", ct));
        Assert.Equal(2, Volatile.Read(ref connectCount));

        // Release handleA: StartNewSessionAsync must reject the stale client without persisting s-2 or leaving state behind.
        releaseSave.Set();
        await Assert.ThrowsAsync<AcpConnectionClosedException>(() => staleStartTask);
        Assert.Null(handleA.AgentSessionId);
        Assert.Null(await store.GetAsync(rowA.Id, ct));

        var orphanDecision = await agent2.RequestPermissionAsync(
            "s-2",
            new { toolCallId = "stale-new-perm", title = "stale edit", kind = "edit", status = "pending" },
            [new { optionId = "allow", name = "Allow", kind = "allow_once" }, new { optionId = "deny", name = "Deny", kind = "reject_once" }]);
        Assert.Null(orphanDecision);

        // Next turn on handleA creates a fresh session on healthy agent2 (s-2, distinct from handleB's loaded s-1) and completes cleanly.
        Assert.Equal("agent2-s-2", await RunHandlePromptAsync(handleA, "fresh A on agent2", ct));
        Assert.Equal("s-2", handleA.AgentSessionId);
        Assert.Single(agent2.Received, static m => m.Method == "session/new");
        Assert.Equal("agent2-s-1", await RunHandlePromptAsync(handleB, "still healthy B", ct));
        Assert.Equal(2, Volatile.Read(ref connectCount));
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

        await runtimeA.RunTurnAsync("in dir1", [], static _ => { }, ct);
        var moved = await runtimeA.MoveWorkingDirectoryAsync(dir2, ct);
        Assert.Equal(dir2, moved);

        var bTurnTask = runtimeB.RunTurnAsync("keep running during invalidate", [], static _ => { }, ct);
        await bInFlight.Task.WaitAsync(ct);

        pool.Invalidate("acp");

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
    public async Task Dispose_async_notifies_all_handles_and_disposes_client_even_when_subscriber_throws()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(root);
        await using var agent = new FakeAcpAgent();
        AcpClient? capturedClient = null;
        await using var pool = new AcpHostPool(_ => async (onMessage, token) =>
        {
            capturedClient = await AcpClient.ConnectAsync(agent.ClientInput, agent.ClientOutput, "test", onMessage, token);
            return capturedClient;
        });

        var options = new AcpHostOptions
        {
            ProviderId = "acp-dispose-safe",
            Command = "fake-agent",
            HostWorkingDirectory = root,
        };
        var host = pool.GetOrCreate(options);
        await using var handleA = host.OpenSession(new AcpSessionHandleOptions { SessionId = "disp-a", WorkingDirectory = root });
        await using var handleB = host.OpenSession(new AcpSessionHandleOptions { SessionId = "disp-b", WorkingDirectory = root });

        Assert.Equal("delegated work done", await RunHandlePromptAsync(handleA, "hello A", ct));
        Assert.Equal("delegated work done", await RunHandlePromptAsync(handleB, "hello B", ct));
        Assert.NotNull(capturedClient);
        Assert.False(capturedClient!.IsClosed);

        // First handle's subscriber throws during OnClientLost; second handle must still be notified AND client must still be disposed.
        var handleBNotified = false;
        handleA.ConfigChanged += _ => throw new InvalidOperationException("subscriber failed during teardown");
        handleB.ConfigChanged += updated => { if (updated.Count == 0) handleBNotified = true; };

        await host.DisposeAsync();

        Assert.True(host.IsDisposed);
        Assert.True(handleBNotified);
        Assert.Null(handleA.AgentSessionId);
        Assert.Null(handleB.AgentSessionId);
        Assert.True(capturedClient.IsClosed);
        Assert.True(capturedClient.Completion.IsCompletedSuccessfully);
        Assert.Equal("The ACP connection was closed.", capturedClient.ClosedError?.Message);
        Assert.False(pool.TryGetMatching(options, out _));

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

        await providerServices.AuthenticateAcpAgentAsync(connected, "sso", ct);
        Assert.Equal(1, Volatile.Read(ref connectCount));

        var probeAfterAuth = await providerServices.ProbeAcpProviderAsync(connected, ct);
        Assert.True(probeAfterAuth.Ok);
        Assert.Equal(2, Volatile.Read(ref connectCount));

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
