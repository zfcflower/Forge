using System.Text.Json;
using Forge.Abstractions;
using Forge.IO.Tools;

namespace Forge.Workspace;

/// <summary>
/// The spec-graph tool surface: get, graph, search, edit and validate. Each call resolves a <see cref="SpecGraph"/> for the
/// tool context's working directory, refreshing the index first so the model never reads a stale tree.
/// </summary>
public sealed class SpecTools
{
    private readonly Func<string, SpecGraph> resolve;
    private readonly Func<string, VerificationPolicy?>? policyFor;

    public SpecTools()
        : this(CreateCachingFactory(), null)
    {
    }

    /// <summary>
    /// The tools over graphs that walk with <paramref name="ignoredDirectories"/> on top of each workspace's own
    /// <c>.gitignore</c> - the same preference the file and search tools take, so neither surface disagrees about what is
    /// part of the project.
    /// </summary>
    public SpecTools(IReadOnlyList<string> ignoredDirectories)
        : this(CreateCachingFactory(ignoredDirectories), null)
    {
    }

    public SpecTools(SpecGraph graph)
        : this(FixedFactory(graph), null)
    {
    }

    public SpecTools(Func<string, SpecGraph> graphFactory)
        : this(graphFactory, null)
    {
    }

    /// <summary>A surface over the default workspace graphs that reports the verification mode in force for each working directory.</summary>
    public SpecTools(Func<string, VerificationPolicy?> policyForWorkspace)
        : this(CreateCachingFactory(), policyForWorkspace)
    {
    }

    public SpecTools(SpecGraph graph, Func<string, VerificationPolicy?> policyForWorkspace)
        : this(FixedFactory(graph), policyForWorkspace)
    {
    }

    /// <summary>The full surface; <paramref name="policyForWorkspace"/> is null when the host wires no verification policy.</summary>
    public SpecTools(Func<string, SpecGraph> graphFactory, Func<string, VerificationPolicy?>? policyForWorkspace)
    {
        ArgumentNullException.ThrowIfNull(graphFactory);
        resolve = graphFactory;
        policyFor = policyForWorkspace;

        Get = new SpecGetTool(graphFactory);
        Graph = new SpecGraphTool(graphFactory);
        Search = new SpecSearchTool(graphFactory);
        Edit = new SpecEditTool(graphFactory, policyFor);
        Validate = new SpecValidateTool(graphFactory, policyFor);

        All = [Get, Graph, Search, Validate, Edit];
    }

    public ITool Get { get; }

    public ITool Graph { get; }

    public ITool Search { get; }

    public ITool Validate { get; }

