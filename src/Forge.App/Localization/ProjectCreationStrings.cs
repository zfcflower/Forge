#nullable enable
using Forge.App.Services;
using Forge.Workspace;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ProjectCreationStrings
{
    /// <summary>The sentence for one refused name, in the order <see cref="ProjectNameProblem"/> checks.</summary>
    public static LocText NameProblem(ProjectNameProblem problem) => problem switch
    {
        ProjectNameProblem.Empty => ProjectCreateHintNameEmptyText(),
        ProjectNameProblem.InvalidCharacters => ProjectCreateHintNameInvalidText(),
        ProjectNameProblem.NotASegment => ProjectCreateHintNameNotSegmentText(),
        ProjectNameProblem.TooLong => ProjectCreateHintNameTooLongText(),
        ProjectNameProblem.TrailingDotOrSpace => ProjectCreateHintNameTrailingText(),
        ProjectNameProblem.ReservedName => ProjectCreateHintNameReservedText(),
        ProjectNameProblem.Exists => ProjectCreateHintNameExistsText(),
        _ => ProjectCreateHintNameEmptyText(),
    };

    // ---------------------------------------------------------------- accessors: clone progress

    /// <summary>The localized name of one phase git reports; the progress line is built from these.</summary>
    public static string PhaseName(GitClonePhase phase) => phase switch
    {
        GitClonePhase.Connecting => ProjectCreatePhaseConnecting,
        GitClonePhase.Enumerating => ProjectCreatePhaseEnumerating,
        GitClonePhase.Counting => ProjectCreatePhaseCounting,
        GitClonePhase.Compressing => ProjectCreatePhaseCompressing,
        GitClonePhase.Receiving => ProjectCreatePhaseReceiving,
        GitClonePhase.Resolving => ProjectCreatePhaseResolving,
        GitClonePhase.Updating => ProjectCreatePhaseUpdating,
        _ => ProjectCreatePhaseReceiving,
    };

    /// <summary>
    /// One progress line: the localized phase, its own percentage and git's detail when it printed either
    /// ("Receiving objects 47% · 3.82 MiB/s"), the phase alone when it printed neither.
    /// </summary>
    public static string ProgressLine(GitCloneProgress progress)
    {
        var phase = PhaseName(progress.Phase);
        if (progress.Percent is not { } percent)
        {
            return progress.Detail.Length == 0 ? phase : ProjectCreateProgressDetail(phase, progress.Detail);
        }

        return progress.Detail.Length == 0
            ? ProjectCreateProgressPercent(phase, TextFormat.Number(percent))
            : ProjectCreateProgressPercentDetail(phase, TextFormat.Number(percent), progress.Detail);
    }

}