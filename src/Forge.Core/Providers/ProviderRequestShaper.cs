using System.Runtime.CompilerServices;
using System.Text;
using Forge.Abstractions;
using Forge.Core.Agents;

namespace Forge.Core.Providers;

/// <summary>
/// Request shaping copied from OpenCode's model request: media a model or wire format cannot take is replaced with a
/// readable note (plus invalid base64/format checks), then the newest media is kept within the inline budgets.
/// </summary>
internal static class ProviderRequestShaper
{
    private const long ImageBytesTrigger = 25L * 1024 * 1024;
    private const long ImageBytesTarget = 15L * 1024 * 1024;
    private const long AudioVideoBytesTrigger = 60L * 1024 * 1024;
    private const int AudioVideoCountTrigger = 4;
    private const long AudioVideoBytesTarget = 30L * 1024 * 1024;
    private const int AudioVideoCountTarget = 2;
    private const long PdfBytesTrigger = 32L * 1024 * 1024;
    private const long PdfBytesTarget = 32L * 1024 * 1024;

    private const string ImageRemoved =
        "[This image was removed to reduce the request size and is no longer visible. Do not make claims about its contents from memory. If needed, retrieve it again with an available tool or ask the user to attach it again.]";

    // Base64, MIME and PDF validation depend only on the immutable block; model, wire and tool-image policy still run
    // on every call. Weak keys keep the facts only while the block is alive.
    private static readonly ConditionalWeakTable<ImageBlock, ImageFacts> Images = new();
    private static readonly ConditionalWeakTable<FileBlock, FileFacts> Files = new();

    public static IReadOnlyList<ChatMessage> Shape(
        IReadOnlyList<ChatMessage> messages,
        ModelInputs? inputs,
        Func<string, bool>? wireCarries,
        bool includeToolImages,
        MediaLimitBounds? bounds = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (!AnyNeedShaping(messages))
        {
            return messages;
        }

        var unsupported = UnsupportedParts(messages, inputs, wireCarries, includeToolImages);
        return BoundMedia(unsupported, bounds);
    }

