using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>
/// The spec-graph tool surface: get, graph and validate, all read-only (writing a spec is a file edit, and searching
/// one is the ordinary grep). Each call resolves a <see cref="SpecGraph"/> for the tool context's working directory, refreshing
/// the index first so the model never reads a stale tree.
/// </summary>
public sealed class SpecTools
{
    private readonly Func<string, SpecGraph> resolve;

    public SpecTools()
        : this(CreateCachingFactory())
    {
    }

    /// <summary>
    /// The tools over graphs that walk with <paramref name="ignoredDirectories"/> on top of each workspace's own
    /// <c>.gitignore</c> - the same preference the file and search tools take, so neither surface disagrees about what is
    /// part of the project.
    /// </summary>
    public SpecTools(IReadOnlyList<string> ignoredDirectories)
        : this(CreateCachingFactory(ignoredDirectories))
    {
    }

    public SpecTools(SpecGraph graph)
        : this(FixedFactory(graph))
    {
    }

    public SpecTools(Func<string, SpecGraph> graphFactory)
    {
        ArgumentNullException.ThrowIfNull(graphFactory);
        resolve = graphFactory;

        Get = new SpecGetTool(graphFactory);
        Graph = new SpecGraphTool(graphFactory);
        Validate = new SpecValidateTool(graphFactory);

        All = [Get, Graph, Validate];
    }

    public ITool Get { get; }

    public ITool Graph { get; }

    public ITool Validate { get; }

    public IReadOnlyList<ITool> All { get; }

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static Func<string, SpecGraph> FixedFactory(SpecGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return _ => graph;
    }

    private const int MaxCachedGraphs = 8;

    /// <summary>
    /// One graph per working directory (bounded LRU so deleted worktrees do not pin full SPEC bodies forever), each walking
    /// with the product's one ignore rule (the workspace's <c>.gitignore</c> plus
    /// <see cref="Forge.IO.Tools.ToolOptions.DefaultIgnoredDirectories"/>) unless the caller supplied its own graph.
    /// </summary>
    private static Func<string, SpecGraph> CreateCachingFactory(IReadOnlyList<string>? ignoredDirectories = null)
    {
        var gate = new Lock();
        var map = new Dictionary<string, LinkedListNode<(string Key, SpecGraph Graph)>>(PathComparer);
        var order = new LinkedList<(string Key, SpecGraph Graph)>();
        return workingDirectory =>
        {
            var directory = WorkspacePaths.Normalize(string.IsNullOrWhiteSpace(workingDirectory) ? Directory.GetCurrentDirectory() : workingDirectory);
            lock (gate)
            {
                if (map.TryGetValue(directory, out var existing))
                {
                    order.Remove(existing);
                    order.AddFirst(existing);
                    return existing.Value.Graph;
                }

                var created = new SpecGraph(
                    directory,
                    new SpecGraphOptions
                    {
                        PathFilter = new Forge.IO.SearchFilter(
                            directory,
                            ignoredDirectories ?? Forge.IO.Tools.ToolOptions.DefaultIgnoredDirectories),
                    });
                var node = order.AddFirst((directory, created));
                map[directory] = node;
                while (map.Count > MaxCachedGraphs && order.Last is { } oldest)
                {
                    order.RemoveLast();
                    map.Remove(oldest.Value.Key);
                }

                return created;
            }
        };
    }

