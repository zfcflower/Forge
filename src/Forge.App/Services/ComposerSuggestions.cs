using Forge.Abstractions;
using Forge.App.Skills;

namespace Forge.App.Services;

/// <summary>
/// The skills one discovery pass found, and the copies it did not use: a later root's same-named file is never loaded, and
/// its real path is what the settings card shows beside the winning copy so the conflict is visible without a second scan.
/// </summary>
internal sealed record SkillDiscovery(IReadOnlyList<SlashEntry> Skills, IReadOnlyList<ShadowedSkill> Shadowed)
{
    public static SkillDiscovery Empty { get; } = new([], []);
}

/// <summary>A copy of a skill that lost to an earlier root: the name it declared, its <c>SKILL.md</c> and the winner's file.</summary>
internal sealed record ShadowedSkill(string Name, string Path, string WinnerPath);

/// <summary>What kind of picker a composer token opens.</summary>
internal enum ComposerTokenKind
{
    None,
    Slash,
    Mention,
}

/// <summary>The token under the caret: its kind, where it starts (the trigger character) and the text after the trigger.</summary>
internal readonly record struct ComposerToken(ComposerTokenKind Kind, int Start, string Query)
{
    public static ComposerToken None => new(ComposerTokenKind.None, -1, string.Empty);

    public int Length => Query.Length + 1;
}

/// <summary>
/// One entry of a slash picker: a command or a skill. <see cref="Path"/> is the skill's <c>SKILL.md</c> (empty for a
/// command), so the settings page can say where a skill came from without discovering it a second time.
/// <para><see cref="AllowedTools"/> is the front matter's <c>allowed-tools</c>: the tools the skill declares it is
/// pre-authorized to use, in declaration order. Null for a command and for a skill that declares none, because no
/// declaration means no filtering - an unknown tool is not an unavailable one.</para>
/// </summary>
internal sealed record SlashEntry(string Name, string Description, bool IsSkill, string Path = "", SkillScope Scope = SkillScope.None, bool IsWorkflow = false, IReadOnlyList<string>? AllowedTools = null, bool IsAgent = false, string? AgentName = null)
{
    /// <summary>The command template's body; null for a skill, an agent or a built-in local command.</summary>
    public string? TemplateBody { get; init; }

    /// <summary>The command template's argument hint, shown in the menu and used for slot marker words.</summary>
    public string? ArgumentHint { get; init; }

