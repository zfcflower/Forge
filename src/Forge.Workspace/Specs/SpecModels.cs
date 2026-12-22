using Forge.IO;
namespace Forge.Workspace;

public enum SpecEdgeKind { Parent, DependsOn, References, Implements }

/// <summary>
/// A spec's lifecycle: only <see cref="Active"/> is in force. A missing <c>status</c> field counts as
/// <see cref="Draft"/>; a value outside the three counts as <see cref="Active"/>.
/// </summary>
public enum SpecStatus { Draft, Active, Deprecated }

/// <summary>The known Spec type vocabulary shared by tools, verification activation and document matching.</summary>
public static class SpecTypes
{
    public const string GoalAndRequirements = "goal-and-requirements";
    public const string ArchitectureDesign = "architecture-design";
    public const string ModuleDesign = "module-design";
    public const string SubmoduleDesign = "submodule-design";
    public const string TaskSpec = "task-spec";

    public static bool IsKnown(string? type) => type?.Trim().ToLowerInvariant() is
        GoalAndRequirements or
        ArchitectureDesign or
        ModuleDesign or
        SubmoduleDesign or
        TaskSpec;
}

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

    /// <summary>True when the raw <c>status</c> value names one of the three lifecycle states.</summary>
    public static bool IsCanonical(string? value) =>
        value is not null && value.Trim().ToLowerInvariant() is "draft" or "active" or "deprecated";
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

    /// <summary>Two rule lines of one spec carry the same identifier, so a test cannot bind one of them uniquely.</summary>
    DuplicateRuleId,

    /// <summary>A rule line has no verification tag (<c>[invariant]</c>, <c>[formal:*]</c>, <c>[e2e]</c>, <c>[unit]</c>, <c>[manual]</c>).</summary>
    MissingRuleTag,

    /// <summary>A rule line carries a bracketed tag token outside the canonical verification tag set.</summary>
    InvalidRuleTag,

    /// <summary>A spec declares no <c>status</c> line.</summary>
    MissingStatus,

    /// <summary>A spec's <c>status</c> value is outside <c>draft</c>, <c>active</c> and <c>deprecated</c>.</summary>
    InvalidStatus,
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

/// <summary>Narrows a spec search or grep to specs whose frontmatter matches every given field; null means unconstrained.</summary>
public sealed record SpecSearchFilter(string? Type = null, string? Tag = null, string? Parent = null, string? DependsOn = null);

/// <summary>A word-ranked section search: <see cref="Texts"/> holds one question, or several phrasings of it that are ranked separately and fused.</summary>
public sealed record SpecSearchQuery(IReadOnlyList<string> Texts, int Limit, SpecSearchFilter? Filter = null);

/// <summary>One matching section: <see cref="Heading"/> is its heading trail (<c>Parent › Child</c>, empty for a preamble), lines are 1-based file lines.</summary>
public sealed record SpecSearchHit(
    string Path,
    string Id,
    string Title,
    string Type,
    string Heading,
    int Line,
    int EndLine,
    string Snippet,
    int SnippetLine,
    int Matched,
    int Terms);

public sealed record SpecSearchResult(IReadOnlyList<SpecSearchHit> Hits, int Total);

/// <summary>A literal or regex scan of spec bodies, paged by <see cref="Limit"/> and <see cref="Offset"/>.</summary>
public sealed record SpecGrepQuery(string Pattern, bool Regex, bool IgnoreCase, int Limit, int Offset, SpecSearchFilter? Filter = null);

public sealed record SpecGrepMatch(string Path, int Line, string Snippet);

/// <summary>One page of matches; <see cref="NextOffset"/> continues the scan when <see cref="Truncated"/>.</summary>
public sealed record SpecGrepResult(IReadOnlyList<SpecGrepMatch> Matches, bool Truncated, int? NextOffset);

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
