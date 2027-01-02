namespace Forge.Abstractions;

/// <summary>Reasoning effort, seven steps. Which steps a model accepts is decided per model, not by this enum.</summary>
public enum ThinkingEffort { Off, Minimal, Low, Medium, High, XHigh, Max }

/// <summary>Which model to use and how hard it should think; set per agent kind.</summary>
/// <param name="ProviderId">Which connected provider serves <paramref name="Model"/>; <c>null</c> means the default one.
/// Two providers can serve a model with the same id, so the choice is part of the settings rather than looked up.
/// </param>
public sealed record ModelSettings(
    string Model,
    ThinkingEffort Thinking = ThinkingEffort.Off,
    int? MaxOutputTokens = null,
    string? ProviderId = null);

/// <summary>
/// Prompt-cache placement: where the stable prefix ends, and for how long it should survive. <paramref name="Ttl"/> applies to
/// every breakpoint of the request — the system blocks and the message — because an hour-long system breakpoint next to a
/// five-minute message one would just mean the same prefix is written twice. <c>null</c> = the provider's default (an hour
/// for Anthropic's extended cache lifetime), <c>"5m"</c> = ask for the short-lived default, <c>"1h"</c> = the hour.
/// </summary>
public sealed record CacheHint(
    bool CacheSystemAndTools,
    int? CacheThroughMessageIndex = null,
    string? Ttl = null);

public sealed record ToolDefinition(string Name, string Description, string InputSchemaJson);

public sealed record ChatRequest(
    string SystemPrompt,
    IReadOnlyList<ToolDefinition> Tools,
    IReadOnlyList<ChatMessage> Messages,
    ModelSettings Model,
    CacheHint? Cache = null)
{
    /// <summary>
    /// Provider-side cache routing key (OpenAI-compatible <c>prompt_cache_key</c>); the session's lineage root id.
    /// Null = do not send. Providers that do not support it ignore it.
    /// </summary>
    public string? CacheRoutingKey { get; init; }

    /// <summary>
    /// The session the turn belongs to; fills a <c>{session}</c> placeholder in a provider's configured request headers
    /// (OpenCode's <c>x-opencode-session</c>, for one). Null outside a session: a header that needs it is then not sent.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Whether tool results may send their images to the model. False — the user turned it off, or the model's catalogue
    /// entry says it takes no image input — makes every adapter write the result's text instead, placeholders included. The
    /// stored message keeps its images either way, so the transcript still shows what the tool produced and turning the
    /// setting back on changes only what the model sees next.
    /// </summary>
    public bool IncludeToolImages { get; init; } = true;

    /// <summary>Recent user messages (already filtered, shaped and bounded) to retain before a trigger-based native checkpoint.</summary>
    public IReadOnlyList<ChatMessage>? NativeRetainedMessages { get; init; }

    /// <summary>
    /// Media store used to resolve lightweight external media references while a provider builds the wire request. Null
    /// when the request's media blocks are already inline (custom hosts and tests).
    /// </summary>
    public IMediaStore? MediaStore { get; init; }

    /// <summary>
    /// Whether the Chat Completions route accepts a chronological <c>system</c> role message mid-conversation. Set from the
    /// resolved model metadata, false when the catalog or override says nothing, so unknown compatible endpoints keep the
    /// wrapped user-text fallback.
    /// </summary>
    public bool NativeSystemUpdates { get; init; }

    /// <summary>
    /// When true, the caller runs the retry policy for this request (compaction's own retry loop): the provider retry
    /// middleware makes one attempt and surfaces the failure, while still charging the provider budget as usual.
    /// </summary>
    public bool CallerHandlesRetries { get; init; }
}

public enum StopReason { EndTurn, ToolUse, MaxTokens, ContentFilter, Other }

public abstract record ChatStreamEvent;
public sealed record TextDelta(string Text) : ChatStreamEvent;
public sealed record ThinkingDelta(string Text) : ChatStreamEvent;
public sealed record ToolCallStarted(string Id, string Name) : ChatStreamEvent;
public sealed record ToolCallArgumentsDelta(string Id, string Json) : ChatStreamEvent;

/// <summary>
/// The provider is about to sleep out a local rate-limit wait before an attempt can be sent. Yielded before the sleep, so a
/// consumer can tell the user why the turn is quiet; not an error, and never emitted for the server-driven backoff between
/// failed attempts (that one is <see cref="RetryWait"/>).
/// </summary>
public sealed record BudgetWait(TimeSpan Wait) : ChatStreamEvent;

/// <summary>Why an attempt is being sent again, in the words the shell shows beside the count.</summary>
public enum RetryReason
{
    /// <summary>The endpoint itself is busy (a 429 that names no per-minute limit, the shape a saturated gateway sends).</summary>
    Overloaded,

    /// <summary>The account hit a per-minute request or token limit.</summary>
    RateLimited,

    /// <summary>The endpoint answered with a server-side failure (5xx, or a request timeout).</summary>
    Server,

    /// <summary>Nothing came back: a connection, stream or idle-timeout failure.</summary>
    Transport,
}

