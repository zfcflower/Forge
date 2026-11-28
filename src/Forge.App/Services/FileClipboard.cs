using System.Globalization;

namespace Forge.App.Services;

/// <summary>
/// The file clipboard both inspector trees offer: one remembered path, and the paste that writes it into a folder under a free
/// name. It is a service rather than panel state because 复制 and 粘贴 live on the row menu of two panels - copying a report in
/// the artifacts tree and pasting it beside a source file has to be the same operation.
/// </summary>
internal sealed class FileClipboard
{
    private string? remembered;

    /// <summary>True once something was copied; the paste item is offered exactly then.</summary>
    public bool HasFile { get; private set; }

    /// <summary>Remembers a path the tree can see; a path that no longer exists is refused instead of pasting nothing later.</summary>
    public void Remember(string path)
    {
        if (path.Length == 0 || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return;
        }

        remembered = path;
        HasFile = true;
    }

    /// <summary>
    /// Writes the remembered path into <paramref name="directory"/> under the first name not taken ("a - copy2.txt"), file or
    /// folder tree. Returns false when there is nothing to paste or the target folder is gone.
    /// </summary>
    public async Task<bool> PasteIntoAsync(string directory, CancellationToken ct)
    {
        if (remembered is not { Length: > 0 } source || directory.Length == 0 || !Directory.Exists(directory))
        {
            return false;
        }

        var sourceIsDirectory = Directory.Exists(source);
        if (!sourceIsDirectory && !File.Exists(source))
        {
            return false;
        }

        try
        {
            var target = FreeName(directory, Path.GetFileName(source), sourceIsDirectory);
            if (sourceIsDirectory)
            {
                await Task.Run(() => CopyDirectory(source, target), ct).ConfigureAwait(true);
            }
            else
            {
                await Task.Run(() => File.Copy(source, target), ct).ConfigureAwait(true);
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The first name in <paramref name="directory"/> that is a free variant of <paramref name="name"/> ("a - copy.txt").</summary>
    private static string FreeName(string directory, string name, bool isDirectory = false)
    {
        var candidate = Path.Combine(directory, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate))
        {
            return candidate;
        }

        var stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        var extension = isDirectory ? string.Empty : Path.GetExtension(name);
        for (var index = 2; ; index++)
        {
            candidate = Path.Combine(directory, $"{stem} - copy{index.ToString(CultureInfo.InvariantCulture)}{extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Copies a folder tree into a path that does not exist yet (paste of a folder).</summary>
    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (var child in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(child, Path.Combine(target, Path.GetFileName(child)));
        }
    }
}
