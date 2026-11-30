#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class TreeMenuStrings
{
    /// <summary>Why an entry waits for a session: its title and its busy sources, one line.</summary>
    public static string Busy(string title, IReadOnlyList<string> reasons) =>
        LifecycleMenuReasonBusy(title, string.Join(LifecycleMenuReasonSeparator, reasons));

    public static string RenameBranchBusy(IReadOnlyList<string> reasons) =>
        LifecycleRenameBranchBusy(string.Join("\n", reasons.Select(static reason => "• " + reason)));

}