/// <summary>
/// An attempt failed and is about to be sent again after <see cref="Delay"/>.
/// <para>
/// Yielded before the sleep it describes, and for every retry — a retry is the slowest thing that can happen to a turn
/// without anything appearing on screen, so the caller gets <see cref="Attempt"/> of <see cref="Total"/> and the reason
/// to say out loud. Not an error, and not content: a consumer must not count it as output the provider produced.
/// </para>
/// </summary>
public sealed record RetryWait(TimeSpan Delay, int Attempt, int Total, RetryReason Reason) : ChatStreamEvent
{
    /// <summary>
    /// True when the failed attempt had already streamed uncommitted events before <see cref="MessageCompleted"/>.
    /// Consumers must discard any partial output buffered from that attempt before the retry begins.
    /// </summary>
    public bool ResetPartial { get; init; }
}

/// <summary>
/// The turn's last stream event. <see cref="RateLimit"/> is the provider's own rate-limit reading, when the response
/// carried one (the generic <c>x-ratelimit-*</c> family); null means the response reported none.
/// </summary>
public sealed record MessageCompleted(ChatMessage Message, TokenUsage Usage, StopReason Stop) : ChatStreamEvent
{
    public ProviderRateLimit? RateLimit { get; init; }

    public string? CacheTtl { get; init; }

    /// <summary>
    /// Something the user should know about <em>how</em> this answer was obtained rather than what it says — the request had to
    /// fall back to a reduced shape, for one. Null when there is nothing to report; never a substitute for an error.
    /// </summary>
    public string? Notice { get; init; }

    /// <summary>
    /// How long the model spent producing this answer's stream: from the first output increment to the last, measured by
    /// the adapter in its read loop. Every path sets it — a call that streamed nothing (cancelled before any content
    /// arrived) carries zero, and a non-streaming fallback carries the moment its single response arrived, which is zero
    /// by this definition. A missing value is an adapter defect, never "unknown". It excludes queueing, approval, tool
    /// runs and git snapshots, which is exactly why a turn's output rate reads from it rather than from the wall clock.
    /// </summary>
    public TimeSpan StreamElapsed { get; init; }
}

/// <summary>One usage window as the server reported it; <see cref="Unknown"/> is a window the response did not mention.</summary>
public enum RateLimitStatus { Unknown, Allowed, AllowedWarning, Rejected }

/// <summary>Which window a rate-limit reading is about.</summary>
public enum RateLimitWindow { FiveHour, Weekly }

/// <summary>
/// The account's spending windows as carried by a provider response: how much of each window is used (0-1, the server's own
/// figure), when it resets, and whether the server would accept the next request. This is the only place Forge can see a
/// window <em>before</em> it is spent — an exhausted window otherwise shows up only as a rejected request. Every field is
/// optional because providers differ in what they report and any one header can be missing.
/// </summary>
public sealed record ProviderRateLimit(
    double? FiveHourUtilization,
    DateTimeOffset? FiveHourResetAt,
    RateLimitStatus FiveHour,
    double? WeeklyUtilization,
    DateTimeOffset? WeeklyResetAt,
    RateLimitStatus Weekly,
    RateLimitWindow? Representative,
    RateLimitStatus Overage)
{
    /// <summary>The window the server says is binding (its representative claim), when it named one.</summary>
    public RateLimitWindow? BindingWindow => Representative switch
    {
        RateLimitWindow.FiveHour => RateLimitWindow.FiveHour,
        RateLimitWindow.Weekly => RateLimitWindow.Weekly,
        _ => FiveHour == RateLimitStatus.Rejected ? RateLimitWindow.FiveHour
            : Weekly == RateLimitStatus.Rejected ? RateLimitWindow.Weekly
            : null,
    };

    /// <summary>True when the server would reject the next request; nothing to do with the numbers being high.</summary>
    public bool IsRejected => FiveHour == RateLimitStatus.Rejected || Weekly == RateLimitStatus.Rejected;

    /// <summary>The reset of the window that is in the way: the binding one, else the nearest rejected one.</summary>
    public DateTimeOffset? ResetAt => BindingWindow switch
    {
        RateLimitWindow.FiveHour => FiveHourResetAt,
        RateLimitWindow.Weekly => WeeklyResetAt,
        _ => null,
    };

    /// <summary>
    /// The per-minute request and token limits an API key is throttled by, when the response reported them. A different thing
    /// from the spending windows above — those are an account's budget for hours, this is a short-term ceiling — so it lives in
    /// its own record and never feeds <see cref="IsRejected"/>: a 429 against it is transient and belongs to the retry layer.
    /// </summary>
    public ProviderThrottle? Throttle { get; init; }

    /// <summary>True when a spending window was reported, i.e. the account is on a subscription rather than an API key.</summary>
    public bool HasWindows => FiveHourUtilization is not null
        || WeeklyUtilization is not null
        || FiveHour != RateLimitStatus.Unknown
        || Weekly != RateLimitStatus.Unknown;
}

