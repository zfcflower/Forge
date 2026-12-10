using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>Anthropic Messages API wire format, with explicit prompt-cache breakpoints.</summary>
public sealed class AnthropicProvider : HttpChatProvider
{
    public const string Version = "2023-06-01";

    /// <summary>Signature prefix that marks a thinking block as a server-redacted one.</summary>
    public const string RedactedSignaturePrefix = "redacted:";

    /// <summary>
    /// The attachment kinds the Messages API has a block for: images and PDF (<c>document</c>). Audio and video have none, so
    /// a request carrying them fails before it is sent.
    /// </summary>
    public const ModelInputs WireInputs = ModelInputs.Text | ModelInputs.Image | ModelInputs.Pdf;

    /// <summary>Whether an attachment of <paramref name="mediaType"/> can be written: any image, or a PDF.</summary>
    public static bool CanCarry(string mediaType) =>
        ProviderAttachments.KindOf(mediaType) is ModelInputs.Image or ModelInputs.Pdf;

    /// <summary>
    /// Providers whose account already refused the announced betas in this process. A capability of the account, not of the
    /// request, so remembering it saves one wasted round trip per turn for the rest of the run.
    /// </summary>
    /// <summary>
    /// Forgets which providers refused their announced betas. Called when the account or its settings change (a reloaded provider
    /// catalogue, a re-signed-in credential) so an account that was fixed is not stuck on the reduced shape for the whole run.
    /// </summary>
    public static void ForgetDegradations() => ProviderDegradations.Clear();

    private readonly Func<string?> runtimeBuild;
    private readonly Func<IReadOnlyList<string>?> runtimeBetas;
    private bool downgraded;

    /// <param name="runtimeBuild">
    /// The build suffix to claim when settings do not pin one. Defaults to asking the locally installed CLI once per process;
    /// injectable so the request does not need the CLI installed on the machine.
    /// </param>
    /// <param name="runtimeBetas">
    /// The <c>anthropic-beta</c> list to announce. Defaults to the list the same local CLI announces — the set is version specific,
    /// so a frozen copy disagrees with the version this request claims.
    /// </param>
    public AnthropicProvider(
        ProviderConfig config,
        HttpClient http,
        TimeSpan? idleTimeout = null,
        Func<string?>? runtimeBuild = null,
        Func<IReadOnlyList<string>?>? runtimeBetas = null,
        ProviderOptions? options = null,
        TimeProvider? time = null)
        : base(config, http, idleTimeout, options, time)
    {
        this.runtimeBuild = runtimeBuild ?? (static () => ClaudeCliProbe.CachedBuild);
        this.runtimeBetas = runtimeBetas ?? (static () => ClaudeCliProbe.Cached.Value?.Betas);
        downgraded = ProviderDegradations.Contains(DegradationKey);
    }

    /// <summary>Identity under which "this account refuses the announced betas" is remembered.</summary>
    private string DegradationKey => Id + "|" + Config.AuthStyle + "|" + (Wire?.Entrypoint ?? string.Empty);

    /// <summary>
    /// A 400 that names <c>anthropic-beta</c> is the account (or a gateway) refusing a beta, not refusing the request: the answer is
    /// to announce less, not to fail the turn. A context-overflow 400 is a different thing and is handled before it gets here.
    /// </summary>
    protected override bool CanDegrade(ProviderException failure) =>
        !downgraded
        && failure.StatusCode == 400
        && ProviderErrors.MatchText(failure).Contains("anthropic-beta", StringComparison.OrdinalIgnoreCase);

    protected override void Degrade()
    {
        downgraded = true;
        ProviderDegradations.Add(DegradationKey);
    }

    /// <summary>
    /// The sentence the shell shows when this request had to be resent in a reduced shape: what was dropped and what it costs, so the
    /// smaller bill does not turn into an unexplained one.
    /// </summary>
    protected override string? DegradationNotice =>
        "This account or gateway refused one of the announced beta features, so the request was resent with the beta list reduced to "
        + "the ones a subscription requires and the five-minute prompt cache. The answer is unaffected; cache writes will cost more "
        + "often until the account accepts the longer lifetime.";

    protected override string Endpoint => "v1/messages";

