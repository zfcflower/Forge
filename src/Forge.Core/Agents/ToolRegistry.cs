using Forge.Abstractions;
using Forge.Core.Tools;

namespace Forge.Core.Agents;

/// <summary>
/// The tools the host owns, keyed by name. By default sorted ordinally so two agents with the same definition send
/// byte-identical tool definitions and keep hitting the same prompt cache entry; <see cref="ToolSurface"/> builds its own
/// order (three segments, each sorted) and hands it over with <c>preserveOrder</c>, which keeps the given order.
/// </summary>
public sealed class ToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, ITool> byName;
    private readonly ITool[] hidden;
    private IReadOnlySet<string> scriptOnly = EmptyNames;
    private readonly IReadOnlySet<string> externalNames;

    /// <summary>The name of the script tool, the one entry a script-only tool is offered through.</summary>
    public const string ScriptToolName = "run_code";

    private static readonly IReadOnlySet<string> EmptyNames = new HashSet<string>(StringComparer.Ordinal);

    public ToolRegistry(IEnumerable<ITool> tools)
        : this(tools, preserveOrder: false)
    {
    }

    /// <param name="tools">The tools; for a repeated name the last one wins.</param>
    /// <param name="preserveOrder">True keeps the order of <paramref name="tools"/> (a repeated name stays at its first position); false sorts by name.</param>
    public ToolRegistry(IEnumerable<ITool> tools, bool preserveOrder)
        : this(tools, [], preserveOrder)
    {
    }

    /// <param name="tools">The tools the model is offered; for a repeated name the last one wins.</param>
    /// <param name="hidden">
    /// Tools that are callable but never offered: they resolve by name and are left out of <see cref="Definitions"/>. A tool the
    /// model has no business calling yet must still answer if it does - a receipt exchange it copies out of its own history is
    /// exactly that, and "unknown tool" would teach it nothing.
    /// </param>
    /// <param name="preserveOrder">True keeps the order of <paramref name="tools"/> (a repeated name stays at its first position); false sorts by name.</param>
    public ToolRegistry(IEnumerable<ITool> tools, IEnumerable<ITool> hidden, bool preserveOrder)
        : this(tools, hidden, preserveOrder, runCodeCatalog: null, externalNames: null)
    {
    }

    internal ToolRegistry(IEnumerable<ITool> tools, IEnumerable<ITool> hidden, bool preserveOrder, IReadOnlySet<string> externalNames)
        : this(tools, hidden, preserveOrder, runCodeCatalog: null, externalNames)
    {
    }

    private ToolRegistry(IEnumerable<ITool> tools, IEnumerable<ITool> hidden, bool preserveOrder, string? runCodeCatalog, IReadOnlySet<string>? externalNames)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(hidden);
        this.hidden = [.. hidden];
        this.externalNames = externalNames ?? EmptyNames;
        byName = new Dictionary<string, ITool>(StringComparer.Ordinal);
        var firstSeen = new List<string>();
        foreach (var tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            var name = tool.Definition.Name;
            if (byName.ContainsKey(name) is false)
            {
                firstSeen.Add(name);
            }

            byName[name] = tool;
        }

        var ordered = new ITool[firstSeen.Count];
        for (var index = 0; index < ordered.Length; index++)
        {
            ordered[index] = byName[firstSeen[index]];
        }

        if (!preserveOrder)
        {
            Array.Sort(ordered, static (left, right) => string.CompareOrdinal(left.Definition.Name, right.Definition.Name));
        }

        Tools = ordered;
        Definitions = Array.ConvertAll(
            ordered,
            tool => string.Equals(tool.Definition.Name, ScriptToolName, StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(runCodeCatalog)
                ? new ToolDefinition(
                    tool.Definition.Name,
                    tool.Definition.Description + "\n\n" + runCodeCatalog,
                    tool.Definition.InputSchemaJson)
                : tool.Definition);
        foreach (var tool in this.hidden)
        {
            byName[tool.Definition.Name] = tool;
        }
    }

    public IReadOnlyList<ITool> Tools { get; }

    /// <summary>
    /// The tools this registry holds (they resolve by name) but offers only inside <c>run_code</c>, in the order they were
    /// selected. <see cref="Select"/> fills it for an agent that holds the script tool; the published registry and every agent
    /// without <c>run_code</c> leave it empty, so "held" and "in context" are told apart per agent.
    /// </summary>
    public IReadOnlyList<ITool> Scripted { get; private set; } = [];

    public IReadOnlyList<ToolDefinition> Definitions { get; }

    public bool TryGet(string name, out ITool tool) => byName.TryGetValue(name, out tool!);

    /// <summary>
    /// True when this agent holds <paramref name="name"/> but is offered it only inside <c>run_code</c>: it resolves (a script's
    /// inner call is held-checked against this registry) and is not in <see cref="Definitions"/>. The loop answers a direct
    /// call of such a tool with the way to make it, rather than running a call the model built without the tool's definition.
    /// </summary>
    public bool IsScriptOnly(string name) => scriptOnly.Contains(name);

    /// <summary>
    /// The tools one agent is offered: OpenCode's <c>Tool.snapshot</c>. The effective policy is the agent's permissions
    /// followed by the session-layer rules (harness pointers, root conversation tools, depth limit); a tool is hidden when
    /// the policy denies its permission action or model policy hides it. When the caller holds <c>run_code</c>, every held
    /// tool that is not direct-only is moved into the script catalog (<see cref="Scripted"/>) and left out of
    /// <see cref="Definitions"/>; a caller without <c>run_code</c> (or when its policy denies <c>execute</c>) keeps every
    /// held tool direct, exactly as OpenCode falls back when Code Mode is unavailable. <paramref name="scriptVisible"/>
    /// is the user's visible-tools list: a tool it excludes stays on the direct surface instead of entering the script
    /// catalog.
    /// </summary>
    public ToolRegistry Select(
        ToolPermissions? permissions,
        ModelSettings? model,
        bool canSpawn,
        bool isRoot = true,
        Func<string, bool>? scriptVisible = null)
    {
        var policy = (permissions ?? ToolPermissions.AllowAll).Override(ToolExposure.SessionRules(canSpawn, isRoot));
        var holdsScriptTool = false;
        foreach (var tool in Tools)
        {
            if (string.Equals(tool.Definition.Name, ScriptToolName, StringComparison.Ordinal))
            {
                holdsScriptTool = true;
                break;
            }
        }

        var codeModeAvailable = !policy.IsDenied(ToolPermissions.PermissionAction(ScriptToolName)) && holdsScriptTool;
        var selected = new List<ITool>(Tools.Count);
        foreach (var tool in Tools)
        {
            var name = tool.Definition.Name;
            if (ToolExposure.IsModelHidden(name, model)
                || policy.IsDenied(ToolPermissions.PermissionAction(name)))
            {
                continue;
            }

            selected.Add(tool);
        }

        if (!codeModeAvailable || !selected.Exists(static tool => tool.Definition.Name == ScriptToolName))
        {
            return new ToolRegistry(selected, hidden, preserveOrder: true, externalNames);
        }

        var offered = new List<ITool>(selected.Count);
        var inScripts = new List<ITool>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in selected)
        {
            var name = tool.Definition.Name;
            if (ToolExposure.IsScriptable(name) && (scriptVisible?.Invoke(name) ?? true))
            {
                inScripts.Add(tool);
                names.Add(name);
            }
            else
            {
                offered.Add(tool);
            }
        }

        return new ToolRegistry(
            offered,
            [.. hidden, .. inScripts],
            preserveOrder: true,
            runCodeCatalog: ToolExposure.BuildScriptCatalog(inScripts, externalNames),
            externalNames: externalNames)
        {
            scriptOnly = names,
            Scripted = inScripts,
        };
    }

    /// <summary>
    /// The tools a session's own past is reached with; every permission policy keeps them. <c>session_read</c> is where a
    /// receipt points; <c>session_search</c> is how an agent discovers a message from another session or an earlier point in
    /// its own history.
    /// </summary>
    public static IReadOnlyList<string> HarnessRetrievalTools { get; } =
        [SessionReadTool.Name, SessionSearchTool.Name];

    /// <summary>
    /// The background-work control tool: every agent that can start a background job keeps the handle to cancel it,
    /// whatever its permissions say.
    /// </summary>
    public static IReadOnlyList<string> HarnessBackgroundTools { get; } = [CancelTool.Name];
}

