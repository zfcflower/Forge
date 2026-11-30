using Forge.Workspace;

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