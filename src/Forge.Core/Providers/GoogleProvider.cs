using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Core.Providers;

/// <summary>
/// Google's native <c>generateContent</c> wire format. One protocol serves the Gemini API and Vertex AI: the body, the
/// streaming envelopes and the credential header are the same, and only the host and the path prefix differ, which is
/// exactly what <see cref="GoogleWire"/> decides.
/// </summary>
public sealed class GoogleProvider : HttpChatProvider
{
    /// <summary>
    /// The attachment kinds this protocol has a part for: <c>inlineData</c> carries an image, a PDF, audio and video alike,
    /// so no kind is refused on shape grounds — only the model's own <see cref="ModelInputs"/> can rule one out.
    /// </summary>
    public const ModelInputs WireInputs = ModelInputs.Text | ModelInputs.Image | ModelInputs.Pdf | ModelInputs.Audio | ModelInputs.Video;

    /// <summary>Whether an attachment of <paramref name="mediaType"/> can be written: every kind the protocol knows.</summary>
    public static bool CanCarry(string mediaType) => ProviderAttachments.KindOf(mediaType) is
        ModelInputs.Image or ModelInputs.Pdf or ModelInputs.Audio or ModelInputs.Video;

    /// <summary>
    /// What the endpoint accepts in place of a thought signature it never issued. The harness synthesises tool calls itself
    /// (a <c>run_code</c> inner call) and a call read back from a session stored before this protocol existed has none
    /// either; without this the validator rejects the whole request with 400.
    /// </summary>
    private const string MissingSignature = "skip_thought_signature_validator";

    /// <summary>
    /// The line above the images of a tool result: <c>functionResponse</c> carries JSON only, so the pictures travel as
    /// sibling parts of the same user turn and need one sentence saying what they are. Never shown to the user.
    /// </summary>
    private const string ToolImagesFollowUp = "Images returned by the tool calls above.";

    /// <summary>The <c>thinkingLevel</c> this provider refused; remembered for the process, like every other downgrade.</summary>
    private bool thinkingDegraded;

    /// <summary>Set by <see cref="CanDegrade"/> when the refusal named the thinking configuration.</summary>
    private bool refusedThinking;

    public GoogleProvider(
        ProviderConfig config,
        HttpClient http,
        TimeSpan? idleTimeout = null,
        ProviderOptions? options = null,
        TimeProvider? time = null)
        : base(config, http, idleTimeout, options, time)
    {
        thinkingDegraded = ProviderDegradations.Contains(ThinkingDegradationKey);
    }

    /// <summary>
    /// The endpoint identity a refusal is remembered under: the project and location are part of it, because the same
    /// provider id pointed at another project is a different account as far as the wire is concerned.
    /// </summary>
    private string ThinkingDegradationKey =>
        Id + "|google-thinking|" + (Config.Google?.Project ?? string.Empty) + "/" + (Config.Google?.Location ?? string.Empty)
        + "|" + Config.BaseUrl;

    /// <summary>
    /// A 400 that names the thinking configuration means this model does not take it: the answer is to send the request
    /// without it, not to fail the turn. A refusal of anything else is a real error.
    /// </summary>
    protected override bool CanDegrade(ProviderException failure)
    {
        if (failure.StatusCode != 400 || thinkingDegraded)
        {
            return false;
        }

        var text = ProviderErrors.MatchText(failure);
        refusedThinking = text.Contains("thinkingConfig", StringComparison.OrdinalIgnoreCase)
                          || text.Contains("thinkingLevel", StringComparison.OrdinalIgnoreCase)
                          || text.Contains("thinking_level", StringComparison.OrdinalIgnoreCase);
        return refusedThinking;
    }

    protected override void Degrade()
    {
        thinkingDegraded = true;
        ProviderDegradations.Add(ThinkingDegradationKey);
    }

    protected override string? DegradationNotice => refusedThinking
        ? "This model refused the thinking configuration, so the request was resent without it. The answer is unaffected; "
          + "the model then thinks as much as its own default allows."
        : null;

    /// <summary>The path segment below the model root; the model id itself is appended by <see cref="BuildUri"/>.</summary>
    protected override string Endpoint => "models";

