using System.Security.Cryptography;
using System.Text;
using Forge.Abstractions;
using Forge.IO;
using Forge.IO.Tools;

namespace Forge.Workspace;

/// <summary>
/// The spec tree of one workspace: Markdown files whose frontmatter carries <c>id</c> and <c>type</c>.
/// The index is scanned incrementally by file size and write time and swapped as an immutable snapshot, so
/// queries read a consistent view without blocking on a scan.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA1001:Types that own disposable fields should be disposable",
    Justification = "Most call sites build a SpecGraph per query and drop it without a disposal point (SpecTreeViewModel's BuildAsync per panel refresh, SessionRuntime's workspace probe, SpecTools' factory, the tests); the one window-held instance sits in WorkspaceServices, whose Dispose releases the review store and never touches a SpecGraph, so no caller can call a Dispose that would do anything. The semaphore is only waited on through WaitAsync, which never allocates the kernel handle its Dispose would release.")]
public sealed class SpecGraph
{
    /// <summary>How many hops a graph query expands at most; a larger <c>depth</c> is clamped and reported.</summary>
    public const int MaxDepth = 10;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly SpecGraphOptions options;
    private readonly IPathFilter filter;
    private readonly SemaphoreSlim mutex = new(1, 1);
    private Snapshot snapshot = Snapshot.Empty;
    private bool loaded;
    private SearchIndexCache? searchIndex;

    public SpecGraph(string workspaceRoot, SpecGraphOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        WorkspaceRoot = WorkspacePaths.Normalize(workspaceRoot);
        this.options = options ?? new SpecGraphOptions();
        filter = this.options.PathFilter ?? new SearchFilter(WorkspaceRoot, ToolOptions.DefaultIgnoredDirectories);
    }

    public string WorkspaceRoot { get; }

    /// <summary>The file extension a spec file carries.</summary>
    public string Extension => options.Extension;

    /// <summary>True when the index skips this workspace-relative path, which is the filter every walk here shares.</summary>
    internal bool IsIgnored(string relativePath, bool isDirectory) => filter.IsIgnored(relativePath, isDirectory);

    /// <summary>Re-scans the workspace, reading only files whose size or write time changed.</summary>
    public async Task<SpecRefreshResult> RefreshAsync(CancellationToken ct = default) => await RefreshAsync(force: false, ct).ConfigureAwait(false);