/// <summary>
/// The tools a host supplies besides Core's own, grouped by how stable their presence is, because the group decides the
/// position in the tool array (and so how much of the prompt cache a change costs): <see cref="Fixed"/> tools are always
/// there, <see cref="Conditional"/> built-ins exist only while a condition holds, <see cref="Outside"/> tools come from
/// outside the product (plugins, MCP servers). The surface keeps <see cref="Fixed"/> in the order it is given (an authored
/// list, appended after Core's own) and sorts the other two groups by name; the groups are never merged.
/// </summary>
public sealed record ExternalTools(IReadOnlyList<ITool> Fixed, IReadOnlyList<ITool> Conditional, IReadOnlyList<ITool> Outside)
{
    /// <summary>Every tool, the groups one after the other.</summary>
    public IReadOnlyList<ITool> All => [.. Fixed, .. Conditional, .. Outside];
}

/// <summary>
/// An immutable pair of a published tool registry and the version it was published under; agents read both together so
/// they can never mix a new version with an old registry.
/// </summary>
internal sealed record ToolSet(int Version, ToolRegistry Tools);

/// <summary>
/// The live tool set of one host: the built-in tools, which never change, plus the externally supplied tools, which
/// <see cref="AgentHost.ReplaceExternalTools"/> swaps at any time, minus the names the user switched off
/// (<see cref="SetDisabled"/>). Readers take one immutable snapshot, so no lock is needed on the hot path;
/// <see cref="Version"/> changes exactly when <see cref="Tools"/> is replaced, which lets each run reuse its selected
/// registry (and its byte-identical definitions) until the set really changed. Built-in tools always win: an external tool
/// with the name of a built-in tool is dropped, never registered next to it. A disabled name is filtered from both halves,
/// so a switched-off tool is neither offered to the model nor callable through the host router.
/// </summary>
public sealed class ToolSurface
{
    private readonly ToolRegistry builtIns;
    private readonly IReadOnlyList<ITool> hidden;
    private readonly HashSet<string> builtInNames;
    private readonly Lock publishGate = new();
    private ToolSet current;
    private ITool[] externalFixed = [];
    private ITool[] externalConditional = [];
    private ITool[] externalOther = [];
    private HashSet<string> disabled = new(StringComparer.Ordinal);

