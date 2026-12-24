namespace Forge.Abstractions;

/// <summary>Reusable agent kind. Instances of one definition share its stable prompt prefix.</summary>
public sealed record AgentDefinition(
    string Name,
    string Description,
    string Prompt,
    ModelSettings Model,
    ToolPermissions? Permissions = null);

public abstract record AgentEvent(string AgentId);
public sealed record AgentTextDelta(string AgentId, string Text) : AgentEvent(AgentId);
public sealed record AgentThinkingDelta(string AgentId, string Text) : AgentEvent(AgentId);
/// <summary>
/// The agent has committed to a call: emitted before the approval gate, so a card exists while a call still waits for the
/// user. <see cref="AwaitingApproval"/> says which half it is in; a call that had to ask carries <see cref="AgentToolRunning"/>
/// once the gate lets it through.
/// </summary>
public sealed record AgentToolStarted(string AgentId, ToolCall Call, bool AwaitingApproval = false) : AgentEvent(AgentId)
{
    /// <summary>
    /// The seq the assistant message carrying this call's block was stored under (0 when the host has no store): the
    /// transcript row binds its arguments to it instead of keeping the arguments text.
    /// </summary>
    public long MessageSeq { get; init; }
}

/// <summary>
/// The approval gate let a call through and it is about to be invoked. Emitted only for a call that started with
/// <see cref="AgentToolStarted.AwaitingApproval"/>, so a caller can flip its card from "waiting for you" to "running".
/// </summary>
public sealed record AgentToolRunning(string AgentId, ToolCall Call) : AgentEvent(AgentId);

public sealed record AgentToolFinished(string AgentId, ToolCall Call, ToolResult Result) : AgentEvent(AgentId)
{
    /// <summary>
    /// Whether the tool actually ran. False for a call answered from the turn's repeat cache or refused before approval or
    /// invocation: the call produced a result row but no execution, so usage counts and the store's tally skip it.
    /// </summary>
    public bool Executed { get; init; } = true;
}

/// <summary>The user-role input of a turn was stored under <paramref name="Seq"/>; not emitted when the host has no store.</summary>
public sealed record AgentUserMessagePersisted(string AgentId, long Seq) : AgentEvent(AgentId);

/// <summary>
/// The assistant message of one model response was persisted under <paramref name="Seq"/>; emitted before any call the
/// message carries starts, and not at all when the host has no store. <paramref name="ThinkingBlocks"/> is the number of
/// non-empty reasoning blocks the stored message holds, in order: a live reasoning row binds its stored position by it so
/// the transcript can drop the reasoning text and read it back from the store.
/// </summary>
public sealed record AgentAssistantPersisted(string AgentId, long Seq, int ThinkingBlocks) : AgentEvent(AgentId);

/// <summary>
/// One call's result was stored in the turn's <c>tool</c> message under <paramref name="Seq"/> (emitted once per result
/// block after that message is written; nothing is emitted when the host has no store). The call row binds its result
/// text to the seq and stops keeping it - the drawer reads the text back from the store on demand.
/// </summary>
public sealed record AgentToolPersisted(string AgentId, string CallId, long Seq) : AgentEvent(AgentId);

/// <summary>
/// The harness appended a note to a result <see cref="AgentToolFinished"/> already reported (the loop's no-progress nudge):
/// <see cref="Result"/> is the whole result as it is stored and as the model reads it. Not a second completion - nothing that
/// counts calls or result sizes reads it.
/// </summary>
public sealed record AgentToolResultAmended(string AgentId, ToolCall Call, ToolResult Result) : AgentEvent(AgentId);

/// <summary>
/// A running tool's live output, as the latest bounded tail (a snapshot, not a delta). Emitted between
/// <see cref="AgentToolStarted"/> and <see cref="AgentToolFinished"/> for the call, at most a few times per second, by tools
/// that stream (the shell tool). Not persisted: the finished result carries the full output.
/// </summary>
public sealed record AgentToolProgress(string AgentId, ToolCall Call, string Tail) : AgentEvent(AgentId);

