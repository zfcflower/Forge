#nullable enable
using Forge.App.Agents;
using System.Runtime.CompilerServices;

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
        _ => ResourcesPromptsRendering,
    };

}