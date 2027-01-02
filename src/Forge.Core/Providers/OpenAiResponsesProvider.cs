using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.Core.Agents;

namespace Forge.Core.Providers;

/// <summary>
/// OpenAI Responses API wire format (<c>POST {baseUrl}/responses</c>). Unlike Chat Completions the conversation is a list
/// of typed items rather than role/content messages, so tool calls and tool results travel as their own items and the
/// system prompt is a top-level <c>instructions</c> field.
/// </summary>
public sealed class OpenAiResponsesProvider : HttpChatProvider, INativeCompactionProvider
{
    private const string FunctionCallItem = "function_call";

    /// <summary>
    /// The attachment kinds the Responses input has an item part for: images (<c>input_image</c>) and PDF
    /// (<c>input_file</c>). Audio and video have none, so a request carrying them fails before it is sent.
    /// </summary>
    public const ModelInputs WireInputs = ModelInputs.Text | ModelInputs.Image | ModelInputs.Pdf;

    /// <summary>Whether an attachment of <paramref name="mediaType"/> can be written: any image, or a PDF.</summary>
    public static bool CanCarry(string mediaType) =>
        ProviderAttachments.KindOf(mediaType) is ModelInputs.Image or ModelInputs.Pdf;

    public OpenAiResponsesProvider(
        ProviderConfig config,
        HttpClient http,
        TimeSpan? idleTimeout = null,
        ProviderOptions? options = null,
        TimeProvider? time = null)
        : base(config, http, idleTimeout, options, time)
    {
        var knobs = options ?? ProviderOptions.Default;
        // Same rule as the Chat Completions adapter: what the host asked for is what is sent, and an endpoint that refuses a
        // field is remembered instead of being guessed at by host name.
        sendPromptCacheKey = knobs.SendPromptCacheKey;
        sendPromptCacheRetention = knobs.SendPromptCacheRetention;
        downgraded = ProviderDegradations.Contains(DegradationKey);
        retentionDegraded = ProviderDegradations.Contains(RetentionDegradationKey);
        capDegraded = ProviderDegradations.Contains(CapDegradationKey);
    }

    private readonly bool sendPromptCacheKey;
    private readonly bool sendPromptCacheRetention;
    private bool downgraded;

    /// <summary>This endpoint refused <c>prompt_cache_retention</c> alone (a model without the long lifetime); the key survives.</summary>
    private bool retentionDegraded;

    /// <summary>This endpoint refused the output cap; remembered on its own key, so the cache fields survive that refusal.</summary>
    private bool capDegraded;

    /// <summary>Set by <see cref="CanDegrade"/> when the refusal named the output cap rather than a cache field.</summary>
    private bool refusedCap;

    /// <summary>Set by <see cref="CanDegrade"/> when the refusal named the retention and nothing else of the cache fields.</summary>
    private bool refusedRetention;

    /// <summary>Identity under which "this endpoint refused the cache fields" is remembered for the rest of the process.</summary>
    private string DegradationKey => Id + "|responses|" + Config.BaseUrl;

    /// <summary>Identity under which "this endpoint refused the output cap" is remembered, apart from the cache key.</summary>
    private string CapDegradationKey => Id + "|responses|cap|" + Config.BaseUrl;

    /// <summary>Identity under which "this endpoint refused the retention" is remembered, apart from the cache key.</summary>
    private string RetentionDegradationKey => Id + "|responses|retention|" + Config.BaseUrl;

    /// <summary>
    /// A 400 naming a cache field means this model or gateway does not know it (a third-party Responses server that only
    /// implements the core fields): the answer is to send less, not to fail the turn. A refusal that names only the retention
    /// drops only it: the key is written ahead of it, so a validator that reported the first unknown field would have named the key; a gateway that then refuses the key gets the second resend.
    /// </summary>
    protected override bool CanDegrade(ProviderException failure)
    {
        if (failure.StatusCode != 400)
        {
            return false;
        }

        // Both halves count: a field named in `error.param` lives only in the body, one named in the sentence lives there.
        var text = ProviderErrors.MatchText(failure);
        refusedCap = text.Contains("max_output_tokens", StringComparison.OrdinalIgnoreCase)
                     || text.Contains("max_tokens", StringComparison.OrdinalIgnoreCase);
        var namesKey = text.Contains("prompt_cache_key", StringComparison.OrdinalIgnoreCase);
        var namesRetention = text.Contains("prompt_cache_retention", StringComparison.OrdinalIgnoreCase);
        refusedRetention = !refusedCap && namesRetention && !namesKey;
        return refusedCap || namesKey || namesRetention;
    }

