using Forge.Abstractions;
using Forge.App.Logging;
using Forge.Core.Storage;
using ZLogger;

namespace Forge.App.Services;

/// <summary>
/// An attachment of a message as a file in the workspace: the message carries the bytes inline, while the user and the agent
/// both deal in paths, so the bytes are written under <c>.forge/context/attachments/</c> under the attachment's own name (the
/// extension is what tells the preview, the OS and the agent what they are looking at). The copy is content-addressed, so the
/// same attachment always lands on the same path and a second click or a re-send reuses it instead of piling up copies.
/// Everything runs on a pool thread: decoding a multi-megabyte base64 payload is not a UI job.
/// <para>These copies are the user's files: nothing here ever deletes or sweeps them. A host without a workspace (a replay
/// built on its own) keeps the old temp folder, which does get swept, because there is nowhere else to put the bytes.</para>
/// </summary>
internal static class AttachmentFiles
{
    /// <summary>Where copies go in a host without a workspace: the temp folder, which is swept by <see cref="TempFiles"/>.</summary>
    private static string TempFolder => TempFiles.Folder("forge-attachments");

    /// <summary>Where one workspace's attachment copies go: its artifacts folder, which the prompt points the model at.</summary>
    internal static string FolderIn(string workspaceRoot) =>
        Path.Combine(WorkspaceLayout.ContextPath(workspaceRoot), WorkspaceLayout.AttachmentsFolder);

    /// <summary>
    /// Writes every attachment of one outgoing message into the workspace, so the file exists before it is clicked and the
    /// agent can be pointed at a real path. Best effort per block: a failure is traced and the rest are still written - the
    /// message itself is already carrying the bytes, so a missing copy costs a click, never the turn.
    /// </summary>
    internal static void Persist(IReadOnlyList<ContentBlock> blocks, string? workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        foreach (var block in blocks)
        {
            Materialize(block, workspaceRoot);
        }
    }

    /// <summary>A picture as a PNG/JPEG/GIF/WebP file, or null when the bytes are not one or cannot be written.</summary>
    internal static string? Materialize(ImageBlock image, string? workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(image);
        return Write(["image", image.MediaType, image.Data], "image" + ExtensionOf(image.MediaType, ".png"), () => Decode(image.Data), workspaceRoot);
    }

    /// <summary>A PDF, audio or video file under its own name, or null when it cannot be written.</summary>
    internal static string? Materialize(FileBlock file, string? workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(file);
        var name = FileNameOf(file.Name, file.MediaType);
        return Write(["file", file.MediaType, file.Data], name, () => Decode(file.Data), workspaceRoot);
    }

    /// <summary>The text of an inlined text or source file, written back under its own name, or null when it cannot be written.</summary>
    internal static string? Materialize(TextBlock text, string? workspaceRoot)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!TextAttachment.TryExtract(text.Text, out var name, out var content))
        {
            return null;
        }

        var fileName = FileNameOf(name, "text/plain");
        return Write(["text", name, content], fileName, () => System.Text.Encoding.UTF8.GetBytes(content), workspaceRoot);
    }

    /// <summary>
    /// The file any attachment block becomes - a picture, a PDF/audio/video file or an inlined text file; null for a block
    /// that is not an attachment. The one place the three shapes of a message's attachment are unwrapped, so a chip waiting in
    /// the composer and the same chip in a sent message cannot drift apart.
    /// </summary>
    internal static string? Materialize(ContentBlock block, string? workspaceRoot) => block switch
    {
        ImageBlock image => Materialize(image, workspaceRoot),
        FileBlock file => Materialize(file, workspaceRoot),
        TextBlock text => Materialize(text, workspaceRoot),
        _ => null,
    };

    /// <summary>
    /// The file's path: written once per content, so a second click reuses it, and never at all when the target already exists.
    /// A failure to decode or write is traced and answers null — a click that cannot open is not an error to raise.
    /// </summary>
    private static string? Write(ReadOnlySpan<string> keyParts, string fileName, Func<byte[]> read, string? workspaceRoot)
    {
        try
        {
            var inWorkspace = !string.IsNullOrWhiteSpace(workspaceRoot);
            var folder = inWorkspace ? FolderIn(workspaceRoot!) : TempFolder;
            var path = TempFiles.PathForParts(folder, fileName, keyParts);
            if (TempFiles.Exists(path))
            {
                return path;
            }

            var bytes = read();
            if (bytes.Length == 0)
            {
                return null;
            }

            if (inWorkspace)
            {
                Forge.IO.WorkspaceSeed.EnsureContextIgnore(workspaceRoot);
            }

            Directory.CreateDirectory(folder);
            if (!inWorkspace)
            {
                // Only the temp folder is swept: the workspace copy is the user's file and nothing here may delete it.
                TempFiles.Sweep(folder);
            }

            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppLogs.Session.ZLogWarning($"attachment could not be written: {exception.GetType().Name}: {exception.Message}");
            return null;
        }
    }

    private static byte[] Decode(string base64) => Convert.FromBase64String(base64);

    /// <summary>
    /// The name the copy takes: the attachment's own, cleaned to a bare file name and bounded, with an extension it can be
    /// recognised by — the original one when it has one, the media type's otherwise.
    /// </summary>
    private static string FileNameOf(string? name, string mediaType)
    {
        var bare = string.IsNullOrWhiteSpace(name) ? string.Empty : Path.GetFileName(name.Trim());
        var cleaned = new System.Text.StringBuilder(bare.Length);
        foreach (var character in bare)
        {
            cleaned.Append(Array.IndexOf(InvalidFileNameChars, character) >= 0 ? '_' : character);
        }

        var fileName = cleaned.ToString().Trim().TrimEnd('.');
        if (fileName.Length > 96)
        {
            var extension = Path.GetExtension(fileName);
            fileName = fileName[..Math.Max(1, 96 - extension.Length)] + extension;
        }

        if (Path.GetExtension(fileName).Length > 1)
        {
            return fileName;
        }

        return (fileName.Length == 0 ? "attachment" : fileName) + ExtensionOf(mediaType, ".bin");
    }

    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>The extension a media type is known by; <paramref name="fallback"/> for one nothing here knows.</summary>
    private static string ExtensionOf(string mediaType, string fallback) =>
        mediaType.ToLowerInvariant() switch
        {
            "application/pdf" => ".pdf",
            "text/plain" => ".txt",
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "audio/mpeg" => ".mp3",
            "audio/wav" or "audio/x-wav" => ".wav",
            "audio/mp4" or "audio/x-m4a" => ".m4a",
            "audio/ogg" => ".ogg",
            "audio/flac" => ".flac",
            "video/mp4" => ".mp4",
            "video/quicktime" => ".mov",
            "video/webm" => ".webm",
            "video/x-matroska" => ".mkv",
            _ => fallback,
        };
}