/// <summary>
/// One tool call a script made under <paramref name="Call"/> (a <c>run_code</c> call) has ended. Emitted between that
/// call's started and finished events; not persisted - the script's own result carries the call ledger.
/// </summary>
public sealed record AgentInnerToolFinished(string AgentId, ToolCall Call, InnerToolCall Inner) : AgentEvent(AgentId);
public sealed record AgentApprovalDenied(string AgentId, ToolCall Call) : AgentEvent(AgentId);
public sealed record AgentCompactionStarted(string AgentId, CompactionReason Reason) : AgentEvent(AgentId)
{
    /// <summary>The manual request id that opened this compaction, when it came from an idempotent request.</summary>
    public string? InputId { get; init; }
}

public sealed record AgentCompactionDelta(string AgentId, string Text) : AgentEvent(AgentId);

public sealed record AgentCompactionEnded(
    string AgentId,
    CompactionReason Reason,
    string Text,
    string? Model = null,
    TokenUsage? Usage = null,
    int TokensBefore = 0,
    int TokensAfter = 0) : AgentEvent(AgentId)
{
    public string? ProviderId { get; init; }

    public string? NativeJson { get; init; }

    public string? MetadataJson { get; init; }

    public string? InputId { get; init; }

    /// <summary>
    /// The first stored message the completed checkpoint still serializes into the context (the persisted row's
    /// <see cref="CompactionRecord.KeepSeq"/>); null when the checkpoint kept no stored message — a provider-native window
    /// without a retained tail, or a summary written before the boundary was recorded. Everything below it is no longer
    /// sent verbatim, so a host draws the retain boundary from this and never from a guess.
    /// </summary>
    public long? KeepSeq { get; init; }
}

public sealed record AgentCompactionFailed(string AgentId, CompactionReason Reason, string Error) : AgentEvent(AgentId)
{
    public string? ErrorType { get; init; }

    public string? InputId { get; init; }

    /// <summary>Tokens spent by the failed compaction attempts before they failed, when the provider reported any.</summary>
    public TokenUsage? Usage { get; init; }
}

/// <summary>A compaction found in the Running state at startup or interruption: settled as interrupted, never hung.</summary>
public sealed record AgentCompactionInterrupted(string AgentId, CompactionReason Reason, string? InputId = null) : AgentEvent(AgentId);

/// <summary>
/// The compacted conversation a host-level compaction hook sees before a compaction request is sent (OpenCode's
/// <c>session.compaction</c> hook). The hook may edit <see cref="SystemPrompt"/>, <see cref="Tools"/>, <see cref="Messages"/>
/// or <see cref="MaxTokens"/> (the request is built from the edited shape), return a supplied summary or native window to
/// skip the provider call, or return null to let compaction call the provider.
/// </summary>
public sealed class CompactionHookRequest(
    string sessionId,
    string agentId,
    CompactionReason reason,
    ModelSettings model,
    int budget,
    int keepTokens,
    string systemPrompt,
    IReadOnlyList<ToolDefinition> tools,
    IReadOnlyList<ChatMessage> messages,
    int maxTokens,
    string prompt)
{
    public string SessionId { get; } = sessionId;

    public string AgentId { get; } = agentId;

    public CompactionReason Reason { get; } = reason;

    public ModelSettings Model { get; } = model;

    public int Budget { get; } = budget;

    public int KeepTokens { get; } = keepTokens;

    public string SystemPrompt { get; set; } = systemPrompt;

    public IReadOnlyList<ToolDefinition> Tools { get; set; } = tools;

    public IReadOnlyList<ChatMessage> Messages { get; set; } = messages;

    public int MaxTokens { get; set; } = maxTokens;

    public string Prompt { get; } = prompt;
}