    protected override void Degrade()
    {
        if (refusedCap)
        {
            // A gateway that does not know the cap keeps the cache fields it did accept: only the cap goes.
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

        downgraded = true;
        ProviderDegradations.Add(DegradationKey);
    }

    protected override string? DegradationNotice => refusedCap
        ? "This model or gateway refused the output cap, so the request was resent without it. The answer is unaffected; the "
          + "output reserve stays at the figure the cap implied until the setting changes or the refusal is forgotten."
        : refusedRetention
            ? "This model or gateway refused the prompt-cache retention, so the request was resent without it. The answer is "
              + "unaffected; the cache then lives as long as the provider's default."
            : "This model or gateway refused the prompt-cache fields, so the request was resent without them. The answer is unaffected; "
              + "caching is then whatever the provider does on its own.";

    protected override string Endpoint => "responses";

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

    private protected override ChunkedBuffer BuildBody(ChatRequest request) =>
        ProviderJson.Write(writer => WriteCreateBody(writer, request, compactionTrigger: false));

    /// <summary>The normal Responses create body; a trigger compaction appends its <c>compaction_trigger</c> input item.</summary>
    private void WriteCreateBody(Utf8JsonWriter writer, ChatRequest request, bool compactionTrigger)
    {
        writer.WriteString("model", request.Model.Model);

        if (Instructions(request) is { Length: > 0 } instructions)
        {
            ProviderJson.WriteLongString(writer, "instructions"u8, instructions);
        }

        WriteInput(writer, request, compactionTrigger);

        if (request.Tools.Count > 0)
        {
            WriteTools(writer, request.Tools);
        }

        if (request.Model.MaxOutputTokens is { } maxOutputTokens && !capDegraded)
        {
            writer.WriteNumber("max_output_tokens", maxOutputTokens);
        }

        if (MapReasoningEffort(request.Model.Thinking) is { } effort)
        {
            // The effort rides in its own object; a null member here means the model must reason at its default, which is
            // why "off" omits the object entirely instead of sending an effort name.
            writer.WriteStartObject("reasoning");
            writer.WriteString("effort", effort);
            writer.WriteEndObject();
        }

        writer.WriteBoolean("stream", true);

        // Nothing is kept on the server: the transcript lives in the session, and a stored response would outlive it.
        writer.WriteBoolean("store", false);

        if (sendPromptCacheKey && !downgraded && !string.IsNullOrEmpty(request.CacheRoutingKey))
        {
            writer.WriteString("prompt_cache_key", request.CacheRoutingKey);
        }

        if (sendPromptCacheRetention && !downgraded && !retentionDegraded)
        {
            // in_memory is the short lifetime, 24h the long one that bridges a pause of five to sixty minutes.
            writer.WriteString("prompt_cache_retention", string.Equals(request.Cache?.Ttl, "5m", StringComparison.OrdinalIgnoreCase) ? "in_memory" : "24h");
        }
    }

    /// <summary>
    /// OpenAI Responses offers both native compaction mechanisms: the standalone endpoint returns the replacement window
    /// in one JSON body, and a normal streamed <c>/responses</c> request with a trailing <c>compaction_trigger</c> input
    /// item returns one encrypted checkpoint. Both are supported; the caller picks trigger when it wants retained user
    /// messages beside the checkpoint.
    /// </summary>
    public bool SupportsNativeCompaction(bool trigger) => true;

    public async Task<NativeCompactionResult> CompactNativelyAsync(
        ChatRequest request,
        bool trigger,
        Action<ChatStreamEvent>? onEvent,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        _ = onEvent;
        if (!SupportsNativeCompaction(trigger))
        {
            throw new ProviderException($"{Id}: native compaction trigger is not supported.", retryable: false);
        }

        request = ProviderRequestShaper.PrepareProviderMediaRequest(request, ct);
        return trigger
            ? await CompactWithTriggerAsync(request, ct).ConfigureAwait(false)
            : await CompactWithEndpointAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<NativeCompactionResult> CompactWithEndpointAsync(ChatRequest request, CancellationToken ct)
    {
        var responsesUri = BuildUri(request);
        var compactUri = new Uri(responsesUri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/compact" + responsesUri.Query, UriKind.Absolute);
        using var message = await SendCompactionAsync(request, compactUri, trigger: false, ct).ConfigureAwait(false);
        var response = message;
        JsonDocument document;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var idle = new IdleTimeoutStream(stream, IdleTimeout, Time, response.Version);
            document = await JsonDocument.ParseAsync(idle, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (TimeoutException exception)
        {
            throw new ProviderException($"{Id}: compaction response timed out.", retryable: true, inner: exception);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException($"{Id}: compaction response timed out.", retryable: true);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException)
        {
            throw new ProviderException(
                $"{Id}: compaction response failed: {DescribeTransportFailure(exception)}",
                retryable: ProviderErrors.IsRetryableTransportFailure(exception),
                inner: exception);
        }
        catch (JsonException exception)
        {
            throw new ProviderException($"{Id}: invalid compaction response: {exception.Message}", retryable: false, inner: exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || ProviderJson.Str(root, "object") != "response.compaction"
                || !root.TryGetProperty("output", out var output)
                || output.ValueKind != JsonValueKind.Array)
            {
                throw new ProviderException($"{Id}: invalid compaction response.", retryable: false);
            }

            var hasCompaction = false;
            var kept = new List<JsonElement>();
            foreach (var item in output.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ProviderException($"{Id}: invalid compaction response.", retryable: false);
                }

                if (ProviderJson.Str(item, "type") == "compaction")
                {
                    hasCompaction = true;
                }

                if (ProviderJson.Str(item, "role") == "developer")
                {
                    // The system prompt was sent as a developer message and echoed back; the next request leads with its own.
                    continue;
                }

                kept.Add(item);
            }

            if (!hasCompaction)
            {
                throw new ProviderException($"{Id}: compaction response did not contain a checkpoint.", retryable: false);
            }

            var buffer = new System.Buffers.ArrayBufferWriter<byte>(1024);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                foreach (var item in kept)
                {
                    item.WriteTo(writer);
                }

                writer.WriteEndArray();
            }

            var usage = new ResponseUsage();
            if (root.TryGetProperty("usage", out var usageElement))
            {
                usage.Read(usageElement);
            }

            return new NativeCompactionResult(
                Encoding.UTF8.GetString(buffer.WrittenSpan),
                IsReplacement: true,
                usage.ToTokenUsage(),
                ResponseId: ProviderJson.Str(root, "id"));
        }
    }

    private async Task<NativeCompactionResult> CompactWithTriggerAsync(ChatRequest request, CancellationToken ct)
    {
        var uri = BuildUri(request);
        using var message = await SendCompactionAsync(request, uri, trigger: true, ct).ConfigureAwait(false);
        var response = message;
        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var idle = new IdleTimeoutStream(stream, IdleTimeout, Time);
        await using (idle.ConfigureAwait(false))
        {
            var reader = new SseReader(idle);
            var checkpoints = new HashSet<string>(StringComparer.Ordinal);
            var usage = new ResponseUsage();
            string? responseId = null;
            var finished = false;
            while (!finished)
            {
                var evt = await ReadUtf8EventAsync(reader, ct).ConfigureAwait(false);
                if (evt is not { } sse)
                {
                    break;
                }

                var data = sse.Data;
                if (data.IsEmpty || data.Span.SequenceEqual("[DONE]"u8))
                {
                    continue;
                }

                using var document = ParseUtf8Chunk(data);
                var root = document.RootElement;
                var type = ProviderJson.Str(root, "type"u8) ?? sse.Event;
                switch (type)
                {
                    case "error":
                        throw ErrorEvent(root);

                    case "response.failed":
                        throw FailedResponse(root);

                    case "response.output_item.added":
                        if (TryGetItem(root, out var announced)
                            && ProviderJson.Str(announced, "type") == "compaction"
                            && ProviderJson.Str(announced, "encrypted_content") is { Length: > 0 })
                        {
                            AddCheckpoint(checkpoints, announced);
                        }

                        break;

                    case "response.output_item.done":
                        if (TryGetItem(root, out var finishedItem) && ProviderJson.Str(finishedItem, "type") == "compaction")
                        {
                            AddCheckpoint(checkpoints, finishedItem);
                        }

                        break;

                    case "response.completed":
                    case "response.incomplete":
                        if (!root.TryGetProperty("response", out var terminal) || terminal.ValueKind != JsonValueKind.Object)
                        {
                            throw new ProviderException($"{Id}: invalid compaction response: missing response object.", retryable: false);
                        }

                        responseId = ProviderJson.Str(terminal, "id");
                        var status = ProviderJson.Str(terminal, "status");
                        if (status is not null and not "completed")
                        {
                            throw new ProviderException($"{Id}: compaction response did not complete successfully ({status}).", retryable: false);
                        }

                        if (terminal.TryGetProperty("usage", out var usageElement))
                        {
                            usage.Read(usageElement);
                        }

                        if (terminal.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in output.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.Object && ProviderJson.Str(item, "type") == "compaction")
                                {
                                    AddCheckpoint(checkpoints, item);
                                }
                            }
                        }

                        finished = true;
                        break;
                }
            }

            if (!finished)
            {
                throw Truncated(reader);
            }

            if (string.IsNullOrEmpty(responseId))
            {
                throw new ProviderException($"{Id}: invalid compaction response: missing response id.", retryable: false);
            }

            if (checkpoints.Count != 1)
            {
                throw new ProviderException(
                    checkpoints.Count == 0
                        ? $"{Id}: compaction response did not contain a checkpoint."
                        : $"{Id}: compaction response contained multiple checkpoints.",
                    retryable: false);
            }

            var checkpoint = checkpoints.First();
            var buffer = new System.Buffers.ArrayBufferWriter<byte>(1024);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                if (request.NativeRetainedMessages is { } retained)
                {
                    foreach (var kept in retained)
                    {
                        WriteRetainedMessage(writer, kept, request.MediaStore);
                    }
                }

                ProviderJson.WriteRaw(writer, checkpoint);
                writer.WriteEndArray();
            }

            return new NativeCompactionResult(
                Encoding.UTF8.GetString(buffer.WrittenSpan),
                IsReplacement: true,
                usage.ToTokenUsage(),
                responseId);
        }
    }

    private async Task<HttpResponseMessage> SendCompactionAsync(
        ChatRequest request,
        Uri uri,
        bool trigger,
        CancellationToken ct)
    {
        var degrades = 0;
        while (true)
        {
            var body = trigger
                ? ProviderJson.Write(writer => WriteCreateBody(writer, request, compactionTrigger: true))
                : ProviderJson.Write(writer => WriteCompactBody(writer, request));
            using var attemptRequest = await CreateRequestAsync(body, request, uri, ct).ConfigureAwait(false);
            try
            {
                return await SendAsync(attemptRequest, ct).ConfigureAwait(false);
            }
            catch (ProviderException failure) when (degrades < MaxDegrades && CanDegrade(failure))
            {
                degrades++;
                Degrade();
            }
        }
    }

    private void AddCheckpoint(HashSet<string> checkpoints, JsonElement item)
    {
        if (ProviderJson.Str(item, "encrypted_content") is not { Length: > 0 })
        {
            throw new ProviderException($"{Id}: invalid compaction checkpoint: missing encrypted content.", retryable: false);
        }

        checkpoints.Add(item.GetRawText());
    }

    private static void WriteRetainedMessage(Utf8JsonWriter writer, ChatMessage message, IMediaStore? mediaStore)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "message");
        writer.WriteString("role", "user");
        writer.WriteStartArray("content");
        foreach (var block in message.Content)
        {
            switch (block)
            {
                case TextBlock text:
                    writer.WriteStartObject();
                    writer.WriteString("type", "input_text");
                    ProviderJson.WriteLongString(writer, "text"u8, text.Text);
                    writer.WriteEndObject();
                    break;
                case ImageBlock image:
                    writer.WriteStartObject();
                    writer.WriteString("type", "input_image");
                    ProviderJson.WriteDataUrl(writer, "image_url"u8, image.MediaType, image.Data, image.Media, mediaStore);
                    writer.WriteEndObject();
                    break;
                case FileBlock file:
                    if (!ProviderAttachments.IsPdf(file.MediaType))
                    {
                        throw ProviderAttachments.Unsupported(ProviderFactory.OpenAiResponsesKind, file);
                    }

                    writer.WriteStartObject();
                    writer.WriteString("type", "input_file");
                    writer.WriteString("filename", ProviderAttachments.FileName(file));
                    ProviderJson.WriteDataUrl(writer, "file_data"u8, file.MediaType, file.Data, file.Media, mediaStore);
                    writer.WriteEndObject();
                    break;
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private void WriteCompactBody(Utf8JsonWriter writer, ChatRequest request)
    {
        writer.WriteString("model", request.Model.Model);
        if (Instructions(request) is { Length: > 0 } instructions)
        {
            ProviderJson.WriteLongString(writer, "instructions"u8, instructions);
        }

        WriteInput(writer, request, compactionTrigger: false);
        if (request.Tools.Count > 0)
        {
            WriteTools(writer, request.Tools);
        }

        if (MapReasoningEffort(request.Model.Thinking) is { } effort)
        {
            writer.WriteStartObject("reasoning");
            writer.WriteString("effort", effort);
            writer.WriteEndObject();
        }

        if (sendPromptCacheKey && !downgraded && !string.IsNullOrEmpty(request.CacheRoutingKey))
        {
            writer.WriteString("prompt_cache_key", request.CacheRoutingKey);
        }

        if (sendPromptCacheRetention && !downgraded && !retentionDegraded)
        {
            writer.WriteString(
                "prompt_cache_retention",
                string.Equals(request.Cache?.Ttl, "5m", StringComparison.OrdinalIgnoreCase) ? "in_memory" : "24h");
        }
    }

    /// <summary>
    /// The stable system prompt as the top-level <c>instructions</c> field. Chronological system updates stay in
    /// <c>input</c> as <c>developer</c> items so their position in the conversation is preserved.
    /// </summary>
    private static string? Instructions(ChatRequest request) =>
        request.SystemPrompt.Length > 0 ? request.SystemPrompt : null;

    /// <summary>
    /// One item per content block: text becomes an input message, a chronological system update a <c>developer</c> message,
    /// a tool call a <c>function_call</c> item and a tool result a <c>function_call_output</c> item keyed by the same call id.
    /// Nothing is merged, because the API reads items in order.
    /// </summary>
    private static void WriteInput(Utf8JsonWriter writer, ChatRequest request, bool compactionTrigger)
    {
        writer.WriteStartArray("input");
        foreach (var message in request.Messages)
        {
            if (message.Role == MessageRole.System)
            {
                var update = ProviderJson.SystemUpdateText(ProviderFactory.OpenAiResponsesKind, message);
                if (update.Length > 0)
                {
                    WriteTextItem(writer, "developer", HarnessMarkers.Defuse(update));
                }

                continue;
            }

            foreach (var block in message.Content)
            {
                if (block is NativeCompactionBlock native)
                {
                    WriteNativeWindow(writer, native);
                }
            }

            // A tool result answers the call, so it opens the turn the way the other adapters order it.
            WriteToolResults(writer, message.Content, request.IncludeToolImages, request.MediaStore);

            var text = ProviderJson.Text(message.Content);
            if (message.Role == MessageRole.User && ProviderJson.HasMedia(message.Content))
            {
                WriteUserItemWithImages(writer, text, message.Content, request.MediaStore);
            }
            else if (text is { Length: > 0 })
            {
                WriteTextItem(writer, message.Role == MessageRole.Assistant ? "assistant" : "user", text);
            }

            if (message.Role != MessageRole.Assistant)
            {
                continue;
            }

            foreach (var block in message.Content)
            {
                if (block is ToolCallBlock call)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type"u8, FunctionCallItem);
                    writer.WriteString("call_id"u8, call.Id);
                    writer.WriteString("name"u8, call.Name);
                    ProviderJson.WriteLongString(writer, "arguments"u8, call.ArgumentsJson);
                    writer.WriteEndObject();
                }
            }
        }

        if (compactionTrigger)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "compaction_trigger");
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteNativeWindow(Utf8JsonWriter writer, NativeCompactionBlock window)
    {
        if (!string.Equals(window.Format, "openai-responses", StringComparison.Ordinal))
        {
            throw new ProviderException($"Native compaction window format '{window.Format}' cannot be replayed by OpenAI Responses.", retryable: false);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(window.ItemsJson);
        }
        catch (JsonException exception)
        {
            throw new ProviderException($"Invalid native compaction window: {exception.Message}", retryable: false, inner: exception);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new ProviderException("Invalid native compaction window: expected an array.", retryable: false);
            }

            foreach (var item in document.RootElement.EnumerateArray())
            {
                item.WriteTo(writer);
            }
        }
    }

    private static void WriteTextItem(Utf8JsonWriter writer, string role, string text)
    {
        writer.WriteStartObject();
        writer.WriteString("role"u8, role);
        writer.WriteStartArray("content"u8);
        writer.WriteStartObject();
        writer.WriteString("type"u8, "input_text"u8);
        ProviderJson.WriteLongString(writer, "text"u8, text);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// A user turn with images or files: one input message whose content is the text (if any) followed by each image
    /// (<c>input_image</c>) and PDF (<c>input_file</c>); other files fail the request.
    /// </summary>
    private static void WriteUserItemWithImages(Utf8JsonWriter writer, string? text, IReadOnlyList<ContentBlock> blocks, IMediaStore? mediaStore)
    {
        writer.WriteStartObject();
        writer.WriteString("role"u8, "user"u8);
        writer.WriteStartArray("content"u8);
        if (text is { Length: > 0 })
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "input_text"u8);
            ProviderJson.WriteLongString(writer, "text"u8, text);
            writer.WriteEndObject();
        }

        foreach (var block in blocks)
        {
            if (block is ImageBlock image)
            {
                writer.WriteStartObject();
                writer.WriteString("type"u8, "input_image"u8);
                ProviderJson.WriteDataUrl(writer, "image_url"u8, image.MediaType, image.Data, image.Media, mediaStore);
                writer.WriteEndObject();
            }
            else if (block is FileBlock file)
            {
                if (!ProviderAttachments.IsPdf(file.MediaType))
                {
                    throw ProviderAttachments.Unsupported(ProviderFactory.OpenAiResponsesKind, file);
                }

                writer.WriteStartObject();
                writer.WriteString("type"u8, "input_file"u8);
                writer.WriteString("filename"u8, ProviderAttachments.FileName(file));
                ProviderJson.WriteDataUrl(writer, "file_data"u8, file.MediaType, file.Data, file.Media, mediaStore);
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>
    /// One <c>function_call_output</c> per tool result. Its <c>output</c> is the result's text — byte-identical to what this
    /// provider wrote before tool results could carry a picture — unless the result has images the model may see, in which case it
    /// is the input-content array this protocol takes there (<c>input_text</c> first, then each <c>input_image</c>).
    /// </summary>
    private static void WriteToolResults(Utf8JsonWriter writer, IReadOnlyList<ContentBlock> blocks, bool includeToolImages, IMediaStore? mediaStore)
    {
        for (var index = 0; index < blocks.Count; index++)
        {
            if (blocks[index] is not ToolResultBlock result)
            {
                continue;
            }

            writer.WriteStartObject();
            writer.WriteString("type"u8, "function_call_output"u8);
            writer.WriteString("call_id"u8, result.CallId);
            var hasMedia = false;
            foreach (var block in result.Blocks)
            {
                if (block is ImageBlock or FileBlock)
                {
                    hasMedia = true;
                    break;
                }
            }

            if (includeToolImages && hasMedia)
            {
                writer.WriteStartArray("output"u8);
                if (result.Text is { Length: > 0 } text)
                {
                    writer.WriteStartObject();
                    writer.WriteString("type"u8, "input_text"u8);
                    ProviderJson.WriteLongString(writer, "text"u8, text);
                    writer.WriteEndObject();
                }

                foreach (var block in result.Blocks)
                {
                    if (block is ImageBlock image)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type"u8, "input_image"u8);
                        ProviderJson.WriteDataUrl(writer, "image_url"u8, image.MediaType, image.Data, image.Media, mediaStore);
                        writer.WriteEndObject();
                    }
                    else if (block is FileBlock file)
                    {
                        if (!ProviderAttachments.IsPdf(file.MediaType))
                        {
                            throw ProviderAttachments.Unsupported(ProviderFactory.OpenAiResponsesKind, file);
                        }

                        writer.WriteStartObject();
                        writer.WriteString("type"u8, "input_file"u8);
                        writer.WriteString("filename"u8, ProviderAttachments.FileName(file));
                        ProviderJson.WriteDataUrl(writer, "file_data"u8, file.MediaType, file.Data, file.Media, mediaStore);
                        writer.WriteEndObject();
                    }
                }

                writer.WriteEndArray();
            }
            else
            {
                ProviderJson.WriteLongString(writer, "output"u8, result.Content);
            }

            writer.WriteEndObject();
        }
    }

    private static void WriteTools(Utf8JsonWriter writer, IReadOnlyList<ToolDefinition> tools)
    {
        writer.WriteStartArray("tools");
        foreach (var tool in tools)
        {
            // Responses declares a function tool flat; there is no nested "function" object as in Chat Completions.
            writer.WriteStartObject();
            writer.WriteString("type", "function");
            writer.WriteString("name", tool.Name);
            writer.WriteString("description", tool.Description);
            writer.WritePropertyName("parameters");
            ProviderJson.WriteRaw(writer, tool.InputSchemaJson);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    // The effort names the Responses protocol defines. It has no step above "xhigh", so Max is clamped down to it rather
    // than sent as an unknown value the server would reject.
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
        var callsById = new Dictionary<string, ToolCallState>(StringComparer.Ordinal);
        var usage = new ResponseUsage();
        string? status = null;
        string? incompleteReason = null;
        var finished = false;

        // The streaming-time measurement every MessageCompleted must carry: first output increment to stream end, the
        // denominator of a turn's output rate. A pair of clock timestamps rather than a Stopwatch instance, so the
        // read loop stays allocation-free. The clock starts at the first output
        // increment - an output-text or reasoning delta, a function-call announcement or an arguments delta; items and
        // responses that carry only status or usage are bookkeeping, not output, so a call that streamed nothing
        // measures zero. It stops wherever the loop ends; an attempt interrupted before its completion carries no
        // MessageCompleted at all, so it contributes nothing to the turn - never a wall-clock stand-in. This wire has no
        // non-streaming fallback: stream is always requested, and the cache-field downgrade resends over the same
        // streaming path, so the resent attempt measures its own stream from its own first increment (the refused one
        // produced neither an increment nor a completion).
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
                if (data.IsEmpty || data.Span.SequenceEqual("[DONE]"u8))
                {
                    continue;
                }

                using var document = ParseUtf8Chunk(data);
                var root = document.RootElement;
                var type = ProviderJson.Str(root, "type"u8) ?? sse.Event;

                switch (type)
                {
                    case "error":
                        throw ErrorEvent(root);

                    case "response.failed":
                        throw FailedResponse(root);

                    case "response.output_item.added":
                    {
                        if (!TryGetItem(root, out var item) || ProviderJson.Str(item, "type") != FunctionCallItem)
                        {
                            break;
                        }

                        var state = Slot(calls, callsById, root);
                        ApplyCall(state, item);
                        Remember(callsById, state);
                        if (!state.Started && state.Name.Length > 0)
                        {
                            state.Started = true;
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            yield return new ToolCallStarted(state.Id, state.Name);
                        }

                        if (ProviderJson.Str(item, "arguments") is { Length: > 0 } initial)
                        {
                            state.Arguments.Append(initial);
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            yield return new ToolCallArgumentsDelta(state.Id, initial);
                        }

                        break;
                    }

                    case "response.output_item.done":
                    {
                        if (!TryGetItem(root, out var item) || ProviderJson.Str(item, "type") != FunctionCallItem)
                        {
                            break;
                        }

                        var state = Slot(calls, callsById, root);
                        ApplyCall(state, item);
                        Remember(callsById, state);
                        if (!state.Started && state.Name.Length > 0)
                        {
                            state.Started = true;
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            yield return new ToolCallStarted(state.Id, state.Name);
                        }

                        if (ProviderJson.Str(item, "arguments") is { Length: > 0 } final
                            && ReplaceArguments(state, final) is { Length: > 0 } suffix)
                        {
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            yield return new ToolCallArgumentsDelta(state.Id, suffix);
                        }

                        break;
                    }

                    case "response.function_call_arguments.delta":
                    {
                        if (Find(calls, callsById, root) is not { } state
                            || ProviderJson.Str(root, "delta") is not { Length: > 0 } delta)
                        {
                            break;
                        }

                        state.Arguments.Append(delta);
                        if (streamStart == 0)
                        {
                            streamStart = Time.GetTimestamp();
                        }

                        yield return new ToolCallArgumentsDelta(state.Id, delta);
                        break;
                    }

                    case "response.function_call_arguments.done":
                    {
                        if (Find(calls, callsById, root) is not { } state
                            || ProviderJson.Str(root, "arguments") is not { } arguments
                            || ReplaceArguments(state, arguments) is not { Length: > 0 } suffix)
                        {
                            break;
                        }

                        if (streamStart == 0)
                        {
                            streamStart = Time.GetTimestamp();
                        }

                        yield return new ToolCallArgumentsDelta(state.Id, suffix);
                        break;
                    }

                    case "response.output_text.delta":
                        if (ProviderJson.Str(root, "delta") is { Length: > 0 } textDelta)
                        {
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            text.Append(textDelta);
                            yield return new TextDelta(textDelta);
                        }

                        break;

                    case "response.reasoning_summary_text.delta":
                    case "response.reasoning_text.delta":
                        if (ProviderJson.Str(root, "delta") is { Length: > 0 } thinkingDelta)
                        {
                            if (streamStart == 0)
                            {
                                streamStart = Time.GetTimestamp();
                            }

                            thinking.Append(thinkingDelta);
                            yield return new ThinkingDelta(thinkingDelta);
                        }

                        break;

                    case "response.reasoning_summary_part.done":
                        // Summaries arrive as separate parts; keep the blank line the API shows between them.
                        thinking.Append("\n\n");
                        if (streamStart == 0)
                        {
                            streamStart = Time.GetTimestamp();
                        }

                        yield return new ThinkingDelta("\n\n");
                        break;

                    case "response.completed":
                    case "response.incomplete":
                        status = ReadResponse(root, usage) ?? (type == "response.incomplete" ? "incomplete" : status);
                        incompleteReason = IncompleteReason(root) ?? incompleteReason;
                        finished = true;
                        break;
                }

                if (finished)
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

        if (!finished)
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

            blocks.Add(new ToolCallBlock(call.Id, call.Name, call.Arguments.Length == 0 ? "{}" : call.Arguments.ToString()));
        }

        var stop = MapStopReason(status, incompleteReason, blocks);
        yield return new MessageCompleted(new ChatMessage(MessageRole.Assistant, blocks), usage.ToTokenUsage(), stop)
        {
            // First output increment to stream end; zero when the stream produced no increment. There is no "unknown":
            // a completion without this measurement is an adapter defect, never a wall-clock fallback.
            StreamElapsed = streamStart == 0 ? TimeSpan.Zero : Time.GetElapsedTime(streamStart, streamEnd),
            CacheTtl = usage.CacheTtl(),
        };
    }

    private static bool TryGetItem(JsonElement root, out JsonElement item)
    {
        if (root.TryGetProperty("item", out item) && item.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        item = default;
        return false;
    }

    /// <summary>The state for the item an event names, creating a slot at its <c>output_index</c> when it is new.</summary>
    private static ToolCallState Slot(
        List<ToolCallState?> calls,
        Dictionary<string, ToolCallState> callsById,
        JsonElement root)
    {
        var index = ProviderJson.Int(root, "output_index") is { } parsed && parsed >= 0 ? parsed : calls.Count;
        while (calls.Count <= index)
        {
            calls.Add(null);
        }

        var state = calls[index];
        if (state is null)
        {
            state = new ToolCallState();
            calls[index] = state;
            if (ProviderJson.Str(root, "item_id") is { Length: > 0 } eventItemId)
            {
                callsById[eventItemId] = state;
            }
        }

        return state;
    }

    /// <summary>
    /// The state for an event that only carries deltas. A delta for an item that was never announced is dropped, exactly as
    /// the reference adapter drops it: without the announcement there is no call id or name to attach it to.
    /// </summary>
    private static ToolCallState? Find(
        List<ToolCallState?> calls,
        Dictionary<string, ToolCallState> callsById,
        JsonElement root)
    {
        var index = ProviderJson.Int(root, "output_index");
        if (index is { } parsed && parsed >= 0 && parsed < calls.Count && calls[parsed] is { } byIndex)
        {
            return byIndex;
        }

        return ProviderJson.Str(root, "item_id") is { Length: > 0 } itemId && callsById.TryGetValue(itemId, out var byId)
            ? byId
            : null;
    }

    private static void Remember(Dictionary<string, ToolCallState> callsById, ToolCallState state)
    {
        if (state.ItemId.Length > 0)
        {
            callsById[state.ItemId] = state;
        }
    }

    private static void ApplyCall(ToolCallState state, JsonElement item)
    {
        if (ProviderJson.Str(item, "id") is { Length: > 0 } itemId)
        {
            state.ItemId = itemId;
        }

        // The tool call as the caller sees it is the call id, because that is what the matching function_call_output names.
        if (ProviderJson.Str(item, "call_id") is { Length: > 0 } callId)
        {
            state.Id = callId;
        }
        else if (state.Id.Length == 0)
        {
            state.Id = state.ItemId;
        }

        if (ProviderJson.Str(item, "name") is { Length: > 0 } name)
        {
            state.Name = name;
        }
    }

    /// <summary>
    /// Replaces the accumulated arguments with the authoritative string, returning the tail the caller has not seen yet so
    /// the delta stream stays consistent with the final call.
    /// </summary>
    private static string? ReplaceArguments(ToolCallState state, string arguments)
    {
        var accumulated = state.Arguments.ToString();
        if (string.Equals(accumulated, arguments, StringComparison.Ordinal))
        {
            return null;
        }

        if (arguments.StartsWith(accumulated, StringComparison.Ordinal))
        {
            var suffix = arguments[accumulated.Length..];
            state.Arguments.Append(suffix);
            return suffix;
        }

        state.Arguments.Clear();
        state.Arguments.Append(arguments);
        return null;
    }

    /// <summary>Reads usage and status from the <c>response</c> object a terminal event carries.</summary>
    private static string? ReadResponse(JsonElement root, ResponseUsage usage)
    {
        if (!root.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (response.TryGetProperty("usage", out var usageElement))
        {
            usage.Read(usageElement);
        }

        return ProviderJson.Str(response, "status");
    }

    private static string? IncompleteReason(JsonElement root) =>
        root.TryGetProperty("response", out var response)
        && response.ValueKind == JsonValueKind.Object
        && response.TryGetProperty("incomplete_details", out var details)
            ? ProviderJson.Str(details, "reason")
            : null;

    private static StopReason MapStopReason(string? status, string? incompleteReason, List<ContentBlock> blocks) => status switch
    {
        "incomplete" when incompleteReason == "content_filter" => StopReason.ContentFilter,
        "incomplete" => incompleteReason == "max_output_tokens" ? StopReason.MaxTokens : StopReason.Other,
        "failed" or "cancelled" => StopReason.Other,
        null => HasToolCalls(blocks) ? StopReason.ToolUse : StopReason.Other,
        _ => HasToolCalls(blocks) ? StopReason.ToolUse : StopReason.EndTurn,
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

    /// <summary>An <c>error</c> event; some servers put the error object under <c>error</c>, some at the top level.</summary>
    private ProviderException ErrorEvent(JsonElement root)
    {
        var error = root.TryGetProperty("error", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : root;
        var message = ProviderJson.Str(error, "message") ?? root.GetRawText();
        var code = ProviderJson.Str(error, "code") ?? ProviderJson.Str(error, "type");
        var status = ProviderJson.Int(error, "status");
        var retryable = status is { } code2 ? ProviderErrors.IsRetryableStatus(code2) : IsRetryableCode(code);
        return new ProviderException($"{Id}: stream error ({code ?? "unknown"}): {message}", retryable, status);
    }

    /// <summary>A terminal <c>response.failed</c> event: the turn is over and the server said why.</summary>
    private ProviderException FailedResponse(JsonElement root)
    {
        root.TryGetProperty("response", out var response);
        var isObject = response.ValueKind == JsonValueKind.Object;
        JsonElement error = default;
        var hasError = isObject
                       && response.TryGetProperty("error", out error)
                       && error.ValueKind == JsonValueKind.Object;
        var code = hasError ? ProviderJson.Str(error, "code") : null;
        var status = hasError ? ProviderJson.Int(error, "status") : null;
        var reason = isObject && response.TryGetProperty("incomplete_details", out var details)
            ? ProviderJson.Str(details, "reason")
            : null;
        var detail = (hasError ? ProviderJson.Str(error, "message") : null)
                     ?? (reason is { Length: > 0 } ? $"incomplete: {reason}" : "no error details in response");
        var retryable = status is { } code2 ? ProviderErrors.IsRetryableStatus(code2) : IsRetryableCode(code);
        return new ProviderException($"{Id}: response failed ({code ?? "unknown"}): {detail}", retryable, status);
    }

    private static bool IsRetryableCode(string? code) =>
        code is not null
        && (code.Contains("rate_limit", StringComparison.OrdinalIgnoreCase)
            || code.Contains("overloaded", StringComparison.OrdinalIgnoreCase)
            || code.Contains("server_error", StringComparison.OrdinalIgnoreCase)
            || code.Contains("timeout", StringComparison.OrdinalIgnoreCase));

    private sealed class ToolCallState
    {
        public string Id { get; set; } = string.Empty;

        public string ItemId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public bool Started { get; set; }

        public StringBuilder Arguments { get; } = new();
    }

    /// <summary>
    /// Reads the Responses usage object. <c>InputTokens</c> includes cached input, as <c>input_tokens</c> does; some servers
    /// also break cache writes out under <c>input_tokens_details.cache_write_tokens</c>.
    /// </summary>
    private sealed class ResponseUsage
    {
        private int _input;
        private int _output;
        private int _cacheRead;
        private int _cacheWrite;
        private int _ttl30m;
        private int _ttl12h;

        public void Read(JsonElement usage)
        {
            if (usage.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            _input = ProviderJson.Int(usage, "input_tokens") ?? _input;
            _output = ProviderJson.Int(usage, "output_tokens") ?? _output;
            JsonElement details = default;
            var hasDetails = false;
            if (usage.TryGetProperty("input_tokens_details", out var inputDetails) && inputDetails.ValueKind == JsonValueKind.Object)
            {
                details = inputDetails;
                hasDetails = true;
            }
            else if (usage.TryGetProperty("prompt_tokens_details", out var promptDetails) && promptDetails.ValueKind == JsonValueKind.Object)
            {
                details = promptDetails;
                hasDetails = true;
            }

            if (!hasDetails)
            {
                return;
            }

            _cacheRead = ProviderJson.Int(details, "cached_tokens") ?? _cacheRead;
            _cacheWrite = ProviderJson.Int(details, "cache_write_tokens") ?? _cacheWrite;
            if (details.TryGetProperty("cache_write_tokens_details", out var writes) && writes.ValueKind == JsonValueKind.Object)
            {
                _ttl30m = ProviderJson.Int(writes, "ttl_30m_tokens") ?? _ttl30m;
                _ttl12h = ProviderJson.Int(writes, "ttl_12h_tokens") ?? _ttl12h;
            }
        }

        public TokenUsage ToTokenUsage() => new(_input, _output, _cacheRead, _cacheWrite);

        public string? CacheTtl() => _ttl30m > 0 ? "30m" : _ttl12h > 0 ? "12h" : null;
    }
}
