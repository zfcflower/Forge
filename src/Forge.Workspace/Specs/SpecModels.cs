using Forge.IO;
namespace Forge.Workspace;

public enum SpecEdgeKind { Parent, DependsOn, References, Implements, Covers }

/// <summary>
/// A spec's lifecycle: only <see cref="Active"/> is in force. A missing <c>status</c> field counts as
/// <see cref="Draft"/>; a value outside the three counts as <see cref="Active"/>.
/// </summary>
public enum SpecStatus { Draft, Active, Deprecated }

public static class SpecStatuses
{
    public static SpecStatus Parse(string? value) => string.IsNullOrWhiteSpace(value)
        ? SpecStatus.Draft
        : value.Trim().ToLowerInvariant() switch
        {
            "draft" => SpecStatus.Draft,
            "deprecated" => SpecStatus.Deprecated,
            _ => SpecStatus.Active,
        };

    public static string Name(SpecStatus status) => status switch
    {
        SpecStatus.Active => "active",
        SpecStatus.Deprecated => "deprecated",
        _ => "draft",
    };
}

/// <summary>Identity of one indexed spec; <see cref="Path"/> is workspace-relative with forward slashes.</summary>
public sealed record SpecNodeSummary(string Id, string Type, string? Title, string Path, SpecStatus Status);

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

    /// <summary>A rule line's identifier is not <c>&lt;spec-id&gt;-&lt;n&gt;</c> with <c>n &gt;= 1</c>.</summary>
    MalformedRuleId,

    /// <summary>Two rule lines of one spec carry the same identifier, so a test comment cannot name one of them.</summary>
    DuplicateRuleId,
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