    /// <summary>
    /// The request URL. The model id is part of the path on this protocol, so it cannot come from a property the way the
    /// other adapters derive theirs; only the root is configuration, and <see cref="GoogleEndpoints"/> owns which one it is.
    /// </summary>
    protected override Uri BuildUri(ChatRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var root = GoogleEndpoints.ModelRoot(Config.BaseUrl, Config.Google);
        var model = Uri.EscapeDataString(request.Model.Model);
        return new Uri($"{root}/{Endpoint}/{model}:streamGenerateContent?alt=sse", UriKind.Absolute);
    }

    protected override void ApplyAuth(HttpRequestMessage request)
    {
        if (Config.AuthStyle == ProviderAuthStyle.None)
        {
            // A gateway with its own auth scheme: the caller's headers are the only credential.
            return;
        }

        if (!string.IsNullOrEmpty(Config.ApiKey))
        {
            // Both the Gemini API and Vertex's express mode take the key in this header; neither wants a bearer token.
            request.Headers.TryAddWithoutValidation("x-goog-api-key", Config.ApiKey);
        }
    }

    private protected override ChunkedBuffer BuildBody(ChatRequest request) => ProviderJson.Write(writer =>
    {
        ProviderJson.RejectNativeCompaction(request.Messages, ProviderFactory.GoogleGeminiKind);
        WriteSystemInstruction(writer, request);

        writer.WriteStartArray("contents");
        WriteContents(writer, request);
        writer.WriteEndArray();

        if (request.Tools.Count > 0)
        {
            WriteTools(writer, request.Tools);
        }

        WriteGenerationConfig(writer, request);
    });

    /// <summary>
    /// The stable system prompt: this protocol has a single top-level slot for it. Chronological system updates stay in
    /// <c>contents</c> as wrapped user text after the turn they followed.
    /// </summary>
    private static void WriteSystemInstruction(Utf8JsonWriter writer, ChatRequest request)
    {
        if (request.SystemPrompt.Length == 0)
        {
            return;
        }

        writer.WriteStartObject("systemInstruction"u8);
        writer.WriteStartArray("parts"u8);
        writer.WriteStartObject();
        ProviderJson.WriteLongString(writer, "text"u8, request.SystemPrompt);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// Lowers chronological system updates to <c>&lt;system-update&gt;</c> user text. Gemini rejects a continuation whose
    /// function-response turn carries extra parts, so an update that follows a tool turn starts its own user turn; one after
    /// an ordinary user message joins that user content as another text block.
    /// </summary>
    private static IReadOnlyList<ChatMessage> LowerSystemUpdates(IReadOnlyList<ChatMessage> messages)
    {
        List<ChatMessage>? lowered = null;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (message.Role != MessageRole.System)
            {
                lowered?.Add(message);
                continue;
            }

            var text = ProviderJson.SystemUpdateText(ProviderFactory.GoogleGeminiKind, message);
            if (text.Length == 0)
            {
                lowered ??= [.. messages.Take(index)];
                continue;
            }

            lowered ??= [.. messages.Take(index)];
            var wrapped = new TextBlock(ProviderJson.WrappedSystemUpdate(text));
            if (lowered.Count > 0 && lowered[^1].Role == MessageRole.User && !HasToolResults(lowered[^1].Content))
            {
                lowered[^1] = lowered[^1] with { Content = [.. lowered[^1].Content, wrapped] };
            }
            else
            {
                lowered.Add(new ChatMessage(MessageRole.User, [wrapped]));
            }
        }

        return lowered ?? messages;
    }

    private static bool HasToolResults(IReadOnlyList<ContentBlock> blocks)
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

    /// <summary>
    /// The conversation, one content per role run. Runs of the same role are merged because the protocol has no message ids
    /// to keep them apart, and a turn that would write no parts at all is left out: an empty <c>parts</c> array is a 400.
    /// </summary>
    private static void WriteContents(Utf8JsonWriter writer, ChatRequest request)
    {
        var messages = LowerSystemUpdates(request.Messages);
        var names = ToolNames(messages);
        for (var i = 0; i < messages.Count; i++)
        {
            var role = messages[i].Role;
            var end = i;
            while (end + 1 < messages.Count && messages[end + 1].Role == role)
            {
                end++;
            }

            if (role == MessageRole.Tool)
            {
                WriteToolTurn(writer, messages, i, end, request.IncludeToolImages, names, request.MediaStore);
            }
            else
            {
                WriteTurn(writer, role, messages, i, end, request.MediaStore);
            }

            i = end;
        }
    }

