using Forge.App.Skills;
using ZLinq;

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
        var query = text.Substring(start + 1, caret - start - 1);
        return trigger switch
        {
            '/' when !query.Contains('/', StringComparison.Ordinal) => new ComposerToken(ComposerTokenKind.Slash, start, query),
            '@' when !query.Contains('@', StringComparison.Ordinal) => new ComposerToken(ComposerTokenKind.Mention, start, query),
            _ => ComposerToken.None,
        };
    }

    /// <summary>Entries whose name contains the query (case-insensitive); name-prefix matches first, then commands before skills, then by name.</summary>
    public static IReadOnlyList<SlashEntry> FilterSlash(IEnumerable<SlashEntry> entries, string query)
    {
        ArgumentNullException.ThrowIfNull(entries);
        query ??= string.Empty;
        // Runs on every keystroke after the slash: ZLinq keeps the pipeline and its sort buffers pooled.
        return entries
            .AsValueEnumerable()
            .Select(entry => (Entry: entry, Rank: SlashRank(entry, query)))
            .Where(pair => pair.Rank >= 0)
            .OrderBy(pair => pair.Rank)
            .ThenBy(pair => pair.Entry.IsSkill)
            .ThenBy(pair => pair.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Entry)
            .ToList();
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
        return targets
            .AsValueEnumerable()
            .Select(target => (Target: target, Rank: Rank(target.Name, query)))
            .Where(pair => pair.Rank >= 0)
            .OrderBy(pair => pair.Rank)
            .ThenBy(pair => pair.Target.Name, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Target)
            .ToList();
    }

    /// <summary>
    /// Up to <paramref name="limit"/> files matching the query: file-name prefix, then file-name substring, then path
    /// substring, then the query's characters in order anywhere in the path (fuzzy). Shorter paths win ties.
    /// </summary>
    public static IReadOnlyList<string> FilterFiles(IEnumerable<string> files, string query, int limit = MaxFileResults)
    {
        ArgumentNullException.ThrowIfNull(files);
        query = (query ?? string.Empty).Replace('\\', '/');
        // Runs on every keystroke over every workspace file: ZLinq keeps the pipeline and its sort buffers pooled.
        return files
            .AsValueEnumerable()
            .Select(path => (Path: path, Rank: FileRank(path, query)))
            .Where(pair => pair.Rank >= 0)
            .OrderBy(pair => pair.Rank)
            .ThenBy(pair => pair.Path.Length)
            .ThenBy(pair => pair.Path, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, limit))
            .Select(pair => pair.Path)
            .ToList();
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

    /// <summary>The draft with <paramref name="token"/> removed (an inline action such as switching the agent takes no text).</summary>
    public static (string Text, int Caret) RemoveToken(string text, ComposerToken token)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (token.Kind == ComposerTokenKind.None || token.Start < 0 || token.Start + token.Length > text.Length)
        {
            return (text, text.Length);
        }

        var after = text[(token.Start + token.Length)..];
        if (after.Length > 0 && char.IsWhiteSpace(after[0]))
        {
            after = after[1..];
        }

        return (text[..token.Start] + after, token.Start);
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

        var slash = path.LastIndexOf('/');
        var name = path.AsSpan(slash + 1);
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (path.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        return IsSubsequence(path, query) ? 3 : -1;
    }

    /// <summary>
    /// Whether the query's characters appear in the path in order (case-insensitive), the weakest match the pickers accept.
    /// Shared with the palette's own ranking so "fuzzy" means the same thing in both places.
    /// </summary>
    internal static bool IsSubsequence(string path, string query)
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
/// the first root that names a skill keeps it — so the scope of a shadowed skill is the scope of the copy that wins,
/// exactly like the prompts layering.
/// <para>The roots are the workspace's <c>.forge/skills</c>, the folders the user added, then the user directory's
/// <c>skills</c>, then the version directory <c>BuiltInSkills.Materialize</c> returned. The first three are the project's
/// and the user's; a repository's <c>.github/skills</c> is not a source at all: those files serve other agents and are
/// read by path where a project's rules name them.</para>
/// </summary>
internal static class SkillCatalog
{
    /// <summary>
    /// Every discoverable skill, in the order the picker lays them out (the root order of
    /// <paramref name="roots"/>). The first root that names a skill keeps it; every later copy goes into
    /// <see cref="SkillDiscovery.Shadowed"/> with the file it was read from.
    /// </summary>
    public static SkillDiscovery Discover(IReadOnlyList<SkillRoot> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var found = new List<SlashEntry>();
        var shadowed = new List<ShadowedSkill>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

                var (name, description) = ParseFrontMatter(text);
                name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(folder) : name;
                if (!names.Add(name))
                {
                    // A later copy of a name that is already taken never loads; the card names its real file instead.
                    shadowed.Add(new ShadowedSkill(name, file, Winner(found, name)));
                    continue;
                }

                found.Add(new SlashEntry(
                    name,
                    description ?? string.Empty,
                    IsSkill: true,
                    file,
                    root.Scope,
                    IsWorkflow: HasWorkflowFlag(text),
                    AllowedTools: ParseAllowedTools(text)));
            }
        }

        return new SkillDiscovery(found, shadowed);
    }

    private static string Winner(List<SlashEntry> found, string name)
    {
        foreach (var entry in found)
        {
            if (string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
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
    internal static bool HasWorkflowFlag(string text)
    {
        var lines = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return false;
        }

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim() == "---")
            {
                break;
            }

            var colon = line.Length > 0 && !char.IsWhiteSpace(line[0]) ? line.IndexOf(':', StringComparison.Ordinal) : -1;
            if (colon > 0 && string.Equals(line[..colon].Trim(), "workflow", StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(Unquote(line[(colon + 1)..].Trim()), "true", StringComparison.OrdinalIgnoreCase);
            }
        }

        return false;
    }

    /// <summary>The <c>name</c> and <c>description</c> of a leading <c>---</c> block; folded (<c>&gt;</c>, <c>|</c>) values are joined.</summary>
    internal static (string? Name, string? Description) ParseFrontMatter(string text)
    {
        var lines = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return (null, null);
        }

        string? name = null;
        string? description = null;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim() == "---")
            {
                break;
            }

            if (line.Length == 0 || char.IsWhiteSpace(line[0]))
            {
                continue;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value is ">" or ">-" or "|" or "|-" or ">+" or "|+" || value.Length == 0)
            {
                var parts = new List<string>();
                while (i + 1 < lines.Length && lines[i + 1].Trim() != "---" &&
                       (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                {
                    i++;
                    if (lines[i].Trim().Length > 0)
                    {
                        parts.Add(lines[i].Trim());
                    }
                }

                value = string.Join(' ', parts);
            }

            value = Unquote(value);
            if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase))
            {
                name = value;
            }
            else if (string.Equals(key, "description", StringComparison.OrdinalIgnoreCase))
            {
                description = value;
            }
        }

        return (name, description);
    }

    /// <summary>
    /// The tools a leading <c>---</c> block declares in <c>allowed-tools</c>, the skill standard's space-separated list of
    /// pre-authorized tools (<c>allowed-tools: Bash(git:*) Bash(gh:*) Read</c>): split on whitespace, in declaration order. A
    /// folded (<c>&gt;</c>, <c>|</c>) value is joined first and a quote around the whole value is dropped, like the other keys.
    /// No block, no key or a blank value is an empty list, which is what "declares nothing" looks like.
    /// </summary>
    internal static IReadOnlyList<string> ParseAllowedTools(string text)
    {
        var lines = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return [];
        }

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Trim() == "---")
            {
                break;
            }

            var colon = line.Length > 0 && !char.IsWhiteSpace(line[0]) ? line.IndexOf(':', StringComparison.Ordinal) : -1;
            if (colon <= 0 || !string.Equals(line[..colon].Trim(), "allowed-tools", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line[(colon + 1)..].Trim();
            if (value is ">" or ">-" or "|" or "|-" or ">+" or "|+")
            {
                var parts = new List<string>();
                while (i + 1 < lines.Length && lines[i + 1].Trim() != "---" &&
                       (lines[i + 1].Length == 0 || char.IsWhiteSpace(lines[i + 1][0])))
                {
                    i++;
                    parts.Add(lines[i].Trim());
                }

                value = string.Join(' ', parts);
            }

            return SplitTools(Unquote(value));
        }

        return [];
    }

    private static string[] SplitTools(string value) =>
        value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')
            ? value[1..^1]
            : value;
}