    public ITool Edit { get; }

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
        /// <summary>The arguments this tool declares, read once from its own schema: an argument outside it is refused, never ignored.</summary>
        private readonly ToolArguments declared = ToolArguments.FromSchema(schema);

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
                return new ToolResult(ToolArgumentError.NotJson(Definition.Name, exception.Message), IsError: true);
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return new ToolResult(
                        ToolArgumentError.NotAnObject(Definition.Name, ToolArgumentError.KindOf(document.RootElement.ValueKind)),
                        IsError: true);
                }

                if (declared.UnknownProperty(document.RootElement, Definition.Name) is { } unknown)
                {
                    return new ToolResult(unknown, IsError: true);
                }

                try
                {
                    return await InvokeCoreAsync(document.RootElement, resolve(context.WorkingDirectory), ct).ConfigureAwait(false);
                }
                catch (ToolArgumentException exception)
                {
                    var text = exception.Fault switch
                    {
                        ToolArgumentFault.Missing => ToolArgumentError.RequiredArgument(Definition.Name, exception.Parameter!),
                        ToolArgumentFault.WrongType => ToolArgumentError.WrongType(Definition.Name, exception.Parameter!, exception.Received!),
                        _ => ToolArgumentError.Refusal(Definition.Name, exception.Message),
                    };
                    return new ToolResult(text, IsError: true);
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
                return new ToolResult(
                    ToolArgumentError.Refusal(Definition.Name, "spec_get needs exactly one of 'id' or 'path'."),
                    IsError: true);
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
        {"type":"object","properties":{"id":{"type":"string","description":"Starting spec id."},"direction":{"type":"string","enum":["subtree","ancestors","neighbors"],"description":"Traversal direction (default subtree)."},"edge":{"type":"string","enum":["parent","depends-on","references","implements"],"description":"Edge kind for neighbors (default depends-on)."},"depth":{"type":"integer","description":"Hops to expand (default 1, max 10).","minimum":1}},"required":["id"],"additionalProperties":false}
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
                var other => throw new ToolArgumentException($"Unknown direction '{other}'; expected subtree, ancestors or neighbors."),
            };
            var edge = SpecToolJson.ParseEdge(SpecToolJson.String(arguments, "edge")) ?? SpecEdgeKind.DependsOn;
            // Below 1 is a malformed call (the general numeric rule); above the ceiling is a budget, clamped and reported.
            var requestedDepth = SpecToolJson.Integer(arguments, "depth", 1);
            if (requestedDepth < 1)
            {
                return new ToolResult(
                    ToolArgumentError.Refusal(Definition.Name, $"'depth' is {requestedDepth}; it must be at least 1."),
                    IsError: true);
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
                return new ToolResult(
                    ToolArgumentError.Refusal(Definition.Name, "spec_search needs exactly one of 'query' or 'pattern'."),
                    IsError: true);
            }

            if (texts is not null)
            {
                foreach (var name in GrepOnlyArguments)
                {
                    if (SpecToolJson.Has(arguments, name))
                    {
                        return new ToolResult(
                            ToolArgumentError.Refusal(Definition.Name, $"'{name}' applies to 'pattern', not to 'query'."),
                            IsError: true);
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
                return new ToolResult(
                    ToolArgumentError.Refusal(Definition.Name, $"'limit' is {requested}; it must be at least 1."), IsError: true);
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
                return new ToolResult(
                    ToolArgumentError.Refusal(Definition.Name, $"'offset' is {offset}; it must be at least 0."), IsError: true);
            }

            var requested = SpecToolJson.Integer(arguments, "limit", DefaultGrepLimit);
            if (requested < 1)
            {
                return new ToolResult(
                    ToolArgumentError.Refusal(Definition.Name, $"'limit' is {requested}; it must be at least 1."), IsError: true);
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

    private sealed class SpecEditTool(Func<string, SpecGraph> resolve, Func<string, VerificationPolicy?>? policyFor) : SpecToolBase(
        resolve,
        "spec_edit",
        "Create, update or delete a spec. `create` writes a new spec file from its frontmatter plus a heading-only body stub for "
        + "its `type` (fails when the file exists or the id is in use, whatever its status); it always writes a status line "
        + "(default draft). `update` edits frontmatter only — "
        + "`set` scalars, `remove` fields, `addList`/`removeList` list entries; `set: {\"id\": …}` renames the spec and rewrites "
        + "every `<old-id>-<n>` citation (spec bodies, tests, sources) and link to the new id. `delete` removes the file and "
        + "reports its rule ids still cited elsewhere. Write prose with `write`/`edit`.",
        """
        {"type":"object","properties":{"action":{"type":"string","enum":["create","update","delete"],"description":"What to do."},"id":{"type":"string","description":"Spec id: the spec to update or delete, or the id of the new spec for `create`."},"path":{"type":"string","description":"`create`: workspace-relative path of the new spec file, ending in .md (e.g. src/Foo/SPEC.md)."},"type":{"type":"string","description":"`create`: spec type (goal-and-requirements, architecture-design, module-design, submodule-design, task-spec)."},"title":{"type":"string","description":"`create`: human-readable title."},"status":{"type":"string","enum":["draft","active","deprecated"],"description":"`create`: lifecycle status (default draft)."},"parent":{"type":"string","description":"`create`: parent spec id."},"dependsOn":{"type":"array","items":{"type":"string"},"description":"`create`: depends-on link ids."},"references":{"type":"array","items":{"type":"string"},"description":"`create`: references link ids."},"implements":{"type":"array","items":{"type":"string"},"description":"`create`: implements link ids."},"tags":{"type":"array","items":{"type":"string"},"description":"`create`: tags."},"set":{"type":"object","additionalProperties":{"type":"string"},"description":"`update`: scalar frontmatter fields to set or overwrite (title, status, parent, id); list fields go through addList/removeList."},"remove":{"type":"array","items":{"type":"string"},"description":"`update`: frontmatter field names to remove."},"addList":{"type":"object","additionalProperties":{"type":"array","items":{"type":"string"}},"description":"`update`: entries to add to list fields (depends-on, references, implements, tags, paths)."},"removeList":{"type":"object","additionalProperties":{"type":"array","items":{"type":"string"}},"description":"`update`: entries to drop from list fields."}},"required":["action"],"additionalProperties":false}
        """,
        ToolSideEffect.Write)
    {
        private const string ActionCreate = "create";
        private const string ActionUpdate = "update";
        private const string ActionDelete = "delete";

        /// <summary>
        /// The properties one action reads. A property the call carries under another action would be silently dropped, so
        /// it is refused instead - a model writing <c>{"action":"update","status":"active"}</c> must learn that <c>status</c>
        /// is create-only (updates go through <c>set</c>).
        /// </summary>
        private static readonly (string Name, string Owner)[] ScopedProperties =
        [
            ("path", ActionCreate), ("type", ActionCreate), ("title", ActionCreate), ("status", ActionCreate),
            ("parent", ActionCreate), ("dependsOn", ActionCreate), ("references", ActionCreate),
            ("implements", ActionCreate), ("tags", ActionCreate),
            ("set", ActionUpdate), ("remove", ActionUpdate), ("addList", ActionUpdate), ("removeList", ActionUpdate),
        ];

        protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            var action = SpecToolJson.String(arguments, "action");
            if (Misplaced(action, arguments) is { } misplaced)
            {
                return new ToolResult(ToolArgumentError.Refusal(Definition.Name, misplaced), IsError: true);
            }

            return action switch
            {
                ActionCreate => await CreateAsync(arguments, graph, ct).ConfigureAwait(false),
                ActionUpdate => await UpdateAsync(arguments, graph, ct).ConfigureAwait(false),
                ActionDelete => await DeleteAsync(arguments, graph, ct).ConfigureAwait(false),
                _ => new ToolResult(
                    ToolArgumentError.Refusal(Definition.Name, "'action' must be create, update or delete."), IsError: true),
            };
        }

        /// <summary>Why a property does not belong to this action, or null when every property the call carries applies.</summary>
        private static string? Misplaced(string? action, JsonElement arguments)
        {
            if (action is not (ActionCreate or ActionUpdate or ActionDelete))
            {
                return null;
            }

            foreach (var (name, owner) in ScopedProperties)
            {
                if (owner != action && arguments.TryGetProperty(name, out _))
                {
                    return $"'{name}' applies to `{owner}` only.";
                }
            }

            return null;
        }

        private async Task<ToolResult> CreateAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            var id = RequiredString(arguments, "id")!;
            var type = RequiredString(arguments, "type")!;
            var title = RequiredString(arguments, "title")!;
            var path = RequiredString(arguments, "path")!;
            var status = SpecToolJson.String(arguments, "status") ?? "draft";
            if (StatusError(status) is { } statusError)
            {
                return new ToolResult(ToolArgumentError.Refusal(Definition.Name, statusError), IsError: true);
            }

            if (!TryResolveNewSpecPath(graph, path, out var relative, out var full, out var pathError))
            {
                return new ToolResult(ToolArgumentError.Refusal(Definition.Name, pathError), IsError: true);
            }

            if (File.Exists(full) || Directory.Exists(full))
            {
                return new ToolResult($"{Definition.Name}: '{relative}' already exists.", IsError: true);
            }

            await RefreshAsync(graph, ct).ConfigureAwait(false);
            if (await HasIdAsync(graph, id, ct).ConfigureAwait(false))
            {
                return new ToolResult($"{Definition.Name}: spec id '{id}' is already in use.", IsError: true);
            }

            var fields = new List<SpecField>
            {
                new(SpecFrontmatter.IdField, [id]),
                new(SpecFrontmatter.TypeField, [type]),
                new(SpecFrontmatter.StatusField, [status]),
            };

            fields.Add(new SpecField(SpecFrontmatter.TitleField, [title]));
            if (SpecToolJson.String(arguments, "parent") is { } parent)
            {
                fields.Add(new SpecField(SpecFrontmatter.ParentField, [parent]));
            }

            AddListField(fields, arguments, "dependsOn", SpecFrontmatter.DependsOnField);
            AddListField(fields, arguments, "references", SpecFrontmatter.ReferencesField);
            AddListField(fields, arguments, "implements", SpecFrontmatter.ImplementsField);
            AddListField(fields, arguments, "tags", SpecFrontmatter.TagsField);

            var text = SpecFrontmatter.Serialize(fields) + "\n" + Scaffold(type);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllTextAsync(full, text, ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new ToolResult($"{Definition.Name}: failed to write '{relative}': {exception.Message}", IsError: true);
            }

            await graph.RefreshAsync(force: true, ct).ConfigureAwait(false);
            var created = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["path"] = relative,
                ["status"] = SpecStatuses.Name(SpecStatuses.Parse(status)),
            };
            SpecToolJson.AddModeNote(created, graph, policyFor);
            return Success(created);
        }

        private async Task<ToolResult> UpdateAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            var id = RequiredString(arguments, "id")!;
            var set = new Dictionary<string, string>(SpecToolJson.Map(arguments, "set"), StringComparer.Ordinal);
            var remove = SpecToolJson.Strings(arguments, "remove").Select(SpecToolJson.NormalizeName).ToArray();
            var addList = SpecToolJson.ListMap(arguments, "addList");
            var removeList = SpecToolJson.ListMap(arguments, "removeList");
            if (set.Count == 0 && remove.Length == 0 && addList.Count == 0 && removeList.Count == 0)
            {
                return new ToolResult(
                    ToolArgumentError.Refusal(
                        Definition.Name,
                        "'update' needs at least one of 'set', 'remove', 'addList' or 'removeList'."),
                    IsError: true);
            }

            foreach (var name in remove)
            {
                if (name is SpecFrontmatter.IdField or SpecFrontmatter.TypeField)
                {
                    return new ToolResult(
                        ToolArgumentError.Refusal(Definition.Name, $"'{name}' cannot be removed; a spec needs its id and type."),
                        IsError: true);
                }
            }

            foreach (var name in set.Keys)
            {
                if (SpecFrontmatter.IsListField(name))
                {
                    return new ToolResult(
                        ToolArgumentError.Refusal(
                            Definition.Name,
                            $"'{name}' is a list field; edit it with 'addList' or 'removeList'."),
                        IsError: true);
                }
            }

            foreach (var name in addList.Keys.Concat(removeList.Keys))
            {
                if (!SpecFrontmatter.IsListField(name))
                {
                    return new ToolResult(
                        ToolArgumentError.Refusal(Definition.Name, $"'{name}' is not a list field; set it with 'set'."),
                        IsError: true);
                }
            }

            if (NormalizeSet(set) is { } setError)
            {
                return new ToolResult(ToolArgumentError.Refusal(Definition.Name, setError), IsError: true);
            }

            await RefreshAsync(graph, ct).ConfigureAwait(false);
            var view = await graph.GetAsync(id, ct).ConfigureAwait(false);
            if (view is null)
            {
                return new ToolResult($"No spec with id '{id}' exists in '{graph.WorkspaceRoot}'.", IsError: true);
            }

            foreach (var name in addList.Keys.Concat(removeList.Keys))
            {
                if (view.Frontmatter.Field(name)?.RawText is not null)
                {
                    return new ToolResult(
                        $"{Definition.Name}: '{name}' is written in a form this tool cannot rewrite; edit that field with 'edit'.",
                        IsError: true);
                }
            }

            var renamed = set.GetValueOrDefault(SpecFrontmatter.IdField);
            var isRename = renamed is not null && !string.Equals(renamed, id, StringComparison.Ordinal);
            if (isRename && await HasIdAsync(graph, renamed!, ct).ConfigureAwait(false))
            {
                return new ToolResult($"{Definition.Name}: spec id '{renamed}' is already in use.", IsError: true);
            }

            var full = Path.Combine(graph.WorkspaceRoot, view.Node.Path.Replace('/', Path.DirectorySeparatorChar));
            if (await SpecTextFile.ReadAsync(full, ct).ConfigureAwait(false) is not { } file)
            {
                return new ToolResult($"{Definition.Name}: '{view.Node.Path}' is not a readable UTF-8 text file.", IsError: true);
            }

            var updated = SpecFrontmatter.Update(file.Content, new SpecFrontmatterEdit(set, remove, addList, removeList));
            await SpecTextFile.WriteAsync(full, updated, file.HasBom, ct).ConfigureAwait(false);
            await graph.RefreshAsync(force: true, ct).ConfigureAwait(false);

            var payload = new Dictionary<string, object?>
            {
                ["id"] = renamed ?? id,
                ["path"] = view.Node.Path,
            };
            if (isRename)
            {
                var citations = await SpecCitations.RewriteAsync(graph, id, renamed!, ct).ConfigureAwait(false);
                var relinked = await RelinkAsync(graph, id, renamed!, ct).ConfigureAwait(false);
                await graph.RefreshAsync(force: true, ct).ConfigureAwait(false);
                payload["renamed_from"] = id;
                payload["rewritten"] = citations
                    .Select(static entry => (object?)new Dictionary<string, object?>
                    {
                        ["path"] = entry.Path,
                        ["citations"] = entry.Count,
                    })
                    .ToArray();
                payload["relinked"] = relinked;
            }

            SpecToolJson.AddModeNote(payload, graph, policyFor);
            return Success(payload);
        }

        private async Task<ToolResult> DeleteAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            var id = RequiredString(arguments, "id")!;
            await RefreshAsync(graph, ct).ConfigureAwait(false);
            var view = await graph.GetAsync(id, ct).ConfigureAwait(false);
            if (view is null)
            {
                return new ToolResult($"No spec with id '{id}' exists in '{graph.WorkspaceRoot}'.", IsError: true);
            }

            var full = Path.Combine(graph.WorkspaceRoot, view.Node.Path.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                File.Delete(full);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new ToolResult($"{Definition.Name}: failed to delete '{view.Node.Path}': {exception.Message}", IsError: true);
            }

            await graph.RefreshAsync(force: true, ct).ConfigureAwait(false);
            var ruleIds = SpecRules.Scan(view.Body).Select(static rule => rule.Id).Distinct(StringComparer.Ordinal).ToArray();
            var cited = await SpecCitations.FindAsync(graph, id, ruleIds, ct).ConfigureAwait(false);
            return Success(new Dictionary<string, object?>
            {
                ["id"] = id,
                ["path"] = view.Node.Path,
                ["still_cited"] = cited
                    .Select(static citation => (object?)new Dictionary<string, object?>
                    {
                        ["rule"] = citation.RuleId,
                        ["path"] = citation.Path,
                    })
                    .ToArray(),
            });
        }

        /// <summary>The heading-only body stub a new spec of this type starts with, so its sections are there to fill in.</summary>
        private static string Scaffold(string type) => type switch
        {
            "module-design" or "submodule-design" => "## Responsibility\n\n## Boundary\n",
            "architecture-design" => "## Drivers\n\n## Decisions\n\n## Invariants\n\n## Out of scope\n",
            "goal-and-requirements" => "## Goal\n\n## Scope\n",
            "task-spec" => "## Purpose\n\n## Open items\n",
            _ => string.Empty,
        };

        private static void AddListField(List<SpecField> fields, JsonElement arguments, string argument, string field)
        {
            if (SpecToolJson.Strings(arguments, argument) is { Count: > 0 } items)
            {
                fields.Add(new SpecField(field, items));
            }
        }

        /// <summary>The error for a <c>status</c> outside the lifecycle, or null when it names one of the three states.</summary>
        private static string? StatusError(string status) => status is "draft" or "active" or "deprecated"
            ? null
            : $"'status' is '{status}'; expected draft, active or deprecated.";

        /// <summary>
        /// Trims and checks the scalar fields <c>set</c> names the way <c>create</c> does, so an update cannot write a
        /// blank <c>id</c>/<c>type</c>/<c>title</c>/<c>parent</c> or a <c>status</c> outside the lifecycle into the file.
        /// Unknown fields pass through as given.
        /// </summary>
        private static string? NormalizeSet(Dictionary<string, string> set)
        {
            foreach (var name in NamedScalarFields)
            {
                if (!set.TryGetValue(name, out var value))
                {
                    continue;
                }

                var trimmed = value.Trim();
                if (trimmed.Length == 0)
                {
                    return $"'{name}' must not be empty.";
                }

                set[name] = trimmed;
            }

            return set.TryGetValue(SpecFrontmatter.StatusField, out var status) ? StatusError(status) : null;
        }

        private static readonly string[] NamedScalarFields =
        [
            SpecFrontmatter.IdField,
            SpecFrontmatter.TypeField,
            SpecFrontmatter.TitleField,
            SpecFrontmatter.StatusField,
            SpecFrontmatter.ParentField,
        ];

        private static async Task<bool> HasIdAsync(SpecGraph graph, string id, CancellationToken ct)
        {
            var all = await graph.ListAllAsync(ct).ConfigureAwait(false);
            return all.Any(summary => string.Equals(summary.Id, id, StringComparison.Ordinal));
        }

        /// <summary>
        /// Points other specs' links at the renamed id, so a rename leaves no dangling link behind. The renamed spec itself is
        /// already indexed under its new id by the time this runs.
        /// </summary>
        private static async Task<IReadOnlyList<string>> RelinkAsync(SpecGraph graph, string oldId, string newId, CancellationToken ct)
        {
            var relinked = new List<string>();
            foreach (var summary in await graph.ListAllAsync(ct).ConfigureAwait(false))
            {
                var other = await graph.GetAsync(summary.Id, ct).ConfigureAwait(false);
                if (other is null)
                {
                    continue;
                }

                var set = new Dictionary<string, string>(StringComparer.Ordinal);
                var addList = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                var removeList = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                if (string.Equals(other.Frontmatter.Parent, oldId, StringComparison.Ordinal))
                {
                    set[SpecFrontmatter.ParentField] = newId;
                }

                foreach (var (field, values) in LinkLists(other.Frontmatter))
                {
                    if (values.Contains(oldId, StringComparer.Ordinal))
                    {
                        addList[field] = [newId];
                        removeList[field] = [oldId];
                    }
                }

                if (set.Count == 0 && addList.Count == 0)
                {
                    continue;
                }

                var full = Path.Combine(graph.WorkspaceRoot, other.Node.Path.Replace('/', Path.DirectorySeparatorChar));
                if (await SpecTextFile.ReadAsync(full, ct).ConfigureAwait(false) is not { } file)
                {
                    continue;
                }

                var updated = SpecFrontmatter.Update(file.Content, new SpecFrontmatterEdit(set, null, addList, removeList));
                await SpecTextFile.WriteAsync(full, updated, file.HasBom, ct).ConfigureAwait(false);
                relinked.Add(other.Node.Path);
            }

            return relinked;
        }

        private static IEnumerable<(string Field, IReadOnlyList<string> Values)> LinkLists(SpecFrontmatter frontmatter)
        {
            yield return (SpecFrontmatter.DependsOnField, frontmatter.DependsOn);
            yield return (SpecFrontmatter.ReferencesField, frontmatter.References);
            yield return (SpecFrontmatter.ImplementsField, frontmatter.Implements);
        }

        /// <summary>
        /// Resolves the new spec's path: workspace-relative, ending in the spec extension, not ignored by the index and not
        /// reached through a link, so the file the tool writes is the file the index reads.
        /// </summary>
        private static bool TryResolveNewSpecPath(
            SpecGraph graph,
            string path,
            out string relative,
            out string full,
            out string error)
        {
            relative = string.Empty;
            full = string.Empty;
            error = string.Empty;
            var normalized = path.Replace('\\', '/').Trim();
            if (Path.IsPathRooted(normalized))
            {
                error = $"'{path}' must be workspace-relative, not absolute.";
                return false;
            }

            if (!normalized.EndsWith(graph.Extension, StringComparison.OrdinalIgnoreCase))
            {
                error = $"'{path}' must end in '{graph.Extension}'.";
                return false;
            }

            var segments = normalized.Split('/');
            if (segments.Any(static segment => segment is "" or "." or ".."))
            {
                error = $"'{path}' must stay inside the workspace '{graph.WorkspaceRoot}'.";
                return false;
            }

            full = Path.GetFullPath(Path.Combine(graph.WorkspaceRoot, normalized));
            if (!Forge.IO.WorkspacePath.IsUnder(full, graph.WorkspaceRoot))
            {
                error = $"'{path}' is outside the workspace '{graph.WorkspaceRoot}'.";
                return false;
            }

            for (var index = 0; index < segments.Length; index++)
            {
                if (graph.IsIgnored(string.Join('/', segments[..(index + 1)]), isDirectory: index < segments.Length - 1))
                {
                    error = $"'{path}' is ignored by the workspace's ignore rules, so the spec would not be indexed.";
                    return false;
                }
            }

            try
            {
                WorkspacePaths.EnsurePlainPathInside(graph.WorkspaceRoot, full);
            }
            catch (ArgumentException exception)
            {
                error = exception.Message;
                return false;
            }

            relative = graph.RelativePathOf(full);
            return true;
        }
    }

    private sealed class SpecValidateTool(Func<string, SpecGraph> resolve, Func<string, VerificationPolicy?>? policyFor) : SpecToolBase(
        resolve,
        "spec_validate",
        "Validate the specs: every spec's status line (`draft`, `active` or `deprecated`); and, for `active` specs only, "
        + "duplicate ids, missing parents, dangling links, parent cycles and rule ids in spec bodies (`<spec-id>-<n>` prefix, "
        + "unique numbers, valid tag). A draft's rules and links are not checked until it is active.",
        """{"type":"object","properties":{},"additionalProperties":false}""",
        ToolSideEffect.ReadOnly)
    {
        protected override async ValueTask<ToolResult> InvokeCoreAsync(JsonElement arguments, SpecGraph graph, CancellationToken ct)
        {
            await RefreshAsync(graph, ct).ConfigureAwait(false);
            var result = await graph.ValidateAsync(ct).ConfigureAwait(false);
            var payload = new Dictionary<string, object?>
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
            };
            SpecToolJson.AddModeNote(payload, graph, policyFor);
            return Success(payload);
        }
    }

}

