namespace Forge.App.Cushty.Backend;

/// <summary>
/// Immutable, gitignore-aware file index for the right-side file tree. Mirrors Forge.App's FileIndex:
/// children are stored per directory, directories sort before files, and node view models are only
/// materialized for expanded levels.
/// </summary>
internal sealed class ForgeWorkspaceFileIndex
{
    private readonly Dictionary<string, List<ForgeDirectoryEntry>> _byDirectory;
    private readonly string _root;

    private ForgeWorkspaceFileIndex(string root, Dictionary<string, List<ForgeDirectoryEntry>> byDirectory, int fileCount)
    {
        _root = root;
        _byDirectory = byDirectory;
        FileCount = fileCount;
    }

    public int FileCount { get; }

    public static ForgeWorkspaceFileIndex FromPaths(string root, IReadOnlyList<string> paths)
    {
        var rootFull = Path.GetFullPath(root);
        var children = new Dictionary<string, List<ForgeDirectoryEntry>>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var fileCount = 0;

        for (var i = 0; i < paths.Count; i++)
        {
            var normalized = paths[i].Replace('\\', '/').Trim('/');
            if (normalized.Length == 0)
            {
                continue;
            }

            var remaining = normalized.AsSpan();
            var parent = string.Empty;
            while (remaining.Length > 0)
            {
                var slash = remaining.IndexOf('/');
                ReadOnlySpan<char> nameSpan;
                bool isLeaf;
                if (slash >= 0)
                {
                    nameSpan = remaining[..slash];
                    remaining = remaining[(slash + 1)..].TrimStart('/');
                    isLeaf = remaining.Length == 0;
                }
                else
                {
                    nameSpan = remaining;
                    remaining = [];
                    isLeaf = true;
                }

                if (nameSpan.Length == 0)
                {
                    continue;
                }

                if (!children.TryGetValue(parent, out var list))
                {
                    list = [];
                    children[parent] = list;
                    names[parent] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }

                var nameSet = names[parent];
                var nameLookup = nameSet.GetAlternateLookup<ReadOnlySpan<char>>();
                string rel;
                if (nameLookup.Contains(nameSpan))
                {
                    rel = parent.Length == 0 ? nameSpan.ToString() : string.Concat(parent, "/", nameSpan);
                }
                else
                {
                    var name = nameSpan.ToString();
                    rel = parent.Length == 0 ? name : parent + "/" + name;
                    nameSet.Add(name);
                    var full = Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar));
                    list.Add(new ForgeDirectoryEntry(full, rel, name, IsDirectory: !isLeaf));
                }

                if (isLeaf)
                {
                    fileCount++;
                    break;
                }

                parent = rel;
            }
        }

        foreach (var list in children.Values)
        {
            list.Sort(static (a, b) =>
            {
                if (a.IsDirectory != b.IsDirectory)
                {
                    return a.IsDirectory ? -1 : 1;
                }

                return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });
            list.TrimExcess();
        }

        children.TrimExcess();
        return new ForgeWorkspaceFileIndex(rootFull, children, fileCount);
    }

    public IReadOnlyList<ForgeDirectoryEntry> List(string relativeDirectory)
    {
        var key = relativeDirectory.Replace('\\', '/').Trim('/');
        return _byDirectory.TryGetValue(key, out var list) ? list : [];
    }
}
