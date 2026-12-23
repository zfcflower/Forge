using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>OpenAI Chat Completions wire format; also covers the compatible third-party servers.</summary>
public sealed class OpenAiCompatibleProvider : HttpChatProvider
{
    private const string StopReasonProperty = "finish_reason";

    /// <summary>
    /// What Gemini accepts in place of a thought signature it never issued. The harness synthesises tool calls itself (a
    /// <c>run_code</c> inner call) and a call read back from a session stored before signatures were kept has none either;
    /// without this the strict validator rejects the whole request with 400. It costs the reasoning of that one step, which a
    /// synthesised call never had.
    /// </summary>
    private const string MissingSignature = "skip_thought_signature_validator";

    /// <summary>
    /// The line above the images of a tool result: this protocol's tool message is text-only, so the pictures follow in their own
    /// user turn and need one sentence saying what they are. Never shown to the user — it is model input.
    /// </summary>
    private const string ToolImagesFollowUp = "Images returned by the tool calls above.";

    private readonly bool sendPromptCacheKey;
    private readonly bool sendPromptCacheRetention;
    private readonly bool sendConversationCacheHeader;
    private readonly bool sendInteractionId;
    private bool downgraded;

    /// <summary>This endpoint refused <c>prompt_cache_retention</c> alone (a model without the long lifetime); the key survives.</summary>
    private bool retentionDegraded;

    /// <summary>This endpoint refused the output cap; the process remembers it so later requests do not repeat the refusal.</summary>
    private bool capDegraded;

    /// <summary>This endpoint refused <c>reasoning_content</c> on tool-call history; the process remembers it.</summary>
    private bool reasoningDegraded;

    /// <summary>True when the most recent serialized request body actually emitted at least one <c>reasoning_content</c> field.</summary>
    private bool lastRequestSentReasoning;

    /// <summary>Set by <see cref="CanDegrade"/> when the refusal named the output cap rather than a cache field.</summary>
    private bool refusedCap;

    /// <summary>Set by <see cref="CanDegrade"/> when the refusal named the retention and nothing else of the cache fields.</summary>
    private bool refusedRetention;

    /// <summary>Set by <see cref="CanDegrade"/> when the refusal named <c>reasoning_content</c> and nothing else.</summary>
    private bool refusedReasoning;

    /// <summary>Identity under which "this endpoint refused the output cap" is remembered, apart from the cache fields' key.</summary>
    private string CapDegradationKey => Id + "|cap|" + Config.BaseUrl;

    /// <summary>Identity under which "this endpoint refused the retention" is remembered, apart from the cache fields' key.</summary>
    private string RetentionDegradationKey => Id + "|retention|" + Config.BaseUrl;

    /// <summary>Identity under which "this endpoint refused <c>reasoning_content</c>" is remembered.</summary>
    private string ReasoningDegradationKey => Id + "|reasoning|" + Config.BaseUrl;

    /// <summary>
    /// The attachment kinds Chat Completions has a content part for: images (<c>image_url</c>), PDF (<c>file</c>) and audio
    /// (<c>input_audio</c>, wav or mp3 only). Video has none, so a request carrying it fails before it is sent.
    /// </summary>
    public const ModelInputs WireInputs = ModelInputs.Text | ModelInputs.Image | ModelInputs.Pdf | ModelInputs.Audio;

    /// <summary>Whether an attachment of <paramref name="mediaType"/> can be written: any image, a PDF, wav or mp3 audio.</summary>
    public static bool CanCarry(string mediaType) => ProviderAttachments.KindOf(mediaType) switch
    {
        ModelInputs.Image or ModelInputs.Pdf => true,
        ModelInputs.Audio => ProviderAttachments.AudioFormat(mediaType) is not null,
        _ => false,
    };

    public OpenAiCompatibleProvider(
        ProviderConfig config,
        HttpClient http,
        TimeSpan? idleTimeout = null,
        ProviderOptions? options = null,
        TimeProvider? time = null)
        : base(config, http, idleTimeout, options, time)
    {
        var knobs = options ?? ProviderOptions.Default;
        // Nothing is suppressed by host any more: the knobs the host asked for are the knobs that are sent, and an endpoint
        // that refuses one answers 400, which the one-shot downgrade below turns into "send less for this endpoint". Measured
        // 2026-11-27: DeepSeek accepts prompt_cache_key and prompt_cache_retention and ignores both; the opencode gateway
        // accepts both (prompt_cache_key only partitions its cache namespace).
        sendPromptCacheKey = knobs.SendPromptCacheKey;
        sendPromptCacheRetention = knobs.SendPromptCacheRetention;
        sendConversationCacheHeader = knobs.SendConversationCacheHeader;
        sendInteractionId = knobs.SendInteractionId;
        downgraded = ProviderDegradations.Contains(DegradationKey);
        retentionDegraded = ProviderDegradations.Contains(RetentionDegradationKey);
        capDegraded = ProviderDegradations.Contains(CapDegradationKey);
        reasoningDegraded = ProviderDegradations.Contains(ReasoningDegradationKey);
    }