    /// <summary>
    /// Every tool call in the history, by the id its result answers. This protocol's <c>functionResponse</c> names the
    /// function rather than the call, so the name has to be recovered from the turn that asked for it.
    /// </summary>
    private static Dictionary<string, string> ToolNames(IReadOnlyList<ChatMessage> messages)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var block in message.Content)
            {
                if (block is ToolCallBlock call && call.Id.Length > 0 && call.Name.Length > 0)
                {
                    names[call.Id] = call.Name;
                }
            }
        }

        return names;
    }

    private static void WriteTurn(
        Utf8JsonWriter writer, MessageRole role, IReadOnlyList<ChatMessage> messages, int start, int end, IMediaStore? mediaStore)
    {
        var text = MergedText(messages, start, end);
        var calls = role == MessageRole.Assistant ? ToolCalls(messages, start, end) : [];
        var media = role == MessageRole.User && ProviderJson.HasMedia(messages, start, end);

        if (text is null && calls.Count == 0 && !media)
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role", role == MessageRole.Assistant ? "model" : "user");
        writer.WriteStartArray("parts");
        if (text is not null)
        {
            writer.WriteStartObject();
            ProviderJson.WriteLongString(writer, "text"u8, text);
            writer.WriteEndObject();
        }

        foreach (var call in calls)
        {
            WriteFunctionCall(writer, call);
        }

        if (media)
        {
            for (var i = start; i <= end; i++)
            {
                foreach (var block in messages[i].Content)
                {
                    switch (block)
                    {
                        case ImageBlock image:
                            WriteInlineData(writer, image.MediaType, image.Data, image.Media, mediaStore);
                            break;
                        case FileBlock file:
                            WriteInlineData(writer, file.MediaType, file.Data, file.Media, mediaStore);
                            break;
                    }
                }
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// One <c>functionCall</c> part. The signature Google issued rides on it verbatim; a call the harness synthesised — or
    /// one stored before this protocol existed — carries the sentinel instead, because the endpoint rejects the request
    /// otherwise and the call is worth replaying without its reasoning.
    /// </summary>
    private static void WriteFunctionCall(Utf8JsonWriter writer, ToolCallBlock call)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("functionCall");
        writer.WriteString("name", call.Name);
        writer.WritePropertyName("args");
        ProviderJson.WriteRaw(writer, call.ArgumentsJson);
        if (call.Id.Length > 0)
        {
            writer.WriteString("id", call.Id);
        }

        writer.WriteEndObject();
        writer.WriteString("thoughtSignature", string.IsNullOrEmpty(call.Signature) ? MissingSignature : call.Signature);
        writer.WriteEndObject();
    }

    /// <summary>
    /// The answers to one assistant turn's calls, as the user turn the protocol expects them in. A <c>functionResponse</c>
    /// carries JSON, so a result's text goes under <c>result</c> (or <c>error</c> when the call failed) and any pictures it
    /// produced follow as sibling <c>inlineData</c> parts of the same turn, behind one sentence saying what they are.
    /// </summary>
    private static void WriteToolTurn(
        Utf8JsonWriter writer,
        IReadOnlyList<ChatMessage> messages,
        int start,
        int end,
        bool includeToolImages,
        IReadOnlyDictionary<string, string> names,
        IMediaStore? mediaStore)
    {
        var parts = 0;
        var media = new List<ContentBlock>();
        for (var i = start; i <= end; i++)
        {
            foreach (var block in messages[i].Content)
            {
                if (block is not ToolResultBlock result)
                {
                    continue;
                }

                parts++;
                if (includeToolImages)
                {
                    foreach (var inner in result.Blocks)
                    {
                        if (inner is ImageBlock or FileBlock)
                        {
                            media.Add(inner);
                        }
                    }
                }
            }
        }

        if (parts == 0 && media.Count == 0)
        {
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteStartArray("parts");
        if (media.Count > 0)
        {
            writer.WriteStartObject();
            writer.WriteString("text", ToolImagesFollowUp);
            writer.WriteEndObject();
        }

        for (var i = start; i <= end; i++)
        {
            foreach (var block in messages[i].Content)
            {
                if (block is not ToolResultBlock result)
                {
                    continue;
                }

                writer.WriteStartObject();
                writer.WriteStartObject("functionResponse");
                writer.WriteString("name", names.GetValueOrDefault(result.CallId) ?? result.CallId);
                writer.WriteStartObject("response"u8);
                ProviderJson.WriteLongString(writer, result.IsError ? "error"u8 : "result"u8, result.Text);
                writer.WriteEndObject();
                if (result.CallId.Length > 0)
                {
                    writer.WriteString("id", result.CallId);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }
        }

        foreach (var item in media)
        {
            switch (item)
            {
                case ImageBlock image:
                    WriteInlineData(writer, image.MediaType, image.Data, image.Media, mediaStore);
                    break;
                case FileBlock file:
                    WriteInlineData(writer, file.MediaType, file.Data, file.Media, mediaStore);
                    break;
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>One inline attachment: the bytes ride in the request as base64, which is the only form this protocol takes here.</summary>
    private static void WriteInlineData(
        Utf8JsonWriter writer,
        string mediaType,
        string data,
        MediaRef? media,
        IMediaStore? mediaStore)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("inlineData"u8);
        writer.WriteString("mimeType"u8, mediaType);
        ProviderJson.WriteMediaString(writer, "data"u8, data, media, mediaStore);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    /// <summary>
    /// The tool declarations. The schema goes in <c>parametersJsonSchema</c> rather than <c>parameters</c>: the latter is
    /// Google's own <c>Schema</c> subset, which has no <c>additionalProperties</c>, and a single tool carrying one made the
    /// endpoint reject the whole request with 400 before the model ran. The two fields are mutually exclusive, so the schema
    /// travels unchanged — <c>additionalProperties</c>, <c>$schema</c> and unions included — instead of being rewritten into a
    /// lossy subset.
    /// </summary>
    private static void WriteTools(Utf8JsonWriter writer, IReadOnlyList<ToolDefinition> tools)
    {
        writer.WriteStartArray("tools");
        writer.WriteStartObject();
        writer.WriteStartArray("functionDeclarations");
        foreach (var tool in tools)
        {
            writer.WriteStartObject();
            writer.WriteString("name", tool.Name);
            writer.WriteString("description", tool.Description);
            if (!string.IsNullOrWhiteSpace(tool.InputSchemaJson))
            {
                writer.WritePropertyName("parametersJsonSchema");
                ProviderJson.WriteRaw(writer, tool.InputSchemaJson);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndArray();
    }

    /// <summary>
    /// The generation knobs. <see cref="ThinkingEffort.Off"/> writes no <c>thinkingConfig</c> at all — the model then thinks
    /// as much as its default says and returns no summary, which is what "off" means here — and every other step asks for a
    /// level and the summary that makes it visible.
    /// </summary>
    private void WriteGenerationConfig(Utf8JsonWriter writer, ChatRequest request)
    {
        var cap = request.Model.MaxOutputTokens;
        var level = ThinkingLevel(request.Model.Thinking);
        if (level is not null && thinkingDegraded)
        {
            level = null;
        }

        if (cap is null && level is null)
        {
            return;
        }

        writer.WriteStartObject("generationConfig");
        if (cap is { } maxOutputTokens)
        {
            writer.WriteNumber("maxOutputTokens", maxOutputTokens);
        }

        if (level is { } thinking)
        {
            writer.WriteStartObject("thinkingConfig");
            writer.WriteString("thinkingLevel", thinking);
            writer.WriteBoolean("includeThoughts", true);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// The wire name of a thinking step. The protocol has four levels, so the two steps above <c>high</c> converge on it
    /// rather than naming a level the endpoint would reject.
    /// </summary>
    internal static string? ThinkingLevel(ThinkingEffort effort) => effort switch
    {
        ThinkingEffort.Minimal => "minimal",
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.XHigh => "high",
        ThinkingEffort.Max => "high",
        _ => null,
    };

    private static string? MergedText(IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        string? first = null;
        StringBuilder? builder = null;
        for (var i = start; i <= end; i++)
        {
            if (ProviderJson.Text(messages[i].Content) is not { Length: > 0 } text)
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

    private static List<ToolCallBlock> ToolCalls(IReadOnlyList<ChatMessage> messages, int start, int end)
    {
        var calls = new List<ToolCallBlock>();
        for (var i = start; i <= end; i++)
        {
            foreach (var block in messages[i].Content)
            {
                if (block is ToolCallBlock call)
                {
                    calls.Add(call);
                }
            }
        }

        return calls;
    }

    protected override async IAsyncEnumerable<ChatStreamEvent> ParseAsync(
        SseReader reader,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var text = new StringBuilder();
        var thinking = new StringBuilder();
        var calls = new List<ToolCallState>();
        var usage = TokenUsage.Empty;
        string? finishReason = null;
        var completed = false;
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

                using var document = ParseUtf8Chunk(data);
                var root = document.RootElement;

                if (root.TryGetProperty("error"u8, out var error))
                {
                    throw StreamError(error);
                }

                // A prompt the filter refused produced no candidate at all: saying so is the whole answer, and an empty
                // turn with no reason would read as the model having nothing to say.
                if (root.TryGetProperty("promptFeedback"u8, out var feedback)
                    && feedback.ValueKind == JsonValueKind.Object
                    && ProviderJson.Str(feedback, "blockReason"u8) is { Length: > 0 } blockReason)
                {
                    throw ContentFiltered($"{Id}: the prompt was blocked ({blockReason}) before the model answered.");
                }

                if (root.TryGetProperty("usageMetadata"u8, out var usageElement) && usageElement.ValueKind == JsonValueKind.Object)
                {
                    usage = ReadUsage(usageElement, usage);
                }

                if (!root.TryGetProperty("candidates"u8, out var candidates) || candidates.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var candidate in candidates.EnumerateArray())
                {
                    if (candidate.ValueKind != JsonValueKind.Object)
                    {
                        throw Malformed(data.Span);
                    }

                    if (candidate.TryGetProperty("content"u8, out var content)
                        && content.ValueKind == JsonValueKind.Object
                        && content.TryGetProperty("parts"u8, out var parts)
                        && parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in parts.EnumerateArray())
                        {
                            if (part.ValueKind != JsonValueKind.Object)
                            {
                                throw Malformed(data.Span);
                            }

                            if (ProviderJson.Str(part, "text"u8) is { Length: > 0 } piece)
                            {
                                if (streamStart == 0)
                                {
                                    streamStart = Time.GetTimestamp();
                                }

                                if (part.TryGetProperty("thought"u8, out var thought)
                                    && thought.ValueKind == JsonValueKind.True)
                                {
                                    thinking.Append(piece);
                                    yield return new ThinkingDelta(piece);
                                }
                                else
                                {
                                    text.Append(piece);
                                    yield return new TextDelta(piece);
                                }

                                continue;
                            }

                            if (part.TryGetProperty("functionCall"u8, out var functionCall)
                                && functionCall.ValueKind == JsonValueKind.Object)
                            {
                                if (streamStart == 0)
                                {
                                    streamStart = Time.GetTimestamp();
                                }

                                foreach (var emitted in ApplyFunctionCall(functionCall, part, calls))
                                {
                                    yield return emitted;
                                }
                            }
                        }
                    }

                    if (ProviderJson.Str(candidate, "finishReason"u8) is { Length: > 0 } reason)
                    {
                        finishReason = reason;
                        completed = true;
                    }
                }
            }
        }
        finally
        {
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
            if (call.Name.Length == 0)
            {
                continue;
            }

            blocks.Add(new ToolCallBlock(
                call.Id, call.Name, call.Arguments is { Length: > 0 } arguments ? arguments : "{}", call.Signature));
        }

        // A response the filter cut short with nothing to show is a failure, not an empty answer: the finish reason is the
        // only thing the server said, so it is what the user is told.
        if (blocks.Count == 0 && IsBlocked(finishReason))
        {
            throw ContentFiltered($"{Id}: the model's answer was stopped before it produced anything ({finishReason}).");
        }

        yield return new MessageCompleted(new ChatMessage(MessageRole.Assistant, blocks), usage, MapStopReason(finishReason, blocks))
        {
            StreamElapsed = streamStart == 0 ? TimeSpan.Zero : Time.GetElapsedTime(streamStart, streamEnd),
        };
    }

    /// <summary>
    /// The finish reasons that mean the server stopped the answer rather than the model ending it. A response that still
    /// carried text is reported as <see cref="StopReason.Other"/>; one that carried nothing is thrown.
    /// </summary>
    private static bool IsBlocked(string? finishReason) => finishReason is
        "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "IMAGE_SAFETY";

    /// <summary>
    /// One <c>functionCall</c> part. This protocol sends a call complete — name and arguments together, never split across
    /// chunks — so the announcement and the whole argument object are yielded together, and the call's id is the model's own
    /// when it gave one.
    /// </summary>
    private static IEnumerable<ChatStreamEvent> ApplyFunctionCall(
        JsonElement functionCall, JsonElement part, List<ToolCallState> calls)
    {
        if (ProviderJson.Str(functionCall, "name") is not { Length: > 0 } name)
        {
            yield break;
        }

        var id = ProviderJson.Str(functionCall, "id") is { Length: > 0 } given ? given : "call_" + calls.Count;
        var arguments = functionCall.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object
            ? args.GetRawText()
            : "{}";

        var state = new ToolCallState
        {
            Id = id,
            Name = name,
            Arguments = arguments,
            Signature = ProviderJson.Str(part, "thoughtSignature"),
        };
        calls.Add(state);

        yield return new ToolCallStarted(id, name);
        yield return new ToolCallArgumentsDelta(id, arguments);
    }

    /// <summary>
    /// Reads a usage object. <c>promptTokenCount</c> counts the cached prefix too, so it is the input figure the rest of the
    /// app uses; the thinking tokens are billed as output and are added to <c>candidatesTokenCount</c>.
    /// </summary>
    private static TokenUsage ReadUsage(JsonElement usage, TokenUsage previous) => new(
        ProviderJson.Int(usage, "promptTokenCount") ?? previous.InputTokens,
        (ProviderJson.Int(usage, "candidatesTokenCount") ?? 0) + (ProviderJson.Int(usage, "thoughtsTokenCount") ?? 0),
        ProviderJson.Int(usage, "cachedContentTokenCount") ?? previous.CacheReadTokens,
        previous.CacheWriteTokens);

    private static StopReason MapStopReason(string? finishReason, List<ContentBlock> blocks) => finishReason switch
    {
        "STOP" => HasToolCalls(blocks) ? StopReason.ToolUse : StopReason.EndTurn,
        "MAX_TOKENS" => StopReason.MaxTokens,
        not null when IsBlocked(finishReason) => StopReason.ContentFilter,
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

    private static ProviderException ContentFiltered(string message)
    {
        var failure = new ProviderException(message, retryable: false);
        failure.Data[ProviderErrors.ContentFilterKey] = true;
        return failure;
    }

    private ProviderException StreamError(JsonElement error)
    {
        var message = error.ValueKind == JsonValueKind.Object
            ? ProviderJson.Str(error, "message") ?? error.GetRawText()
            : error.GetRawText();
        var status = error.ValueKind == JsonValueKind.Object ? ProviderJson.Int(error, "code") : null;
        var retryable = status is { } code && ProviderErrors.IsRetryableStatus(code);
        return new ProviderException($"{Id}: stream error: {message}", retryable, status);
    }

    private sealed class ToolCallState
    {
        public string Id { get; init; } = string.Empty;

        public string Name { get; init; } = string.Empty;

        public string Arguments { get; init; } = "{}";

        /// <summary>Google's opaque receipt for this call; null when the part carried none.</summary>
        public string? Signature { get; init; }
    }
}