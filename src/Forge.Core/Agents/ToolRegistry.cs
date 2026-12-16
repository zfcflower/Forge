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
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(hidden);
        this.hidden = [.. hidden];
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
        Definitions = Array.ConvertAll(ordered, static tool => tool.Definition);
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
    /// Tools visible to one agent: its definition's allow-list (null means everything) minus the sub-agent
    /// tools once the depth limit is reached. Only the root agent (<paramref name="isRoot"/>) may see the extension tools:
    /// for any sub-agent they are dropped even when the allow-list is null or names them.
    /// <para><c>message_session</c> is the other way round: only the root and the sessions the user drives
    /// (<paramref name="canMessage"/>) may see it, and a model-spawned child drops it even when its allow-list names it - the
    /// model's only channel to a user session is the user's own <c>@</c> mention.</para>
    /// <para>An allow-list never strips <see cref="HarnessRetrievalTools"/>: the loop itself writes calls to two of them into the
    /// context (a spilled result's <c>read_artifact</c>, a moved-out result's or a folded turn's <c>read_session</c>), and a next
    /// step the agent cannot call is a cut with no way back; the search rides along because a sub-agent's kind is resumable and it
    /// has to find ranges it was not handed. <c>ask_user</c> follows the same set as
    /// <c>message_session</c>: the root and the sessions the user drives hold it (someone is there to answer), and a model-spawned
    /// child does not - nobody is in front of the window, so its blocker belongs in the report to its caller. <c>set_title</c> is
    /// the exception on that side: every agent names itself - root, user-driven session and model-spawned child alike - so it is
    /// allow-list-proof like the retrieval pointers. A session the user drives
    /// (<paramref name="userSession"/>) also keeps <c>todo</c> and <c>git_commit</c>: the checklist is how the work
    /// is shown to them, and its work is its own to commit. The root holds <c>git_commit</c> too,
    /// and only over the paths its own turns changed, so a session without a checklist can still land its work; a model-spawned
    /// child never holds it - its work is committed by the session that dispatched it.</para>
    /// </summary>
    public ToolRegistry Select(
        IReadOnlyList<string>? toolNames,
        bool canSpawn,
        IReadOnlyList<string> subAgentTools,
        bool isRoot = true,
        bool canMessage = false,
        bool userSession = false,
        bool leaf = false)
    {
        // A leaf is the deepest sub-agent: it cannot spawn and its work is one bounded task, so it keeps the pointers the loop
        // writes but not the searches that would turn it into a second investigator.
        var retrieval = leaf ? PointerRetrievalTools : HarnessRetrievalTools;
        var selected = new List<ITool>(Tools.Count);
        if (toolNames is null)
        {
            foreach (var tool in Tools)
            {
                if ((leaf ? !IsSearchRetrieval(tool.Definition.Name) : true)
                    && (canSpawn || !IsSubAgentTool(tool, subAgentTools))
                    && (isRoot || !IsExtensionTool(tool.Definition.Name))
                    && (canMessage || !IsSessionMessageTool(tool.Definition.Name))
                    && (isRoot || userSession || !IsAskUserTool(tool.Definition.Name))
                    && (isRoot || userSession || !IsCommitTool(tool.Definition.Name)))
                {
                    selected.Add(tool);
                }
            }
        }
        else
        {
            var allowed = new HashSet<string>(toolNames, StringComparer.Ordinal);
            if (canSpawn)
            {
                // The spawn and control tools ride along with any allow-list while spawning is possible; adding them to the
                // set (rather than appending afterwards) keeps every tool at its position in this registry's order.
                allowed.UnionWith(subAgentTools);
            }

            if (canMessage)
            {
                // The same rule for the delivery tool: a session kind's whitelist is about its own work, not about the one
                // constant channel the root and the sessions the user drives always hold.
                allowed.Add(SessionReplies.ToolName);
            }

            allowed.UnionWith(retrieval);
            // Every agent names itself: like the retrieval tools this one is allow-list-proof. A child's own label for what it is
            // doing is what its tab, its tree row and the finished menu read, so a definition's list narrows the work and never
            // the name it reports under.
            allowed.Add(SetTitleTool.Name);
            if (leaf)
            {
                // An allow-list may name a search tool; a leaf does not get it either way. The rule is about the tree's shape, not
                // about who wrote the list.
                allowed.ExceptWith(SearchRetrievalTools);
            }
            if (userSession)
            {
                allowed.UnionWith(UserSessionTools);
            }

            if (isRoot)
            {
                // The root commits through the same tool, over its own turns' paths; it holds no checklist of its own to ride
                // with it. Like the retrieval tools this is allow-list-proof: the root is always the session in front of the
                // user with a worktree to commit into, so a list that names other tools narrows the work, not the commit.
                allowed.Add(GitToolNames.Commit);
            }

            foreach (var tool in Tools)
            {
                var name = tool.Definition.Name;
                if (allowed.Contains(name) && (canSpawn || !IsSubAgentTool(tool, subAgentTools))
                    && (isRoot || !IsExtensionTool(name))
                    && (canMessage || !IsSessionMessageTool(name))
                    && (isRoot || userSession || !IsAskUserTool(name))
                    && (isRoot || userSession || !IsCommitTool(name)))
                {
                    selected.Add(tool);
                }
            }
        }

        return Place(selected);
    }

    /// <summary>
    /// The registry one agent gets from the tools it holds: when it holds <c>run_code</c>, the published script-only tools it
    /// holds are callable but not offered (they are reached through scripts); otherwise every held tool is offered. Holding
    /// is never changed here - only what the model is shown - so the agent's allow-list stays the one boundary.
    /// </summary>
    private ToolRegistry Place(List<ITool> selected)
    {
        if (scriptOnly.Count == 0 || !selected.Exists(static tool => tool.Definition.Name == ScriptToolName))
        {
            return new ToolRegistry(selected, hidden, preserveOrder: true);
        }

        var offered = new List<ITool>(selected.Count);
        var inScripts = new List<ITool>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in selected)
        {
            if (scriptOnly.Contains(tool.Definition.Name))
            {
                inScripts.Add(tool);
                names.Add(tool.Definition.Name);
            }
            else
            {
                offered.Add(tool);
            }
        }

        return new ToolRegistry(offered, [.. hidden, .. inScripts], preserveOrder: true) { scriptOnly = names, Scripted = inScripts };
    }

    /// <summary>The published registry with the names an agent holding <c>run_code</c> reaches only through scripts.</summary>
    internal ToolRegistry WithScriptOnly(IReadOnlySet<string> names)
    {
        scriptOnly = names;
        return this;
    }

    /// <summary>
    /// The tools a session's own past is reached with; every allow-list keeps them. Three of them are where the loop's own notes
    /// point (a spilled result's <c>read_artifact</c>, a moved-out result's <c>read_session</c> note at its seq, a folded turn's
    /// <c>read_session</c> note at its turn range) - a next step the agent cannot call is a cut with no way back. The search is
    /// here for the other half of the same need: a sub-agent is not a one-shot answer. Its kind can be resumed by id and it works
    /// across turns, so it also has to find a turn or message whose range it does not yet know. Stripping it would leave discovery
    /// to the root and force the child to guess numbers. The deepest sub-agent keeps the pointers only: it is a leaf of the tree,
    /// cannot spawn, and its work is one bounded task handed to it by its parent - see <see cref="PointerRetrievalTools"/>.
    /// </summary>
    public static IReadOnlyList<string> HarnessRetrievalTools { get; } =
        [ReadArtifactTool.Name, ReadSessionTool.Name, SearchSessionTool.Name];

    /// <summary>
    /// The retrieval tools the loop itself writes calls to. They are kept on every allow-list at every depth, because a next step
    /// the agent cannot call is a cut with no way back; the search is the one a leaf does without.
    /// </summary>
    public static IReadOnlyList<string> PointerRetrievalTools { get; } =
        [ReadArtifactTool.Name, ReadSessionTool.Name];

    /// <summary>The search a leaf drops. Named apart so an explicit allow-list naming it is filtered too, not only spared
    /// the automatic addition.</summary>
    public static IReadOnlyList<string> SearchRetrievalTools { get; } =
        [SearchSessionTool.Name];

    /// <summary>
    /// What a session the user drives keeps on top of its kind's allow-list: a kind's whitelist is about its work in a
    /// sub-agent row, not about a conversation the user opened, typed into and sees as a tab. Review comment tools ride along
    /// too so a user-driven agent session can inspect and resolve review comments routed to it.
    /// </summary>
    private const string ReviewCommentsToolName = "review_comments";
    private const string ReviewCommentResolveToolName = "review_comment_resolve";

    private static readonly string[] UserSessionTools =
    [
        AskUserTool.Name,
        TodoTool.Name,
        GitToolNames.Commit,
        ReviewCommentsToolName,
        ReviewCommentResolveToolName,
    ];

    /// <summary>
    /// Tools only the holders of a user-facing conversation may be offered, allow-list included: <c>ask_user</c> blocks its turn
    /// until a person answers, and a model-spawned child has nobody in front of the window - it reports the blocker to its caller
    /// instead. <c>set_title</c> is not here: every agent names itself, through the window its own first turn opens.
    /// </summary>
    private static bool IsAskUserTool(string name) =>
        string.Equals(name, AskUserTool.Name, StringComparison.Ordinal);

    /// <summary>
    /// <c>git_commit</c> commits only the calling session's own turns' paths, so it belongs to the sessions that own their work:
    /// the root and the sessions the user drives. A model-spawned child shares its parent's worktree, and the session that
    /// dispatched it owns those changes, so the child loses the tool even when the registry holds it and an allow-list names it.
    /// </summary>
    private static bool IsCommitTool(string name) =>
        string.Equals(name, GitToolNames.Commit, StringComparison.Ordinal);

    private static bool IsExtensionTool(string name) =>
        name is ExtensionToolNames.List or ExtensionToolNames.Stage or ExtensionToolNames.Manage;

    private static bool IsSessionMessageTool(string name) =>
        string.Equals(name, SessionReplies.ToolName, StringComparison.Ordinal);

    /// <summary>The two tools a leaf does without: they would make it a second investigator instead of the one task it was given.</summary>
    private static bool IsSearchRetrieval(string name) => SearchRetrievalTools.Contains(name, StringComparer.Ordinal);

    private static bool IsSubAgentTool(ITool tool, IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            if (string.Equals(tool.Definition.Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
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
    /// <summary>
    /// Names an agent holding <c>run_code</c> is offered only inside scripts (empty: every held tool is offered directly). The
    /// host decides it - empty whenever scripts cannot run - and the surface applies it per agent in
    /// <see cref="ToolRegistry.Select"/>.
    /// </summary>
    public IReadOnlySet<string> ScriptOnly { get; init; } = new HashSet<string>(StringComparer.Ordinal);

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
    private IReadOnlySet<string> scriptOnly = new HashSet<string>(StringComparer.Ordinal);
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

    /// <summary>Publishes a new external tool set split into its three segments, with the names it offers in scripts alone.</summary>
    public void ReplaceExternal(ExternalTools tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        Replace(tools.Fixed, tools.Conditional, tools.Outside, tools.ScriptOnly);
    }

    /// <summary>
    /// Publishes a new external tool set split by segment: <paramref name="fixedTools"/> are always present (appended after the
    /// Core built-ins in the order given), <paramref name="conditionalTools"/> exist only while a condition holds, and
    /// <paramref name="externalTools"/> come from outside the product (plugins, MCP). The last two segments are sorted by name:
    /// they are assembled from data, so only their set is meaningful.
    /// </summary>
    public void ReplaceExternal(IEnumerable<ITool> fixedTools, IEnumerable<ITool> conditionalTools, IEnumerable<ITool> externalTools) =>
        Replace(fixedTools, conditionalTools, externalTools, scriptOnlyNames: null);

    /// <summary>The segments and the script-only names are published under one lock, so two concurrent replacements can never
    /// leave one's tools live with the other's placement.</summary>
    private void Replace(
        IEnumerable<ITool> fixedTools,
        IEnumerable<ITool> conditionalTools,
        IEnumerable<ITool> externalTools,
        IReadOnlySet<string>? scriptOnlyNames)
    {
        ArgumentNullException.ThrowIfNull(fixedTools);
        ArgumentNullException.ThrowIfNull(conditionalTools);
        ArgumentNullException.ThrowIfNull(externalTools);
        var first = Filter(fixedTools);
        var second = Filter(conditionalTools);
        var third = Filter(externalTools);
        lock (publishGate)
        {
            if (scriptOnlyNames is not null)
            {
                scriptOnly = scriptOnlyNames;
            }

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

    // Caller holds publishGate.
    private void Publish()
    {
        var merged = new List<ITool>(builtIns.Tools.Count + externalFixed.Length + externalConditional.Length + externalOther.Length);
        AddEnabled(merged, sortedByName: false, builtIns.Tools, externalFixed);
        AddEnabled(merged, sortedByName: true, externalConditional);
        AddEnabled(merged, sortedByName: true, externalOther);
        Volatile.Write(
            ref current,
            new ToolSet(unchecked(current.Version + 1), new ToolRegistry(merged, hidden, preserveOrder: true).WithScriptOnly(scriptOnly)));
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