internal static class SpecToolJson
{
    public static string Serialize(object payload) => JsonPayload.Serialize(payload);

    /// <summary>Adds the verification mode in force and its tag routing to a spec tool payload, when a policy is wired.</summary>
    public static void AddModeNote(
        Dictionary<string, object?> payload,
        SpecGraph graph,
        Func<string, VerificationPolicy?>? policyFor)
    {
        if (policyFor?.Invoke(graph.WorkspaceRoot) is not { } policy)
        {
            return;
        }

        payload["mode"] = VerificationModeGuide.Name(policy.Mode);
        payload["modeNote"] = VerificationModeGuide.Describe(policy.Mode);
    }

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

    public static string RequiredString(JsonElement root, string name) =>
        String(root, name) is { } value ? value : throw ToolArgumentException.Missing(name);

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
                    : throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(item.ValueKind)))
                .ToArray(),
            _ => throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind)),
        };
        if (texts.All(static text => string.IsNullOrWhiteSpace(text)))
        {
            throw new ToolArgumentException($"'{name}' must not be empty.");
        }

        return texts;
    }

    /// <summary>A string array argument; empty when absent, blank entries dropped.</summary>
    public static IReadOnlyList<string> Strings(JsonElement root, string name)
    {
        if (!Has(root, name))
        {
            return [];
        }

        var value = root.GetProperty(name);
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind));
        }

        return value.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString() ?? string.Empty
                : throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(item.ValueKind)))
            .Where(static text => !string.IsNullOrWhiteSpace(text))
            .ToArray();
    }

    /// <summary>An object of string values, keyed by frontmatter field name; empty when absent.</summary>
    public static IReadOnlyDictionary<string, string> Map(JsonElement root, string name)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in Properties(root, name, "an object of strings"))
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                throw new ToolArgumentException($"'{name}.{property.Name}' must be a string.");
            }

            map[NormalizeName(property.Name)] = property.Value.GetString() ?? string.Empty;
        }

        return map;
    }

    /// <summary>An object of string arrays, keyed by frontmatter field name; empty when absent.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ListMap(JsonElement root, string name)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var property in Properties(root, name, "an object of string arrays"))
        {
            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                throw new ToolArgumentException($"'{name}.{property.Name}' must be an array of strings.");
            }

            map[NormalizeName(property.Name)] = property.Value.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String
                    ? item.GetString() ?? string.Empty
                    : throw new ToolArgumentException($"'{name}.{property.Name}' must be an array of strings."))
                .Where(static text => !string.IsNullOrWhiteSpace(text))
                .ToArray();
        }

        return map;
    }

    private static IEnumerable<JsonProperty> Properties(JsonElement root, string name, string expected)
    {
        if (!Has(root, name))
        {
            yield break;
        }

        var value = root.GetProperty(name);
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new ToolArgumentException($"'{name}' must be {expected}.");
        }

        foreach (var property in value.EnumerateObject())
        {
            yield return property;
        }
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
            throw ToolArgumentException.WrongType(name, ToolArgumentError.KindOf(value.ValueKind));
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
        _ => throw new ToolArgumentException($"Unknown edge '{name}'."),
    };

    public static string EdgeName(SpecEdgeKind kind) => kind switch
    {
        SpecEdgeKind.Parent => "parent",
        SpecEdgeKind.DependsOn => "depends-on",
        SpecEdgeKind.References => "references",
        SpecEdgeKind.Implements => "implements",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown edge kind."),
    };

    public static string IssueCode(SpecIssueCode code) => code switch
    {
        SpecIssueCode.DuplicateId => "duplicate-id",
        SpecIssueCode.DanglingParent => "dangling-parent",
        SpecIssueCode.DanglingLink => "dangling-link",
        SpecIssueCode.ParentCycle => "parent-cycle",
        SpecIssueCode.MalformedRuleId => "malformed-rule-id",
        SpecIssueCode.DuplicateRuleId => "duplicate-rule-id",
        SpecIssueCode.MissingRuleTag => "missing-rule-tag",
        SpecIssueCode.InvalidRuleTag => "invalid-rule-tag",
        SpecIssueCode.MissingStatus => "missing-status",
        SpecIssueCode.InvalidStatus => "invalid-status",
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

    public static string NormalizeName(string name) => name.Replace('_', '-');
}
