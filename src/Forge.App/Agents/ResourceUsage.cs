using Forge.Abstractions;
using Forge.App.Services;
using Forge.Core.Agents;
using Forge.IO;

namespace Forge.App.Agents;

/// <summary>How much of the session's context something takes: its length in characters and the estimated tokens.</summary>
internal readonly record struct UsageSize(int Chars, int Tokens)
{
    private static readonly ApproximateTokenCounter Counter = new();

    /// <summary>The size of one text, counted with the same estimate the compaction budget uses.</summary>
    public static UsageSize Of(string text) => new(text.Length, Counter.Count(text));

    public static UsageSize operator +(UsageSize left, UsageSize right) => new(left.Chars + right.Chars, left.Tokens + right.Tokens);
}

/// <summary>One tool the session registered, sized as the model is sent its definition. <paramref name="InScripts"/>: the
/// model reaches it only inside <c>run_code</c>, so its definition is not in context (its size is zero) - it is listed so the
/// window still shows what the session holds.</summary>
internal sealed record ToolUsageEntry(string Name, UsageSize Size, bool InScripts = false);

/// <summary>The built-in and plugin tools of one group (<see cref="ToolGroups"/>) as the model is sent their definitions.</summary>
internal sealed record ToolUsageRow(string Group, IReadOnlyList<ToolUsageEntry> Entries, UsageSize Size)
{
    /// <summary>How many tools the group holds: its summary column, derived from the entries so the two cannot disagree.</summary>
    public int Count => Entries.Count;
}

/// <summary>The tools one MCP server contributes to the request.</summary>
internal sealed record McpUsageRow(string Server, int Tools, UsageSize Size);

/// <summary>Which snapshot source a <see cref="PromptUsageRow"/> comes from.</summary>
internal enum PromptUsageKind
{
    /// <summary>The system prompt slot (the built-in text or the user's override).</summary>
    System,

    /// <summary>The user-level <c>AGENTS.md</c>.</summary>
    UserAgents,

    /// <summary>The workspace's <c>AGENTS.md</c>.</summary>
    WorkspaceAgents,

    /// <summary>The routing rule and the skill index the root agent is given.</summary>
    Skills,

    /// <summary>What the chat can draw (diagrams, images, file links).</summary>
    Rendering,
}

/// <summary>A prompt source's file: what the editor opens, and how the window spells it (relative, <c>~/…</c> or absolute).</summary>
internal sealed record PromptFile(string Path, string DisplayPath);

/// <summary>Which part of a prompt source a <see cref="PromptPartUsage"/> is.</summary>
internal enum PromptPartKind
{
    /// <summary>The fixed framework and routing text around the skill index; it has no file of its own.</summary>
    Framework,

    /// <summary>One skill's index line, and its <c>SKILL.md</c> unless the skill ships with the app.</summary>
    Skill,
}

/// <summary>One named part of a prompt source: a skill's index entry, or the framework text around it.</summary>
internal sealed record PromptPartUsage(PromptPartKind Kind, string Name, UsageSize Size, PromptFile? File);

/// <summary>One prompt source in context; the skill index expands into <see cref="Parts"/>.</summary>
internal sealed record PromptUsageRow(
    PromptUsageKind Kind,
    UsageSize Size,
    PromptFile? File = null,
    IReadOnlyList<PromptPartUsage>? Parts = null);

/// <summary>What a session's tools, MCP servers and prompt sources cost in context, taken from the host's own snapshot.</summary>
internal sealed record ResourceUsage(
    IReadOnlyList<ToolUsageRow> Tools,
    IReadOnlyList<McpUsageRow> McpServers,
    IReadOnlyList<PromptUsageRow> Prompts)
{
    public static ResourceUsage Empty { get; } = new([], [], []);
}

/// <summary>
/// The roots the prompt snapshot was read from: the files of the two <c>AGENTS.md</c> layers and of the system slot's
/// override (when one exists), plus the directories that turn a skill's or a prompt's absolute path into what the window
/// shows. Empty for a runtime without a host.
/// </summary>
internal sealed record PromptSourceFiles(
    string? System,
    string? UserAgents,
    string? WorkspaceAgents,
    string? WorkspaceDirectory,
    string? UserHome)
{
    public static PromptSourceFiles Empty { get; } = new(null, null, null, null, null);
}