    /// <summary>
    /// The skill's stable identity: the folder that owns its <c>SKILL.md</c> (the entry's own name for a command). The front
    /// matter's <c>name</c> is display text a skill may reword at will, so what has to keep pointing at the same skill across
    /// an edit - collisions between sources, the <c>skill</c> tool's argument, preference keys - keys on this instead.
    /// </summary>
    public string Id => IsSkill && Path.Length > 0
        ? System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Path)) ?? Name
        : Name;

    /// <summary>
    /// Whether <see cref="AllowedTools"/> names a git write (<c>git_sync</c>, <c>git_branch</c>) the asking session cannot
    /// have (<paramref name="hasGitWrite"/> is false). That is the one family a sub-session is denied, so a skill that
    /// declares nothing, or anything else, never needs it.
    /// </summary>
    public bool RequiresUnavailable(bool hasGitWrite)
    {
        if (AllowedTools is not { Count: > 0 } tools)
        {
            return false;
        }

        foreach (var tool in tools)
        {
            if (!hasGitWrite && IsGitWrite(tool))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The two tools that change git state (the write set of the <c>ShellPolicy</c> git tools): the root session's alone.</summary>
    private static bool IsGitWrite(string tool) => tool is "git_sync" or "git_branch";
}

/// <summary>
/// The folder a discovered skill came from, as the settings page badges it: the same origins, and the same words, as the
/// prompts section's <c>PromptTemplateScope</c> - <see cref="BuiltIn"/> is what FORGE ships in both. <see cref="None"/>
/// is a command entry, which has no folder to come from.
/// </summary>
internal enum SkillScope
{
    /// <summary>Not a discovered skill (a command), or a skill whose folder is not one of the four below.</summary>
    None,

    /// <summary>The user directory's <c>skills</c> folder (<c>~/.forge/skills</c>), shared by every workspace.</summary>
    Global,

    /// <summary>The workspace's <c>.forge/skills</c>: this project's own skills.</summary>
    Project,

    /// <summary>
    /// A skill directory the user added one by one (<c>preferences.skillImports</c>). Its folder is the skill itself, and
    /// it sits right after the project's own skills: a project copy of the same name still wins.
    /// </summary>
    Imported,

    /// <summary>
    /// The skills the FORGE product ships, materialized under <c>&lt;UserData&gt;/builtin-skills</c> by
    /// <c>BuiltInSkills.Materialize</c>. The lowest priority of the four: a workspace or user copy of the same name shadows it.
    /// </summary>
    BuiltIn,
}

/// <summary>
/// The pure logic behind the composer's <c>/</c> and <c>@</c> pickers: finding the token under the caret, filtering
/// commands, skills and workspace files against it, and rewriting the draft when an entry is chosen.
/// </summary>
internal static class ComposerSuggestions
{
    public const int MaxFileResults = 50;

    /// <summary>
    /// The trigger token that ends at <paramref name="caret"/>: a word starting with <c>/</c> or <c>@</c>, where the
    /// trigger is the first character of the text or follows whitespace (so <c>a/b</c> and <c>me@host</c> do not open).
    /// </summary>
    public static ComposerToken FindToken(string? text, int caret)
    {
        if (string.IsNullOrEmpty(text) || caret <= 0 || caret > text.Length)
        {
            return ComposerToken.None;
        }

        var start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
        {
            start--;
        }

        if (start == caret)
        {
            return ComposerToken.None;
        }

        var trigger = text[start];
        if (trigger is not ('/' or '@'))
        {
            return ComposerToken.None;
        }

        var querySpan = text.AsSpan(start + 1, caret - start - 1);
        if (querySpan.Contains(trigger))
        {
            return ComposerToken.None;
        }

        return new ComposerToken(
            trigger == '/' ? ComposerTokenKind.Slash : ComposerTokenKind.Mention,
            start,
            querySpan.Length == 0 ? string.Empty : querySpan.ToString());
    }

    /// <summary>Entries whose name contains the query (case-insensitive); name-prefix matches first, then commands before skills, then by name.</summary>
    public static IReadOnlyList<SlashEntry> FilterSlash(IEnumerable<SlashEntry> entries, string query)
    {
        ArgumentNullException.ThrowIfNull(entries);
        query ??= string.Empty;
        var ranked = new List<(SlashEntry Entry, int Rank)>();
        foreach (var entry in entries)
        {
            var rank = SlashRank(entry, query);
            if (rank >= 0)
            {
                ranked.Add((entry, rank));
            }
        }

        if (ranked.Count == 0)
        {
            return [];
        }

        if (ranked.Count > 1)
        {
            ranked.Sort(static (a, b) =>
            {
                var cmp = a.Rank.CompareTo(b.Rank);
                if (cmp != 0)
                {
                    return cmp;
                }

                cmp = a.Entry.IsSkill.CompareTo(b.Entry.IsSkill);
                return cmp != 0 ? cmp : string.Compare(a.Entry.Name, b.Entry.Name, StringComparison.OrdinalIgnoreCase);
            });
        }

        var result = new SlashEntry[ranked.Count];
        for (var i = 0; i < ranked.Count; i++)
        {
            result[i] = ranked[i].Entry;
        }

        return result;
    }

    /// <summary>
    /// The sessions of the <c>@</c> picker's session group matching <paramref name="query"/>, prefix matches first and then
    /// by name; an empty query lists them all. The group is what makes a mention structured (forge-core "session messaging"), so it is
    /// ranked ahead of the file rows the same picker shows.
    /// </summary>
    public static IReadOnlyList<Forge.App.ViewModels.SessionMentionTarget> FilterSessions(
        IEnumerable<Forge.App.ViewModels.SessionMentionTarget> targets,
        string query)
    {
        ArgumentNullException.ThrowIfNull(targets);
        query ??= string.Empty;
        var ranked = new List<(Forge.App.ViewModels.SessionMentionTarget Target, int Rank)>();
        foreach (var target in targets)
        {
            var rank = Rank(target.Name, query);
            if (rank >= 0)
            {
                ranked.Add((target, rank));
            }
        }

        if (ranked.Count == 0)
        {
            return [];
        }

        if (ranked.Count > 1)
        {
            ranked.Sort(static (a, b) =>
            {
                var cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : string.Compare(a.Target.Name, b.Target.Name, StringComparison.OrdinalIgnoreCase);
            });
        }

        var result = new Forge.App.ViewModels.SessionMentionTarget[ranked.Count];
        for (var i = 0; i < ranked.Count; i++)
        {
            result[i] = ranked[i].Target;
        }

        return result;
    }

    /// <summary>
    /// Up to <paramref name="limit"/> files matching the query: file-name prefix, then file-name substring, then path
    /// substring, then the query's characters in order anywhere in the path (fuzzy). Shorter paths win ties.
    /// <para>A query containing <c>/</c> names a directory scope: the segments before its last <c>/</c> must match a run
    /// of whole directory segments anywhere in the path, and the text after it ranks only what remains below that
    /// run. Files outside every such run do not match at all, so <c>src/</c> lists only entries below a <c>src</c>
    /// directory, and nothing else.</para>
    /// </summary>
    public static IReadOnlyList<string> FilterFiles(IEnumerable<string> files, string query, int limit = MaxFileResults)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (limit <= 0)
        {
            return [];
        }

        query ??= string.Empty;
        if (query.Contains('\\'))
        {
            query = query.Replace('\\', '/');
        }

        var heap = new TopK<(string Path, int Rank)>(limit, CompareRankedFile);
        if (files is IReadOnlyList<string> list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var path = list[i];
                var rank = FileRank(path, query);
                if (rank >= 0)
                {
                    heap.Offer((path, rank));
                }
            }
        }
        else
        {
            foreach (var path in files)
            {
                var rank = FileRank(path, query);
                if (rank >= 0)
                {
                    heap.Offer((path, rank));
                }
            }
        }

        var count = heap.Count;
        if (count == 0)
        {
            return [];
        }

        var sorted = heap.ToSortedArray();
        var result = new string[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = sorted[i].Path;
        }

        return result;
    }

    /// <summary>Every directory that is an ancestor of at least one indexed path, '/'-separated and sorted.</summary>
    public static IReadOnlyList<string> DirectoriesOf(IEnumerable<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var path = file.Replace('\\', '/');
            var slash = path.IndexOf('/');
            while (slash > 0)
            {
                directories.Add(path[..slash]);
                slash = path.IndexOf('/', slash + 1);
            }
        }

        var result = new List<string>(directories);
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>
    /// Files and directories matching the file part of a <c>@</c> query, ranked like <see cref="FilterFiles"/> and capped
    /// at <paramref name="limit"/>. A candidate only satisfies a scope segment it carries as a directory (followed by
    /// <c>/</c>), so a scoped query lists the entries below the named directory, not the directory row itself.
    /// </summary>
    public static IReadOnlyList<(string Path, bool IsDirectory)> FilterMentionPaths(
        IReadOnlyList<string> files,
        IReadOnlyList<string> directories,
        string query,
        int limit = MaxFileResults)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(directories);
        if (limit <= 0)
        {
            return [];
        }

        query ??= string.Empty;
        if (query.Contains('\\'))
        {
            query = query.Replace('\\', '/');
        }

        var heap = new TopK<(string Path, bool IsDirectory, int Rank)>(limit, CompareRankedMentionPath);
        foreach (var path in files)
        {
            var rank = FileRank(path, query);
            if (rank >= 0)
            {
                heap.Offer((path, false, rank));
            }
        }

        foreach (var path in directories)
        {
            var rank = FileRank(path, query);
            if (rank >= 0)
            {
                heap.Offer((path, true, rank));
            }
        }

        var count = heap.Count;
        if (count == 0)
        {
            return [];
        }

        var sorted = heap.ToSortedArray();
        var result = new (string Path, bool IsDirectory)[count];
        for (var i = 0; i < count; i++)
        {
            result[i] = (sorted[i].Path, sorted[i].IsDirectory);
        }

        return result;
    }

    private static int CompareRankedMentionPath((string Path, bool IsDirectory, int Rank) a, (string Path, bool IsDirectory, int Rank) b)
    {
        var cmp = a.Rank.CompareTo(b.Rank);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.Path.Length.CompareTo(b.Path.Length);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.IsDirectory.CompareTo(b.IsDirectory);
        return cmp != 0 ? cmp : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Skills matching a <c>@</c> query by id or display name; id prefix matches first.</summary>
    public static IReadOnlyList<SlashEntry> FilterSkills(IEnumerable<SlashEntry> skills, string query)
    {
        ArgumentNullException.ThrowIfNull(skills);
        query ??= string.Empty;
        var ranked = new List<(SlashEntry Entry, int Rank)>();
        foreach (var entry in skills)
        {
            if (!entry.IsSkill)
            {
                continue;
            }

            var rank = SkillRank(entry, query);
            if (rank >= 0)
            {
                ranked.Add((entry, rank));
            }
        }

        if (ranked.Count == 0)
        {
            return [];
        }

        if (ranked.Count > 1)
        {
            ranked.Sort(static (a, b) =>
            {
                var cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : string.Compare(a.Entry.Name, b.Entry.Name, StringComparison.OrdinalIgnoreCase);
            });
        }

        var result = new SlashEntry[ranked.Count];
        for (var i = 0; i < ranked.Count; i++)
        {
            result[i] = ranked[i].Entry;
        }

        return result;
    }

    /// <summary>Agent kinds matching a <c>@</c> query by name; prefix matches first.</summary>
    public static IReadOnlyList<AgentDefinition> FilterAgents(IEnumerable<AgentDefinition> agents, string query)
    {
        ArgumentNullException.ThrowIfNull(agents);
        query ??= string.Empty;
        var ranked = new List<(AgentDefinition Agent, int Rank)>();
        foreach (var agent in agents)
        {
            var rank = Rank(agent.Name, query);
            if (rank >= 0)
            {
                ranked.Add((agent, rank));
            }
        }

        if (ranked.Count == 0)
        {
            return [];
        }

        if (ranked.Count > 1)
        {
            ranked.Sort(static (a, b) =>
            {
                var cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : string.Compare(a.Agent.Name, b.Agent.Name, StringComparison.OrdinalIgnoreCase);
            });
        }

        var result = new AgentDefinition[ranked.Count];
        for (var i = 0; i < ranked.Count; i++)
        {
            result[i] = ranked[i].Agent;
        }

        return result;
    }

    private static int SkillRank(SlashEntry entry, string query)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        if (entry.Id.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (entry.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (entry.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 3 : -1;
    }

    private static int CompareRankedFile((string Path, int Rank) a, (string Path, int Rank) b)
    {
        var cmp = a.Rank.CompareTo(b.Rank);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = a.Path.Length.CompareTo(b.Path.Length);
        return cmp != 0 ? cmp : string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Fixed-capacity max-heap keeping the best <c>capacity</c> items under <paramref name="compare"/> (smaller is better).</summary>
    internal struct TopK<T>(int capacity, Comparison<T> compare)
    {
        private T[]? items;
        private int count;

        public readonly int Count => count;

        public void Offer(T candidate)
        {
            if (capacity <= 0)
            {
                return;
            }

            if (items is null)
            {
                items = new T[Math.Min(capacity, 64)];
            }

            if (count < capacity)
            {
                if (count == items.Length)
                {
                    Array.Resize(ref items, Math.Min(capacity, items.Length * 2));
                }

                items[count] = candidate;
                SiftUp(count++);
                return;
            }

            if (compare(candidate, items[0]) < 0)
            {
                items[0] = candidate;
                SiftDown(0);
            }
        }

        public readonly T[] ToSortedArray()
        {
            if (count == 0 || items is null)
            {
                return [];
            }

            var result = new T[count];
            Array.Copy(items, result, count);
            if (count > 1)
            {
                Array.Sort(result, compare);
            }

            return result;
        }

        private readonly void SiftUp(int index)
        {
            var array = items!;
            var value = array[index];
            while (index > 0)
            {
                var parent = (index - 1) >> 1;
                if (compare(value, array[parent]) <= 0)
                {
                    break;
                }

                array[index] = array[parent];
                index = parent;
            }

            array[index] = value;
        }

        private readonly void SiftDown(int index)
        {
            var array = items!;
            var value = array[index];
            while (true)
            {
                var left = (index << 1) + 1;
                if (left >= count)
                {
                    break;
                }

                var worst = left;
                var right = left + 1;
                if (right < count && compare(array[right], array[left]) > 0)
                {
                    worst = right;
                }

                if (compare(array[worst], value) <= 0)
                {
                    break;
                }

                array[index] = array[worst];
                index = worst;
            }

            array[index] = value;
        }
    }

    /// <summary>
    /// Reads a draft that is a slash command: <c>/name</c> or <c>/name arguments</c>, whitespace after the name required.
    /// False for ordinary text, a bare slash, or a slash followed by whitespace.
    /// </summary>
    public static bool TryReadCommand(string? text, out string name, out string arguments)
    {
        name = string.Empty;
        arguments = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.AsSpan().Trim();
        if (trimmed.Length < 2 || trimmed[0] != '/')
        {
            return false;
        }

        var end = 1;
        while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end]))
        {
            end++;
        }

        if (end == 1)
        {
            return false;
        }

        name = trimmed[1..end].ToString();
        arguments = end < trimmed.Length ? trimmed[end..].Trim().ToString() : string.Empty;
        return true;
    }

    /// <summary>
    /// The draft with <paramref name="token"/> replaced by the trigger, <paramref name="value"/> and one space, plus the
    /// caret position after that space.
    /// </summary>
    public static (string Text, int Caret) Apply(string text, ComposerToken token, string value)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (token.Kind == ComposerTokenKind.None || token.Start < 0 || token.Start + token.Length > text.Length)
        {
            return (text, text.Length);
        }

        var trigger = token.Kind == ComposerTokenKind.Slash ? "/" : "@";
        var after = text[(token.Start + token.Length)..];
        if (after.Length > 0 && char.IsWhiteSpace(after[0]))
        {
            after = after[1..];
        }

        var inserted = trigger + value + " ";
        return (text[..token.Start] + inserted + after, token.Start + inserted.Length);
    }

    private static int Rank(string name, string query)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : -1;
    }

    private static int SlashRank(SlashEntry entry, string query)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        if (entry.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : -1;
    }

    private static int FileRank(string path, string query)
    {
        if (query.Length == 0)
        {
            return 0;
        }

        var scopeSlash = query.LastIndexOf('/');
        if (scopeSlash < 0)
        {
            return RankFrom(path, query);
        }

        var offset = DirectoryScopeOffset(path, query.AsSpan(0, scopeSlash));
        return offset < 0 ? -1 : RankFrom(path.AsSpan(offset), query.AsSpan(scopeSlash + 1));
    }

    /// <summary>
    /// The four-step ladder against <paramref name="remaining"/>: file-name prefix, file-name substring, path substring,
    /// then the query's characters in order in the path. An empty query matches everything.
    /// </summary>
    private static int RankFrom(ReadOnlySpan<char> remaining, ReadOnlySpan<char> query)
    {
        if (query.IsEmpty)
        {
            return 0;
        }

        var slash = remaining.LastIndexOf('/');
        var name = remaining[(slash + 1)..];
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (remaining.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return IsSubsequence(remaining, query) ? 3 : -1;
    }

    /// <summary>
    /// The offset just after the first run of <paramref name="path"/> directory segments equal to
    /// <paramref name="directory"/> segment for segment (case-insensitive, at any depth), or -1 when the path has no such
    /// run. The run ends at a <c>/</c>, so the entry's own name never satisfies it and the directory itself is outside the
    /// scope. An empty scope (<c>/name</c>, or only slashes) scopes nothing and yields 0.
    /// </summary>
    private static int DirectoryScopeOffset(ReadOnlySpan<char> path, ReadOnlySpan<char> directory)
    {
        var scope = directory;
        while (!scope.IsEmpty && scope[0] == '/')
        {
            scope = scope[1..];
        }

        if (scope.IsEmpty)
        {
            return 0;
        }

        for (var start = 0; start < path.Length;)
        {
            var matched = MatchScope(path[start..], scope);
            if (matched > 0)
            {
                return start + matched;
            }

            var slash = path[start..].IndexOf('/');
            if (slash < 0)
            {
                return -1;
            }

            start += slash + 1;
        }

        return -1;
    }

    /// <summary>
    /// How much of <paramref name="path"/>'s leading run of segments matches <paramref name="scope"/> (empty scope
    /// segments ignored), including the <c>/</c> after each, or 0 when the run does not match or is not made of
    /// directories (a segment without a following <c>/</c> is the entry's own name).
    /// </summary>
    private static int MatchScope(ReadOnlySpan<char> path, ReadOnlySpan<char> scope)
    {
        var read = 0;
        var query = scope;
        while (TryReadSegment(ref query, out var expected))
        {
            var slash = path[read..].IndexOf('/');
            if (slash < 0 || !path.Slice(read, slash).Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            read += slash + 1;
        }

        return read;

        static bool TryReadSegment(ref ReadOnlySpan<char> text, out ReadOnlySpan<char> segment)
        {
            while (!text.IsEmpty && text[0] == '/')
            {
                text = text[1..];
            }

            if (text.IsEmpty)
            {
                segment = default;
                return false;
            }

            var slash = text.IndexOf('/');
            segment = slash < 0 ? text : text[..slash];
            text = slash < 0 ? default : text[(slash + 1)..];
            return true;
        }
    }

    /// <summary>
    /// Whether the query's characters appear in the path in order (case-insensitive), the weakest match the pickers accept.
    /// Shared with the palette's own ranking so "fuzzy" means the same thing in both places.
    /// </summary>
    internal static bool IsSubsequence(ReadOnlySpan<char> path, ReadOnlySpan<char> query)
    {
        var at = 0;
        foreach (var ch in path)
        {
            if (at < query.Length && char.ToLowerInvariant(ch) == char.ToLowerInvariant(query[at]))
            {
                at++;
            }
        }

        return at == query.Length;
    }
}

/// <summary>
/// Skills the composer's slash picker offers: every <c>SKILL.md</c> one level under each root
/// <see cref="SkillSources.Resolve"/> lists, plus the <c>SKILL.md</c> of a folder the user added. The name comes from the
/// front matter's <c>name:</c> (else the folder name), the description from <c>description:</c>, and the tools the skill
/// declares from <c>allowed-tools</c>. Each entry carries the <see cref="SkillScope"/> of the folder it was found in, and
/// the first root that holds a skill's folder name keeps it — so the scope of a shadowed skill is the scope of the copy
/// that wins, exactly like the prompts layering, while two skills whose folders differ but whose display names match are
/// two skills and both load.
/// <para>The roots are the workspace's <c>.forge/skills</c>, the folders the user added, then the user directory's
/// <c>skills</c>, then the version directory <c>BuiltInSkills.Materialize</c> returned. The first three are the project's
/// and the user's; a repository's <c>.github/skills</c> is not a source at all: those files serve other agents and are
/// read by path where a project's rules name them.</para>
/// </summary>
internal static class SkillCatalog
{
    /// <summary>
    /// Every discoverable skill, in the order the picker lays them out (the root order of
    /// <paramref name="roots"/>). The first root that holds a skill's folder name keeps it; every later copy of that folder
    /// goes into <see cref="SkillDiscovery.Shadowed"/> with the file it was read from.
    /// </summary>
    public static SkillDiscovery Discover(IReadOnlyList<SkillRoot> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var found = new List<SlashEntry>();
        var shadowed = new List<ShadowedSkill>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            string[] folders;
            try
            {
                if (!Directory.Exists(root.Path))
                {
                    continue;
                }

                folders = root.IsSkillFolder ? [root.Path] : Directory.GetDirectories(root.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (!root.IsSkillFolder)
            {
                Array.Sort(folders, StringComparer.OrdinalIgnoreCase);
            }

            foreach (var folder in folders)
            {
                var file = Path.Combine(folder, SkillSources.SkillFileName);
                string text;
                try
                {
                    if (!File.Exists(file))
                    {
                        continue;
                    }

                    text = File.ReadAllText(file);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                var (name, description, isWorkflow, allowedTools) = ParseAll(text);
                var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
                name = string.IsNullOrWhiteSpace(name) ? id : name;
                if (!ids.Add(id))
                {
                    // A later copy of a folder that is already taken never loads; the card names its real file instead. Two
                    // skills that merely display the same name are different skills and both load.
                    shadowed.Add(new ShadowedSkill(name, file, Winner(found, id)));
                    continue;
                }

                found.Add(new SlashEntry(
                    name,
                    description ?? string.Empty,
                    IsSkill: true,
                    file,
                    root.Scope,
                    IsWorkflow: isWorkflow,
                    AllowedTools: allowedTools));
            }
        }

        return new SkillDiscovery(found, shadowed);
    }

    private static string Winner(List<SlashEntry> found, string id)
    {
        foreach (var entry in found)
        {
            if (string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Path;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Whether the leading <c>---</c> block carries <c>workflow: true</c>: the skill is a workflow the composer's
    /// orchestration picker may offer, wherever the skill lives. Absent or any other value means it is not.
    /// </summary>
    internal static bool HasWorkflowFlag(string text) => ParseAll(text).IsWorkflow;

    /// <summary>The <c>name</c> and <c>description</c> of a leading <c>---</c> block; folded (<c>&gt;</c>, <c>|</c>) values are joined.</summary>
    internal static (string? Name, string? Description) ParseFrontMatter(string text)
    {
        var parsed = ParseAll(text);
        return (parsed.Name, parsed.Description);
    }

    /// <summary>
    /// The tools a leading <c>---</c> block declares in <c>allowed-tools</c>, the skill standard's space-separated list of
    /// pre-authorized tools (<c>allowed-tools: Bash(git:*) Bash(gh:*) Read</c>): split on whitespace, in declaration order. A
    /// folded (<c>&gt;</c>, <c>|</c>) value is joined first and a quote around the whole value is dropped, like the other keys.
    /// No block, no key or a blank value is an empty list, which is what "declares nothing" looks like.
    /// </summary>
    internal static IReadOnlyList<string> ParseAllowedTools(string text) => ParseAll(text).AllowedTools;

    private static (string? Name, string? Description, bool IsWorkflow, IReadOnlyList<string> AllowedTools) ParseAll(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return (null, null, false, []);
        }

        var span = text.AsSpan();
        if (!TryNextLine(ref span, out var first) || !first.Trim().SequenceEqual("---"))
        {
            return (null, null, false, []);
        }

        string? name = null;
        string? description = null;
        var isWorkflow = false;
        IReadOnlyList<string> allowedTools = [];
        while (TryNextLine(ref span, out var line))
        {
            if (line.Trim().SequenceEqual("---"))
            {
                break;
            }

            if (line.IsEmpty || char.IsWhiteSpace(line[0]))
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var valueSpan = line[(colon + 1)..].Trim();
            var wantName = key.Equals("name", StringComparison.OrdinalIgnoreCase);
            var wantDescription = !wantName && key.Equals("description", StringComparison.OrdinalIgnoreCase);
            var wantWorkflow = !wantName && !wantDescription && key.Equals("workflow", StringComparison.OrdinalIgnoreCase);
            var wantTools = !wantName && !wantDescription && !wantWorkflow && key.Equals("allowed-tools", StringComparison.OrdinalIgnoreCase);
            if (!wantName && !wantDescription && !wantWorkflow && !wantTools)
            {
                continue;
            }

            var isFolded = valueSpan is ">" or ">-" or "|" or "|-" or ">+" or "|+";
            if (isFolded || (valueSpan.IsEmpty && (wantName || wantDescription)))
            {
                var builder = new System.Text.StringBuilder();
                var saved = span;
                while (TryNextLine(ref span, out var next))
                {
                    var nextTrim = next.Trim();
                    if (nextTrim.SequenceEqual("---") || (!next.IsEmpty && !char.IsWhiteSpace(next[0])))
                    {
                        span = saved;
                        break;
                    }

                    saved = span;
                    if (!nextTrim.IsEmpty)
                    {
                        if (builder.Length > 0)
                        {
                            builder.Append(' ');
                        }

                        builder.Append(nextTrim);
                    }
                }

                valueSpan = builder.ToString().AsSpan();
            }

            valueSpan = UnquoteSpan(valueSpan);
            if (wantName)
            {
                name = valueSpan.ToString();
            }
            else if (wantDescription)
            {
                description = valueSpan.ToString();
            }
            else if (wantWorkflow)
            {
                isWorkflow = valueSpan.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                allowedTools = SplitTools(valueSpan);
            }
        }

        return (name, description, isWorkflow, allowedTools);
    }

    private static bool TryNextLine(ref ReadOnlySpan<char> remaining, out ReadOnlySpan<char> line)
    {
        if (remaining.IsEmpty)
        {
            line = default;
            return false;
        }

        var lf = remaining.IndexOf('\n');
        if (lf < 0)
        {
            line = remaining.TrimEnd('\r');
            remaining = default;
            return true;
        }

        line = remaining[..lf].TrimEnd('\r');
        remaining = remaining[(lf + 1)..];
        return true;
    }

    private static string[] SplitTools(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty)
        {
            return [];
        }

        var result = new List<string>();
        var i = 0;
        while (i < value.Length)
        {
            while (i < value.Length && char.IsWhiteSpace(value[i]))
            {
                i++;
            }

            var start = i;
            while (i < value.Length && !char.IsWhiteSpace(value[i]))
            {
                i++;
            }

            if (i > start)
            {
                result.Add(value[start..i].ToString());
            }
        }

        return result.Count == 0 ? [] : result.ToArray();
    }

    private static ReadOnlySpan<char> UnquoteSpan(ReadOnlySpan<char> value) =>
        value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')
            ? value[1..^1]
            : value;
}
