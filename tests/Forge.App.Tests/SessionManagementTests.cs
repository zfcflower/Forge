using System.Text;
using System.Text.Json;
using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Localization;
using Forge.App.Remote;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Forge.App.Tests;

/// <summary>
/// Storage behavior of the session-management additions: durable inbox idempotency, stable external message ids that a
/// rewind never reuses, persisted unread/read marks, archive timestamps, and the rewind transaction clearing every side
/// table it owns (and startup recovery dropping an unreadable write-ahead row instead of blocking forever).
/// </summary>
public sealed class SessionManagementStorageTests : IDisposable
{
    private static readonly long[] FirstTwoSeqs = [1L, 2L];

    private readonly string directory = TempDirectories.Create("forge-session-management-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Inbox_enqueue_is_idempotent_per_input_id_and_cancel_and_redelivery_change_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "inbox"), ct);
        var other = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "other"), ct);
        var item = new SessionInboxItem(
            "item-1",
            root.Id,
            SessionInboxKind.User,
            SessionInboxDelivery.Queue,
            "first",
            EnqueuedAt: DateTimeOffset.UtcNow)
        {
            InputId = "input-1",
        };

        var first = await store.EnqueueAsync(item, ct);
        Assert.True(first.Created);
        var duplicate = await store.EnqueueAsync(item with { Id = "item-2", Text = "second", Delivery = SessionInboxDelivery.Steer }, ct);
        Assert.False(duplicate.Created);
        Assert.Equal("item-1", duplicate.Item.Id);
        Assert.Equal("first", duplicate.Item.Text);
        var stored = Assert.Single(await store.ListInboxAsync(root.Id, ct));
        Assert.Equal("first", stored.Text);
        Assert.Equal(SessionInboxDelivery.Queue, stored.Delivery);

        var crossSession = await Assert.ThrowsAsync<SessionInputConflictException>(
            () => store.EnqueueAsync(item with { Id = "item-3", SessionId = other.Id }, ct));
        Assert.Equal("input-1", crossSession.Resource);
        Assert.Empty(await store.ListInboxAsync(other.Id, ct));

        Assert.True(await store.ChangeDeliveryAsync(root.Id, "item-1", SessionInboxDelivery.Steer, ct));
        Assert.Equal(SessionInboxDelivery.Steer, Assert.Single(await store.ListInboxAsync(root.Id, ct)).Delivery);
        Assert.True(await store.CancelAsync(root.Id, "item-1", ct));
        Assert.False(await store.CancelAsync(root.Id, "item-1", ct));
        Assert.Empty(await store.ListInboxAsync(root.Id, ct));

        // The input id stays reserved for the caller after removal, so a retry still answers the original item.
        var afterRemove = await store.EnqueueAsync(item, ct);
        Assert.False(afterRemove.Created);
        Assert.Equal("item-1", afterRemove.Item.Id);

        Assert.True(await store.AddApiInputAsync("create-id", "session.create", other.Id, "{}", ct));
        var crossKind = await Assert.ThrowsAsync<SessionInputConflictException>(
            () => store.EnqueueAsync(item with { Id = "item-4", InputId = "create-id" }, ct));
        Assert.Equal("create-id", crossKind.Resource);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.EnqueueAsync(item with { Id = "orphan", SessionId = "missing", InputId = null }, ct));
    }

    [Fact]
    public async Task Purge_removes_the_media_file_and_stored_draft_beside_the_database_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        using var uiState = TempDirectories.Own(directory, new SqliteUiStateStore(directory));
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "purge media"), ct);
        var mediaDirectory = Path.Combine(directory, "media");
        Directory.CreateDirectory(mediaDirectory);
        const string blobId = "blobpurge01";
        var blobPath = Path.Combine(mediaDirectory, blobId);
        await File.WriteAllBytesAsync(blobPath, [1, 2, 3], ct);
        await store.AddAsync(
            new MediaBlob(blobId, root.Id, "note.bin", "application/octet-stream", 3, "sha", DateTimeOffset.UtcNow),
            ct);
        await uiState.PutAsync("draft:" + root.Id, 1, """{"text":"stale"}""", ct);

        Assert.True(await ((ISessionCatalog)store).SetStatusAsync(root.Id, SessionStatus.Archived, ct));
        Assert.Equal([root.Id], await store.PurgeAsync(root.Id, ct));

        Assert.Null(await store.GetMediaAsync(blobId, ct));
        Assert.False(File.Exists(blobPath));
        Assert.Null(await uiState.GetAsync("draft:" + root.Id, ct));
    }

    [Fact]
    public async Task External_message_ids_are_stable_and_never_reused_after_a_rewind()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "ids"), ct);
        await store.AppendAsync(root.Id, ChatMessage.User("first"), null, ct);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("answer"), null, ct);

        var before = await ReadAllAsync(store, root.Id, ct);
        Assert.Equal(FirstTwoSeqs, before.Select(static row => row.Seq).ToArray());
        Assert.All(before, static row => Assert.StartsWith("msg_", row.MessageId, StringComparison.Ordinal));
        var removedId = before[1].MessageId;
        Assert.Equal(2, await store.FindMessageSeqByExternalIdAsync(root.Id, removedId, ct));
        Assert.Null(await store.FindMessageSeqByExternalIdAsync(root.Id, "m2", ct));

        Assert.True(await ((ISessionHistoryStore)store).DeleteFromAsync(root.Id, 2, 0, ct));
        await store.AppendAsync(root.Id, ChatMessage.Assistant("replacement"), null, ct);
        var after = await ReadAllAsync(store, root.Id, ct);
        Assert.Equal(FirstTwoSeqs, after.Select(static row => row.Seq).ToArray());
        Assert.Equal(1, await store.FindMessageSeqByExternalIdAsync(root.Id, before[0].MessageId, ct));
        Assert.Null(await store.FindMessageSeqByExternalIdAsync(root.Id, removedId, ct));
        Assert.NotEqual(removedId, after[1].MessageId);
        Assert.StartsWith("msg_", after[1].MessageId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unread_and_read_marks_survive_and_archive_stamps_and_cascades()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "unread"), ct);
        var child = await ((ISessionCatalog)store).CreateAsync(
            new SessionCreate(directory, "child") { ParentSessionId = root.Id },
            ct);
        var started = await store.GetSessionAsync(root.Id, ct);
        Assert.False(started!.Unread);
        Assert.Null(started.ArchivedAt);

        Assert.True(await store.SetUnreadAsync(root.Id, true, ct));
        Assert.True((await store.GetSessionAsync(root.Id, ct))!.Unread);
        var phoneRead = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        Assert.True(await store.MarkReadAsync(root.Id, "phone", phoneRead, ct));
        Assert.False((await store.GetSessionAsync(root.Id, ct))!.Unread);
        Assert.False(await store.MarkReadAsync("missing", "phone", phoneRead, ct));
        Assert.True(await store.MarkReadAsync(root.Id, "desktop", phoneRead.AddMinutes(5), ct));
        var reads = await store.ListReadsAsync(root.Id, ct);
        Assert.Equal(["desktop", "phone"], reads.Select(static mark => mark.DeviceId).ToArray());
        Assert.Equal(phoneRead, reads[1].ReadAt);
        Assert.True(await store.MarkReadAsync(root.Id, "phone", phoneRead.AddMinutes(10), ct));
        reads = await store.ListReadsAsync(root.Id, ct);
        Assert.Equal(["phone", "desktop"], reads.Select(static mark => mark.DeviceId).ToArray());
        Assert.Equal(phoneRead.AddMinutes(10), reads[0].ReadAt);

        Assert.True(await ((ISessionCatalog)store).SetStatusAsync(root.Id, SessionStatus.Archived, ct));
        var archivedRoot = await store.GetSessionAsync(root.Id, ct);
        var archivedChild = await store.GetSessionAsync(child.Id, ct);
        Assert.Equal(SessionStatus.Archived, archivedRoot!.Status);
        Assert.NotNull(archivedRoot.ArchivedAt);
        Assert.Equal(SessionStatus.Archived, archivedChild!.Status);
        Assert.NotNull(archivedChild.ArchivedAt);

        Assert.True(await ((ISessionLifecycleStore)store).ActivateAsync(root.Id, ct));
        var active = await store.GetSessionAsync(root.Id, ct);
        Assert.Equal(SessionStatus.Active, active!.Status);
        Assert.Null(active.ArchivedAt);
    }

    [Fact]
    public async Task Rewind_commit_clears_the_tail_and_every_owned_side_row_and_recovery_drops_a_bad_plan()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var root = await ((ISessionCatalog)store).CreateAsync(new SessionCreate(directory, "revert"), ct);
        await store.AppendAsync(root.Id, ChatMessage.User("u1"), null, ct);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("a1"), null, ct);
        await store.AppendAsync(root.Id, ChatMessage.User("u2"), null, ct);
        await store.AppendAsync(root.Id, ChatMessage.Assistant("a2"), null, ct);
        await store.EnqueueAsync(
            new SessionInboxItem("inbox-revert", root.Id, SessionInboxKind.User, SessionInboxDelivery.Queue, "pending", EnqueuedAt: DateTimeOffset.UtcNow),
            ct);
        await ((IProviderSessionStore)store).SaveAsync(
            new ProviderSession(root.Id, "acp", "agent", directory, null, null, null, DateTimeOffset.UtcNow),
            ct);
        await ((IBackgroundJobStore)store).AddBackgroundJobAsync(
            new BackgroundJobRecord("job-revert", root.Id, root.Id, null, BackgroundJobKinds.Shell, "echo", DateTimeOffset.UtcNow),
            ct);
        var reverts = new SessionRevertService(store, store, checkpoints: null);

        var staged = await reverts.StageAsync(root.Id, 3, 0, ct);
        Assert.Equal(3, staged.FromSeq);
        Assert.NotNull(await store.GetStagedAsync(root.Id, ct));
        Assert.True(await reverts.CommitAsync(root.Id, ct));

        Assert.Null(await store.GetStagedAsync(root.Id, ct));
        var remaining = await ReadAllAsync(store, root.Id, ct);
        Assert.Equal(FirstTwoSeqs, remaining.Select(static row => row.Seq).ToArray());
        Assert.Empty(await store.ListInboxAsync(root.Id, ct));
        Assert.Null(await ((IProviderSessionStore)store).GetAsync(root.Id, ct));
        Assert.Empty(await ((IBackgroundJobStore)store).ListBackgroundJobsAsync(root.Id, ct));

        // Explicit undo clears the write-ahead row but leaves history alone, and startup recovery clears even a corrupt row.
        Assert.NotNull(await reverts.StageAsync(root.Id, 1, 0, ct));
        Assert.True(await reverts.UndoAsync(root.Id, ct));
        Assert.Null(await store.GetStagedAsync(root.Id, ct));
        Assert.Equal(2, (await ReadAllAsync(store, root.Id, ct)).Count);

        await store.StageAsync(
            new SessionRevertRecord(root.Id, 1, 0, "not valid json", DateTimeOffset.UtcNow),
            ct);
        await reverts.RecoverStagedAsync(ct);
        Assert.Null(await store.GetStagedAsync(root.Id, ct));
    }

    private static async Task<List<StoredMessage>> ReadAllAsync(SqliteSessionStore store, string sessionId, CancellationToken ct)
    {
        var rows = new List<StoredMessage>();
        await foreach (var row in store.ReadAsync(sessionId, 1, long.MaxValue, ct))
        {
            rows.Add(row);
        }

        return rows;
    }
}