/// <summary>
/// A checkpoint supplied by a <see cref="CompactionHookRequest"/> hook; <see cref="Usage"/> is billed when present.
/// <see cref="MetadataJson"/> is a JSON object merged over the generated job lists (hook keys win), and
/// <see cref="KeepSeq"/> overrides the retained tail's first sequence (OpenCode's <c>metadata.keepID</c>).
/// </summary>
public sealed record CompactionHookResult(
    string Summary,
    string? NativeJson = null,
    TokenUsage? Usage = null,
    string? MetadataJson = null,
    long? KeepSeq = null);

/// <summary>
/// The title request a host-level title hook sees before the model call (OpenCode's <c>session.title</c> hook). The hook
/// may edit <see cref="SystemPrompt"/>, <see cref="Messages"/> or <see cref="Model"/> (request options such as the output
/// limit), return a <see cref="TitleHookResult"/> to supply the title without a model call, or return null to let the model
/// name the session.
/// </summary>
public sealed class TitleHookRequest(
    string sessionId,
    bool regenerate,
    ModelSettings model,
    string systemPrompt,
    IReadOnlyList<ChatMessage> messages)
{
    public string SessionId { get; } = sessionId;

    /// <summary>True when an explicit regeneration asked for a different title from the conversation so far.</summary>
    public bool Regenerate { get; } = regenerate;

    public ModelSettings Model { get; set; } = model;

    public string SystemPrompt { get; set; } = systemPrompt;

    public IReadOnlyList<ChatMessage> Messages { get; set; } = messages;
}

/// <summary>A title supplied by a <see cref="TitleHookRequest"/> hook; no model call is made and no usage is recorded.</summary>
public sealed record TitleHookResult(string Title);

/// <summary>A non-overflow compaction failure a host-level retry policy may decide to retry.</summary>
public sealed record CompactionRetryRequest(
    string SessionId,
    string AgentId,
    CompactionReason Reason,
    ModelSettings Model,
    Exception Error)
{
    /// <summary>The attempt number that would run after this decision (OpenCode's <c>session.retry</c> attempt).</summary>
    public int Attempt { get; init; }

    /// <summary>Whether the default policy considers the failure retryable.</summary>
    public bool Retryable { get; init; }

    /// <summary>The delay the default policy proposes when it retries.</summary>
    public TimeSpan ProposedDelay { get; init; }
}

/// <summary>Whether to resend the same compaction request after <see cref="Delay"/>; a null decision lets the failure stand.</summary>
public sealed record CompactionRetryDecision(bool Retry, TimeSpan Delay = default);

public sealed record AgentBackgroundJobStarted(
    string AgentId,
    string JobId,
    string Kind,
    string Description,
    string SessionId,
    string OwnerSessionId = "",
    string? CallId = null,
    DateTimeOffset StartedAt = default)
    : AgentEvent(AgentId)
{
    /// <summary>The root session that owns the job tree; falls back to the starting session for older callers.</summary>
    public string ResolvedOwnerSessionId => OwnerSessionId.Length > 0 ? OwnerSessionId : SessionId;
}

/// <summary>One bounded output tail snapshot of a running background job.</summary>
public sealed record AgentBackgroundJobProgress(
    string AgentId,
    string JobId,
    string Kind,
    string Description,
    string SessionId,
    string OwnerSessionId,
    string Tail)
    : AgentEvent(AgentId);

