using Forge.App.Agents;

namespace Forge.App.Localization;

internal static partial class CompactionStrings
{
    public static LocText Failed(string message) => CompactionManualFailedText(message);

    /// <summary>The interruption sentence a cancelled manual compaction reports.</summary>
    public static string InterruptedMessage() => CompactionManualInterrupted;

    /// <summary>The title of a compaction row: a provider-native window says so, a summary says Compaction.</summary>
    public static string RowTitle(bool provider) => provider ? CompactionRowProvider : CompactionRowTitle;

    /// <summary>The compaction request's own spend beside its title, the provider's input and output tokens.</summary>
    public static string RowUsage(string input, string output) => CompactionRowUsage(input, output);

    /// <summary>The divider's label: where in the transcript the context was compacted.</summary>
    public static string MarkerTitle() => CompactionMarkerTitle;

    /// <summary>The retain boundary's label: from this row down the history is still sent as it was.</summary>
    public static string KeepBoundary() => CompactionKeepBoundary;

    /// <summary>A checkpoint a later compaction replaced: a quiet secondary row, no boundary.</summary>
    public static string SupersededTitle() => CompactionRowSuperseded;

    /// <summary>A compaction that failed: nothing was compacted.</summary>
    public static string FailedTitle() => CompactionRowFailed;

    /// <summary>A compaction an interruption settled: nothing was compacted.</summary>
    public static string InterruptedTitle() => CompactionRowInterrupted;

    /// <summary>The heading of the summary the divider folds.</summary>
    public static string SummaryHeading() => CompactionSummaryHeading;
}
