using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Data.Common;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Approval;
using Forge.App.Automations;
using Forge.App.Composition;
using Forge.App.Localization;
using Forge.App.Notifications;
using Forge.App.Preferences;
using Forge.App.Providers;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Providers;
using Forge.Core.Storage;
using Forge.IO;
using Forge.Workspace;
using Forge.App.Logging;
using ZLogger;

namespace Forge.App.ViewModels;

internal sealed partial class SessionWorkspaceViewModel
{
    /// <summary>The key one session's composer draft lives under in ui_state.</summary>
    private static string DraftKeyOf(string sessionId) => "draft:" + sessionId;

    /// <summary>A live tab of a real stored session: a draft/new session with no row yet has nothing to persist under.</summary>
    private bool CanPersistDraft =>
        uiState is not null && store is not null && runtime is not null && !isReadOnlyView && !disposed
        && !string.IsNullOrWhiteSpace(SessionId);

    private void OnComposerAttachmentsChanged()
    {
        RefreshCanSend();
        ScheduleDraftSave();
    }

    private void ScheduleDraftSave()
    {
        if (restoringDraft || !CanPersistDraft)
        {
            return;
        }

        // An emptied composer clears its stored draft at once, so a sent message cannot come back as a draft after a restart.
        if (string.IsNullOrWhiteSpace(draft) && !Composer.HasAttachments)
        {
            draftSaveTimer?.Stop();
            QueueDraftSave();
            return;
        }

        draftSaveTimer ??= CreateDraftSaveTimer();
        draftSaveTimer.Stop();
        draftSaveTimer.Start();
    }

    private DispatcherTimer CreateDraftSaveTimer()
    {
        var timer = new DispatcherTimer { Interval = DraftSaveDelay };
        timer.Tick += OnDraftSaveTick;
        return timer;
    }

    private void OnDraftSaveTick(object? sender, EventArgs e)
    {
        draftSaveTimer?.Stop();
        QueueDraftSave();
    }

    private void QueueDraftSave()
    {
        if (uiState is not { } state || disposed || !CanPersistDraft)
        {
            return;
        }

        var work = (DraftKeyOf(SessionId), draft, SnapshotAttachments(), Composer.SnapshotMentions(draft));
        bool start;
        lock (draftSaveGate)
        {
            pendingDraft = work;
            start = !savingDraft;
            if (start)
            {
                savingDraft = true;
            }
        }

        if (start)
        {
            draftSave = SaveDraftLoopAsync(state);
        }
    }

