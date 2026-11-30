#nullable enable
using Forge.App.ViewModels;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class PrCommentsStrings
{
    /// <summary>"未解决 3", "已解决 1", "过期 2": the chip's label with the count behind it.</summary>
    public static string FilterText(CommentFilter filter, int count) => Loc.Instance.Format(
        filter switch
        {
            CommentFilter.Resolved => Keys.PrCommentsFilterResolved,
            CommentFilter.Outdated => Keys.PrCommentsFilterOutdated,
            _ => Keys.PrCommentsFilterOpen,
        },
        TextFormat.Number(count));

    public static string EmptyTitle(CommentFilter filter) => Loc.Instance[filter switch
    {
        CommentFilter.Resolved => Keys.PrCommentsEmptyResolved,
        CommentFilter.Outdated => Keys.PrCommentsEmptyOutdated,
        _ => Keys.PrCommentsEmptyOpen,
    }];

    /// <summary>"src/main.cs:42" — or the line the thread was first placed on once the diff moved past it.</summary>
    public static string LocationText(string path, int line, bool original) =>
        Loc.Instance.Format(original ? Keys.PrCommentsThreadLocationOriginal : Keys.PrCommentsThreadLocation, path, TextFormat.Id(line));

    public static string CommentCountText(int count) =>
        PrCommentsThreadCommentCount(TextFormat.Number(count));

    /// <summary>The row's one state action reads 解决 or 重开 depending on where the thread is.</summary>
    public static string ButtonResolveText(bool resolved) => resolved ? PrCommentsButtonReopen : PrCommentsButtonResolve;

}