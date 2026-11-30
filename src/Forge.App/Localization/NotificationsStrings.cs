#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class NotificationsStrings
{
    /// <summary>A terminal process ended on its own, with its exit code.</summary>
    public static LocText TerminalExited(string command, int exitCode) =>
        NotificationsBodyTerminalExitedText(command, TextFormat.Id(exitCode));

}