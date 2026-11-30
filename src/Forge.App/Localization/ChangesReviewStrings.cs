#nullable enable
using Forge.Workspace;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ChangesReviewStrings
{
    public static string RevertFailedKey(RevertOutcome outcome) => outcome switch
    {
        RevertOutcome.Unsupported => Keys.ChangesReviewRevertUnsupported,
        RevertOutcome.Missing => Keys.ChangesReviewRevertMissing,
        _ => Keys.ChangesReviewRevertFileChanged,
    };

}