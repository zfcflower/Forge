using Forge.Abstractions;
using Forge.App.Services;

namespace Forge.App.ViewModels;

/// <summary>
/// The shell's "open the stored full output behind a pointer" entry: a receipt's report past its caps and a tool result the
/// loop spilled into an artifact are both stored output with only an id to name them, so both cards hand that id here. The
/// cards are leaves of the transcript, so the shell installs the opener the same way it installs
/// <see cref="EditorFileOpener.Handler"/>.
/// </summary>
internal static class ArtifactOpener
{
    /// <summary>
    /// Opens one artifact by id as a file named <c>fileName</c> (a report is markdown, a spilled tool result is a log); null in
    /// a host without a shell (a transcript rebuilt on its own draws no entry).
    /// </summary>
    internal static Action<string, string>? Handler { get; set; }
}

/// <summary>
/// The stored artifact as the file the preview tab opens: artifacts live in the artifact store, the preview opens
/// <em>files</em>, so the bytes are written under the temp folder first - the route the transcript's pictures already take
/// (<see cref="ChatPicture.Materialize"/>) - and old copies are swept away like the picture folder.
/// </summary>
internal static class ReceiptReport
{
    /// <summary>Where the copies go; nothing else lives here.</summary>
    internal static string Folder { get; } = TempFiles.Folder("forge-reports");

    /// <summary>
    /// Writes one artifact's bytes as a markdown file and returns its path, or null when there is nothing to write. The name is
    /// the artifact id's hash, so two receipts never share a file and no stored name can write outside the folder. Runs on a
    /// pool thread.
    /// </summary>
    internal static string? Materialize(ArtifactInfo info, ReadOnlyMemory<byte> content, string fileName)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (content.IsEmpty)
        {
            return null;
        }

        var folder = Folder;
        Directory.CreateDirectory(folder);
        TempFiles.Sweep(folder);
        var path = TempFiles.PathFor(folder, info.Id, fileName);
        File.WriteAllBytes(path, content.ToArray());
        return path;
    }
}