/// <summary>A background tool job settled (or was cancelled); its result was delivered separately as a background receipt.</summary>
public sealed record AgentBackgroundJobFinished(
    string AgentId,
    string JobId,
    string Kind,
    bool IsError,
    string Description,
    string SessionId = "",
    string OwnerSessionId = "",
    string? CallId = null,
    BackgroundJobState State = BackgroundJobState.Completed,
    TimeSpan Elapsed = default,
    string? Body = null)
    : AgentEvent(AgentId)
{
    public string ResolvedOwnerSessionId => OwnerSessionId.Length > 0 ? OwnerSessionId : SessionId;
}
/// <summary>Emitted by the parent when it spawns or resumes a child, before the child waits for a run slot.</summary>
/// <param name="ProviderId">Which connected provider serves the child's model; null means the default one, the same
/// resolution <c>ModelSettings.ProviderId</c> carries. The App's per-child readings price and match against it.</param>
/// <param name="Thinking">The reasoning step the child runs with; null when nothing named one. The App prints it as the
/// <c>provider/model:step</c> reference a round's model line and its round-end row show, so a live round and a replayed one
/// (whose step comes from <c>turn_metrics</c>) read the same.</param>
public sealed record AgentSubAgentStarted(
    string AgentId,
    string ChildId,
    string Kind,
    string Task,
    string Model,
    string ChildSessionId,
    DateTimeOffset At,
    string? ProviderId = null,
    ThinkingEffort? Thinking = null) : AgentEvent(AgentId)
{
    /// <summary>
    /// The message the run starts from. A synthetic completion notice that resumes a child carries its kind, source and label so
    /// the UI shows it as a notice instead of a user bubble; normal spawns leave the defaults.
    /// </summary>
    public MessageKind MessageKind { get; init; } = MessageKind.Standard;

    public string? Source { get; init; }

    public string? Description { get; init; }
}
/// <param name="StreamElapsed">How long the model spent streaming this turn's answers, first output increment to
/// last, accumulated over every call the turn made (an instance-cumulative counter exactly like
/// <paramref name="Usage"/>, so the turn's own share is the difference against the turn-start snapshot). Zero for a
/// turn that streamed nothing; never "unknown" — a missing measurement is an adapter defect.</param>
/// <param name="StartedAt">When the turn began running — after its run slot was acquired, the same moment the strip's
/// running marker counts from. Their difference is the turn's wall clock, the number the turn's divider shows.</param>
/// <param name="EndedAt">When the turn's loop finished.</param>
/// <param name="LastSeq">The seq of the last message this turn persisted in its session store, 0 when no store is
/// attached. The turn's exact stream position — an immutable join key that cannot drift the way a counted turn number
/// does (stored user messages exist that never opened a live turn: receipts, interjections), so a reopened transcript
/// pairs this turn's metrics row with the card that spans this seq.</param>
public sealed record AgentTurnCompleted(
    string AgentId,
    TokenUsage Usage,
    StopReason Stop,
    TimeSpan StreamElapsed = default,
    DateTimeOffset StartedAt = default,
    DateTimeOffset EndedAt = default,
    long LastSeq = 0) : AgentEvent(AgentId);


/// <summary>
/// A note about how the turn went that is not a failure: the request had to be downgraded, for one. Shown as a toast, never as an
/// error and never as something that stops the turn.
/// </summary>
public sealed record AgentNotice(string AgentId, string Text) : AgentEvent(AgentId);

/// <summary>
/// The account's usage windows after a model response (successful or rejected). Carries no session cost: it is the
/// provider's own meter, which is what tells the user a window is filling <em>before</em> a request is refused.
/// </summary>
public sealed record AgentRateLimitUpdated(string AgentId, ProviderRateLimit RateLimit) : AgentEvent(AgentId);

/// <summary>
/// The turn's next request is waiting on the provider's local rate-limit budget before it can be sent. Informational: shown
/// as a quiet line on the running turn, never an error; not persisted, and unlike <see cref="AgentRateLimitUpdated"/> it
/// describes the local budget, not the account's spending windows.
/// </summary>
public sealed record AgentBudgetWait(string AgentId, string ProviderId, TimeSpan Wait) : AgentEvent(AgentId);

/// <summary>
/// The turn's last request failed before producing anything and is being sent again after <paramref name="Delay"/>, which is
/// the only explanation the user gets for a turn that looks stuck: without it a retried 429 and a hung request are the same
/// picture. Informational like <see cref="AgentBudgetWait"/> — a quiet line on the running turn, never an error, never
/// persisted — but it describes the endpoint refusing us, not our own budget, and <paramref name="Attempt"/> of
/// <paramref name="Total"/> says how much of the ladder is left.
/// </summary>
public sealed record AgentRetryWait(
    string AgentId,
    string ProviderId,
    TimeSpan Delay,
    int Attempt,
    int Total,
    RetryReason Reason) : AgentEvent(AgentId);

