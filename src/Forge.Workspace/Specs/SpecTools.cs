using System.Text.Json;
using Forge.Abstractions;

namespace Forge.Workspace;

/// <summary>
/// The spec-graph tool surface: get, graph, search and validate, all read-only (writing a spec is a file edit). Each
/// call resolves a <see cref="SpecGraph"/> for the tool context's working directory, refreshing the index first so the
/// model never reads a stale tree.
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
        Search = new SpecSearchTool(graphFactory);
        Validate = new SpecValidateTool(graphFactory);

        All = [Get, Graph, Search, Validate];
    }

    public ITool Get { get; }

    public ITool Graph { get; }

    public ITool Search { get; }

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
        "Read a spec by `id`, or by code `path` (owning specs, nearest first). Returns frontmatter, status, links and a section outline; "
        + "pass `section` for one section's full text (incl. subsections). Call with target path before changing code and read only needed sections.",
        """{"type":"object","properties":{"id":{"type":"string","description":"Spec id from frontmatter (provide `id` or `path`, not both)."},"path":{"type":"string","description":"File/dir inside the workspace (relative or absolute) to find owning specs (provide `id` or `path`, not both)."},"section":{"type":"string","description":"Heading to read in full (nearest owner for `path`)."}},"additionalProperties":false}""",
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

            if (owners.Count > 1)
            {
                payload["outer_owners"] = owners.Skip(1).Take(MaxOuterOwners)
                    .Select(static owner => (object?)new Dictionary<string, object?>
                    {
                        ["id"] = owner.Node.Id,
                        ["title"] = owner.Node.Title,
                        ["path"] = owner.Node.Path,
                    })
                    .ToArray();
            }

            return Success(payload);
        }
    }

    private sealed class SpecGraphTool(Func<string, SpecGraph> resolve) : SpecToolBase(
        resolve,
        "spec_graph",
        "Walk the spec tree from `id`: descendants (`subtree`), `ancestors`, or bidirectional `neighbors` of one `edge` kind.",
        """
        {"type":"object","properties":{"id":{"type":"string","description":"Starting spec id."},"direction":{"type":"string","enum":["subtree","ancestors","neighbors"],"description":"Traversal direction (default subtree)."},"edge":{"type":"string","enum":["parent","depends-on","references","implements","covers"],"description":"Edge kind for neighbors (default depends-on)."},"depth":{"type":"integer","description":"Hops to expand (default 1, max 10).","minimum":1}},"required":["id"],"additionalProperties":false}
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
                if (await graph.GetAsync(id, ct).ConfigureAwait(false) is { } hidden)
                {
                    return new ToolResult(
                        $"Spec '{id}' is {SpecStatuses.Name(hidden.Node.Status)}, not active, so it is not in the spec graph; "
                        + "set `status: active` in its frontmatter to include it.", IsError: true);
                }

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

    private sealed class SpecSearchTool(Func<string, SpecGraph> resolve) : SpecToolBase(
        resolve,
        "spec_search",
        "Search the active specs: `query` ranks sections by words (spec title ×3, heading trail ×2, body ×1; word forms and "
        + "camelCase/snake_case identifiers matched; exact phrase first; an array of strings passes several phrasings that are "
        + "ranked separately and fused), `pattern` greps spec bodies (substring, or .NET regex with `regex: true`). Narrow "
        + "either with `type`/`tag`/`parent`/`dependsOn`. Draft and deprecated specs are never searched. Hits are `path:line` "
        + "with the heading trail and a snippet; read one in full with `spec_get` or `read`. It matches words, not meaning: "
        + "when nothing fits, retry with the words a spec would use.",
        """
        {"type":"object","properties":{"query":{"description":"Question or topic in the words a spec would use; an array passes several phrasings (synonyms, the names the code uses) that are ranked separately and fused (provide `query` or `pattern`, not both).","anyOf":[{"type":"string"},{"type":"array","items":{"type":"string"}}]},"pattern":{"type":"string","description":"Text or regex to find in spec bodies (provide `query` or `pattern`, not both)."},"regex":{"type":"boolean","description":"Treat `pattern` as a .NET regex (default false)."},"ignoreCase":{"type":"boolean","description":"Case-insensitive `pattern` match (default true)."},"type":{"type":"string","description":"Only specs with this frontmatter type."},"tag":{"type":"string","description":"Only specs carrying this tag."},"parent":{"type":"string","description":"Only specs whose parent is this id."},"dependsOn":{"type":"string","description":"Only specs that depend on this id."},"limit":{"type":"integer","minimum":1,"description":"Max hits (`query`: default 8, max 25) or matches (`pattern`: default 200, max 200)."},"offset":{"type":"integer","minimum":0,"description":"Zero-based match offset for `pattern` (default 0); continue with `next_offset` and the same filters."}},"additionalProperties":false}
        """,
        ToolSideEffect.ReadOnly)
    {
        private const int DefaultSearchLimit = 8;
        private const int MaxSearchLimit = 25;
        private const int DefaultGrepLimit = 200;
        private const int MaxGrepLimit = 200;

        protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            var texts = SpecToolJson.Texts(arguments, "query");
            var pattern = SpecToolJson.String(arguments, "pattern");
            if ((texts is null) == (pattern is null))
            {
                return new ToolResult("spec_search needs exactly one of 'query' or 'pattern'.", IsError: true);
            }

            if (texts is not null)
            {
                foreach (var name in GrepOnlyArguments)
                {
                    if (SpecToolJson.Has(arguments, name))
                    {
                        return new ToolResult($"spec_search: '{name}' applies to 'pattern', not to 'query'.", IsError: true);
                    }
                }
            }

            var filter = new SpecSearchFilter(
                SpecToolJson.String(arguments, "type"),
                SpecToolJson.String(arguments, "tag"),
                SpecToolJson.String(arguments, "parent"),
                SpecToolJson.String(arguments, "dependsOn"));
            await RefreshAsync(graph, ct).ConfigureAwait(false);
            return texts is not null
                ? await SearchAsync(graph, texts, filter, arguments, ct).ConfigureAwait(false)
                : await GrepAsync(graph, pattern!, filter, arguments, ct).ConfigureAwait(false);
        }

        private static readonly string[] GrepOnlyArguments = ["regex", "ignoreCase", "offset"];

        private async Task<ToolResult> SearchAsync(
            SpecGraph graph,
            IReadOnlyList<string> texts,
            SpecSearchFilter filter,
            JsonElement arguments,
            CancellationToken ct)
        {
            var requested = SpecToolJson.Integer(arguments, "limit", DefaultSearchLimit);
            if (requested < 1)
            {
                return new ToolResult($"{Definition.Name}: 'limit' is {requested}; it must be at least 1.", IsError: true);
            }

            var limit = ToolNumber.Capped("limit", requested, MaxSearchLimit);
            var result = await graph.SearchAsync(new SpecSearchQuery(texts, limit.Value, filter), ct).ConfigureAwait(false);
            var payload = new Dictionary<string, object?>
            {
                ["total"] = result.Total,
                ["hits"] = result.Hits
                    .Select(static hit => (object?)new Dictionary<string, object?>
                    {
                        ["path"] = hit.Path,
                        ["line"] = hit.Line,
                        ["end_line"] = hit.EndLine,
                        ["id"] = hit.Id,
                        ["title"] = hit.Title,
                        ["type"] = hit.Type,
                        ["heading"] = hit.Heading,
                        ["snippet"] = hit.Snippet,
                        ["snippet_line"] = hit.SnippetLine,
                        ["matched"] = hit.Matched,
                        ["terms"] = hit.Terms,
                    })
                    .ToArray(),
            };
            if (limit.Note is { } note)
            {
                payload["note"] = note;
            }

            return Success(payload);
        }

        private async Task<ToolResult> GrepAsync(
            SpecGraph graph,
            string pattern,
            SpecSearchFilter filter,
            JsonElement arguments,
            CancellationToken ct)
        {
            var offset = SpecToolJson.Integer(arguments, "offset", 0);
            if (offset < 0)
            {
                return new ToolResult($"{Definition.Name}: 'offset' is {offset}; it must be at least 0.", IsError: true);
            }

            var requested = SpecToolJson.Integer(arguments, "limit", DefaultGrepLimit);
            if (requested < 1)
            {
                return new ToolResult($"{Definition.Name}: 'limit' is {requested}; it must be at least 1.", IsError: true);
            }

            var limit = ToolNumber.Capped("limit", requested, MaxGrepLimit);
            var result = await graph.GrepAsync(
                new SpecGrepQuery(
                    pattern,
                    SpecToolJson.Boolean(arguments, "regex", false),
                    SpecToolJson.Boolean(arguments, "ignoreCase", true),
                    limit.Value,
                    offset,
                    filter),
                ct).ConfigureAwait(false);
            var payload = new Dictionary<string, object?>
            {
                ["truncated"] = result.Truncated,
                ["matches"] = result.Matches
                    .Select(static match => (object?)new Dictionary<string, object?>
                    {
                        ["path"] = match.Path,
                        ["line"] = match.Line,
                        ["snippet"] = match.Snippet,
                    })
                    .ToArray(),
            };
            if (result.NextOffset is { } next)
            {
                payload["next_offset"] = next;
            }

            if (limit.Note is { } note)
            {
                payload["note"] = note;
            }

            return Success(payload);
        }
    }

    private sealed class SpecValidateTool(Func<string, SpecGraph> resolve) : SpecToolBase(
        resolve,
        "spec_validate",
        "Validate the active specs: duplicate ids, missing parents, dangling links, parent cycles, and rule ids in spec bodies "
        + "(`<spec-id>-<n>` prefix, unique numbers).",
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

    /// <summary>True when the argument is present and not null, so a caller can refuse an argument that does not apply.</summary>
    public static bool Has(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind != JsonValueKind.Null;

    /// <summary>
    /// A required argument that is one string or a non-empty array of strings (several phrasings of one question);
    /// null when the argument is absent, so the caller can tell "not given" from "given empty".
    /// </summary>
    public static IReadOnlyList<string>? Texts(JsonElement root, string name)
    {
        if (!Has(root, name))
        {
            return null;
        }

        var value = root.GetProperty(name);
        var texts = value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString() ?? string.Empty],
            JsonValueKind.Array => value.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String
                    ? item.GetString() ?? string.Empty
                    : throw new ArgumentException($"'{name}' must be a string or an array of strings."))
                .ToArray(),
            _ => throw new ArgumentException($"'{name}' must be a string or an array of strings."),
        };
        if (texts.All(static text => string.IsNullOrWhiteSpace(text)))
        {
            throw new ArgumentException($"'{name}' must not be empty.");
        }

        return texts;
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
        SpecIssueCode.MalformedRuleId => "malformed-rule-id",
        SpecIssueCode.DuplicateRuleId => "duplicate-rule-id",
        _ => "unknown",
    };

    public static Dictionary<string, object?> Describe(SpecNodeView view) => new()
    {
        ["id"] = view.Node.Id,
        ["type"] = view.Node.Type,
        ["title"] = view.Node.Title,
        ["status"] = SpecStatuses.Name(view.Node.Status),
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