    private abstract class SpecToolBase(Func<string, SpecGraph> resolve, string name, string description, string schema, ToolSideEffect sideEffect) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, description, schema);

        public ToolSideEffect SideEffect { get; } = sideEffect;

        public async ValueTask<ToolResult> InvokeAsync(ToolCall call, ToolContext context, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(call);
            ArgumentNullException.ThrowIfNull(context);

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            }
            catch (JsonException exception)
            {
                return new ToolResult($"{Definition.Name} arguments are not valid JSON: {exception.Message}", IsError: true);
            }

            using (document)
            {
                try
                {
                    return await InvokeCoreAsync(document.RootElement, resolve(context.WorkingDirectory), ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
                {
                    return new ToolResult($"{Definition.Name} failed: {exception.Message}", IsError: true);
                }
                catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
                {
                    return new ToolResult($"{Definition.Name}: the regex did not finish within the match timeout.", IsError: true);
                }
            }
        }

        protected abstract ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct);

        /// <summary>
        /// Re-indexes before a query. There is no <c>refresh</c> argument on purpose: freshness is the index's own business
        /// (a file is re-read when its size or write time moved), and a per-call switch asked the model to know when the cache
        /// was stale - a thing it can only guess at.
        /// </summary>
        protected static ValueTask RefreshAsync(SpecGraph graph, CancellationToken ct) =>
            new(graph.RefreshAsync(force: false, ct));

        protected static ToolResult Success(object payload) => new(SpecToolJson.Serialize(payload));

        protected static string? RequiredString(JsonElement root, string name) => SpecToolJson.RequiredString(root, name);
    }

    private sealed class SpecGetTool(Func<string, SpecGraph> resolve) : SpecToolBase(
        resolve,
        "spec_get",
        "Read a spec by id, or by a code path to get the specs that own it, nearest first. Returns the frontmatter, the links, "
        + "the outline of its sections and its '## Rules' section; pass section to read one section's text. Before changing code, "
        + "call it with that path and read only the sections you need, not the whole spec file.",
        """{"type":"object","properties":{"id":{"type":"string","description":"Spec id from the frontmatter."},"path":{"type":"string","description":"A file or directory, absolute or relative to the workspace; answers with the specs that own it. Give id or path, not both."},"section":{"type":"string","description":"A heading of the spec (the nearest owner for path); returns that section's text, its subsections included, instead of the outline."}},"additionalProperties":false}""",
        ToolSideEffect.ReadOnly)
    {
        /// <summary>How many owners beyond the nearest one a path lookup lists.</summary>
        private const int MaxOuterOwners = 8;

        protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            var id = SpecToolJson.String(arguments, "id");
            var path = SpecToolJson.String(arguments, "path");
            if ((id is null) == (path is null))
            {
                return new ToolResult("spec_get needs exactly one of 'id' or 'path'.", IsError: true);
            }

            await RefreshAsync(graph, ct).ConfigureAwait(false);
            IReadOnlyList<SpecNodeView> owners = [];
            SpecNodeView? view;
            if (id is not null)
            {
                view = await graph.GetAsync(id, ct).ConfigureAwait(false);
                if (view is null)
                {
                    return new ToolResult($"No spec with id '{id}' exists in '{graph.WorkspaceRoot}'.", IsError: true);
                }
            }
            else
            {
                owners = await graph.FindOwnersAsync(path!, ct).ConfigureAwait(false);
                if (owners.Count == 0)
                {
                    return new ToolResult(
                        $"No spec owns '{path}': none sits in its directory or above it, and none lists it under 'paths'.");
                }

                view = owners[0];
            }

            var payload = SpecToolJson.Describe(view);
            var section = SpecToolJson.String(arguments, "section");
            if (section is not null)
            {
                if (SpecSections.Read(view.Body, section) is not { } text)
                {
                    return new ToolResult(
                        $"Spec '{view.Node.Id}' has no section '{section}'. Its sections: "
                        + string.Join(", ", SpecSections.Outline(view.Body).Select(static heading => heading.Title)) + ".",
                        IsError: true);
                }

                payload["section"] = text;
            }
            else
            {
                payload["outline"] = SpecSections.Outline(view.Body)
                    .Select(static heading => (object?)$"{new string('#', heading.Level)} {heading.Title} ({heading.LineCount} lines)")
                    .ToArray();
            }

            if (SpecSections.Rules(view.Body) is { } rules)
            {
                payload["rules"] = rules;
            }

            if (owners.Count > 1)
            {
                payload["outer_owners"] = owners.Skip(1).Take(MaxOuterOwners)
                    .Select(static owner => (object?)new Dictionary<string, object?>
                    {
                        ["id"] = owner.Node.Id,
                        ["title"] = owner.Node.Title,
                        ["path"] = owner.Node.Path,
                        ["rules"] = SpecSections.Rules(owner.Body),
                    })
                    .ToArray();
            }

            return Success(payload);
        }
    }

    private sealed class SpecGraphTool(Func<string, SpecGraph> resolve) : SpecToolBase(
        resolve,
        "spec_graph",
        "Walk the spec tree from one id: descendants, ancestors, or the links of one edge kind in both directions.",
        """
        {"type":"object","properties":{"id":{"type":"string","description":"Spec id to start from."},"direction":{"type":"string","enum":["subtree","ancestors","neighbors"],"description":"Traversal direction; default subtree."},"edge":{"type":"string","enum":["parent","depends-on","references","implements","covers"],"description":"Edge kind for neighbors; default depends-on."},"depth":{"type":"integer","description":"Hops to expand; default 1, at most 10 (a larger value is capped, and the answer says so).","minimum":1}},"required":["id"],"additionalProperties":false}
        """,
        ToolSideEffect.ReadOnly)
    {
        protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            var id = RequiredString(arguments, "id")!;
            var direction = SpecToolJson.String(arguments, "direction") switch
            {
                null or "subtree" => SpecGraphDirection.Subtree,
                "ancestors" => SpecGraphDirection.Ancestors,
                "neighbors" => SpecGraphDirection.Neighbors,
                var other => throw new ArgumentException($"Unknown direction '{other}'; expected subtree, ancestors or neighbors."),
            };
            var edge = SpecToolJson.ParseEdge(SpecToolJson.String(arguments, "edge")) ?? SpecEdgeKind.DependsOn;
            // Below 1 is a malformed call (the general numeric rule); above the ceiling is a budget, clamped and reported.
            int requestedDepth;
            try
            {
                requestedDepth = SpecToolJson.Integer(arguments, "depth", 1);
            }
            catch (ArgumentException exception)
            {
                return new ToolResult($"{Definition.Name}: {exception.Message}", IsError: true);
            }

            if (requestedDepth < 1)
            {
                return new ToolResult(
                    $"{Definition.Name}: 'depth' is {requestedDepth}; it must be at least 1.", IsError: true);
            }

            var depth = ToolNumber.Capped("depth", requestedDepth, SpecGraph.MaxDepth);

            await RefreshAsync(graph, ct).ConfigureAwait(false);
            var slice = await graph.GetGraphAsync(id, direction, depth.Value, edge, ct).ConfigureAwait(false);
            if (slice is null)
            {
                return new ToolResult($"No spec with id '{id}' exists in '{graph.WorkspaceRoot}'.", IsError: true);
            }

            var payload = new Dictionary<string, object?>
            {
                ["root"] = slice.RootId,
                ["direction"] = slice.Direction.ToString().ToLowerInvariant(),
                ["depth"] = slice.Depth,
                ["nodes"] = slice.Nodes
                    .Select(static node => (object?)new Dictionary<string, object?>
                    {
                        ["id"] = node.Node.Id,
                        ["type"] = node.Node.Type,
                        ["title"] = node.Node.Title,
                        ["path"] = node.Node.Path,
                        ["depth"] = node.Depth,
                    })
                    .ToArray(),
                ["edges"] = slice.Edges
                    .Select(static edgeLink => (object?)new Dictionary<string, object?>
                    {
                        ["from"] = edgeLink.FromId,
                        ["kind"] = SpecToolJson.EdgeName(edgeLink.Kind),
                        ["to"] = edgeLink.ToId,
                        ["reverse"] = edgeLink.IsReverse,
                    })
                    .ToArray(),
            };

            if (depth.Note is { } depthNote)
            {
                payload["note"] = depthNote;
            }

            return Success(payload);
        }
    }

    private sealed class SpecValidateTool(Func<string, SpecGraph> resolve) : SpecToolBase(
        resolve,
        "spec_validate",
        "Validate the spec graph (duplicate ids, missing parents, dangling links, parent cycles) and every module/submodule spec's ## Rules section (present, first ## section, single-line '- **R<n>** ...' format, unique numbers, <= 1500 chars).",
        """{"type":"object","properties":{},"additionalProperties":false}""",
        ToolSideEffect.ReadOnly)
    {
        protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            await RefreshAsync(graph, ct).ConfigureAwait(false);
            var result = await graph.ValidateAsync(ct).ConfigureAwait(false);
            return Success(new Dictionary<string, object?>
            {
                ["valid"] = result.IsValid,
                ["issues"] = result.Issues
                    .Select(static issue => (object?)new Dictionary<string, object?>
                    {
                        ["code"] = SpecToolJson.IssueCode(issue.Code),
                        ["id"] = issue.SpecId,
                        ["path"] = issue.Path,
                        ["message"] = issue.Message,
                    })
                    .ToArray(),
            });
        }
    }

}

