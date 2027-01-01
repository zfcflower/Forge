using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Runtime limits for every agent the host runs.</summary>
public sealed record AgentOptions
{
    /// <summary>Model for the root agent when no definition is supplied.</summary>
    public ModelSettings DefaultModel { get; init; } = new("default");

    /// <summary>
    /// How many consecutive batches without new evidence end a turn, zero to disable it. A batch has no new evidence when every
    /// call of it was a read-only search (<c>grep</c>, <c>find</c>, <c>ls</c>) and every result matched nothing, or when every
    /// call repeats one of the last few batches with the same result - the shapes a degenerate loop takes. Reaching the count
    /// tells the model once; one more such batch ends the turn with what it produced. It is the turn's only automatic stop
    /// besides the model answering: a turn has no request cap. Three is the shape two production runaway loops showed, not a
    /// measured optimum.
    /// </summary>
    public int NoEvidenceTurnLimit { get; init; } = 3;

    /// <summary>
    /// How many agents may be actively running at once, counted over the whole spawn tree rather than per
    /// depth: an agent is active while it streams a model turn or executes tools. An agent that is only
    /// waiting for the results of its own spawn_agent calls gives its slot back and takes it again before
    /// continuing, so the bound never starves children of the agents that spawned them and never deadlocks.
    /// </summary>
    public int MaxParallelSubAgents { get; init; } = 4;

    /// <summary>
    /// Optional process-wide concurrency budget shared by every host of one app: a host's own
    /// <see cref="MaxParallelSubAgents"/> limit still applies, and the shared budget bounds their sum so several
    /// concurrently running sessions cannot multiply active agent loops. Null keeps the host's own limit only.
    /// </summary>
    public AgentConcurrencyBudget? SharedAgentSlots { get; init; }

    /// <summary>
    /// The structural depth cap on a session's agent tree. Only a main session's root agent (depth 0) delegates; a
    /// model-spawned child never spawns (no grandchildren), and this number bounds the tree below the main session.
    /// </summary>
    public int MaxSubAgentDepth { get; init; } = 2;

    /// <summary>The default roster window: how long a finished sub-agent stays reusable.</summary>
    public static readonly TimeSpan DefaultSubAgentReuseWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a finished sub-agent stays on the live roster: a <c>spawn_agent</c> of the same kind and model inside this
    /// window continues the idle child instead of starting a new one - its prompt prefix is still in the provider's cache,
    /// and its conversation is the context the next task starts from. Outside the window the child is history.
    /// The app keeps the child's tab docked for the same window, so the roster the user sees is the one the scheduler picks
    /// from.
    /// </summary>
    public TimeSpan SubAgentReuseWindow { get; init; } = DefaultSubAgentReuseWindow;

    /// <summary>Clock for the reuse window only.</summary>
    public TimeProvider SubAgentReuseClock { get; init; } = TimeProvider.System;

    /// <summary>The default cap of idle finished children kept in memory per owning session for reuse.</summary>
    public const int DefaultSubAgentIdleLimit = 2;

    /// <summary>
    /// How many finished, idle sub-agents one owning session keeps in memory at once (most recently finished first).
    /// Beyond this the oldest idle instances are dropped from memory to free their histories; they stay continuable - their
    /// stored state still names them, and a later spawn or an explicit <c>resumeId</c> rebuilds the chosen child from the
    /// store on demand. So the cap bounds idle memory without taking a child out of the reuse pool.
    /// </summary>
    public int SubAgentIdleLimit { get; init; } = DefaultSubAgentIdleLimit;

    /// <summary>
    /// The provider a <see cref="ModelSettings.ProviderId"/> of null means (the connected default provider), asked when
    /// two settings are compared as the same sub-agent reuse identity. Null when the host has no provider catalogue to
    /// answer: an unset provider then only matches another unset one.
    /// </summary>
    public Func<string?>? DefaultProviderId { get; init; }

    /// <summary>
    /// When automatic compaction runs, relative to each model's window. Without a <see cref="CompactionPolicy.ContextWindow"/>
    /// resolver no window is known and only the overflow fallback and manual compaction apply.
    /// </summary>
    public CompactionPolicy Compaction { get; init; } = new();

    /// <summary>
    /// The inline budget every tool answer shares; see <see cref="OutputBudget"/>. One object because the tools that shape
    /// their own answers and the loop that saves and shortens a longer one are views of one number.
    /// </summary>
    public OutputBudget Budget { get; init; } = OutputBudget.Default;

