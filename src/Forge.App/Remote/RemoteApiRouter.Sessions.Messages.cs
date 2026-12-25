using System.Globalization;
using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Lifecycle;
using Forge.App.Logging;
using Forge.App.Services;
using Forge.App.ViewModels;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Forge.Workspace;
using ZLogger;

namespace Forge.App.Remote;

internal sealed partial class RemoteApiRouter
{
    // ---------------------------------------------------------------- messages (#16)

    private async Task<RemoteHttpResponse> MessagesAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var limit = request.QueryInt("limit", 50, 1, 200);
        var types = ParseTypes(request.QueryValue("types") ?? request.QueryValue("type"));
        var rows = new List<MessageRow>();
        var compactions = await store.GetCompactionsAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        await foreach (var message in store.ReadAsync(sessionId, 1, null, request.CancellationToken).ConfigureAwait(false))
        {
            var rowType = message.Message.Kind switch
            {
                MessageKind.Synthetic => "synthetic",
                MessageKind.Skill => "skill",
                MessageKind.Shell => "shell",
                MessageKind.LocationSwitched => "location-switched",
                _ => message.Message.Role switch
                {
                    MessageRole.User => "user",
                    MessageRole.Assistant => "assistant",
                    MessageRole.Tool => "tool",
                    _ => "system",
                },
            };
            if (types is not null && !types.Contains(rowType))
            {
                continue;
            }

            rows.Add(new MessageRow(
                string.IsNullOrEmpty(message.MessageId) ? SessionMessageIds.ForMessage(message.Seq) : message.MessageId,
                message.Seq,
                "message",
                rowType,
                message.Message,
                null,
                message.Usage,
                message.At,
                message.ModelKey,
                message.InjectedTokens));
        }

        foreach (var compaction in compactions)
        {
            if (types is not null && !types.Contains("compaction"))
            {
                continue;
            }

            rows.Add(new MessageRow(
                SessionMessageIds.ForCompaction(compaction.Seq),
                compaction.Seq,
                "compaction",
                "compaction",
                null,
                compaction,
                compaction.Usage,
                compaction.At,
                compaction.Model,
                0));
        }

        rows.Sort(static (left, right) => left.Seq.CompareTo(right.Seq));

        var before = request.QueryValue("before");
        var after = request.QueryValue("after");
        var around = request.QueryValue("around") ?? request.QueryValue("anchor");
        int start;
        int end;
        if (before is not null)
        {
            var index = FindRowIndex(rows, before);
            if (index < 0)
            {
                return RemoteJson.NotFound($"Message not found: {before}");
            }

            end = index;
            start = Math.Max(0, end - limit);
        }
        else if (after is not null)
        {
            var index = FindRowIndex(rows, after);
            if (index < 0)
            {
                return RemoteJson.NotFound($"Message not found: {after}");
            }

            start = index + 1;
            end = Math.Min(rows.Count, start + limit);
        }
        else if (around is not null)
        {
            var index = FindRowIndex(rows, around);
            if (index < 0)
            {
                return RemoteJson.NotFound($"Message not found: {around}");
            }

            start = Math.Max(0, Math.Min(index - limit / 2, Math.Max(0, rows.Count - limit)));
            end = Math.Min(rows.Count, start + limit);
        }
        else
        {
            end = rows.Count;
            start = Math.Max(0, end - limit);
        }

        var page = rows.GetRange(start, Math.Max(0, end - start));
        var older = start > 0 && page.Count > 0 ? page[0].Id : null;
        var newer = end < rows.Count && page.Count > 0 ? page[^1].Id : null;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("data");
            foreach (var row in page)
            {
                WriteMessageRow(writer, row);
            }

            writer.WriteEndArray();
            if (older is not null)
            {
                writer.WriteString("older", older);
            }

            if (newer is not null)
            {
                writer.WriteString("newer", newer);
            }

