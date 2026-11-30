#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ProjectFlowStrings
{
    /// <summary>The failure line of a registration that threw; the reason is not translated.</summary>
    public static LocText AddFailed(string reason) => ProjectFlowAddFailedText(LocText.Literal(reason));

}