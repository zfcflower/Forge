using Forge.App.Agents;

namespace Forge.App.Localization;

internal static partial class CompactionStrings
{
    /// <summary>Transcript notice: nothing could be compacted.</summary>
    public static LocText Nothing() => CompactionManualNothingText();

    public static LocText Busy() => CompactionManualBusyText();

    public static LocText Queued() => CompactionManualQueuedText();

    public static LocText Failed(string message) => CompactionManualFailedText(message);
}
