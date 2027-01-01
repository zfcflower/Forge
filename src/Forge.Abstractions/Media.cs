namespace Forge.Abstractions;

/// <summary>
/// A media payload kept outside message history: the content-addressed id of the bytes under the app's media directory
/// plus the decoded byte length. The MIME type and display name stay on the owning content block.
/// </summary>
public sealed record MediaRef(string Id, long SizeBytes)
{
    /// <summary>The length of the base64 encoding of the stored bytes.</summary>
    public long EncodedLength => ((SizeBytes + 2) / 3) * 4;
}

/// <summary>
/// Content-addressed storage for media blocks, implemented by the SQLite session store. Implementations persist the bytes
/// outside the message JSON so history and compaction state only keep lightweight references.
/// </summary>
public interface IMediaStore
{
    /// <summary>
    /// Stores one base64 media payload under its content id and returns the reference, or null when the input is not valid
    /// base64 or cannot be persisted (the block then stays inline).
    /// </summary>
    Task<MediaRef?> StoreBase64Async(string base64, CancellationToken ct = default);

    /// <summary>Reads the base64 payload of an external media reference, or null when the blob is missing or unreadable.</summary>
    string? ReadBase64(MediaRef media, CancellationToken ct = default);
}

/// <summary>
/// Optional streaming reader for external media blobs. A provider request writer can copy the stored bytes straight into
/// its wire format as bounded base64 segments without materialising one large base64 string.
/// </summary>
public interface IMediaStreamStore
{
    /// <summary>Opens the stored blob for reading, or returns null when it is missing or cannot be read.</summary>
    Stream? OpenMedia(MediaRef media);
}

/// <summary>
/// Marker for chat providers that resolve external media references themselves at send time instead of expecting the
/// request handed to <c>StreamAsync</c> to carry inline base64 payloads.
/// </summary>
public interface IMediaMaterializingChatProvider;

/// <summary>Fills external media references with their inline base64 payloads without mutating the source message.</summary>
public static class MediaPayloads
{
    public static ChatMessage Materialize(IMediaStore mediaStore, ChatMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mediaStore);
        ArgumentNullException.ThrowIfNull(message);
        var content = Materialize(mediaStore, message.Content, ct);
        return ReferenceEquals(content, message.Content) ? message : message with { Content = content };
    }

    public static IReadOnlyList<ContentBlock> Materialize(
        IMediaStore mediaStore,
        IReadOnlyList<ContentBlock> blocks,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mediaStore);
        ArgumentNullException.ThrowIfNull(blocks);
        List<ContentBlock>? changed = null;
        for (var index = 0; index < blocks.Count; index++)
        {
            var next = Materialize(mediaStore, blocks[index], ct);
            if (changed is null)
            {
                if (ReferenceEquals(next, blocks[index]))
                {
                    continue;
                }

                changed = new List<ContentBlock>(blocks.Count);
                for (var earlier = 0; earlier < index; earlier++)
                {
                    changed.Add(blocks[earlier]);
                }
            }

            changed.Add(next);
        }

        return changed ?? blocks;
    }

    private static ContentBlock Materialize(IMediaStore mediaStore, ContentBlock block, CancellationToken ct)
    {
        switch (block)
        {
            case ToolResultBlock result:
            {
                var mapped = Materialize(mediaStore, result.Blocks, ct);
                return ReferenceEquals(mapped, result.Blocks) ? result : result with { Blocks = mapped };
            }

            case ImageBlock { Media: { } media, Data.Length: 0 } image:
            {
                var base64 = mediaStore.ReadBase64(media, ct);
                return string.IsNullOrEmpty(base64) ? MissingImageNote(image) : image with { Data = base64, Media = null };
            }

            case FileBlock { Media: { } media, Data.Length: 0 } file:
            {
                var base64 = mediaStore.ReadBase64(media, ct);
                return string.IsNullOrEmpty(base64) ? MissingFileNote(file) : file with { Data = base64, Media = null };
            }

            case FileMentionBlock { Media: { } media, DataBase64.Length: 0 } mention:
            {
                var base64 = mediaStore.ReadBase64(media, ct);
                return string.IsNullOrEmpty(base64) ? MissingFileNote(mention.Name) : mention with { DataBase64 = base64, Media = null };
            }

            default:
                return block;
        }
    }

    private static TextBlock MissingImageNote(ImageBlock image) =>
        new("ERROR: Cannot read " + Label(image.Name, "image") + " (the attachment is missing or unreadable). Inform the user.");

    private static TextBlock MissingFileNote(FileBlock file) =>
        new("ERROR: Cannot read " + Label(file.Name, "the file") + " (the attachment is missing or unreadable). Inform the user.");

    private static TextBlock MissingFileNote(string? name) =>
        new("ERROR: Cannot read " + Label(name, "the file") + " (the attachment is missing or unreadable). Inform the user.");

    private static string Label(string? name, string fallback) =>
        string.IsNullOrEmpty(name) ? fallback : "\"" + name + "\"";
}