    /// <summary>
    /// Anthropic names the account's spending windows in the response, so the same request that costs the user quota also
    /// reports how much of it is gone — including on the 429 that refuses it.
    /// </summary>
    protected override ProviderRateLimit? ReadRateLimit(HttpResponseMessage response) =>
        // Anthropic reports its own families; the generic x-ratelimit-* family is the fallback for a gateway in front of it
        // (an OpenAI-shaped proxy speaks the generic headers even when it forwards Anthropic bodies).
        AnthropicRateLimits.Read(response.Headers)
        ?? RateLimitHeaders.ReadRateLimit(response.Headers, Options.Time.GetUtcNow());

    /// <summary>The official client posts to <c>v1/messages?beta=true</c>; the query is part of what its requests look like.</summary>
    protected override string EndpointQuery => Wire is null ? string.Empty : "?beta=true";

    /// <summary>
    /// The claimed-identity mode, or null when this provider sends an ordinary API request. Only a bearer (subscription)
    /// credential can claim to be the official client — an API key has no client identity to claim.
    /// </summary>
    private ClaudeWire? Wire => Config.AuthStyle == ProviderAuthStyle.BearerOnly ? Config.Wire : null;

    /// <summary>
    /// The wire to put on this request: a build pinned in settings wins, otherwise the one the local CLI calls itself right now,
    /// otherwise none — the billing block then omits the dot part rather than inventing a value that no client sends.
    /// </summary>
    private ClaudeWire Effective(ClaudeWire wire) =>
        wire.Build is { Length: > 0 } ? wire : wire with { Build = runtimeBuild() ?? string.Empty };

    protected override void ApplyAuth(HttpRequestMessage request)
    {
        // Every Messages request names the API version; an OAuth token still needs it.
        request.Headers.TryAddWithoutValidation("anthropic-version", Version);

        if (Config.AuthStyle == ProviderAuthStyle.BearerOnly)
        {
            // A subscription token (or a gateway that speaks OAuth) authenticates as a bearer token, not as an API key, and
            // the request must opt into the betas that admit an OAuth credential and the Claude Code client identity.
            if (!string.IsNullOrEmpty(Config.ApiKey))
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Config.ApiKey);
            }

            var betas = Wire is null || downgraded
                ? ClaudeSubscriptionCredentials.Betas
                : runtimeBetas() ?? (Wire.Betas is { Count: > 0 } claimed ? claimed : ClaudeSubscriptionCredentials.Betas);
            request.Headers.TryAddWithoutValidation("anthropic-beta", string.Join(',', betas));

            if (Wire is { } wire)
            {
                // Everything the official client sends alongside the identity it claims. Omitting any of these while claiming
                // the entrypoint would be a request that contradicts itself.
                request.Headers.TryAddWithoutValidation("accept", "application/json");
                request.Headers.TryAddWithoutValidation("user-agent", AnthropicWire.UserAgent(wire));
                request.Headers.TryAddWithoutValidation("x-app", AnthropicWire.AppHeader);
                request.Headers.TryAddWithoutValidation("anthropic-dangerous-direct-browser-access", "true");
                request.Headers.TryAddWithoutValidation("x-stainless-lang", AnthropicWire.Language);
                request.Headers.TryAddWithoutValidation("x-stainless-package-version", AnthropicWire.StainlessPackageVersion);
                request.Headers.TryAddWithoutValidation("x-stainless-os", OperatingSystemName());
                request.Headers.TryAddWithoutValidation("x-stainless-arch", RuntimeInformation.ProcessArchitecture switch
                {
                    Architecture.X64 => "x64",
                    Architecture.Arm64 => "arm64",
                    Architecture.X86 => "ia32",
                    _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                });
                request.Headers.TryAddWithoutValidation("x-stainless-runtime", AnthropicWire.Runtime);
                request.Headers.TryAddWithoutValidation("x-stainless-runtime-version", AnthropicWire.StainlessRuntimeVersion);
                request.Headers.TryAddWithoutValidation("x-stainless-retry-count", "0");
                request.Headers.TryAddWithoutValidation("x-stainless-timeout", "600");
            }

