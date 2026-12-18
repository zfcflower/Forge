using System.Collections.Frozen;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Abstractions.Logging;
using Forge.Core.Prompts;

namespace Forge.Core.Agents;

/// <summary>What one agent run produced: its final assistant text and the usage accumulated so far.</summary>
public sealed record AgentRunResult(string Text, TokenUsage Usage, StopReason Stop);


/// <summary>Everything the loop needs; assembled once by <see cref="AgentHost"/> and shared by all agents.</summary>
public sealed record AgentLoopServices(
    Func<ModelSettings, IChatProvider> Providers,
    ToolSurface Tools,
    IApprovalPolicy Policy,
    IApprovalHandler? ApprovalHandler,
    ISessionStore? Store,
    ISessionCatalog? Sessions,
    IArtifactStore? Artifacts,
    IContextCompactor Compactor,
    ITokenCounter TokenCounter,
    AgentOptions Options,
    IReadOnlyList<string> SubAgentToolNames,
    Func<string, string?>? DynamicContext,
    Action<FirstRequestCacheReport>? CacheDiagnostics = null,
    IWorkingTreeChanges? WorkingTree = null,
    ISessionWriteJournal? SessionWrites = null,
    Func<AgentDefinition, ModelSettings?>? ModelFallback = null);

/// <summary>
/// Usage of the first model request an instance made in this process, with how its session's context began. It answers
/// whether an inherited context really hit the provider cache and whether a proxy forwards <c>cache_control</c>.
/// </summary>
public sealed record FirstRequestCacheReport(
    string SessionId,
    string AgentId,
    SessionOrigin? Origin,
    string ProviderId,
    string Model,
    TokenUsage Usage)
{
    /// <summary>The line written to the diagnostics trace: a fixed tag and key=value pairs.</summary>
    public override string ToString() =>
        string.Concat(
            "[cache] first-request session=", SessionId,
            " agent=", AgentId,
            " origin=", Origin?.ToString() ?? "unknown",
            " provider=", ProviderId,
            " model=", Model,
            " input=", Usage.InputTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " cache_read=", Usage.CacheReadTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " cache_write=", Usage.CacheWriteTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
            " output=", Usage.OutputTokens.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>
/// Drives one agent: stream the model turn, emit deltas, persist the assistant message, approve and run
/// the tool calls, write one tool message per turn. Read-only calls of a turn run concurrently; anything
/// with a side effect runs alone, in call order. The loop also owns the host-wide bound on how many
/// agents are actively running, holding one permit per agent only while that agent does its own work.
/// A sub-agent run is steered at its tool-batch boundaries: the calls that have not started are answered
/// as skipped and the instruction becomes the next user message; pending follow-ups keep a run alive
/// where it would otherwise finish.
/// </summary>
public sealed class AgentLoop(AgentLoopServices services) : IDisposable
{
    private static readonly string SkippedResult = HarnessMarkers.Reminder("skipped: the agent was redirected");

    /// <summary>
    /// The pool would deadlock the root agent at zero permits, so a caller that hands over a smaller number still gets one.
    /// The settings section clamps to the same floor; this is the belt for a host configured in code.
    /// </summary>
    private const int SubAgentLimitsHardFloor = 1;

    /// <summary>What a call that the user stopped on its own returns to the model: an error result, and the turn goes on.</summary>
    internal static readonly string CancelledByUserResult =
        HarnessMarkers.Reminder("Cancelled by the user: this tool call was stopped before it finished.");

    /// <summary>Approvals pass through one at a time, so two cards of one tree are never in front of the user at once.</summary>
    private readonly SemaphoreSlim approvalGate = new(1, 1);

    /// <summary>
    /// Guards <see cref="approvalUsers"/> and <see cref="approvalState"/>: an ask enters and leaves the gate under this
    /// lock, so <see cref="Dispose"/> can hand the semaphore over only once nobody is inside it — releasing or waiting on
    /// a disposed <see cref="SemaphoreSlim"/> throws, and this is the one place that must never happen to a turn that is
    /// still unwinding while its host is being disposed.
    /// </summary>
    private readonly Lock approvalLock = new();

    /// <summary>Asks currently between entering the gate and releasing it; guarded by <see cref="approvalLock"/>.</summary>
    private int approvalUsers;

    /// <summary>
    /// The approval gate's lifecycle: <see cref="ApprovalLive"/> while the loop is in use, <see cref="ApprovalClosing"/>
    /// once <see cref="Dispose"/> asked for the gate (new asks are denied from then on, exactly what a released
    /// session's approval handler already answers with), <see cref="ApprovalClosed"/> once the semaphore is disposed.
    /// Guarded by <see cref="approvalLock"/>.
    /// </summary>
    private int approvalState;

    /// <summary>The loop is live: asks take the approval gate normally.</summary>
    private const int ApprovalLive = 0;

    /// <summary><see cref="Dispose"/> asked for the gate; the last ask out disposes the semaphore.</summary>
    private const int ApprovalClosing = 1;

    /// <summary>The semaphore is disposed (or a dispose call owns the handover); no ask touches it again.</summary>
    private const int ApprovalClosed = 2;

    private readonly AgentSlotPool slots = new(services.Options.MaxParallelSubAgents);
    private readonly ToolCallCancellations toolCalls = new();

    /// <summary>
    /// Stops one running tool call of this tree (the root or any sub-agent) without stopping its turn: the call's own token
    /// fires (a shell command's process tree is killed, a spawned child is cancelled), and the loop answers the call with
    /// <see cref="CancelledByUserResult"/> as an error result so the model continues. False when no such call is running -
    /// it already finished, it never started, or it is still waiting for approval.
    /// </summary>
    internal bool CancelToolCall(string agentId, string callId) => toolCalls.Cancel(agentId, callId);

    private CompactionPolicy compactionPolicy = services.Options.Compaction;

    /// <summary>
    /// Replaces the cap on how many agents of this tree may run at once (the <c>agents</c> settings section). Raising it lets
    /// agents that are already queued start at once; lowering it never interrupts an agent in the middle of a turn, it only
    /// stops new ones from starting until the tree is back under the new cap. It changes no request and resets no state, so
    /// the prompt cache is untouched. Thread-safe, and a no-op when the cap did not move.
    /// </summary>
    /// <returns>Whether the cap moved.</returns>
    internal bool SetMaxParallelSubAgents(int limit)
    {
        // The pool holds the only copy of the cap, so the value read back can never disagree with the one enforced.
        var clamped = Math.Max(SubAgentLimitsHardFloor, limit);
        return slots.SetLimit(clamped);
    }

    /// <summary>The cap in force on how many agents of this tree run at once; see <see cref="SetMaxParallelSubAgents"/>.</summary>
    internal int MaxParallelSubAgents => slots.Limit;

    /// <summary>
    /// The compaction policy in force. It starts as <see cref="AgentOptions.Compaction"/> and is replaced through
    /// <see cref="AgentHost.SetCompactionPolicy"/>; every decision reads it once, before the request it is about, so a change
    /// reaches a running loop at its next model request. It never touches the request itself, so the prompt cache holds.
    /// </summary>
    internal CompactionPolicy CurrentCompaction
    {
        get => Volatile.Read(ref compactionPolicy);
        set => Volatile.Write(ref compactionPolicy, value);
    }

    public async Task<AgentRunResult> RunAsync(
        AgentInstance instance,
        ChatMessage input,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        try
        {
            return await RunCoreAsync(instance, input, sink, ct).ConfigureAwait(false);
        }
        finally
        {
            // The turn's own marks are turn-scoped, and the caller set them before this call. The clearing has to cover the
            // steps in front of the run's own protected block as well (the slot, the cache state): a throw there would leave
            // a mark standing, and a session whose ReceiptTurn never clears silently loses the delivery tool for every later
            // turn.
            instance.TurnNote = null;
            instance.ReceiptTurn = false;
            instance.ClearAnsweredSessions();
        }
    }

    private async Task<AgentRunResult> RunCoreAsync(
        AgentInstance instance,
        ChatMessage input,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(sink);

        using var slot = await AcquireAsync(instance, sink, ct).ConfigureAwait(false);
        using var scope = AgentScope.Enter(sink, instance, slot);
        // The turn's wall clock starts once the slot is held — the same moment the App's running marker counts from — so
        // a queued child's wait for the slot never lands inside any turn's elapsed.
        var turnStartedAt = DateTimeOffset.UtcNow;
        var meterStartedAt = services.Options.CacheTtlClock.GetUtcNow();
        var control = instance.Control;
        if (control is not null && control.Admit() is { Length: > 0 } queued)
        {
            input = WithInstructions(input, queued);
        }

        var tools = new ToolSelection(
            services.Tools,
            instance.Definition.ToolNames,
            AgentHost.CanSpawnSubAgent(instance.Depth, instance.IsUserSession, services.Options.MaxSubAgentDepth),
            services.SubAgentToolNames,
            instance.Depth == 0,
            // Only the root and the sessions the user drives hold the delivery tool; a model-spawned child never does. A receipt
            // turn keeps it declared and refuses the call instead (see MessageSessionTool): dropping it from the array would
            // change the tools block - and with it the whole cached prefix - twice per exchange.
            (instance.Depth == 0 || instance.IsUserSession),
            // A session that declares its own narrow face keeps exactly that face: the user-session tools ride along with every
            // session the user drives, and a review chat is the one such session that must not hold them.
            instance.IsUserSession && instance.Definition.HoldsUserSessionTools);
        var provider = services.Providers(instance.Definition.Model);
        // A loop-owning provider (ACP, see forge-core-loop「循环拥有型回合(ACP)」): the agent runs its own loop, so the
        // turn's self-healing set is closed, BuildRequest carries no Forge prompt or tools, and the agent's tool calls go to
        // the bridge instead of Forge's registry. The one approval path is the delegate bound here.
        var bridge = provider as IExternalToolBridge;
        var providerOwned = bridge is not null;
        using var approvalBinding = bridge?.BindApproval(
            (request, token) =>
            {
                var mode = services.Policy.Evaluate(request);
                return DecideAsync(mode, request, token);
            });

        await ResolveCacheStateAsync(instance, ct).ConfigureAwait(false);
        await PersistAsync(instance, input, null, ct).ConfigureAwait(false);

        // The run's own text memory, cleared here at the turn's start and fed on every delta: the display buffers are
        // wiped between the run's requests, so a run that said something in one request and died in a later one - before
        // that request's first delta - still has everything it said here. Every harness-terminated settle reads this; a
        // normal end never does, it answers with the reply the run ended on, exactly as the user saw it.
        instance.BeginRunText();

        // A tool that declares a same-argument repeat as one call: what this turn already ran, so a model re-reading the same
        // instruction on the next request cannot make it run twice (a delivery is the case that matters).
        var repeats = new Dictionary<string, ToolResult>(StringComparer.Ordinal);
        // One model fallback per run (forge-core-loop「轮内模型回退」): an instance whose configured model turned out
        // unavailable runs on the replacement from here on, and a second refusal fails the turn like any provider error.
        var modelFallbackRetried = false;
        var noEvidenceLimit = providerOwned ? 0 : services.Options.NoEvidenceTurnLimit;
        var noEvidenceTurns = 0;
        // A single turn can run for a long time; a quiet clock keeps the model from drifting away from the task. The first
        // reminder comes at ten minutes, later ones at least ten minutes apart, for every agent kind.
        var nextElapsedReminder = TimeSpan.FromMinutes(ElapsedReminderMinutes);
        var recentBatches = new Queue<BatchCall[]>(RecentBatchCount + 1);

        // No request cap: a turn runs until the model answers, the user stops it, or the loop sees it going nowhere.
        for (var turn = 0; ; turn++)
        {
            ct.ThrowIfCancellationRequested();
            // The first request of a turn checks the trigger line, later ones the emergency line (or the provider refusing the
            // request as too long). A provider-owned turn never compacts: the agent owns its context.
            if (!providerOwned)
            {
                await CompactIfNeededAsync(instance, tools, sink, urgent: turn > 0, ct).ConfigureAwait(false);
            }

            ChatMessage? assistant = null;
            var usage = TokenUsage.Empty;
            var streamElapsed = TimeSpan.Zero;
            var stop = StopReason.Other;
            var messagesAtRequest = 0;
            var versionAtRequest = 0;
            var overflowRetried = false;
            while (true)
            {
                var registry = tools.Current();
                if (!providerOwned)
                {
                    await RecordFingerprintAsync(instance, registry, ct).ConfigureAwait(false);
                }

                var request = providerOwned
                    ? BuildProviderOwnedRequest(instance)
                    : BuildRequest(instance, registry.Definitions, tools, step: turn + 1, meterStartedAt);
                messagesAtRequest = instance.Messages.Count;
                versionAtRequest = instance.HistoryVersion;
                instance.BeginText();
                instance.BeginRunRequest();
                var received = false;
                try
                {
                    await foreach (var chunk in provider.StreamAsync(request, ct).ConfigureAwait(false))
                    {
                        // A wait on the provider's local budget, and the pause before a retried attempt, are not content:
                        // `received` guards the overflow retry (one compact-and-resend only while nothing has been observed),
                        // and neither wait is anything that resending would duplicate. Both are forwarded as quiet status
                        // lines for the turn they are holding up.
                        received |= chunk is not BudgetWait and not RetryWait;
                        switch (chunk)
                        {
                            case BudgetWait wait:
                                sink.Emit(new AgentBudgetWait(instance.Id, provider.Id, wait.Wait));
                                break;
                            case RetryWait retry:
                                sink.Emit(new AgentRetryWait(
                                    instance.Id, provider.Id, retry.Delay, retry.Attempt, retry.Total, retry.Reason));
                                break;
                            case TextDelta text:
                                instance.AppendText(text.Text);
                                instance.AppendRunText(text.Text);
                                sink.Emit(new AgentTextDelta(instance.Id, text.Text));
                                break;
                            case ThinkingDelta thinking:
                                sink.Emit(new AgentThinkingDelta(instance.Id, thinking.Text));
                                break;
                            case MessageCompleted completed:
                                assistant = completed.Message;
                                usage = completed.Usage;
                                stop = completed.Stop;
                                streamElapsed += completed.StreamElapsed;
                                if (completed.RateLimit is { } limit)
                                {
                                    sink.Emit(new AgentRateLimitUpdated(instance.Id, limit));
                                }

                                if (!string.IsNullOrEmpty(completed.Notice))
                                {
                                    sink.Emit(new AgentNotice(instance.Id, completed.Notice));
                                }

                                break;
                        }
                    }
                }
                catch (Exception exception) when (!providerOwned
                                                  && !overflowRetried
                                                  && !received
                                                  && !ct.IsCancellationRequested
                                                  && Providers.ProviderErrors.IsContextOverflow(exception))
                {
                    // Overflow fallback: the window was misjudged (or unknown). Compact once and resend the same turn once;
                    // when nothing could be compacted, or the resend overflows again, the provider error stands. The resend
                    // cannot double-count streaming time: it only happens while nothing has been observed, so the abandoned
                    // attempt yielded no MessageCompleted and its measurement never landed anywhere - the resent attempt
                    // measures its own stream from its own first increment.
                    overflowRetried = true;
                    if (!await CompactAfterOverflowAsync(instance, tools, sink, exception, ct).ConfigureAwait(false))
                    {
                        throw;
                    }

                    continue;
                }
                catch (Exception exception) when (!providerOwned
                                                  && !modelFallbackRetried
                                                  && !received
                                                  && !ct.IsCancellationRequested
                                                  && instance.Depth > 0
                                                  && !instance.IsUserSession
                                                  && services.ModelFallback is not null
                                                  && Providers.ProviderErrors.IsModelUnavailable(exception))
                {
                    // Model fallback: the configured model is gone or refused before anything was streamed. Ask the host
                    // once for the replacement (Core has no model catalogue, the app picks the model and its thinking
                    // floor) and resend the same request on it. The instance keeps the replacement from here on, and a
                    // fallback that cannot be given - or a resend that fails too - leaves the provider error standing.
                    modelFallbackRetried = true;
                    ModelSettings? fallback = null;
                    IChatProvider? replacement = null;
                    try
                    {
                        fallback = services.ModelFallback(instance.Definition);
                        // The same model identity (provider and model, what ModelKey counts) is no fallback: a
                        // replacement that only raises the thinking level would resend the retired model once and fail
                        // with the second error instead of this one.
                        if (fallback is not null && ModelKey(fallback) != ModelKey(instance.Definition.Model))
                        {
                            replacement = services.Providers(fallback);
                        }
                    }
                    catch (Exception failure) when (failure is not OutOfMemoryException)
                    {
                        // The host's answer or the provider it names failed: the provider's own error is the one that
                        // says why the turn cannot go on, and nothing was switched, so it still stands.
                        ForgeLog.Error("agent.fallback", $"session={instance.SessionId}", failure);
                    }

                    if (fallback is null || replacement is null)
                    {
                        throw;
                    }

                    instance.SwitchModel(fallback);
                    provider = replacement;
                    continue;
                }

                break;
            }

            if (assistant is null)
            {
                throw new ProviderException($"Provider '{provider.Id}' ended the stream without a completed message.", retryable: false);
            }

            RecordPromptUsage(instance, usage, messagesAtRequest, versionAtRequest);
            instance.Usage += usage;
            // The turn's model-streaming time lands on the same instance-cumulative counter as the usage line above:
            // a turn's own share is the difference against the turn-start snapshot, so the event below carries the
            // cumulative value just like it carries the cumulative usage.
            instance.StreamElapsed += streamElapsed;
            ReportFirstRequest(instance, provider, usage);
            var answerText = Text(assistant);
            var calls = ToolCalls(assistant);
            instance.CommitText(answerText);
            var lastSeq = await PersistAsync(instance, assistant, usage, ct).ConfigureAwait(false);
            if (lastSeq > 0)
            {
                sink.Emit(new AgentAssistantPersisted(instance.Id, lastSeq, CountThinkingBlocks(assistant)));
            }

            ReportContext(instance, sink, ContextTokens(instance, tools.DefinitionTokens(instance.Compaction, services.TokenCounter)));
            await TouchAsync(instance, ct).ConfigureAwait(false);

            if (calls.Length == 0)
            {
                // A provider-owned turn has no control continuation and delivers no interjections in the turn: the agent's
                // prompt is still its conversation, and a user interjection becomes the next prompt instead.
                if (!providerOwned)
                {
                    var continuation = await ContinueWithControlAsync(instance, control, sink, ct).ConfigureAwait(false);
                    if (continuation != ControlContinuation.None)
                    {
                        if (continuation == ControlContinuation.FollowedUp && !string.IsNullOrWhiteSpace(answerText))
                        {
                            instance.RecordFollowUpSegment(answerText);
                        }

                        continue;
                    }

                    // The model is ready to hand the turn back, but the fallback says the inbox is read once more before it
                    // does (forge-core-loop "投递时机"): a report or a receipt that landed while this reply streamed would
                    // otherwise leave the turn with an answer that already says "still running". Anything in there keeps
                    // the turn going for one more round; only an empty inbox settles it.
                    if (await DeliverInterjectionsAsync(instance, sink).ConfigureAwait(false))
                    {
                        continue;
                    }
                }

                // A completion that says nothing and calls nothing is the provider failing, not the model finishing: the run
                // would report "completed" with an empty answer, which reads to the caller exactly like a finished turn (one
                // real run spent 18,905 output tokens on an assistant message whose content array was empty). Retryable like
                // Truncated() - the same layer defect - so it fails loudly here instead of being resent over output the
                // caller already saw. Checked at the point the turn really ends: an empty reply that still had an inbox to
                // read is the model being asked again, which is not an empty answer.
                if (string.IsNullOrWhiteSpace(answerText))
                {
                    throw new ProviderException(
                        $"Provider '{provider.Id}' completed the turn with no text and no tool call, so nothing was produced.",
                        retryable: true);
                }

                var finalText = instance.FinalizeFollowUpText(answerText);
                sink.Emit(new AgentTurnCompleted(instance.Id, instance.Usage, stop, instance.StreamElapsed, turnStartedAt, DateTimeOffset.UtcNow, lastSeq));
                return new AgentRunResult(finalText, instance.Usage, stop);
            }

            var execution = await ExecuteToolsAsync(instance, tools, calls, control, bridge, repeats, sink, lastSeq, ct).ConfigureAwait(false);

            // What this batch's own calls changed goes to the app's write journal as it happens: the app takes another
            // session's recorded paths out of this session's commit scope when two sessions share a worktree. Best
            // effort - a journal that cannot be written costs attribution, never the turn.
            if (services.SessionWrites is { } sessionWrites)
            {
                var written = BatchWrittenPaths(calls, execution.Results, execution.Log);
                if (written.Count > 0)
                {
                    try
                    {
                        await sessionWrites.RecordAsync(instance.SessionId, instance.WorkingDirectory, written, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        ForgeLog.Warn("writes", $"write journal of '{instance.SessionId}' not recorded: {exception.Message}");
                    }
                }
            }

            // A run that keeps asking the same question makes no progress: every search of the batch matched nothing, or
            // every call repeats one of the last few batches with the same result (a cycle of up to RecentBatchCount
            // steps). At the limit the model is told so once, inside the batch's last result; one more such batch ends
            // the turn with what it produced (see forge-core "无进展收尾"). A steer is the user speaking, so it clears the count.
            var keys = BatchCall.Of(calls, execution.Results);
            if (execution.Steering is not null)
            {
                noEvidenceTurns = 0;
            }
            else if (IsNoEvidence(Repeats(keys, recentBatches), calls, execution.Results, execution.Log.Inner))
            {
                noEvidenceTurns++;
                if (noEvidenceLimit > 0 && noEvidenceTurns == noEvidenceLimit)
                {
                    if (WithNote(execution.Results, NoEvidenceNudge(noEvidenceTurns)) is { } amended
                        && Array.Find(calls, call => call.Id == amended.CallId) is { } noted)
                    {
                        sink.Emit(new AgentToolResultAmended(
                            instance.Id,
                            new ToolCall(noted.Id, noted.Name, noted.ArgumentsJson),
                            new ToolResult(amended.Blocks, amended.IsError)));
                    }
                }
            }
            else
            {
                noEvidenceTurns = 0;
            }

            recentBatches.Enqueue(keys);
            if (recentBatches.Count > RecentBatchCount)
            {
                recentBatches.Dequeue();
            }

            var elapsed = services.Options.CacheTtlClock.GetUtcNow() - meterStartedAt;
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            if (!providerOwned
                && elapsed >= nextElapsedReminder
                && WithNote(execution.Results, ElapsedReminder((int)elapsed.TotalMinutes)) is { } reminder
                && Array.Find(calls, call => call.Id == reminder.CallId) is { } reminded)
            {
                sink.Emit(new AgentToolResultAmended(
                    instance.Id,
                    new ToolCall(reminded.Id, reminded.Name, reminded.ArgumentsJson),
                    new ToolResult(reminder.Blocks, reminder.IsError)));
                nextElapsedReminder = elapsed + TimeSpan.FromMinutes(ElapsedReminderMinutes);
            }

            var toolSeq = await PersistAsync(instance, new ChatMessage(MessageRole.Tool, execution.Results), null, CancellationToken.None)
                .ConfigureAwait(false);
            EmitToolPersisted(sink, instance.Id, execution.Results, toolSeq);
            if (execution.Steering is { } steering)
            {
                await PersistAsync(instance, ChatMessage.User(steering), null, ct).ConfigureAwait(false);
            }

            if (!providerOwned)
            {
                await DeliverInterjectionsAsync(instance, sink).ConfigureAwait(false);
            }

            if (noEvidenceLimit > 0 && noEvidenceTurns > noEvidenceLimit)
            {
                // A queued instruction is the user asking for something else: deliver it and keep going rather than
                // stopping on top of it. Stopping is what is left when nobody has anything to add.
                if (await ContinueWithControlAsync(instance, control, sink, ct).ConfigureAwait(false) != ControlContinuation.None)
                {
                    noEvidenceTurns = 0;
                }
                else
                {
                    return await StopByHarnessAsync(
                            instance, NoEvidenceText(instance, noEvidenceTurns), stop, turnStartedAt, sink, ct)
                        .ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Takes this agent's parallelism slot, reporting <see cref="AgentSubAgentQueued"/> only when the agent has to
    /// wait for one; a root agent has no lifecycle of its own and never reports.
    /// </summary>
    private async ValueTask<AgentSlot> AcquireAsync(AgentInstance instance, IAgentEventSink sink, CancellationToken ct)
    {
        if (instance.Control is not { } control)
        {
            return await slots.AcquireAsync(ct).ConfigureAwait(false);
        }

        if (slots.TryAcquire() is { } slot)
        {
            return slot;
        }

        control.ReportQueued();
        return await slots.AcquireAsync(ct).ConfigureAwait(false);
    }

    private enum ControlContinuation
    {
        None,
        Steered,
        FollowedUp,
    }

    /// <summary>
    /// The child would otherwise finish. A pending steer is delivered first (nothing was left to skip), then the
    /// follow-ups the user queued; either one keeps the loop going instead of ending the run.
    /// </summary>
    private async ValueTask<ControlContinuation> ContinueWithControlAsync(
        AgentInstance instance,
        SubAgentRun? control,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        if (control is null)
        {
            return ControlContinuation.None;
        }

        if (control.TakeSteering() is { } redirected)
        {
            sink.Emit(new AgentSubAgentSteered(instance.Id, redirected, 0, DateTimeOffset.UtcNow));
            await PersistAsync(instance, ChatMessage.User(redirected), null, ct).ConfigureAwait(false);
            return ControlContinuation.Steered;
        }

        if (control.TakeFollowUps() is { } followUps)
        {
            foreach (var followUp in followUps)
            {
                await PersistAsync(instance, ChatMessage.User(followUp), null, ct).ConfigureAwait(false);
            }

            return ControlContinuation.FollowedUp;
        }

        return ControlContinuation.None;
    }

    /// <summary>
    /// Hands the user's interjections - and, folded in with them, the reports and session receipts that arrived while the
    /// turn ran - to the model at a tool-batch boundary: all pending ones become one user message after the batch's results
    /// (typed texts first, then every attachment in order; see <see cref="Interjection.Merge"/>), and each is reported so the
    /// UI can show where it landed. Nothing is skipped. Answers whether anything was handed over, which is what tells the
    /// turn that ended without a tool call whether it may end at all.
    /// </summary>
    private async ValueTask<bool> DeliverInterjectionsAsync(AgentInstance instance, IAgentEventSink sink)
    {
        if (!instance.HasInterjections)
        {
            return false;
        }

        var taken = instance.TakeInterjections();
        if (taken.Count == 0)
        {
            return false;
        }

        var at = DateTimeOffset.UtcNow;
        foreach (var interjection in taken)
        {
            // The turn now holds this session's receipt and answers it, so the delivery tool refuses to send straight back to
            // the same session for the rest of the turn (forge-core-sessions "回程回执").
            if (interjection.FromSessionId is { } answered)
            {
                instance.NoteAnsweredSession(answered);
            }

            sink.Emit(new AgentInterjected(instance.Id, interjection.Text, at, interjection.Attachments));
        }

        await PersistAsync(instance, Interjection.Merge(taken), null, CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    private static ChatMessage WithInstructions(ChatMessage message, string instructions)
    {
        var content = new List<ContentBlock>(message.Content.Count + 1);
        var text = new StringBuilder(instructions.Length + 32);
        foreach (var block in message.Content)
        {
            if (block is TextBlock value)
            {
                text.Append(value.Text);
            }
            else
            {
                content.Add(block);
            }
        }

        if (text.Length > 0)
        {
            text.Append("\n\n");
        }

        text.Append(instructions);
        content.Add(new TextBlock(text.ToString()));
        return message with { Content = content };
    }

    /// <summary>
    /// The request of a provider-owned turn: no Forge system prompt, no Forge tool definitions, no context carrier or dynamic
    /// tail, no cache breakpoint. The agent runs its own loop and has its own context; what crosses is the turn's user message.
    /// </summary>
    private static ChatRequest BuildProviderOwnedRequest(AgentInstance instance)
    {
        var messages = new List<ChatMessage>(instance.Messages.Count);
        foreach (var entry in instance.Messages)
        {
            messages.Add(entry.Message);
        }

        return new ChatRequest(string.Empty, [], messages, instance.Definition.Model);
    }

    /// <summary>
    /// The one approval path of a provider-owned call: the policy (already read by the caller) goes through the same gated
    /// <see cref="IsApprovedAsync"/> every Forge tool call uses, so a card is serialized per tree and refused once the host
    /// is released.
    /// </summary>
    private async ValueTask<ApprovalDecision> DecideAsync(ApprovalMode mode, ApprovalRequest request, CancellationToken ct) =>
        await IsApprovedAsync(mode, request, ct).ConfigureAwait(false) ? ApprovalDecision.Allow : ApprovalDecision.Deny;

    private ChatRequest BuildRequest(
        AgentInstance instance,
        IReadOnlyList<ToolDefinition> definitions,
        ToolSelection tools,
        int step,
        DateTimeOffset meterStartedAt)
    {
        // The context carrier and the turn note are added on top of the history as two pairs, so the capacity covers every
        // shape a request can take and no request grows the list behind its back.
        var messages = new List<ChatMessage>(instance.Messages.Count + 4);
        foreach (var entry in instance.Messages)
        {
            messages.Add(entry.Message);
        }

        // The request's own last message, decided before the carrier and the dynamic text go on: the short-lived tail (and the
        // carrier in front of it) stays outside the breakpoint. It is the last one, not the one before it - the newest message
        // (usually the tool result just returned) is the biggest thing a request adds, and a breakpoint one short bills it at the
        // full price now and again as a cache write in the next request.
        var cacheThrough = messages.Count >= 1 ? messages.Count - 1 : (int?)null;
        var cacheTtl = ResolveCacheTtl(instance);
        var dynamicText = DynamicText(instance, tools, step, meterStartedAt);
        if (dynamicText.Length > 0)
        {
            messages.Add(new ChatMessage(MessageRole.Assistant, [new TextBlock(ContextCarrier)]));
            messages.Add(new ChatMessage(MessageRole.User, [new TextBlock(MarkedContext(dynamicText))]));
        }

        // The turn's own instruction, last and as a USER message: Anthropic folds every system message into the system prompt,
        // which is the one prefix a provider caches - a per-turn system note rewrote that prefix at both ends of a mention turn
        // (added, then cleared) and cost a cache miss each time. A trailing user message sits after the breakpoint above on
        // every provider, so the note costs nothing but its own tokens. The markers keep it from reading as the person's words.
        // The carrier in front of it is what keeps the note out of the task message's own block: providers that merge consecutive
        // same-role messages would otherwise fold the two into one, and anything that changes the note inside the turn would then
        // rewrite that block. The note is also the whole delivery directive - it lists every target with the user's own words - so
        // it has to survive the whole turn anyway, not just until the first successful delivery.
        if (instance.TurnNote is { Length: > 0 } turnNote)
        {
            messages.Add(new ChatMessage(MessageRole.Assistant, [new TextBlock(ContextCarrier)]));
            messages.Add(new ChatMessage(MessageRole.User, [new TextBlock(MarkedInstruction(turnNote))]));
        }

        return new ChatRequest(
            instance.Prompt.StablePrefix,
            definitions,
            messages,
            instance.Definition.Model,
            new CacheHint(CacheSystemAndTools: true, cacheThrough, cacheTtl))
        {
            CacheRoutingKey = instance.CacheState.RoutingKey ?? instance.SessionId,
            SessionId = instance.SessionId,
            IncludeToolImages = SendsToolImages(instance.Definition.Model),
        };
    }

    /// <summary>
    /// The one-line assistant message that stands between a request's own last message and its dynamic text. It exists for the
    /// cache, not for the model: writers merge adjacent same-role messages into one wire message, so a tail appended straight
    /// after the turn's opening question became one block with it — and the next request, where the tail sits after a tool
    /// result instead, then left that early block changed, which invalidated everything from there on (measured on a gateway
    /// that only credits whole matching blocks: the 21k system+tools was re-read for 0% of a prompt that had not changed).
    /// The role switch gives the tail its own block, so the prefix stays stable and only the newest block is new. Fixed bytes:
    /// a carrier whose text varied would be the same problem one message later.
    /// </summary>
    public const string ContextCarrier = "(harness context follows)";

    /// <summary>
    /// The markers around the one trailing message that carries a request's dynamic text. That message rides along
    /// unrecorded — no part of it reaches the transcript — so whoever reads the wire (the model, an analysis cutting turns
    /// out of a request log, a replay diff) has only the text itself to tell it from something the user typed. These two
    /// lines are that signal, and they are a fixed contract with every such reader.
    /// </summary>
    private const string ContextOpen = "<forge-context>";
    private const string ContextClose = "</forge-context>";

    private static string MarkedContext(string text) => string.Concat(ContextOpen, "\n", text, "\n", ContextClose);

    /// <summary>
    /// The markers around the turn note: the harness is telling the model what to do with this turn, not the person. Same
    /// contract as the context pair above - a fixed pair a reader of the wire can rely on - and, like the dynamic block, the
    /// message that carries it rides outside the provider's cache breakpoint.
    /// </summary>
    private const string InstructionOpen = "<forge-instruction>";

    private const string InstructionClose = "</forge-instruction>";

    private static string MarkedInstruction(string text) => string.Concat(InstructionOpen, "\n", text, "\n", InstructionClose);

    /// <summary>
    /// Whether this turn's tool results may carry their images to the model: the user's switch, and a model whose catalogue
    /// entry is known not to take image input. Both are asked here, once per request, so a change applies from the next turn.
    /// </summary>
    private bool SendsToolImages(ModelSettings model)
    {
        if (!services.Options.SendToolImagesToModel())
        {
            return false;
        }

        return services.Options.ModelInputs?.Invoke(model) is not { } inputs || (inputs & ModelInputs.Image) != 0;
    }

    /// <summary>
    /// The prompt-cache lifetime for this request: an explicit setting, or <c>"auto"</c> — the short lifetime until this instance
    /// has actually paused longer than its expiry, then the hour for the rest of the instance.
    /// </summary>
    private string ResolveCacheTtl(AgentInstance instance)
    {
        var configured = services.Options.CacheTtl;
        if (string.Equals(configured, "1h", StringComparison.OrdinalIgnoreCase))
        {
            instance.NoteCacheTtl("1h");
            return "1h";
        }

        if (string.Equals(configured, "5m", StringComparison.OrdinalIgnoreCase))
        {
            instance.NoteCacheTtl("5m");
            return "5m";
        }

        var gap = instance.TakeRequestGap(services.Options.CacheTtlClock.GetUtcNow());
        if (gap is { } paused && paused >= services.Options.CacheTtlPromotionGap)
        {
            instance.PromoteCacheTtl();
        }

        var ttl = instance.CacheTtlInUse ?? "5m";
        instance.NoteCacheTtl(ttl);
        return ttl;
    }

    /// <summary>
    /// Reads the session row once per instance for the cache routing key (the lineage root, so a handover or fork keeps
    /// routing to the same cache shard) and the origin for the first-request report. Best effort: a missing row or a store
    /// failure falls back to the session id.
    /// </summary>
    private async ValueTask ResolveCacheStateAsync(AgentInstance instance, CancellationToken ct)
    {
        var state = instance.CacheState;
        if (state.Resolved)
        {
            return;
        }

        if (services.Store is not { } store)
        {
            state.Resolved = true;
            return;
        }

        try
        {
            if (await store.GetSessionAsync(instance.SessionId, ct).ConfigureAwait(false) is { } session)
            {
                state.RoutingKey = string.IsNullOrEmpty(session.LineageRootId) ? session.Id : session.LineageRootId;
                state.Origin = session.Origin;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The routing key and the origin only steer the ledger and the handover hint; a store that cannot answer
            // leaves both at their defaults, but the failure still gets a line.
            ForgeLog.Error("agent.routing", $"session={instance.SessionId}", exception);
        }

        state.Resolved = true;
    }

    /// <summary>
    /// <c>prefix_fingerprint</c> of what this request sends ahead of the messages. Recomputed only when the run's tool
    /// registry is a different instance (a published tool change); written back only when the value changed, best effort.
    /// </summary>
    private async ValueTask RecordFingerprintAsync(AgentInstance instance, ToolRegistry registry, CancellationToken ct)
    {
        var state = instance.CacheState;
        if (ReferenceEquals(state.FingerprintTools, registry))
        {
            return;
        }

        state.FingerprintTools = registry;
        var fingerprint = PromptFingerprint.Compute(instance.Prompt.StablePrefix, registry.Definitions);
        if (string.Equals(state.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return;
        }

        state.Fingerprint = fingerprint;
        if (services.Sessions is not { } sessions)
        {
            return;
        }

        try
        {
            await sessions.SetPrefixFingerprintAsync(instance.SessionId, fingerprint, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // NotSupportedException from a catalog without the lifecycle members, or a store failure: the fingerprint
            // only feeds a hint in the handover dialog and must not fail the turn.
        }
    }

    private void ReportFirstRequest(AgentInstance instance, IChatProvider provider, TokenUsage usage)
    {
        var state = instance.CacheState;
        if (state.FirstRequestReported)
        {
            return;
        }

        state.FirstRequestReported = true;
        var report = new FirstRequestCacheReport(
            instance.SessionId,
            instance.Id,
            state.Origin,
            provider.Id,
            instance.Definition.Model.Model,
            usage);
        try
        {
            if (services.CacheDiagnostics is { } diagnostics)
            {
                diagnostics(report);
            }
            else
            {
                ForgeLog.Info("cache", report.ToString());
            }
        }
        catch (Exception)
        {
            // A diagnostics callback (the host's or a test's) that throws must not fail the turn it is reporting on.
        }
    }

    /// <summary>Minimum 1-based step inside a turn before the lightweight meter appears on its own.</summary>
    internal const int MeterMinStep = 10;

    /// <summary>Minimum percentage of usable context budget before the lightweight meter appears on its own.</summary>
    internal const int MeterMinPercent = 50;

    /// <summary>
    /// The trailing text of one request: whatever the host adds for that agent id, plus the lightweight turn meter (on long
    /// or high-utilization turns). Nothing here is stored or written to history: the tail rides one request behind
    /// <see cref="ContextCarrier"/> and is gone.
    /// </summary>
    private string DynamicText(
        AgentInstance instance,
        ToolSelection tools,
        int step,
        DateTimeOffset meterStartedAt)
    {
        var hostText = services.DynamicContext?.Invoke(instance.Id);
        var meterText = TurnMeter(instance, tools, step, meterStartedAt);

        var hasHost = !string.IsNullOrEmpty(hostText);
        var hasMeter = !string.IsNullOrEmpty(meterText);

        if (!hasHost && !hasMeter)
        {
            return string.Empty;
        }

        if (hasHost && !hasMeter)
        {
            return hostText!;
        }

        if (!hasHost)
        {
            return meterText!;
        }

        return string.Concat(hostText, "\n", meterText);
    }

    private string? TurnMeter(
        AgentInstance instance,
        ToolSelection tools,
        int step,
        DateTimeOffset meterStartedAt)
    {
        var policy = CurrentCompaction;
        var budget = BudgetOf(instance, policy);
        if (step < MeterMinStep && budget is null)
        {
            return null;
        }

        var context = ContextTokens(instance, tools.DefinitionTokens(instance.Compaction, services.TokenCounter));
        if (step < MeterMinStep && budget is { } low && (long)context * 100 < (long)low.Usable * MeterMinPercent)
        {
            return null;
        }

        var elapsed = services.Options.CacheTtlClock.GetUtcNow() - meterStartedAt;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        // The content is assembled and then handed to the one renderer: writing the marker's own brackets here would skip the
        // single-line guard, and a fact that grew a second line is indistinguishable from payload.
        var builder = new StringBuilder(96);
        builder.Append("meter: ctx ");
        if (budget is { } active)
        {
            var percent = Math.Clamp((int)Math.Round(100.0 * context / active.Usable), 0, 999);
            builder.Append(percent.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append("% (").Append(FormatMeterTokens(context)).Append('/').Append(FormatMeterTokens(active.Usable));
            if (policy.Enabled)
            {
                var shrinkPercent = (int)Math.Round(policy.EmergencyRatio * 100);
                builder.Append(HarnessMarkers.FactSeparator).Append("shrink at ")
                    .Append(shrinkPercent.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('%');
            }

            builder.Append(')');
        }
        else
        {
            builder.Append(FormatMeterTokens(context));
        }

        builder.Append(HarnessMarkers.FactSeparator).Append("step ")
            .Append(step.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(HarnessMarkers.FactSeparator).Append("elapsed ").Append(FormatMeterElapsed(elapsed));

        return HarnessMarkers.Fact(builder.ToString());
    }

    private static string FormatMeterTokens(int tokens) =>
        tokens >= 1_000
            ? string.Concat((tokens / 1_000).ToString(System.Globalization.CultureInfo.InvariantCulture), "k")
            : tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatMeterElapsed(TimeSpan elapsed)
    {
        var totalSeconds = (long)elapsed.TotalSeconds;
        if (totalSeconds < 60)
        {
            return string.Concat(totalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "s");
        }

        var totalMinutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        if (totalMinutes < 60)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{totalMinutes}m{seconds:D2}s");
        }

        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{hours}h{minutes:D2}m");
    }

    /// <summary>
    /// The budget the instance's requests are judged against: its model's, narrowed to the window a refusal of this model
    /// stated (see <see cref="CompactAfterOverflowAsync"/>).
    /// </summary>
    private static CompactionBudget? BudgetOf(AgentInstance instance, CompactionPolicy policy)
    {
        var model = instance.Definition.Model;
        return policy.BudgetFor(
            model,
            instance.Compaction.RefusedWindow is { } refused && refused.Model == ModelKey(model) ? refused.Tokens : null);
    }

    /// <summary>
    /// Automatic compaction before a request. The zero-cost reduction rung runs first: when the context is over the
    /// line it replaces old tool results (never the inherited prefix, never the keepRecent window) with receipts, and
    /// the summarizer is only asked when the receipts were not enough. A reduction that brings the context back under
    /// the line also revives a stalled instance; one that does not leaves the fruitless bookkeeping untouched. Next comes
    /// the irreducible floor: when the inherited prefix, the stable prefix, the tool definitions and the messages the
    /// summarizer must keep already exceed the line, no summary can help, so the instance stalls with
    /// <see cref="CompactionStallReason.Irreducible"/> instead of spending a request. On the first request of a turn
    /// C ≥ trigger·U starts either; a request later in the same turn only acts at the emergency line, so a turn that is
    /// still collecting evidence keeps its raw tool results. An attempt that leaves C at or above the line it used is
    /// fruitless: the next attempt waits until the instance's own content grew by 0.1·U, and after two consecutive
    /// fruitless attempts automatic summarization stops until a manual compaction, another model, or a reduction that
    /// succeeds.
    /// </summary>
    private async Task CompactIfNeededAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink sink,
        bool urgent,
        CancellationToken ct)
    {
        var policy = CurrentCompaction;
        if (!policy.Enabled || services.Compactor is NoopCompactor)
        {
            return;
        }

        var state = SyncModel(instance);
        if (BudgetOf(instance, policy) is not { } budget)
        {
            return;
        }

        var trigger = budget.TriggerTokens(policy.TriggerRatio);
        var line = urgent ? budget.EmergencyTokens(policy.EmergencyRatio) : trigger;
        var toolTokens = tools.DefinitionTokens(instance.Compaction, services.TokenCounter);
        var current = ContextTokens(instance, toolTokens);
        if (current < line)
        {
            return;
        }

        // The reduction rung: no model call, so it runs even for a stalled instance (it is also the one thing that can
        // bring one back under the line) and without the fruitless wait. It aims at the midpoint between the trigger
        // line and the summarizer's target, derived rather than configured.
        var midpoint = budget.TargetTokens((policy.TriggerRatio + policy.TargetRatio) / 2);
        var reduction = ToolResultReduction.Apply(
            instance.Messages,
            budget.KeepRecentTokens,
            current - midpoint,
            services.TokenCounter);
        if (reduction is { Messages: { } reduced })
        {
            instance.ReplaceHistory(reduced);
            var reducedAfter = ContextTokens(instance, toolTokens);
            sink.Emit(new AgentContextReduced(
                instance.Id, current, reducedAfter, reduction.DroppedResults,
                reduction.ReadTokens, reduction.BashTokens, reduction.ImageTokens, reduction.OtherTokens));
            sink.Emit(new AgentContextMeasured(instance.Id, reducedAfter, budget.Usable, line) { Usage = instance.Usage });
            if (reducedAfter < line)
            {
                state.ResetHysteresis();
                return;
            }

            // A partial reduction does not clear the fruitless bookkeeping: an inherited prefix that alone exceeds the
            // line must not earn a summarizer request every turn just because the receipts moved a little.
            current = reducedAfter;
        }

        if (state.Stalled)
        {
            // An irreducible block can lift by itself: a higher line (another trigger setting) or a smaller tool set. New
            // numbers are the only way a floor that exceeded the line stops exceeding it; anything else would just spend
            // another summarizer request to learn the same thing. An ineffective summary stays off until a manual
            // compaction or another model resets it.
            if (state.StallReason != CompactionStallReason.Irreducible
                || (line <= state.IrreducibleLine && toolTokens >= state.IrreducibleToolTokens))
            {
                return;
            }

            state.ResetHysteresis();
        }

        var target = budget.TargetTokens(policy.TargetRatio);
        var keepRecent = KeepRecent(budget.KeepRecentTokens, target);

        // The floor no summary can get below. When it already exceeds the line the summarizer cannot help, and asking it
        // would spend a request (and its batches) to prove that; a lower floor than the line means the attempt is still
        // worth making even when the target is out of reach.
        var floor = IrreducibleTokens(instance, toolTokens, keepRecent);
        if (floor >= line)
        {
            state.Stalled = true;
            state.StallReason = CompactionStallReason.Irreducible;
            state.IrreducibleLine = line;
            state.IrreducibleToolTokens = toolTokens;
            sink.Emit(new AgentCompactionStalled(instance.Id, current, trigger) { Reason = CompactionStallReason.Irreducible });
            return;
        }

        if (state.FruitlessBaseline is { } baseline && OwnTokens(instance) < (long)baseline + budget.RegrowthTokens)
        {
            return;
        }

        var result = await TryCompactAsync(
            instance,
            new CompactionRequest(target, keepRecent, CompactionReason.Auto),
            ct).ConfigureAwait(false);
        var after = current;
        if (result is not null)
        {
            sink.Emit(new AgentCompacted(instance.Id, result.TokensBefore, result.TokensAfter));
            after = ContextTokens(instance, tools.DefinitionTokens(instance.Compaction, services.TokenCounter));
            sink.Emit(new AgentContextMeasured(instance.Id, after, budget.Usable, trigger) { Usage = instance.Usage });
            if (after < line)
            {
                state.ResetHysteresis();
                return;
            }
        }

        state.FruitlessAttempts++;
        state.FruitlessBaseline = OwnTokens(instance);
        if (state.FruitlessAttempts >= CompactionPolicy.MaxFruitlessAttempts)
        {
            state.Stalled = true;
            state.StallReason = CompactionStallReason.Ineffective;
            sink.Emit(new AgentCompactionStalled(instance.Id, after, trigger));
        }
    }

    /// <summary>
    /// Forced compaction after the provider rejected the request as too long; false when nothing changed. A refusal that
    /// states the window says what the catalog could not, and every later request of this model is judged against it - scaled
    /// into this instance's own units when the refusal also says what it counted. Without a stated window the compaction
    /// still goes as far as the budget allows, so the resend is at least a different request.
    /// </summary>
    private async Task<bool> CompactAfterOverflowAsync(
        AgentInstance instance, ToolSelection tools, IAgentEventSink sink, Exception refusal, CancellationToken ct)
    {
        var policy = CurrentCompaction;
        if (!policy.Enabled || services.Compactor is NoopCompactor)
        {
            return false;
        }

        SyncModel(instance);
        var current = ContextTokens(instance, tools.DefinitionTokens(instance.Compaction, services.TokenCounter));
        var model = instance.Definition.Model;
        if (Providers.ProviderErrors.TryReadContextLimit(refusal, out var limit, out var counted))
        {
            var scaled = counted > 0 && current > 0;
            var window = scaled ? (int)Math.Min(int.MaxValue, (long)limit * current / counted) : limit;
            if (policy.BudgetFor(model, window) is not null)
            {
                var key = ModelKey(model);
                if (instance.Compaction.RefusedWindow is not { } known || known.Model != key || window < known.Tokens)
                {
                    instance.Compaction.RefusedWindow = (key, window);
                }
            }
        }

        var target = Math.Max(1, (int)(current * policy.TargetRatio));
        var keepRecent = CompactionPolicy.MaxKeepRecentTokens;
        if (BudgetOf(instance, policy) is { } budget)
        {
            target = Math.Min(target, budget.TargetTokens(policy.TargetRatio));
            keepRecent = budget.KeepRecentTokens;
        }

        var result = await TryCompactAsync(
            instance,
            new CompactionRequest(target, KeepRecent(keepRecent, target), CompactionReason.Overflow),
            ct).ConfigureAwait(false);
        if (result is null)
        {
            return false;
        }

        sink.Emit(new AgentCompacted(instance.Id, result.TokensBefore, result.TokensAfter));
        ReportContext(instance, sink, ContextTokens(instance, tools.DefinitionTokens(instance.Compaction, services.TokenCounter)));
        return true;
    }

    /// <summary>
    /// The automatic and overflow paths keep at most half their target verbatim, so a low target is still reachable; a
    /// summary that could not be produced counts as no compaction (fruitless for the automatic path).
    /// </summary>
    private static int KeepRecent(int keepRecent, int target) => Math.Max(1, Math.Min(keepRecent, target / 2));

    private async Task<CompactionResult?> TryCompactAsync(AgentInstance instance, CompactionRequest request, CancellationToken ct)
    {
        try
        {
            return await services.Compactor.CompactAsync(instance, request, ct).ConfigureAwait(false);
        }
        catch (CompactionFailedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Manual compaction: no threshold and regardless of <see cref="CompactionPolicy.Enabled"/>; everything but the newest
    /// keepRecent = min(20 000, 0.2·U) tokens (20 000 when the window is unknown) is summarized, with
    /// <paramref name="instructions"/> as additional focus, and automatic compaction is re-enabled for the instance. A
    /// summary that could not be produced throws <see cref="CompactionFailedException"/>. Must not run while a turn of the
    /// same instance does.
    /// </summary>
    internal async Task<CompactionResult?> CompactNowAsync(AgentInstance instance, IAgentEventSink? sink, string? instructions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var state = SyncModel(instance);
        state.ResetHysteresis();
        if (services.Compactor is NoopCompactor)
        {
            return null;
        }

        var keepRecent = BudgetOf(instance, CurrentCompaction)?.KeepRecentTokens
                         ?? CompactionPolicy.MaxKeepRecentTokens;
        var result = await services.Compactor.CompactAsync(
            instance,
            new CompactionRequest(1, keepRecent, CompactionReason.Manual, string.IsNullOrWhiteSpace(instructions) ? null : instructions.Trim()),
            ct).ConfigureAwait(false);
        if (result is not null && sink is not null)
        {
            sink.Emit(new AgentCompacted(instance.Id, result.TokensBefore, result.TokensAfter));
            // Outside a turn there is no tool selection: the count the last run cached stands in (0 before any run).
            ReportContext(instance, sink, ContextTokens(instance, instance.Compaction.ToolTokens));
        }

        return result;
    }

    /// <summary>
    /// Reports C (<see cref="ContextTokens"/>) against the instance's usable budget U and trigger line under the policy in
    /// force: after every model request and after every compaction, so a context gauge follows the real prompt size. The
    /// budget is null when the model's window is unknown.
    /// </summary>
    private void ReportContext(AgentInstance instance, IAgentEventSink sink, int contextTokens)
    {
        var policy = CurrentCompaction;
        var budget = BudgetOf(instance, policy);
        sink.Emit(new AgentContextMeasured(
            instance.Id,
            contextTokens,
            budget?.Usable,
            budget?.TriggerTokens(policy.TriggerRatio))
        {
            CacheTtl = instance.CacheTtlInUse,
            // The instance's cumulative usage, so a shell reading these can follow a turn request by request instead of
            // waiting for its end; a compaction changes the context, not the spend, and reports what already stands.
            Usage = instance.Usage,
        });
    }

    /// <summary>
    /// Current context size C: the last real prompt size of this instance on this model plus an estimate of what was
    /// appended since that request; the full estimate (messages, stable prefix and the <paramref name="toolTokens"/> of the
    /// tool definitions the request carries) when no real usage applies. Real usage already includes the definitions.
    /// </summary>
    internal int ContextTokens(AgentInstance instance, int toolTokens)
    {
        var state = instance.Compaction;
        var messages = instance.Messages;
        if (state.LastPromptTokens > 0
            && state.ModelKey == ModelKey(instance.Definition.Model)
            && state.HistoryVersionAtRequest == instance.HistoryVersion
            && state.MessagesAtRequest <= messages.Count)
        {
            return (int)Math.Min(int.MaxValue, (long)state.LastPromptTokens + Estimate(messages, state.MessagesAtRequest));
        }

        return (int)Math.Min(
            int.MaxValue,
            (long)Estimate(messages, 0) + services.TokenCounter.Count(instance.Prompt.StablePrefix) + Math.Max(0, toolTokens));
    }

    /// <summary>Per-definition overhead of the wire wrapper (type, name and parameter keys) beyond the counted text.</summary>
    internal const int ToolDefinitionOverheadTokens = 8;

    /// <summary>Estimated tokens of <paramref name="definitions"/>: name, description and schema text plus a small wrapper each.</summary>
    internal static int DefinitionTokens(IReadOnlyList<ToolDefinition> definitions, ITokenCounter counter)
    {
        long total = 0;
        foreach (var definition in definitions)
        {
            total += (long)counter.Count(definition.Name)
                     + counter.Count(definition.Description)
                     + counter.Count(definition.InputSchemaJson)
                     + ToolDefinitionOverheadTokens;
        }

        return (int)Math.Min(int.MaxValue, total);
    }

    private int OwnTokens(AgentInstance instance) => Estimate(instance.Messages, 0);

    /// <summary>
    /// Tokens automatic summarization can never drop: the inherited prefix (untouchable — it is what makes a fork's prompt
    /// cache reusable), the stable prefix and tool definitions every request carries, and the newest messages the summarizer
    /// must keep (<paramref name="keepRecent"/> is what it is asked for, cut to what the instance actually has). The current
    /// summary counts as zero: a pass can always rewrite it smaller, so charging its size here would abandon an instance
    /// that a summary could still help. This is a lower bound, and it is only computed once the context is over the line.
    /// </summary>
    private int IrreducibleTokens(AgentInstance instance, int toolTokens, int keepRecent) =>
        (int)Math.Min(
            int.MaxValue,
            (long)services.TokenCounter.Count(instance.Prompt.StablePrefix)
            + Math.Max(0, toolTokens)
            + Math.Min(keepRecent, OwnTokens(instance)));

    private int Estimate(List<AgentMessage> messages, int from)
    {
        if (from >= messages.Count)
        {
            return 0;
        }

        var slice = new List<ChatMessage>(messages.Count - from);
        for (var index = from; index < messages.Count; index++)
        {
            slice.Add(messages[index].Message);
        }

        return services.TokenCounter.Count(slice);
    }

    /// <summary>Usage recorded for another model no longer applies, and neither does that model's hysteresis.</summary>
    private static CompactionState SyncModel(AgentInstance instance)
    {
        var state = instance.Compaction;
        var key = ModelKey(instance.Definition.Model);
        if (state.ModelKey != key)
        {
            state.ModelKey = key;
            state.ForgetUsage();
            state.ResetHysteresis();
        }

        return state;
    }

    private static void RecordPromptUsage(AgentInstance instance, TokenUsage usage, int messagesAtRequest, int versionAtRequest)
    {
        // InputTokens already counts cache reads and writes in every adapter (Anthropic adds them up, OpenAI's prompt_tokens
        // includes cached tokens), so it is the whole prompt; adding the cache fields again would count them twice.
        var state = SyncModel(instance);
        state.LastPromptTokens = Math.Max(0, usage.InputTokens);
        state.MessagesAtRequest = messagesAtRequest;
        state.HistoryVersionAtRequest = versionAtRequest;
    }

    /// <summary>The slot-yield a tool may use while it waits on another command in the same workspace (see <see cref="ToolContext.YieldSlot"/>).</summary>
    /// <param name="ct">The turn's token, not a call's: the slot is taken back with it, so cancelling one waiting call cannot leave the agent without its permit.</param>
    private static IAsyncDisposable YieldCurrentSlot(CancellationToken ct) =>
        AgentScope.Current is { } scope ? (IAsyncDisposable)scope.Permit.Detach(ct) : NoYield.Instance;

    private sealed class NoYield : IAsyncDisposable
    {
        public static readonly NoYield Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Ends a run the harness stops for making no progress: the note becomes a real message —
    /// persisted, streamed as a delta and returned — so the transcript, the screen and the parent agent all say the same thing
    /// about why the run ended early. Only streamed text would leave the store behind; only a return value would leave the
    /// screen behind.
    /// </summary>
    private async ValueTask<AgentRunResult> StopByHarnessAsync(
        AgentInstance instance,
        string text,
        StopReason stop,
        DateTimeOffset turnStartedAt,
        IAgentEventSink sink,
        CancellationToken ct)
    {
        instance.AppendText(text);
        instance.CommitText(text);
        var lastSeq = await PersistAsync(instance, new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]), null, ct).ConfigureAwait(false);
        sink.Emit(new AgentTextDelta(instance.Id, text));
        sink.Emit(new AgentTurnCompleted(instance.Id, instance.Usage, stop, instance.StreamElapsed, turnStartedAt, DateTimeOffset.UtcNow, lastSeq));
        return new AgentRunResult(text, instance.Usage, stop);
    }

    /// <summary>
    /// How many of the turn's previous batches a repeat is looked for in: a cycle of up to this many steps (A, B, A, B...) is
    /// caught, not only the same batch twice in a row. With no request cap, the nudge and then the stop are what end a run
    /// whose work no longer fits its window.
    /// </summary>
    private const int RecentBatchCount = 4;

    /// <summary>
    /// Whether one batch produced no new evidence. Two shapes qualify: every call (with its result) repeats one of the last
    /// <see cref="RecentBatchCount"/> batches byte for byte, or every call was a read-only search and every result says it
    /// matched nothing. Deliberately narrow: a call whose answer changed - a build after an edit, a poll that moved on - is new
    /// evidence whatever it repeats, and a shell, edit or build failure says nothing about the question being asked, so a
    /// failure only counts when it is the same failure again.
    /// </summary>
    private static bool IsNoEvidence(
        bool repeated, ToolCallBlock[] calls, ContentBlock[] results, (string Parent, InnerToolCall Call)[] inner)
    {
        if (repeated)
        {
            return true;
        }

        // A script's searches are the batch's searches: a script is replaced by the calls it made. A script that made none
        // only computed, which is not a search that came back empty, so it stays and keeps the batch from counting.
        if (inner.Length > 0 && calls.Length == results.Length)
        {
            var (innerBlocks, innerResults) = InnerBlocks([.. inner.Select(static entry => entry.Call)]);
            var parents = inner.Select(static entry => entry.Parent).ToHashSet(StringComparer.Ordinal);
            var keptCalls = new List<ToolCallBlock>(calls.Length + inner.Length);
            var keptResults = new List<ContentBlock>(calls.Length + inner.Length);
            for (var index = 0; index < calls.Length; index++)
            {
                if (!parents.Contains(calls[index].Id))
                {
                    keptCalls.Add(calls[index]);
                    keptResults.Add(results[index]);
                }
            }

            keptCalls.AddRange(innerBlocks);
            keptResults.AddRange(innerResults);
            calls = [.. keptCalls];
            results = [.. keptResults];
        }

        if (calls.Length != results.Length)
        {
            return false;
        }

        for (var index = 0; index < calls.Length; index++)
        {
            if (!IsSearchTool(calls[index].Name)
                || results[index] is not ToolResultBlock { IsError: false } result
                || !IsEmptySearchResult(result))
            {
                return false;
            }
        }

        return calls.Length > 0;
    }

    /// <summary>
    /// One call of a batch as the repeat check sees it: its name and input, and its result block by block - an image by its
    /// data, never by its placeholder, so two different screenshots of the same size are two different answers. The result is
    /// the one the tool returned, held before the harness appends anything to it.
    /// </summary>
    private readonly record struct BatchCall(ToolCallBlock Call, ToolResultBlock? Result)
    {
        public static BatchCall[] Of(ToolCallBlock[] calls, ContentBlock[] results)
        {
            var batch = new BatchCall[calls.Length];
            for (var index = 0; index < calls.Length; index++)
            {
                batch[index] = new BatchCall(calls[index], index < results.Length ? results[index] as ToolResultBlock : null);
            }

            return batch;
        }

        public bool Repeats(BatchCall other) =>
            string.Equals(Call.Name, other.Call.Name, StringComparison.Ordinal)
            && string.Equals(Call.ArgumentsJson, other.Call.ArgumentsJson, StringComparison.Ordinal)
            && SameAnswer(Result, other.Result);

        private static bool SameAnswer(ToolResultBlock? left, ToolResultBlock? right)
        {
            if (left is null || right is null)
            {
                return left is null && right is null;
            }

            if (left.IsError != right.IsError || left.Blocks.Count != right.Blocks.Count)
            {
                return false;
            }

            for (var index = 0; index < left.Blocks.Count; index++)
            {
                if (!Equals(left.Blocks[index], right.Blocks[index]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Whether every call of a batch, with its result, already happened in one of the recent batches.</summary>
    private static bool Repeats(BatchCall[] batch, Queue<BatchCall[]> recent)
    {
        if (batch.Length == 0)
        {
            return false;
        }

        foreach (var call in batch)
        {
            var seen = false;
            foreach (var earlier in recent)
            {
                foreach (var candidate in earlier)
                {
                    if (call.Repeats(candidate))
                    {
                        seen = true;
                        break;
                    }
                }

                if (seen)
                {
                    break;
                }
            }

            if (!seen)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Appends the harness's note to the batch's last result - where the model reads next, without a message of its own - and
    /// answers the amended result, or null when the batch has none.
    /// </summary>
    private static ToolResultBlock? WithNote(ContentBlock[] results, string note)
    {
        for (var index = results.Length - 1; index >= 0; index--)
        {
            if (results[index] is ToolResultBlock result)
            {
                var amended = result with { Blocks = [.. result.Blocks, new TextBlock(note)] };
                results[index] = amended;
                return amended;
            }
        }

        return null;
    }

    internal static string ScriptOnlyMessage(string name) =>
        $"'{name}' is only callable inside `run_code`: for built-ins use `(await Tools.CallAsync(new <PascalCase>Request(...))).ValueOrThrow()` (e.g. `web_search` → `WebSearchRequest`); for dynamic tools use `(await Tools.CallAsync(\"{name}\", new {{ ... }})).ValueOrThrow()` with schema from sync `Tools.Describe(\"{name}\")` (no `await`).";

    /// <summary>
    /// Whether a call can change files its arguments do not name, judged by call source and name: a provider-owned call
    /// (<see cref="ToolCallSource.ProviderOwned"/>, another agent's own tool call) enters it by source,
    /// as does <c>shell</c> and a script whose code reaches a command (any mention of `shell` or `bash` in its arguments —
    /// covers <c>new ShellRequest(...)</c> and <c>CallAsync("shell", ...)</c>). A plain-text check of a script is enough: it
    /// decides only whether the working tree is looked at, never what counts; a false positive costs one snapshot.
    /// </summary>
    private bool MayChangeTree(ToolCall call) =>
        services.WorkingTree is not null
        && (call.Source == ToolCallSource.ProviderOwned
            || string.Equals(call.Name, "shell", StringComparison.Ordinal)
            || (string.Equals(call.Name, ToolRegistry.ScriptToolName, StringComparison.Ordinal)
                && (call.ArgumentsJson.Contains("shell", StringComparison.OrdinalIgnoreCase)
                    || call.ArgumentsJson.Contains("bash", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// The paths one batch's own calls changed: the argument-named paths of the file tools whose calls did not fail (a
    /// <c>run_code</c> script's inner calls included - denied or refused inner calls never ran), plus the working-tree
    /// difference around a command. These are the paths the app's write journal records for the session.
    /// </summary>
    private static IReadOnlyList<string> BatchWrittenPaths(ToolCallBlock[] calls, ContentBlock[] results, BatchLog log)
    {
        var written = new SortedSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < calls.Length; index++)
        {
            if (index < results.Length && results[index] is ToolResultBlock { IsError: true })
            {
                continue;
            }

            foreach (var path in WrittenPaths(calls[index].Name, calls[index].ArgumentsJson))
            {
                written.Add(path);
            }
        }

        foreach (var (_, call) in log.Inner)
        {
            if (call.Outcome is not (InnerCallOutcome.Ok or InnerCallOutcome.Failed))
            {
                continue;
            }

            foreach (var path in WrittenPaths(call.Name, call.ArgumentsJson))
            {
                written.Add(path);
            }
        }

        foreach (var path in NormalizeChangedPaths(log.Changed))
        {
            written.Add(path);
        }

        return [.. written];
    }

    /// <summary>
    /// The file tools that change a file and the argument naming it. <c>copy</c> and <c>move</c> name their target (a
    /// <c>move</c>'s source counts too).
    /// </summary>
    private static readonly FrozenDictionary<string, string> PathArguments =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["edit"] = "path",
            ["write"] = "path",
            ["delete"] = "path",
            ["copy"] = "to",
            ["move"] = "to",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// The paths one file-tool call writes: <c>edit</c>/<c>write</c>/<c>delete</c> name one path (several for a delete
    /// array), <c>copy</c> and <c>move</c> name their target and a move names the path it leaves too.
    /// </summary>
    private static List<string> WrittenPaths(string toolName, string argumentsJson)
    {
        var paths = new List<string>();
        if (!PathArguments.TryGetValue(toolName, out var argument))
        {
            return paths;
        }

        paths.AddRange(StringArguments(argumentsJson, argument));
        if (string.Equals(toolName, "move", StringComparison.Ordinal))
        {
            paths.AddRange(StringArguments(argumentsJson, "from"));
        }

        return paths;
    }

    /// <summary>The paths a command changed, written the way the file tools' paths are: trimmed, '/' separators, no leading './'.</summary>
    private static List<string> NormalizeChangedPaths(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var normalized = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (path.Trim() is { Length: > 0 } trimmed)
            {
                var slashed = trimmed.Replace('\\', '/');
                normalized.Add(slashed.StartsWith("./", StringComparison.Ordinal) ? slashed[2..] : slashed);
            }
        }

        return normalized;
    }

    /// <summary>One string argument of a call: a single string, or the strings of an array (delete and copy take arrays).</summary>
    private static List<string> StringArguments(string argumentsJson, string name)
    {
        var values = new List<string>();
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return values;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(name, out var value))
            {
                return values;
            }

            var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value];
            foreach (var item in items)
            {
                // Trimmed, with one separator and no leading "./": `src\a.cs` and `./src/a.cs` are one file, not two.
                if (item.ValueKind == JsonValueKind.String && item.GetString()?.Trim() is { Length: > 0 } trimmed)
                {
                    var normalized = trimmed.Replace('\\', '/');
                    values.Add(normalized.StartsWith("./", StringComparison.Ordinal) ? normalized[2..] : normalized);
                }
            }
        }
        catch (JsonException exception)
        {
            // A malformed argument is the tool's own failure to report; the write journal simply records no path for it.
            ForgeLog.Warn("writes", $"tool arguments for '{name}' not parsed: {exception.Message}");
        }

        return values;
    }

    /// <summary>Paths one <c>[changed]</c> block lists; the rest are counted.</summary>
    internal const int MaxChangedListed = 50;

    /// <summary>
    /// The command's result with the files it changed appended as a <c>[changed]</c> block: the model learns what a build or a
    /// one-file app wrote from the working tree, not from what the program chose to print.
    /// </summary>
    /// <summary>How a call answered from earlier in the same turn says so; the receipt and its number are unchanged.</summary>
    private static readonly string SameCallAgain = string.Concat(
        Environment.NewLine,
        Environment.NewLine,
        HarnessMarkers.Fact("same call repeated in this turn: it was not run again; the number and result are the ones above"));

    /// <summary>
    /// The command's result with the files it changed appended as a <c>[changed]</c> footer: the model learns what a build or a
    /// one-file app wrote from the working tree, not from what the program chose to print. A footer, not text, so a long
    /// result's preview cannot cut the one block that names the writes.
    /// </summary>
    internal static ToolResult WithChangedFiles(ToolResult result, IReadOnlyList<string> changed)
    {
        if (changed.Count == 0)
        {
            return result;
        }

        var listed = Math.Min(changed.Count, MaxChangedListed);
        var text = new System.Text.StringBuilder(32 + (listed * 32));
        text.Append(HarnessMarkers.Fact("changed " + changed.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (changed.Count == 1 ? " file" : " files"))).Append('\n');
        for (var index = 0; index < listed; index++)
        {
            text.Append("- ").Append(changed[index]).Append('\n');
        }

        if (changed.Count > listed)
        {
            text.Append(HarnessMarkers.Fact((changed.Count - listed).ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " more not listed")).Append('\n');
        }

        var block = text.ToString().TrimEnd('\n');
        return result with { Footer = string.IsNullOrEmpty(result.Footer) ? block : result.Footer + "\n\n" + block };
    }

    /// <summary>The working tree's changed files, or null when it cannot be read (not a repository, git failed, cancelled).</summary>
    private async Task<IReadOnlyDictionary<string, FileVersion>?> SnapshotAsync(string workingDirectory, CancellationToken ct)
    {
        try
        {
            return await services.WorkingTree!.SnapshotAsync(workingDirectory, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// What one tool batch learned besides its results: the inner calls of its scripts, each with the call that ran it, and
    /// the files a command changed on disk. Written from whichever thread a call ends on.
    /// </summary>
    private sealed class BatchLog
    {
        private readonly List<(string Parent, InnerToolCall Call)> inner = [];
        private readonly List<string> changed = [];

        public (string Parent, InnerToolCall Call)[] Inner
        {
            get
            {
                lock (inner)
                {
                    return [.. inner];
                }
            }
        }

        public string[] Changed
        {
            get
            {
                lock (changed)
                {
                    return [.. changed];
                }
            }
        }

        public void AddInner(string parent, InnerToolCall call)
        {
            lock (inner)
            {
                inner.Add((parent, call));
            }
        }

        public void AddChanged(IReadOnlyList<string> paths)
        {
            lock (changed)
            {
                changed.AddRange(paths);
            }
        }
    }

    /// <summary>A script's inner calls as the blocks a direct call would have left, paired by index.</summary>
    private static (ToolCallBlock[] Calls, ContentBlock[] Results) InnerBlocks(InnerToolCall[] inner)
    {
        var blocks = new ToolCallBlock[inner.Length];
        var results = new ContentBlock[inner.Length];
        for (var index = 0; index < inner.Length; index++)
        {
            var id = "inner-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            blocks[index] = new ToolCallBlock(id, inner[index].Name, inner[index].ArgumentsJson);
            results[index] = new ToolResultBlock(
                id, inner[index].Content, IsError: inner[index].Outcome != InnerCallOutcome.Ok);
        }

        return (blocks, results);
    }

    /// <summary>
    /// The read-only tools whose empty answer means "the question is unchanged". The names are Forge.IO's, and the loop only
    /// compares them: depending on Forge.IO from Forge.Core would point the module arrow the wrong way, so they are spelled
    /// here where the decision is made.
    /// </summary>
    private static bool IsSearchTool(string name) =>
        string.Equals(name, "grep", StringComparison.Ordinal)
        || string.Equals(name, "find", StringComparison.Ordinal)
        || string.Equals(name, "ls", StringComparison.Ordinal);

    private static bool IsEmptySearchResult(ToolResultBlock result) =>
        result.Blocks is [TextBlock text]
        && (text.Text.StartsWith("no matches", StringComparison.Ordinal) || string.Equals(text.Text, "(empty)", StringComparison.Ordinal));

    /// <summary>What a no-progress stop returns: everything the run produced, and one line saying why it ended early.</summary>
    private static string NoEvidenceNudge(int turns) =>
        HarnessMarkers.Reminder(
            $"the last {turns} steps brought nothing new - searches that matched nothing, or calls repeating earlier ones "
            + "with the same results. Change the approach, or answer with what you have: one more step like these ends the turn.");

    /// <summary>
    /// How long one turn may run before the harness reminds the model of the task. It is a reminder, not a stop: every agent kind
    /// (a read-only reviewer as much as an implementer) can spend a long turn, and the only message is how long it has been and
    /// not to drift away from the task.
    /// </summary>
    internal const int ElapsedReminderMinutes = 10;

    private static string ElapsedReminder(int minutes) =>
        HarnessMarkers.Reminder(
            $"you have been working in this single-turn session for over {minutes} minutes. Stay on the task's main line; "
            + "do not drift into unrelated work");

    private static string NoEvidenceText(AgentInstance instance, int turns)
    {
        var partial = instance.RunText;
        var reason = $"stopped: {turns} consecutive steps brought no new evidence (searches that matched nothing, or calls repeating earlier ones with the same results).";
        return partial.Length == 0
            ? HarnessMarkers.Reminder(reason + " No result was produced.")
            : partial + "\n\n" + HarnessMarkers.Reminder(reason + " Partial result above.");
    }

    private static string ModelKey(ModelSettings model) => string.Concat(model.ProviderId, "\u001f", model.Model);

    private async ValueTask<(ContentBlock[] Results, string? Steering, BatchLog Log)> ExecuteToolsAsync(
        AgentInstance instance,
        ToolSelection tools,
        ToolCallBlock[] calls,
        SubAgentRun? control,
        IExternalToolBridge? bridge,
        Dictionary<string, ToolResult> repeats,
        IAgentEventSink sink,
        long messageSeq,
        CancellationToken ct)
    {
        var results = new ContentBlock?[calls.Length];
        var log = new BatchLog();
        var context = new ToolContext(instance.SessionId, instance.WorkingDirectory, instance.Depth)
        {
            AgentId = instance.Id,
            AgentName = instance.Definition.Name,
            MessageSeq = messageSeq,
            ReceiptTurn = instance.ReceiptTurn,
            AnsweredSessionIds = instance.AnsweredSessionIds,
            Tools = tools.Current(),
            YieldSlot = _ => YieldCurrentSlot(ct),
            FileVersions = instance.FileVersions,
            ScratchDirectory = WorkspaceLayout.SessionScratchPath(instance.WorkingDirectory, instance.SessionId),
        };
        string? steering = null;
        try
        {
            var index = 0;
            while (index < calls.Length)
            {
                if (control is not null && control.TakeSteering() is { } instruction)
                {
                    steering = instruction;
                    var dropped = calls.Length - index;
                    for (var skipped = index; skipped < calls.Length; skipped++)
                    {
                        results[skipped] = new ToolResultBlock(calls[skipped].Id, SkippedResult, IsError: true);
                    }

                    sink.Emit(new AgentSubAgentSteered(instance.Id, instruction, dropped, DateTimeOffset.UtcNow));
                    break;
                }

                ct.ThrowIfCancellationRequested();
                var current = tools.Current();
                var end = index;
                while (end < calls.Length && IsReadOnly(current, calls[end]))
                {
                    end++;
                }

                if (end == index)
                {
                    results[index] = await RunOneAsync(instance, tools, calls[index], context, bridge, log, repeats, sink, messageSeq, ct).ConfigureAwait(false);
                    index++;
                }
                else
                {
                    await RunBatchAsync(instance, tools, calls, results, index, end, context, bridge, log, repeats, sink, messageSeq, ct).ConfigureAwait(false);
                    index = end;
                }
            }

            if (steering is null && control is not null && control.TakeSteering() is { } trailing)
            {
                steering = trailing;
                sink.Emit(new AgentSubAgentSteered(instance.Id, trailing, 0, DateTimeOffset.UtcNow));
            }
        }
        catch (Exception)
        {
            var fallback = ct.IsCancellationRequested ? "Cancelled." : "The tool call did not complete.";
            var completed = Complete(calls, results, fallback);
            var storedSeq = await PersistAsync(instance, new ChatMessage(MessageRole.Tool, completed), null, CancellationToken.None)
                .ConfigureAwait(false);
            EmitToolPersisted(sink, instance.Id, completed, storedSeq);
            throw;
        }

        return (Complete(calls, results, "Cancelled."), steering, log);
    }

    private async Task RunBatchAsync(
        AgentInstance instance,
        ToolSelection tools,
        ToolCallBlock[] calls,
        ContentBlock?[] results,
        int from,
        int to,
        ToolContext context,
        IExternalToolBridge? bridge,
        BatchLog log,
        Dictionary<string, ToolResult> repeats,
        IAgentEventSink sink,
        long messageSeq,
        CancellationToken ct)
    {
        await RunCallsAsync(
                calls,
                results,
                from,
                to,
                call => RunOneAsync(instance, tools, call, context, bridge, log, repeats, sink, messageSeq, ct))
            .ConfigureAwait(false);

        // The whole set has answered, each call into its own slot; only then does a cancelled turn end the run, so the tool
        // message it leaves behind names what every call actually did instead of marking them all cancelled.
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Runs one batch's calls concurrently and writes each outcome into <paramref name="results"/> at that call's index the
    /// moment it is known. The fan-out is total on purpose: a call stopped on its own becomes its own
    /// <see cref="CancelledByUserResult"/> and a failing one its own error result, so <see cref="Task.WhenAll(Task[])"/> is a
    /// rendezvous rather than a failure channel - one stopped call used to take the other three's finished results down with
    /// it, and the model was told all four were cancelled while three children were still running. Ending a cancelled turn
    /// is the caller's business, after the set has answered.
    /// </summary>
    internal static async Task RunCallsAsync(
        ToolCallBlock[] calls,
        ContentBlock?[] results,
        int from,
        int to,
        Func<ToolCallBlock, Task<ContentBlock>> run)
    {
        var batch = new Task[to - from];
        for (var index = from; index < to; index++)
        {
            batch[index - from] = RunIntoAsync(calls[index], results, index, run);
        }

        await Task.WhenAll(batch).ConfigureAwait(false);

        static async Task RunIntoAsync(
            ToolCallBlock call,
            ContentBlock?[] results,
            int index,
            Func<ToolCallBlock, Task<ContentBlock>> run)
        {
            try
            {
                results[index] = await run(call).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                results[index] = new ToolResultBlock(call.Id, CancelledByUserResult, IsError: true);
            }
            catch (Exception exception)
            {
                results[index] = new ToolResultBlock(call.Id, exception.Message, IsError: true);
            }
        }
    }

    /// <summary>What this turn already answered for the same call, read under the lock its writer takes.</summary>
    private static ToolResult? FirstRepeatedCall(Dictionary<string, ToolResult> repeats, string key)
    {
        lock (repeats)
        {
            return repeats.TryGetValue(key, out var first) ? first : null;
        }
    }

    /// <summary>
    /// Runs one provider-owned call: an ACP agent's own tool call. Forge's registry is not consulted (the name belongs to the
    /// agent), the policy is not evaluated here (the bridge asks through the delegate bound at the turn's start), and the
    /// bridge waits for the result the agent reports. The result is persisted and shown like any other tool result. The
    /// working tree before and after the call is the turn's record of what the agent changed on disk.
    /// </summary>
    private async Task<ContentBlock> RunProviderOwnedAsync(
        AgentInstance instance,
        ToolCallBlock block,
        IExternalToolBridge? bridge,
        BatchLog log,
        IAgentEventSink sink,
        long messageSeq,
        CancellationToken ct)
    {
        var call = new ToolCall(block.Id, block.Name, block.ArgumentsJson) { Source = ToolCallSource.ProviderOwned };
        sink.Emit(new AgentToolStarted(instance.Id, call, AwaitingApproval: false) { MessageSeq = messageSeq });
        ToolResult result;
        var before = MayChangeTree(call) ? await SnapshotAsync(instance.WorkingDirectory, ct).ConfigureAwait(false) : null;
        try
        {
            result = bridge is null
                ? new ToolResult("The provider-owned call has no bridge.", IsError: true)
                : await bridge.ExecuteAsync(call, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            result = new ToolResult(exception.Message, IsError: true);
        }

        // Danger first, then the harness's own block (the normal path's order): the [changed] footer is not the agent's
        // payload and must never be escaped along with it.
        result = Defused(result);
        if (before is not null && await SnapshotAsync(instance.WorkingDirectory, ct).ConfigureAwait(false) is { } after)
        {
            var changed = WorkingTreeDiff.Changed(before, after);
            log.AddChanged(changed);
            result = WithChangedFiles(result, changed);
        }

        result = await SpillAsync(instance, block.Name, result, ct).ConfigureAwait(false);
        sink.Emit(new AgentToolFinished(instance.Id, call, result));
        return new ToolResultBlock(block.Id, result.Blocks, result.IsError);
    }

    private async Task<ContentBlock> RunOneAsync(
        AgentInstance instance,
        ToolSelection tools,
        ToolCallBlock block,
        ToolContext context,
        IExternalToolBridge? bridge,
        BatchLog log,
        Dictionary<string, ToolResult> repeats,
        IAgentEventSink sink,
        long messageSeq,
        CancellationToken ct)
    {
        if (block.Source == ToolCallSource.ProviderOwned)
        {
            return await RunProviderOwnedAsync(instance, block, bridge, log, sink, messageSeq, ct).ConfigureAwait(false);
        }

        var call = new ToolCall(block.Id, block.Name, block.ArgumentsJson);
        var registry = tools.Current();
        if (!registry.TryGet(call.Name, out var tool))
        {
            return new ToolResultBlock(call.Id, UnknownToolMessage(registry, call.Name), IsError: true);
        }

        // Held, but offered only inside scripts: the model built this call without the tool's definition, so it is not run -
        // the answer is the way to make it.
        if (registry.IsScriptOnly(call.Name))
        {
            return new ToolResultBlock(call.Id, ScriptOnlyMessage(call.Name), IsError: true);
        }

        // A tool that declares a same-argument repeat as one call: this turn already answered it, so answer again from that
        // answer instead of doing the work a second time. The row still appears - the transcript has to show every call the
        // model made - and the answer says nothing ran.
        var repeatKey = tool is ITurnRepeatableTool repeatable ? string.Concat(call.Name, ":", repeatable.RepeatKey(call)) : null;
        if (repeatKey is not null && FirstRepeatedCall(repeats, repeatKey) is { } first)
        {
            sink.Emit(new AgentToolStarted(instance.Id, call, AwaitingApproval: false) { MessageSeq = messageSeq });
            var repeated = new ToolResult(first.Content + SameCallAgain, first.IsError);
            sink.Emit(new AgentToolFinished(instance.Id, call, repeated));
            return new ToolResultBlock(call.Id, repeated.Content, repeated.IsError);
        }

        var sideEffect = IToolSideEffectResolver.Of(tool, call);
        // A read-only call is allowed before its scope is ever read, so that scope is never computed: doing it would parse the
        // arguments of every read/ls/find/grep for an answer nobody consults.
        var scope = sideEffect == ToolSideEffect.ReadOnly
            ? ToolCallScope.InsideWorkspace
            : ToolScopes.Of(tool, call, instance.WorkingDirectory);
        var request = new ApprovalRequest(
            call.Name,
            call.ArgumentsJson,
            sideEffect,
            instance.WorkingDirectory,
            Scope: scope);

        // A call the tool refuses outright never reaches the card: the answer is the tool's own text, and a click on a call that
        // is going to fail anyway is a click the user pays for nothing. Only calls that resolved outside the workspace can be
        // in a temp folder, so a call that stayed inside never pays for this check.
        if (scope == ToolCallScope.OutsideWorkspace
            && tool is IToolCallRefusal gate
            && gate.RefusalOf(call, context) is { } refused)
        {
            sink.Emit(new AgentToolStarted(instance.Id, call, AwaitingApproval: false) { MessageSeq = messageSeq });
            var refusal = new ToolResult(refused, IsError: true);
            sink.Emit(new AgentToolFinished(instance.Id, call, refusal));
            return new ToolResultBlock(call.Id, refusal.Content, refusal.IsError);
        }

        // The loop has committed to this call, whether or not the user still has to allow it: the row appears now, and says
        // which half it is in. Emitting this before the gate is what keeps a call that waits for the user on screen instead
        // of showing nothing until the answer arrives.
        // A tool that must be confirmed for this call says so itself: "remove this extension for good" is per call, and the
        // policy's rules are keyed by name only. It escalates an allow to an ask and never touches a denial - the interface
        // promises it can only make the call stricter.
        var policy = services.Policy.Evaluate(request);
        var mode = policy == ApprovalMode.Allow && IToolCallConfirmation.Of(tool, call) ? ApprovalMode.Ask : policy;
        var awaitingApproval = mode == ApprovalMode.Ask;
        sink.Emit(new AgentToolStarted(instance.Id, call, awaitingApproval) { MessageSeq = messageSeq });

        if (!await IsApprovedAsync(mode, request, ct).ConfigureAwait(false))
        {
            // Denied: the denied event is this call's terminal one (a denied call is never invoked), so no finished follows it.
            sink.Emit(new AgentApprovalDenied(instance.Id, call));
            return new ToolResultBlock(call.Id, HarnessMarkers.Reminder("The user denied this tool call."), IsError: true);
        }

        // The call's own token, linked to the turn's: a turn cancel still reaches every call, and CancelToolCall reaches this
        // one only. Registered before the running event, so a stop pressed as soon as the row shows one finds it.
        var callSource = toolCalls.Begin(instance.Id, call.Id, ct);
        ToolResult result;
        try
        {
            if (awaitingApproval)
            {
                // It was waiting on the user; now it runs.
                sink.Emit(new AgentToolRunning(instance.Id, call));
            }

            // Only a call the policy put outside the workspace and the user allowed may resolve its paths outside it; a call
            // that stayed inside keeps the tools' own containment check as the second gate.
            var callContext = context with
            {
                Progress = tail => sink.Emit(new AgentToolProgress(instance.Id, call, tail)),
                OutOfWorkspaceAllowed = scope == ToolCallScope.OutsideWorkspace,
                InnerCalls = innerCall =>
                {
                    log.AddInner(call.Id, innerCall);
                    sink.Emit(new AgentInnerToolFinished(instance.Id, call, innerCall));
                },
            };

            // A command changes files no argument names (a build's generated file, a one-file app's rewrite): the working
            // tree before and after it is the only record of what it touched.
            var before = MayChangeTree(call) ? await SnapshotAsync(instance.WorkingDirectory, callSource.Token).ConfigureAwait(false) : null;
            result = await tool.InvokeAsync(call, callContext, callSource.Token).ConfigureAwait(false);

            // The one place untrusted text enters the context: a file's own bytes, a command's output, a web page, an MCP
            // result. Anything in it that spells the reminder tag is escaped here, before the harness adds reminders of its
            // own - so a payload cannot forge the shape the model is told to obey, and the harness's own markers stay intact.
            result = Defused(result);

            if (before is not null && await SnapshotAsync(instance.WorkingDirectory, callSource.Token).ConfigureAwait(false) is { } after)
            {
                var changed = WorkingTreeDiff.Changed(before, after);
                log.AddChanged(changed);
                result = WithChangedFiles(result, changed);
            }

            if (repeatKey is not null)
            {
                // Under the turn's own lock: calls of one batch run concurrently, and two identical ones must still leave the
                // ledger in one piece (the earlier of them owns the entry).
                lock (repeats)
                {
                    repeats.TryAdd(repeatKey, result);
                }

            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (callSource.IsCancellationRequested)
        {
            // Stopped on its own (the turn's token is untouched, checked above): a normal error result, so the model sees what
            // happened and the turn continues with the other calls.
            result = new ToolResult(CancelledByUserResult, IsError: true);
        }
        catch (Exception exception)
        {
            result = new ToolResult(exception.Message, IsError: true);
        }
        finally
        {
            toolCalls.End(instance.Id, call.Id, callSource);
        }

        result = await SpillAsync(instance, tool.Definition.Name, result, ct).ConfigureAwait(false);
        sink.Emit(new AgentToolFinished(instance.Id, call, result));
        return new ToolResultBlock(call.Id, result.Blocks, result.IsError);
    }

    /// <summary>
    /// The answer to a call for a tool this agent does not hold. It names the tools it does hold: an agent told only that
    /// "shell" is unknown has nothing to switch to, and no way to tell a typo from a kind that is simply not offered to it.
    /// </summary>
    private static string UnknownToolMessage(ToolRegistry registry, string name)
    {
        if (registry.Definitions.Count == 0)
        {
            return $"Unknown tool '{name}'.";
        }

        var builder = new StringBuilder($"Unknown tool '{name}'. Available: ");
        for (var index = 0; index < registry.Definitions.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(", ");
            }

            builder.Append(registry.Definitions[index].Name);
        }

        return builder.Append('.').ToString();
    }

    /// <summary>
    /// Answers whether the call may run. The caller has already evaluated the policy (that answer is what
    /// <see cref="AgentToolStarted"/> reports as <c>AwaitingApproval</c>), so only the asking branch is left here.
    /// </summary>
    private async ValueTask<bool> IsApprovedAsync(ApprovalMode mode, ApprovalRequest request, CancellationToken ct)
    {
        if (mode != ApprovalMode.Ask)
        {
            return mode == ApprovalMode.Allow;
        }

        if (services.ApprovalHandler is not { } handler)
        {
            return false;
        }

        // The host is being disposed: nobody will answer a card any more, so the call is denied - the same denial a
        // released session's approval handler gives, which is what a turn still unwinding there already sees.
        lock (approvalLock)
        {
            if (approvalState != ApprovalLive)
            {
                return false;
            }

            approvalUsers++;
        }

        var acquired = false;
        try
        {
            await approvalGate.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            return await handler.RequestAsync(request, ct).ConfigureAwait(false) == ApprovalDecision.Allow;
        }
        finally
        {
            // Released outside the lock: completing a waiter can run its continuation on this thread, and the lock must not
            // be held for that. The user count drops only afterwards - the release is the semaphore's last touch, and the
            // gate cannot be handed to Dispose while this ask still counts as inside it.
            if (acquired)
            {
                approvalGate.Release();
            }

            SemaphoreSlim? handed = null;
            lock (approvalLock)
            {
                approvalUsers--;
                if (approvalUsers == 0 && approvalState == ApprovalClosing)
                {
                    // This ask was the last one inside, so it hands the gate over; a Dispose call racing here finds the
                    // state already closed and does nothing.
                    approvalState = ApprovalClosed;
                    handed = approvalGate;
                }
            }

            handed?.Dispose();
        }
    }

    /// <summary>
    /// Releases the loop's one owned primitive: the approval gate. Safe against turns that are still unwinding - an ask
    /// already inside the gate finishes (its card was already answered, or denied by a released handler) and the last one
    /// out disposes the semaphore, so nobody ever touches a disposed <see cref="SemaphoreSlim"/>. New asks from here on
    /// are denied, which is what a turn unwinding on a released runtime already receives from the disposed approval
    /// handler. Idempotent, and it stops nothing: ending runs is the host's and the app's stop paths.
    /// </summary>
    public void Dispose()
    {
        SemaphoreSlim? handed = null;
        lock (approvalLock)
        {
            if (approvalState == ApprovalClosed)
            {
                return;
            }

            approvalState = ApprovalClosing;
            if (approvalUsers == 0)
            {
                // Nobody is inside, so this call owns the handover; disposed outside the lock to keep it cheap.
                approvalState = ApprovalClosed;
                handed = approvalGate;
            }
        }

        handed?.Dispose();
    }

    /// <summary>
    /// The loop's one place that shortens an oversized tool result. The harness's footer - a script's call ledger, the files a
    /// command changed - is not the tool's output: it is taken off the result first and appended after the preview and its
    /// receipt, so the part of the text that records what actually happened can never be the part a preview cuts.
    /// </summary>
    private async Task<ToolResult> SpillAsync(AgentInstance instance, string toolName, ToolResult result, CancellationToken ct)
    {
        var footer = result.Footer;
        if (string.IsNullOrEmpty(footer))
        {
            return await SpillCoreAsync(instance, toolName, result, ct).ConfigureAwait(false);
        }

        var spilled = await SpillCoreAsync(instance, toolName, result with { Footer = null }, ct).ConfigureAwait(false);
        return AppendFooter(spilled, footer);
    }

    /// <summary>
    /// The result with every text block's reminder tags neutralized (<see cref="HarnessMarkers.Defuse"/>). Applied once, where
    /// a tool's answer enters the loop, so the harness's own reminders - added afterwards as a footer or an amendment - are
    /// never escaped along with the payload and no caller has to remember to defuse on its own.
    /// </summary>
    private static ToolResult Defused(ToolResult result)
    {
        var blocks = result.Blocks;
        List<ContentBlock>? copy = null;
        for (var index = 0; index < blocks.Count; index++)
        {
            if (blocks[index] is not TextBlock text)
            {
                continue;
            }

            var defused = HarnessMarkers.Defuse(text.Text);
            if (ReferenceEquals(defused, text.Text) || string.Equals(defused, text.Text, StringComparison.Ordinal))
            {
                continue;
            }

            copy ??= [.. blocks];
            copy[index] = new TextBlock(defused);
        }

        return copy is null ? result : result with { Blocks = copy };
    }

    /// <summary>The footer after the tool's own text (and after a spill receipt), separated by a blank line so it reads as the
    /// harness's own block rather than the tail of the tool's output.</summary>
    private static ToolResult AppendFooter(ToolResult result, string footer)
    {
        var blocks = result.Blocks;
        if (blocks.Count > 0 && blocks[^1] is TextBlock last)
        {
            var separator = last.Text.Length == 0 ? string.Empty : last.Text[^1] == '\n' ? "\n" : "\n\n";
            return result with { Blocks = [.. blocks.Take(blocks.Count - 1), new TextBlock(last.Text + separator + footer)] };
        }

        return result with { Blocks = [.. blocks, new TextBlock(footer)] };
    }

    private async Task<ToolResult> SpillCoreAsync(AgentInstance instance, string toolName, ToolResult result, CancellationToken ct)
    {
        var budget = services.Options.Budget;
        // The budget is the one number: the preview is taken from the same object, so it can never be larger than the answer it
        // shortens (OutputBudget.Create already enforces that, and a "cut" that keeps more than the limit would be a cut that
        // grows the text).
        var threshold = budget.InlineChars;
        // The paged reader returns a single entry/message whole when it alone exceeds its budget, so its own hard cap is also
        // where the loop spills: a threshold the user raised above it must not leave one oversized answer inline, where nothing
        // can page it.
        var readersCapped = toolName is ReadSessionTool.Name;
        if (readersCapped)
        {
            threshold = Math.Min(threshold, ReadSessionTool.MaxOutputChars);
        }

        if (services.Artifacts is not { } artifacts || result.IsError || !budget.Spills)
        {
            return result;
        }

        // read_artifact is the one tool that is a read-back: its own window IS the budget, so moving its answer out would be a
        // receipt for a receipt. Every other tool - read and grep included - is spilled when it comes back over the budget,
        // because a self-paged tool that overran its budget has a bug and a silently oversized answer is the worst way to
        // find out.
        if (string.Equals(toolName, ReadArtifactTool.Name, StringComparison.Ordinal))
        {
            return result;
        }

        // Only the text is stored: an image is already bounded by whoever produced it, and it stays a block of the result (the provider adapters decide how the model receives it).
        var text = result.Blocks is [TextBlock only] ? only.Text : string.Join('\n', result.Blocks.OfType<TextBlock>().Select(static block => block.Text));
        if (text.Length <= threshold)
        {
            return result;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        var info = await artifacts
            .PutAsync(instance.SessionId, string.Concat(toolName, "-", instance.Id), bytes, ct)
            .ConfigureAwait(false);
        // Never the whole result: the note below describes a real cut, and a preview that covered everything would store a
        // second copy nobody needs while claiming nothing was left out.
        var preview = Math.Clamp(budget.PreviewChars, 0, text.Length - 1);
        if (readersCapped)
        {
            // Half the cap keeps the head and tail (plus the note) strictly under it.
            preview = Math.Min(preview, threshold / 2);
        }

        // Head and tail: the end of a command's output (an error summary, a result line) is as useful as its start.
        var head = preview - preview / 2;
        var tail = preview / 2;
        // Cut on character boundaries - half a surrogate pair arrives at the provider as an escape it cannot decode.
        if (head > 0 && char.IsLowSurrogate(text[head]))
        {
            head--;
        }

        var tailStart = text.Length - tail;
        if (tail > 0 && char.IsLowSurrogate(text[tailStart]))
        {
            tailStart--;
        }

        if (tailStart < head)
        {
            tailStart = head;
        }

        var lines = SpillNote.LineCount(text);
        var builder = new StringBuilder(preview + 256);
        builder.Append(text, 0, head);
        if (tailStart > head)
        {
            builder.Append('\n').Append(HarnessMarkers.Fact("cut")).Append('\n').Append(text, tailStart, text.Length - tailStart);
        }

        builder.Append("\n\n").Append(SpillNote.Render(
            info.Id,
            head,
            text.Length - tailStart,
            text.Length,
            lines,
            lines > 400 ? -400 : 1));
        var spilled = new List<ContentBlock> { new TextBlock(builder.ToString()) };
        spilled.AddRange(result.Blocks.OfType<ImageBlock>());
        return result with { Blocks = spilled };
    }

    /// <summary>
    /// Persists one conversation message and answers the seq the store gave it, 0 when no store is attached: the run-end
    /// event carries that seq so the turn's metrics row can name its exact stream position.
    /// </summary>
    private async Task<long> PersistAsync(AgentInstance instance, ChatMessage message, TokenUsage? usage, CancellationToken ct)
    {
        var seq = services.Store is null
            ? 0
            : await services.Store.AppendAsync(instance.SessionId, message, usage, ct).ConfigureAwait(false);
        instance.Add(message, seq);
        return seq;
    }

    /// <summary>The number of non-empty reasoning blocks the stored assistant message holds, in order.</summary>
    private static int CountThinkingBlocks(ChatMessage message)
    {
        var count = 0;
        foreach (var block in message.Content)
        {
            if (block is ThinkingBlock { Text.Length: > 0 })
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Reports the stored position of each result of a persisted tool message: the transcript binds a call row's result
    /// text to the seq instead of keeping it (the drawer reads it back from the store). Nothing is reported for a host
    /// without a store (seq 0) - the row simply keeps its text.
    /// </summary>
    private static void EmitToolPersisted(IAgentEventSink sink, string agentId, ContentBlock[] results, long seq)
    {
        if (seq <= 0)
        {
            return;
        }

        foreach (var block in results)
        {
            if (block is ToolResultBlock result && result.CallId.Length > 0)
            {
                sink.Emit(new AgentToolPersisted(agentId, result.CallId, seq));
            }
        }
    }

    /// <summary>Best-effort activity marker for the session list; a store failure must not fail the turn.</summary>
    private async ValueTask TouchAsync(AgentInstance instance, CancellationToken ct)
    {
        if (services.Sessions is not { } sessions)
        {
            return;
        }

        try
        {
            await sessions.TouchAsync(instance.SessionId, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            // A missed timestamp update outlives nothing: the next turn touches the session again. It is still a store
            // failure the user would otherwise only notice as a stale "last used" ordering. The area stays greppable;
            // the session id travels in the message, because Report writes the area alone and a bare "session.touch"
            // line cannot be traced back to a conversation.
            ForgeLog.Error("session.touch", $"session={instance.SessionId}", exception);
        }
    }

    private static ContentBlock[] Complete(ToolCallBlock[] calls, ContentBlock?[] results, string fallback)
    {
        var content = new ContentBlock[calls.Length];
        for (var index = 0; index < calls.Length; index++)
        {
            content[index] = results[index] ?? new ToolResultBlock(calls[index].Id, fallback, IsError: true);
        }

        return content;
    }

    private static bool IsReadOnly(ToolRegistry tools, ToolCallBlock block) =>
        // A provider-owned call is never a read-only batch member: it runs alone and in order through the bridge.
        block.Source != ToolCallSource.ProviderOwned
        && tools.TryGet(block.Name, out var tool)
        && IToolSideEffectResolver.Of(tool, new ToolCall(block.Id, block.Name, block.ArgumentsJson)) == ToolSideEffect.ReadOnly;

    /// <summary>
    /// One run's view of the host's live tool surface. The registry is selected once and reused while the published
    /// version stays the same, so a steady run allocates nothing per request and keeps sending the identical definition
    /// list (and the identical prompt cache entry); a version change, which only a tool replacement causes, re-selects with
    /// the same allow-list and depth rules. Refreshing is lock-free: two racing callers may each select a registry, and
    /// both publish an equivalent snapshot.
    /// </summary>
    private sealed class ToolSelection(
        ToolSurface surface,
        IReadOnlyList<string>? toolNames,
        bool canSpawn,
        IReadOnlyList<string> subAgentTools,
        bool isRoot,
        bool canMessage,
        bool userSession)
    {
        private Selected? selected;

        /// <summary>The registry to use right now: the cached one unless the host published a new tool set.</summary>
        public ToolRegistry Current() => CurrentSelection().Registry;

        /// <summary>
        /// Estimated tokens of the current registry's definitions, counted once per published version and instance (the
        /// instance's tool selection is fixed, and only the run holding the instance touches <paramref name="state"/>).
        /// </summary>
        public int DefinitionTokens(CompactionState state, ITokenCounter counter)
        {
            var current = CurrentSelection();
            if (state.ToolTokensVersion != current.Version)
            {
                state.ToolTokens = AgentLoop.DefinitionTokens(current.Registry.Definitions, counter);
                state.ToolTokensVersion = current.Version;
            }

            return state.ToolTokens;
        }

        private Selected CurrentSelection()
        {
            var published = surface.Current;
            var cached = Volatile.Read(ref selected);
            if (cached is not null && cached.Version == published.Version)
            {
                return cached;
            }

            var fresh = new Selected(published.Version, published.Tools.Select(toolNames, canSpawn, subAgentTools, isRoot, canMessage, userSession));
            Volatile.Write(ref selected, fresh);
            return fresh;
        }

        private sealed record Selected(int Version, ToolRegistry Registry);
    }

    private static ToolCallBlock[] ToolCalls(ChatMessage message)
    {
        List<ToolCallBlock>? calls = null;
        foreach (var block in message.Content)
        {
            if (block is ToolCallBlock call)
            {
                calls ??= new List<ToolCallBlock>(2);
                calls.Add(call);
            }
        }

        return calls is null ? [] : [.. calls];
    }

    private static string Text(ChatMessage message)
    {
        // A single text block is already the flat text - the shape of every message the loop composes - and the
        // ledger's begin reads the opening user message's text on the hot path of every turn, so the fast path is the
        // one that keeps a steady-state request free of the builder the multi-block shape needs.
        if (message.Content is [TextBlock only])
        {
            return only.Text;
        }

        StringBuilder? builder = null;
        foreach (var block in message.Content)
        {
            if (block is not TextBlock text)
            {
                continue;
            }

            builder ??= new StringBuilder(text.Text.Length + 64);
            builder.Append(text.Text);
        }

        return builder?.ToString() ?? string.Empty;
    }
}
