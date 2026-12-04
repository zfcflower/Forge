using Forge.IO;
namespace Forge.Workspace;

public enum SpecEdgeKind { Parent, DependsOn, References, Implements, Covers }

/// <summary>Identity of one indexed spec; <see cref="Path"/> is workspace-relative with forward slashes.</summary>
public sealed record SpecNodeSummary(string Id, string Type, string? Title, string Path);

/// <summary>A declared link; <see cref="Target"/> is null when the target id is not in the index.</summary>
public sealed record SpecLink(SpecEdgeKind Kind, string TargetId, SpecNodeSummary? Target);

/// <summary>One spec as a query returns it; <see cref="Body"/> is the Markdown after the frontmatter block.</summary>
public sealed record SpecNodeView(
    SpecNodeSummary Node,
    SpecFrontmatter Frontmatter,
    IReadOnlyList<SpecLink> ForwardLinks,
    IReadOnlyList<SpecLink> ReverseLinks,
    string Body)
{
    /// <summary>Ids this spec declares but that do not exist, kept so callers can report them without re-validating.</summary>
    public IReadOnlyList<string> DanglingTargets => ForwardLinks.Where(static link => link.Target is null).Select(static link => link.TargetId).ToArray();

    public bool HasDanglingTargets => ForwardLinks.Any(static link => link.Target is null);
}

public enum SpecIssueCode
{
    DuplicateId,
    DanglingParent,
    DanglingLink,
    ParentCycle,

    /// <summary>A module or submodule spec has no <c>## Rules</c> section, so <c>spec_get</c> hands out nothing.</summary>
    MissingRules,

    /// <summary><c>## Rules</c> is not the first level-2 section of a module or submodule spec.</summary>
    RulesNotFirst,

    /// <summary>A line under <c>## Rules</c> is not <c>- **R&lt;n&gt;** …</c>.</summary>
    MalformedRuleLine,

    /// <summary>Two rules carry the same number, so <c>/R&lt;n&gt;</c> cannot name one of them.</summary>
    DuplicateRuleNumber,

    /// <summary>The <c>## Rules</c> section is longer than the budget <c>spec_get</c> hands out.</summary>
    RulesTooLong,
}

public sealed record SpecIssue(SpecIssueCode Code, string Message, string? SpecId, string? Path);

public sealed record SpecValidationResult(IReadOnlyList<SpecIssue> Issues)
{
    public bool IsValid => Issues.Count == 0;
}

public enum SpecGraphDirection { Subtree, Ancestors, Neighbors }

public sealed record SpecGraphNode(SpecNodeSummary Node, int Depth);

/// <summary>
/// One traversed link, recorded in the direction it is declared (<see cref="FromId"/> declares
/// <see cref="Kind"/> towards <see cref="ToId"/>); <see cref="IsReverse"/> marks links the traversal walked
/// backwards, such as the children of a parent.
/// </summary>
public sealed record SpecGraphEdgeLink(string FromId, SpecEdgeKind Kind, string ToId, bool IsReverse);

public sealed record SpecGraphSlice(
    string RootId,
    SpecGraphDirection Direction,
    int Depth,
    IReadOnlyList<SpecGraphNode> Nodes,
    IReadOnlyList<SpecGraphEdgeLink> Edges);

public sealed record SpecRefreshResult(int FilesScanned, int SpecsIndexed, int Added, int Updated, int Removed);

public sealed record SpecGraphOptions
{
    /// <summary>
    /// What the scan skips, or <see langword="null"/> for the product's one rule: the workspace's own <c>.gitignore</c> plus
    /// <see cref="Forge.IO.Tools.ToolOptions.IgnoredDirectories"/>, i.e. the same <see cref="Forge.IO.SearchFilter"/> the file
    /// and search tools walk with. A caller that needs something else passes its own filter; nothing keeps a second list.
    /// </summary>
    public IPathFilter? PathFilter { get; init; }

    public string Extension { get; init; } = ".md";

    /// <summary>Files above this size are not read; specs are small documents.</summary>
    public int MaxFileBytes { get; init; } = 2 * 1024 * 1024;
}