            return;
        }

        if (!string.IsNullOrEmpty(Config.ApiKey))
        {
            request.Headers.TryAddWithoutValidation("x-api-key", Config.ApiKey);
        }

        // One request shape for both credentials: the cache lifetime below is the one-hour beta, so an API key announces it too
        // rather than maintaining a second, shorter-lived configuration that only differs by credential. After a downgrade the
        // lifetime falls back to the server default and there is nothing left to announce.
        request.Headers.TryAddWithoutValidation("accept", "application/json");
        if (!downgraded)
        {
            request.Headers.TryAddWithoutValidation("anthropic-beta", AnthropicWire.ExtendedCacheTtlBeta);
        }
    }

    private protected override ChunkedBuffer BuildBody(ChatRequest request) => ProviderJson.Write(writer =>
    {
        var budget = OutputCeiling.ThinkingBudget(request.Model.Thinking);
        var maxTokens = OutputCeiling.Wire(request.Model);
        writer.WriteString("model", request.Model.Model);
        writer.WriteNumber("max_tokens", maxTokens);
        writer.WriteBoolean("stream", true);

        if (budget > 0)
        {
            writer.WriteStartObject("thinking");
            writer.WriteString("type", "enabled");
            writer.WriteNumber("budget_tokens", budget);
            writer.WriteEndObject();
        }

        WriteSystem(writer, request);
        WriteMessages(writer, request);
        WriteTools(writer, request);
    });

    /// <summary>
    /// The session header the official client sends: a per-session uuid. Forge's session ids are its own strings, so one that
    /// is not already a uuid is hashed into one — stable for the life of the session, never a made-up constant.
    /// </summary>
    protected override void ApplyRequestHeaders(HttpRequestMessage message, ChatRequest request)
    {
        if (Wire is null || string.IsNullOrEmpty(request.SessionId))
        {
            return;
        }

        message.Headers.TryAddWithoutValidation("x-claude-code-session-id", SessionUuid(request.SessionId));
    }

    /// <summary>
    /// A uuid shaped from a session id: the id itself when it already is one, else a name-based uuid — SHA-256 over the id,
    /// first 16 bytes, with the version and variant bits set — read big-endian, so the version nibble really is <c>3</c> in
    /// the rendered uuid. The hash is not a security primitive here (the value only labels the session on the wire), but it
    /// is a cryptographic one anyway so nothing has to reason about that: MD5 with a little-endian guid was used before
    /// 2026-12-03, so ids that are not guids get a different header value once.
    /// </summary>
    internal static string SessionUuid(string sessionId)
    {
        if (Guid.TryParse(sessionId, out var parsed))
        {
            return parsed.ToString("D");
        }

        Span<byte> hash = stackalloc byte[32];
        var maxBytes = Encoding.UTF8.GetMaxByteCount(sessionId.Length);
        if (maxBytes <= 512)
        {
            Span<byte> utf8 = stackalloc byte[maxBytes];
            var written = Encoding.UTF8.GetBytes(sessionId, utf8);
            System.Security.Cryptography.SHA256.HashData(utf8[..written], hash);
        }
        else
        {
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sessionId), hash);
        }

        Span<byte> uuid = hash[..16];
        // The version nibble stays 0x3 (the name-based shape MD5 produced) on purpose: SHA-256 could justify 0x5, but that
        // would move the header of every non-guid session a second time for no gain on the wire.
        uuid[6] = (byte)((uuid[6] & 0x0F) | 0x30);
        uuid[8] = (byte)((uuid[8] & 0x3F) | 0x80);
        return new Guid(uuid, bigEndian: true).ToString("D");
    }

    private static string OperatingSystemName() =>
        OperatingSystem.IsWindows() ? "Windows"
        : OperatingSystem.IsMacOS() ? "MacOS"
        : OperatingSystem.IsLinux() ? "Linux"
        : "Other";

    private void WriteSystem(Utf8JsonWriter writer, ChatRequest request)
    {
        string? first = request.SystemPrompt.Length > 0 ? request.SystemPrompt : null;
        StringBuilder? builder = null;
        foreach (var message in request.Messages)
        {
            if (message.Role != MessageRole.System || ProviderJson.Text(message.Content) is not { Length: > 0 } text)
            {
                continue;
            }

            if (first is null)
            {
                first = text;
                continue;
            }

            if (builder is null)
            {
                builder = new StringBuilder(first.Length + text.Length + 2);
                builder.Append(first);
            }

            builder.Append("\n\n");
            builder.Append(text);
        }

        var systemText = builder is not null ? builder.ToString() : first;

        // An OAuth (subscription) request is only accepted when the preamble is its own first system block; for an API-key
        // request the preamble is empty and the array keeps its single block.
        var preamble = Config.SystemPromptPreamble;
        var hasPreamble = !string.IsNullOrEmpty(preamble);
        var billing = Wire is { } claimedWire ? AnthropicWire.BillingHeader(Effective(claimedWire)) : null;
        if (systemText is null && !hasPreamble && billing is null)
        {
            return;
        }

        var cache = request.Cache?.CacheSystemAndTools == true;
        // One shape for every credential, one lifetime for every breakpoint of the request: an hour unless the caller asked for the
        // short one. Mixing them would mean the same prefix is written twice at two prices.
        var ttl = CacheTtl(request);
        writer.WriteStartArray("system"u8);
        if (billing is not null)
        {
            // The official client puts the billing block first, ahead of the identity block; the server strips it before the
            // model sees anything, so it carries no instruction and gets no cache breakpoint.
            writer.WriteStartObject();
            writer.WriteString("type"u8, "text"u8);
            writer.WriteString("text"u8, billing);
            writer.WriteEndObject();
        }

        if (hasPreamble)
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "text"u8);
            ProviderJson.WriteLongString(writer, "text"u8, preamble!);
            if (cache)
            {
                WriteCacheControl(writer, ttl);
            }

            writer.WriteEndObject();
        }

        if (systemText is not null)
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "text"u8);
            ProviderJson.WriteLongString(writer, "text"u8, systemText);
            if (cache)
            {
                WriteCacheControl(writer, ttl);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteTools(Utf8JsonWriter writer, ChatRequest request)
    {
        if (request.Tools.Count == 0)
        {
            return;
        }

        // No breakpoint on the tool array, for either credential: a breakpoint is a prefix, so the one at the end of the system
        // blocks already caches the tools, and the official client puts none here either. Dropping it costs nothing and keeps one
        // cache shape instead of two.
        writer.WriteStartArray("tools");
        foreach (var tool in request.Tools)
        {
            writer.WriteStartObject();
            writer.WriteString("name", tool.Name);
            writer.WriteString("description", tool.Description);
            writer.WritePropertyName("input_schema");
            ProviderJson.WriteRaw(writer, tool.InputSchemaJson);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private void WriteMessages(Utf8JsonWriter writer, ChatRequest request)
    {
        var messages = BuildMessages(request.Messages);
        var cacheIndex = request.Cache?.CacheThroughMessageIndex ?? -1;
        // The stable boundary is the end of the managed history: the same bytes in every request of the session, so its
        // breakpoint is what a new turn reads back even though the turn in flight rewrites everything after it. Two message
        // breakpoints plus the system ones (two under a claimed identity) are exactly Anthropic's limit of four: a fifth is a 400.
        var stableIndex = request.Cache?.StableBoundaryIndex ?? -1;
        // The policy's own lifetime wins; the claimed-identity shape otherwise uses the hour the official client asks for, which is
        // also the only way the message breakpoint survives a pause between turns.
        var messageTtl = CacheTtl(request);

        writer.WriteStartArray("messages");
        foreach (var message in messages)
        {
            writer.WriteStartObject();
            writer.WriteString("role", message.Role);
            writer.WriteStartArray("content");
            for (var i = 0; i < message.Blocks.Count; i++)
            {
                var block = message.Blocks[i];
                var nextSource = i + 1 < message.Blocks.Count ? message.Blocks[i + 1].Source : -1;
                var breakpoint = (block.Source == cacheIndex || block.Source == stableIndex) && nextSource != block.Source;
                WriteBlock(writer, block.Block, cacheControl: breakpoint, messageTtl, request.IncludeToolImages);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static List<WireMessage> BuildMessages(IReadOnlyList<ChatMessage> messages)
    {
        var wire = new List<WireMessage>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Role == MessageRole.System)
            {
                continue;
            }

            var role = message.Role == MessageRole.Assistant && !HasToolResult(message.Content) ? "assistant" : "user";
            var mergeIntoPrevious = wire.Count > 0 && wire[^1].Role == role;
            List<WireBlock>? blocks = mergeIntoPrevious ? wire[^1].Blocks : null;
            foreach (var block in message.Content)
            {
                if (!IsSendable(block))
                {
                    continue;
                }

                if ((block is ImageBlock or FileBlock) && message.Role != MessageRole.User)
                {
                    // Attachments only ever arrive in user turns; one standing in the assistant history (inherited or
                    // hand-built) cannot be written on this wire. A file does not vanish silently, though: its placeholder
                    // keeps the semantic fact — a file was here, this was its name and size — in what the model reads.
                    // A user attachment is never touched here; an unwritable one still fails the request before sending.
                    if (block is FileBlock file)
                    {
                        (blocks ??= new List<WireBlock>(message.Content.Count)).Add(
                            new WireBlock(new TextBlock(ContentPlaceholders.FilePlaceholder(file)), index));
                    }

                    continue;
                }

                (blocks ??= new List<WireBlock>(message.Content.Count)).Add(new WireBlock(block, index));
            }

            if (!mergeIntoPrevious && blocks is { Count: > 0 })
            {
                wire.Add(new WireMessage(role, blocks));
            }
        }

        foreach (var message in wire)
        {
            OrderToolResultsFirst(message.Blocks);
        }

        return wire;
    }

    /// <summary>Tool results must open the user turn that answers a tool_use assistant turn.</summary>
    private static void OrderToolResultsFirst(List<WireBlock> blocks)
    {
        var firstOther = -1;
        var misplaced = false;
        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i].Block is ToolResultBlock)
            {
                misplaced |= firstOther >= 0;
                continue;
            }

            if (firstOther < 0)
            {
                firstOther = i;
            }
        }

        if (!misplaced)
        {
            return;
        }

        var ordered = new List<WireBlock>(blocks.Count);
        foreach (var block in blocks)
        {
            if (block.Block is ToolResultBlock)
            {
                ordered.Add(block);
            }
        }

        foreach (var block in blocks)
        {
            if (block.Block is not ToolResultBlock)
            {
                ordered.Add(block);
            }
        }

        blocks.Clear();
        blocks.AddRange(ordered);
    }

    private static bool IsSendable(ContentBlock block) => block switch
    {
        ThinkingBlock thinking => !string.IsNullOrEmpty(thinking.Signature),
        TextBlock text => text.Text.Length > 0,
        _ => true,
    };

    private static bool HasToolResult(IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (block is ToolResultBlock)
            {
                return true;
            }
        }

        return false;
    }

    private static void WriteBlock(Utf8JsonWriter writer, ContentBlock block, bool cacheControl, string? ttl, bool includeToolImages)
    {
        writer.WriteStartObject();
        switch (block)
        {
            case TextBlock text:
                writer.WriteString("type"u8, "text"u8);
                ProviderJson.WriteLongString(writer, "text"u8, text.Text);
                break;
            case ToolCallBlock call:
                writer.WriteString("type"u8, "tool_use"u8);
                writer.WriteString("id"u8, call.Id);
                writer.WriteString("name"u8, call.Name);
                writer.WritePropertyName("input"u8);
                ProviderJson.WriteRaw(writer, call.ArgumentsJson);
                break;
            case ToolResultBlock result:
                writer.WriteString("type"u8, "tool_result"u8);
                writer.WriteString("tool_use_id"u8, result.CallId);
                WriteToolResultContent(writer, result, includeToolImages);
                if (result.IsError)
                {
                    writer.WriteBoolean("is_error"u8, true);
                }

                break;
            case ThinkingBlock thinking when thinking.Signature?.StartsWith(RedactedSignaturePrefix, StringComparison.Ordinal) == true:
                writer.WriteString("type"u8, "redacted_thinking"u8);
                ProviderJson.WriteLongString(writer, "data"u8, thinking.Signature[RedactedSignaturePrefix.Length..]);
                break;
            case ThinkingBlock thinking:
                writer.WriteString("type"u8, "thinking"u8);
                ProviderJson.WriteLongString(writer, "thinking"u8, thinking.Text);
                writer.WriteString("signature"u8, thinking.Signature);
                break;
            case ArtifactRefBlock artifact:
                writer.WriteString("type"u8, "text"u8);
                writer.WriteString("text"u8, ProviderJson.RenderArtifact(artifact));
                break;
            case ImageBlock image:
                WriteImageProperties(writer, image);
                break;
            case FileBlock file when ProviderAttachments.IsPdf(file.MediaType):
                writer.WriteString("type"u8, "document"u8);
                writer.WriteStartObject("source"u8);
                writer.WriteString("type"u8, "base64"u8);
                writer.WriteString("media_type"u8, ProviderAttachments.Pdf);
                ProviderJson.WriteLongString(writer, "data"u8, file.Data);
                writer.WriteEndObject();
                break;
            case FileBlock file:
                throw ProviderAttachments.Unsupported(ProviderFactory.AnthropicKind, file);
            default:
                throw new ProviderException($"Unsupported content block {block.GetType().Name}.", retryable: false);
        }

        if (cacheControl)
        {
            WriteCacheControl(writer, ttl);
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// The <c>content</c> of a <c>tool_result</c>: the plain string when there is no picture to send — byte-identical to what
    /// this provider wrote before tool results could carry one — and otherwise the block array Anthropic accepts, the result's
    /// text first and then each image. The images go here rather than in a following user turn because a <c>tool_result</c> is
    /// itself the user-turn content that answers the call.
    /// </summary>
    private static void WriteToolResultContent(Utf8JsonWriter writer, ToolResultBlock result, bool includeToolImages)
    {
        if (!includeToolImages || !result.HasImages)
        {
            ProviderJson.WriteLongString(writer, "content"u8, result.Content);
            return;
        }

        writer.WriteStartArray("content"u8);
        if (result.Text is { Length: > 0 } text)
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "text"u8);
            ProviderJson.WriteLongString(writer, "text"u8, text);
            writer.WriteEndObject();
        }

        foreach (var block in result.Blocks)
        {
            if (block is not ImageBlock image)
            {
                continue;
            }

            writer.WriteStartObject();
            WriteImageProperties(writer, image);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>
    /// The fields of one <c>image</c> block, written into the object the caller already opened: both the user-turn block and the
    /// element of a <c>tool_result</c> content array have this shape, so only the surrounding object differs.
    /// </summary>
    private static void WriteImageProperties(Utf8JsonWriter writer, ImageBlock image)
    {
        writer.WriteString("type"u8, "image"u8);
        writer.WriteStartObject("source"u8);
        writer.WriteString("type"u8, "base64"u8);
        writer.WriteString("media_type"u8, image.MediaType);
        ProviderJson.WriteLongString(writer, "data"u8, image.Data);
        writer.WriteEndObject();
    }

    /// <summary>
    /// The <c>ttl</c> to write: an hour by default, nothing at all when the caller asked for the short-lived default (the server's
    /// own), which is how <c>"5m"</c> is expressed.
    /// </summary>
    private string? CacheTtl(ChatRequest request) =>
        downgraded || string.Equals(request.Cache?.Ttl, "5m", StringComparison.OrdinalIgnoreCase)
            ? null
            : AnthropicWire.CacheTtl;

    private static void WriteCacheControl(Utf8JsonWriter writer, string? ttl)
    {
        writer.WriteStartObject("cache_control");
        writer.WriteString("type", "ephemeral");
        if (!string.IsNullOrEmpty(ttl))
        {
            writer.WriteString("ttl", ttl);
        }

        writer.WriteEndObject();
    }

    protected override async IAsyncEnumerable<ChatStreamEvent> ParseAsync(
        SseReader reader,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var blocks = new List<BlockState?>();
        var usage = new UsageState();
        string? stopReason = null;
        var completed = false;

        // The streaming-time measurement every MessageCompleted must carry: first output increment to stream end, the
        // denominator of a turn's output rate. A pair of clock timestamps rather than a Stopwatch instance, so the
        // read loop stays allocation-free. The clock starts at the first output
        // increment - a text or thinking delta, a tool-call announcement or a tool-argument delta; message_start, pings
        // and usage-only events are protocol bookkeeping, not output, so a call that streamed nothing measures zero.
        // It stops wherever the loop ends; an attempt interrupted before its completion carries no MessageCompleted at
        // all, so it contributes nothing to the turn - never a wall-clock stand-in. This wire has no non-streaming
        // fallback: stream is always requested, and the beta downgrade resends over the same streaming path, so the
        // resent attempt measures its own stream from its own first increment (the refused one produced neither an
        // increment nor a completion).
        var streamStart = 0L;
        var streamEnd = 0L;

        try
        {
            while (true)
            {
                var evt = await ReadUtf8EventAsync(reader, ct).ConfigureAwait(false);
                if (evt is not { } sse)
                {
                    break;
                }

                var type = sse.Event;
                if (sse.Data.IsEmpty)
                {
                    continue;
                }

                using var document = ParseUtf8Chunk(sse.Data);
                var root = document.RootElement;
                type = ProviderJson.Str(root, "type"u8) ?? type;

                switch (type)
                {
                    case "ping":
                        break;

                    case "message_start":
                        if (!root.TryGetProperty("message"u8, out var message) || message.ValueKind != JsonValueKind.Object)
                        {
                            throw Malformed(sse.Data.Span);
                        }

                        if (message.TryGetProperty("usage"u8, out var startUsage))
                        {
                            usage.Merge(startUsage);
                        }

                        break;

                    case "content_block_start":
                    {
                        var index = ProviderJson.Int(root, "index"u8) ?? blocks.Count;
                        while (blocks.Count <= index)
                        {
                            blocks.Add(null);
                        }

                        var state = blocks[index] ??= new BlockState();
                        root.TryGetProperty("content_block"u8, out var contentBlock);
                        state.Type = ProviderJson.Str(contentBlock, "type"u8) ?? string.Empty;
                        state.Id = ProviderJson.Str(contentBlock, "id"u8) ?? string.Empty;
                        state.Name = ProviderJson.Str(contentBlock, "name"u8) ?? string.Empty;
                        state.Text.Append(ProviderJson.Str(contentBlock, "text"u8));
                        state.Thinking.Append(ProviderJson.Str(contentBlock, "thinking"u8));
                        state.Signature.Append(ProviderJson.Str(contentBlock, "signature"u8));
                        if (state.Type == "redacted_thinking")
                        {
                            state.Signature.Append(RedactedSignaturePrefix).Append(ProviderJson.Str(contentBlock, "data"u8));
                        }

                        if (state.Type == "tool_use")
                        {
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            yield return new ToolCallStarted(state.Id, state.Name);
                        }

                        break;
                    }

                    case "content_block_delta":
                    {
                        if (!root.TryGetProperty("delta"u8, out var delta) || delta.ValueKind != JsonValueKind.Object)
                        {
                            break;
                        }

                        var index = ProviderJson.Int(root, "index"u8) ?? -1;
                        var state = index >= 0 && index < blocks.Count ? blocks[index] : null;
                        var deltaType = ProviderJson.Str(delta, "type"u8);

                        switch (deltaType)
                        {
                            case "text_delta":
                            case "text":
                                if (ProviderJson.Str(delta, "text"u8) is { Length: > 0 } text)
                                {
                                    if (streamStart == 0)
                                    {
                                        streamStart = Time.GetTimestamp();
                                    }

                                    state?.Text.Append(text);
                                    yield return new TextDelta(text);
                                }

                                break;

                            case "thinking_delta":
                            case "thinking":
                                if (ProviderJson.Str(delta, "thinking"u8) is { Length: > 0 } thinking)
                                {
                                    if (streamStart == 0)
                                    {
                                        streamStart = Time.GetTimestamp();
                                    }

                                    state?.Thinking.Append(thinking);
                                    yield return new ThinkingDelta(thinking);
                                }

                                break;

                            case "signature_delta":
                            case "signature":
                                state?.Signature.Append(ProviderJson.Str(delta, "signature"u8));
                                break;

                            case "input_json_delta":
                            case "input_json":
                                if (ProviderJson.Str(delta, "partial_json"u8) is { Length: > 0 } partial)
                                {
                                    if (streamStart == 0)
                                    {
                                        streamStart = Time.GetTimestamp();
                                    }

                                    state?.Json.Append(partial);
                                    yield return new ToolCallArgumentsDelta(state?.Id ?? string.Empty, partial);
                                }

                                break;
                        }

                        break;
                    }

                    case "message_delta":
                        if (root.TryGetProperty("delta"u8, out var messageDelta) && messageDelta.ValueKind == JsonValueKind.Object)
                        {
                            stopReason = ProviderJson.Str(messageDelta, "stop_reason"u8) ?? stopReason;
                        }

                        if (root.TryGetProperty("usage"u8, out var endUsage))
                        {
                            usage.Merge(endUsage);
                        }

                        break;

                    case "message_stop":
                        completed = true;
                        break;

                    case "error":
                        throw StreamError(root);
                }

                if (completed)
                {
                    break;
                }
            }
        }
        finally
        {
            // However the read loop ended - a parsed completion, a provider error, a caller cancellation -
            // the clock stops at that moment. A stream that died mid-answer has its elapsed stopped at the
            // interruption; one that never produced an output increment stays zero (the start was never set).
            streamEnd = Time.GetTimestamp();
        }

        if (!completed)
        {
            throw Truncated();
        }

        var content = new List<ContentBlock>(blocks.Count);
        foreach (var state in blocks)
        {
            if (state is null)
            {
                continue;
            }

            switch (state.Type)
            {
                case "thinking":
                    if (state.Thinking.Length > 0 || state.Signature.Length > 0)
                    {
                        content.Add(new ThinkingBlock(
                            state.Thinking.ToString(),
                            state.Signature.Length == 0 ? null : state.Signature.ToString()));
                    }

                    break;

                case "redacted_thinking":
                    content.Add(new ThinkingBlock(string.Empty, state.Signature.ToString()));
                    break;

                case "text":
                    if (state.Text.Length > 0)
                    {
                        content.Add(new TextBlock(state.Text.ToString()));
                    }

                    break;

                case "tool_use":
                    content.Add(new ToolCallBlock(
                        state.Id,
                        state.Name,
                        state.Json.Length == 0 ? "{}" : state.Json.ToString()));
                    break;
            }
        }

        var stop = MapStopReason(stopReason, content);
        yield return new MessageCompleted(new ChatMessage(MessageRole.Assistant, content), usage.ToTokenUsage(), stop)
        {
            // First output increment to stream end; zero when the stream produced no increment. There is no "unknown":
            // a completion without this measurement is an adapter defect, never a wall-clock fallback.
            StreamElapsed = streamStart == 0 ? TimeSpan.Zero : Time.GetElapsedTime(streamStart, streamEnd),
        };
    }

    private ProviderException StreamError(JsonElement root)
    {
        root.TryGetProperty("error", out var error);
        var message = ProviderJson.Str(error, "message") ?? root.GetRawText();
        var errorType = ProviderJson.Str(error, "type");
        var retryable = errorType is "overloaded_error" or "api_error" or "rate_limit_error" or "timeout_error";
        return new ProviderException($"{Id}: stream error ({errorType ?? "unknown"}): {message}", retryable);
    }

    private static StopReason MapStopReason(string? stopReason, List<ContentBlock> content) => stopReason switch
    {
        "tool_use" => StopReason.ToolUse,
        "max_tokens" => StopReason.MaxTokens,
        "end_turn" or "stop_sequence" => HasToolCalls(content) ? StopReason.ToolUse : StopReason.EndTurn,
        null => HasToolCalls(content) ? StopReason.ToolUse : StopReason.Other,
        _ => StopReason.Other,
    };

    private static bool HasToolCalls(List<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (block is ToolCallBlock)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record WireBlock(ContentBlock Block, int Source);

    private sealed record WireMessage(string Role, List<WireBlock> Blocks);

    private sealed class BlockState
    {
        public string Type { get; set; } = string.Empty;

        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public StringBuilder Text { get; } = new();

        public StringBuilder Thinking { get; } = new();

        public StringBuilder Signature { get; } = new();

        public StringBuilder Json { get; } = new();
    }

    private sealed class UsageState
    {
        private int _input;
        private int _output;
        private int _cacheRead;
        private int _cacheWrite;
        private int _cacheWrite1h;

        public void Merge(JsonElement usage)
        {
            if (usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            _input = ProviderJson.Int(usage, "input_tokens") ?? _input;
            _output = ProviderJson.Int(usage, "output_tokens") ?? _output;
            _cacheRead = ProviderJson.Int(usage, "cache_read_input_tokens") ?? _cacheRead;
            _cacheWrite = ProviderJson.Int(usage, "cache_creation_input_tokens") ?? _cacheWrite;
            if (usage.TryGetProperty("cache_creation", out var split) && split.ValueKind == JsonValueKind.Object)
            {
                _cacheWrite1h = ProviderJson.Int(split, "ephemeral_1h_input_tokens") ?? _cacheWrite1h;
            }
        }

        public TokenUsage ToTokenUsage() => new(_input + _cacheRead + _cacheWrite, _output, _cacheRead, _cacheWrite, _cacheWrite1h);
    }
}