internal static class SpecToolJson
{
    public static string Serialize(object payload) => JsonPayload.Serialize(payload);

    /// <summary>An optional string argument; blank counts as absent, so the schema's default applies.</summary>
    public static string? String(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    public static string? RequiredString(JsonElement root, string name)
    {
        var value = String(root, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"'{name}' must be a non-empty string.");
        }

        return value;
    }

    public static bool Boolean(JsonElement root, string name, bool fallback) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    public static int Integer(JsonElement root, string name, int fallback)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty(name, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw new ArgumentException($"'{name}' must be an integer.");
        }

        return number;
    }

    public static SpecEdgeKind? ParseEdge(string? name) => name switch
    {
        null => null,
        "parent" => SpecEdgeKind.Parent,
        "depends-on" or "depends_on" => SpecEdgeKind.DependsOn,
        "references" => SpecEdgeKind.References,
        "implements" => SpecEdgeKind.Implements,
        "covers" => SpecEdgeKind.Covers,
        _ => throw new ArgumentException($"Unknown edge '{name}'."),
    };

    public static string EdgeName(SpecEdgeKind kind) => kind switch
    {
        SpecEdgeKind.Parent => "parent",
        SpecEdgeKind.DependsOn => "depends-on",
        SpecEdgeKind.References => "references",
        SpecEdgeKind.Implements => "implements",
        _ => "covers",
    };

    public static string IssueCode(SpecIssueCode code) => code switch
    {
        SpecIssueCode.DuplicateId => "duplicate-id",
        SpecIssueCode.DanglingParent => "dangling-parent",
        SpecIssueCode.DanglingLink => "dangling-link",
        SpecIssueCode.ParentCycle => "parent-cycle",
        SpecIssueCode.MissingRules => "missing-rules",
        SpecIssueCode.RulesNotFirst => "rules-not-first",
        SpecIssueCode.MalformedRuleLine => "malformed-rule-line",
        SpecIssueCode.DuplicateRuleNumber => "duplicate-rule-number",
        SpecIssueCode.RulesTooLong => "rules-too-long",
        _ => "unknown",
    };

    public static Dictionary<string, object?> Describe(SpecNodeView view) => new()
    {
        ["id"] = view.Node.Id,
        ["type"] = view.Node.Type,
        ["title"] = view.Node.Title,
        ["path"] = view.Node.Path,
        ["frontmatter"] = view.Frontmatter.Fields.ToDictionary(
            static field => field.Name,
            static field => DescribeField(field),
            StringComparer.Ordinal),
        ["forward_links"] = view.ForwardLinks
            .Select(static link => (object?)new Dictionary<string, object?>
            {
                ["kind"] = EdgeName(link.Kind),
                ["target"] = link.TargetId,
                ["exists"] = link.Target is not null,
            })
            .ToArray(),
        ["reverse_links"] = view.ReverseLinks
            .Select(static link => (object?)new Dictionary<string, object?>
            {
                ["kind"] = EdgeName(link.Kind),
                ["source"] = link.TargetId,
                ["title"] = link.Target?.Title,
                ["path"] = link.Target?.Path,
            })
            .ToArray(),
    };

    private static object? DescribeField(SpecField field) => SpecFrontmatter.IsListField(field.Name)
        ? field.Values.ToArray()
        : field.RawText ?? (field.Values.Count == 1 ? field.Values[0] : (object)field.Values.ToArray());

    private static string NormalizeName(string name) => name.Replace('_', '-');
}
