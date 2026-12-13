using System.Runtime.CompilerServices;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.App.Agents;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// The signal a delivered message waits on (forge-app "@ 会话提及与授权"): one idle signal per tab, completed by every busy
/// source - the tab's own turn, its queued messages draining, the turn-start gate, a handover, a sub-agent finishing - because
/// the delivery's wait is event-driven and never expires: a busy source that raises nothing would be a delivery that waits for
/// good. Driven through the composer and the agent-event surface on a real runtime (scripted provider, real store, real
/// loop), so what is asserted is the state a waiting delivery reads.
/// </summary>
[Collection("forge-app-ui")]
public sealed class SessionTurnSignalTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-turn-signal-");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public Task A_turn_that_ends_completes_the_signal_a_delivery_waits_on() =>
        SharedUi.RunAsync(async () =>
        {
            var store = TempDirectories.Sessions(directory);
            var root = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "root session"),
                CancellationToken.None);
            var provider = new GatedProvider();
            var runtime = new SessionRuntime(
                new AgentRuntimeServices(
                    ProviderFactory: _ => provider,
                    HostClient: null,
                    Store: store,
                    Catalog: store,
                    Todos: TempDirectories.Todos(directory),
                    Model: new ModelSettings("test-model")),
                root);
            using var http = new HttpClient();
            var tab = new SessionWorkspaceViewModel(
                root with { Id = "draft-1", ParentSessionId = root.Id, ChildDriver = AgentSessionKinds.ChildDriverUser },
                runtime,
                checkpoints: null,
                store,
                new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
                agentSession: new AgentSessionLaunch(root, Ordinal: 1, IsDraft: true, Forge.Core.Prompts.BuiltInAgents.Worker))
            {
                // Nothing fires behind an assertion unless the case asks for it.
                AutoResumeDelay = TimeSpan.FromMinutes(5),
            };

            try
            {
                // An idle tab asks for nothing: a delivery reads this and runs its turn at once.
                Assert.True(tab.IdleSignal.IsCompleted);

                tab.Draft = "first message";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(tab.IsRunning);

                // A delivery arriving now waits on this task; it must stay pending for exactly as long as the turn runs.
                var signal = tab.IdleSignal;
                Assert.False(signal.IsCompleted);

                provider.Release();
                await signal.WaitAsync(TimeSpan.FromMinutes(1));

                Assert.False(tab.IsRunning);
                Assert.True(tab.IdleSignal.IsCompleted);
            }
            finally
            {
                // A failed assertion must not leave the gated request hanging: the turn is stopped and everything released here.
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task The_tabs_own_queue_drains_before_the_signal_a_delivery_waits_on_completes() =>
        SharedUi.RunAsync(async () =>
        {
            var (store, provider, tab) = await NewTabAsync();
            try
            {
                // A turn runs and the tab's own queue holds a message behind it: both are busy sources, and neither is a
                // turn-end signal on its own - the old wait polled for exactly this state.
                tab.Draft = "first message";
                tab.SendCommand.Execute(null);
                await provider.FirstRequest.Task.WaitAsync(TimeSpan.FromMinutes(1));
                tab.Draft = "queued message";
                tab.QueueCommand.Execute(null);
                Assert.True(tab.HasQueued);

                var signal = tab.IdleSignal;
                Assert.False(signal.IsCompleted);

                provider.Release();
                await signal.WaitAsync(TimeSpan.FromMinutes(1));
                // The drain pulses at every boundary on its way out - the queue emptying, the queued turn starting, that
                // turn ending - and a delivery looks again after each one, reading the state and taking the next signal
                // in the same UI-thread stretch. That loop is the seam's own wait, and it must reach the drained tab
                // rather than get stuck behind its queue.
                while (!tab.IsAutomationIdle)
                {
                    await tab.IdleSignal.WaitAsync(TimeSpan.FromMinutes(1));
                }

                Assert.False(tab.IsRunning);
                Assert.False(tab.HasQueued);
                Assert.True(tab.IdleSignal.IsCompleted);
            }
            finally
            {
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_handover_that_ends_completes_the_signal_a_delivery_waits_on() =>
        SharedUi.RunAsync(async () =>
        {
            var (store, provider, tab) = await NewTabAsync();
            try
            {
                // A handover is a busy state that runs no turn and ends no turn: without the pulse a delivery would wait
                // for good - the busy source the old timer re-check existed for.
                tab.IsHandingOver = true;
                var signal = tab.IdleSignal;
                Assert.False(signal.IsCompleted);

                tab.IsHandingOver = false;
                await signal.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(tab.IsAutomationIdle);
                Assert.True(tab.IdleSignal.IsCompleted);
            }
            finally
            {
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task The_turn_start_gate_completes_the_signal_a_delivery_waits_on() =>
        SharedUi.RunAsync(async () =>
        {
            var (store, provider, tab) = await NewTabAsync();
            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnGate = async _ =>
            {
                gateEntered.TrySetResult();
                await gateRelease.Task;
                return TurnRejection.None;
            };
            try
            {
                tab.Draft = "gated message";
                tab.SendCommand.Execute(null);
                await gateEntered.Task.WaitAsync(TimeSpan.FromMinutes(1));

                // The gate is a busy source while it reads: no turn runs yet, so only its own pulse can wake a delivery.
                var signal = tab.IdleSignal;
                Assert.False(signal.IsCompleted);

                gateRelease.TrySetResult();
                await signal.WaitAsync(TimeSpan.FromMinutes(1));
            }
            finally
            {
                gateRelease.TrySetResult();
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_sub_agent_that_finishes_completes_the_signal_a_delivery_waits_on() =>
        SharedUi.RunAsync(async () =>
        {
            var (store, provider, tab) = await NewTabAsync();
            var at = DateTimeOffset.UtcNow;
            try
            {
                // A running sub-agent is a busy state without a turn of this tab: the delivery waits on the same signal
                // and is woken by the child's finish, not by a timer.
                tab.OnAgentEvent(new AgentSubAgentStarted("root", "Worker-1", "Worker", "Do the thing.", "test-model", "Worker-1-session", at));
                Pump();
                var signal = tab.IdleSignal;
                Assert.False(signal.IsCompleted);

                tab.OnAgentEvent(new AgentSubAgentFinished("Worker-1", SubAgentStatus.Completed, TokenUsage.Empty, TimeSpan.FromMinutes(1), null, at.AddMinutes(1)));
                Pump();
                await signal.WaitAsync(TimeSpan.FromMinutes(1));
                Assert.True(tab.IsAutomationIdle);
                Assert.True(tab.IdleSignal.IsCompleted);
            }
            finally
            {
                provider.Release();
                tab.Dispose();
                store.Dispose();
            }
        });

    [Fact]
    public Task A_turn_tools_log_names_each_retrieval_count_and_the_requested_ranges() =>
        SharedUi.RunAsync(async () =>
        {
            var captured = new CapturingLoggerFactory();
            using var logging = ForgeLog.Use(captured);
            var store = TempDirectories.Sessions(directory);
            var session = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "retrieval log"),
                CancellationToken.None);
            var seq = await store.AppendAsync(session.Id, ChatMessage.User("stored message"), null, CancellationToken.None);
            var ledger = TempDirectories.Own(directory, new SqliteTurnLedgerStore(directory));
            var opened = new TurnLedgerBegin(
                session.Id, 7, "stored task", "test", "test-model", "Root", 0, seq, DateTimeOffset.UnixEpoch);
            await ledger.BeginAsync(opened, CancellationToken.None);
            await ledger.CompleteAsync(
                new TurnLedgerCompletion(
                    session.Id,
                    7,
                    TurnLedgerStatus.Settled,
                    "stored answer needle",
                    new TurnEvidence([], [], [], [], seq, seq),
                    seq,
                    DateTimeOffset.UnixEpoch.AddSeconds(1)),
                CancellationToken.None);

            var provider = new RetrievalProvider(seq);
            var metricsStore = new FakeTurnMetricsStore();
            var recorder = new TurnMetricsRecorder(metricsStore);
            await recorder.Probed;
            var runtime = new SessionRuntime(
                new AgentRuntimeServices(
                    ProviderFactory: _ => provider,
                    HostClient: null,
                    Store: store,
                    Catalog: store,
                    Todos: TempDirectories.Todos(directory),
                    Model: new ModelSettings("test-model"))
                {
                    TurnLedger = ledger,
                },
                session);
            using var http = new HttpClient();
            var tab = new SessionWorkspaceViewModel(
                session,
                runtime,
                checkpoints: null,
                store,
                new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
                instrumentSources: new RetrievalLogSources(recorder, metricsStore, ledger))
            {
                AutoResumeDelay = TimeSpan.FromMinutes(5),
            };
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tab.TurnCompleted += _ => completed.TrySetResult();

            try
            {
                tab.Draft = "read the previous turn";
                tab.SendCommand.Execute(null);
                await completed.Task.WaitAsync(TimeSpan.FromMinutes(1));
            }
            finally
            {
                tab.Dispose();
                runtime.Dispose();
                await recorder.DisposeAsync();
                store.Dispose();
            }

            var line = Assert.Single(captured.Records, record =>
                record.Category == "usage" && record.Message.StartsWith("turn tools", StringComparison.Ordinal));
            var fields = line.Message.IndexOf("context_reads=", StringComparison.Ordinal);
            Assert.True(fields >= 0, line.Message);
            Assert.Equal(
                "context_reads=1 history_reads=1 search_reads=1 read_ranges=t:7-7,s:1-1 reply_chars=4 has_folded=false elided_count=0",
                line.Message[fields..]);
        });

    [Fact]
    public Task Turn_tools_log_and_receipt_record_reply_chars_folded_state_elided_count_failures_and_ctx() =>
        SharedUi.RunAsync(async () =>
        {
            var captured = new CapturingLoggerFactory();
            using var logging = ForgeLog.Use(captured);
            var store = TempDirectories.Sessions(directory);
            var session = await ((ISessionCatalog)store).CreateAsync(
                new SessionCreate(directory, "elision and failure telemetry"),
                CancellationToken.None);
            var ledger = TempDirectories.Own(directory, new SqliteTurnLedgerStore(directory));

            const string finalReply = "Finished with 2 failures and elided batches.";
            var provider = new FailureAndElisionProvider(finalReply);
            var metricsStore = new FakeTurnMetricsStore();
            var recorder = new TurnMetricsRecorder(metricsStore);
            await recorder.Probed;
            var runtime = new SessionRuntime(
                new AgentRuntimeServices(
                    ProviderFactory: _ => provider,
                    HostClient: null,
                    Store: store,
                    Catalog: store,
                    Todos: TempDirectories.Todos(directory),
                    Model: new ModelSettings("test-model"))
                {
                    TurnLedger = ledger,
                    FileTools = [new TelemetryFailTool(), new TelemetryShellFailTool(), new TelemetryBigDumpTool()],
                    Compaction = () => new CompactionSettings(Enabled: true, TriggerPercent: 85, KeepRecentTurns: 1, EmergencyPercent: 85),
                    ContextWindow = _ => 12_000,
                },
                session);
            using var http = new HttpClient();
            var tab = new SessionWorkspaceViewModel(
                session,
                runtime,
                checkpoints: null,
                store,
                new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
                instrumentSources: new RetrievalLogSources(recorder, metricsStore, ledger))
            {
                AutoResumeDelay = TimeSpan.FromMinutes(5),
            };
            var turn1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var turn2Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var turnCount = 0;
            tab.TurnCompleted += _ =>
            {
                if (Interlocked.Increment(ref turnCount) == 1)
                {
                    turn1Done.TrySetResult();
                }
                else
                {
                    turn2Done.TrySetResult();
                }
            };

            try
            {
                // Run Turn 1 and fold it so Turn 2's first request starts with a compacted block (has_folded=true).
                tab.Draft = "setup turn one";
                tab.SendCommand.Execute(null);
                await turn1Done.Task.WaitAsync(TimeSpan.FromMinutes(1));
                await ledger.MarkFoldedAsync(session.Id, 1, CancellationToken.None);

                tab.Draft = "run big dumps and failing tools";
                tab.SendCommand.Execute(null);
                await turn2Done.Task.WaitAsync(TimeSpan.FromMinutes(1));
            }
            finally
            {
                tab.Dispose();
                runtime.Dispose();
                await recorder.DisposeAsync();
                store.Dispose();
            }

            var line = Assert.Single(captured.Records, record =>
                record.Category == "usage" && record.Message.StartsWith("turn tools", StringComparison.Ordinal)
                && record.Message.Contains("turn=2 ", StringComparison.Ordinal));
            Assert.Contains($"reply_chars={finalReply.Length}", line.Message, StringComparison.Ordinal);
            Assert.Contains("has_folded=true", line.Message, StringComparison.Ordinal);
            const string elidedMarker = "elided_count=";
            var elidedPos = line.Message.IndexOf(elidedMarker, StringComparison.Ordinal);
            Assert.True(elidedPos >= 0, line.Message);
            var elidedCount = int.Parse(line.Message[(elidedPos + elidedMarker.Length)..], System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(elidedCount > 0, $"Expected elided_count > 0, got {line.Message}");

            var settledRow = await ledger.GetAsync(session.Id, 2, CancellationToken.None);
            Assert.NotNull(settledRow);
            Assert.Equal(2, settledRow.FailedCalls);
            Assert.NotNull(settledRow.ContextPercent);
            var receipt = Forge.Core.Agents.ManagedContext.RenderReceipt(settledRow);
            Assert.Contains("\"failed_calls\":2", receipt, StringComparison.Ordinal);
            Assert.Contains($"\"ctx\":\"{settledRow.ContextPercent}%\"", receipt, StringComparison.Ordinal);
        });

    /// <summary>One live tab on a gated provider: the shape the first test builds, shared by the busy-source cases.</summary>
    private async Task<(SqliteSessionStore Store, GatedProvider Provider, SessionWorkspaceViewModel Tab)> NewTabAsync()
    {
        var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "root session"),
            CancellationToken.None);
        var provider = new GatedProvider();
        var runtime = new SessionRuntime(
            new AgentRuntimeServices(
                ProviderFactory: _ => provider,
                HostClient: null,
                Store: store,
                Catalog: store,
                Todos: TempDirectories.Todos(directory),
                Model: new ModelSettings("test-model")),
            root);
        using var http = new HttpClient();
        var tab = new SessionWorkspaceViewModel(
            root with { Id = "draft-1", ParentSessionId = root.Id, ChildDriver = AgentSessionKinds.ChildDriverUser },
            runtime,
            checkpoints: null,
            store,
            new ProviderServices(Path.Combine(directory, "settings.json"), directory, http),
            agentSession: new AgentSessionLaunch(root, Ordinal: 1, IsDraft: true, Forge.Core.Prompts.BuiltInAgents.Worker))
        {
            // Nothing fires behind an assertion unless the case asks for it.
            AutoResumeDelay = TimeSpan.FromMinutes(5),
        };

        return (store, provider, tab);
    }

    /// <summary>Drains the dispatcher, which the coalescer posts the queued agent events to.</summary>
    private static void Pump()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>Requests each retrieval tool in its own batch so the logged read-range order is deterministic.</summary>
    private sealed class RetrievalProvider(long seq) : IChatProvider
    {
        private int calls;

        public string Id => "scripted-retrieval";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var message = Interlocked.Increment(ref calls) switch
            {
                1 => new ChatMessage(MessageRole.Assistant,
                    [new ToolCallBlock("context-call", ReadSessionTool.Name, """{"scope":"turns","fromTurn":7,"toTurn":7}""")]),
                2 => new ChatMessage(MessageRole.Assistant,
                    [new ToolCallBlock("history-call", ReadSessionTool.Name, $$"""{"fromSeq":{{seq}},"toSeq":{{seq}}}""")]),
                3 => new ChatMessage(MessageRole.Assistant,
                    [new ToolCallBlock("search-call", SearchSessionTool.Name, """{"query":"needle","scope":"turns"}""")]),
                _ => new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
            };
            foreach (var text in message.Content.OfType<TextBlock>())
            {
                yield return new TextDelta(text.Text);
            }

            var stop = message.Content.OfType<ToolCallBlock>().Any() ? StopReason.ToolUse : StopReason.EndTurn;
            yield return new MessageCompleted(message, TokenUsage.Empty, stop);
        }
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        public List<(string Category, string Message)> Records { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerFactory owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                lock (owner.Records)
                {
                    owner.Records.Add((category, formatter(state, exception)));
                }
            }
        }
    }

    private sealed class RetrievalLogSources(
        TurnMetricsRecorder recorder,
        ITurnMetricsStore metrics,
        ITurnLedgerStore ledger) : ISessionInstrumentSources
    {
        private readonly EmptySessionInstrumentSources empty = EmptySessionInstrumentSources.Instance;

        public bool McpFailed() => empty.McpFailed();

        public event Action? McpStateChanged
        {
            add { }
            remove { }
        }

        public ModelMetadata ModelMetadata(string modelId, string? providerId = null) => empty.ModelMetadata(modelId, providerId);

        public string? PromptCacheTtl(string? providerId) => empty.PromptCacheTtl(providerId);

        public Task<SessionTurnHistory> TurnHistoryAsync(string sessionId, CancellationToken ct, int? maxTurnExclusive = null) =>
            empty.TurnHistoryAsync(sessionId, ct, maxTurnExclusive);

        public TurnMetricsRecorder? TurnMetricsRecorder => recorder;

        public ITurnMetricsStore? TurnMetrics => metrics;

        public ITurnLedgerStore? TurnLedger => ledger;
    }

    /// <summary>Answers the first request only when the test lets it go, so the turn is genuinely in flight while it runs.</summary>
    private sealed class GatedProvider : IChatProvider
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the first request arrived: the turn has started and is waiting for this answer.</summary>
        public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "gated";

        public void Release() => release.TrySetResult();

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            FirstRequest.TrySetResult();
            await release.Task.WaitAsync(ct);
            yield return new TextDelta("done");
            yield return new MessageCompleted(
                new ChatMessage(MessageRole.Assistant, [new TextBlock("done")]),
                TokenUsage.Empty,
                StopReason.EndTurn);
        }
    }

    private sealed class FailureAndElisionProvider(string reply) : IChatProvider
    {
        private int calls;

        public string Id => "scripted-telemetry";

        public async IAsyncEnumerable<ChatStreamEvent> StreamAsync(
            ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            var message = Interlocked.Increment(ref calls) switch
            {
                1 => new ChatMessage(MessageRole.Assistant, [new TextBlock("setup turn one done")]),
                2 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c1", "telemetry_fail", "{}")]),
                3 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c2", "shell", """{"command":"false"}""")]),
                4 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c3", "telemetry_dump", """{"n":3}""")]),
                5 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c4", "telemetry_dump", """{"n":4}""")]),
                6 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c5", "telemetry_dump", """{"n":5}""")]),
                7 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c6", "telemetry_dump", """{"n":6}""")]),
                8 => new ChatMessage(MessageRole.Assistant, [new ToolCallBlock("c7", "telemetry_dump", """{"n":7}""")]),
                _ => new ChatMessage(MessageRole.Assistant, [new TextBlock(reply)]),
            };
            foreach (var text in message.Content.OfType<TextBlock>())
            {
                yield return new TextDelta(text.Text);
            }

            var stop = message.Content.OfType<ToolCallBlock>().Any() ? StopReason.ToolUse : StopReason.EndTurn;
            yield return new MessageCompleted(message, TokenUsage.Empty, stop);
        }
    }

    private sealed class TelemetryFailTool : ITool
    {
        public ToolDefinition Definition { get; } = new("telemetry_fail", "returns an error", "{}");
        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;
        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("error result", IsError: true));
    }

    private sealed class TelemetryShellFailTool : ITool
    {
        public ToolDefinition Definition { get; } = new("shell", "shell stub", """{"type":"object","properties":{"command":{"type":"string"}}}""");
        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;
        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult("[--- exit: 2 · duration: 5ms ---]\nshell failed"));
    }

    private sealed class TelemetryBigDumpTool : ITool
    {
        public ToolDefinition Definition { get; } = new("telemetry_dump", "big output", """{"type":"object","properties":{"n":{"type":"integer"}}}""");
        public ToolSideEffect SideEffect => ToolSideEffect.ReadOnly;
        public ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct) =>
            ValueTask.FromResult(new ToolResult(call.ArgumentsJson + " " + new string('d', 12_000)));
    }
}