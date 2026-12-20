using Forge.Abstractions;
using Forge.App.Localization;

namespace Forge.App.Approval;

/// <summary>
/// Typed access to <see cref="ExtensionsStrings"/>, plus the lookups that turn a tool side effect, a plugin status or an
/// extension kind into text. Kept in the approval layer so the localization table stays free of approval types.
/// </summary>
internal static class ApprovalText
{
    /// <summary>The side effect of a tool call as shown on the card and in the remembered rules list.</summary>
    public static string SideEffect(ToolSideEffect effect) =>
        Loc.Instance[effect switch
        {
            ToolSideEffect.ReadOnly => ExtensionsStrings.Keys.ExtensionsSideEffectReadOnly,
            ToolSideEffect.Write => ExtensionsStrings.Keys.ExtensionsSideEffectWrite,
            _ => ExtensionsStrings.Keys.ExtensionsSideEffectExecute,
        }];

    /// <summary>A <c>plugins.status</c> value as localized text; an unknown status stays visible instead of being hidden.</summary>
    public static string Status(string status) =>
        Loc.Instance[status switch
        {
            "Draft" => ExtensionsStrings.Keys.ExtensionsStatusDraft,
            "Approved" => ExtensionsStrings.Keys.ExtensionsStatusApproved,
            "Disabled" => ExtensionsStrings.Keys.ExtensionsStatusDisabled,
            "Uninstalled" => ExtensionsStrings.Keys.ExtensionsStatusUninstalled,
            "Pending" => ExtensionsStrings.Keys.ExtensionsStatusPending,
            _ => ExtensionsStrings.Keys.ExtensionsStatusUnknown,
        }];

    /// <summary>The extension kind as shown on the plugin card.</summary>
    public static string Kind(string _) => ExtensionsStrings.ExtensionsExtensionKindPlugin;
}
