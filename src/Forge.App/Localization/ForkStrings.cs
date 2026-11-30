#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ForkStrings
{
    public static string Intro(string branch, string sha) => LifecycleForkIntro(branch, TextFormat.ShortSha(sha));

    public static string Busy(string title, IReadOnlyList<string> reasons) =>
        LifecycleMergeBusy(title, string.Join(Environment.NewLine, reasons.Select(static reason => "• " + reason)));

}