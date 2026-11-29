using Forge.Abstractions;

namespace Forge.Core.Agents;

/// <summary>Runtime limits for every agent the host runs.</summary>
public sealed record AgentOptions
{
    /// <summary>Model for the root agent when no definition is supplied.</summary>
    public ModelSettings DefaultModel { get; init; } = new("default");

    public int MaxTurns { get; init; } = 100;

    /// <summary>
    /// How many consecutive turns without new evidence end a run, zero to disable it. A turn has no new evidence when every
    /// call of it was a read-only search (<c>grep</c>, <c>find</c>, <c>ls</c>) and every result matched nothing, or when the
    /// batch repeats the previous turn's call for call - the shape a degenerate loop takes. Ending on it returns what the run
    /// produced instead of spending the rest of <see cref="MaxTurns"/> and then throwing it away. Three is the shape two
    /// production runaway loops showed, not a measured optimum.
    /// </summary>
    public int NoEvidenceTurnLimit { get; init; } = 3;

    /// <summary>
    /// How many agents may be actively running at once, counted over the whole spawn tree rather than per
    /// depth: an agent is active while it streams a model turn or executes tools. An agent that is only
    /// waiting for the results of its own spawn_agent calls gives its slot back and takes it again before
    /// continuing, so the bound never starves children of the agents that spawned them and never deadlocks.
    /// </summary>
    public int MaxParallelSubAgents { get; init; } = 4;

    /// <summary>How many generations may spawn: the root (depth 0) and its children (depth 1) can, a grandchild (depth 2) cannot.</summary>
    public int MaxSubAgentDepth { get; init; } = 2;

    /// <summary>The default roster window: how long a finished sub-agent stays reusable.</summary>
    public static readonly TimeSpan DefaultSubAgentReuseWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a finished sub-agent stays on the live roster: a <c>spawn_agent</c> of the same kind inside this window, whose
    /// task overlaps what that child's conversation is about, continues the idle child instead of starting a new one - its prompt
    /// prefix is still in the provider's cache and its context is the same work. Outside the window the child is history.
    /// The app keeps the child's tab docked for the same window, so the roster the user sees is the one the scheduler picks
    /// from.
    /// </summary>
    public TimeSpan SubAgentReuseWindow { get; init; } = DefaultSubAgentReuseWindow;

    /// <summary>
    /// How much context a candidate must share with the new task before it is reused: <see cref="SubAgentAffinity"/> scores
    /// a shared file name (3) and a shared term (1) - a Latin word, or one adjacent pair of characters of a CJK stretch.
    /// Below the threshold an unrelated task gets a fresh child rather than being stapled onto somebody else's conversation -
    /// reuse trades context pollution for cache hits, so it only pays when the two tasks are the same work. Two means one
    /// shared file or two shared terms.
    /// </summary>
    public int SubAgentReuseThreshold { get; init; } = 2;

    /// <summary>Clock for the reuse window only.</summary>
    public TimeProvider SubAgentReuseClock { get; init; } = TimeProvider.System;

    /// <summary>
    /// When automatic compaction runs, relative to each model's window. Without a <see cref="CompactionPolicy.ContextWindow"/>
    /// resolver no window is known and only the overflow fallback and manual compaction apply.
    /// </summary>
    public CompactionPolicy Compaction { get; init; } = new();

    /// <summary>
    /// Output of a tool that does not bound itself, longer than this many characters, moves into the artifact store. 16,000:
    /// the lowest threshold whose extra read-back requests stay within a few percent of the best one across every read-back rate
    /// a model plausibly has, replayed over 186 real tool results of this repository's agent sessions (see forge-core
    /// "转存阈值"). Self-bounding tools (<see cref="IBoundedOutputTool"/>) are not governed by it: their rest costs a continuation
    /// of the same tool, not a second tool, and a model that asked for a file wants the file.
    /// </summary>
    public int ArtifactThresholdChars { get; init; } = 16_000;

    public int ArtifactPreviewChars { get; init; } = 2_000;

    /// <summary>
    /// How many tokens of tool output (the loop's own estimate: text by script, a flat cost per image) one turn may add to its
    /// context before the loop starts shrinking each further call, and zero or less for no budget. Tokens, not characters: the
    /// same 16,000 are four times as many Latin characters and only about 1.6 times as many Chinese ones. It exists because the finished turns are already out of the request (the managed view
    /// carries one entry per turn, never a raw tool result), so a long single turn is the only place tool output can pile up
    /// with nothing able to fold it away. A spent budget does not copy anything to an artifact and does not rewrite a result
    /// that is already in the turn: the next call simply gets less room and keeps saying where to continue.
    /// </summary>
    public int TurnToolOutputTokens { get; init; } = 16_000;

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

    /// <summary>Clock for the cache-lifetime decision only.</summary>
    public TimeProvider CacheTtlClock { get; init; } = TimeProvider.System;
}