/// <summary>Pure sizing of what a built host holds; the session only supplies the inputs.</summary>
internal static class ResourceUsageBuilder
{
    /// <summary>
    /// Sizes every tool the host registered. <paramref name="descriptors"/> says where each one belongs (a built-in group, a
    /// plugin, or an MCP server); a registered tool with no descriptor is not counted, because nothing says what it is.
    /// MCP tools are returned apart so the server table owns them and the group table never counts them twice.
    /// </summary>
    public static (IReadOnlyList<ToolUsageRow> Groups, IReadOnlyList<McpUsageRow> Servers) Tools(
        IReadOnlyList<ToolDescriptor> descriptors,
        IEnumerable<ITool> registered,
        IReadOnlySet<string>? scriptOnly = null)
    {
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(registered);
        var byName = new Dictionary<string, ToolDescriptor>(descriptors.Count, StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            byName[descriptor.Name] = descriptor;
        }

        var groups = new Dictionary<string, List<ToolUsageEntry>>(StringComparer.Ordinal);
        var servers = new Dictionary<string, (int Tools, UsageSize Size)>(StringComparer.Ordinal);
        foreach (var tool in registered)
        {
            var definition = tool.Definition;
            if (!byName.TryGetValue(definition.Name, out var descriptor))
            {
                continue;
            }

            // A tool reached only through run_code costs no context: its definition is never sent.
            var inScripts = scriptOnly?.Contains(definition.Name) == true;
            var size = inScripts
                ? default
                : UsageSize.Of(string.Concat(definition.Name, definition.Description, definition.InputSchemaJson));
            if (descriptor.Origin == ToolOrigin.Mcp)
            {
                var server = descriptor.Source ?? descriptor.Group;
                servers.TryGetValue(server, out var current);
                servers[server] = (current.Tools + 1, current.Size + size);
                continue;
            }

            var group = descriptor.Origin == ToolOrigin.Extension ? ToolGroups.Extensions : descriptor.Group;
            if (!groups.TryGetValue(group, out var entries))
            {
                entries = [];
                groups[group] = entries;
            }

            entries.Add(new ToolUsageEntry(definition.Name, size, inScripts));
        }

        return ([.. groups.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => Group(pair.Key, pair.Value))],
            [.. servers.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new McpUsageRow(pair.Key, pair.Value.Tools, pair.Value.Size))]);
    }

    /// <summary>
    /// The prompt sources the host's snapshot holds; empty ones are left out, and the skill index expands into its
    /// framework text plus one part per skill so the row and its breakdown are one sum.
    /// </summary>
    public static IReadOnlyList<PromptUsageRow> Prompts(
        PromptLayers? layers,
        OrchestrationBreakdown? orchestration,
        string chatRendering,
        PromptSourceFiles files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var rows = new List<PromptUsageRow>(5);
        Add(rows, PromptUsageKind.System, layers?.System, ShowFile(files.System, files));
        Add(rows, PromptUsageKind.UserAgents, layers?.GlobalAgent, ShowFile(files.UserAgents, files));
        Add(rows, PromptUsageKind.WorkspaceAgents, layers?.ProjectAgent, ShowFile(files.WorkspaceAgents, files));
        AddSkills(rows, orchestration, files);
        Add(rows, PromptUsageKind.Rendering, chatRendering, null);
        return rows;
    }

    private static void Add(List<PromptUsageRow> rows, PromptUsageKind kind, string? text, PromptFile? file)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            rows.Add(new PromptUsageRow(kind, UsageSize.Of(text), file));
        }
    }

    private static void AddSkills(List<PromptUsageRow> rows, OrchestrationBreakdown? orchestration, PromptSourceFiles files)
    {
        if (orchestration is null || orchestration.Skills.Count == 0)
        {
            return;
        }

        var framework = UsageSize.Of(orchestration.Lead + orchestration.Tail);
        var parts = new List<PromptPartUsage>(orchestration.Skills.Count + 1)
        {
            new(PromptPartKind.Framework, string.Empty, framework, null),
        };
        var total = framework;
        foreach (var skill in orchestration.Skills)
        {
            var size = UsageSize.Of(skill.IndexText);
            parts.Add(new PromptPartUsage(PromptPartKind.Skill, skill.Name, size, SkillFile(skill, files)));
            total += size;
        }

        rows.Add(new PromptUsageRow(PromptUsageKind.Skills, total, null, parts));
    }

    /// <summary>
    /// A skill's file: the user's own copies (<c>.github/skills</c>, <c>.forge/skills</c>, <c>~/.forge/skills</c>) are
    /// editable and get one; the product's materialized copy is replaced on upgrade and does not.
    /// </summary>
    private static PromptFile? SkillFile(OrchestrationSkillLine skill, PromptSourceFiles files) =>
        skill.Scope == SkillScope.Product ? null : ShowFile(skill.Path, files);

    /// <summary>Workspace-relative inside the workspace, <c>~/…</c> inside the home directory, otherwise the path as it is.</summary>
    private static PromptFile? ShowFile(string? path, PromptSourceFiles files)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (files.WorkspaceDirectory is { Length: > 0 } workspace && WorkspacePath.IsUnder(path, workspace))
        {
            return new PromptFile(path, WorkspacePath.RelativeTo(workspace, path));
        }

        if (files.UserHome is { Length: > 0 } home && WorkspacePath.IsUnder(path, home))
        {
            return new PromptFile(path, "~/" + WorkspacePath.RelativeTo(home, path));
        }

        return new PromptFile(path, path.Replace('\\', '/'));
    }

    private static ToolUsageRow Group(string group, List<ToolUsageEntry> entries)
    {
        entries.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        var size = default(UsageSize);
        foreach (var entry in entries)
        {
            size += entry.Size;
        }

        return new ToolUsageRow(group, entries, size);
    }
}