    private async Task SaveDraftLoopAsync(IUiStateStore state)
    {
        while (true)
        {
            (string Key, string Text, IReadOnlyList<ContentBlock> Attachments, IReadOnlyList<PickedMention> Mentions) work;
            lock (draftSaveGate)
            {
                if (pendingDraft is not { } next)
                {
                    savingDraft = false;
                    return;
                }

                work = next;
                pendingDraft = null;
            }

            try
            {
                if (string.IsNullOrWhiteSpace(work.Text) && work.Attachments.Count == 0 && work.Mentions.Count == 0)
                {
                    await BackgroundRead
                        .RunAsync(
                            async token =>
                            {
                                await state.DeleteAsync(work.Key, token).ConfigureAwait(false);
                            },
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                else
                {
                    await BackgroundRead
                        .RunAsync(
                            async token =>
                            {
                                var json = SerializeDraft(work.Text, work.Attachments, work.Mentions);
                                await state.PutAsync(work.Key, DraftStateVersion, json, token).ConfigureAwait(false);
                            },
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                AppLogs.Session.ZLogWarning($"draft save failed for {work.Key}: {exception.Message}");
            }
        }
    }

    private IReadOnlyList<ContentBlock> SnapshotAttachments()
    {
        if (!Composer.HasAttachments)
        {
            return [];
        }

        var blocks = new List<ContentBlock>(Composer.Attachments.Count + Composer.Files.Count);
        foreach (var image in Composer.Attachments)
        {
            blocks.Add(image.Block);
        }

        foreach (var file in Composer.Files)
        {
            blocks.Add(file.Block);
        }

        return blocks;
    }

    private static string SerializeDraft(
        string text,
        IReadOnlyList<ContentBlock> attachments,
        IReadOnlyList<PickedMention> mentions)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("text"u8, text);
            if (attachments.Count > 0)
            {
                writer.WritePropertyName("attachments"u8);
                MessageJson.WriteMessage(writer, new ChatMessage(MessageRole.User, attachments));
            }

            if (mentions.Count > 0)
            {
                writer.WriteStartArray("mentions"u8);
                foreach (var mention in mentions)
                {
                    writer.WriteStartObject();
                    writer.WriteString("kind"u8, MentionKindName(mention.Kind));
                    writer.WriteNumber("start"u8, mention.Start);
                    writer.WriteNumber("end"u8, mention.End);
                    writer.WriteString("token"u8, mention.Token);
                    writer.WriteString("id"u8, mention.Id);
                    writer.WriteString("name"u8, mention.Name);
                    if (mention.LineStart > 0)
                    {
                        writer.WriteNumber("lineStart"u8, mention.LineStart);
                        writer.WriteNumber("lineEnd"u8, mention.LineEnd);
                    }

                    if (mention.Path is not null)
                    {
                        writer.WriteString("path"u8, mention.Path);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static (string Text, IReadOnlyList<ContentBlock> Attachments, IReadOnlyList<PickedMention> Mentions)? ParseDraft(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var text = root.TryGetProperty("text"u8, out var textElement) && textElement.ValueKind == JsonValueKind.String
            ? textElement.GetString() ?? string.Empty
            : string.Empty;
        IReadOnlyList<ContentBlock> attachments = [];
        if (root.TryGetProperty("attachments"u8, out var attachmentsElement))
        {
            attachments = MessageJson.Deserialize(attachmentsElement.GetRawText()).Content;
        }

        List<PickedMention>? mentions = null;
        if (root.TryGetProperty("mentions"u8, out var mentionsElement))
        {
            if (mentionsElement.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("Property 'mentions' is not an array.");
            }

            foreach (var item in mentionsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("A draft mention must be an object.");
                }

                var kind = MentionKindFromName(OptionalString(item, "kind"u8));
                var start = OptionalInt(item, "start"u8);
                var end = OptionalInt(item, "end"u8);
                var token = OptionalString(item, "token"u8);
                var id = OptionalString(item, "id"u8);
                var name = OptionalString(item, "name"u8);
                if (token is null || id is null || name is null)
                {
                    throw new JsonException("A draft mention is missing its token, id or name.");
                }

                (mentions ??= []).Add(new PickedMention(
                    kind,
                    start,
                    end,
                    token,
                    id,
                    name,
                    OptionalInt(item, "lineStart"u8),
                    OptionalInt(item, "lineEnd"u8),
                    OptionalString(item, "path"u8)));
            }
        }

        return (text, attachments, mentions ?? []);
    }

    private static string MentionKindName(PickedMentionKind kind) => kind switch
    {
        PickedMentionKind.Session => "session",
        PickedMentionKind.File => "file",
        PickedMentionKind.Skill => "skill",
        PickedMentionKind.Agent => "agent",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static PickedMentionKind MentionKindFromName(string? name) => name switch
    {
        "session" => PickedMentionKind.Session,
        "file" => PickedMentionKind.File,
        "skill" => PickedMentionKind.Skill,
        "agent" => PickedMentionKind.Agent,
        _ => throw new JsonException($"Unknown draft mention kind '{name}'."),
    };

    private static string? OptionalString(JsonElement element, ReadOnlySpan<byte> name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int OptionalInt(JsonElement element, ReadOnlySpan<byte> name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : 0;

    private async Task RestoreDraftAsync(CancellationToken ct)
    {
        if (!CanPersistDraft || uiState is not { } state)
        {
            return;
        }

        // A carried draft and its attachments from a role rebuild win over the stored copy.
        if (!string.IsNullOrWhiteSpace(draft) || Composer.HasAttachments)
        {
            return;
        }

        var key = DraftKeyOf(SessionId);
        UiStateEntry? entry;
        try
        {
            entry = await BackgroundRead.RunAsync(token => state.GetAsync(key, token), ct).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            AppLogs.Session.ZLogWarning($"draft read failed for {key}: {exception.Message}");
            return;
        }

        if (entry is not { Version: DraftStateVersion } stored
            || disposed || isReadOnlyView || !string.IsNullOrWhiteSpace(draft) || Composer.HasAttachments)
        {
            return;
        }

        (string Text, IReadOnlyList<ContentBlock> Attachments, IReadOnlyList<PickedMention> Mentions)? restored;
        try
        {
            restored = await BackgroundRead
                .RunAsync(_ => Task.FromResult(ParseDraft(stored.Json)), ct)
                .ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or InvalidOperationException)
        {
            AppLogs.Session.ZLogWarning($"ignoring stored draft {key}: {exception.Message}");
            return;
        }

        if (disposed || restored is not { } value
            || (value.Text.Length == 0 && value.Attachments.Count == 0 && value.Mentions.Count == 0))
        {
            return;
        }

        restoringDraft = true;
        try
        {
            Composer.ClearSlotSession();
            if (value.Text.Length > 0)
            {
                Draft = value.Text;
            }

            if (value.Attachments.Count > 0)
            {
                Composer.RestoreAttachments(value.Attachments);
            }

            Composer.RestorePickedMentions(value.Mentions, value.Text);
        }
        finally
        {
            restoringDraft = false;
        }
    }

    /// <summary>Writes the current draft and waits out an in-flight save when the tab closes, best effort and bounded.</summary>
    private void FlushDraft()
    {
        var timer = draftSaveTimer;
        if (timer is { IsEnabled: true })
        {
            timer.Stop();
            QueueDraftSave();
        }

        var save = draftSave;
        if (save is not { IsCompleted: false })
        {
            return;
        }

        try
        {
            if (!save.Wait(DraftFlushTimeout))
            {
                AppLogs.Session.ZLogWarning($"draft flush timed out after {DraftFlushTimeout.TotalSeconds}s for {SessionId}");
            }
        }
        catch (AggregateException exception)
        {
            // What Wait rethrows from a faulted writer; the writer itself already logged it.
            AppLogs.Session.ZLogWarning($"draft flush skipped: {exception.InnerExceptions.Count} fault(s)");
        }
    }

    /// <summary>Immediate save for a test that must not wait on the debounce timer; returns once the newest write has landed.</summary>
    internal Task FlushDraftAsync()
    {
        draftSaveTimer?.Stop();
        QueueDraftSave();
        return draftSave ?? Task.CompletedTask;
    }
}