    /// <summary>
    /// Re-scans the workspace. <paramref name="force"/> re-reads every spec file instead of trusting size and
    /// write time, which catches an external write that kept both unchanged; equal content still counts as
    /// unchanged.
    /// </summary>
    public async Task<SpecRefreshResult> RefreshAsync(bool force, CancellationToken ct = default)
    {
        await mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ScanAsync(force, ct).ConfigureAwait(false);
        }
        finally
        {
            mutex.Release();
        }
    }

    /// <summary>The specs in force (status <c>active</c>), ordered by path; draft and deprecated specs stay out of the graph.</summary>
    public async Task<IReadOnlyList<SpecNodeSummary>> ListAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        return snapshot.Active.Select(static entry => entry.Summary).ToArray();
    }

    /// <summary>Every indexed spec whatever its status - what the spec panel lists, each with the status beside it.</summary>
    public async Task<IReadOnlyList<SpecNodeSummary>> ListAllAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        return snapshot.Ordered.Select(static entry => entry.Summary).ToArray();
    }

    /// <summary>One spec with its declared links resolved and the links pointing back at it.</summary>
    public async Task<SpecNodeView?> GetAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        return BuildView(snapshot, id);
    }

    /// <summary>
    /// The specs that own <paramref name="path"/> (absolute, or relative to the workspace root), nearest first. A spec owns the
    /// prefixes its <c>paths</c> field lists, or, without that field, the directory its own file sits in; ownership is by whole
    /// path segments. Nearest is the longest owning prefix, then the deeper spec in the <c>parent</c> tree, then the id.
    /// </summary>
    /// <exception cref="ArgumentException">The path is outside the workspace.</exception>
    public async Task<IReadOnlyList<SpecNodeView>> FindOwnersAsync(string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path, WorkspaceRoot);
        if (!WorkspacePath.IsUnder(full, WorkspaceRoot))
        {
            throw new ArgumentException($"'{path}' is outside the workspace '{WorkspaceRoot}'.");
        }

        var relative = WorkspacePath.RelativeTo(WorkspaceRoot, full);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        var current = snapshot;
        return current.Active
            .Select(entry => (Entry: entry, Scope: LongestOwningScope(entry, relative)))
            .Where(static owner => owner.Scope >= 0)
            .OrderByDescending(static owner => owner.Scope)
            .ThenByDescending(owner => ParentDepth(current, owner.Entry))
            .ThenBy(static owner => owner.Entry.Id, StringComparer.Ordinal)
            .Select(owner => BuildView(current, owner.Entry.Id)!)
            .ToArray();
    }

    /// <summary>The length of the longest prefix of <paramref name="relative"/> this spec owns, or -1 when it owns none.</summary>
    private static int LongestOwningScope(SpecEntry entry, string relative)
    {
        IEnumerable<string> scopes = entry.Frontmatter.Paths.Count > 0
            ? entry.Frontmatter.Paths
            : [Path.GetDirectoryName(entry.RelativePath) ?? string.Empty];
        var longest = -1;
        foreach (var declared in scopes)
        {
            var scope = WorkspacePath.NormalizeRelative(declared.Trim()).TrimEnd('/');
            var owns = scope.Length == 0
                || (relative.StartsWith(scope, WorkspacePath.Comparison)
                    && (relative.Length == scope.Length || relative[scope.Length] == '/'));
            if (owns)
            {
                longest = Math.Max(longest, scope.Length);
            }
        }

        return longest;
    }

    private static int ParentDepth(Snapshot current, SpecEntry entry)
    {
        var depth = 0;
        for (var parent = entry.Frontmatter.Parent; !string.IsNullOrWhiteSpace(parent) && depth <= MaxDepth; depth++)
        {
            parent = FindById(current, parent)?.Frontmatter.Parent;
        }

        return depth;
    }

    /// <summary>Bounded slice of the spec tree: descendants, ancestors, or the links of one edge kind in both directions.</summary>
    public async Task<SpecGraphSlice?> GetGraphAsync(
        string id,
        SpecGraphDirection direction = SpecGraphDirection.Subtree,
        int depth = 1,
        SpecEdgeKind edge = SpecEdgeKind.DependsOn,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        var root = FindActiveById(snapshot, id);
        if (root is null)
        {
            return null;
        }

        var maxDepth = Math.Clamp(depth, 1, MaxDepth);
        return direction switch
        {
            SpecGraphDirection.Subtree => BuildSubtree(snapshot, root, maxDepth),
            SpecGraphDirection.Ancestors => BuildAncestors(snapshot, root, maxDepth),
            _ => BuildNeighbors(snapshot, root, maxDepth, edge),
        };
    }

    /// <summary>Word-ranked search over the active specs' sections; see <see cref="SpecSearchIndex"/> for the ranking.</summary>
    public async Task<SpecSearchResult> SearchAsync(SpecSearchQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        return Index(snapshot).Search(query);
    }

    /// <summary>Literal or regex scan of the active specs' bodies.</summary>
    public async Task<SpecGrepResult> GrepAsync(SpecGrepQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        return Index(snapshot).Grep(query);
    }

    /// <summary>
    /// The search index of the snapshot's active specs, rebuilt only when their content changed. Keyed by the
    /// (path, content hash) pairs rather than by snapshot identity, because every scan swaps in a fresh snapshot
    /// even when no spec changed.
    /// </summary>
    private SpecSearchIndex Index(Snapshot current)
    {
        var active = current.Active;
        if (Volatile.Read(ref searchIndex) is { } cached && KeysMatch(cached.Keys, active))
        {
            return cached.Index;
        }

        var keys = new SearchKey[active.Count];
        var sources = new SpecSearchSource[active.Count];
        for (var i = 0; i < active.Count; i++)
        {
            var entry = active[i];
            keys[i] = new SearchKey(entry.RelativePath, entry.ContentHash);
            sources[i] = new SpecSearchSource(
                entry.RelativePath,
                entry.Id,
                entry.Frontmatter.Title ?? entry.Id,
                entry.Frontmatter.Type!,
                entry.Frontmatter,
                entry.Body,
                entry.BodyStartLine);
        }

        var built = SpecSearchIndex.Build(sources);
        Volatile.Write(ref searchIndex, new SearchIndexCache(keys, built));
        return built;
    }

    private static bool KeysMatch(SearchKey[] keys, IReadOnlyList<SpecEntry> active)
    {
        if (keys.Length != active.Count)
        {
            return false;
        }

        for (var i = 0; i < keys.Length; i++)
        {
            var entry = active[i];
            if (!string.Equals(keys[i].RelativePath, entry.RelativePath, StringComparison.Ordinal)
                || !string.Equals(keys[i].ContentHash, entry.ContentHash, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct SearchKey(string RelativePath, string ContentHash);

    private sealed record SearchIndexCache(SearchKey[] Keys, SpecSearchIndex Index);

    public async Task<SpecValidationResult> ValidateAsync(CancellationToken ct = default)
    {
        await EnsureLoadedAsync(ct).ConfigureAwait(false);
        var issues = new List<SpecIssue>();

        foreach (var entry in snapshot.Ordered)
        {
            var status = entry.Frontmatter.Status;
            if (string.IsNullOrWhiteSpace(status))
            {
                issues.Add(new SpecIssue(
                    SpecIssueCode.MissingStatus,
                    $"Spec '{entry.Id}' has no status line; declare `status: draft`, `active` or `deprecated`.",
                    entry.Id,
                    entry.RelativePath));
            }
            else if (!SpecStatuses.IsCanonical(status))
            {
                issues.Add(new SpecIssue(
                    SpecIssueCode.InvalidStatus,
                    $"Spec '{entry.Id}' has status '{status.Trim()}'; expected draft, active or deprecated.",
                    entry.Id,
                    entry.RelativePath));
            }
        }

        foreach (var group in snapshot.Active
                     .GroupBy(static entry => entry.Id, StringComparer.Ordinal)
                     .Where(static group => group.Count() > 1)
                     .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            foreach (var entry in group)
            {
                issues.Add(new SpecIssue(
                    SpecIssueCode.DuplicateId,
                    $"Id '{group.Key}' is declared by {group.Count()} files.",
                    group.Key,
                    entry.RelativePath));
            }
        }

        foreach (var entry in snapshot.Active)
        {
            ct.ThrowIfCancellationRequested();
            var parent = entry.Frontmatter.Parent;
            if (!string.IsNullOrEmpty(parent) && FindActiveById(snapshot, parent) is null)
            {
                issues.Add(new SpecIssue(SpecIssueCode.DanglingParent, $"Parent '{parent}' does not exist.", entry.Id, entry.RelativePath));
            }

            foreach (var target in ForwardTargets(entry, SpecEdgeKind.DependsOn)
                         .Concat(ForwardTargets(entry, SpecEdgeKind.References))
                         .Concat(ForwardTargets(entry, SpecEdgeKind.Implements)))
            {
                if (FindActiveById(snapshot, target) is null)
                {
                    issues.Add(new SpecIssue(SpecIssueCode.DanglingLink, $"Linked spec '{target}' does not exist.", entry.Id, entry.RelativePath));
                }
            }

            ValidateRuleIds(entry, issues);
        }

        issues.AddRange(FindCycles(snapshot));
        return new SpecValidationResult(issues);
    }

    private async Task EnsureLoadedAsync(CancellationToken ct)
    {
        if (loaded)
        {
            return;
        }

        await mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!loaded)
            {
                await ScanAsync(force: false, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            mutex.Release();
        }
    }

    private async Task<SpecRefreshResult> ScanAsync(bool force, CancellationToken ct)
    {
        var previous = snapshot.ByPath;
        var next = new Dictionary<string, SpecEntry>(previous.Count, PathComparer);
        var visited = new HashSet<string>(PathComparer);
        var added = 0;
        var updated = 0;
        var scanned = 0;

        foreach (var file in EnumerateSpecFiles(ct))
        {
            ct.ThrowIfCancellationRequested();
            scanned++;
            visited.Add(file.FullName);

            if (previous.TryGetValue(file.FullName, out var cached))
            {
                long length;
                long ticks;
                try
                {
                    length = file.Length;
                    ticks = file.LastWriteTimeUtc.Ticks;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (!force && cached.Length == length && cached.LastWriteTicks == ticks)
                {
                    next[file.FullName] = cached;
                    continue;
                }

                var reread = await ReadEntryAsync(file, ct).ConfigureAwait(false);
                if (reread is null)
                {
                    continue;
                }

                if (string.Equals(reread.ContentHash, cached.ContentHash, StringComparison.Ordinal)
                    && string.Equals(reread.RelativePath, cached.RelativePath, StringComparison.Ordinal))
                {
                    next[file.FullName] = cached with { Length = reread.Length, LastWriteTicks = reread.LastWriteTicks };
                    continue;
                }

                next[file.FullName] = reread;
                updated++;
                continue;
            }

            var entry = await ReadEntryAsync(file, ct).ConfigureAwait(false);
            if (entry is null)
            {
                continue;
            }

            next[file.FullName] = entry;
            added++;
        }

        var removed = previous.Keys.Count(path => !visited.Contains(path));
        snapshot = Snapshot.Create(next.Values);
        loaded = true;
        return new SpecRefreshResult(scanned, next.Count, added, updated, removed);
    }

    /// <summary>The '/'-separated path relative to the workspace root, which is what an <see cref="IPathFilter"/> reads.</summary>
    private string Relative(DirectoryInfo directory, FileSystemInfo entry) =>
        Path.GetRelativePath(WorkspaceRoot, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');

    /// <summary>The '/'-separated path of a file or directory inside the workspace.</summary>
    internal string RelativePathOf(string fullPath) =>
        Path.GetRelativePath(WorkspaceRoot, fullPath).Replace(Path.DirectorySeparatorChar, '/');

    private IEnumerable<FileInfo> EnumerateSpecFiles(CancellationToken ct) =>
        EnumerateFiles(ct).Where(file => string.Equals(file.Extension, options.Extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>Every file the index can see: inside the workspace, not ignored, not a link, not oversized.</summary>
    internal IEnumerable<FileInfo> EnumerateFiles(CancellationToken ct)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(WorkspaceRoot));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            FileSystemInfo[] children;
            try
            {
                children = directory.GetFileSystemInfos();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (child is DirectoryInfo subdirectory)
                {
                    if ((subdirectory.Attributes & FileAttributes.ReparsePoint) != 0
                        || filter.IsIgnored(Relative(directory, subdirectory), isDirectory: true))
                    {
                        continue;
                    }

                    pending.Push(subdirectory);
                    continue;
                }

                if (child is not FileInfo file
                    || filter.IsIgnored(Relative(directory, file), isDirectory: false))
                {
                    continue;
                }

                long length;
                try
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    length = file.Length;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (length <= options.MaxFileBytes)
                {
                    yield return file;
                }
            }
        }
    }

    private async Task<SpecEntry?> ReadEntryAsync(FileInfo file, CancellationToken ct)
    {
        string text;
        try
        {
            text = await File.ReadAllTextAsync(file.FullName, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        if (!SpecFrontmatter.TryParse(text, out var frontmatter, out var body)
            || string.IsNullOrWhiteSpace(frontmatter.Id)
            || string.IsNullOrWhiteSpace(frontmatter.Type))
        {
            return null;
        }

        return new SpecEntry
        {
            FullPath = file.FullName,
            RelativePath = Path.GetRelativePath(WorkspaceRoot, file.FullName).Replace('\\', '/'),
            Length = file.Length,
            LastWriteTicks = file.LastWriteTimeUtc.Ticks,
            ContentHash = Hex(text),
            Body = body,
            BodyStartLine = BodyStartLineOf(text, body),
            Frontmatter = frontmatter,
        };
    }

    /// <summary>The 1-based file line the body's first line sits on (the line after the closing <c>---</c>).</summary>
    private static int BodyStartLineOf(string text, string body)
    {
        var head = text.AsSpan(0, text.Length - body.Length);
        var newlines = 0;
        foreach (var ch in head)
        {
            if (ch == '\n')
            {
                newlines++;
            }
        }

        return newlines + 1;
    }

    /// <summary>
    /// The fingerprint the index compares when a file's size and write time changed: a whole spec text kept for that
    /// comparison alone would cost the workspace its entire spec corpus twice over (the body is its own copy).
    /// </summary>
    private static string Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static SpecNodeView? BuildView(Snapshot current, string id)
    {
        var entry = FindById(current, id);
        if (entry is null)
        {
            return null;
        }

        var forward = new List<SpecLink>();
        foreach (var (kind, target) in DeclaredLinks(entry))
        {
            forward.Add(new SpecLink(kind, target, FindActiveById(current, target)?.Summary));
        }

        var reverse = new List<SpecLink>();
        foreach (var other in current.Active)
        {
            if (string.Equals(other.Id, entry.Id, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var (kind, target) in DeclaredLinks(other))
            {
                if (string.Equals(target, entry.Id, StringComparison.Ordinal))
                {
                    reverse.Add(new SpecLink(kind, other.Id, other.Summary));
                }
            }
        }

        return new SpecNodeView(entry.Summary, entry.Frontmatter, forward, reverse, entry.Body);
    }

    private static IEnumerable<(SpecEdgeKind Kind, string Target)> DeclaredLinks(SpecEntry entry)
    {
        foreach (var kind in new[] { SpecEdgeKind.Parent, SpecEdgeKind.DependsOn, SpecEdgeKind.References, SpecEdgeKind.Implements })
        {
            foreach (var target in ForwardTargets(entry, kind))
            {
                yield return (kind, target);
            }
        }
    }

    private static IEnumerable<string> ForwardTargets(SpecEntry entry, SpecEdgeKind kind)
    {
        switch (kind)
        {
            case SpecEdgeKind.Parent:
                if (!string.IsNullOrWhiteSpace(entry.Frontmatter.Parent))
                {
                    yield return entry.Frontmatter.Parent;
                }

                break;
            case SpecEdgeKind.DependsOn:
                foreach (var target in entry.Frontmatter.DependsOn)
                {
                    yield return target;
                }

                break;
            case SpecEdgeKind.References:
                foreach (var target in entry.Frontmatter.References)
                {
                    yield return target;
                }

                break;
            case SpecEdgeKind.Implements:
                foreach (var target in entry.Frontmatter.Implements)
                {
                    yield return target;
                }

                break;
        }
    }

    private static SpecGraphSlice BuildSubtree(Snapshot current, SpecEntry root, int depth)
    {
        var nodes = new List<SpecGraphNode> { new(root.Summary, 0) };
        var edges = new List<SpecGraphEdgeLink>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        var frontier = new List<SpecEntry> { root };
        for (var level = 1; level <= depth && frontier.Count > 0; level++)
        {
            var next = new List<SpecEntry>();
            foreach (var parent in frontier)
            {
                foreach (var child in current.Active)
                {
                    if (string.Equals(child.Frontmatter.Parent, parent.Id, StringComparison.Ordinal) && seen.Add(child.Id))
                    {
                        nodes.Add(new SpecGraphNode(child.Summary, level));
                        edges.Add(new SpecGraphEdgeLink(child.Id, SpecEdgeKind.Parent, parent.Id, true));
                        next.Add(child);
                    }
                }
            }

            frontier = next;
        }

        return new SpecGraphSlice(root.Id, SpecGraphDirection.Subtree, depth, nodes, edges);
    }

    private static SpecGraphSlice BuildAncestors(Snapshot current, SpecEntry root, int depth)
    {
        var nodes = new List<SpecGraphNode> { new(root.Summary, 0) };
        var edges = new List<SpecGraphEdgeLink>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        var currentEntry = root;
        for (var level = 1; level <= depth; level++)
        {
            var parentId = currentEntry.Frontmatter.Parent;
            if (string.IsNullOrWhiteSpace(parentId))
            {
                break;
            }

            var parent = FindActiveById(current, parentId);
            edges.Add(new SpecGraphEdgeLink(currentEntry.Id, SpecEdgeKind.Parent, parentId, false));
            if (parent is null || !seen.Add(parent.Id))
            {
                break;
            }

            nodes.Add(new SpecGraphNode(parent.Summary, level));
            currentEntry = parent;
        }

        return new SpecGraphSlice(root.Id, SpecGraphDirection.Ancestors, depth, nodes, edges);
    }

    private static SpecGraphSlice BuildNeighbors(Snapshot current, SpecEntry root, int depth, SpecEdgeKind edge)
    {
        var nodes = new List<SpecGraphNode> { new(root.Summary, 0) };
        var edges = new List<SpecGraphEdgeLink>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.Id };
        var frontier = new List<SpecEntry> { root };

        for (var level = 1; level <= depth && frontier.Count > 0; level++)
        {
            var next = new List<SpecEntry>();
            foreach (var entry in frontier)
            {
                foreach (var target in ForwardTargets(entry, edge))
                {
                    edges.Add(new SpecGraphEdgeLink(entry.Id, edge, target, false));
                    var targetEntry = FindActiveById(current, target);
                    if (targetEntry is not null && seen.Add(targetEntry.Id))
                    {
                        nodes.Add(new SpecGraphNode(targetEntry.Summary, level));
                        next.Add(targetEntry);
                    }
                }

                foreach (var other in current.Active)
                {
                    if (string.Equals(other.Id, entry.Id, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (ForwardTargets(other, edge).Contains(entry.Id, StringComparer.Ordinal))
                    {
                        edges.Add(new SpecGraphEdgeLink(other.Id, edge, entry.Id, true));
                        if (seen.Add(other.Id))
                        {
                            nodes.Add(new SpecGraphNode(other.Summary, level));
                            next.Add(other);
                        }
                    }
                }
            }

            frontier = next;
        }

        return new SpecGraphSlice(root.Id, SpecGraphDirection.Neighbors, depth, nodes, edges);
    }

    /// <summary>
    /// A rule line's identifier must name this spec (<c>&lt;spec-id&gt;-&lt;n&gt;</c>, <c>n &gt;= 1</c>), be unique within the
    /// spec, and carry a canonical verification tag. Whether a rule is bound to a test in its routed layer is the
    /// verification audit's job, which sees the workspace's projects and test files.
    /// </summary>
    private static void ValidateRuleIds(SpecEntry entry, List<SpecIssue> issues)
    {
        var seen = new HashSet<int>();
        foreach (var rule in SpecRules.Scan(entry.Body))
        {
            if (!SpecRules.TryNumber(entry.Id, rule.Id, out var number))
            {
                issues.Add(new SpecIssue(
                    SpecIssueCode.MalformedRuleId,
                    $"Spec '{entry.Id}' has rule id '{rule.Id}'; a rule id is '{entry.Id}-<n>' with n >= 1.",
                    entry.Id,
                    entry.RelativePath));
                continue;
            }

            if (!seen.Add(number))
            {
                issues.Add(new SpecIssue(
                    SpecIssueCode.DuplicateRuleId,
                    $"Spec '{entry.Id}' numbers rule '{entry.Id}-{number}' twice.",
                    entry.Id,
                    entry.RelativePath));
            }

            if (rule.Tag is null && rule.InvalidTag is null)
            {
                issues.Add(new SpecIssue(
                    SpecIssueCode.MissingRuleTag,
                    $"Spec '{entry.Id}' rule '{rule.Id}' has no verification tag; add [{string.Join("], [", SpecRuleTags.All)}].",
                    entry.Id,
                    entry.RelativePath));
            }
            else if (rule.InvalidTag is not null)
            {
                issues.Add(new SpecIssue(
                    SpecIssueCode.InvalidRuleTag,
                    $"Spec '{entry.Id}' rule '{rule.Id}' has invalid verification tag '[{rule.InvalidTag}]'; expected one of: {string.Join(", ", SpecRuleTags.All)}.",
                    entry.Id,
                    entry.RelativePath));
            }
        }
    }

    private static IEnumerable<SpecIssue> FindCycles(Snapshot current)
    {
        foreach (var entry in current.Active)
        {
            var visited = new List<string>();
            var currentId = entry.Id;
            string? cycleStart = null;
            while (true)
            {
                var node = FindActiveById(current, currentId);
                var parent = node?.Frontmatter.Parent;
                if (string.IsNullOrWhiteSpace(parent))
                {
                    break;
                }

                if (string.Equals(parent, entry.Id, StringComparison.Ordinal))
                {
                    cycleStart = entry.Id;
                    break;
                }

                if (visited.Contains(parent, StringComparer.Ordinal))
                {
                    break;
                }

                visited.Add(parent);
                currentId = parent;
            }

            if (cycleStart is not null)
            {
                yield return new SpecIssue(
                    SpecIssueCode.ParentCycle,
                    $"Parent chain of '{entry.Id}' loops back to itself.",
                    entry.Id,
                    entry.RelativePath);
            }
        }
    }

    private static SpecEntry? FindById(Snapshot current, string id) =>
        current.ById.TryGetValue(id, out var entries) && entries.Count > 0 ? entries[0] : null;

    /// <summary>The active spec with this id, or null when it is missing or not in force (draft/deprecated).</summary>
    private static SpecEntry? FindActiveById(Snapshot current, string id) =>
        current.ById.TryGetValue(id, out var entries)
            ? entries.FirstOrDefault(static entry => entry.Status == SpecStatus.Active)
            : null;

    private sealed record SpecEntry
    {
        public required string FullPath { get; init; }

        public required string RelativePath { get; init; }

        public required long Length { get; init; }

        public required long LastWriteTicks { get; init; }

        public required string ContentHash { get; init; }

        public required string Body { get; init; }

        /// <summary>The 1-based file line of the body's first line, which is what a search hit reports.</summary>
        public required int BodyStartLine { get; init; }

        public required SpecFrontmatter Frontmatter { get; init; }

        public string Id => Frontmatter.Id!;

        public SpecStatus Status => Frontmatter.Lifecycle;

        public SpecNodeSummary Summary => new(Id, Frontmatter.Type!, Frontmatter.Title, RelativePath, Status);
    }

    private sealed class Snapshot
    {
        public static readonly Snapshot Empty = Create(Array.Empty<SpecEntry>());

        private Snapshot(
            IReadOnlyDictionary<string, SpecEntry> byPath,
            IReadOnlyDictionary<string, IReadOnlyList<SpecEntry>> byId,
            IReadOnlyList<SpecEntry> ordered,
            IReadOnlyList<SpecEntry> active)
        {
            ByPath = byPath;
            ById = byId;
            Ordered = ordered;
            Active = active;
        }

        public IReadOnlyDictionary<string, SpecEntry> ByPath { get; }

        public IReadOnlyDictionary<string, IReadOnlyList<SpecEntry>> ById { get; }

        /// <summary>Every spec, whatever its status.</summary>
        public IReadOnlyList<SpecEntry> Ordered { get; }

        /// <summary>The specs in force: the graph, the search and the ownership lookup see only these.</summary>
        public IReadOnlyList<SpecEntry> Active { get; }

        public static Snapshot Create(IEnumerable<SpecEntry> entries)
        {
            var byPath = new Dictionary<string, SpecEntry>(PathComparer);
            var byId = new Dictionary<string, List<SpecEntry>>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                byPath[entry.FullPath] = entry;
                if (!byId.TryGetValue(entry.Id, out var list))
                {
                    list = [];
                    byId[entry.Id] = list;
                }

                list.Add(entry);
            }

            var ordered = byPath.Values
                .OrderBy(static entry => entry.RelativePath, StringComparer.Ordinal)
                .ToArray();
            var idIndex = new Dictionary<string, IReadOnlyList<SpecEntry>>(byId.Count, StringComparer.Ordinal);
            foreach (var pair in byId)
            {
                pair.Value.Sort(static (left, right) => string.CompareOrdinal(left.RelativePath, right.RelativePath));
                idIndex[pair.Key] = pair.Value;
            }

            return new Snapshot(byPath, idIndex, ordered, ordered.Where(static entry => entry.Status == SpecStatus.Active).ToArray());
        }
    }
}