public sealed record AgentFailed(string AgentId, string Error) : AgentEvent(AgentId);

/// <summary>Lifecycle of one sub-agent run as shown to the user; terminal values never change again for that run.</summary>
public enum SubAgentStatus { Queued, Running, Completed, Stopped, Failed }

/// <summary>The child is waiting for a free run slot. <see cref="AgentEvent.AgentId"/> is the child.</summary>
public sealed record AgentSubAgentQueued(string AgentId, DateTimeOffset At) : AgentEvent(AgentId);

/// <summary>The child acquired a run slot and is working. <see cref="AgentEvent.AgentId"/> is the child.</summary>
public sealed record AgentSubAgentRunning(string AgentId, DateTimeOffset At) : AgentEvent(AgentId);

/// <summary>
/// A steering instruction was injected at a tool-batch boundary; <paramref name="DroppedToolCalls"/> calls of the
/// interrupted batch were skipped and answered as cancelled. <see cref="AgentEvent.AgentId"/> is the child.
/// </summary>
public sealed record AgentSubAgentSteered(string AgentId, string Instruction, int DroppedToolCalls, DateTimeOffset At) : AgentEvent(AgentId);

/// <summary>A follow-up instruction was queued; <paramref name="Pending"/> counts follow-ups not yet delivered.</summary>
public sealed record AgentSubAgentFollowUpQueued(string AgentId, string Instruction, int Pending, DateTimeOffset At) : AgentEvent(AgentId);

/// <summary>
/// Terminal event of one sub-agent run. <see cref="AgentEvent.AgentId"/> is the child. <see cref="LastSeq"/> is the run's last
/// persisted message position (0 when nothing was written), the key the app pairs a failed or stopped run's metrics row with
/// its transcript card on replay; a completed run's position comes with <c>AgentTurnCompleted</c> instead.
/// </summary>
public sealed record AgentSubAgentFinished(
    string AgentId,
    SubAgentStatus Status,
    TokenUsage Usage,
    TimeSpan Elapsed,
    string? Error,
    DateTimeOffset At,
    long LastSeq = 0) : AgentEvent(AgentId);

public enum SubAgentControlResult { Accepted, NotFound, AlreadyFinished }

/// <summary>
/// One sub-agent the caller may control or continue: a running child, or an idle reusable child inside its reuse window -
/// whether its history is loaded in memory or only its stored state remains (then a spawn or <c>resumeId</c> restores it).
/// </summary>
public sealed record SubAgentSummary(
    string AgentId,
    string ChildSessionId,
    string Kind,
    ModelSettings Model,
    bool Running,
    bool InMemory,
    DateTimeOffset? FinishedAt,
    string? Task);

/// <summary>
/// Control surface over the live sub-agents of one host, used by the parent agent's tools and by the UI stop button.
/// Steer: delivered at the next tool-batch boundary, the rest of that batch is skipped. FollowUp: delivered after the
/// current task ends instead of finishing. Stop: cancels the child now; its partial text is returned to the parent.
/// A queued child accepts all three: steer and follow-up are appended to its task, stop finishes it without running.
/// List: what the caller may reach right now - running children and idle children it can continue.
/// </summary>
public interface ISubAgentControl
{
    SubAgentControlResult Steer(string agentId, string instruction);

    SubAgentControlResult FollowUp(string agentId, string instruction);

    SubAgentControlResult Stop(string agentId, string? reason);

    /// <summary>
    /// The sub-agents this caller may reach: its tree's running children and idle reusable children inside the reuse
    /// window, in memory or restorable from the store. A caller outside any tree sees none.
    /// </summary>
    Task<IReadOnlyList<SubAgentSummary>> ListAsync(CancellationToken ct = default);
}