    /// <param name="builtIns">The tools the model is offered.</param>
    /// <param name="hidden">Tools that are callable but never offered to the model (see <see cref="ToolRegistry"/>).</param>
    public ToolSurface(IEnumerable<ITool> builtIns, IEnumerable<ITool>? hidden = null)
    {
        ArgumentNullException.ThrowIfNull(builtIns);
        this.hidden = hidden is null ? [] : [.. hidden];
        builtInNames = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<ITool>();
        foreach (var tool in builtIns)
        {
            ArgumentNullException.ThrowIfNull(tool);
            if (builtInNames.Add(tool.Definition.Name))
            {
                list.Add(tool);
            }
        }

        this.builtIns = new ToolRegistry(list, this.hidden, preserveOrder: true);
        current = new ToolSet(0, this.builtIns);
    }

    /// <summary>
    /// Current tool set, deduplicated and without disabled names, in three segments that are never re-sorted together: the
    /// fixed tools (Core's built-ins plus the host's always-present ones, in declaration order), then the conditional
    /// built-ins (present only while their condition holds, by name), then the external tools (plugins, MCP, by name). A change
    /// in a later segment leaves every earlier tool definition where it was, so it only breaks the prompt cache from its own
    /// position on. The first segment is an authored list rather than an assembled one, so its declaration order is what the
    /// model reads — and it never changes at runtime, which is what keeps the prefix byte-stable just the same.
    /// </summary>
    public ToolRegistry Tools => Volatile.Read(ref current).Tools;

    /// <summary>Version of the current tool set, starting at 0; compare it to detect that <see cref="Tools"/> was replaced.</summary>
    public int Version => Volatile.Read(ref current).Version;

    internal ToolSet Current => Volatile.Read(ref current);

    /// <summary>The Core built-in tools of this host, including disabled ones; the resource window sizes the ones a session registered.</summary>
    public IReadOnlyList<ITool> BuiltIns => builtIns.Tools;

    /// <summary>The tools last published through <c>ReplaceExternal</c> (built-in names already dropped), including disabled ones.</summary>
    public IReadOnlyList<ITool> External
    {
        get
        {
            lock (publishGate)
            {
                return [.. externalFixed, .. externalConditional, .. externalOther];
            }
        }
    }

    /// <summary>
    /// Publishes a new external tool set, all of it in the conditional segment; safe to call from any thread. Built-ins stay
    /// and shadow an external tool of the same name. A replacement always publishes a new version, so the next model request
    /// re-selects even when the names happen to be unchanged.
    /// </summary>
    public void ReplaceExternal(IEnumerable<ITool> tools) => ReplaceExternal([], tools, []);

