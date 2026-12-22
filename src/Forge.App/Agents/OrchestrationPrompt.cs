using System.Text;
using Forge.Abstractions;
using Forge.App.Services;
using Forge.Core.Agents;

namespace Forge.App.Agents;

/// <summary>One skill's line in the index, and the file it came from.</summary>
internal sealed record OrchestrationSkillLine(string Name, string Path, SkillScope Scope, string IndexText);

/// <summary>
/// The orchestration block split into the pieces it is composed of, so a reader can size and link each part instead of
/// only the whole. <see cref="Text"/> is exactly <see cref="Lead"/> + every skill's line + <see cref="Tail"/>.
/// <paramref name="Routed"/> says whether <see cref="Tail"/> carries the routing rule (a root's block) or is just the
/// closing tag (a kind's bare index); the window names the framework part after it.
/// </summary>
internal sealed record OrchestrationBreakdown(
    string Text,
    string Lead,
    string Tail,
    IReadOnlyList<OrchestrationSkillLine> Skills,
    bool Routed = false)
{
    public static OrchestrationBreakdown Empty { get; } = new(string.Empty, string.Empty, string.Empty, []);
}

/// <summary>
/// The default orchestration's prompt text: the index of the skills this session can load and the per-task routing rule
/// that sends new work through them. It is appended to the <b>root</b> agent's role text, never to the system layer: the
/// system layer is shared by the whole agent tree, and a sub-agent handed one scoped task by its parent must not stop to
/// choose a workflow or interview the user about it.
/// <para>
/// The text is a pure function of the discovered skills, so the same catalog always produces the same bytes and the
/// cached prompt prefix stays stable. Only names and descriptions go in: a skill's body is loaded on demand with the
/// <c>skill</c> tool, so the prefix does not carry every playbook.
/// </para>
/// </summary>
internal static class OrchestrationPrompt
{
    /// <summary>
    /// The always-on TODO rule a root that holds the todo tools is given (ThinkRail's pi-todos section): what the shared
    /// list is, that a loose item is promoted before work, and when to read the todos skill and lay out a plan. The skill
    /// carries how to work with the list; this block only makes the model aware of it.
    /// </summary>
    public const string TodoRule =
        "This chat has a shared TODO list — your live plan for the conversation, which the user edits too.\n"
        + "A pending loose item already in that list is promoted into its own group when you take it into work, regardless of size.\n"
        + "When the user asks for a plan or new work needs at least three substantive execution steps, read the todos skill, create a concise plan once the task is understood enough to plan, and keep it current.";

    /// <summary>The skill that routes one piece of work; without it there is nothing to route with.</summary>
    public const string RouterSkillName = "choosing-a-workflow";

    private const string Header =
        """
        <skills>
        Skills are playbooks you load with the skill tool ({"name": "<name>"}). Available here:
        """;

    private const string Routing =
        """
        </skills>

        <workflow-routing>
        - If the user message opens with `<orchestration>`, follow that per-message directive instead of routing.
        - If resuming work already inside an active workflow, continue that workflow without re-routing.
        - For pure questions, read-only lookups, explanations, or greetings where nothing user-visible changes, answer directly without loading `choosing-a-workflow`.
        - Otherwise, for each new task that may change code, tests, specs, or PRs, load the `choosing-a-workflow` skill before any other tool call and follow its route.
        - Load the `todos` skill before creating, updating, or completing plan steps.
        </workflow-routing>
        """;

    /// <summary>The closing tag of the index block on its own: what a kind's role carries instead of the routing rule.</summary>
    private const string Close = "</skills>";

    /// <summary>
    /// The block to append to the root agent's role, or an empty string when there is nothing to inject (no skills
    /// discovered, or no router among them). Skill names are listed in the catalog's own order, which is ordinal.
    /// </summary>
    public static string Build(IReadOnlyList<SlashEntry> skills) => Describe(skills).Text;

    /// <summary>
    /// The block together with the pieces it was composed from: the fixed lead (the <c>&lt;skills&gt;</c> header), the
    /// routing tail, and one line per skill. The resource window sizes and links them one by one, so the row it heads and
    /// its breakdown are the same text split up, never two renderings that can drift.
    /// </summary>
    public static OrchestrationBreakdown Describe(IReadOnlyList<SlashEntry> skills)
    {
        ArgumentNullException.ThrowIfNull(skills);

        var (lines, index, router) = IndexLines(skills);
        return lines.Count == 0 || !router
            ? OrchestrationBreakdown.Empty
            : new OrchestrationBreakdown(Header + "\n\n" + index + Routing, Header + "\n\n", Routing, lines, Routed: true);
    }