            writer.WriteNumber("limit", limit);
            writer.WriteEndObject();
        }

        return RemoteHttpResponse.Json(200, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    private sealed record MessageRow(
        string Id,
        long Seq,
        string Kind,
        string Type,
        ChatMessage? Message,
        CompactionRecord? Compaction,
        TokenUsage? Usage,
        DateTimeOffset At,
        string? ModelKey,
        int InjectedTokens);

    private static HashSet<string>? ParseTypes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            set.Add(item.ToLowerInvariant());
        }

        return set.Count == 0 ? null : set;
    }

    private static int FindRowIndex(List<MessageRow> rows, string cursor)
    {
        for (var index = 0; index < rows.Count; index++)
        {
            if (string.Equals(rows[index].Id, cursor, StringComparison.Ordinal))
            {
                return index;
            }
        }

        if (SessionMessageIds.TryParse(cursor, out var compaction, out var seq))
        {
            var expectedKind = compaction ? "compaction" : "message";
            for (var index = 0; index < rows.Count; index++)
            {
                if (rows[index].Seq == seq && string.Equals(rows[index].Kind, expectedKind, StringComparison.Ordinal))
                {
                    return index;
                }
            }
        }

        return -1;
    }

    private static void WriteMessageRow(Utf8JsonWriter writer, MessageRow row)
    {
        writer.WriteStartObject();
        writer.WriteString("id", row.Id);
        writer.WriteNumber("seq", row.Seq);
        writer.WriteString("kind", row.Kind);
        writer.WriteString("type", row.Type);
        writer.WriteNumber("at", Ms(row.At));
        if (row.Message is { } message)
        {
            writer.WriteString("role", message.Role.ToString().ToLowerInvariant());
            writer.WriteString("text", MessageJson.ExtractVisibleText(message));
            if (message.Kind == MessageKind.Standard)
            {
                // default kind needs no marker
            }
            else
            {
                writer.WriteString("messageKind", message.Kind.ToString().ToLowerInvariant());
            }

            if (message.Description is not null)
            {
                writer.WriteString("description", message.Description);
            }

            if (message.Source is not null)
            {
                writer.WriteString("source", message.Source);
            }

            if (message.SkillName is not null)
            {
                writer.WriteString("skill", message.SkillName);
            }

            if (message.ShellCommand is not null)
            {
                writer.WriteString("shellCommand", message.ShellCommand);
            }

            if (message.Directory is not null)
            {
                writer.WriteString("directory", message.Directory);
            }

            writer.WriteStartArray("blocks");
            WriteContentBlocks(writer, message.Content);
            writer.WriteEndArray();
        }
        else if (row.Compaction is { } compaction)
        {
            writer.WriteString("status", compaction.Status.ToString().ToLowerInvariant());
            writer.WriteString("reason", compaction.Reason.ToString().ToLowerInvariant());
            writer.WriteString("summary", compaction.Summary);
            if (compaction.Error is not null)
            {
                writer.WriteString("error", compaction.Error);
            }

            if (compaction.ErrorType is not null)
            {
                writer.WriteString("errorType", compaction.ErrorType);
            }

            if (compaction.KeepSeq is { } keep)
            {
                writer.WriteNumber("keepSeq", keep);
            }

            if (compaction.ProviderId is not null)
            {
                writer.WriteString("provider", compaction.ProviderId);
            }

            if (compaction.Model is not null)
            {
                writer.WriteString("model", compaction.Model);
            }

            if (compaction.InputId is not null)
            {
                writer.WriteString("inputId", compaction.InputId);
            }
        }

        if (row.Usage is { } usage)
        {
            WriteUsage(writer, usage);
        }

        if (row.ModelKey is not null)
        {
            writer.WriteString("modelKey", row.ModelKey);
        }

        writer.WriteNumber("injectedTokens", row.InjectedTokens);
        writer.WriteEndObject();
    }

    private static void WriteContentBlocks(Utf8JsonWriter writer, IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            writer.WriteStartObject();
            switch (block)
            {
                case TextBlock text when TextAttachment.TryExtract(text.Text, out var name, out var content):
                    writer.WriteString("type", "file");
                    writer.WriteString("name", name);
                    writer.WriteString("text", content);
                    break;
                case TextBlock text:
                    writer.WriteString("type", "text");
                    writer.WriteString("text", text.Text);
                    break;
                case ThinkingBlock thinking:
                    writer.WriteString("type", "thinking");
                    writer.WriteString("text", thinking.Text);
                    break;
                case ImageBlock image:
                    writer.WriteString("type", "image");
                    writer.WriteString("mediaType", image.MediaType);
                    if (image.Name is not null)
                    {
                        writer.WriteString("name", image.Name);
                    }

                    writer.WriteString("data", image.Data);
                    break;
                case FileBlock file:
                    writer.WriteString("type", "file");
                    writer.WriteString("mediaType", file.MediaType);
                    if (file.Name is not null)
                    {
                        writer.WriteString("name", file.Name);
                    }

                    writer.WriteString("data", file.Data);
                    break;
                case ToolCallBlock call:
                    writer.WriteString("type", "tool_call");
                    writer.WriteString("id", call.Id);
                    writer.WriteString("name", call.Name);
                    writer.WriteString("arguments", call.ArgumentsJson);
                    break;
                case ToolResultBlock result:
                    writer.WriteString("type", "tool_result");
                    writer.WriteString("callId", result.CallId);
                    writer.WriteBoolean("isError", result.IsError);
                    writer.WriteString("text", result.Content);
                    break;
                case ArtifactRefBlock artifact:
                    writer.WriteString("type", "artifact");
                    writer.WriteString("artifactId", artifact.ArtifactId);
                    writer.WriteString("description", artifact.Description);
                    writer.WriteNumber("size", artifact.SizeBytes);
                    break;
                default:
                    writer.WriteString("type", "unknown");
                    break;
            }

            writer.WriteEndObject();
        }
    }

    // ---------------------------------------------------------------- prompt / inbox (#18, #20, #41)

    private async Task<RemoteHttpResponse> PromptAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (viewModel.RemoteClosing)
        {
            return RemoteJson.ServiceUnavailable("The application is closing.");
        }

        var info = await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        if (info.Status != SessionStatus.Active)
        {
            return RemoteJson.Conflict(sessionId, $"Session is not active: {sessionId}");
        }

        if (info.ParentSessionId is not null)
        {
            return RemoteJson.Conflict(sessionId, $"Sub-agent sessions cannot receive prompts directly: {sessionId}");
        }

        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        string text;
        string? commandName;
        string? skillName;
        string deliveryText;
        string? inputId;
        List<string> mediaIds;
        using (document)
        {
            var root = document!.RootElement;
            text = ReadString(root, "text") ?? string.Empty;
            commandName = ReadString(root, "command");
            skillName = ReadString(root, "skill");
            deliveryText = ReadString(root, "delivery") ?? "queue";
            inputId = ReadString(root, "id") ?? ReadString(root, "inputId");
            if (inputId is not null && (string.IsNullOrWhiteSpace(inputId) || inputId.Length > 256))
            {
                return RemoteJson.Invalid("'id' must be a non-empty string of at most 256 characters.");
            }

            mediaIds = [];
            var attachmentsElement = default(JsonElement);
            var hasAttachments = root.TryGetProperty("media", out attachmentsElement) || root.TryGetProperty("attachments", out attachmentsElement);
            if (hasAttachments && attachmentsElement.ValueKind is not JsonValueKind.Null)
            {
                if (attachmentsElement.ValueKind != JsonValueKind.Array)
                {
                    return RemoteJson.Invalid("'media' must be an array of media ids.");
                }

                foreach (var entry in attachmentsElement.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                    {
                        mediaIds.Add(entry.GetString()!.Trim());
                    }
                    else if (entry.ValueKind == JsonValueKind.Object
                             && (ReadString(entry, "mediaId") ?? ReadString(entry, "id")) is { Length: > 0 } nested)
                    {
                        mediaIds.Add(nested.Trim());
                    }
                    else
                    {
                        return RemoteJson.Invalid("'media' entries must be media id strings or objects with 'mediaId'.");
                    }
                }
            }

            if (commandName is not null && skillName is not null)
            {
                return RemoteJson.Invalid("Use either 'command' or 'skill', not both.");
            }

            if (!string.IsNullOrWhiteSpace(commandName) || !string.IsNullOrWhiteSpace(skillName))
            {
                var name = (commandName ?? skillName)!.Trim().TrimStart('/');
                if (name.Length == 0 || name.Any(char.IsWhiteSpace))
                {
                    return RemoteJson.Invalid("'command'/'skill' must be a single slash name.");
                }

                text = "/" + name + (text.Trim().Length > 0 ? " " + text.Trim() : string.Empty);
            }
        }

        if (deliveryText is not ("steer" or "queue"))
        {
            return RemoteJson.Invalid("'delivery' must be 'steer' or 'queue'.");
        }

        IReadOnlyList<ContentBlock> attachments;
        try
        {
            attachments = await media.ResolveAttachmentsAsync(mediaIds, request.CancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return RemoteJson.Invalid(exception.Message);
        }

        if (string.IsNullOrWhiteSpace(text) && attachments.Count == 0)
        {
            return RemoteJson.Invalid("A prompt needs non-empty 'text' or at least one media attachment.");
        }

        var item = new SessionInboxItem(
            Guid.NewGuid().ToString("n"),
            sessionId,
            SessionInboxKind.User,
            deliveryText == "steer" ? SessionInboxDelivery.Steer : SessionInboxDelivery.Queue,
            text.Trim(),
            attachments,
            InputId: inputId,
            EnqueuedAt: DateTimeOffset.UtcNow);
        var stored = await store.EnqueueAsync(item, request.CancellationToken).ConfigureAwait(false);
        var accepted = false;
        if (stored.Created)
        {
            accepted = await viewModel.RemoteAcceptInboxItemAsync(info, stored.Item, request.CancellationToken).ConfigureAwait(false);
            viewModel.PublishRemoteEvent("inbox", sessionId, writer =>
            {
                writer.WriteString("itemID", stored.Item.Id);
                writer.WriteString("state", accepted ? "accepted" : "queued");
            });
        }

        return RemoteJson.Data(200, writer =>
        {
            WriteInboxItem(writer, stored.Item, accepted ? "accepted" : stored.Created ? "queued" : "duplicate");
        });
    }

    private static void WriteInboxItem(Utf8JsonWriter writer, SessionInboxItem item, string status)
    {
        writer.WriteStartObject();
        writer.WriteString("id", item.Id);
        writer.WriteString("sessionID", item.SessionId);
        writer.WriteStartObject("time");
        writer.WriteNumber("created", Ms(item.EnqueuedAt));
        writer.WriteEndObject();
        writer.WriteString("type", item.Kind == SessionInboxKind.Synthetic ? "synthetic" : "user");
        writer.WriteString("delivery", item.Delivery == SessionInboxDelivery.Steer ? "steer" : "queue");
        writer.WriteString("status", status);
        writer.WriteStartObject("payload");
        writer.WriteString("text", item.Text);
        if (item.Attachments is { Count: > 0 })
        {
            writer.WriteStartArray("blocks");
            WriteContentBlocks(writer, item.Attachments);
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        if (item.InputId is not null)
        {
            writer.WriteString("inputId", item.InputId);
        }

        if (item.Receipt)
        {
            writer.WriteBoolean("receipt", true);
        }

        if (item.SyntheticSource is not null)
        {
            writer.WriteString("source", item.SyntheticSource);
        }

        if (item.SyntheticDescription is not null)
        {
            writer.WriteString("description", item.SyntheticDescription);
        }

        if (item.FromSessionId is not null)
        {
            writer.WriteString("fromSessionID", item.FromSessionId);
        }

        writer.WriteEndObject();
    }

    private async Task<RemoteHttpResponse> ListInboxAsync(RemoteApiRequest request, string sessionId)
    {
        if (Auth(request, RemoteDeviceScopes.Read, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var rows = await store.ListInboxAsync(sessionId, request.CancellationToken).ConfigureAwait(false);
        return RemoteJson.List(200, writer =>
        {
            foreach (var item in rows)
            {
                WriteInboxItem(writer, item, "pending");
            }
        });
    }

    private async Task<RemoteHttpResponse> CancelInboxItemAsync(RemoteApiRequest request, string sessionId, string itemId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (await ReadSessionForApiAsync(sessionId, request.CancellationToken).ConfigureAwait(false) is null)
        {
            return RemoteJson.SessionNotFound(sessionId);
        }

        var cancelled = await store.CancelAsync(sessionId, itemId, request.CancellationToken).ConfigureAwait(false);
        if (!cancelled)
        {
            return RemoteJson.NotFound($"Inbox item not found: {itemId}");
        }

        await viewModel.RemoteCancelInboxItemAsync(sessionId, itemId).ConfigureAwait(false);
        viewModel.PublishRemoteEvent("inbox", sessionId, writer =>
        {
            writer.WriteString("itemID", itemId);
            writer.WriteString("state", "cancelled");
        });
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("id", itemId);
            writer.WriteBoolean("cancelled", true);
        });
    }

    private async Task<RemoteHttpResponse> ChangeInboxDeliveryAsync(RemoteApiRequest request, string sessionId, string itemId)
    {
        if (Auth(request, RemoteDeviceScopes.Chat, out var denied) is { } unauthorized)
        {
            return unauthorized;
        }

        _ = denied;
        if (!RemoteJson.TryParseJsonObject(request.Body, out var document, out var error))
        {
            return RemoteJson.Invalid(error);
        }

        string deliveryText;
        using (document)
        {
            deliveryText = ReadString(document!.RootElement, "delivery") ?? string.Empty;
        }

        if (deliveryText is not ("steer" or "queue"))
        {
            return RemoteJson.Invalid("'delivery' must be 'steer' or 'queue'.");
        }

        var delivery = deliveryText == "steer" ? SessionInboxDelivery.Steer : SessionInboxDelivery.Queue;
        var changed = await store.ChangeDeliveryAsync(sessionId, itemId, delivery, request.CancellationToken).ConfigureAwait(false);
        if (!changed)
        {
            return RemoteJson.NotFound($"Inbox item not found: {itemId}");
        }

        await viewModel.RemoteChangeInboxDeliveryAsync(sessionId, itemId, delivery).ConfigureAwait(false);
        viewModel.PublishRemoteEvent("inbox", sessionId, writer =>
        {
            writer.WriteString("itemID", itemId);
            writer.WriteString("delivery", deliveryText);
        });
        return RemoteJson.Data(200, writer =>
        {
            writer.WriteString("id", itemId);
            writer.WriteString("delivery", deliveryText);
            writer.WriteBoolean("updated", true);
        });
    }

}