    /// <summary>Publishes a new external tool set split into its three segments.</summary>
    public void ReplaceExternal(ExternalTools tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        Replace(tools.Fixed, tools.Conditional, tools.Outside);
    }

    /// <summary>
    /// Publishes a new external tool set split by segment: <paramref name="fixedTools"/> are always present (appended after the
    /// Core built-ins in the order given), <paramref name="conditionalTools"/> exist only while a condition holds, and
    /// <paramref name="externalTools"/> come from outside the product (plugins, MCP). The last two segments are sorted by name:
    /// they are assembled from data, so only their set is meaningful.
    /// </summary>
    public void ReplaceExternal(IEnumerable<ITool> fixedTools, IEnumerable<ITool> conditionalTools, IEnumerable<ITool> externalTools) =>
        Replace(fixedTools, conditionalTools, externalTools);

    /// <summary>The three segments are published under one lock, so two concurrent replacements can never mix two surfaces.</summary>
    private void Replace(
        IEnumerable<ITool> fixedTools,
        IEnumerable<ITool> conditionalTools,
        IEnumerable<ITool> externalTools)
    {
        ArgumentNullException.ThrowIfNull(fixedTools);
        ArgumentNullException.ThrowIfNull(conditionalTools);
        ArgumentNullException.ThrowIfNull(externalTools);
        var first = Filter(fixedTools);
        var second = Filter(conditionalTools);
        var third = Filter(externalTools);
        lock (publishGate)
        {
            externalFixed = first;
            externalConditional = second;
            externalOther = third;
            Publish();
        }
    }

    private ITool[] Filter(IEnumerable<ITool> tools)
    {
        var list = new List<ITool>();
        foreach (var tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            if (!builtInNames.Contains(tool.Definition.Name))
            {
                list.Add(tool);
            }
        }

        return [.. list];
    }

    /// <summary>
    /// Switches the named tools off (and every other name back on). Publishes a new version only when the effective set
    /// changed, so re-applying the same setting before every turn costs nothing and never breaks the prompt cache. Unknown
    /// names are kept: a tool registered later under that name starts disabled.
    /// </summary>
    public void SetDisabled(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        var next = new HashSet<string>(names, StringComparer.Ordinal);
        lock (publishGate)
        {
            if (next.SetEquals(disabled))
            {
                return;
            }

            disabled = next;
            Publish();
        }
    }

    /// <summary>Republishes the current tool set after a built-in tool changed its definition (description or schema).</summary>
    internal void RefreshDefinitions()
    {
        lock (publishGate)
        {
            Publish();
        }
    }

    // Caller holds publishGate.
    private void Publish()
    {
        var merged = new List<ITool>(builtIns.Tools.Count + externalFixed.Length + externalConditional.Length + externalOther.Length);
        AddEnabled(merged, sortedByName: false, builtIns.Tools, externalFixed);
        AddEnabled(merged, sortedByName: true, externalConditional);
        AddEnabled(merged, sortedByName: true, externalOther);
        var externalNames = new HashSet<string>(externalOther.Length, StringComparer.Ordinal);
        foreach (var tool in externalOther)
        {
            var name = tool.Definition.Name;
            if (!string.Equals(name, "mcp_resource", StringComparison.Ordinal))
            {
                externalNames.Add(name);
            }
        }

        Volatile.Write(
            ref current,
            new ToolSet(unchecked(current.Version + 1), new ToolRegistry(merged, hidden, preserveOrder: true, externalNames)));
    }

    /// <summary>
    /// Appends the enabled tools of the given sources to <paramref name="into"/> as one segment. <paramref name="sortedByName"/>
    /// makes a segment's bytes independent of the order its tools arrived in (those segments are assembled from data, so only
    /// the set is meaningful); the first segment keeps the declaration order of an authored list.
    /// </summary>
    private void AddEnabled(List<ITool> into, bool sortedByName, params IReadOnlyList<ITool>[] sources)
    {
        var start = into.Count;
        foreach (var source in sources)
        {
            foreach (var tool in source)
            {
                if (!disabled.Contains(tool.Definition.Name))
                {
                    into.Add(tool);
                }
            }
        }

        if (sortedByName)
        {
            into.Sort(start, into.Count - start, SegmentOrder.Instance);
        }
    }

    private sealed class SegmentOrder : IComparer<ITool>
    {
        public static readonly SegmentOrder Instance = new();

        public int Compare(ITool? left, ITool? right) =>
            string.CompareOrdinal(left!.Definition.Name, right!.Definition.Name);
    }
}