/// <summary>
/// Remote infrastructure without a window: pairing tokens are hashed and revocable, the event journal replays from a
/// cursor or flags a resync when the ring dropped past it, media blobs round-trip into content blocks, and typed forms
/// validate conditional fields.
/// </summary>
public sealed class RemoteFeatureServiceTests : IDisposable
{
    private readonly string directory = TempDirectories.Create("forge-remote-services-");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        TempDirectories.Delete(directory);
    }

    [Fact]
    public async Task Pairing_redeems_once_and_the_hashed_device_token_is_scoped_and_revocable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var auth = new RemoteAuthService(store, "local-token-0123456789");
        Assert.Null(await auth.AuthenticateAsync("wrong-token", ct));
        var local = await auth.AuthenticateAsync("local-token-0123456789", ct);
        Assert.NotNull(local);
        Assert.True(local.IsLocalToken);
        Assert.True(local.Allows(RemoteDeviceScopes.Manage));

        var beforeCode = DateTimeOffset.UtcNow;
        var code = auth.CreatePairingCode("Phone", RemoteDeviceScopes.Read | RemoteDeviceScopes.Approve);
        var afterCode = DateTimeOffset.UtcNow;
        Assert.Equal(6, code.Code.Length);
        Assert.True(int.TryParse(code.Code, out _));
        Assert.InRange(code.ExpiresAt, beforeCode.AddMinutes(10), afterCode.AddMinutes(10));

        var paired = await auth.PairAsync(code.Code, "My phone", null, null, "test-phone", ct);
        Assert.NotNull(paired);
        Assert.Equal("My phone", paired.Device.Name);
        Assert.Equal(code.Scopes, paired.Device.Scopes);
        Assert.NotEqual(paired.Token, paired.Device.TokenHash);
        Assert.Equal(RemoteAuthService.HashToken(paired.Token), paired.Device.TokenHash);
        Assert.Null(await auth.PairAsync(code.Code, "Again", null, null, "test-phone", ct));

        var device = await auth.AuthenticateAsync(paired.Token, ct);
        Assert.NotNull(device);
        Assert.False(device.IsLocalToken);
        Assert.True(device.Allows(RemoteDeviceScopes.Read));
        Assert.True(device.Allows(RemoteDeviceScopes.Approve));
        Assert.False(device.Allows(RemoteDeviceScopes.Manage));

        Assert.True(await store.RevokeAsync(paired.Device.Id, DateTimeOffset.UtcNow, ct));
        Assert.Null(await auth.AuthenticateAsync(paired.Token, ct));
    }

    [Fact]
    public async Task Pairing_locks_out_a_source_after_repeated_wrong_codes_without_consuming_the_code()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var auth = new RemoteAuthService(store, "local-token-0123456789");
        var code = auth.CreatePairingCode("Phone", RemoteDeviceScopes.Read);
        var wrong = code.Code == "000000" ? "000001" : "000000";
        for (var attempt = 0; attempt < RemoteAuthService.MaxPairingFailures; attempt++)
        {
            Assert.Null(await auth.PairAsync(wrong, "Phone", null, null, "192.168.1.50", ct));
        }

        Assert.Null(await auth.PairAsync(code.Code, "Phone", null, null, "192.168.1.50", ct));
        var paired = await auth.PairAsync(code.Code, "Phone", null, null, "192.168.1.51", ct);
        Assert.NotNull(paired);
        Assert.Equal("Phone", paired.Device.Name);
    }

    [Fact]
    public void Event_journal_replays_backlog_or_requests_resync_when_cursor_fell_out_of_the_ring()
    {
        var hub = new ApiEventHub(capacity: 2);
        Assert.False(hub.RecordsEvents);
        var first = hub.Publish("one", "s1", static writer => writer.WriteNumber("v", 1));
        Assert.Equal(1, first.Seq);
        Assert.False(hub.RecordsEvents);
        var live = hub.Subscribe(null);
        using var liveLease = live.Registration;
        Assert.True(hub.RecordsEvents);
        var second = hub.Publish("two", null);
        Assert.True(live.Reader.TryRead(out var liveEvent));
        Assert.Equal(second.Seq, liveEvent.Seq);
        Assert.Equal("two", liveEvent.Type);

        var replay = hub.Subscribe(1);
        using var replayLease = replay.Registration;
        Assert.False(replay.NeedsResync);
        var replayed = Assert.Single(replay.Backlog);
        Assert.Equal(2, replayed.Seq);
        Assert.Equal("two", replayed.Type);

        hub.Publish("three", null);
        hub.Publish("four", null);
        var stale = hub.Subscribe(1);
        using var staleLease = stale.Registration;
        Assert.True(stale.NeedsResync);
        Assert.Empty(stale.Backlog);
        var future = hub.Subscribe(99);
        using var futureLease = future.Registration;
        Assert.True(future.NeedsResync);
        var current = hub.Subscribe(4);
        using var currentLease = current.Registration;
        Assert.False(current.NeedsResync);
        Assert.Empty(current.Backlog);

        var frame = Encoding.UTF8.GetString(ApiEventHub.FormatSse(first));
        Assert.Contains("id: 1\nevent: one\ndata: ", frame, StringComparison.Ordinal);
        Assert.Contains("\"seq\":1", frame, StringComparison.Ordinal);
        Assert.Contains("\"data\":{\"v\":1}", frame, StringComparison.Ordinal);
        var resync = Encoding.UTF8.GetString(ApiEventHub.FormatSseResync(3));
        Assert.Equal("event: resync\ndata: {\"seq\":3}\n\n", resync);
    }

    [Fact]
    public async Task Media_uploads_round_trip_and_resolve_into_attachment_blocks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var media = new RemoteMediaService(store, directory);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        var saved = await media.SaveAsync("s1", "shot.png", "image/png", png, ct);
        Assert.Equal("shot.png", saved.FileName);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)).ToLowerInvariant(), saved.Sha256);
        Assert.True(File.Exists(Path.Combine(media.DirectoryPath, saved.Id)));
        var read = await media.ReadAsync(saved.Id, ct);
        Assert.NotNull(read);
        Assert.Equal(png, read.Value.Data);

        var image = Assert.IsType<ImageBlock>(Assert.Single(await media.ResolveAttachmentsAsync([saved.Id], ct)));
        Assert.Equal("image/png", image.MediaType);
        Assert.Equal(Convert.ToBase64String(png), image.Data);
        Assert.Equal("shot.png", image.Name);

        var textBlob = await media.SaveAsync(null, "note.txt", "text/plain", Encoding.UTF8.GetBytes("hello"), ct);
        var block = Assert.Single(await media.ResolveAttachmentsAsync([textBlob.Id], ct));
        var text = Assert.IsType<TextBlock>(block);
        Assert.True(TextAttachment.TryExtract(text.Text, out var name, out var content));
        Assert.Equal("note.txt", name);
        Assert.Equal("hello\n", content);

        await Assert.ThrowsAsync<ArgumentException>(
            () => media.SaveAsync(null, "bad.exe", "application/x-msdownload", [1, 2, 3], ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => media.ResolveAttachmentsAsync(["missing"], ct));
        Assert.True(await media.DeleteAsync(saved.Id, ct));
        Assert.Null(await media.ReadAsync(saved.Id, ct));
        Assert.False(File.Exists(Path.Combine(media.DirectoryPath, saved.Id)));

        Directory.CreateDirectory(media.DirectoryPath);
        foreach (var id in new[] { "bigone", "bigtwo" })
        {
            await File.WriteAllBytesAsync(Path.Combine(media.DirectoryPath, id), [1], ct);
            await store.AddAsync(
                new MediaBlob(
                    id,
                    null,
                    "big.bin",
                    "application/octet-stream",
                    (RemoteMediaService.MaxPromptAttachmentBytes / 2) + 1,
                    "sha",
                    DateTimeOffset.UtcNow),
                ct);
        }

        var tooLarge = await Assert.ThrowsAsync<ArgumentException>(
            () => media.ResolveAttachmentsAsync(["bigone", "bigtwo"], ct));
        Assert.Contains("total limit", tooLarge.Message, StringComparison.Ordinal);
        Assert.NotNull(Assert.Single(await media.ResolveAttachmentsAsync(["bigone"], ct)));
    }

    [Fact]
    public async Task Push_notification_is_journaled_for_reconnect_once_a_client_has_subscribed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var hub = new ApiEventHub();
        var first = hub.Subscribe(null);
        first.Registration.Dispose();
        Assert.True(hub.RecordsEvents);
        Assert.False(hub.HasSubscribers);

        await using var push = new PushNotificationService(store, store, hub);
        var notification = await push.NotifyAsync("s1", "turn", "Done", "Body", "turn:s1", ct);

        var replay = hub.Subscribe(0);
        using var lease = replay.Registration;
        Assert.False(replay.NeedsResync);
        var apiEvent = Assert.Single(replay.Backlog);
        Assert.Equal("notification", apiEvent.Type);
        using var document = JsonDocument.Parse(apiEvent.DataJson);
        Assert.Equal(notification.Id, document.RootElement.GetProperty("id").GetInt64());
        Assert.Equal("Done", document.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Notification_feed_and_typed_forms_round_trip_and_only_complete_pending_forms()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = TempDirectories.Sessions(directory);
        var at = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var first = await store.AddAsync("s1", "turn", "Title", "Body", "dedupe", at, ct);
        var second = await store.AddAsync(null, "approval", "Approval", "Body two", null, at.AddSeconds(1), ct);
        Assert.True(first.Id > 0);
        Assert.True(second.Id > first.Id);
        Assert.Equal(new long[] { second.Id, first.Id }, (await store.ListNotificationsAsync(10, unreadOnly: false, ct)).Select(static row => row.Id).ToArray());
        Assert.True(await store.MarkReadAsync(first.Id, at.AddSeconds(2), ct));
        Assert.False(await store.MarkReadAsync(999_999, at.AddSeconds(2), ct));
        var unread = Assert.Single(await store.ListNotificationsAsync(10, unreadOnly: true, ct));
        Assert.Equal(second.Id, unread.Id);
        Assert.Equal(1, await store.MarkAllReadAsync(at.AddSeconds(3), ct));
        Assert.Empty(await store.ListNotificationsAsync(10, unreadOnly: true, ct));

        var form = await store.AddAsync(
            new TypedFormRecord("form-1", "s1", "Form", """[{"id":"a","type":"string"}]""", null, TypedForms.StatusPending, at, at),
            ct);
        Assert.Equal("form-1", form.Id);
        Assert.True(await store.CompleteFormAsync("form-1", TypedForms.StatusAnswered, """{"a":"value"}""", at.AddSeconds(1), null, ct));
        Assert.False(await store.CompleteFormAsync("form-1", TypedForms.StatusCancelled, null, at.AddSeconds(2), at.AddSeconds(2), ct));
        var answered = Assert.Single(await store.ListFormsAsync("s1", TypedForms.StatusAnswered, ct));
        Assert.Equal("""{"a":"value"}""", answered.ResponseJson);
        Assert.Null(answered.CancelledAt);
    }

    [Fact]
    public void Tls_certificate_is_reused_by_fingerprint_and_replaced_when_corrupt()
    {
        var tlsDirectory = Path.Combine(directory, "tls");
        var path = RemoteTlsCertificate.PathFor(tlsDirectory);
        using (var first = RemoteTlsCertificate.LoadOrCreate(tlsDirectory))
        {
            Assert.True(File.Exists(path));
            var fingerprint = RemoteTlsCertificate.Fingerprint(first);
            Assert.Equal(64, fingerprint.Length);
            using var second = RemoteTlsCertificate.LoadOrCreate(tlsDirectory);
            Assert.Equal(fingerprint, RemoteTlsCertificate.Fingerprint(second));
            Assert.True(second.HasPrivateKey);
            File.WriteAllBytes(path, [1, 2, 3]);
            using var replaced = RemoteTlsCertificate.LoadOrCreate(tlsDirectory);
            Assert.NotEqual(fingerprint, RemoteTlsCertificate.Fingerprint(replaced));
            Assert.True(replaced.HasPrivateKey);
        }
    }

    [Fact]
    public void Typed_forms_validate_conditional_fields_and_reject_unknown_values()
    {
        using var schema = JsonDocument.Parse("""
            [
              {"id":"kind","type":"string","required":true},
              {"id":"other","type":"string","when":{"field":"kind","equals":"other"}},
              {"id":"tags","type":"multiselect","options":["a","b"],"when":{"field":"kind","notEquals":"none"}}
            ]
            """);
        Assert.True(TypedForms.TryValidateSchema(schema.RootElement, out var schemaJson, out var error), error);

        using var hidden = JsonDocument.Parse("""{"kind":"none","tags":["a"]}""");
        Assert.True(TypedForms.TryValidateValues(schemaJson, hidden.RootElement, out var hiddenResponse, out error), error);
        using (var response = JsonDocument.Parse(hiddenResponse))
        {
            Assert.False(response.RootElement.TryGetProperty("other", out _));
            Assert.False(response.RootElement.TryGetProperty("tags", out _));
            Assert.Equal("none", response.RootElement.GetProperty("kind").GetString());
        }

        using var visible = JsonDocument.Parse("""{"kind":"other","other":"note","tags":["a","b"]}""");
        Assert.True(TypedForms.TryValidateValues(schemaJson, visible.RootElement, out var visibleResponse, out error), error);
        using (var response = JsonDocument.Parse(visibleResponse))
        {
            Assert.Equal("note", response.RootElement.GetProperty("other").GetString());
            Assert.Equal(["a", "b"], response.RootElement.GetProperty("tags").EnumerateArray().Select(static item => item.GetString()).ToArray());
        }

        using var unknown = JsonDocument.Parse("""{"kind":"other","extra":1}""");
        Assert.False(TypedForms.TryValidateValues(schemaJson, unknown.RootElement, out _, out var unknownError));
        Assert.Contains("Unknown field 'extra'", unknownError, StringComparison.Ordinal);
        using var missingRequired = JsonDocument.Parse("""{"other":"x"}""");
        Assert.False(TypedForms.TryValidateValues(schemaJson, missingRequired.RootElement, out _, out var missingError));
        Assert.Contains("'kind' is required", missingError, StringComparison.Ordinal);
        using var badOption = JsonDocument.Parse("""{"kind":"other","tags":["c"]}""");
        Assert.False(TypedForms.TryValidateValues(schemaJson, badOption.RootElement, out _, out var optionError));
        Assert.Contains("unknown option 'c'", optionError, StringComparison.Ordinal);

        using var duplicateSchema = JsonDocument.Parse("""[{"id":"a","type":"string"},{"id":"a","type":"boolean"}]""");
        Assert.False(TypedForms.TryValidateSchema(duplicateSchema.RootElement, out _, out var schemaError));
        Assert.Contains("Duplicate field id", schemaError, StringComparison.Ordinal);
    }
}