/// <summary>
/// A rate limit with a minute-scale horizon, as reported by the generic <c>x-ratelimit-*</c> headers: how many requests
/// and tokens the current period still allows. All fields are optional
/// because a response may report only one of them.
/// </summary>
public sealed record ProviderThrottle(
    int? RequestLimit,
    int? RequestRemaining,
    DateTimeOffset? RequestResetAt,
    int? TokenLimit,
    int? TokenRemaining,
    DateTimeOffset? TokenResetAt)
{
    /// <summary>Whether anything about the request limit was reported.</summary>
    public bool HasRequests => RequestLimit is not null || RequestRemaining is not null;

    /// <summary>Whether anything about the token limit was reported.</summary>
    public bool HasTokens => TokenLimit is not null || TokenRemaining is not null;
}

public sealed class ProviderException(string message, bool retryable, int? statusCode = null, Exception? inner = null)
    : Exception(message, inner)
{
    public bool Retryable { get; } = retryable;
    public int? StatusCode { get; } = statusCode;

    /// <summary>
    /// The request (or the body read) produced no byte at all before the idle window ran out: the headers never arrived, or
    /// the stream answered headers and then stayed silent. Set by <c>HttpChatProvider</c> for that silence only — never for a
    /// refused status, a dropped stream or a body read that had already received bytes — because silence is the one outcome
    /// that says nothing: the idle window is the whole request's allowance for it, not each attempt's, so the retry layer
    /// does not pay for the same silence on every attempt (that used to mean a full window per attempt and a turn that still
    /// produced nothing). Every other failure answered something, so it keeps its normal ladder.
    /// </summary>
    public bool HeaderTimeout { get; init; }

    /// <summary>
    /// The provider refused a request because an attached image/media item exceeded its own limit; unlike a context overflow,
    /// a text-only retry can succeed immediately.
    /// </summary>
    public bool MediaLimit { get; init; }

    /// <summary>
    /// The usage windows the failed response reported, when it reported any. An exhausted quota is usually a 429 whose only
    /// machine-readable evidence is this reading, so the failure path keeps it.
    /// </summary>
    public ProviderRateLimit? RateLimit { get; init; }
}

public sealed record NativeCompactionResult(
    string WindowJson,
    bool IsReplacement,
    TokenUsage Usage,
    string? ResponseId = null);

/// <summary>
/// A provider adapter that can compact its own context window. The result's <see cref="NativeCompactionResult.WindowJson"/>
/// is opaque to Core and only replayed by the same provider format/model.
/// </summary>
public interface INativeCompactionProvider
{
    /// <summary>Whether this route supports native compaction by the trigger or endpoint mechanism.</summary>
    bool SupportsNativeCompaction(bool trigger);

    /// <summary>
    /// Runs one native compaction request against the provider's own endpoint or trigger. <paramref name="onEvent"/>
    /// receives the retrying layer's wait notifications (<see cref="BudgetWait"/>, <see cref="RetryWait"/>) before it sleeps.
    /// </summary>
    Task<NativeCompactionResult> CompactNativelyAsync(
        ChatRequest request,
        bool trigger,
        Action<ChatStreamEvent>? onEvent,
        CancellationToken ct);
}

public interface IChatProvider
{
    string Id { get; }
    /// <summary>Streams one assistant turn; the final event is always <see cref="MessageCompleted"/>.</summary>
    IAsyncEnumerable<ChatStreamEvent> StreamAsync(ChatRequest request, CancellationToken ct);
}

public sealed record ProviderConfig(
    string Id,
    string Kind,
    string BaseUrl,
    string? ApiKey,
    IReadOnlyDictionary<string, string>? Headers = null,
    ProviderAuthStyle AuthStyle = ProviderAuthStyle.Default,
    GoogleWire? Google = null);

/// <summary>
/// What turns a Google provider into a Vertex AI one. The two are the same wire protocol — the same body, the same
/// <c>x-goog-api-key</c> credential, the same streaming envelopes — and differ only in host and path prefix, which these two
/// values decide: <c>https://{location}-aiplatform.googleapis.com/v1/projects/{project}/locations/{location}/publishers/google</c>.
/// The Gemini API provider carries none, so its base URL is the whole address.
/// </summary>
/// <param name="Project">The Google Cloud project the requests bill to.</param>
/// <param name="Location">The region its model endpoints live in, e.g. <c>us-central1</c> or <c>global</c>.</param>
public sealed record GoogleWire(string Project, string Location);

/// <summary>
/// How the credential travels on the wire. <see cref="Default"/> is each protocol's own convention (Anthropic's
/// <c>x-api-key</c>, OpenAI-compatible's bearer token); <see cref="BearerOnly"/> is what an OAuth or Copilot credential
/// needs even on a protocol that would otherwise use a key header; <see cref="None"/> means the caller put everything it
/// wants into <see cref="ProviderConfig.Headers"/>, which is how a gateway with its own auth scheme is reached.
/// </summary>
public enum ProviderAuthStyle { Default, BearerOnly, None }
