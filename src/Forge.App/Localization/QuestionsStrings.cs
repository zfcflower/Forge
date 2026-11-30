#nullable enable
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class QuestionsStrings
{
    /// <summary>The selection-bound hint of a multi-select question; <paramref name="capacity"/> is options plus free text.</summary>
    public static string BoundsHint(int min, int max, int capacity)
    {
        if (min == max)
        {
            return QuestionsCardBoundsExact(min);
        }

        if (max >= capacity)
        {
            return min <= 1 ? QuestionsCardMultiHint : QuestionsCardBoundsAtLeast(min);
        }

        return min <= 1 ? QuestionsCardBoundsAtMost(max) : QuestionsCardBoundsRange(min, max);
    }

}