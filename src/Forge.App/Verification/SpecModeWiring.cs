using Forge.Abstractions;
using Forge.Workspace;

namespace Forge.App.Verification;

/// <summary>
/// The one wiring that delivers the verification mode to the model when a Spec is written or updated: the file writers
/// carry the mode note and the spec tools read the live workspace policy.
/// </summary>
internal static class SpecModeWiring
{
    private static readonly string[] ModeNoticeTools = ["write", "edit", "patch"];

    /// <summary>Wraps the file writers so a call that writes a Spec document appends the verification mode guidance.</summary>
    public static IReadOnlyList<ITool> WrapFileTools(
        IReadOnlyList<ITool> tools,
        Func<string, VerificationPolicy?> policyForWorkspace)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(policyForWorkspace);
        return
        [
            .. tools.Select(tool => ModeNoticeTools.Contains(tool.Definition.Name, StringComparer.Ordinal)
                ? (ITool)new SpecModeNoticeTool(tool, policyForWorkspace)
                : tool),
        ];
    }

    /// <summary>The spec tools whose results report the verification mode in force for the workspace they run in.</summary>
    public static SpecTools CreateSpecTools(Func<string, VerificationPolicy?> policyForWorkspace)
    {
        ArgumentNullException.ThrowIfNull(policyForWorkspace);
        return new SpecTools(policyForWorkspace);
    }
}
