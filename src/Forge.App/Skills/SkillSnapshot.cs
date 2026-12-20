using Forge.Abstractions;
using Forge.App.Agents;
using Forge.App.Services;

namespace Forge.App.Skills;

/// <summary>
/// What one agent host sees of the discovered skills, computed once when the host is built: every entry, this session's root
/// set, and each agent kind's set. The host's prompt prefix and its <c>skill</c> tool both read this one object, so the index
/// cannot list a skill the tool refuses, or the other way round.
/// <para>Every collection - the two root types and each agent kind - is a set of names in <c>skillSets</c>. An absent entry
/// takes that collection's default: a root sees every enabled skill, a kind gets <see cref="AgentSkillPlan.Default"/>. The
/// master switch (<c>skillsDisabled</c>) removes a name from every set.</para>
/// <para>Immutable after construction; a set is built on first use and cached, so a host that never spawns a kind never computes
/// its set.</para>
/// </summary>
internal sealed class SkillSnapshot
{
    private readonly SkillPreferences preferences;
    private readonly IReadOnlyList<SlashEntry> entered;
    private readonly bool mainRoot;
    private readonly Dictionary<string, IReadOnlyList<SlashEntry>> sets = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();

    public SkillSnapshot(SkillDiscovery discovery, SkillPreferences preferences, bool mainRoot)
    {
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(preferences);
        this.preferences = preferences;
        this.mainRoot = mainRoot;
        entered = discovery.Skills;
        RootSkills = Set(mainRoot ? SkillSettings.MainSet : SkillSettings.RegularSet, fallback: null);
    }

    /// <summary>An empty snapshot: no skills discovered, which is what a runtime without a workspace sees.</summary>
    public static SkillSnapshot Empty { get; } = new(SkillDiscovery.Empty, SkillPreferences.Default, mainRoot: false);

    /// <summary>The skills this root session may see: enabled and in its root collection.</summary>
    public IReadOnlyList<SlashEntry> RootSkills { get; }

    /// <summary>The set of one agent kind (null = the root): the root set for null, otherwise that kind's own set.</summary>
    public IReadOnlyList<SlashEntry> For(string? agentKind) =>
        agentKind is null ? RootSkills : OfKind(agentKind);

    /// <summary>
    /// The skills agent kind <paramref name="kind"/> may read: enabled, and named by the user's entry for that kind or by
    /// <see cref="AgentSkillPlan"/> when there is none.
    /// </summary>
    public IReadOnlyList<SlashEntry> OfKind(string kind) =>
        kind.Length == 0 ? [] : Set(kind, AgentSkillPlan.Default(kind));

    /// <summary>
    /// The definition an agent kind actually runs with: its tool list gains <c>skill</c> and its role gains the skill index
    /// when its set is not empty. A kind with no set comes back unchanged, byte for byte. The index carries no routing block:
    /// routing belongs to a root session, and a sub-agent handed one task must not stop to choose a workflow.
    /// </summary>
    public AgentDefinition Decorate(AgentDefinition definition) => Decorate(definition, out _);

    /// <summary>
    /// <see cref="Decorate(AgentDefinition)"/> together with the split of the index it appended (<see cref="OrchestrationPrompt.KindIndex"/>),
    /// so the one reader that has to list the index' parts - the resource window - reuses the split the decoration already
    /// built instead of assembling the same block a second time. The breakdown is empty when the definition came back
    /// unchanged.
    /// </summary>
    public AgentDefinition Decorate(AgentDefinition definition, out OrchestrationBreakdown index)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var set = OfKind(definition.Name);
        if (set.Count == 0)
        {
            index = OrchestrationBreakdown.Empty;
            return definition;
        }

        var permissions = definition.Permissions;
        if (permissions is not null && permissions.IsDenied(ToolPermissions.PermissionAction(SkillTool.Name)))
        {
            permissions = permissions.WithAllow(SkillTool.Name);
        }

