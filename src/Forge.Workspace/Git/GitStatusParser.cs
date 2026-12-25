using System.Globalization;

namespace Forge.Workspace;

internal static class GitStatusParser
{
    public static IReadOnlyList<GitStatusEntry> Parse(string porcelain)
    {
        var entries = new List<GitStatusEntry>();
        if (string.IsNullOrEmpty(porcelain))
        {
            return entries;
        }

        var tokens = porcelain.Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length < 2)
            {
                continue;
            }

            switch (token[0])
            {
                case '1':
                {
                    var fields = token.Split(' ', 9);
                    if (fields.Length < 9)
                    {
                        continue;
                    }

                    entries.Add(new GitStatusEntry(fields[8], GitStatusKind.Ordinary, Status(fields[1][0]), Status(fields[1][1])));
                    break;
                }

                case '2':
                {
                    var fields = token.Split(' ', 10);
                    if (fields.Length < 10)
                    {
                        continue;
                    }

                    var originalPath = i + 1 < tokens.Length ? tokens[++i] : null;
                    var index = Status(fields[1][0]);
                    var kind = index == GitEntryStatus.Copied ? GitStatusKind.Copied : GitStatusKind.Renamed;
                    entries.Add(new GitStatusEntry(fields[9], kind, index, Status(fields[1][1]), originalPath));
                    break;
                }

                case 'u':
                {
                    var fields = token.Split(' ', 11);
                    if (fields.Length < 11)
                    {
                        continue;
                    }

                    entries.Add(new GitStatusEntry(fields[10], GitStatusKind.Unmerged, GitEntryStatus.Unmerged, GitEntryStatus.Unmerged));
                    break;
                }

                case '?':
                {
                    entries.Add(new GitStatusEntry(token[2..], GitStatusKind.Untracked, GitEntryStatus.Unmodified, GitEntryStatus.Untracked));
                    break;
                }

                case '!':
                {
                    entries.Add(new GitStatusEntry(token[2..], GitStatusKind.Ignored, GitEntryStatus.Unmodified, GitEntryStatus.Ignored));
                    break;
                }
            }
        }

        return entries;
    }

    /// <summary>
    /// Parses <c>git diff --name-status -z</c>: a status record followed by one path, or two paths for a rename or
    /// copy (old then new). Only the tree pair differs, so every entry has an unmodified worktree side.
    /// </summary>
    public static IReadOnlyList<GitStatusEntry> ParseNameStatus(string nameStatus)
    {
        var entries = new List<GitStatusEntry>();
        if (string.IsNullOrEmpty(nameStatus))
        {
            return entries;
        }

        var tokens = nameStatus.Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length == 0)
            {
                continue;
            }

            var status = Status(token[0]);
            if (token[0] is 'R' or 'C')
            {
                if (i + 2 >= tokens.Length)
                {
                    break;
                }

                var original = tokens[++i];
                var path = tokens[++i];
                var kind = token[0] == 'R' ? GitStatusKind.Renamed : GitStatusKind.Copied;
                entries.Add(new GitStatusEntry(path, kind, status, GitEntryStatus.Unmodified, original));
                continue;
            }

            if (i + 1 >= tokens.Length)
            {
                break;
            }

            var kindOfChange = token[0] == 'U' ? GitStatusKind.Unmerged : GitStatusKind.Ordinary;
            entries.Add(new GitStatusEntry(tokens[++i], kindOfChange, status, GitEntryStatus.Unmodified));
        }

        return entries;
    }

    /// <summary>
    /// Parses <c>git diff --numstat -z</c>: a record is <c>added\ttab deleted\ttab path</c>; a rename or copy leaves the
    /// path empty and follows with the old then the new path as two NUL-separated records; a binary file prints
    /// <c>-</c> for both counts.
    /// </summary>
    public static IReadOnlyList<GitNumStat> ParseNumStat(string numStat)
    {
        var stats = new List<GitNumStat>();
        if (string.IsNullOrEmpty(numStat))
        {
            return stats;
        }

        var tokens = numStat.Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length == 0)
            {
                continue;
            }

            var firstTab = token.IndexOf('\t');
            if (firstTab < 0)
            {
                continue;
            }

            var secondTab = token.IndexOf('\t', firstTab + 1);
            if (secondTab < 0)
            {
                continue;
            }

            var addedText = token[..firstTab];
            var deletedText = token[(firstTab + 1)..secondTab];
            var path = token[(secondTab + 1)..];
            string? oldPath = null;
            if (path.Length == 0)
            {
                if (i + 2 >= tokens.Length)
                {
                    break;
                }

                oldPath = tokens[++i];
                path = tokens[++i];
            }

            var binary = addedText == "-" || deletedText == "-";
            stats.Add(new GitNumStat(
                path,
                oldPath,
                binary ? 0 : int.Parse(addedText, CultureInfo.InvariantCulture),
                binary ? 0 : int.Parse(deletedText, CultureInfo.InvariantCulture),
                binary));
        }

        return stats;
    }

    private static GitEntryStatus Status(char code) => code switch
    {
        'M' => GitEntryStatus.Modified,
        'T' => GitEntryStatus.TypeChanged,
        'A' => GitEntryStatus.Added,
        'D' => GitEntryStatus.Deleted,
        'R' => GitEntryStatus.Renamed,
        'C' => GitEntryStatus.Copied,
        'U' => GitEntryStatus.Unmerged,
        '?' => GitEntryStatus.Untracked,
        '!' => GitEntryStatus.Ignored,
        _ => GitEntryStatus.Unmodified,
    };
}