    /// <summary>
    /// Whether a tool result's images may be sent to the model, asked once per request so the settings switch applies from
    /// the next turn rather than the next host. The stored message keeps them either way — the transcript shows what the
    /// tool produced — so turning this off changes only what the next request carries.
    /// </summary>
    public Func<bool> SendToolImagesToModel { get; init; } = static () => true;

    /// <summary>
    /// The input kinds of the catalogue entry for a model, or null when the catalogue says nothing. Used for one decision:
    /// a model that is known not to take images receives a tool result's text and not its pictures, so a text-only model
    /// cannot fail a turn with a content type it never claimed to accept. Unknown means "may take images", the same rule
    /// the composer applies to a user attachment.
    /// </summary>
    public Func<ModelSettings, ModelInputs?>? ModelInputs { get; init; }

    /// <summary>
    /// The model's route accepts native mid-conversation system messages on Chat Completions (<c>systemUpdates</c> in the
    /// catalog or per-model override), asked per model. Null means the route did not declare it and keeps wrapped text.
    /// </summary>
    public Func<ModelSettings, bool>? NativeSystemUpdates { get; init; }

    /// <summary>
    /// Whether a model's route compacts natively (provider <c>compaction.type = native</c>) instead of writing a summary.
    /// Asked per model, so provider/model settings apply without rebuilding the host. Null means summary compaction.
    /// </summary>
    public Func<ModelSettings, bool>? NativeCompaction { get; init; }

    /// <summary>
    /// Opaque credential identity serving a model. A provider-native window replays only while this identity still matches
    /// the one that produced it; a legacy row with no recorded identity stays replayable.
    /// </summary>
    public Func<ModelSettings, string?>? CredentialId { get; init; }

    /// <summary>
    /// Optional host hook consulted before a compaction request is sent. Returning a result supplies the checkpoint
    /// without calling the provider; null lets compaction proceed normally.
    /// </summary>
    public Func<CompactionHookRequest, CompactionHookResult?>? CompactionHook { get; init; }

    /// <summary>
    /// Optional host retry policy for a compaction request that failed for a reason other than overflow. A retry resends
    /// the same request after its delay; null or a false decision lets the failure stand.
    /// </summary>
    public Func<CompactionRetryRequest, CompactionRetryDecision?>? CompactionRetry { get; init; }

    /// <summary>Whether a provider's wire format can carry a media type for <paramref name="model"/>; null assumes it can.</summary>
    public Func<ModelSettings, string, bool>? WireCarriesMedia { get; init; }

    /// <summary>
    /// Whether a tool may be placed in the <c>run_code</c> catalog for this agent (the user's script visible-tools list).
    /// A tool the list excludes stays on the direct surface; null admits every scriptable tool.
    /// </summary>
    public Func<string, bool>? ScriptToolVisible { get; init; }

    /// <summary>Creates a background-job sink for one tool batch (the calling session, its owning main session and agent id).</summary>
    public Func<string, string, string?, IBackgroundJobSink>? BackgroundJobFactory { get; init; }

    /// <summary>
    /// Prompt-cache lifetime policy (<see cref="CacheHint.Ttl"/>): <c>"5m"</c>, <c>"1h"</c>, or <c>"auto"</c>/null — start at the
    /// short lifetime and move to the hour once this instance has actually paused for longer than
    /// <see cref="CacheTtlPromotionGap"/>. The move happens on a request that was going to write anyway, so promoting never pays
    /// for an extra write, and it is never reversed mid-session (reversing it would force one).
    /// </summary>
    /// <remarks>
    /// Why a pause is the signal: an hour-long write costs twice the input price against the short one's 1.25×, and a short-lived
    /// entry is refreshed by any read. So the hour only ever loses when a session never pauses for five minutes — exactly the
    /// unattended, turn-after-turn shape — and it wins from the first five-to-sixty-minute pause onward.
    /// </remarks>
    public string? CacheTtl { get; init; }

    /// <summary>How long a gap makes <c>"auto"</c> move to the hour; the short lifetime's own expiry, with a little slack.</summary>
    public TimeSpan CacheTtlPromotionGap { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Clock for the elapsed-time reminder and the cache-lifetime decision.</summary>
    public TimeProvider CacheTtlClock { get; init; } = TimeProvider.System;
}
