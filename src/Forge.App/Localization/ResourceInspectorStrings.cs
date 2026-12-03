using Forge.App.Agents;

namespace Forge.App.Localization;

internal static partial class ResourceInspectorStrings
{
    /// <summary>"3 个自动化 Agent 运行中": the button's tooltip while any runs.</summary>
    public static string ButtonRunningTooltip(int running) =>
        ResourcesButtonRunningTooltip(TextFormat.Number(running));

    /// <summary>The row name of one prompt source in the prompt table.</summary>
    public static string PromptSource(PromptUsageKind kind) => kind switch
    {
        PromptUsageKind.System => ResourcesPromptsSystem,
        PromptUsageKind.UserAgents => ResourcesPromptsUserAgents,
        PromptUsageKind.WorkspaceAgents => ResourcesPromptsWorkspaceAgents,
        PromptUsageKind.Skills => ResourcesPromptsSkills,
        PromptUsageKind.Role => ResourcesPromptsRoleName,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "A prompt source added to the enum must be mapped here explicitly."),
    };

    /// <summary>"角色 · Scout": the row that stands for one agent's own definition text.</summary>
    public static string PromptRoleLabel(string agent) => ResourcesPromptsRole(agent);

    /// <summary>"3 个技能": how many skills the index row expands into.</summary>
    public static string SkillsCount(int count) => ResourcesPromptsSkillCount(count);

}