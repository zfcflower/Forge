using System.Buffers;
using System.Security.Cryptography;
using Forge.Abstractions;
using Forge.Logging;
using Microsoft.Data.Sqlite;

namespace Forge.Core.Storage;

/// <summary>Rewrites one stored message's content after legacy inline media was moved to the media store.</summary>
internal interface IMessageContentRewriter
{
    Task<bool> RewriteMessageContentAsync(string sessionId, long seq, ChatMessage message, CancellationToken ct);
}

public sealed partial class SqliteSessionStore
{
    public Task<bool> RewriteMessageContentAsync(string sessionId, long seq, ChatMessage message, CancellationToken ct)
    {
        StoragePaths.SafeSegment(sessionId, nameof(sessionId));
        ArgumentNullException.ThrowIfNull(message);
        return EnqueueAsync(new RewriteMessageContentOp(this, sessionId, seq, message, ct), ct);
    }

    private sealed class RewriteMessageContentOp(
        SqliteSessionStore owner,
        string sessionId,
        long seq,
        ChatMessage message,
        CancellationToken ct) : WriteOp<bool>(ct)
    {
        protected override async ValueTask<bool> ExecuteAsync(SqliteConnection connection, SqliteTransaction transaction, SeqAllocator sequences)
        {
            _ = sequences;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE messages
                SET content_json = CAST($content AS TEXT)
                WHERE session_id = $id AND seq = $seq
                """;
            command.Parameters.AddWithValue("$id", sessionId);
            command.Parameters.AddWithValue("$seq", seq);
            command.Parameters.AddWithValue("$content", MessageJson.SerializeUtf8(message));
            var updated = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false) > 0;
            if (updated)
            {
                await ReplaceMessageMediaRefsAsync(connection, transaction, sessionId, seq, message).ConfigureAwait(false);
            }

            return updated;
        }

        protected override void OnCommitted() => owner.ReleasePendingMedia(message);
    }

    private readonly record struct PendingMediaUse(int Count, long Ticks);

    private static readonly long PendingMediaProtectionTicks = TimeSpan.FromHours(1).Ticks;

    internal static async Task InsertMessageMediaRefsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        long seq,
        ChatMessage message)
    {
        var ids = MessageMedia.CollectMediaIds(message);
        if (ids.Count == 0)
        {
            return;
        }

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT OR IGNORE INTO message_media_refs (session_id, seq, media_id)
            VALUES ($session, $seq, $media)
            """;
        insert.Parameters.AddWithValue("$session", sessionId);
        insert.Parameters.AddWithValue("$seq", seq);
        var media = insert.Parameters.Add("$media", SqliteType.Text);
        foreach (var id in ids)
        {
            media.Value = id;
            await insert.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task ReplaceMessageMediaRefsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionId,
        long seq,
        ChatMessage message)
    {
        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM message_media_refs WHERE session_id = $session AND seq = $seq";
            delete.Parameters.AddWithValue("$session", sessionId);
            delete.Parameters.AddWithValue("$seq", seq);
            await delete.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await InsertMessageMediaRefsAsync(connection, transaction, sessionId, seq, message).ConfigureAwait(false);
    }

    /// <summary>Returns the candidate ids that no surviving message row references any more.</summary>
    internal static async Task<List<string>> RemoveUnreferencedMediaRefsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IEnumerable<string> candidates)
    {
        var unreferenced = new List<string>();
        await using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = "SELECT EXISTS(SELECT 1 FROM message_media_refs WHERE media_id = $media)";
        var media = check.Parameters.Add("$media", SqliteType.Text);
        foreach (var candidate in candidates)
        {
            media.Value = candidate;
            var exists = await check.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            if (Convert.ToInt64(exists, System.Globalization.CultureInfo.InvariantCulture) == 0)
            {
                unreferenced.Add(candidate);
            }
        }

        return unreferenced;
    }

    internal static async Task<HashSet<string>> CollectMessageMediaRefsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sessionIdsJson)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT media_id FROM message_media_refs WHERE session_id IN (SELECT value FROM json_each($ids))";
        command.Parameters.AddWithValue("$ids", sessionIdsJson);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
        while (await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }
    private string? MediaDirectoryPath
    {
        get
        {
            var directory = string.IsNullOrEmpty(_dataDirectory) ? Path.GetDirectoryName(_databasePath) : _dataDirectory;
            return string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, "media");
        }
    }

    /// <summary>
    /// Decodes one base64 media payload directly to a content-addressed file under <c>&lt;data&gt;/media</c> while hashing
    /// the bytes, so a large attachment never materializes as a second contiguous byte[] in memory. Invalid base64 or an
    /// unreadable data directory returns null and leaves the caller's block inline.
    /// </summary>
    public async Task<MediaRef?> StoreBase64Async(string base64, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return null;
        }

        var directory = MediaDirectoryPath;
        if (string.IsNullOrEmpty(directory))
        {
            return null;
        }

        var tempPath = Path.Combine(directory, "tmp-" + Guid.NewGuid().ToString("N"));
        var chars = ArrayPool<char>.Shared.Rent(4096);
        var bytes = ArrayPool<byte>.Shared.Rent(3072);
        try
        {
            Directory.CreateDirectory(directory);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            string? digest;
            long total = 0;
            long base64Chars = 0;
            await using (var output = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var charCount = 0;
                foreach (var c in base64)
                {
                    if (char.IsWhiteSpace(c))
                    {
                        continue;
                    }

                    base64Chars++;
                    chars[charCount++] = c;
                    if (charCount < chars.Length)
                    {
                        continue;
                    }

                    if (!Convert.TryFromBase64Chars(chars.AsSpan(0, charCount), bytes, out var byteCount))
                    {
                        return null;
                    }

                    if (byteCount > 0)
                    {
                        hash.AppendData(bytes, 0, byteCount);
                        await output.WriteAsync(bytes.AsMemory(0, byteCount), ct).ConfigureAwait(false);
                        total += byteCount;
                    }

                    charCount = 0;
                }

                if (base64Chars == 0 || base64Chars % 4 != 0)
                {
                    return null;
                }

                if (charCount > 0)
                {
                    if (!Convert.TryFromBase64Chars(chars.AsSpan(0, charCount), bytes, out var byteCount))
                    {
                        return null;
                    }

                    if (byteCount > 0)
                    {
                        hash.AppendData(bytes, 0, byteCount);
                        await output.WriteAsync(bytes.AsMemory(0, byteCount), ct).ConfigureAwait(false);
                        total += byteCount;
                    }
                }

                if (total == 0)
                {
                    return null;
                }

                await output.FlushAsync(ct).ConfigureAwait(false);
                digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }

            var finalPath = Path.Combine(directory, digest);
            lock (_mediaFileGate)
            {
                var existed = File.Exists(finalPath);
                var existing = false;
                if (!existed)
                {
                    try
                    {
                        File.Move(tempPath, finalPath);
                    }
                    catch (IOException) when (File.Exists(finalPath))
                    {
                        // Another writer stored the same content first.
                        existing = true;
                    }
                }

                if (existed || existing)
                {
                    TryDelete(tempPath);
                    PinPendingMedia(digest);
                }
            }

            return new MediaRef(digest, total);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            ForgeLog.Warn("media", $"could not persist an external media blob: {ex.Message}", ex);
            return null;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
            ArrayPool<byte>.Shared.Return(bytes);
            TryDelete(tempPath);
        }
    }

    /// <summary>Opens one stored media blob for a streaming request writer.</summary>
    public Stream? OpenMedia(MediaRef media)
    {
        ArgumentNullException.ThrowIfNull(media);
        var directory = MediaDirectoryPath;
        if (string.IsNullOrEmpty(directory) || !IsSafeMediaId(media.Id))
        {
            return null;
        }

        var path = Path.Combine(directory, media.Id);
        if (!File.Exists(path))
        {
            ForgeLog.Warn("media", $"media blob '{media.Id}' is missing; the media block will read as unreadable.");
            return null;
        }

        try
        {
            return new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                3 * 1024,
                FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            ForgeLog.Warn("media", $"media blob '{media.Id}' could not be opened: {ex.Message}", ex);
            return null;
        }
    }

    /// <summary>Streams one stored media file into its base64 string without a decoded-byte copy.</summary>
    public string? ReadBase64(MediaRef media, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(media);
        var directory = MediaDirectoryPath;
        if (string.IsNullOrEmpty(directory) || !IsSafeMediaId(media.Id))
        {
            return null;
        }

        var path = Path.Combine(directory, media.Id);
        if (!File.Exists(path))
        {
            ForgeLog.Warn("media", $"media blob '{media.Id}' is missing; the media block will read as unreadable.");
            return null;
        }

        var encodedLength = media.EncodedLength;
        if (encodedLength <= 0 || encodedLength > int.MaxValue)
        {
            return null;
        }

        try
        {
            if (new FileInfo(path).Length != media.SizeBytes)
            {
                throw new IOException($"media blob '{path}' does not match its recorded size");
            }

            return string.Create((int)encodedLength, (path, ct, expectedBytes: media.SizeBytes), static (span, state) =>
            {
                using var stream = new FileStream(
                    state.path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    3 * 1024,
                    FileOptions.SequentialScan);
                var buffer = ArrayPool<byte>.Shared.Rent(3 * 1024);
                try
                {
                    var offset = 0;
                    long totalRead = 0;
                    while (offset < span.Length)
                    {
                        state.ct.ThrowIfCancellationRequested();
                        var maxBytes = Math.Min(buffer.Length / 3, (span.Length - offset) / 4) * 3;
                        if (maxBytes <= 0)
                        {
                            break;
                        }

                        var filled = 0;
                        while (filled < maxBytes)
                        {
                            var read = stream.Read(buffer, filled, maxBytes - filled);
                            if (read == 0)
                            {
                                break;
                            }

                            filled += read;
                        }

                        if (filled == 0)
                        {
                            break;
                        }

                        totalRead += filled;
                        if (!Convert.TryToBase64Chars(buffer.AsSpan(0, filled), span[offset..], out var written))
                        {
                            throw new IOException($"media blob '{state.path}' could not be base64 encoded");
                        }

                        offset += written;
                    }

                    if (offset != span.Length || totalRead != state.expectedBytes || stream.ReadByte() != -1)
                    {
                        throw new IOException($"media blob '{state.path}' does not match its recorded size");
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            ForgeLog.Warn("media", $"media blob '{media.Id}' could not be read: {ex.Message}", ex);
            return null;
        }
    }

    private void PinPendingMedia(string id)
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        while (true)
        {
            if (_pendingMedia.TryGetValue(id, out var current))
            {
                if (_pendingMedia.TryUpdate(id, new PendingMediaUse(current.Count + 1, now), current))
                {
                    return;
                }

                continue;
            }

            if (_pendingMedia.TryAdd(id, new PendingMediaUse(1, now)))
            {
                return;
            }
        }
    }

    private void ReleasePendingMedia(ChatMessage message) => ReleasePendingMedia(MessageMedia.CollectMediaIds(message));

    private void ReleasePendingMedia(HashSet<string> mediaIds)
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        foreach (var id in mediaIds)
        {
            while (true)
            {
                if (!_pendingMedia.TryGetValue(id, out var current))
                {
                    break;
                }

                if (current.Count <= 1)
                {
                    if (_pendingMedia.TryRemove(new KeyValuePair<string, PendingMediaUse>(id, current)))
                    {
                        break;
                    }

                    continue;
                }

                if (_pendingMedia.TryUpdate(id, new PendingMediaUse(current.Count - 1, now), current))
                {
                    break;
                }
            }
        }
    }

    private bool IsMediaPending(string id)
    {
        if (!_pendingMedia.TryGetValue(id, out var current))
        {
            return false;
        }

        if (DateTimeOffset.UtcNow.UtcTicks - current.Ticks <= PendingMediaProtectionTicks)
        {
            return true;
        }

        _pendingMedia.TryRemove(new KeyValuePair<string, PendingMediaUse>(id, current));
        return false;
    }

    /// <summary>Deletes one unreferenced media blob unless a caller just handed it out and has not committed its row yet.</summary>
    private void DeleteMediaFileIfUnprotected(string id)
    {
        if (string.IsNullOrEmpty(id) || !IsSafeMediaId(id))
        {
            return;
        }

        lock (_mediaFileGate)
        {
            if (IsMediaPending(id))
            {
                return;
            }

            var directory = MediaDirectoryPath;
            if (!string.IsNullOrEmpty(directory))
            {
                TryDelete(Path.Combine(directory, id));
            }
        }
    }

    /// <summary>Removes leftover temp files and media blobs no message references; runs once on store open.</summary>
    private async Task SweepMediaFilesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var directory = MediaDirectoryPath;
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        var referenced = new HashSet<string>(StringComparer.Ordinal);
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT media_id FROM message_media_refs";
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                referenced.Add(reader.GetString(0));
            }
        }

        foreach (var path in Directory.EnumerateFiles(directory))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name.StartsWith("tmp-", StringComparison.Ordinal))
            {
                TryDelete(path);
                continue;
            }

            if (!IsSafeMediaId(name) || referenced.Contains(name) || IsMediaPending(name))
            {
                continue;
            }

            lock (_mediaFileGate)
            {
                if (!IsMediaPending(name))
                {
                    TryDelete(path);
                }
            }
        }
    }

    private static bool IsSafeMediaId(string id) =>
        id.Length > 0 && id.Length <= 255 && id.All(static character => char.IsAsciiLetterOrDigit(character));

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("media", $"media file '{path}' could not be removed: {ex.Message}", ex);
        }
    }
}