    /// <summary>
    /// The skill index alone - the <c>&lt;skills&gt;</c> block with its closing tag and no routing rule - for an agent kind's
    /// role (<see cref="SkillSnapshot.Decorate"/>). Empty when the set is empty. The block is assembled from the same parts
    /// as <see cref="Describe"/>, so an index line reads the same in a root's role and a sub-agent's.
    /// </summary>
    public static string SkillIndex(IReadOnlyList<SlashEntry> skills) => KindIndex(skills).Text;

    /// <summary>
    /// The same index block split into the pieces it is composed of: the header, the closing tag as the tail, and one line per
    /// skill. A kind's index goes into its role (<see cref="SkillSnapshot.Decorate"/>) and the resource window lists what that
    /// role carries, so the row it heads and its breakdown are one text split up rather than two renderings that can drift.
    /// </summary>
    public static OrchestrationBreakdown KindIndex(IReadOnlyList<SlashEntry> skills)
    {
        ArgumentNullException.ThrowIfNull(skills);

        var (lines, index, _) = IndexLines(skills);
        return lines.Count == 0
            ? OrchestrationBreakdown.Empty
            : new OrchestrationBreakdown(Header + "\n\n" + index + Close, Header + "\n\n", Close, lines);
    }

    /// <summary>One line per skill, in the catalog's own order, together with the rendering and whether a router is among them.</summary>
    private static (List<OrchestrationSkillLine> Lines, string Index, bool Router) IndexLines(IReadOnlyList<SlashEntry> skills)
    {
        var router = false;
        var index = new StringBuilder(256);
        var lines = new List<OrchestrationSkillLine>(skills.Count);
        foreach (var skill in skills)
        {
            if (!skill.IsSkill)
            {
                continue;
            }

            router |= string.Equals(skill.Name, RouterSkillName, StringComparison.OrdinalIgnoreCase);
            var line = new StringBuilder(64 + skill.Name.Length + skill.Description.Length);
            line.Append("- ").Append(skill.Name);
            if (!string.Equals(skill.Id, skill.Name, StringComparison.Ordinal))
            {
                // The display name is the skill's to reword; the folder id is what the skill tool resolves and what two
                // skills that display the same name apart. Shown only when it differs, so an ordinary skill's line is stable.
                line.Append(" [id: ").Append(skill.Id).Append(']');
            }

            if (skill.Description.Length > 0)
            {
                line.Append(" — ").Append(skill.Description);
            }

            line.Append('\n');
            var text = line.ToString();
            index.Append(text);
            lines.Add(new OrchestrationSkillLine(skill.Name, skill.Path, skill.Scope, text));
        }

        return (lines, index.ToString(), router);
    }

    /// <summary>
    /// Whether <paramref name="definition"/> can load skills at all: an agent kind with an explicit permission policy that
    /// leaves the <c>skill</c> tool out is told nothing about skills, so it is never pointed at a tool it cannot call.
    /// </summary>
    public static bool CanLoadSkills(AgentDefinition? definition) =>
        definition?.Permissions is not { } permissions
        || !permissions.IsDenied(ToolPermissions.PermissionAction(SkillTool.Name));

    /// <summary>
    /// Whether <paramref name="definition"/> holds the todo tools the TODO rule names: an agent kind whose permission
    /// policy leaves <c>skill</c> or <c>todo_list</c> out cannot act on the rule (it points at the todos skill and the
    /// shared plan), so it is never given it.
    /// </summary>
    public static bool CanUseTodos(AgentDefinition? definition) =>
        CanLoadSkills(definition)
        && (definition?.Permissions is not { } permissions
            || !permissions.IsDenied(ToolPermissions.PermissionAction(TodoListTool.Name)));

    /// <summary>
    /// Whether <paramref name="definition"/> holds the model-side step-review entry: it can use the todo plan and
    /// <c>spawn_agent</c> is not denied by its permission policy.
    /// </summary>
    public static bool CanReviewSteps(AgentDefinition? definition) =>
        CanUseTodos(definition)
        && (definition?.Permissions is not { } permissions
            || !permissions.IsDenied(ToolPermissions.PermissionAction(SpawnAgentTool.Name)));
}