    internal static bool AnyNeedShaping(IReadOnlyList<ChatMessage> messages)
    {
        for (var index = 0; index < messages.Count; index++)
        {
            if (NeedsShaping(messages[index]))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool NeedsShaping(ChatMessage message)
    {
        for (var index = 0; index < message.Content.Count; index++)
        {
            var block = message.Content[index];
            if (block is ImageBlock or FileBlock)
            {
                return true;
            }

            if (block is ToolResultBlock result)
            {
                for (var inner = 0; inner < result.Blocks.Count; inner++)
                {
                    if (result.Blocks[inner] is ImageBlock or FileBlock)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public static IReadOnlyList<ChatMessage> UnsupportedParts(
        IReadOnlyList<ChatMessage> messages,
        ModelInputs? inputs,
        Func<string, bool>? wireCarries,
        bool includeToolImages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        List<ChatMessage>? result = null;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            if (!NeedsShaping(message))
            {
                if (result is not null)
                {
                    result.Add(message);
                }

                continue;
            }

            var mapped = MapMessage(message, block => ReplaceUnsupported(block, inputs, wireCarries, includeToolImages));
            if (result is null)
            {
                if (ReferenceEquals(mapped, message))
                {
                    continue;
                }

                result = new List<ChatMessage>(messages.Count);
                for (var earlier = 0; earlier < index; earlier++)
                {
                    result.Add(messages[earlier]);
                }
            }

            result.Add(mapped);
        }

        return result ?? messages;
    }

    public static IReadOnlyList<ChatMessage> BoundMedia(IReadOnlyList<ChatMessage> messages, MediaLimitBounds? bounds = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (!AnyNeedShaping(messages))
        {
            return messages;
        }

        var current = BoundPass(
            messages,
            static kind => kind == ModelInputs.Image,
            ImageBytesTrigger,
            int.MaxValue,
            ImageBytesTarget,
            int.MaxValue);
        current = BoundPass(
            current,
            static kind => kind is ModelInputs.Audio or ModelInputs.Video,
            AudioVideoBytesTrigger,
            AudioVideoCountTrigger,
            AudioVideoBytesTarget,
            AudioVideoCountTarget);
        current = BoundPass(
            current,
            static kind => kind == ModelInputs.Pdf,
            PdfBytesTrigger,
            int.MaxValue,
            PdfBytesTarget,
            int.MaxValue);
        if (bounds is null)
        {
            return current;
        }

        for (var index = 0; index < bounds.Counts.Length; index++)
        {
            if (bounds.Counts[index] is not { } window)
            {
                continue;
            }

            var kindIndex = index;
            current = BoundPass(
                current,
                kind => MatchesKind(kind, kindIndex),
                long.MaxValue,
                window.Trigger,
                long.MaxValue,
                window.Target);
        }

        if (bounds.TotalBytes is { } total)
        {
            current = BoundPass(
                current,
                static kind => kind is not ModelInputs.None,
                total.Trigger,
                int.MaxValue,
                total.Target,
                int.MaxValue);
        }

        return current;
    }

    private static bool MatchesKind(ModelInputs kind, int index) => index switch
    {
        0 => kind == ModelInputs.Image,
        1 => kind == ModelInputs.Pdf,
        2 => kind == ModelInputs.Video,
        3 => kind == ModelInputs.Audio,
        _ => false,
    };

    private static ContentBlock? ReplaceUnsupported(
        ContentBlock block,
        ModelInputs? inputs,
        Func<string, bool>? wireCarries,
        bool includeToolImages)
    {
        switch (block)
        {
            case ToolResultBlock result:
            {
                var mapped = MapBlocks(result.Blocks, inner => inner switch
                {
                    ImageBlock image => ReplaceImage(image, inputs, wireCarries, includeToolImages, toolResult: true),
                    FileBlock file => ReplaceFile(file, inputs, wireCarries),
                    _ => null,
                });
                return ReferenceEquals(mapped, result.Blocks) ? null : result with { Blocks = mapped };
            }

            case ImageBlock image:
                return ReplaceImage(image, inputs, wireCarries, includeToolImages, toolResult: false);

            case FileBlock file:
                return ReplaceFile(file, inputs, wireCarries);

            default:
                return null;
        }
    }

    private static ContentBlock? ReplaceImage(
        ImageBlock image,
        ModelInputs? inputs,
        Func<string, bool>? wireCarries,
        bool includeToolImages,
        bool toolResult)
    {
        var facts = FactsOf(image);
        var label = string.IsNullOrEmpty(image.Name) ? "image" : "\"" + image.Name + "\"";
        if (!facts.ValidBase64)
        {
            return new TextBlock("ERROR: Cannot read " + label + " (the image data is empty or not valid base64). Inform the user.");
        }

        var detected = facts.Detected;
        if (detected is not null && !detected.StartsWith("image/", StringComparison.Ordinal))
        {
            return new TextBlock("ERROR: Cannot read " + label + " (unsupported image format: " + detected + "). Inform the user.");
        }

        var modality = facts.Kind;
        if (inputs is { } known && (known & modality) == 0)
        {
            return new TextBlock("ERROR: Cannot read " + label + " (this model does not support " + ModalityName(modality) + " input). Inform the user.");
        }

        if (wireCarries is not null && !wireCarries(facts.Mime))
        {
            return new TextBlock("ERROR: Cannot read " + label + " (this provider does not support " + ModalityName(modality) + " input). Inform the user.");
        }

        if (toolResult && !includeToolImages)
        {
            return new TextBlock("ERROR: Cannot read " + label + " (image input is disabled for this request). Inform the user.");
        }

        return detected is not null && !string.Equals(detected, facts.Declared, StringComparison.Ordinal)
            ? image with { MediaType = detected }
            : null;
    }

    private static ContentBlock? ReplaceFile(FileBlock file, ModelInputs? inputs, Func<string, bool>? wireCarries)
    {
        var facts = FactsOf(file);
        var modality = facts.Kind;
        if (!facts.HasValidBase64(file))
        {
            var kind = modality == ModelInputs.Pdf ? "PDF" : ModalityName(modality);
            return new TextBlock("ERROR: Cannot read " + FileLabel(file, modality) + " (the " + kind + " data is empty or not valid base64). Inform the user.");
        }

        if (modality == ModelInputs.None)
        {
            if (wireCarries is not null && !wireCarries(facts.Declared))
            {
                return new TextBlock("ERROR: Cannot read " + FileLabel(file, modality) + " (this provider does not support attachment input). Inform the user.");
            }

            return null;
        }

        if (inputs is { } known && (known & modality) == 0)
        {
            return new TextBlock("ERROR: Cannot read " + FileLabel(file, modality) + " (this model does not support " + ModalityName(modality) + " input). Inform the user.");
        }

        if (wireCarries is not null && !wireCarries(facts.Declared))
        {
            return new TextBlock("ERROR: Cannot read " + FileLabel(file, modality) + " (this provider does not support " + ModalityName(modality) + " input). Inform the user.");
        }

        if (modality == ModelInputs.Pdf && facts.NeedsPassword(file))
        {
            return new TextBlock("ERROR: Cannot read " + FileLabel(file, modality) + " (the PDF is password protected). Inform the user and ask for a copy without a password.");
        }

        return null;
    }

    private static ImageFacts FactsOf(ImageBlock image) =>
        Images.GetValue(image, static block => ImageFacts.Read(block));

    private static FileFacts FactsOf(FileBlock file) =>
        Files.GetValue(file, static block => new FileFacts(block));

    private static string FileLabel(FileBlock file, ModelInputs modality) =>
        string.IsNullOrWhiteSpace(file.Name)
            ? ModalityName(modality)
            : "\"" + file.Name + "\"";

    private static byte[] DecodeBase64(string value)
    {
        var hasWhitespace = false;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                hasWhitespace = true;
                break;
            }
        }

        if (!hasWhitespace)
        {
            return Convert.FromBase64String(value);
        }

        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (!char.IsWhiteSpace(c))
            {
                builder.Append(c);
            }
        }

        return Convert.FromBase64String(builder.ToString());
    }

    private static IReadOnlyList<ChatMessage> BoundPass(
        IReadOnlyList<ChatMessage> messages,
        Func<ModelInputs, bool> matches,
        long triggerBytes,
        int triggerCount,
        long targetBytes,
        int targetCount)
    {
        var sizes = new List<long>();
        ForEachMedia(messages, (block, _) =>
        {
            if (matches(KindOfBlock(block)))
            {
                sizes.Add(SizeOf(block));
            }
        });
        if (sizes.Count == 0)
        {
            return messages;
        }

        var cut = 0;
        long kept = 0;
        for (var index = 0; index < sizes.Count; index++)
        {
            kept += sizes[index];
            if (kept <= triggerBytes && index + 1 - cut <= triggerCount)
            {
                continue;
            }

            while (kept > targetBytes || index + 1 - cut > targetCount)
            {
                kept -= sizes[cut++];
            }
        }

        if (cut == 0)
        {
            return messages;
        }

        var position = 0;
        List<ChatMessage>? result = null;
        for (var index = 0; index < messages.Count; index++)
        {
            var message = messages[index];
            var mapped = MapMessage(message, block =>
            {
                if (block is ToolResultBlock resultBlock)
                {
                    var inner = MapBlocks(resultBlock.Blocks, item =>
                    {
                        if (!matches(KindOfBlock(item)))
                        {
                            return null;
                        }

                        var currentPosition = position++;
                        return currentPosition < cut ? new TextBlock(RemovedNote(item)) : null;
                    });
                    return ReferenceEquals(inner, resultBlock.Blocks) ? null : resultBlock with { Blocks = inner };
                }

                if (!matches(KindOfBlock(block)))
                {
                    return null;
                }

                var at = position++;
                return at < cut ? new TextBlock(RemovedNote(block)) : null;
            });
            if (result is null)
            {
                if (ReferenceEquals(mapped, message))
                {
                    continue;
                }

                result = new List<ChatMessage>(messages.Count);
                for (var earlier = 0; earlier < index; earlier++)
                {
                    result.Add(messages[earlier]);
                }
            }

            result.Add(mapped);
        }

        return result ?? messages;
    }

    private static void ForEachMedia(IReadOnlyList<ChatMessage> messages, Action<ContentBlock, string> visit)
    {
        foreach (var message in messages)
        {
            foreach (var block in message.Content)
            {
                if (block is ToolResultBlock result)
                {
                    foreach (var inner in result.Blocks)
                    {
                        visit(inner, MediaTypeOf(inner));
                    }
                }
                else
                {
                    visit(block, MediaTypeOf(block));
                }
            }
        }
    }

    private static string MediaTypeOf(ContentBlock block) => block switch
    {
        ImageBlock image => image.MediaType,
        FileBlock file => file.MediaType,
        _ => string.Empty,
    };

    private static ModelInputs KindOfBlock(ContentBlock block) =>
        block is ImageBlock ? ModelInputs.Image : block is FileBlock file ? FactsOf(file).Kind : ModelInputs.None;

    private static long SizeOf(ContentBlock block) => block switch
    {
        ImageBlock image => image.Data.Length,
        FileBlock file => file.Data.Length,
        _ => 0,
    };

    private static string RemovedNote(ContentBlock block)
    {
        var kind = KindOfBlock(block);
        if (kind == ModelInputs.Image)
        {
            return ImageRemoved;
        }

        var label = kind == ModelInputs.Pdf ? "PDF" : ModalityName(kind);
        var name = block is FileBlock { Name.Length: > 0 } file ? file.Name : "the file";
        return "[This " + label + " was removed to reduce the request size and is no longer available. Do not make claims about its contents from memory. If needed, read "
               + name + " again or ask the user to attach it again.]";
    }

    private static ChatMessage MapMessage(ChatMessage message, Func<ContentBlock, ContentBlock?> map)
    {
        var content = MapBlocks(message.Content, map);
        return ReferenceEquals(content, message.Content) ? message : message with { Content = content };
    }

    private static IReadOnlyList<ContentBlock> MapBlocks(IReadOnlyList<ContentBlock> blocks, Func<ContentBlock, ContentBlock?> map)
    {
        List<ContentBlock>? result = null;
        for (var index = 0; index < blocks.Count; index++)
        {
            var block = blocks[index];
            var next = map(block);
            if (result is null)
            {
                if (next is null)
                {
                    continue;
                }

                result = new List<ContentBlock>(blocks.Count);
                for (var earlier = 0; earlier < index; earlier++)
                {
                    result.Add(blocks[earlier]);
                }
            }

            result.Add(next ?? block);
        }

        return result ?? blocks;
    }

    private static string Essence(string mediaType)
    {
        var separator = mediaType.IndexOf(';');
        var essence = separator < 0 ? mediaType : mediaType[..separator];
        return essence.Trim().ToLowerInvariant();
    }

    private static ModelInputs Modality(string essence)
    {
        if (essence.StartsWith("image/", StringComparison.Ordinal))
        {
            return ModelInputs.Image;
        }

        if (essence == "application/pdf")
        {
            return ModelInputs.Pdf;
        }

        if (essence.StartsWith("audio/", StringComparison.Ordinal))
        {
            return ModelInputs.Audio;
        }

        if (essence.StartsWith("video/", StringComparison.Ordinal))
        {
            return ModelInputs.Video;
        }

        return ModelInputs.None;
    }

    private static string ModalityName(ModelInputs modality) => modality switch
    {
        ModelInputs.Image => "image",
        ModelInputs.Pdf => "pdf",
        ModelInputs.Audio => "audio",
        ModelInputs.Video => "video",
        _ => "attachment",
    };

    private static bool IsValidBase64(string value)
    {
        var length = 0;
        var padding = 0;
        foreach (var c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if (c == '=')
            {
                if (++padding > 2)
                {
                    return false;
                }
            }
            else if (padding > 0 || !(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/'))
            {
                return false;
            }

            length++;
        }

        return length > 0 && length % 4 == 0;
    }

    private static string? DetectImage(string base64)
    {
        var sample = base64;
        var lead = sample.AsSpan(0, Math.Min(128, sample.Length));
        var hasWhitespace = false;
        foreach (var c in lead)
        {
            if (char.IsWhiteSpace(c))
            {
                hasWhitespace = true;
                break;
            }
        }

        if (hasWhitespace)
        {
            var builder = new StringBuilder(Math.Min(256, sample.Length));
            foreach (var c in sample)
            {
                if (!char.IsWhiteSpace(c))
                {
                    builder.Append(c);
                }

                if (builder.Length >= 256)
                {
                    break;
                }
            }

            sample = builder.ToString();
        }
        else if (sample.Length > 96)
        {
            sample = sample[..96];
        }

        var head = sample[..Math.Min(64, sample.Length)];
        head = head[..(head.Length - head.Length % 4)];
        if (head.Length < 4)
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(head);
        }
        catch (FormatException)
        {
            return null;
        }

        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            return "image/png";
        }

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (bytes.Length >= 6 && (StartsWithAscii(bytes, "GIF87a") || StartsWithAscii(bytes, "GIF89a")))
        {
            return "image/gif";
        }

        if (bytes.Length >= 12 && StartsWithAscii(bytes, "RIFF") && bytes[8] == (byte)'W' && bytes[9] == (byte)'E'
            && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return "image/webp";
        }

        if (bytes.Length >= 5 && bytes[0] == 0x25 && bytes[1] == 0x50 && bytes[2] == 0x44 && bytes[3] == 0x46 && bytes[4] == 0x2D)
        {
            return "application/pdf";
        }

        return null;
    }

    private static bool StartsWithAscii(byte[] bytes, string text)
    {
        if (bytes.Length < text.Length)
        {
            return false;
        }

        for (var index = 0; index < text.Length; index++)
        {
            if (bytes[index] != (byte)text[index])
            {
                return false;
            }
        }

        return true;
    }

    private sealed record ImageFacts(bool ValidBase64, string Declared, string? Detected, string Mime, ModelInputs Kind)
    {
        public static ImageFacts Read(ImageBlock image)
        {
            var declared = Essence(image.MediaType);
            if (!IsValidBase64(image.Data))
            {
                return new ImageFacts(false, declared, null, declared, ModelInputs.None);
            }

            var detected = DetectImage(image.Data);
            var mime = detected ?? declared;
            var modality = Modality(mime);
            if (modality == ModelInputs.None)
            {
                modality = ModelInputs.Image;
            }

            return new ImageFacts(true, declared, detected, mime, modality);
        }
    }

    private sealed class FileFacts
    {
        private readonly Lock gate = new();
        private bool? validBase64;
        private bool? needsPassword;

        public FileFacts(FileBlock file)
        {
            Declared = Essence(file.MediaType);
            Kind = Modality(Declared);
        }

        public string Declared { get; }

        public ModelInputs Kind { get; }

        public bool HasValidBase64(FileBlock file)
        {
            lock (gate)
            {
                validBase64 ??= IsValidBase64(file.Data);
                return validBase64.Value;
            }
        }

        public bool NeedsPassword(FileBlock file)
        {
            lock (gate)
            {
                needsPassword ??= PdfPassword.NeedsPassword(DecodeBase64(file.Data));
                return needsPassword.Value;
            }
        }
    }
}