    /// <summary>Identity under which "this endpoint refused the cache fields" is remembered for the rest of the process.</summary>
    private string DegradationKey => Id + "|chat|" + Config.BaseUrl;

    /// <summary>
    /// Whether this endpoint issues Gemini's thought signature with a tool call and verifies it on the way back
    /// (<c>extra_content.google.thought_signature</c>). Read off the endpoint rather than the history on purpose: a stored
    /// call from before signatures were kept still has to be replayable, and a session that moved to another provider must
    /// not be handed Google's field — a strict gateway rejects an unknown one.
    /// </summary>
    private bool SignsToolCalls =>
        Uri.TryCreate(Config.BaseUrl, UriKind.Absolute, out var endpoint)
        && (endpoint.Host.Equals("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase)
            || endpoint.Host.EndsWith(".googleapis.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A 400 naming one of the cache knobs means this model or gateway does not know it: the answer is to send less, not to
    /// fail the turn. Both families count — the body fields and the cache headers a strict gateway can refuse just the same. A
    /// refusal that names only the retention drops only it: the key is written ahead of it, so a validator that reported the
    /// first unknown field would have named the key; a gateway that then refuses the key gets the second resend.
    /// </summary>
    protected override bool CanDegrade(ProviderException failure)
    {
        if (failure.StatusCode != 400)
        {
            return false;
        }

        // Both halves count: a field named in `error.param` lives only in the body, one named in the sentence lives there.
        var text = ProviderErrors.MatchText(failure);
        refusedCap = !capDegraded
                     && (text.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase)
                         || text.Contains("max_tokens", StringComparison.OrdinalIgnoreCase));
        var namesRetention = !retentionDegraded && text.Contains("prompt_cache_retention", StringComparison.OrdinalIgnoreCase);
        var namesOther = !downgraded
                         && (text.Contains("prompt_cache_key", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("x-grok-conv-id", StringComparison.OrdinalIgnoreCase)
                             || text.Contains("X-Interaction-Id", StringComparison.OrdinalIgnoreCase));
        var namesReasoning = lastRequestSentReasoning
                             && !reasoningDegraded
                             && text.Contains("reasoning_content", StringComparison.OrdinalIgnoreCase)
                             && !IsMissingFieldError(text);
        refusedRetention = !refusedCap && namesRetention && !namesOther;
        refusedReasoning = !refusedCap && !namesRetention && !namesOther && namesReasoning;
        return refusedCap || namesRetention || namesOther || refusedReasoning;
    }

    private static bool IsMissingFieldError(string text) =>
        text.Contains("missing", StringComparison.OrdinalIgnoreCase)
        || text.Contains("required", StringComparison.OrdinalIgnoreCase)
        || text.Contains("must be", StringComparison.OrdinalIgnoreCase)
        || text.Contains("must provide", StringComparison.OrdinalIgnoreCase)
        || text.Contains("cannot be empty", StringComparison.OrdinalIgnoreCase);

    protected override void Degrade()
    {
        if (refusedCap)
        {
            // A gateway that does not know the field keeps the cache knobs it did accept: only the cap goes.
            capDegraded = true;
            ProviderDegradations.Add(CapDegradationKey);
            return;
        }

        if (refusedRetention)
        {
            retentionDegraded = true;
            ProviderDegradations.Add(RetentionDegradationKey);
            return;
        }

        if (refusedReasoning)
        {
            reasoningDegraded = true;
            ProviderDegradations.Add(ReasoningDegradationKey);
            return;
        }

        downgraded = true;
        ProviderDegradations.Add(DegradationKey);
    }

    protected override string? DegradationNotice => refusedCap
        ? "This model or gateway refused the output cap, so the request was resent without it. The answer is unaffected; "
          + "the output reserve falls back to 20% of the window until the pin is cleared."
        : refusedRetention
            ? "This model or gateway refused the prompt-cache retention, so the request was resent without it. The answer is "
              + "unaffected; the cache then lives as long as the provider's default."
            : refusedReasoning
                ? "This model or gateway refused reasoning_content on tool-call history, so the request was resent without it. "
                  + "The answer is unaffected."
                : "This model or gateway refused the prompt-cache fields or headers, so the request was resent without them. The answer is unaffected; "
                  + "caching is then whatever the provider does on its own.";

    /// <summary>
    /// The retention this request asks for, or null when it should not be sent: <c>in_memory</c> is the short lifetime (the default
    /// anyway), <c>24h</c> the long one, which is how a five-to-sixty-minute pause is bridged on this vendor.
    /// </summary>
    private string? CacheRetention(ChatRequest request)
    {
        if (!sendPromptCacheRetention || downgraded || retentionDegraded)
        {
            return null;
        }

        return string.Equals(request.Cache?.Ttl, "5m", StringComparison.OrdinalIgnoreCase) ? "in_memory" : "24h";
    }

    protected override void ApplyRequestHeaders(HttpRequestMessage message, ChatRequest request)
    {
        if (downgraded)
        {
            return;
        }

        // Both headers are per-conversation cache keys, not credentials: the routing key (the lineage root) is exactly what they want,
        // so a handover or fork keeps hitting the same entries. Not a claim of identity, so they apply whatever the credential.
        var conversation = string.IsNullOrEmpty(request.CacheRoutingKey) ? request.SessionId : request.CacheRoutingKey;
        if (string.IsNullOrEmpty(conversation))
        {
            return;
        }

        // xAI: raises the automatic cache's hit rate.
        if (sendConversationCacheHeader)
        {
            message.Headers.TryAddWithoutValidation("x-grok-conv-id", conversation);
        }

        // GitHub Copilot: the header its API keys the prompt cache on.
        if (sendInteractionId)
        {
            message.Headers.TryAddWithoutValidation("X-Interaction-Id", conversation);
        }
    }

    protected override string Endpoint => "chat/completions";

    protected override void ApplyAuth(HttpRequestMessage request)
    {
        if (Config.AuthStyle == ProviderAuthStyle.None)
        {
            // A gateway with its own auth scheme: the caller's headers are the only credential.
            return;
        }

        var apiKey = Config.ApiKey;
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
    }

    private protected override ChunkedBuffer BuildBody(ChatRequest request) => ProviderJson.Write(writer =>
    {
        ProviderJson.RejectNativeCompaction(request.Messages, ProviderFactory.OpenAiCompatibleKind);
        var signsToolCalls = SignsToolCalls;
        writer.WriteString("model", request.Model.Model);

        if (request.Model.MaxOutputTokens is { } maxOutputTokens && !capDegraded)
        {
            writer.WriteNumber("max_completion_tokens", maxOutputTokens);
        }

        if (MapReasoningEffort(request.Model.Thinking) is { } effort)
        {
            writer.WriteString("reasoning_effort", effort);
        }

        writer.WriteBoolean("stream", true);
        writer.WriteStartObject("stream_options");
        writer.WriteBoolean("include_usage", true);
        writer.WriteEndObject();

        if (sendPromptCacheKey && !downgraded && !string.IsNullOrEmpty(request.CacheRoutingKey))
        {
            writer.WriteString("prompt_cache_key", request.CacheRoutingKey);
        }

        if (CacheRetention(request) is { } retention)
        {
            writer.WriteString("prompt_cache_retention", retention);
        }

        lastRequestSentReasoning = false;
        writer.WriteStartArray("messages");
        lastRequestSentReasoning = WriteMessages(writer, request, signsToolCalls, !reasoningDegraded);
        writer.WriteEndArray();

        if (request.Tools.Count > 0)
        {
            WriteTools(writer, request.Tools);
        }
    });

    private static bool WriteMessages(Utf8JsonWriter writer, ChatRequest request, bool signsToolCalls, bool sendReasoning)
    {
        if (!string.IsNullOrEmpty(request.SystemPrompt))
        {
            writer.WriteStartObject();
            writer.WriteString("role"u8, "system"u8);
            ProviderJson.WriteLongString(writer, "content"u8, request.SystemPrompt);
            writer.WriteEndObject();
        }

        var sentReasoning = false;
        var messages = LowerSystemUpdates(request.Messages, request.NativeSystemUpdates);
        for (var i = 0; i < messages.Count; i++)
        {
            var role = messages[i].Role;
            if (role == MessageRole.System)
            {
                WritePlain(writer, "system", ProviderJson.Text(messages[i].Content) ?? string.Empty);
                continue;
            }

            var end = i;
            while (end + 1 < messages.Count && messages[end + 1].Role == role)
            {
                end++;
            }

            if (role == MessageRole.Tool)
            {
                WriteToolResults(writer, messages, i, end, request.IncludeToolImages);
            }
            else if (WriteMerged(writer, role, messages, i, end, request.IncludeToolImages, signsToolCalls, sendReasoning))
            {
                sentReasoning = true;
            }

            i = end;
        }

        return sentReasoning;
    }

    /// <summary>
    /// Lowers chronological system updates: a native <c>system</c> message when the model's catalog entry declares
    /// <c>systemUpdates</c>, otherwise wrapped <c>&lt;system-update&gt;</c> user text (the Chat Completions default, since
    /// generic compatible endpoints need not accept a mid-conversation system role). Like OpenCode's lowering, an update
    /// arriving while an assistant tool call still awaits its result is held until the tool results have been written.
    /// Native update text is defused before it enters a privileged system message; wrapped text is XML-escaped.
    /// </summary>
    private static IReadOnlyList<ChatMessage> LowerSystemUpdates(IReadOnlyList<ChatMessage> messages, bool native)
    {
        var hasSystem = false;
        for (var index = 0; index < messages.Count; index++)
        {
            if (messages[index].Role == MessageRole.System)
            {
                hasSystem = true;
                break;
            }
        }

        if (!hasSystem)
        {
            return messages;
        }

        var lowered = new List<ChatMessage>(messages.Count);
        HashSet<string>? pendingToolCalls = null;
        List<ChatMessage>? pendingUpdates = null;

        static void FlushUpdates(List<ChatMessage> target, List<ChatMessage>? pending)
        {
            if (pending is not { Count: > 0 })
            {
                return;
            }

            target.AddRange(pending);
            pending.Clear();
        }

        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
        {
            var message = messages[messageIndex];
            if (message.Role is not (MessageRole.Tool or MessageRole.System))
            {
                pendingToolCalls?.Clear();
                FlushUpdates(lowered, pendingUpdates);
            }

            if (message.Role == MessageRole.System)
            {
                var text = ProviderJson.SystemUpdateText(ProviderFactory.OpenAiCompatibleKind, message);
                if (text.Length == 0)
                {
                    continue;
                }

                var update = native
                    ? new ChatMessage(MessageRole.System, [new TextBlock(HarnessMarkers.Defuse(text))])
                    : new ChatMessage(MessageRole.User, [new TextBlock(ProviderJson.WrappedSystemUpdate(text))]);
                if (pendingToolCalls is { Count: > 0 })
                {
                    (pendingUpdates ??= []).Add(update);
                }
                else
                {
                    lowered.Add(update);
                }

                continue;
            }

            lowered.Add(message);
            if (message.Role == MessageRole.Assistant)
            {
                for (var blockIndex = 0; blockIndex < message.Content.Count; blockIndex++)
                {
                    if (message.Content[blockIndex] is ToolCallBlock call)
                    {
                        (pendingToolCalls ??= new HashSet<string>(StringComparer.Ordinal)).Add(call.Id);
                    }
                }
            }
            else if (message.Role == MessageRole.Tool)
            {
                for (var blockIndex = 0; blockIndex < message.Content.Count; blockIndex++)
                {
                    if (message.Content[blockIndex] is ToolResultBlock result)
                    {
                        pendingToolCalls?.Remove(result.CallId);
                    }
                }

                if (pendingToolCalls is not { Count: > 0 })
                {
                    FlushUpdates(lowered, pendingUpdates);
                }
            }
        }

        FlushUpdates(lowered, pendingUpdates);
        return lowered;
    }

    private static bool WriteMerged(
        Utf8JsonWriter writer, MessageRole role, IReadOnlyList<ChatMessage> messages, int start, int end,
        bool includeToolImages, bool signsToolCalls, bool writeReasoning)
    {
        if (role == MessageRole.User)
        {
            WriteToolResults(writer, messages, start, end, includeToolImages);

            if (ProviderJson.HasMedia(messages, start, end))
            {
                WriteUserWithImages(writer, MergedText(messages, start, end), messages, start, end);
            }
            else
            {
                WriteMergedUserText(writer, messages, start, end);
            }

            return false;
        }

        var calls = CountToolCalls(messages, start, end);
        var assistantText = MergedText(messages, start, end);
        if (assistantText is null && calls == 0)
        {
            return false;
        }

        writer.WriteStartObject();
        writer.WriteString("role", "assistant");
        if (assistantText is null)
        {
            writer.WriteNull("content"u8);
        }
        else
        {
            ProviderJson.WriteLongString(writer, "content"u8, assistantText);
        }

        var sentReasoning = false;
        if (writeReasoning && calls > 0 && MergedThinking(messages, start, end) is { Length: > 0 } reasoningText)
        {
            ProviderJson.WriteLongString(writer, "reasoning_content"u8, reasoningText);
            sentReasoning = true;
        }

        if (calls > 0)
        {
            writer.WriteStartArray("tool_calls");
            for (var i = start; i <= end; i++)
            {
                foreach (var block in messages[i].Content)
                {
                    if (block is ToolCallBlock call)
                    {
                        WriteToolCall(writer, call, signsToolCalls);
                    }
                }
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        return sentReasoning;
    }

    /// <summary>
    /// Writes a text-only user group as one JSON string property without concatenating its merged history runs into a
    /// temporary string. Same-role messages are uncommon except after wrapped system updates join their neighbouring user
    /// turn, and merging them by streaming segments keeps that hot path close to the unmerged cost.
    /// </summary>
    private static void WriteMergedUserText(Utf8JsonWriter writer, IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        var first = -1;
        var last = -1;
        string? only = null;
        for (var i = start; i <= end; i++)
        {
            if (ProviderJson.Text(messages[i].Content) is not { Length: > 0 } text)
            {
                continue;
            }

            if (first < 0)
            {
                first = i;
                only = text;
            }

            last = i;
        }

        if (first < 0)
        {
            return;
        }

        if (first == last)
        {
            WritePlain(writer, "user", only!);
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role"u8, "user"u8);
        writer.WritePropertyName("content"u8);
        var wrote = false;
        for (var i = first; i <= last; i++)
        {
            var text = ProviderJson.Text(messages[i].Content);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (wrote)
            {
                writer.WriteStringValueSegment("\n\n", isFinalSegment: false);
            }

            ProviderJson.WriteStringSegments(writer, text.AsSpan(), isFinal: i == last);
            wrote = true;
        }

        writer.WriteEndObject();
    }

    private static string? MergedText(IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        string? first = null;
        StringBuilder? builder = null;
        for (var i = start; i <= end; i++)
        {
            var text = ProviderJson.Text(messages[i].Content);
            if (string.IsNullOrEmpty(text))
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

        return builder is not null ? builder.ToString() : first;
    }

    private static string? MergedThinking(IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        string? first = null;
        StringBuilder? builder = null;
        for (var i = start; i <= end; i++)
        {
            foreach (var block in messages[i].Content)
            {
                if (block is not ThinkingBlock thinking || string.IsNullOrEmpty(thinking.Text))
                {
                    continue;
                }

                if (first is null)
                {
                    first = thinking.Text;
                    continue;
                }

                if (builder is null)
                {
                    builder = new StringBuilder(first.Length + thinking.Text.Length + 2);
                    builder.Append(first);
                }

                builder.Append("\n\n");
                builder.Append(thinking.Text);
            }
        }

        return builder is not null ? builder.ToString() : first;
    }

    private static int CountToolCalls(IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        var calls = 0;
        for (var i = start; i <= end; i++)
        {
            foreach (var block in messages[i].Content)
            {
                if (block is ToolCallBlock)
                {
                    calls++;
                }
            }
        }

        return calls;
    }

    /// <summary>
    /// A user turn carrying images or files switches to the content-array form: the merged text first, then each image as a
    /// data URL and each file as its own part (<see cref="WriteFile"/>).
    /// A text-only turn keeps the plain string form (<see cref="WritePlain"/>) so its bytes never change.
    /// </summary>
    private static void WriteUserWithImages(
        Utf8JsonWriter writer, string? text, IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteStartArray("content");
        if (text is not null)
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "text"u8);
            ProviderJson.WriteLongString(writer, "text"u8, text);
            writer.WriteEndObject();
        }

        for (var i = start; i <= end; i++)
        {
            foreach (var block in messages[i].Content)
            {
                switch (block)
                {
                    case ImageBlock image:
                        WriteImagePart(writer, image);
                        break;
                    case FileBlock file:
                        WriteFile(writer, file);
                        break;
                }
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>A PDF as a <c>file</c> part (data URL), wav/mp3 audio as <c>input_audio</c>; anything else fails the request.</summary>
    private static void WriteFile(Utf8JsonWriter writer, FileBlock file)
    {
        if (ProviderAttachments.IsPdf(file.MediaType))
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "file"u8);
            writer.WriteStartObject("file"u8);
            writer.WriteString("filename"u8, ProviderAttachments.FileName(file));
            ProviderJson.WriteDataUrl(writer, "file_data"u8, file.MediaType, file.Data);
            writer.WriteEndObject();
            writer.WriteEndObject();
            return;
        }

        if (ProviderAttachments.KindOf(file.MediaType) == ModelInputs.Audio &&
            ProviderAttachments.AudioFormat(file.MediaType) is { } format)
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "input_audio"u8);
            writer.WriteStartObject("input_audio"u8);
            ProviderJson.WriteLongString(writer, "data"u8, file.Data);
            writer.WriteString("format"u8, format);
            writer.WriteEndObject();
            writer.WriteEndObject();
            return;
        }

        throw ProviderAttachments.Unsupported(ProviderFactory.OpenAiCompatibleKind, file);
    }

    private static void WritePlain(Utf8JsonWriter writer, string role, string content)
    {
        writer.WriteStartObject();
        writer.WriteString("role"u8, role);
        ProviderJson.WriteLongString(writer, "content"u8, content);
        writer.WriteEndObject();
    }

    /// <summary>
    /// One call in the assistant turn. Gemini's signature rides in <c>extra_content.google.thought_signature</c> and is
    /// replayed exactly as received; a call that never had one (synthesised by the harness, or stored before signatures were
    /// kept) carries the sentinel instead, because the endpoint rejects the request otherwise. Every other endpoint gets the
    /// bytes it always got — an unknown field is a 400 on a strict gateway.
    /// </summary>
    private static void WriteToolCall(Utf8JsonWriter writer, ToolCallBlock call, bool signsToolCalls)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, call.Id);
        writer.WriteString("type"u8, "function"u8);
        writer.WriteStartObject("function"u8);
        writer.WriteString("name"u8, call.Name);
        ProviderJson.WriteLongString(writer, "arguments"u8, call.ArgumentsJson);
        writer.WriteEndObject();
        if (signsToolCalls)
        {
            writer.WriteStartObject("extra_content");
            writer.WriteStartObject("google");
            writer.WriteString("thought_signature", string.IsNullOrEmpty(call.Signature) ? MissingSignature : call.Signature);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// The tool messages of <c>messages[start..end]</c> — a Chat Completions <c>tool</c> message carries text only — and, when the
    /// results carry images the model may see, one user message with all of those images after the last of them. That second
    /// message is the protocol's own shape for "a tool produced this picture": the text-only tool message would otherwise have
    /// to drop it. It comes after every tool message of the run, never between two of them, because the protocol wants all the
    /// answers to one assistant turn's calls directly after that turn. A text-only result writes exactly the bytes it wrote
    /// before.
    /// </summary>
    private static void WriteToolResults(
        Utf8JsonWriter writer, IReadOnlyList<ChatMessage> messages, int start, int end, bool includeToolImages)
    {
        var carriesMedia = false;
        for (var i = start; i <= end; i++)
        {
            var blocks = messages[i].Content;
            for (var index = 0; index < blocks.Count; index++)
            {
                if (blocks[index] is not ToolResultBlock result)
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteString("role"u8, "tool"u8);
                writer.WriteString("tool_call_id"u8, result.CallId);
                ProviderJson.WriteLongString(writer, "content"u8, result.Content);
                writer.WriteEndObject();
                if (!carriesMedia)
                {
                    foreach (var block in result.Blocks)
                    {
                        if (block is ImageBlock or FileBlock)
                        {
                            carriesMedia = true;
                            break;
                        }
                    }
                }
            }
        }

        if (includeToolImages && carriesMedia)
        {
            WriteToolImagesTurn(writer, messages, start, end);
        }
    }

    /// <summary>One user turn carrying every image the tool results of the run produced, with a line saying where they came from.</summary>
    private static void WriteToolImagesTurn(Utf8JsonWriter writer, IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteStartArray("content");
        WriteTextPart(writer, ToolImagesFollowUp);
        for (var i = start; i <= end; i++)
        {
            var blocks = messages[i].Content;
            for (var index = 0; index < blocks.Count; index++)
            {
                if (blocks[index] is not ToolResultBlock result)
                {
                    continue;
                }

                foreach (var block in result.Blocks)
                {
                    if (block is ImageBlock image)
                    {
                        if (!string.IsNullOrEmpty(image.Name))
                        {
                            WriteTextPart(writer, image.Name);
                        }

                        WriteImagePart(writer, image);
                    }
                    else if (block is FileBlock file)
                    {
                        if (!ProviderAttachments.IsPdf(file.MediaType) && !string.IsNullOrEmpty(file.Name))
                        {
                            WriteTextPart(writer, file.Name);
                        }

                        WriteFile(writer, file);
                    }
                }
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteTextPart(Utf8JsonWriter writer, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("type"u8, "text"u8);
        ProviderJson.WriteLongString(writer, "text"u8, text);
        writer.WriteEndObject();
    }

    private static void WriteImagePart(Utf8JsonWriter writer, ImageBlock image)
    {
        writer.WriteStartObject();
        writer.WriteString("type"u8, "image_url"u8);
        writer.WriteStartObject("image_url"u8);
        ProviderJson.WriteDataUrl(writer, "url"u8, image.MediaType, image.Data);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteTools(Utf8JsonWriter writer, IReadOnlyList<ToolDefinition> tools)
    {
        writer.WriteStartArray("tools");
        foreach (var tool in tools)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "function");
            writer.WriteStartObject("function");
            writer.WriteString("name", tool.Name);
            writer.WriteString("description", tool.Description);
            writer.WritePropertyName("parameters");
            ProviderJson.WriteRaw(writer, tool.InputSchemaJson);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    // The wire names the OpenAI protocol defines. It has no step above "xhigh", so Max is clamped down to it rather than
    // sent as an unknown value the server would reject.
    private static string? MapReasoningEffort(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.XHigh => "xhigh",
        ThinkingEffort.Max => "xhigh",
        _ => null,
    };

    protected override async IAsyncEnumerable<ChatStreamEvent> ParseAsync(
        SseReader reader,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var text = new StringBuilder();
        var thinking = new StringBuilder();
        var calls = new List<ToolCallState?>();
        var usage = TokenUsage.Empty;
        string? cacheTtl = null;
        string? finishReason = null;
        var completed = false;

        // The streaming-time measurement every MessageCompleted must carry: first output increment to stream end, the
        // denominator of a turn's output rate. A pair of clock timestamps rather than a Stopwatch instance, so the
        // read loop stays allocation-free. The clock starts at the first output
        // increment - a content or reasoning delta, a tool-call announcement or a tool-argument delta; a chunk that
        // carries only usage is bookkeeping, not output, so a call that streamed nothing measures zero. It stops
        // wherever the loop ends; an attempt interrupted before its completion carries no MessageCompleted at all, so
        // it contributes nothing to the turn - never a wall-clock stand-in. This wire has no non-streaming fallback:
        // stream is always requested, and the cache-knob downgrade resends over the same streaming path, so the resent
        // attempt measures its own stream from its own first increment (the refused one produced neither an increment
        // nor a completion).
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

                var data = sse.Data;
                if (data.IsEmpty)
                {
                    continue;
                }

                if (data.Span.SequenceEqual("[DONE]"u8))
                {
                    completed = true;
                    break;
                }

                using var document = ParseUtf8Chunk(data);
                var root = document.RootElement;

                if (root.TryGetProperty("error"u8, out var error))
                {
                    throw StreamError(error);
                }

                if (root.TryGetProperty("usage"u8, out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
                {
                    (usage, cacheTtl) = ReadUsage(usageElement, usage, cacheTtl);
                }

                if (!root.TryGetProperty("choices"u8, out var choices))
                {
                    continue;
                }

                if (choices.ValueKind != JsonValueKind.Array)
                {
                    throw Malformed(data.Span);
                }

                foreach (var choice in choices.EnumerateArray())
                {
                    if (choice.ValueKind != JsonValueKind.Object)
                    {
                        throw Malformed(data.Span);
                    }

                    if (choice.TryGetProperty("delta"u8, out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        if (ProviderJson.Str(delta, "content"u8) is { Length: > 0 } content)
                        {
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            text.Append(content);
                            yield return new TextDelta(content);
                        }

                        if ((ProviderJson.Str(delta, "reasoning_content"u8) ?? ProviderJson.Str(delta, "reasoning"u8)) is { Length: > 0 } reasoning)
                        {
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            thinking.Append(reasoning);
                            yield return new ThinkingDelta(reasoning);
                        }

                        if (delta.TryGetProperty("tool_calls"u8, out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var toolCall in toolCalls.EnumerateArray())
                            {
                                foreach (var emitted in ApplyToolCall(toolCall, calls))
                                {
                                    if (streamStart == 0)
                                    {
                                        streamStart = Time.GetTimestamp();
                                    }

                                    yield return emitted;
                                }
                            }
                        }
                    }

                    if (ProviderJson.Str(choice, StopReasonProperty) is { Length: > 0 } reason)
                    {
                        finishReason = reason;
                        completed = true;
                    }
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
            throw Truncated(reader);
        }

        var blocks = new List<ContentBlock>(calls.Count + 2);
        if (thinking.Length > 0)
        {
            blocks.Add(new ThinkingBlock(thinking.ToString()));
        }

        if (text.Length > 0)
        {
            blocks.Add(new TextBlock(text.ToString()));
        }

        foreach (var call in calls)
        {
            if (call is null || call.Name.Length == 0)
            {
                continue;
            }

            blocks.Add(new ToolCallBlock(
                call.Id, call.Name, call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString(), call.Signature));
        }

        var stop = MapStopReason(finishReason, blocks);
        yield return new MessageCompleted(new ChatMessage(MessageRole.Assistant, blocks), usage, stop)
        {
            // First output increment to stream end; zero when the stream produced no increment. There is no "unknown":
            // a completion without this measurement is an adapter defect, never a wall-clock fallback.
            StreamElapsed = streamStart == 0 ? TimeSpan.Zero : Time.GetElapsedTime(streamStart, streamEnd),
            CacheTtl = cacheTtl,
        };
    }

    private static IEnumerable<ChatStreamEvent> ApplyToolCall(JsonElement element, List<ToolCallState?> calls)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        var index = element.TryGetProperty("index", out var indexElement) && indexElement.TryGetInt32(out var parsed)
            ? parsed
            : calls.Count;

        while (calls.Count <= index)
        {
            calls.Add(null);
        }

        var state = calls[index] ??= new ToolCallState();
        if (ProviderJson.Str(element, "id") is { Length: > 0 } id)
        {
            state.Id = id;
        }

        // Gemini's receipt for this call, whether it arrived on the opening chunk or with the arguments: it is replayed
        // verbatim on the next request, so the last value wins only because it is never split across chunks.
        if (element.TryGetProperty("extra_content", out var extra)
            && extra.ValueKind == JsonValueKind.Object
            && extra.TryGetProperty("google", out var google)
            && google.ValueKind == JsonValueKind.Object
            && ProviderJson.Str(google, "thought_signature") is { Length: > 0 } signature)
        {
            state.Signature = signature;
        }

        if (element.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
        {
            if (ProviderJson.Str(function, "name") is { Length: > 0 } name)
            {
                state.Name = name;
            }

            if (ProviderJson.Str(function, "arguments") is { Length: > 0 } arguments)
            {
                state.Arguments.Append(arguments);
                if (state.Name.Length > 0)
                {
                    if (!state.Started)
                    {
                        state.Started = true;
                        yield return new ToolCallStarted(state.Id, state.Name);
                    }

                    yield return new ToolCallArgumentsDelta(state.Id, arguments);
                }
            }
        }

        if (!state.Started && state.Name.Length > 0)
        {
            state.Started = true;
            yield return new ToolCallStarted(state.Id, state.Name);
        }
    }

    /// <summary>
    /// Reads a usage object. <c>InputTokens</c> includes cached input, as OpenAI's <c>prompt_tokens</c> does. DeepSeek reports
    /// <c>prompt_cache_hit_tokens</c> (cache read) and <c>prompt_cache_miss_tokens</c> (uncached input) instead; when a
    /// <c>cached_tokens</c> field is present as well, it wins.
    /// </summary>
    private static (TokenUsage Usage, string? CacheTtl) ReadUsage(JsonElement usage, TokenUsage previous, string? previousCacheTtl)
    {
        var hit = ProviderJson.Int(usage, "prompt_cache_hit_tokens");
        var miss = ProviderJson.Int(usage, "prompt_cache_miss_tokens");
        var input = ProviderJson.Int(usage, "prompt_tokens")
                    ?? (hit is null && miss is null ? previous.InputTokens : (hit ?? 0) + (miss ?? 0));
        var output = ProviderJson.Int(usage, "completion_tokens") ?? previous.OutputTokens;

        int? detailsCached = null;
        if (usage.TryGetProperty("prompt_tokens_details", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            detailsCached = ProviderJson.Int(details, "cached_tokens");
        }

        var cached = detailsCached is > 0 ? detailsCached : ProviderJson.Int(usage, "cached_tokens") ?? detailsCached;
        var cacheRead = cached switch
        {
            > 0 => cached.Value,
            0 => hit is null ? previous.CacheReadTokens : 0,
            _ => hit ?? previous.CacheReadTokens,
        };

        return (new TokenUsage(input, output, cacheRead, previous.CacheWriteTokens), CacheTtlOf(usage) ?? previousCacheTtl);
    }

    private static string? CacheTtlOf(JsonElement usage)
    {
        JsonElement details;
        if (usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object)
        {
            details = inputDetails;
        }
        else if (usage.TryGetProperty("prompt_tokens_details", out var promptDetails) && promptDetails.ValueKind == JsonValueKind.Object)
        {
            details = promptDetails;
        }
        else
        {
            return null;
        }

        if (!details.TryGetProperty("cache_write_tokens_details", out var writes) || writes.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if ((ProviderJson.Int(writes, "ttl_30m_tokens") ?? 0) > 0)
        {
            return "30m";
        }

        return (ProviderJson.Int(writes, "ttl_12h_tokens") ?? 0) > 0 ? "12h" : null;
    }

    private static StopReason MapStopReason(string? finishReason, List<ContentBlock> blocks) => finishReason switch
    {
        "tool_calls" or "function_call" => StopReason.ToolUse,
        "length" => StopReason.MaxTokens,
        "content_filter" => StopReason.ContentFilter,
        "stop" => HasToolCalls(blocks) ? StopReason.ToolUse : StopReason.EndTurn,
        null => HasToolCalls(blocks) ? StopReason.ToolUse : StopReason.Other,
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

    private ProviderException StreamError(JsonElement error)
    {
        var message = error.ValueKind == JsonValueKind.Object
            ? ProviderJson.Str(error, "message") ?? error.GetRawText()
            : error.GetRawText();
        var status = error.ValueKind == JsonValueKind.Object ? ProviderJson.Int(error, "status") : null;
        var retryable = status is { } code && ProviderErrors.IsRetryableStatus(code);
        var exception = new ProviderException($"{Id}: stream error: {message}", retryable, status);
        return exception;
    }

    private sealed class ToolCallState
    {
        public string Id { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public bool Started { get; set; }

        /// <summary>Gemini's opaque receipt for this call; null for every other endpoint.</summary>
        public string? Signature { get; set; }

        public StringBuilder Arguments { get; } = new();
    }
}