        index = OrchestrationPrompt.KindIndex(set);
        return definition with
        {
            Permissions = permissions,
            Prompt = definition.Prompt.Length == 0 ? index.Text : definition.Prompt + "\n\n" + index.Text,
        };
    }

    /// <summary>
    /// Resolves <paramref name="name"/> for one caller: a root session (<paramref name="agentDepth"/> 0) reads its root set,
    /// anything deeper reads its kind's set. The argument is a skill's folder id first - the stable identity - and a display
    /// name only when it belongs to exactly one skill; two skills that display the same name are refused with their ids.
    /// On failure the result says why - ambiguous, switched off, wrong conversation type or wrong agent kind - and lists the
    /// ids that caller could in fact load.
    /// </summary>
    public bool TryResolve(string name, int agentDepth, string? agentName, out SlashEntry entry, out string reason)
    {
        var available = agentDepth == 0 ? RootSkills : OfKind(agentName ?? string.Empty);
        List<SlashEntry>? named = null;
        foreach (var candidate in available)
        {
            if (string.Equals(candidate.Id, name, StringComparison.OrdinalIgnoreCase))
            {
                entry = candidate;
                reason = string.Empty;
                return true;
            }

            if (string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                (named ??= []).Add(candidate);
            }
        }

        if (named is [{ } single])
        {
            entry = single;
            reason = string.Empty;
            return true;
        }

        entry = null!;
        if (named is not null)
        {
            var ids = new List<string>(named.Count);
            foreach (var candidate in named)
            {
                ids.Add(candidate.Id);
            }

            reason = $"Skill name '{name}' belongs to {named.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} skills; call it by id: {string.Join(", ", ids)}.";
            return false;
        }

        var known = Find(entered, name);
        if (known is null)
        {
            reason = Available(available, $"No skill named '{name}' is available.");
        }
        else if (!IsOn(known))
        {
            reason = Available(available, $"Skill '{known.Id}' is switched off.");
        }
        else if (agentDepth == 0)
        {
            reason = Available(available, $"Skill '{known.Id}' is not available in this conversation type.");
        }
        else
        {
            reason = Available(available, $"Skill '{known.Id}' is not available to this agent kind.");
        }

        return false;
    }

    /// <summary>The set of one collection; <paramref name="fallback"/> is its default when the table has no entry (null = all enabled).</summary>
    private IReadOnlyList<SlashEntry> Set(string key, IReadOnlyList<string>? fallback)
    {
        lock (gate)
        {
            if (sets.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        var names = SkillSettings.SetEntries(preferences.Sets, key) ?? fallback;
        var set = new List<SlashEntry>(names?.Count ?? entered.Count);
        foreach (var entry in entered)
        {
            if (IsOn(entry) && (names is null || Contains(names, entry.Id) || Contains(names, entry.Name)))
            {
                set.Add(entry);
            }
        }

        lock (gate)
        {
            sets[key] = set;
        }

        return set;
    }

    /// <summary>
    /// Whether a skill is switched on for every session type. The row names the skill by its folder id; a row written
    /// before the id was the key names its display name, so both are honoured.
    /// </summary>
    private bool IsOn(SlashEntry entry) =>
        !preferences.Disabled.Contains(entry.Id, StringComparer.Ordinal)
        && !preferences.Disabled.Contains(entry.Name, StringComparer.Ordinal);

    private static string Available(IReadOnlyList<SlashEntry> set, string lead)
    {
        if (set.Count == 0)
        {
            return lead + " No skill is available here.";
        }

        var ids = new List<string>(set.Count);
        foreach (var entry in set)
        {
            ids.Add(entry.Id);
        }

        return lead + " Available here: " + string.Join(", ", ids) + ".";
    }

    private static SlashEntry? Find(IReadOnlyList<SlashEntry> entries, string name)
    {
        foreach (var entry in entries)
        {
            if (string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private static bool Contains(IReadOnlyList<string> names, string name)
    {
        foreach (var candidate in names)
        {
            if (string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
