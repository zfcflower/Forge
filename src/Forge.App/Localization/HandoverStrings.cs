#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class HandoverStrings
{
    public static string BusyMessage(string title, IReadOnlyList<string> reasons) =>
        LifecycleHandoverBusyMessage(title, string.Join(Environment.NewLine, reasons.Select(static reason => "• " + reason)));

    public static string CommitLanded(string sha) => LifecycleHandoverCommitLanded(TextFormat.ShortSha(sha));

    public static string SwitchFailedAfterCommit(string sha, string reason) =>
        LifecycleHandoverSwitchFailedAfterCommit(TextFormat.ShortSha(sha), reason);

}