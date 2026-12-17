using System.Text;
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
    ITokenCounter TokenCounter,
    AgentOptions Options,
    IReadOnlyList<string> SubAgentToolNames,
    Func<string, string?>? DynamicContext,
    Action<FirstRequestCacheReport>? CacheDiagnostics = null,
    ITurnLedgerStore? TurnLedger = null,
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
            // steps in front of the run's own protected block as well (the slot, the cache state, the ledger row): a throw
            // there would leave a mark standing, and a session whose ReceiptTurn never clears silently loses the delivery
            // tool for every later turn.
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
        var elisions = 0;
        var elidedItems = 0;
        var settledReplyChars = false;
        instance.LastReplyChars = 0;
        instance.LastTurnHasFolded = false;
        instance.LastTurnElidedCount = 0;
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
        // The managed history is rebuilt from the session's ledger before the turn's own message joins it: the model reads
        // the fold block plus one entry per finished turn, never the raw exchange of turns that already closed. A session
        // with no ledger rows (or a host without a ledger) keeps whatever history it already carried. A provider-owned turn
        // (ACP) is not Forge's history to rewrite: the agent owns its context, so the managed reload is closed for it
        // (forge-core-loop R16).
        if (!providerOwned)
        {
            await ReloadManagedAsync(instance, hasInFlightTurn: false, ct).ConfigureAwait(false);
        }
        var openingSeq = await PersistAsync(instance, input, null, ct).ConfigureAwait(false);

        // The turn's ledger row opens right after the opening user message is persisted: that message's seq is the row's
        // from-seq and its text is the row's task, and the row exists before the first model request, so every exit path -
        // normal end, no-evidence stop, a cancellation, a provider failure - has a row to settle. Best effort:
        // the shadow ledger observes the turn, it must never fail it (see SettleLedgerAsync for the settle half).
        var ledger = await BeginLedgerAsync(instance, input, openingSeq, ct).ConfigureAwait(false);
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
        var askUserDiscussionAwaiting = false;
        var askUserDeclinedAwaiting = false;
        var planApprovalRequiredSeen = false;
        var planApprovalAwaiting = false;

        try
        {
            // No request cap: a turn runs until the model answers, the user stops it, or the loop sees it going nowhere (see
            // forge-core "无进展收尾") - its own growth is what the in-turn shrink is for.
            for (var turn = 0; ; turn++)
            {
                ct.ThrowIfCancellationRequested();
                // The first request of a turn checks the trigger line, later ones the in-turn line (or the provider refusing the
                // request as too long); see FoldIfNeededAsync for what each one shrinks. A provider-owned turn never compacts:
                // the agent owns its context and Forge's folding would cut a turn that is still running on its side.
                var (foldedElided, foldedElidedItems, measuredContext) = providerOwned
                    ? (false, 0, (int?)null)
                    : await FoldIfNeededAsync(instance, tools, sink, urgent: turn > 0, ct).ConfigureAwait(false);
                if (foldedElided)
                {
                    elisions++;
                    elidedItems += foldedElidedItems;
                    instance.LastTurnElidedCount = elidedItems;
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
                        : BuildRequest(instance, registry.Definitions, tools, step: turn + 1, meterStartedAt, elisions, measuredContext);
                    if (turn == 0)
                    {
                        instance.LastTurnHasFolded = instance.HasFoldedBlock;
                    }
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
                        var (resend, elided, overflowElidedItems, afterOverflow) = await FoldAfterOverflowAsync(instance, tools, sink, exception, ct).ConfigureAwait(false);
                        if (elided)
                        {
                            elisions++;
                            elidedItems += overflowElidedItems;
                            instance.LastTurnElidedCount = elidedItems;
                        }

                        measuredContext = afterOverflow;
                        if (!resend)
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
                        ledger?.SwitchModel(fallback);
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
                // The reply's flat text is computed once and reused everywhere it is needed - the committed instance text,
                // the ledger's settle and the run's own result - so a host with a ledger never pays for it twice.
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

                            askUserDiscussionAwaiting = false;
                            askUserDeclinedAwaiting = false;
                            planApprovalAwaiting = false;
                            continue;
                        }

                        // The model is ready to hand the turn back, but the fallback says the inbox is read once more before it
                        // does (forge-core-loop "投递时机"): a report or a receipt that landed while this reply streamed would
                        // otherwise leave the turn with an answer that already says "still running". Anything in there keeps
                        // the turn going for one more round; only an empty inbox settles it.
                        if (await DeliverInterjectionsAsync(instance, sink).ConfigureAwait(false))
                        {
                            askUserDiscussionAwaiting = false;
                            askUserDeclinedAwaiting = false;
                            planApprovalAwaiting = false;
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

                    // The reply the model ended on is what the ledger keeps, exactly as the user saw it.
                    instance.LastReplyChars = finalText.Trim().Length;
                    settledReplyChars = true;
                    var settleStatus =
                        askUserDiscussionAwaiting || askUserDeclinedAwaiting || planApprovalAwaiting || EndsWithQuestion(answerText)
                            ? TurnLedgerStatus.AwaitingInput
                            : TurnLedgerStatus.Settled;
                    if (ledger is not null)
                    {
                        await SettleLedgerAsync(ledger, instance, tools, finalText, lastSeq, settleStatus, CancellationToken.None)
                            .ConfigureAwait(false);
                    }

                    sink.Emit(new AgentTurnCompleted(instance.Id, instance.Usage, stop, instance.StreamElapsed, turnStartedAt, DateTimeOffset.UtcNow, lastSeq));
                    return new AgentRunResult(finalText, instance.Usage, stop);
                }

                var execution = await ExecuteToolsAsync(instance, tools, calls, control, bridge, repeats, sink, lastSeq, ct).ConfigureAwait(false);
                UpdateAwaitingSignals(
                    calls,
                    execution.Results,
                    tools.Current(),
                    ref askUserDiscussionAwaiting,
                    ref askUserDeclinedAwaiting,
                    ref planApprovalRequiredSeen,
                    ref planApprovalAwaiting);
                // The turn's evidence grows with every batch the model ran, and it reads the batch's own results: the
                // spec ids come out of the result text already in memory, so no file is ever opened for them. A batch
                // that never returned (the turn was cancelled mid-run) pins nothing - its calls never happened.
                if (ledger is not null)
                {
                    var evidence = ledger.Evidence ??= new TurnLedgerEvidence();
                    evidence.Collect(calls, execution.Results);

                    // A script's reads and edits are the turn's own: the paths it touched are pinned like direct calls (see
                    // EvidenceOf for what a script's calls contribute), and what a command changed on disk is pinned too.
                    var (innerBlocks, innerResults) = InnerBlocks(EvidenceOf(execution.Log.Inner));
                    evidence.Collect(innerBlocks, innerResults);
                    evidence.AddChangedFiles(execution.Log.Changed);
                }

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

                var interjected = !providerOwned && await DeliverInterjectionsAsync(instance, sink).ConfigureAwait(false);
                if (execution.Steering is not null || interjected)
                {
                    askUserDiscussionAwaiting = false;
                    askUserDeclinedAwaiting = false;
                    planApprovalAwaiting = false;
                }

                if (noEvidenceLimit > 0 && noEvidenceTurns > noEvidenceLimit)
                {
                    // A queued instruction is the user asking for something else: deliver it and keep going rather than
                    // stopping on top of it. Stopping is what is left when nobody has anything to add.
                    if (await ContinueWithControlAsync(instance, control, sink, ct).ConfigureAwait(false) != ControlContinuation.None)
                    {
                        noEvidenceTurns = 0;
                        askUserDiscussionAwaiting = false;
                        askUserDeclinedAwaiting = false;
                        planApprovalAwaiting = false;
                    }
                    else
                    {
                        settledReplyChars = true;
                        return await StopByHarnessAsync(
                                instance, tools, NoEvidenceText(instance, noEvidenceTurns), TurnLedgerStatus.Stalled, stop, turnStartedAt, sink, ledger, ct)
                            .ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The finally settles the row with the cancellation as its reason.
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A provider failure or any other throw: the row the turn opened is settled, never left pending, with the text
            // the run last streamed - a run that died in a later request before its first delta keeps what the earlier one said.
            if (!settledReplyChars)
            {
                instance.LastReplyChars = instance.RunText.Trim().Length;
                settledReplyChars = true;
            }

            if (ledger is { Settled: false })
            {
                await SettleLedgerAsync(ledger, instance, tools, instance.RunText, instance.LastPersistedSeq, TurnLedgerStatus.Failed, CancellationToken.None)
                    .ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            // The belt under every path above, the one that makes a pending row impossible: whatever way out the turn
            // found - including paths that rethrow - the row it opened is settled exactly once. The text is the run's
            // own accumulation: a turn cancelled before its first delta produced nothing, and the previous turn's
            // committed answer (what PartialText would fall back to) must never be recorded as this turn's.
            if (!settledReplyChars)
            {
                instance.LastReplyChars = instance.RunText.Trim().Length;
            }

            if (ledger is { Settled: false })
            {
                await SettleLedgerAsync(
                        ledger,
                        instance,
                        tools,
                        instance.RunText,
                        instance.LastPersistedSeq,
                        ct.IsCancellationRequested ? TurnLedgerStatus.Cancelled : TurnLedgerStatus.Failed,
                        CancellationToken.None)
                    .ConfigureAwait(false);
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
        DateTimeOffset meterStartedAt,
        int elisions,
        int? measuredContext)
    {
        // The legend, the context carrier and the turn note are added on top of the history: one message, then two pairs,
        // so the capacity covers every shape a request can take and no request grows the list behind its back.
        var messages = new List<ChatMessage>(instance.Messages.Count + 5);
        // The legend leads every request a ledger host sends - including a session's very first one, where the view has no
        // entry to put it in front of. See ManagedContext.Legend for why it cannot live inside the view.
        var lead = services.TurnLedger is null ? 0 : 1;
        if (lead == 1)
        {
            messages.Add(ChatMessage.User(ManagedContext.Legend));
        }

        foreach (var entry in instance.Messages)
        {
            messages.Add(entry.Message);
        }

        // The request's own last message, decided before the carrier and the dynamic text go on: the short-lived tail (and the
        // carrier in front of it) stays outside the breakpoint. It is the last one, not the one before it - the newest message
        // (usually the tool result just returned) is the biggest thing a request adds, and a breakpoint one short bills it at the
        // full price now and again as a cache write in the next request.
        var cacheThrough = messages.Count >= 1 ? messages.Count - 1 : (int?)null;
        // The managed boundary: the last message that is identical in every request of this session. Null when the history
        // was not built from the ledger (a fresh instance, or a host without one).
        int? stable = instance.ManagedCount > 0 && instance.ManagedCount + lead <= messages.Count - 1
            ? instance.ManagedCount - 1 + lead
            : null;
        var cacheTtl = ResolveCacheTtl(instance);
        var dynamicText = DynamicText(instance, tools, step, meterStartedAt, elisions, measuredContext);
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
            new CacheHint(CacheSystemAndTools: true, cacheThrough, cacheTtl) { StableBoundaryIndex = stable })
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
        DateTimeOffset meterStartedAt,
        int elisions,
        int? measuredContext)
    {
        var hostText = services.DynamicContext?.Invoke(instance.Id);
        var meterText = TurnMeter(instance, tools, step, meterStartedAt, elisions, measuredContext);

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
        DateTimeOffset meterStartedAt,
        int elisions,
        int? measuredContext)
    {
        var policy = CurrentCompaction;
        var budget = BudgetOf(instance, policy);
        if (step < MeterMinStep && elisions == 0 && budget is null)
        {
            return null;
        }

        var context = measuredContext ?? ContextTokens(instance, tools.DefinitionTokens(instance.Compaction, services.TokenCounter));
        if (step < MeterMinStep && elisions == 0 && budget is { } low && (long)context * 100 < (long)low.Usable * MeterMinPercent)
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
        if (elisions > 0)
        {
            builder.Append(HarnessMarkers.FactSeparator).Append("elisions ")
                .Append(elisions.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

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

    /// <summary>The turn's ledger row while it is open: the store, the begin record it was opened with, and the evidence
    /// collected so far. The turn number is null until the begin lands - the settle's own retry or the store's own
    /// allocation fills it in, so a handle exists for every turn no matter what the begin did.</summary>
    private sealed class LedgerTurn(ITurnLedgerStore store, long openingSeq, TurnLedgerBegin begin)
    {
        public ITurnLedgerStore Store { get; } = store;

        /// <summary>The seq of the turn's own opening message; the range starts at or before it.</summary>
        public long OpeningSeq { get; } = openingSeq;

        /// <summary>The begin record, kept for the once-only retry the settle makes when the first write never landed.</summary>
        public TurnLedgerBegin Begin { get; private set; } = begin;

        /// <summary>
        /// The instance runs on a different model than the turn began on (mid-turn model fallback, forge-core-loop「轮内模型回退」):
        /// the begin record names the model the turn is actually running on, so the settled entry and the row it files
        /// agree with the instance and its metrics.
        /// </summary>
        public void SwitchModel(ModelSettings model) =>
            Begin = Begin with { ProviderId = model.ProviderId, Model = model.Model };

        /// <summary>The number the row was filed under; null while the begin has not landed (or lost it) - the settle
        /// retrieves it, and a settle that still has none files the row under the store's own number.</summary>
        public long? Turn { get; set; }

        /// <summary>Created by the first tool batch of the turn: a turn that never ran a tool collects no evidence.</summary>
        public TurnLedgerEvidence? Evidence { get; set; }

        /// <summary>Set by the settle, so every path below the begin settles exactly once - the finally is the last taker.</summary>
        public bool Settled { get; set; }

        public long FromSeq => Begin.FromSeq;
    }

    /// <summary>
    /// Opens the turn's row. The number a caller already owns (the App's root turn, a delivered user-session turn) is
    /// handed over inside the begin record, and a caller without one has the store allocate it in the same insert - the
    /// reservation is the insert, not a read beside it. The handle exists before the one await that can fail: a begin
    /// that fails leaves the turn holding a handle with no number, and the settle still lands (retried once there, then
    /// filed under the store's own number). The write is deliberately not tied to the turn's token - a cancellation that
    /// arrives while the row is opening must not lose the row the turn is about to settle. Best effort either way: a
    /// store failure costs the row, never the turn.
    /// </summary>
    private async ValueTask<LedgerTurn?> BeginLedgerAsync(AgentInstance instance, ChatMessage input, long openingSeq, CancellationToken ct)
    {
        if (services.TurnLedger is not { } store)
        {
            return null;
        }

        // The turn's range starts right after the last settled one, not at its opening message: what was delivered while the
        // session was idle (a child's report, an interjection) sits between the two and belongs to this turn.
        var fromSeq = instance.SettledSeq > 0 && instance.SettledSeq < openingSeq ? instance.SettledSeq + 1 : openingSeq;
        var ledger = new LedgerTurn(
            store,
            openingSeq,
            new TurnLedgerBegin(
                instance.SessionId,
                instance.TurnSequence,
                Text(input),
                instance.Definition.Model.ProviderId,
                instance.Definition.Model.Model,
                instance.Definition.Name,
                instance.Depth,
                fromSeq,
                DateTimeOffset.UtcNow));
        try
        {
            ledger.Turn = await store.BeginAsync(ledger.Begin, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Every kind of begin failure - including one that arrived mid-write - leaves the handle in place with no
            // number: the settle retries the begin once and, failing that, files the row itself.
            ForgeLog.Warn("ledger", $"turn ledger of '{instance.SessionId}' not opened: {exception.Message}");
        }

        return ledger;
    }

    /// <summary>
    /// Settles the turn's row with what the turn produced: the reply as the entry will render it, trimmed and otherwise
    /// untouched. A reply is free-form - the
    /// harness asks for no format and therefore has nothing to judge - so the only thing the row says about the end is
    /// <paramref name="status"/>: <see cref="TurnLedgerStatus.Settled"/> when the model ended the turn itself, the way it was
    /// cut off otherwise, in which case the reply is the text of the run's last request that said anything. When the begin never
    /// landed, it is retried once here - best effort - so the row carries the task text and its owner; a retry that fails too
    /// settles under a null number with <see cref="LedgerTurn.Begin"/> riding <see cref="TurnLedgerCompletion.Opened"/>, and the
    /// store files the row under its own number without losing the turn's identity. Best effort throughout, and idempotent
    /// through <see cref="LedgerTurn.Settled"/>: a store failure costs the row, never the turn.
    /// </summary>
    private async ValueTask SettleLedgerAsync(
        LedgerTurn ledger,
        AgentInstance instance,
        ToolSelection tools,
        string answerText,
        long answerSeq,
        TurnLedgerStatus status,
        CancellationToken ct)
    {
        if (ledger.Settled)
        {
            return;
        }

        ledger.Settled = true;
        var conclusion = answerText.Trim();
        try
        {
            var turn = ledger.Turn;
            if (turn is null)
            {
                // The begin never landed: file it now, once, so the settled row carries the task text and its owner -
                // and a retry that fails too still settles, under a number the store picks itself.
                try
                {
                    turn = ledger.Turn = await ledger.Store.BeginAsync(ledger.Begin, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    ForgeLog.Warn("ledger", $"turn ledger of '{instance.SessionId}' not opened on the settle's retry: {exception.Message}");
                }
            }

            // A turn that ran no tools carries the empty evidence - the seq range is the only pin it has.
            var messages = TurnLedgerEvidence.UserMessages(instance.Messages, ledger.FromSeq, ledger.OpeningSeq);
            var evidence = ledger.Evidence is { } collected
                ? new TurnEvidence(collected.ReadFiles, collected.ChangedFiles, collected.Specs, messages, ledger.FromSeq, instance.LastPersistedSeq, collected.FailedCalls)
                : new TurnEvidence([], [], [], messages, ledger.FromSeq, instance.LastPersistedSeq);
            var contextPercent = SettledContextPercent(instance, tools, ledger.Begin, turn, conclusion, evidence, status);
            await ledger.Store.CompleteAsync(
                new TurnLedgerCompletion(
                    instance.SessionId,
                    turn,
                    status,
                    conclusion,
                    evidence,
                    answerSeq,
                    DateTimeOffset.UtcNow,
                    // The begin record travels with every settle: a store that has to create the row itself - no begin
                    // landed under any number - writes its task text, owner and from-seq from this instead of filing
                    // an anonymous row.
                    ledger.Begin,
                    contextPercent),
                ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Everything is a ledger failure here. The token this settle runs on is CancellationToken.None, so even an
            // OperationCanceledException can only be the store cancelling itself - swallowing everything is what keeps
            // a store failure from taking the turn's own event down with it.
            ForgeLog.Warn("ledger", $"turn ledger of '{instance.SessionId}' not settled: {exception.Message}");
        }
    }

    private static void UpdateAwaitingSignals(
        ToolCallBlock[] calls,
        ContentBlock[] results,
        ToolRegistry registry,
        ref bool askUserDiscussionAwaiting,
        ref bool askUserDeclinedAwaiting,
        ref bool planApprovalRequiredSeen,
        ref bool planApprovalAwaiting)
    {
        for (var index = 0; index < calls.Length; index++)
        {
            var call = calls[index];
            var result = index < results.Length ? results[index] as ToolResultBlock : null;
            if (string.Equals(call.Name, AskUserTool.Name, StringComparison.Ordinal))
            {
                if (result is { IsError: false })
                {
                    var text = result.Text;
                    if (text.Contains(AskUserTool.DiscussionInstruction, StringComparison.Ordinal))
                    {
                        askUserDiscussionAwaiting = true;
                        askUserDeclinedAwaiting = false;
                    }
                    else if (string.Equals(text, AskUserTool.DeclinedText, StringComparison.Ordinal))
                    {
                        askUserDiscussionAwaiting = false;
                        askUserDeclinedAwaiting = true;
                    }
                    else if (!string.Equals(text, "cancelled", StringComparison.Ordinal))
                    {
                        askUserDiscussionAwaiting = false;
                        askUserDeclinedAwaiting = false;
                    }
                }

                continue;
            }

            if (string.Equals(call.Name, TodoTool.Name, StringComparison.Ordinal))
            {
                if (result is not null)
                {
                    var text = result.Text;
                    if (result.IsError)
                    {
                        if (string.Equals(text, PlanApproval.Refusal(PlanApprovalState.Pending), StringComparison.Ordinal)
                            || string.Equals(text, PlanApproval.Refusal(PlanApprovalState.NoSummary), StringComparison.Ordinal))
                        {
                            planApprovalRequiredSeen = true;
                            planApprovalAwaiting = true;
                        }
                    }
                    else if (text.StartsWith(PlanApproval.Status(PlanApprovalState.Approved), StringComparison.Ordinal))
                    {
                        planApprovalRequiredSeen = true;
                        planApprovalAwaiting = false;
                    }
                    else if (text.StartsWith("Updated #", StringComparison.Ordinal)
                             && (text.Contains(" · in_progress", StringComparison.Ordinal)
                                 || text.Contains(" · done", StringComparison.Ordinal)))
                    {
                        planApprovalAwaiting = false;
                    }
                    else if (text.StartsWith(PlanApproval.Status(PlanApprovalState.Pending), StringComparison.Ordinal))
                    {
                        planApprovalRequiredSeen = true;
                        planApprovalAwaiting = true;
                    }
                    else if (text.StartsWith(PlanApproval.Status(PlanApprovalState.NoSummary), StringComparison.Ordinal))
                    {
                        planApprovalRequiredSeen = true;
                    }
                    else if (planApprovalRequiredSeen && text.Contains("Plan summary saved (", StringComparison.Ordinal))
                    {
                        planApprovalAwaiting = true;
                    }
                }

                continue;
            }

            if ((askUserDiscussionAwaiting || askUserDeclinedAwaiting || planApprovalAwaiting) && !IsReadOnly(registry, call))
            {
                askUserDiscussionAwaiting = false;
                askUserDeclinedAwaiting = false;
                planApprovalAwaiting = false;
            }
        }
    }

    /// <summary>
    /// Heuristic check for plain-text questions: inspects the final non-empty prose line (ignoring Markdown fenced code blocks)
    /// and returns true when it ends with <c>?</c> or <c>？</c> (allowing trailing closing quotes, brackets, or emphasis).
    /// </summary>
    internal static bool EndsWithQuestion(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var span = text.AsSpan();
        var pos = 0;
        var inFence = false;
        var fenceChar = '\0';
        var fenceLen = 0;
        var lastNonEmptyWasCode = false;
        ReadOnlySpan<char> lastProseLine = default;

        while (pos < span.Length)
        {
            var nl = span[pos..].IndexOf('\n');
            var raw = nl < 0 ? span[pos..] : span[pos..(pos + nl)];
            pos = nl < 0 ? span.Length : pos + nl + 1;

            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (!inFence)
            {
                if (StartsFence(trimmed, out var ch, out var len))
                {
                    inFence = true;
                    fenceChar = ch;
                    fenceLen = len;
                    lastNonEmptyWasCode = true;
                    continue;
                }

                lastNonEmptyWasCode = false;
                lastProseLine = trimmed;
            }
            else
            {
                lastNonEmptyWasCode = true;
                if (ClosesFence(trimmed, fenceChar, fenceLen))
                {
                    inFence = false;
                }
            }
        }

        if (lastNonEmptyWasCode || lastProseLine.Length == 0)
        {
            return false;
        }

        var stripped = lastProseLine.TrimEnd("*_~\"'”’)]）】」』> ");
        return stripped.Length > 0 && (stripped[^1] == '?' || stripped[^1] == '？');

        static bool StartsFence(ReadOnlySpan<char> trimmed, out char ch, out int len)
        {
            ch = '\0';
            len = 0;
            if (trimmed.Length < 3 || (trimmed[0] != '`' && trimmed[0] != '~'))
            {
                return false;
            }

            var candidate = trimmed[0];
            var count = 0;
            while (count < trimmed.Length && trimmed[count] == candidate)
            {
                count++;
            }

            if (count < 3)
            {
                return false;
            }

            // CommonMark backtick info strings cannot contain backticks.
            if (candidate == '`' && trimmed[count..].IndexOf('`') >= 0)
            {
                return false;
            }

            ch = candidate;
            len = count;
            return true;
        }

        static bool ClosesFence(ReadOnlySpan<char> trimmed, char ch, int minLen)
        {
            var count = 0;
            while (count < trimmed.Length && trimmed[count] == ch)
            {
                count++;
            }

            return count >= minLen && trimmed[count..].IsWhiteSpace();
        }
    }

    private int? SettledContextPercent(
        AgentInstance instance,
        ToolSelection tools,
        TurnLedgerBegin begin,
        long? turn,
        string conclusion,
        TurnEvidence evidence,
        TurnLedgerStatus status)
    {
        if (BudgetOf(instance, CurrentCompaction) is not { } budget || budget.Usable <= 0)
        {
            return null;
        }

        var toolTokens = tools.DefinitionTokens(instance.Compaction, services.TokenCounter);
        long usedTokens;
        if (status is TurnLedgerStatus.Settled or TurnLedgerStatus.Stalled)
        {
            var managedCount = Math.Clamp(instance.ManagedCount, 0, instance.Messages.Count);
            var managedTokens = EstimateRange(instance.Messages, 0, managedCount);
            var turnSeq = turn ?? 0;
            var entry = new TurnLedgerEntry(
                begin.SessionId,
                turnSeq,
                status,
                begin.TaskText,
                conclusion,
                evidence.ReadFiles,
                evidence.ChangedFiles,
                evidence.Specs,
                evidence.Messages,
                evidence.FromSeq,
                evidence.ToSeq,
                0,
                begin.ProviderId,
                begin.Model,
                begin.AgentKind,
                begin.AgentDepth,
                Folded: false,
                begin.StartedAt,
                begin.StartedAt,
                evidence.FailedCalls,
                ContextPercent: null);
            var entryMessages = new ChatMessage[]
            {
                ChatMessage.User(ManagedContext.RenderTask(entry)),
                ChatMessage.Assistant(ManagedContext.RenderReply(entry)),
                new ChatMessage(
                    MessageRole.Assistant,
                    [new ToolCallBlock(ManagedContext.ReceiptCallId(turnSeq), ManagedContext.ReceiptToolName, "{\"turn\":" + turnSeq.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}")]),
                new ChatMessage(
                    MessageRole.Tool,
                    [new ToolResultBlock(ManagedContext.ReceiptCallId(turnSeq), ManagedContext.RenderReceipt(entry))]),
            };
            var entryTokens = services.TokenCounter.Count(entryMessages);
            usedTokens = (long)managedTokens + entryTokens + services.TokenCounter.Count(instance.Prompt.StablePrefix) + Math.Max(0, toolTokens);
        }
        else
        {
            usedTokens = ContextTokens(instance, toolTokens);
        }

        return Math.Clamp((int)Math.Round(usedTokens * 100.0 / budget.Usable), 0, 100);
    }

    /// <summary>The one-line shape of a failure for a validation detail: the message's first sentence, bounded.</summary>
    private static string ShortReason(Exception exception)
    {
        var text = (exception.Message ?? string.Empty).AsSpan();
        var cut = text.IndexOfAny(['.', '\n', '\r']);
        if (cut >= 0)
        {
            text = text[..cut];
        }

        return text.Length <= 200 ? text.ToString() : string.Concat(text[..200].ToString(), "…");
    }


    /// <summary>
    /// Automatic folding before a request (forge-core "托管上下文"): when the managed history is over the line, the oldest
    /// entries are absorbed into the fold block - one UPDATE of the fold range, then one re-render. No model call, no
    /// summary, no loss of any stored fact: the folded turns stay readable through <c>read_session</c>'s turns scope and their raw
    /// messages through its messages scope. The turn in flight is untouched: its raw exchange is what the model is working
    /// with, and folding only ever removes finished turns from the view.
    /// </summary>
    private async ValueTask<(bool Elided, int ElidedItems, int? ContextTokens)> FoldIfNeededAsync(
        AgentInstance instance,
        ToolSelection tools,
        IAgentEventSink sink,
        bool urgent,
        CancellationToken ct)
    {
        var policy = CurrentCompaction;
        if (!policy.Enabled || services.TurnLedger is null || BudgetOf(instance, policy) is not { } budget)
        {
            return (false, 0, null);
        }

        var toolTokens = tools.DefinitionTokens(instance.Compaction, services.TokenCounter);
        var line = urgent ? budget.EmergencyTokens(policy.EmergencyRatio) : budget.TriggerTokens(policy.TriggerRatio);
        var current = ContextTokens(instance, toolTokens);
        if (current < line)
        {
            return (false, 0, current);
        }

        // When the finished turns are folded as far as they go and the request is still over the line, what is left to shrink
        // is the turn in flight (or the cut-off one the open tail carries). However many steps that takes, the card gets one
        // notice per request: the size before and after.
        var after = await FoldAsync(instance, current, policy.KeepRecentTurns, hasInFlightTurn: true, ct).ConfigureAwait(false);
        int? shrunk = null;
        var elidedItems = 0;
        if (after >= line)
        {
            (shrunk, elidedItems) = ShrinkTurnUnder(instance, toolTokens, after, line);
        }

        var size = shrunk ?? after;
        if (size < current)
        {
            sink.Emit(new AgentCompacted(instance.Id, current, size));
            ReportContext(instance, sink, size);
        }

        if (size >= line)
        {
            // Nothing left to shrink (the newest batch plus the stable prefix already exceed the line): the instance is as small
            // as the managed context can be, and no further request can change that until something outside the history moves.
            sink.Emit(new AgentCompactionStalled(instance.Id, size, budget.TriggerTokens(policy.TriggerRatio)));
        }

        return (shrunk is not null, elidedItems, size);
    }

    /// <summary>
    /// The budget the instance's requests are judged against: its model's, narrowed to the window a refusal of this model stated
    /// (see <see cref="FoldAfterOverflowAsync"/>).
    /// </summary>
    private static CompactionBudget? BudgetOf(AgentInstance instance, CompactionPolicy policy)
    {
        var model = instance.Definition.Model;
        return policy.BudgetFor(
            model,
            instance.Compaction.RefusedWindow is { } refused && refused.Model == ModelKey(model) ? refused.Tokens : null);
    }

    private enum ElisionStep { Stale, All, Collapse }

    private static readonly ElisionStep[] ElisionSteps = [ElisionStep.Stale, ElisionStep.All, ElisionStep.Collapse];

    /// <summary>
    /// Shrinks the turn in flight down <see cref="TurnResultElision.Ladder"/> until the context is under <paramref name="line"/>
    /// (with no line, as far as it goes): at each step deterministically superseded results move out first, then remaining old
    /// big results and inputs, then its oldest exchange as a whole. Answers the new size, or null when nothing moved.
    /// </summary>
    private (int? Size, int ElidedItems) ShrinkTurnUnder(
        AgentInstance instance,
        int toolTokens,
        int size,
        int? line,
        bool protectAskUser = true)
    {
        int? moved = null;
        var elidedItems = 0;
        foreach (var keep in TurnResultElision.Ladder)
        {
            foreach (var step in ElisionSteps)
            {
                if (ShrinkTurn(instance, toolTokens, keep, step, protectAskUser, out var stepItems) is { } shrunk)
                {
                    moved = shrunk;
                    elidedItems += stepItems;
                    if (shrunk < line)
                    {
                        return (moved, elidedItems);
                    }
                }
            }
        }

        return (moved, elidedItems);
    }

    /// <summary>
    /// Folds every settled turn but the newest <paramref name="keepRecentTurns"/>, and answers the resulting size - a fold costs
    /// nothing but the entry text it stops carrying, so there is no reason to stop early: every turn kept back is one more turn
    /// that has to be read back with <c>read_session</c> (scope turns), and every fold event rewrites the request prefix. The fold range only
    /// grows (the store's UPDATE is monotonic), so a later turn never unfolds what an earlier one folded.
    /// </summary>
    private async ValueTask<int> FoldAsync(
        AgentInstance instance,
        int current,
        int keepRecentTurns,
        bool hasInFlightTurn,
        CancellationToken ct)
    {
        if (services.TurnLedger is not { } store)
        {
            return current;
        }

        var rows = await store.ListLiveAsync(instance.SessionId, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return current;
        }

        if (!hasInFlightTurn)
        {
            rows = await ReconcileOrphanPendingAsync(store, instance, rows, hasInFlightTurn: false, ct).ConfigureAwait(false);
        }

        if (rows.Count <= keepRecentTurns)
        {
            return current;
        }

        // Only closed turns fold: the open tail (the turn in flight, a cut-off turn before it) is carried raw, not as an entry.
        var closed = ManagedContext.ClosedCount(rows);
        var candidates = new List<TurnLedgerEntry>(closed);
        for (var index = 0; index < closed; index++)
        {
            var row = rows[index];
            if (!row.Folded && row.Status != TurnLedgerStatus.Pending && !ManagedContext.IsEmptyCutOff(row))
            {
                candidates.Add(row);
            }
        }

        var foldable = Math.Max(0, candidates.Count - keepRecentTurns);
        if (foldable == 0)
        {
            return current;
        }

        await store.MarkFoldedAsync(instance.SessionId, candidates[foldable - 1].TurnSequence, CancellationToken.None)
            .ConfigureAwait(false);
        // The rebuild keeps everything past the last settled turn verbatim (see ReloadManagedAsync), which is exactly the turn
        // in flight: a fold can shrink the finished turns but can never rewrite what this turn has produced.
        await ReloadManagedAsync(instance, hasInFlightTurn, ct).ConfigureAwait(false);
        return ContextTokens(instance, instance.Compaction.ToolTokens);
    }

    /// <summary>
    /// Resets the instance's history to the managed view: the fold block plus one entry per settled turn, and then everything
    /// the session holds past that view verbatim - the turn in flight (its opening message, tool calls, results, steering) when
    /// a fold runs mid-turn, and the messages delivered while it was idle (a child's report, an interjection) when a turn
    /// starts. The rule that separates the two is the one that matters: a message whose stored seq is above the last closed
    /// turn belongs to no entry yet, so it is carried over; the exchange of a *closed* turn is already represented by its
    /// entry and is dropped. A turn the harness cut off right before this one is not closed yet (see
    /// <see cref="ManagedContext.ClosedCount"/>), so a turn that continues it reads its tool results, not just its file list.
    /// </summary>
    private async ValueTask ReloadManagedAsync(AgentInstance instance, bool hasInFlightTurn, CancellationToken ct)
    {
        if (services.TurnLedger is not { } store)
        {
            return;
        }

        var rows = await store.ListLiveAsync(instance.SessionId, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            instance.HasFoldedBlock = false;
            return;
        }

        rows = await ReconcileOrphanPendingAsync(store, instance, rows, hasInFlightTurn, ct).ConfigureAwait(false);

        var lastSeq = ManagedContext.LastSeq(rows);
        var managed = ManagedContext.Build(rows);
        instance.HasFoldedBlock = ManagedContext.HasFolded(rows);
        // Everything past the closed entries, by seq: the open tail (the turn in flight, and a cut-off turn before it, every
        // tool call and result included - see ManagedContext.ClosedCount) and a delivery that arrived while the instance was
        // idle. The instance's own copy wins over the store's (it may already have old results elided); the store adds what
        // this process never held (a session resumed here).
        var carried = new SortedDictionary<long, AgentMessage>();
        foreach (var held in instance.Messages)
        {
            if (held.Seq > lastSeq && !ManagedContext.IsExcludedEmptyCutOffSeq(rows, held.Seq))
            {
                carried.TryAdd(held.Seq, held);
            }
        }

        if (services.Store is { } history)
        {
            await foreach (var stored in history.ReadAsync(instance.SessionId, lastSeq + 1, null, ct).ConfigureAwait(false))
            {
                if (!ManagedContext.IsExcludedEmptyCutOffSeq(rows, stored.Seq))
                {
                    carried.TryAdd(stored.Seq, new AgentMessage(stored.Message, stored.Seq));
                }
            }
        }

        // A turn interrupted between persisting a call and its results left the call alone; no request may carry that.
        var tail = ManagedContext.Paired([.. carried.Values]);
        // What the in-turn collapse already moved stays moved: the store still holds it, the request must not. Once the tail it
        // belonged to has closed into an entry, the record goes with it.
        if (instance.Collapsed is { } collapsed)
        {
            if (collapsed.To <= lastSeq)
            {
                instance.Collapsed = null;
            }
            else
            {
                tail = TurnResultElision.Restore(tail, collapsed, out var reconciled);
                instance.Collapsed = reconciled;
            }
        }

        var view = new List<AgentMessage>(managed.Count + tail.Count);
        foreach (var message in managed)
        {
            view.Add(new AgentMessage(message, 0));
        }

        view.AddRange(tail);
        instance.ManagedCount = managed.Count;
        // The ledger's own boundary, not the view's: a cut-off turn the view still carries raw has nonetheless ended, so the
        // next turn's range starts after it rather than overlapping it.
        instance.SettledSeq = EndedSeq(rows);
        instance.ReplaceHistory(view);
    }

    /// <summary>
    /// Closes any orphan <see cref="TurnLedgerStatus.Pending"/> row left behind by an unclean shutdown (including any
    /// non-trailing ones, and the trailing one when no turn is in flight), reconstructing evidence from stored messages.
    /// </summary>
    private async ValueTask<IReadOnlyList<TurnLedgerEntry>> ReconcileOrphanPendingAsync(
        ITurnLedgerStore store,
        AgentInstance instance,
        IReadOnlyList<TurnLedgerEntry> rows,
        bool hasInFlightTurn,
        CancellationToken ct)
    {
        var checkLimit = hasInFlightTurn ? rows.Count - 1 : rows.Count;
        var hasOrphan = false;
        for (var i = 0; i < checkLimit; i++)
        {
            if (rows[i].Status == TurnLedgerStatus.Pending)
            {
                hasOrphan = true;
                break;
            }
        }

        if (!hasOrphan)
        {
            return rows;
        }

        var reconciled = new List<TurnLedgerEntry>(rows);
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < checkLimit; index++)
        {
            if (reconciled[index].Status != TurnLedgerStatus.Pending)
            {
                continue;
            }

            var row = reconciled[index];
            var maxSeq = row.FromSeq;
            long lastAssistantSeq = 0;
            var lastAssistantText = string.Empty;
            var openingSeq = row.FromSeq;
            var rowMessages = new List<AgentMessage>();
            long? ceilingSeq = index + 1 < reconciled.Count && reconciled[index + 1].FromSeq > 0
                ? reconciled[index + 1].FromSeq - 1
                : null;

            if (services.Store is { } history && row.FromSeq > 0)
            {
                await foreach (var stored in history.ReadAsync(instance.SessionId, row.FromSeq, ceilingSeq, ct).ConfigureAwait(false))
                {
                    rowMessages.Add(new AgentMessage(stored.Message, stored.Seq));
                }
            }
            else if (row.FromSeq > 0)
            {
                foreach (var held in instance.Messages)
                {
                    if (held.Seq >= row.FromSeq && (ceilingSeq is not { } max || held.Seq <= max))
                    {
                        rowMessages.Add(held);
                    }
                }
            }

            foreach (var entry in rowMessages)
            {
                if (entry.Seq > maxSeq)
                {
                    maxSeq = entry.Seq;
                }

                if (entry.Message.Role == MessageRole.User && string.Equals(Text(entry.Message), row.TaskText, StringComparison.Ordinal))
                {
                    openingSeq = entry.Seq;
                }

                if (entry.Message.Role == MessageRole.Assistant)
                {
                    lastAssistantSeq = entry.Seq;
                    lastAssistantText = Text(entry.Message).Trim();
                }
            }

            var collector = new TurnLedgerEvidence();
            for (var i = 0; i < rowMessages.Count; i++)
            {
                if (rowMessages[i].Message.Role != MessageRole.Assistant)
                {
                    continue;
                }

                var calls = rowMessages[i].Message.Content.OfType<ToolCallBlock>().ToArray();
                if (calls.Length == 0)
                {
                    continue;
                }

                var results = new List<ContentBlock>();
                for (var j = i + 1; j < rowMessages.Count && rowMessages[j].Message.Role == MessageRole.Tool; j++)
                {
                    results.AddRange(rowMessages[j].Message.Content.OfType<ToolResultBlock>());
                }

                if (results.Count > 0)
                {
                    collector.Collect(calls, [.. results]);
                }
            }

            var userMessages = TurnLedgerEvidence.UserMessages(rowMessages, row.FromSeq, openingSeq);
            var evidence = new TurnEvidence(
                collector.ReadFiles,
                collector.ChangedFiles,
                collector.Specs,
                userMessages,
                row.FromSeq,
                maxSeq,
                collector.FailedCalls);
            var completion = new TurnLedgerCompletion(
                instance.SessionId,
                row.TurnSequence,
                TurnLedgerStatus.Failed,
                lastAssistantText,
                evidence,
                lastAssistantSeq,
                now,
                Opened: new TurnLedgerBegin(
                    instance.SessionId,
                    row.TurnSequence,
                    row.TaskText,
                    row.ProviderId,
                    row.Model,
                    row.AgentKind,
                    row.AgentDepth,
                    row.FromSeq,
                    row.CreatedAt));
            try
            {
                await store.CompleteAsync(completion, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                ForgeLog.Warn("ledger", $"orphan pending turn {row.TurnSequence} of '{instance.SessionId}' not settled: {exception.Message}");
            }

            reconciled[index] = row with
            {
                Status = TurnLedgerStatus.Failed,
                ConclusionText = lastAssistantText,
                ReadFiles = evidence.ReadFiles,
                ChangedFiles = evidence.ChangedFiles,
                Specs = evidence.Specs,
                Messages = evidence.Messages,
                ToSeq = maxSeq,
                AnswerSeq = lastAssistantSeq,
                FailedCalls = evidence.FailedCalls,
                UpdatedAt = now,
            };
        }

        return reconciled;
    }

    /// <summary>The highest <c>toSeq</c> of a turn that ended, however it ended; zero when none has.</summary>
    private static long EndedSeq(IReadOnlyList<TurnLedgerEntry> rows)
    {
        long ended = 0;
        foreach (var row in rows)
        {
            if (row.Status != TurnLedgerStatus.Pending && row.ToSeq > ended)
            {
                ended = row.ToSeq;
            }
        }

        return ended;
    }

    /// <summary>
    /// The fold an overflow forces: every settled turn but the newest one, then the turn in flight's shrink, then the caller
    /// resends once. One turn, not the configured count: this is the one fold that has to free as much as it can (the dropped
    /// turns stay readable through <c>read_session</c>'s turns scope), and the alternative to freeing it is a refused request. False when
    /// nothing moved - the request itself is what does not fit.
    /// </summary>
    private async Task<(bool Resend, bool Elided, int ElidedItems, int ContextTokens)> FoldAfterOverflowAsync(
        AgentInstance instance, ToolSelection tools, IAgentEventSink sink, Exception refusal, CancellationToken ct)
    {
        var policy = CurrentCompaction;
        var toolTokens = tools.DefinitionTokens(instance.Compaction, services.TokenCounter);
        var before = ContextTokens(instance, toolTokens);
        // A refusal that states the window says what the catalog could not, and every later request of this model is judged
        // against it. When it also says what it counted the refused prompt at, the window is scaled into this instance's own
        // units (by how far its estimate of that prompt was off) and the shrink below stops once the resend fits under the
        // in-turn line; without that count the estimate is exactly what cannot be trusted, so the shrink goes as far as it goes.
        // A window smaller than the output reserve leaves no budget at all: recording it would switch automatic folding and the
        // gauge off for the instance, so the catalog's window stands and the shrink goes as far as it goes.
        int? line = null;
        var model = instance.Definition.Model;
        if (Providers.ProviderErrors.TryReadContextLimit(refusal, out var limit, out var counted))
        {
            var scaled = counted > 0 && before > 0;
            var window = scaled ? (int)Math.Min(int.MaxValue, (long)limit * before / counted) : limit;
            if (policy.BudgetFor(model, window) is not null)
            {
                var key = ModelKey(model);
                if (instance.Compaction.RefusedWindow is not { } known || known.Model != key || window < known.Tokens)
                {
                    instance.Compaction.RefusedWindow = (key, window);
                }

                line = scaled ? BudgetOf(instance, policy)?.EmergencyTokens(policy.EmergencyRatio) : null;
            }
        }

        // The fold alone may already fit the stated window; otherwise the turn shrinks. Every move makes the request smaller, so
        // a smaller size is what says the resend is a different request.
        var after = await FoldAsync(instance, before, keepRecentTurns: 1, hasInFlightTurn: true, ct).ConfigureAwait(false);
        int? shrunk = null;
        var elidedItems = 0;
        if (line is null || after >= line)
        {
            (shrunk, elidedItems) = ShrinkTurnUnder(instance, toolTokens, after, line);
        }

        var size = shrunk ?? after;
        // Hard overflow fallback: when the refusal stated no window (line is null, so we must shrink as far as possible) or
        // honoring protected ask_user exchanges still did not fit the stated line (or moved nothing), drop protection so
        // nothing can lock the session into an unrecoverable 413.
        if (TurnResultElision.HasProtectedExchange(instance.Messages, instance.ManagedCount)
            && (line is null || size >= before || size >= line))
        {
            var (forced, forcedItems) = ShrinkTurnUnder(instance, toolTokens, size, line, protectAskUser: false);
            if (forced is { } forcedSize)
            {
                shrunk = forcedSize;
                size = forcedSize;
                elidedItems += forcedItems;
            }
        }

        if (size >= before)
        {
            return (false, shrunk is not null, elidedItems, size);
        }

        sink.Emit(new AgentCompacted(instance.Id, before, size));
        ReportContext(instance, sink, size);
        return (true, shrunk is not null, elidedItems, size);
    }

    /// <summary>
    /// Moves the turn in flight's old big results and inputs out of the request - stale ones first, then the rest, or its
    /// oldest exchange as a whole (see <see cref="TurnResultElision"/>) - keeping its newest <paramref name="keep"/> batches,
    /// and answers the new size, or null when there was nothing to move. The stored messages are not touched.
    /// </summary>
    private int? ShrinkTurn(
        AgentInstance instance,
        int toolTokens,
        int keep,
        ElisionStep step,
        bool protectAskUser,
        out int elidedCount)
    {
        List<AgentMessage>? replaced;
        if (step == ElisionStep.Collapse)
        {
            replaced = TurnResultElision.Collapse(instance.Messages, instance.ManagedCount, keep, instance.Collapsed, out var range, out elidedCount, protectAskUser);
            if (replaced is not null)
            {
                instance.Collapsed = range;
            }
        }
        else if (step == ElisionStep.Stale)
        {
            replaced = TurnResultElision.ApplyStale(instance.Messages, instance.ManagedCount, keep, out elidedCount);
        }
        else
        {
            replaced = TurnResultElision.Apply(instance.Messages, instance.ManagedCount, keep, out elidedCount, protectAskUser);
        }

        if (replaced is null)
        {
            return null;
        }

        instance.ReplaceHistory(replaced);
        return ContextTokens(instance, toolTokens);
    }

    /// <summary>
    /// Manual compaction (<c>/compact</c>): fold every settled turn but the newest few, regardless of the line and of
    /// <see cref="CompactionPolicy.Enabled"/>, and answer what it changed. Deterministic like the automatic path - the same
    /// stored rows always fold the same way - which is why the command takes no focus text. Must not run while a turn of
    /// the same instance does.
    /// </summary>
    internal async Task<CompactionResult?> CompactNowAsync(AgentInstance instance, IAgentEventSink? sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (services.TurnLedger is null)
        {
            return null;
        }

        var before = ContextTokens(instance, instance.Compaction.ToolTokens);
        var after = await FoldAsync(instance, before, CurrentCompaction.KeepRecentTurns, hasInFlightTurn: false, ct).ConfigureAwait(false);
        if (after >= before)
        {
            return null;
        }

        if (sink is not null)
        {
            sink.Emit(new AgentCompacted(instance.Id, before, after));
            // Outside a turn there is no tool selection: the count the last run cached stands in (0 before any run).
            ReportContext(instance, sink, ContextTokens(instance, instance.Compaction.ToolTokens));
        }

        return new CompactionResult(before, after);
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

    private int Estimate(List<AgentMessage> messages, int from) => EstimateRange(messages, from, messages.Count);

    private int EstimateRange(List<AgentMessage> messages, int from, int to)
    {
        if (from >= to || from >= messages.Count)
        {
            return 0;
        }

        var end = Math.Min(to, messages.Count);
        var slice = new List<ChatMessage>(end - from);
        for (var index = from; index < end; index++)
        {
            slice.Add(messages[index].Message);
        }

        return services.TokenCounter.Count(slice);
    }

    /// <summary>Usage recorded for another model no longer applies.</summary>
    private static CompactionState SyncModel(AgentInstance instance)
    {
        var state = instance.Compaction;
        var key = ModelKey(instance.Definition.Model);
        if (state.ModelKey != key)
        {
            state.ModelKey = key;
            state.ForgetUsage();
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
        ToolSelection tools,
        string text,
        TurnLedgerStatus status,
        StopReason stop,
        DateTimeOffset turnStartedAt,
        IAgentEventSink sink,
        LedgerTurn? ledger,
        CancellationToken ct)
    {
        instance.AppendText(text);
        instance.CommitText(text);
        instance.LastReplyChars = text.Trim().Length;
        var lastSeq = await PersistAsync(instance, new ChatMessage(MessageRole.Assistant, [new TextBlock(text)]), null, ct).ConfigureAwait(false);
        if (ledger is not null)
        {
            // The harness closed this turn: the row keeps the note, which already carries what the run last said.
            await SettleLedgerAsync(ledger, instance, tools, text, lastSeq, status, CancellationToken.None).ConfigureAwait(false);
        }

        sink.Emit(new AgentTextDelta(instance.Id, text));
        sink.Emit(new AgentTurnCompleted(instance.Id, instance.Usage, stop, instance.StreamElapsed, turnStartedAt, DateTimeOffset.UtcNow, lastSeq));
        return new AgentRunResult(text, instance.Usage, stop);
    }

    /// <summary>
    /// How many of the turn's previous batches a repeat is looked for in: a cycle of up to this many steps (A, B, A, B...) is
    /// caught, not only the same batch twice in a row. The most the in-turn shrink keeps verbatim; a shrink that keeps fewer
    /// does not shorten it. One read of a result that was moved out is how the model gets it back and never reaches the limit
    /// alone, while a run that re-reads what was just moved out, step after step, is one whose work no longer fits its window -
    /// with no request cap, the nudge and then the stop are what end that.
    /// </summary>
    private const int RecentBatchCount = TurnResultElision.KeepNewestBatches;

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
    /// (<see cref="ToolCallSource.ProviderOwned"/>, another agent's own tool call) enters it by source (forge-core-loop R15),
    /// as do <c>shell</c>, a script whose code reaches a command (any mention of `shell` or `bash` in its arguments —
    /// covers <c>new ShellRequest(...)</c> and <c>CallAsync("shell", ...)</c>), and <c>antigravity</c> — the delegated agent
    /// edits and runs inside this workspace, and the loop has to look at the tree around the call or the review gate would
    /// never see those edits. A plain-text check of a script is enough: it decides only whether the working tree is looked
    /// at, never what counts; a false positive costs one snapshot.
    /// </summary>
    private bool MayChangeTree(ToolCall call) =>
        services.WorkingTree is not null
        && (call.Source == ToolCallSource.ProviderOwned
            || string.Equals(call.Name, "shell", StringComparison.Ordinal)
            || string.Equals(call.Name, ExternalAgentToolNames.Antigravity, StringComparison.Ordinal)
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

            foreach (var path in TurnLedgerEvidence.WrittenPaths(calls[index].Name, calls[index].ArgumentsJson))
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

            foreach (var path in TurnLedgerEvidence.WrittenPaths(call.Name, call.ArgumentsJson))
            {
                written.Add(path);
            }
        }

        foreach (var path in TurnLedgerEvidence.NormalizeChangedPaths(log.Changed))
        {
            written.Add(path);
        }

        return [.. written];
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

    /// <summary>How many files one script may read before its reads count as a scan rather than as files the turn read.</summary>
    internal const int ScanReadLimit = 10;

    /// <summary>
    /// The inner calls that are the turn's evidence. A call the main program denied or refused never ran, so it touched
    /// nothing. A script that read more than <see cref="ScanReadLimit"/> files was scanning: its reads are left out, because
    /// the model saw only what the script returned, and a turn keeps at most <see cref="TurnLedgerEvidence.MaxFiles"/> read
    /// paths - a scan would fill them and push out the files the turn actually worked from. Its writes always count; the
    /// paths it scanned stay in its own <c>[calls]</c> ledger in the history.
    /// </summary>
    private static InnerToolCall[] EvidenceOf((string Parent, InnerToolCall Call)[] inner)
    {
        var kept = new List<InnerToolCall>(inner.Length);
        foreach (var script in inner.GroupBy(static entry => entry.Parent, StringComparer.Ordinal))
        {
            var ran = script.Select(static entry => entry.Call)
                .Where(static call => call.Outcome is InnerCallOutcome.Ok or InnerCallOutcome.Failed)
                .ToList();
            var scanned = ran
                .Where(static call => string.Equals(call.Name, "read", StringComparison.Ordinal))
                .Sum(static call => TurnLedgerEvidence.ReadPaths(call.ArgumentsJson).Count) > ScanReadLimit;
            kept.AddRange(scanned ? ran.Where(static call => !string.Equals(call.Name, "read", StringComparison.Ordinal)) : ran);
        }

        return [.. kept];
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
    /// working tree before and after the call is the turn's record of what the agent changed on disk (forge-core-loop R15).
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
