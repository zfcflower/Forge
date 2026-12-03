using Forge.App.Services;

namespace Forge.App.Skills;

/// <summary>
/// One folder a skill is read from: the directory whose subdirectories are skills (the workspace's, the user's and the
/// product's) or, for a folder the user added, the skill directory itself.
/// </summary>
internal sealed record SkillRoot(string Path, SkillScope Scope, bool IsSkillFolder);

/// <summary>
/// One folder the user added, as the settings page needs it: the form it is stored in (<c>skillImports</c>), the absolute
/// path it resolves to in the current workspace, and whether a <c>SKILL.md</c> is there. A relative entry that does not
/// resolve is not a problem to report: it belongs to the workspace it was added in and simply does not exist here. An
/// absolute one that is gone is reported.
/// </summary>
internal sealed record SkillImport(string Entry, string Path, bool IsRelative, bool Exists)
{
    /// <summary>An absolute import that no longer points at a skill: the card says the path is missing.</summary>
    public bool IsMissing => !Exists && !IsRelative;

    /// <summary>A relative import outside this workspace: the card leaves it out entirely.</summary>
    public bool IsUnavailable => !Exists && IsRelative;
}

/// <summary>
/// The skill sources, in priority order, and the path form an added folder is stored in.
/// <para>Four sources, highest first: the workspace's <c>.forge/skills</c>, the folders the user added one by one, the user
/// directory's <c>~/.forge/skills</c>, and the skills FORGE ships (materialized under
/// <c>&lt;UserData&gt;/builtin-skills/&lt;version&gt;</c>). The first source that names a skill keeps it; a folder the user
/// added is one skill directory, never a folder of skills, so files created beside it can never slip into a prompt. A
/// repository's <c>.github/skills</c> is not a source at all.</para>
/// </summary>
internal static class SkillSources
{
    public const string SkillFileName = "SKILL.md";

    /// <summary>
    /// The roots in priority order. <paramref name="productDirectory"/> is the materialized version directory itself (its
    /// subdirectories are the skills), not the folder above it. Absolute imports are listed even when the folder is gone, so
    /// the settings page can say so; discovery skips it like any other missing folder.
    /// </summary>
    public static IReadOnlyList<SkillRoot> Resolve(
        string? workspace,
        string? userDirectory,
        string? productDirectory,
        IReadOnlyList<string>? imports)
    {
        var roots = new List<SkillRoot>(4 + (imports?.Count ?? 0));
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            roots.Add(new SkillRoot(Path.Combine(workspace, ".forge", "skills"), SkillScope.Project, IsSkillFolder: false));
        }

        foreach (var import in Imports(imports, workspace))
        {
            if (!import.IsUnavailable)
            {
                roots.Add(new SkillRoot(import.Path, SkillScope.Imported, IsSkillFolder: true));
            }
        }

        if (!string.IsNullOrWhiteSpace(userDirectory))
        {
            roots.Add(new SkillRoot(Path.Combine(userDirectory, "skills"), SkillScope.Global, IsSkillFolder: false));
        }

        if (!string.IsNullOrWhiteSpace(productDirectory))
        {
            roots.Add(new SkillRoot(productDirectory, SkillScope.BuiltIn, IsSkillFolder: false));
        }

        return roots;
    }

    /// <summary>Every entry of <c>skillImports</c> in stored order, resolved against the current workspace.</summary>
    public static IReadOnlyList<SkillImport> Imports(IReadOnlyList<string>? entries, string? workspace)
    {
        var imports = new List<SkillImport>(entries?.Count ?? 0);
        foreach (var entry in entries ?? [])
        {
            var text = entry?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                continue;
            }

            var relative = !Path.IsPathRooted(text);
            var full = ResolveImport(text, workspace);
            if (full is null)
            {
                // A relative entry without a workspace cannot be resolved at all; treat it as absent from this one.
                imports.Add(new SkillImport(text, text, IsRelative: true, Exists: false));
                continue;
            }

            var exists = false;
            try
            {
                exists = File.Exists(Path.Combine(full, SkillFileName));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                exists = false;
            }

            imports.Add(new SkillImport(text, full, relative, exists));
        }

        return imports;
    }

    /// <summary>The absolute path of one import entry, or null when a relative entry has no workspace to resolve against.</summary>
    public static string? ResolveImport(string entry, string? workspace)
    {
        var text = entry?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return null;
        }

        try
        {
            if (Path.IsPathRooted(text))
            {
                return Path.GetFullPath(text);
            }

            return string.IsNullOrWhiteSpace(workspace) ? null : Path.GetFullPath(Path.Combine(workspace, text));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// The form one folder is stored in: relative to the workspace when it lies inside it (so the entry follows a worktree
    /// and a branch), the absolute path otherwise. Slashes are forward in both, so the file reads the same on every OS.
    /// </summary>
    public static string StorePath(string directory, string? workspace)
    {
        var full = Path.GetFullPath(directory);
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(workspace), full);
            if (relative.Length > 0 && !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative))
            {
                return relative.Replace('\\', '/');
            }
        }

        return full.Replace('\\', '/');
    }
}
