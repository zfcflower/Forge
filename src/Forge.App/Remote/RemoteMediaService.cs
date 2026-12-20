using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Storage;

namespace Forge.App.Remote;

/// <summary>
/// Media blob storage (#27): uploads are bounded, type-checked files under <c>&lt;data&gt;/media/&lt;id&gt;</c>; messages
/// reference them by id and the server resolves the blob into the inline content blocks the session transcript stores.
/// Inline bytes keep the existing transcript/provider format; the blob itself avoids re-uploading base64 in prompts.
/// </summary>
internal sealed class RemoteMediaService
{
    public const long MaxUploadBytes = 32L * 1024 * 1024;
    public const long MaxPromptAttachmentBytes = 64L * 1024 * 1024;
    public const int MaxAttachmentsPerPrompt = 20;

    private static readonly string[] ImageTypes = ["image/png", "image/jpeg", "image/gif", "image/webp"];

    private readonly IMediaBlobStore store;
    private readonly string directory;

    public RemoteMediaService(IMediaBlobStore store, string dataDirectory)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        directory = Path.Combine(Path.GetFullPath(dataDirectory), "media");
    }

    public string DirectoryPath => directory;

    public async Task<MediaBlob> SaveAsync(
        string? sessionId,
        string? fileName,
        string? contentType,
        byte[] data,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0)
        {
            throw new ArgumentException("The uploaded media is empty.", nameof(data));
        }

        if (data.LongLength > MaxUploadBytes)
        {
            throw new ArgumentException($"The uploaded media exceeds the {MaxUploadBytes / (1024 * 1024)} MiB limit.", nameof(data));
        }

        var mediaType = NormalizeContentType(contentType);
        ValidateContentType(mediaType);
        var name = SanitizeFileName(fileName, mediaType);
        var id = Guid.NewGuid().ToString("n");
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var blob = new MediaBlob(id, sessionId, name, mediaType, data.LongLength, sha, DateTimeOffset.UtcNow);
        System.IO.Directory.CreateDirectory(directory);
        var path = PathFor(id);
        var temporary = path + "." + Guid.NewGuid().ToString("n") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, data, ct).ConfigureAwait(false);
            File.Move(temporary, path);
            await store.AddAsync(blob, ct).ConfigureAwait(false);
            return blob;
        }
        catch
        {
            TryDelete(temporary);
            TryDelete(path);
            throw;
        }
    }

    public async Task<(MediaBlob Blob, string Path)?> FindFileAsync(string id, CancellationToken ct)
    {
        var blob = await store.GetMediaAsync(id, ct).ConfigureAwait(false);
        if (blob is null)
        {
            return null;
        }

        var path = PathFor(blob.Id);
        return File.Exists(path) ? (blob, path) : null;
    }

    /// <summary>Reads a stored blob's bytes; null when the metadata or the file is missing.</summary>
    public async Task<(MediaBlob Blob, byte[] Data)?> ReadAsync(string id, CancellationToken ct)
    {
        var found = await FindFileAsync(id, ct).ConfigureAwait(false);
        if (found is null)
        {
            return null;
        }

        var bytes = await File.ReadAllBytesAsync(found.Value.Path, ct).ConfigureAwait(false);
        return (found.Value.Blob, bytes);
    }

    /// <summary>Converts uploaded media ids in a prompt into transcript attachment blocks (image/PDF/audio/video/text).</summary>
    public async Task<IReadOnlyList<ContentBlock>> ResolveAttachmentsAsync(
        IReadOnlyList<string> mediaIds,
        CancellationToken ct)
    {
        if (mediaIds.Count == 0)
        {
            return [];
        }

        if (mediaIds.Count > MaxAttachmentsPerPrompt)
        {
            throw new ArgumentException($"A message may carry at most {MaxAttachmentsPerPrompt} attachments.", nameof(mediaIds));
        }

        var blocks = new List<ContentBlock>(mediaIds.Count);
        long totalBytes = 0;
        foreach (var id in mediaIds)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("Attachment media id must not be blank.", nameof(mediaIds));
            }

            var found = await FindFileAsync(id.Trim(), ct).ConfigureAwait(false)
                ?? throw new ArgumentException($"Media '{id}' was not found.", nameof(mediaIds));
            var blob = found.Blob;
            if (blob.SizeBytes > MaxPromptAttachmentBytes - totalBytes)
            {
                throw new ArgumentException(
                    $"The message attachments exceed the {MaxPromptAttachmentBytes / (1024 * 1024)} MiB total limit.",
                    nameof(mediaIds));
            }

            totalBytes += blob.SizeBytes;
            var data = await File.ReadAllBytesAsync(found.Path, ct).ConfigureAwait(false);
            if (blob.ContentType.StartsWith("image/", StringComparison.Ordinal))
            {
                blocks.Add(new ImageBlock(blob.ContentType, Convert.ToBase64String(data)) { Name = blob.FileName });
            }
            else if (blob.ContentType.StartsWith("text/", StringComparison.Ordinal) || blob.ContentType == "application/json")
            {
                var text = DecodeText(data)
                    ?? throw new ArgumentException($"Media '{id}' is not valid UTF-8 text.", nameof(mediaIds));
                blocks.Add(TextAttachment.Create(blob.FileName, text));
            }
            else
            {
                blocks.Add(new FileBlock(blob.ContentType, Convert.ToBase64String(data), blob.FileName));
            }
        }

        return blocks;
    }

    private string PathFor(string id)
    {
        if (id.Length == 0 || id.Any(static character => !char.IsAsciiLetterOrDigit(character)))
        {
            throw new ArgumentException("Invalid media id.", nameof(id));
        }

        return Path.Combine(directory, id);
    }

    private static string NormalizeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return "application/octet-stream";
        }

        var media = contentType.Split(';', 2)[0].Trim().ToLowerInvariant();
        return media.Length == 0 ? "application/octet-stream" : media;
    }

    private static void ValidateContentType(string mediaType)
    {
        var allowed = ImageTypes.Contains(mediaType, StringComparer.Ordinal)
                      || mediaType == "application/pdf"
                      || mediaType.StartsWith("audio/", StringComparison.Ordinal)
                      || mediaType.StartsWith("video/", StringComparison.Ordinal)
                      || mediaType.StartsWith("text/", StringComparison.Ordinal)
                      || mediaType == "application/json";
        if (!allowed)
        {
            throw new ArgumentException($"Unsupported media type '{mediaType}'.");
        }
    }

    private static string SanitizeFileName(string? fileName, string mediaType)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? string.Empty : Path.GetFileName(fileName.Trim());
        if (name.Length == 0)
        {
            name = mediaType switch
            {
                "image/png" => "image.png",
                "image/jpeg" => "image.jpg",
                "image/gif" => "image.gif",
                "image/webp" => "image.webp",
                "application/pdf" => "document.pdf",
                _ => "upload",
            };
        }

        var cleaned = new string(name.Where(static character => !char.IsControl(character)).ToArray());
        if (cleaned.Length > 255)
        {
            cleaned = cleaned[..255];
        }

        return cleaned.Length == 0 ? "upload" : cleaned;
    }

    private static string? DecodeText(byte[] data)
    {
        try
        {
            var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var text = strict.GetString(data);
            return text.Contains('\0') ? null : text;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of a failed upload's partial file.
        }
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct)
    {
        var deleted = await store.DeleteMediaAsync(id, ct).ConfigureAwait(false);
        TryDelete(PathFor(id));
        return deleted;
    }

    /// <summary>Formats the public JSON object of one media blob.</summary>
    public static void WriteBlob(System.Text.Json.Utf8JsonWriter writer, MediaBlob blob)
    {
        writer.WriteStartObject();
        writer.WriteString("id", blob.Id);
        if (blob.SessionId is not null)
        {
            writer.WriteString("sessionID", blob.SessionId);
        }

        writer.WriteString("filename", blob.FileName);
        writer.WriteString("contentType", blob.ContentType);
        writer.WriteNumber("size", blob.SizeBytes);
        writer.WriteString("sha256", blob.Sha256);
        writer.WriteString("url", "/api/media/" + blob.Id);
        writer.WriteNumber("createdAt", blob.CreatedAt.ToUnixTimeMilliseconds());
        writer.WriteEndObject();
    }
}
