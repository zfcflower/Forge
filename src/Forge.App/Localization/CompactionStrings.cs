using Forge.App.Agents;

namespace Forge.App.Localization;

internal static partial class CompactionStrings
{
    /// <summary>Transcript notice: nothing could be compacted.</summary>
    public static LocText Nothing() => CompactionManualNothingText();

    public static LocText Failed(string message) => CompactionManualFailedText(message);

    /// <summary>The interruption sentence a cancelled manual compaction reports.</summary>
    public static string InterruptedMessage() => CompactionManualInterrupted;

    /// <summary>The title of a compaction row: a provider-native window says so, a summary says Compaction.</summary>
    public static string RowTitle(bool provider) => provider ? CompactionRowProvider : CompactionRowTitle;

    /// <summary>The compaction request's own spend beside its title, the provider's input and output tokens.</summary>
    public static string RowUsage(string input, string output) => CompactionRowUsage(input, output);
}
