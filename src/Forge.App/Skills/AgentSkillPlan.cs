using Forge.Abstractions;

namespace Forge.App.Skills;

/// <summary>
/// The skills one agent kind gets by default. Only the Worker implements and runs something, so it is the only kind that
/// needs a playbook it has to look up: <c>codemode</c> (how to string tool calls into one script) and
/// <c>csharp-file-apps</c> (how to write and run a one-file C# program). Every other kind reads and judges, its role text
/// already says how, and every extra index line lengthens the prefix of every spawn.
/// <para>Code defaults may name <b>product</b> skills only (<see cref="BuiltInSkills.All"/>): a name that is not shipped
/// would be a dead default for every user, since a repository's <c>.github/skills</c> is not a source. A guard test checks
/// that invariant.</para>
/// </summary>
internal static class AgentSkillPlan
{
    /// <summary>The Worker's default set, by product skill name.</summary>
    public static IReadOnlyList<string> Worker { get; } = ["codemode", "csharp-file-apps"];

    /// <summary>The default set of a kind: empty unless the kind is one the code names.</summary>
    public static IReadOnlyList<string> Default(string? kind) =>
        string.Equals(kind, "Worker", StringComparison.OrdinalIgnoreCase) ? Worker : [];

    /// <summary>
    /// The set of <paramref name="kind"/>: the user's entry when the table has one (possibly empty), the code default
    /// otherwise.
    /// </summary>
    public static IReadOnlyList<string> Resolve(string? kind, IReadOnlyList<string>? entries) =>
        SkillSettings.SetEntries(entries, kind) ?? Default(kind);

    /// <summary>Whether a name is one the product ships; the invariant every default above has to satisfy.</summary>
    public static bool IsProductSkill(string name)
    {
        foreach (var skill in BuiltInSkills.All)
        {
            if (string.Equals(skill.Name, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