/// <summary>The palette's history source (#32) turns full-text search hits into session rows with their snippet.</summary>
public sealed class PaletteHistoryTests
{
    [Fact]
    public void History_rows_carry_the_title_snippet_archived_badge_and_limit()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        var result = new SessionSearchResult(Results:
        [
            new SessionSearchHitSession(
                new SessionInfo("s1", "/work", "First title", at) { Status = SessionStatus.Archived },
                [new SessionSearchMatch("m1", "message", at, "line one\nline two")]),
            new SessionSearchHitSession(
                new SessionInfo("s2", "/work", "Second title", at),
                [new SessionSearchMatch(null, "title", at, "title hit")]),
            new SessionSearchHitSession(
                new SessionInfo("s3", "/work", "Third title", at),
                []),
        ]);

        var items = PaletteSources.History(result, 2);

        Assert.Equal(2, items.Count);
        Assert.Equal("First title", items[0].Title);
        Assert.Equal("line one line two", items[0].Detail);
        Assert.Equal(PaletteStrings.PaletteBadgeArchived, items[0].Badge);
        Assert.Equal(PaletteSource.History, items[0].Source);
        Assert.Equal(PaletteItemKind.Session, items[0].Kind);
        Assert.Equal("s1", items[0].SessionId);
        Assert.Equal("Second title", items[1].Title);
        Assert.Equal("title hit", items[1].Detail);
        Assert.Equal(string.Empty, items[1].Badge);
        Assert.Equal("s2", items[1].SessionId);
        Assert.Empty(PaletteSources.History(result with { Results = [] }, 5));
    }
}
