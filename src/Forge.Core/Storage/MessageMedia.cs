using Forge.Abstractions;
using Forge.Core.Providers;

namespace Forge.Core.Storage;

/// <summary>
/// Moves inline media payloads of a message into the external media store before the message enters history or the
/// session log, leaving lightweight <see cref="MediaRef"/> blocks behind.
/// </summary>
public static class MessageMedia
{
    /// <summary>
    /// Stores every inline image/file payload of <paramref name="message"/> in <paramref name="mediaStore"/> and returns the
    /// lightweight message, or the same message when it has no inline media or nothing could be stored.
    /// </summary>
    public static async Task<ChatMessage> ExternalizeAsync(
        IMediaStore mediaStore,
        ChatMessage message,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mediaStore);
        ArgumentNullException.ThrowIfNull(message);
        if (!HasInlineMedia(message.Content))
        {
            return message;
        }

        var content = await ExternalizeBlocksAsync(mediaStore, message.Content, ct).ConfigureAwait(false);
        return content is null ? message : message with { Content = content };
    }

    internal static HashSet<string> CollectMediaIds(ChatMessage message)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        CollectMediaIds(message.Content, ids);
        return ids;
    }

    internal static void CollectMediaIds(IReadOnlyList<ContentBlock> blocks, HashSet<string> ids)
    {
        for (var index = 0; index < blocks.Count; index++)
        {
            switch (blocks[index])
            {
                case ToolResultBlock result:
                    CollectMediaIds(result.Blocks, ids);
                    break;
                case ImageBlock { Media: { } imageMedia }:
                    ids.Add(imageMedia.Id);
                    break;
                case FileBlock { Media: { } fileMedia }:
                    ids.Add(fileMedia.Id);
                    break;
                case FileMentionBlock { Media: { } mentionMedia }:
                    ids.Add(mentionMedia.Id);
                    break;
            }
        }
    }

    internal static bool HasInlineMedia(IReadOnlyList<ContentBlock> blocks)
    {
        for (var index = 0; index < blocks.Count; index++)
        {
            switch (blocks[index])
            {
                case ToolResultBlock result when HasInlineMedia(result.Blocks):
                case ImageBlock { Media: null, Data.Length: > 0 }:
                case FileBlock { Media: null, Data.Length: > 0 }:
                case FileMentionBlock { Media: null, DataBase64.Length: > 0 } mention
                    when !string.Equals(mention.Mime, "text/plain", StringComparison.OrdinalIgnoreCase)
                         && !string.Equals(mention.Mime, "application/x-directory", StringComparison.OrdinalIgnoreCase):
                    return true;
            }
        }

        return false;
    }

    private static async Task<IReadOnlyList<ContentBlock>?> ExternalizeBlocksAsync(
        IMediaStore mediaStore,
        IReadOnlyList<ContentBlock> blocks,
        CancellationToken ct)
    {
        List<ContentBlock>? changed = null;
        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            var next = await ExternalizeBlockAsync(mediaStore, block, ct).ConfigureAwait(false);
            if (changed is null)
            {
                if (next is null)
                {
                    continue;
                }

                changed = new List<ContentBlock>(blocks.Count);
                for (var earlier = 0; earlier < index; earlier++)
                {
                    changed.Add(blocks[earlier]);
                }
            }

            changed.Add(next ?? block);
        }

        return changed;
    }

    private static async Task<ContentBlock?> ExternalizeBlockAsync(
        IMediaStore mediaStore,
        ContentBlock block,
        CancellationToken ct)
    {
        switch (block)
        {
            case ToolResultBlock result:
            {
                var mapped = await ExternalizeBlocksAsync(mediaStore, result.Blocks, ct).ConfigureAwait(false);
                return mapped is null ? null : result with { Blocks = mapped };
            }

            case ImageBlock { Media: null, Data.Length: > 0 } image:
            {
                var detected = ProviderRequestShaper.DetectImage(image.Data);
                if (detected is not null && !detected.StartsWith("image/", StringComparison.Ordinal))
                {
                    // Keep malformed data inline so request shaping reports the same unsupported-format error.
                    return null;
                }

                var media = await mediaStore.StoreBase64Async(image.Data, ct).ConfigureAwait(false);
                if (media is null)
                {
                    return null;
                }

                var normalized = detected is not null && !string.Equals(detected, image.MediaType, StringComparison.OrdinalIgnoreCase)
                    ? image with { MediaType = detected }
                    : image;
                return normalized with { Data = string.Empty, Media = media };
            }

            case FileBlock { Media: null, Data.Length: > 0 } file:
            {
                var media = await mediaStore.StoreBase64Async(file.Data, ct).ConfigureAwait(false);
                return media is null ? null : file with { Data = string.Empty, Media = media };
            }

            case FileMentionBlock { Media: null, DataBase64.Length: > 0 } mention
                when !string.Equals(mention.Mime, "text/plain", StringComparison.OrdinalIgnoreCase)
                     && !string.Equals(mention.Mime, "application/x-directory", StringComparison.OrdinalIgnoreCase):
            {
                var detected = mention.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    ? ProviderRequestShaper.DetectImage(mention.DataBase64)
                    : null;
                if (detected is not null && !detected.StartsWith("image/", StringComparison.Ordinal))
                {
                    return null;
                }

                var media = await mediaStore.StoreBase64Async(mention.DataBase64, ct).ConfigureAwait(false);
                if (media is null)
                {
                    return null;
                }

                return (detected is not null && !string.Equals(detected, mention.Mime, StringComparison.OrdinalIgnoreCase)
                    ? mention with { Mime = detected }
                    : mention) with { DataBase64 = string.Empty, Media = media };
            }

            default:
                return null;
        }
    }
}
